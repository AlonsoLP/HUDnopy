// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/Integrations/SpanshFactionsDumpService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Opt-in streaming downloader and lazy-loaded local index for
//              Spansh's nightly factions.json.gz dump (~17 MiB) with ETag/304
//              support, offline faction search, and EliteBGS fallback.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;
using static HUDnopy.Services.JsonElementExtensions;

namespace HUDnopy.Services.Integrations;

/// <summary>
/// Manages an optional local index built from Spansh's <c>factions.json.gz</c> dump.
/// Strictly opt-in: performs zero network requests and keeps zero index memory allocated when disabled.
/// </summary>
public sealed class SpanshFactionsDumpService : IDisposable
{
    public const string FactionsDumpUrl = "https://downloads.spansh.co.uk/factions.json.gz";
    private const long MaxCompressedDumpBytes = 80L * 1024 * 1024;
    private static readonly TimeSpan AutoUpdateInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan TimerPollInterval = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan StreamStallTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions JsonOptions = HttpClientHeaderDefaults.CaseInsensitiveJsonOptions;

    private sealed class DumpMetadata
    {
        public string? ETag { get; set; }
        public string? LastModified { get; set; }
        public DateTimeOffset? DownloadedAtUtc { get; set; }
        public int FactionCount { get; set; }
        public int PresenceCount { get; set; }
        public long IndexSizeBytes { get; set; }
    }

    private sealed class BoundedTimeoutStream(Stream inner, long maxBytes, TimeSpan stallTimeout, CancellationToken ct) : Stream
    {
        private long _bytesRead;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _bytesRead; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask().GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellationToken);
            linked.CancelAfter(stallTimeout);
            int read = await inner.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
            if (read > 0)
            {
                _bytesRead += read;
                if (_bytesRead > maxBytes)
                    throw new InvalidDataException($"Spansh factions dump exceeded max compressed size ({maxBytes} bytes).");
            }
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private readonly ConfigService _configService;
    private readonly TimeProvider _timeProvider;
    private readonly HttpClient _httpClient;
    private readonly string _cacheDir;
    private readonly string _indexPath;
    private readonly string _metaPath;
    private readonly SemaphoreSlim _downloadLock = new(1, 1);
    private readonly Lock _indexLock = new();
    private readonly Lock _metaLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly PeriodicTimer _timer;

    private CancellationTokenSource? _activeDownloadCts;
    private List<SpanshFactionRecord>? _records;
    private Dictionary<string, SpanshFactionRecord>? _byName;
    private DumpMetadata? _cachedMeta;
    private bool _metaLoaded;
    private volatile bool _isDownloading;
    private string _lastMessage = "";
    private int _disposed;

    public event Action<SpanshFactionsDumpStatus>? StatusChanged;

    public SpanshFactionsDumpService(
        ConfigService configService,
        TimeProvider? timeProvider = null,
        string? cacheDirectory = null)
    {
        _configService = configService;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _lifetimeToken = _disposeCts.Token;
        _httpClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromMinutes(3), allowAutoRedirect: false);
        _cacheDir = string.IsNullOrWhiteSpace(cacheDirectory)
            ? HttpClientHeaderDefaults.GetLocalDataPath("Spansh")
            : cacheDirectory;
        _indexPath = Path.Combine(_cacheDir, "factions-index.json.gz");
        _metaPath = Path.Combine(_cacheDir, "factions-meta.json");

        _configService.ConfigChanged += OnConfigChanged;
        _timer = new PeriodicTimer(TimerPollInterval);
        _ = Task.Run(RunAutoUpdateLoopAsync);
    }

    private void OnConfigChanged(AppConfig cfg)
    {
        if (!cfg.EnableSpanshFactionsDump)
        {
            CancellationTokenSource? toCancel;
            lock (_indexLock)
            {
                _records = null;
                _byName = null;
                toCancel = _activeDownloadCts;
            }
            if (toCancel is not null)
            {
                try { toCancel.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
        RaiseStatusChanged();
    }

    private async Task RunAutoUpdateLoopAsync()
    {
        try
        {
            while (await _timer.WaitForNextTickAsync(_lifetimeToken).ConfigureAwait(false))
            {
                if (Volatile.Read(ref _disposed) != 0 || HttpClientHeaderDefaults.TestHttpHandlerFactory is not null)
                    continue;
                var cfg = _configService.Current;
                if (!cfg.EnableSpanshFactionsDump || !cfg.SpanshFactionsAutoUpdate)
                    continue;

                var meta = ReadMetadata();
                if (meta?.DownloadedAtUtc is { } last && _timeProvider.GetUtcNow() - last < AutoUpdateInterval && File.Exists(_indexPath))
                    continue;

                await DownloadOrUpdateAsync(force: false, _lifetimeToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public SpanshFactionsDumpStatus GetStatus()
    {
        var cfg = _configService.Current;
        var meta = ReadMetadata();
        bool hasIndex = File.Exists(_indexPath) && meta is { FactionCount: > 0 };
        long sizeBytes = hasIndex ? meta!.IndexSizeBytes : 0;
        if (hasIndex && sizeBytes <= 0)
        {
            try { sizeBytes = new FileInfo(_indexPath).Length; } catch { }
        }
        return new SpanshFactionsDumpStatus(
            cfg.EnableSpanshFactionsDump,
            hasIndex,
            _isDownloading,
            meta?.FactionCount ?? 0,
            meta?.PresenceCount ?? 0,
            sizeBytes,
            meta?.DownloadedAtUtc,
            _lastMessage);
    }

    public async Task<(bool Success, SpanshFactionsDumpStatus Status, string Message)> DownloadOrUpdateAsync(
        bool force = false,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, GetStatus(), "Service disposed.");
        if (!_configService.Current.EnableSpanshFactionsDump)
            return (false, GetStatus(), "Spansh factions dump is disabled in Settings.");

        CancellationTokenSource? downloadCts = null;
        bool lockTaken = false;
        try
        {
            using var linkedOuter = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            lockTaken = await _downloadLock.WaitAsync(0, linkedOuter.Token).ConfigureAwait(false);
            if (!lockTaken)
                return (false, GetStatus(), "Factions dump download already in progress.");

            if (Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableSpanshFactionsDump)
                return (false, GetStatus(), "Spansh factions dump is disabled in Settings.");

            downloadCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            lock (_indexLock)
                _activeDownloadCts = downloadCts;
            _isDownloading = true;
            _lastMessage = "Downloading factions.json.gz...";
            RaiseStatusChanged();

            var prevMeta = ReadMetadata();
            using var response = await SendValidatedGetAsync(
                new Uri(FactionsDumpUrl),
                force ? null : prevMeta,
                downloadCts.Token).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotModified && prevMeta is not null && File.Exists(_indexPath))
            {
                prevMeta.DownloadedAtUtc = _timeProvider.GetUtcNow();
                WriteMetadata(prevMeta);
                _lastMessage = $"Up to date ({prevMeta.FactionCount:N0} factions)";
                return (true, GetStatus(), _lastMessage);
            }

            if (!response.IsSuccessStatusCode)
            {
                _lastMessage = $"HTTP {(int)response.StatusCode}";
                return (false, GetStatus(), _lastMessage);
            }

            if (response.Content.Headers.ContentLength is long cl && cl > MaxCompressedDumpBytes)
            {
                _lastMessage = $"Dump too large ({cl} bytes)";
                return (false, GetStatus(), _lastMessage);
            }

            var records = new List<SpanshFactionRecord>(16384);
            var byName = new Dictionary<string, SpanshFactionRecord>(16384, StringComparer.OrdinalIgnoreCase);
            int presenceCount = 0;

            await using var rawStream = await response.Content.ReadAsStreamAsync(downloadCts.Token).ConfigureAwait(false);
            await using var boundedStream = new BoundedTimeoutStream(rawStream, MaxCompressedDumpBytes, StreamStallTimeout, downloadCts.Token);
            await using var gzipStream = new GZipStream(boundedStream, CompressionMode.Decompress);

            await foreach (JsonDocument? doc in JsonSerializer.DeserializeAsyncEnumerable<JsonDocument>(
                gzipStream, JsonOptions, downloadCts.Token).ConfigureAwait(false))
            {
                if (doc is null)
                    continue;
                using (doc)
                {
                    if (ParseFactionElement(doc.RootElement) is { } parsed && !byName.ContainsKey(parsed.Name))
                    {
                        byName[parsed.Name] = parsed;
                        records.Add(parsed);
                        presenceCount += parsed.Systems.Count;
                    }
                }
            }

            if (records.Count == 0)
            {
                _lastMessage = "Factions dump contained no valid records.";
                return (false, GetStatus(), _lastMessage);
            }

            records.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            long indexBytes = await WriteCompactIndexAsync(records, downloadCts.Token).ConfigureAwait(false);

            var newMeta = new DumpMetadata
            {
                ETag = response.Headers.ETag?.Tag,
                LastModified = response.Content.Headers.LastModified?.ToString("R", CultureInfo.InvariantCulture),
                DownloadedAtUtc = _timeProvider.GetUtcNow(),
                FactionCount = records.Count,
                PresenceCount = presenceCount,
                IndexSizeBytes = indexBytes
            };
            WriteMetadata(newMeta);

            lock (_indexLock)
            {
                if (_configService.Current.EnableSpanshFactionsDump && Volatile.Read(ref _disposed) == 0)
                {
                    _records = records;
                    _byName = byName;
                }
            }

            _lastMessage = $"Indexed {records.Count:N0} factions";
            return (true, GetStatus(), _lastMessage);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _lifetimeToken.IsCancellationRequested)
        {
            _lastMessage = "Cancelled";
            return (false, GetStatus(), _lastMessage);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            AppDiagnosticsLogger.ExternalFailure("Spansh.Factions", "Factions dump update failed", ex);
            _lastMessage = ex.Message;
            return (false, GetStatus(), _lastMessage);
        }
        finally
        {
            lock (_indexLock)
            {
                if (ReferenceEquals(_activeDownloadCts, downloadCts))
                    _activeDownloadCts = null;
            }
            downloadCts?.Dispose();
            _isDownloading = false;
            if (lockTaken)
                _downloadLock.Release();
            RaiseStatusChanged();
        }
    }

    private async Task<HttpResponseMessage> SendValidatedGetAsync(Uri initialUri, DumpMetadata? meta, CancellationToken ct)
    {
        Uri currentUri = initialUri;
        for (int hop = 0; hop <= 2; hop++)
        {
            if (!IsAllowedSpanshUri(currentUri))
                throw new InvalidDataException($"Rejected disallowed Spansh dump URL '{currentUri.Host}'.");

            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            if (meta is not null)
            {
                if (!string.IsNullOrWhiteSpace(meta.ETag) &&
                    EntityTagHeaderValue.TryParse(meta.ETag, out var etag))
                {
                    req.Headers.IfNoneMatch.Add(etag);
                }
                if (!string.IsNullOrWhiteSpace(meta.LastModified) &&
                    DateTimeOffset.TryParse(meta.LastModified, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var lastMod))
                {
                    req.Headers.IfModifiedSince = lastMod;
                }
            }

            var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            int code = (int)resp.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location is { } loc)
            {
                Uri nextUri = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                resp.Dispose();
                if (!IsAllowedSpanshUri(nextUri))
                    throw new InvalidDataException($"Rejected external redirect host '{nextUri.Host}'.");
                currentUri = nextUri;
                continue;
            }
            return resp;
        }
        throw new InvalidDataException("Too many redirects fetching Spansh factions dump.");
    }

    internal static bool IsAllowedSpanshUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;
        string host = uri.Host;
        return string.Equals(host, "spansh.co.uk", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".spansh.co.uk", StringComparison.OrdinalIgnoreCase);
    }

    internal static SpanshFactionRecord? ParseFactionElement(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object)
            return null;
        string name = (GetStr(el, "name") ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name))
            return null;

        string allegiance = (GetStr(el, "allegiance") ?? "").Trim();
        string government = (GetStr(el, "government") ?? "").Trim();
        var systems = new List<SpanshFactionPresence>();

        if (el.TryGetProperty("systems", out var sysArr) && sysArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var sys in sysArr.EnumerateArray())
            {
                if (sys.ValueKind != JsonValueKind.Object)
                    continue;
                string sysName = (GetStr(sys, "name") ?? GetStr(sys, "system_name") ?? "").Trim();
                if (string.IsNullOrWhiteSpace(sysName))
                    continue;
                ulong id64 = 0;
                if (sys.TryGetProperty("id64", out var idEl) && idEl.ValueKind == JsonValueKind.Number)
                    idEl.TryGetUInt64(out id64);

                double rawInf = GetDouble(sys, "influence") ?? 0;
                double infPct = rawInf <= 1.0 && rawInf > 0 ? Math.Round(rawInf * 100.0, 2) : Math.Round(rawInf, 2);
                string state = (GetStr(sys, "state") ?? "None").Trim();
                bool isCtrl = IsBoolTrue(sys, "is_controlling_faction") ||
                              IsBoolTrue(sys, "controlling") ||
                              IsBoolTrue(sys, "is_controlling");

                systems.Add(new SpanshFactionPresence(sysName, id64, infPct, state, isCtrl));
            }
        }

        systems.Sort(static (a, b) =>
        {
            int ctrlCmp = b.IsControlling.CompareTo(a.IsControlling);
            if (ctrlCmp != 0) return ctrlCmp;
            int infCmp = b.InfluencePercent.CompareTo(a.InfluencePercent);
            return infCmp != 0 ? infCmp : string.Compare(a.SystemName, b.SystemName, StringComparison.OrdinalIgnoreCase);
        });

        return new SpanshFactionRecord
        {
            Name = name,
            Allegiance = allegiance,
            Government = government,
            Systems = systems
        };
    }

    private static bool IsBoolTrue(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.True;

    public List<SpanshFactionSearchRow> SearchFactions(string query, int maxResults = 25)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableSpanshFactionsDump)
            return new List<SpanshFactionSearchRow>();

        string q = (query ?? "").Trim();
        if (string.IsNullOrWhiteSpace(q))
            return new List<SpanshFactionSearchRow>();

        if (!EnsureIndexLoaded(out var records, out _))
            return new List<SpanshFactionSearchRow>();

        var meta = ReadMetadata();
        string updatedDisplay = meta?.DownloadedAtUtc is { } dt
            ? dt.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.InvariantCulture)
            : "Spansh Dump";

        int cap = Math.Clamp(maxResults, 1, 50);
        return records
            .Where(r => r.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => string.Equals(r.Name, q, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(r => r.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(static r => r.SystemCount)
            .ThenBy(static r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Take(cap)
            .Select(r => new SpanshFactionSearchRow(
                r.Name,
                string.IsNullOrWhiteSpace(r.Allegiance) ? "—" : r.Allegiance,
                string.IsNullOrWhiteSpace(r.Government) ? "—" : r.Government,
                r.SystemCount,
                r.ControlledCount,
                r.TopSystemsDisplay,
                updatedDisplay))
            .ToList();
    }

    public SpanshFactionRecord? FindFaction(string name)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableSpanshFactionsDump)
            return null;

        string clean = (name ?? "").Trim();
        if (string.IsNullOrWhiteSpace(clean))
            return null;

        if (!EnsureIndexLoaded(out var records, out var byName))
            return null;

        if (byName.TryGetValue(clean, out var exact))
            return exact;

        return records
            .Where(r => r.Name.Contains(clean, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.Name.StartsWith(clean, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(static r => r.SystemCount)
            .FirstOrDefault();
    }

    public List<EliteBgsFactionWatchItem> BuildWatchlistFallbackItems(IReadOnlyCollection<string> factionNames)
    {
        var result = new List<EliteBgsFactionWatchItem>();
        if (Volatile.Read(ref _disposed) != 0 ||
            !_configService.Current.EnableSpanshFactionsDump ||
            factionNames.Count == 0 ||
            !EnsureIndexLoaded(out _, out var byName))
        {
            return result;
        }

        DateTimeOffset updatedAt = ReadMetadata()?.DownloadedAtUtc ?? _timeProvider.GetUtcNow();
        foreach (string rawName in factionNames)
        {
            string clean = (rawName ?? "").Trim();
            if (string.IsNullOrWhiteSpace(clean))
                continue;
            if (!byName.TryGetValue(clean, out var record))
                continue;

            foreach (var sys in record.Systems.Take(12))
            {
                result.Add(new EliteBgsFactionWatchItem
                {
                    FactionName = record.Name,
                    SystemName = sys.SystemName,
                    InfluencePercent = sys.InfluencePercent,
                    State = string.IsNullOrWhiteSpace(sys.State) ? "None" : sys.State,
                    ActiveStates = sys.IsControlling ? "Controlling" : "",
                    PendingStates = "",
                    DataSource = "Spansh Dump",
                    UpdatedAtUtc = updatedAt
                });
            }
        }
        return result;
    }

    public void ClearIndex()
    {
        CancellationTokenSource? toCancel;
        lock (_indexLock)
        {
            _records = null;
            _byName = null;
            toCancel = _activeDownloadCts;
        }
        if (toCancel is not null)
        {
            try { toCancel.Cancel(); } catch (ObjectDisposedException) { }
        }

        lock (_metaLock)
        {
            _cachedMeta = null;
            _metaLoaded = false;
        }

        try
        {
            if (File.Exists(_indexPath)) File.Delete(_indexPath);
            if (File.Exists(_metaPath)) File.Delete(_metaPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppDiagnosticsLogger.Warn("Spansh.Factions", $"Failed to clear factions dump files: {ex.Message}");
        }

        _lastMessage = "";
        RaiseStatusChanged();
    }

    private bool EnsureIndexLoaded(out List<SpanshFactionRecord> records, out Dictionary<string, SpanshFactionRecord> byName)
    {
        lock (_indexLock)
        {
            if (_records is not null && _byName is not null)
            {
                records = _records;
                byName = _byName;
                return true;
            }
        }

        if (!File.Exists(_indexPath))
        {
            records = new List<SpanshFactionRecord>(0);
            byName = new Dictionary<string, SpanshFactionRecord>(0, StringComparer.OrdinalIgnoreCase);
            return false;
        }

        try
        {
            using var fileStream = new FileStream(_indexPath, FileMode.Open, FileAccess.Read, FileShare.Read, 32 * 1024);
            using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
            var loaded = JsonSerializer.Deserialize<List<SpanshFactionRecord>>(gzipStream, JsonOptions);
            if (loaded is null || loaded.Count == 0)
            {
                records = new List<SpanshFactionRecord>(0);
                byName = new Dictionary<string, SpanshFactionRecord>(0, StringComparer.OrdinalIgnoreCase);
                return false;
            }

            var map = new Dictionary<string, SpanshFactionRecord>(loaded.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var r in loaded)
            {
                if (!string.IsNullOrWhiteSpace(r.Name) && !map.ContainsKey(r.Name))
                    map[r.Name] = r;
            }

            lock (_indexLock)
            {
                if (Volatile.Read(ref _disposed) == 0 && _configService.Current.EnableSpanshFactionsDump)
                {
                    _records ??= loaded;
                    _byName ??= map;
                    records = _records;
                    byName = _byName;
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            AppDiagnosticsLogger.Warn("Spansh.Factions", $"Failed to load local factions index: {ex.Message}");
        }

        records = new List<SpanshFactionRecord>(0);
        byName = new Dictionary<string, SpanshFactionRecord>(0, StringComparer.OrdinalIgnoreCase);
        return false;
    }

    private async Task<long> WriteCompactIndexAsync(List<SpanshFactionRecord> records, CancellationToken ct)
    {
        Directory.CreateDirectory(_cacheDir);
        string tmpPath = _indexPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 32 * 1024, FileOptions.Asynchronous))
            await using (var gz = new GZipStream(fs, CompressionLevel.Fastest, leaveOpen: true))
            {
                await JsonSerializer.SerializeAsync(gz, records, JsonOptions, ct).ConfigureAwait(false);
                await gz.FlushAsync(ct).ConfigureAwait(false);
            }
            File.Move(tmpPath, _indexPath, overwrite: true);
            return new FileInfo(_indexPath).Length;
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }

    private DumpMetadata? ReadMetadata()
    {
        lock (_metaLock)
        {
            if (_metaLoaded)
                return _cachedMeta;

            _metaLoaded = true;
            if (!File.Exists(_metaPath))
            {
                _cachedMeta = null;
                return null;
            }
            try
            {
                string json = File.ReadAllText(_metaPath);
                _cachedMeta = JsonSerializer.Deserialize<DumpMetadata>(json, JsonOptions);
                return _cachedMeta;
            }
            catch
            {
                _cachedMeta = null;
                return null;
            }
        }
    }

    private void WriteMetadata(DumpMetadata meta)
    {
        Directory.CreateDirectory(_cacheDir);
        string tmpPath = _metaPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmpPath, JsonSerializer.Serialize(meta, JsonOptions));
            File.Move(tmpPath, _metaPath, overwrite: true);
            lock (_metaLock)
            {
                _cachedMeta = meta;
                _metaLoaded = true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppDiagnosticsLogger.Warn("Spansh.Factions", $"Failed to persist factions metadata: {ex.Message}");
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }

    private void RaiseStatusChanged()
    {
        var handler = StatusChanged;
        if (handler is null || Volatile.Read(ref _disposed) != 0)
            return;

        var status = GetStatus();
        foreach (Delegate d in handler.GetInvocationList())
        {
            try { ((Action<SpanshFactionsDumpStatus>)d)(status); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("Spansh.Factions", $"StatusChanged subscriber failed: {ex.Message}"); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _configService.ConfigChanged -= OnConfigChanged;

        CancellationTokenSource? active;
        lock (_indexLock)
        {
            _records = null;
            _byName = null;
            active = _activeDownloadCts;
            _activeDownloadCts = null;
        }
        if (active is not null)
        {
            try { active.Cancel(); } catch (ObjectDisposedException) { }
        }

        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _timer.Dispose(); } catch { }
        try { _disposeCts.Dispose(); } catch { }
        _httpClient.Dispose();
        try { _downloadLock.Dispose(); } catch { }
    }
}
