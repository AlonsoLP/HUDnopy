// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Integrations/SpanshFactionsDumpService.cs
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
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;

namespace HUDnopy.Services.Integrations;

/// <summary>
/// Manages an optional local index built from Spansh's <c>factions.json.gz</c> dump.
/// Strictly opt-in: performs zero network requests and keeps zero index memory allocated when disabled.
/// </summary>
public sealed class SpanshFactionsDumpService : IDisposable
{
    public const string FactionsDumpUrl = "https://downloads.spansh.co.uk/factions.json.gz";
    private const long MaxCompressedDumpBytes = 80L * 1024 * 1024;
    private const long MaxDecompressedDumpBytes = 512L * 1024 * 1024;
    private const long MaxLocalIndexDecompressedBytes = 128L * 1024 * 1024;
    internal long? MaxLocalIndexDecompressedBytesOverride { get; set; }
    private const int MaxFactionRecords = 250_000;
    private static readonly TimeSpan AutoUpdateInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan TimerPollInterval = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan StreamStallTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions JsonOptions = HttpClientHeaderDefaults.CaseInsensitiveJsonOptions;

    private sealed record DumpMetadata(
        string? ETag,
        string? LastModified,
        DateTimeOffset? DownloadedAtUtc,
        int FactionCount,
        int PresenceCount,
        long IndexSizeBytes);

    private sealed class SpanshDumpFactionDto
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("allegiance")] public string? Allegiance { get; set; }
        [JsonPropertyName("government")] public string? Government { get; set; }
        [JsonPropertyName("systems")] public List<SpanshDumpSystemDto>? Systems { get; set; }
    }

    private sealed class SpanshDumpSystemDto
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("system_name")] public string? SystemName { get; set; }
        [JsonPropertyName("id64")] public ulong? Id64 { get; set; }
        [JsonPropertyName("influence")] public double? Influence { get; set; }
        [JsonPropertyName("state")] public string? State { get; set; }
        [JsonPropertyName("is_controlling_faction")] public bool? IsControllingFaction { get; set; }
        [JsonPropertyName("controlling")] public bool? Controlling { get; set; }
        [JsonPropertyName("is_controlling")] public bool? IsControlling { get; set; }
    }

    private sealed class BoundedTimeoutStream(Stream inner, long maxBytes, TimeSpan stallTimeout, CancellationToken ct) : Stream
    {
        private readonly CancellationTokenSource? _reusableCts = stallTimeout > TimeSpan.Zero ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        private long _bytesRead;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _bytesRead; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            ct.ThrowIfCancellationRequested();
            int read = inner.Read(buffer, offset, count);
            if (read > 0)
            {
                _bytesRead += read;
                if (_bytesRead > maxBytes)
                    throw new InvalidDataException($"Spansh factions stream exceeded max allowed size ({maxBytes} bytes).");
            }
            return read;
        }
        public override int Read(Span<byte> buffer)
        {
            ct.ThrowIfCancellationRequested();
            int read = inner.Read(buffer);
            if (read > 0)
            {
                _bytesRead += read;
                if (_bytesRead > maxBytes)
                    throw new InvalidDataException($"Spansh factions stream exceeded max allowed size ({maxBytes} bytes).");
            }
            return read;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read;
            if (stallTimeout > TimeSpan.Zero && (cancellationToken == default || cancellationToken == ct) && _reusableCts is not null && !_reusableCts.IsCancellationRequested)
            {
                _reusableCts.CancelAfter(stallTimeout);
                try
                {
                    read = await inner.ReadAsync(buffer, _reusableCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    _reusableCts.CancelAfter(Timeout.InfiniteTimeSpan);
                }
            }
            else if (stallTimeout > TimeSpan.Zero)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellationToken);
                linked.CancelAfter(stallTimeout);
                read = await inner.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
            }
            else
            {
                read = await inner.ReadAsync(buffer, cancellationToken == default ? ct : cancellationToken).ConfigureAwait(false);
            }

            if (read > 0)
            {
                _bytesRead += read;
                if (_bytesRead > maxBytes)
                    throw new InvalidDataException($"Spansh factions stream exceeded max allowed size ({maxBytes} bytes).");
            }
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _reusableCts?.Dispose();
                inner.Dispose();
            }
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
    private readonly Lock _indexLoadLock = new();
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
    private volatile string _lastMessage = "";
    private long _lastManualDownloadTicks;
    private long _indexGeneration;
    private int _disposed;

    public int GetDownloadCooldownSeconds() =>
        HttpClientHeaderDefaults.GetCooldownRemainingSeconds(
            Interlocked.Read(ref _lastManualDownloadTicks),
            TimeSpan.FromSeconds(60),
            nowUtcTicks: _timeProvider.GetUtcNow().UtcTicks);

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
        _timer = new PeriodicTimer(TimerPollInterval, _timeProvider);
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
        catch (Exception ex)
        {
            AppDiagnosticsLogger.ExternalFailure("Spansh.Factions", "Auto-update loop failed unexpectedly", ex);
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
        CancellationToken ct = default,
        bool enforceManualCooldown = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, GetStatus(), "Service disposed.");
        if (!_configService.Current.EnableSpanshFactionsDump)
            return (false, GetStatus(), "Spansh factions dump is disabled in Settings.");

        if (enforceManualCooldown)
        {
            int waitSeconds = GetDownloadCooldownSeconds();
            if (waitSeconds > 0)
                return (false, GetStatus(), $"Spansh: espera {waitSeconds} s antes de volver a descargar.");
        }

        CancellationTokenSource? downloadCts = null;
        bool lockTaken = false;
        bool success = false;
        string resultMsg = "";
        try
        {
            using var linkedOuter = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            lockTaken = await _downloadLock.WaitAsync(0, linkedOuter.Token).ConfigureAwait(false);
            if (!lockTaken)
                return (false, GetStatus(), "Factions dump download already in progress.");

            downloadCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            lock (_indexLock)
            {
                if (Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableSpanshFactionsDump)
                {
                    downloadCts.Dispose();
                    downloadCts = null;
                    resultMsg = "Spansh factions dump is disabled in Settings.";
                    return (false, GetStatus(), resultMsg);
                }
                _activeDownloadCts = downloadCts;
            }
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
                Interlocked.Exchange(ref _lastManualDownloadTicks, _timeProvider.GetUtcNow().UtcTicks);
                var refreshedMeta = prevMeta with { DownloadedAtUtc = _timeProvider.GetUtcNow() };
                if (WriteMetadata(refreshedMeta, downloadCts.Token))
                {
                    _lastMessage = $"Up to date ({refreshedMeta.FactionCount:N0} factions)";
                    success = true;
                    resultMsg = _lastMessage;
                }
                else
                {
                    _lastMessage = "Cancelled";
                    resultMsg = _lastMessage;
                }
            }
            else if (!response.IsSuccessStatusCode)
            {
                _lastMessage = $"HTTP {(int)response.StatusCode}";
                resultMsg = _lastMessage;
            }
            else if (response.Content.Headers.ContentLength is long cl && cl > MaxCompressedDumpBytes)
            {
                _lastMessage = $"Dump too large ({cl} bytes)";
                resultMsg = _lastMessage;
            }
            else
            {
                var records = new List<SpanshFactionRecord>(65536);
                var byName = new Dictionary<string, SpanshFactionRecord>(65536, StringComparer.OrdinalIgnoreCase);
                int presenceCount = 0;

                await using var rawStream = await response.Content.ReadAsStreamAsync(downloadCts.Token).ConfigureAwait(false);
                await using var boundedCompressedStream = new BoundedTimeoutStream(rawStream, MaxCompressedDumpBytes, StreamStallTimeout, downloadCts.Token);
                await using var gzipStream = new GZipStream(boundedCompressedStream, CompressionMode.Decompress);
                await using var boundedDecompressedStream = new BoundedTimeoutStream(gzipStream, MaxDecompressedDumpBytes, TimeSpan.Zero, downloadCts.Token);

                await foreach (SpanshDumpFactionDto? dto in JsonSerializer.DeserializeAsyncEnumerable<SpanshDumpFactionDto>(
                    boundedDecompressedStream, JsonOptions, downloadCts.Token).ConfigureAwait(false))
                {
                    if (dto is null)
                        continue;
                    if (ParseFactionDto(dto) is { } parsed && !byName.ContainsKey(parsed.Name))
                    {
                        if (records.Count >= MaxFactionRecords)
                            throw new InvalidDataException($"Spansh factions dump exceeded max record count ({MaxFactionRecords}).");
                        byName[parsed.Name] = parsed;
                        records.Add(parsed);
                        presenceCount += parsed.Systems.Count;
                    }
                }

                if (records.Count == 0)
                {
                    _lastMessage = "Factions dump contained no valid records.";
                    resultMsg = _lastMessage;
                }
                else
                {
                    downloadCts.Token.ThrowIfCancellationRequested();
                    if (!_configService.Current.EnableSpanshFactionsDump || Volatile.Read(ref _disposed) != 0)
                    {
                        _lastMessage = "Cancelled";
                        resultMsg = _lastMessage;
                    }
                    else
                    {
                        records.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
                        var pendingMeta = new DumpMetadata(
                            ETag: response.Headers.ETag?.ToString(),
                            LastModified: response.Content.Headers.LastModified?.ToString("R", CultureInfo.InvariantCulture),
                            DownloadedAtUtc: _timeProvider.GetUtcNow(),
                            FactionCount: records.Count,
                            PresenceCount: presenceCount,
                            IndexSizeBytes: 0);
                        long indexBytes = await WriteCompactIndexAndMetadataAsync(records, pendingMeta, downloadCts.Token).ConfigureAwait(false);
                        if (indexBytes < 0)
                        {
                            _lastMessage = "Cancelled";
                            resultMsg = _lastMessage;
                        }
                        else
                        {
                            Interlocked.Exchange(ref _lastManualDownloadTicks, _timeProvider.GetUtcNow().UtcTicks);

                            lock (_indexLock)
                            {
                                if (_configService.Current.EnableSpanshFactionsDump && Volatile.Read(ref _disposed) == 0 && !downloadCts.IsCancellationRequested)
                                {
                                    Interlocked.Increment(ref _indexGeneration);
                                    _records = records;
                                    _byName = byName;
                                }
                            }

                            _lastMessage = $"Indexed {records.Count:N0} factions";
                            success = true;
                            resultMsg = _lastMessage;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _lifetimeToken.IsCancellationRequested || (downloadCts?.IsCancellationRequested ?? false))
        {
            _lastMessage = "Cancelled";
            resultMsg = _lastMessage;
        }
        catch (ObjectDisposedException)
        {
            _lastMessage = "Cancelled";
            resultMsg = _lastMessage;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException or IOException or UnauthorizedAccessException or UriFormatException or OperationCanceledException)
        {
            AppDiagnosticsLogger.ExternalFailure("Spansh.Factions", "Factions dump update failed", ex);
            _lastMessage = AppDiagnosticsLogger.SanitizeText(ex.Message);
            resultMsg = _lastMessage;
        }
        finally
        {
            if (lockTaken)
            {
                lock (_indexLock)
                {
                    if (downloadCts is not null && ReferenceEquals(_activeDownloadCts, downloadCts))
                        _activeDownloadCts = null;
                }
                downloadCts?.Dispose();
                _isDownloading = false;
                try { _downloadLock.Release(); } catch (ObjectDisposedException) { }
                RaiseStatusChanged();
            }
        }

        // Build status AFTER finally clears _isDownloading so callers never observe IsDownloading == true on completion.
        return (success, GetStatus(), resultMsg);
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
        if (!uri.IsAbsoluteUri ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }
        string host = uri.Host;
        return string.Equals(host, "spansh.co.uk", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".spansh.co.uk", StringComparison.OrdinalIgnoreCase);
    }

    private static SpanshFactionRecord? ParseFactionDto(SpanshDumpFactionDto dto)
    {
        string name = (dto.Name ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name))
            return null;

        string allegiance = (dto.Allegiance ?? "").Trim();
        string government = (dto.Government ?? "").Trim();
        var systems = dto.Systems is { Count: > 0 } rawSys
            ? new List<SpanshFactionPresence>(rawSys.Count)
            : new List<SpanshFactionPresence>();

        if (dto.Systems is { Count: > 0 })
        {
            foreach (var sys in dto.Systems)
            {
                if (sys is null)
                    continue;
                string sysName = (sys.Name ?? sys.SystemName ?? "").Trim();
                if (string.IsNullOrWhiteSpace(sysName))
                    continue;
                double rawInf = sys.Influence is double infVal && double.IsFinite(infVal) ? infVal : 0.0;
                double infPct = rawInf <= 1.0 && rawInf > 0
                    ? Math.Round(rawInf * 100.0, 2)
                    : Math.Round(Math.Clamp(rawInf, 0.0, 100.0), 2);
                string state = (sys.State ?? "None").Trim();
                bool isCtrl = sys.IsControllingFaction == true ||
                              sys.Controlling == true ||
                              sys.IsControlling == true;
                systems.Add(new SpanshFactionPresence(sysName, sys.Id64 ?? 0, infPct, state, isCtrl));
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
        var exactMatches = new List<SpanshFactionRecord>(2);
        var prefixMatches = new List<SpanshFactionRecord>(cap);
        var containsMatches = new List<SpanshFactionRecord>(cap);

        foreach (var r in records)
        {
            if (string.Equals(r.Name, q, StringComparison.OrdinalIgnoreCase))
            {
                exactMatches.Add(r);
            }
            else if (r.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase))
            {
                prefixMatches.Add(r);
            }
            else if (exactMatches.Count + prefixMatches.Count < cap &&
                     r.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                containsMatches.Add(r);
            }
        }

        static int CompareMatches(SpanshFactionRecord a, SpanshFactionRecord b)
        {
            int sc = b.SystemCount.CompareTo(a.SystemCount);
            return sc != 0 ? sc : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        }

        if (exactMatches.Count > 1) exactMatches.Sort(CompareMatches);
        if (exactMatches.Count < cap && prefixMatches.Count > 1) prefixMatches.Sort(CompareMatches);
        if (exactMatches.Count + prefixMatches.Count < cap && containsMatches.Count > 1) containsMatches.Sort(CompareMatches);

        var rows = new List<SpanshFactionSearchRow>(Math.Min(cap, exactMatches.Count + prefixMatches.Count + containsMatches.Count));
        void AppendRows(List<SpanshFactionRecord> bucket)
        {
            for (int i = 0; i < bucket.Count && rows.Count < cap; i++)
            {
                var r = bucket[i];
                rows.Add(new SpanshFactionSearchRow(
                    r.Name,
                    string.IsNullOrWhiteSpace(r.Allegiance) ? "—" : r.Allegiance,
                    string.IsNullOrWhiteSpace(r.Government) ? "—" : r.Government,
                    r.SystemCount,
                    r.ControlledCount,
                    r.TopSystemsDisplay,
                    updatedDisplay));
            }
        }

        AppendRows(exactMatches);
        AppendRows(prefixMatches);
        AppendRows(containsMatches);
        return rows;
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

        SpanshFactionRecord? best = null;
        bool bestStarts = false;
        int bestCount = -1;
        foreach (var r in records)
        {
            if (!r.Name.Contains(clean, StringComparison.OrdinalIgnoreCase))
                continue;

            bool starts = r.Name.StartsWith(clean, StringComparison.OrdinalIgnoreCase);
            int sysCount = r.SystemCount;
            if (best is null ||
                (starts && !bestStarts) ||
                (starts == bestStarts && sysCount > bestCount))
            {
                best = r;
                bestStarts = starts;
                bestCount = sysCount;
            }
        }
        return best;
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
            Interlocked.Increment(ref _indexGeneration);
            _records = null;
            _byName = null;
            toCancel = _activeDownloadCts;
        }
        if (toCancel is not null)
        {
            try { toCancel.Cancel(); } catch (ObjectDisposedException) { }
        }

        lock (_indexLoadLock)
        {
            lock (_metaLock)
            {
                _cachedMeta = null;
                _metaLoaded = false;

                try
                {
                    if (File.Exists(_indexPath)) File.Delete(_indexPath);
                    if (File.Exists(_metaPath)) File.Delete(_metaPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AppDiagnosticsLogger.Warn("Spansh.Factions", $"Failed to clear factions dump files: {ex.Message}");
                }
            }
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

        lock (_indexLoadLock)
        {
            long loadStartGen = Interlocked.Read(ref _indexGeneration);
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
                using var fileStream = new FileStream(_indexPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 32 * 1024);
                using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
                long maxLocalBytes = MaxLocalIndexDecompressedBytesOverride ?? MaxLocalIndexDecompressedBytes;
                using var boundedDecompressed = new BoundedTimeoutStream(gzipStream, maxLocalBytes, TimeSpan.Zero, CancellationToken.None);
                var loaded = JsonSerializer.Deserialize<List<SpanshFactionRecord>>(boundedDecompressed, JsonOptions);
                if (loaded is null || loaded.Count == 0)
                {
                    records = new List<SpanshFactionRecord>(0);
                    byName = new Dictionary<string, SpanshFactionRecord>(0, StringComparer.OrdinalIgnoreCase);
                    return false;
                }

                var cleanRecords = new List<SpanshFactionRecord>(loaded.Count);
                var map = new Dictionary<string, SpanshFactionRecord>(loaded.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var r in loaded)
                {
                    if (r is null || string.IsNullOrWhiteSpace(r.Name) || map.ContainsKey(r.Name))
                        continue;

                    r.Systems = r.Systems is { Count: > 0 }
                        ? r.Systems.Where(static s => s is not null && !string.IsNullOrWhiteSpace(s.SystemName)).ToList()
                        : new List<SpanshFactionPresence>();
                    map[r.Name] = r;
                    cleanRecords.Add(r);
                }

                if (cleanRecords.Count == 0)
                {
                    records = new List<SpanshFactionRecord>(0);
                    byName = new Dictionary<string, SpanshFactionRecord>(0, StringComparer.OrdinalIgnoreCase);
                    return false;
                }

                lock (_indexLock)
                {
                    if (Volatile.Read(ref _disposed) == 0 && _configService.Current.EnableSpanshFactionsDump)
                    {
                        if (_records is not null && _byName is not null)
                        {
                            records = _records;
                            byName = _byName;
                            return true;
                        }
                        if (Interlocked.Read(ref _indexGeneration) == loadStartGen)
                        {
                            _records = cleanRecords;
                            _byName = map;
                            records = cleanRecords;
                            byName = map;
                            return true;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                AppDiagnosticsLogger.Warn("Spansh.Factions", $"Failed to load local factions index: {ex.Message}");
            }
        }

        records = new List<SpanshFactionRecord>(0);
        byName = new Dictionary<string, SpanshFactionRecord>(0, StringComparer.OrdinalIgnoreCase);
        return false;
    }

    private async Task<long> WriteCompactIndexAndMetadataAsync(List<SpanshFactionRecord> records, DumpMetadata pendingMeta, CancellationToken ct)
    {
        Directory.CreateDirectory(_cacheDir);
        string tmpIndexPath = _indexPath + $".{Guid.NewGuid():N}.tmp";
        string tmpMetaPath = _metaPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            long indexBytes;
            await using (var fs = new FileStream(tmpIndexPath, FileMode.Create, FileAccess.Write, FileShare.None, 32 * 1024, FileOptions.Asynchronous))
            {
                await using (var gz = new GZipStream(fs, CompressionLevel.Fastest, leaveOpen: true))
                {
                    await JsonSerializer.SerializeAsync(gz, records, JsonOptions, ct).ConfigureAwait(false);
                    await gz.FlushAsync(ct).ConfigureAwait(false);
                }
                indexBytes = fs.Length;
            }
            var finalMeta = pendingMeta with { IndexSizeBytes = indexBytes };
            await File.WriteAllTextAsync(tmpMetaPath, JsonSerializer.Serialize(finalMeta, JsonOptions), ct).ConfigureAwait(false);

            lock (_indexLoadLock)
            {
                lock (_metaLock)
                {
                    if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableSpanshFactionsDump)
                        return -1;

                    File.Move(tmpIndexPath, _indexPath, overwrite: true);
                    File.Move(tmpMetaPath, _metaPath, overwrite: true);
                    _cachedMeta = finalMeta;
                    _metaLoaded = true;
                    return indexBytes;
                }
            }
        }
        finally
        {
            if (File.Exists(tmpIndexPath))
            {
                try { File.Delete(tmpIndexPath); } catch { }
            }
            if (File.Exists(tmpMetaPath))
            {
                try { File.Delete(tmpMetaPath); } catch { }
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
                var fi = new FileInfo(_metaPath);
                if (fi.Length > 64 * 1024)
                {
                    _cachedMeta = null;
                    return null;
                }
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

    private bool WriteMetadata(DumpMetadata meta, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableSpanshFactionsDump)
            return false;

        Directory.CreateDirectory(_cacheDir);
        string tmpPath = _metaPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmpPath, JsonSerializer.Serialize(meta, JsonOptions));
            lock (_metaLock)
            {
                if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableSpanshFactionsDump)
                    return false;

                File.Move(tmpPath, _metaPath, overwrite: true);
                _cachedMeta = meta;
                _metaLoaded = true;
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppDiagnosticsLogger.Warn("Spansh.Factions", $"Failed to persist factions metadata: {ex.Message}");
            return false;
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
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var status = GetStatus();
        foreach (var handler in Delegate.EnumerateInvocationList(StatusChanged))
        {
            try { handler(status); }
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
    }
}
