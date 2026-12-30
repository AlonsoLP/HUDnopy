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
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;
using HUDnopy.Storage.Caches;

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

    internal sealed class BoundedTimeoutStream(Stream inner, long maxBytes, TimeSpan stallTimeout, CancellationToken ct, bool leaveOpen = false) : Stream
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
                if (!leaveOpen)
                    inner.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private readonly ConfigService _configService;
    private readonly TimeProvider _timeProvider;

    private string Loc(string key) =>
        SettingsTranslations.ForLanguage(_configService.Current.InterfaceLanguage)[key];

    private string LocFmt(string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, Loc(key), args);
    private readonly HttpClient _httpClient;
    private readonly string _cacheDir;
    private readonly string _indexPath;
    private readonly string _metaPath;
    private readonly SemaphoreSlim _downloadLock = new(1, 1);
    private readonly Lock _indexLock = new();
    private readonly Lock _indexLoadLock = new();
    private readonly Lock _metaLock = new();
    private readonly Lock _sqliteLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly PeriodicTimer _timer;

    private SpanshSqliteCacheStore? _sqliteStore;
    private bool _sqliteUnavailable;
    private CancellationTokenSource? _activeDownloadCts;
    private DumpMetadata? _cachedMeta;
    private bool _metaLoaded;
    private volatile bool _isDownloading;
    private volatile string _lastMessage = "";
    private long _lastManualDownloadTicks;
    private long _cooldownUntilTicks;
    private int _disposed;

    public int GetDownloadCooldownSeconds() =>
        HttpClientHeaderDefaults.GetCooldownRemainingSeconds(
            Interlocked.Read(ref _lastManualDownloadTicks),
            TimeSpan.FromSeconds(60),
            cooldownUntilTicks: Interlocked.Read(ref _cooldownUntilTicks),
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

    private SpanshSqliteCacheStore? GetSqliteStore(bool createIfMissing)
    {
        lock (_sqliteLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _sqliteUnavailable)
                return null;
            if (_sqliteStore is not null)
                return _sqliteStore;
            if (!createIfMissing && !File.Exists(Path.Combine(_cacheDir, SpanshSqliteCacheStore.DatabaseFileName)))
                return null;
            try
            {
                _sqliteStore = new SpanshSqliteCacheStore(_cacheDir);
                return _sqliteStore;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                _sqliteUnavailable = true;
                AppDiagnosticsLogger.Warn("Spansh.Factions", $"Failed to initialize SQLite factions store: {ex.Message}");
                return null;
            }
        }
    }

    private void OnConfigChanged(AppConfig cfg)
    {
        if (!cfg.EnableSpanshFactionsDump)
        {
            CancellationTokenSource? toCancel;
            lock (_indexLock)
                toCancel = _activeDownloadCts;
            if (toCancel is not null)
            {
                try { toCancel.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
        RaiseStatusChanged();
    }

    internal bool IsAutoUpdateDue()
    {
        var sqlMeta = GetSqliteStore(createIfMissing: false)?.GetFactionsMeta();
        if (sqlMeta is { FactionCount: > 0, DownloadedAtUtc: { } sqlLast } &&
            _timeProvider.GetUtcNow() - sqlLast < AutoUpdateInterval)
        {
            return false;
        }

        var meta = ReadMetadata();
        if (meta?.DownloadedAtUtc is { } last &&
            _timeProvider.GetUtcNow() - last < AutoUpdateInterval &&
            File.Exists(_indexPath))
        {
            return false;
        }

        return true;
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

                if (!IsAutoUpdateDue())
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
        var sqlMeta = GetSqliteStore(createIfMissing: false)?.GetFactionsMeta();
        if (sqlMeta is { FactionCount: > 0 })
        {
            long dbBytes = GetSqliteStore(createIfMissing: false)?.GetStats().DatabaseBytes ?? 0;
            return new SpanshFactionsDumpStatus(
                cfg.EnableSpanshFactionsDump,
                true,
                _isDownloading,
                sqlMeta.FactionCount,
                sqlMeta.PresenceCount,
                dbBytes,
                sqlMeta.DownloadedAtUtc,
                _lastMessage);
        }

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
            return (false, GetStatus(), Loc("spanshFactionsDisabledMsg"));

        if (enforceManualCooldown)
        {
            int waitSeconds = GetDownloadCooldownSeconds();
            if (waitSeconds > 0)
                return (false, GetStatus(), LocFmt("spanshFactionsWaitCooldownFmt", waitSeconds));
        }
        if (Interlocked.Read(ref _cooldownUntilTicks) > _timeProvider.GetUtcNow().UtcTicks)
            return (false, GetStatus(), Loc("spanshFactionsRateLimitedMsg"));

        CancellationTokenSource? downloadCts = null;
        bool lockTaken = false;
        bool success = false;
        string resultMsg = "";
        try
        {
            using var linkedOuter = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            lockTaken = await _downloadLock.WaitAsync(0, linkedOuter.Token).ConfigureAwait(false);
            if (!lockTaken)
                return (false, GetStatus(), Loc("spanshFactionsInProgressMsg"));

            downloadCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            lock (_indexLock)
            {
                if (Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableSpanshFactionsDump)
                {
                    downloadCts.Dispose();
                    downloadCts = null;
                    resultMsg = Loc("spanshFactionsDisabledMsg");
                    return (false, GetStatus(), resultMsg);
                }
                _activeDownloadCts = downloadCts;
            }
            _isDownloading = true;
            _lastMessage = Loc("spanshFactionsDownloadingMsg");
            RaiseStatusChanged();

            var prevSqlMeta = GetSqliteStore(createIfMissing: false)?.GetFactionsMeta();
            var prevMeta = prevSqlMeta is { FactionCount: > 0 }
                ? new DumpMetadata(prevSqlMeta.ETag, prevSqlMeta.LastModified, prevSqlMeta.DownloadedAtUtc, prevSqlMeta.FactionCount, prevSqlMeta.PresenceCount, 0)
                : ReadMetadata();
            using var response = await SendValidatedGetAsync(
                new Uri(FactionsDumpUrl),
                force ? null : prevMeta,
                downloadCts.Token).ConfigureAwait(false);

            bool hasLocalStore = prevSqlMeta is { FactionCount: > 0 } || File.Exists(_indexPath);
            if (response.StatusCode == HttpStatusCode.NotModified && prevMeta is not null && hasLocalStore)
            {
                Interlocked.Exchange(ref _lastManualDownloadTicks, _timeProvider.GetUtcNow().UtcTicks);
                DateTimeOffset now = _timeProvider.GetUtcNow();
                var refreshedMeta = prevMeta with { DownloadedAtUtc = now };
                if (prevSqlMeta is { FactionCount: > 0 })
                {
                    GetSqliteStore(createIfMissing: false)?.UpdateFactionsMetaTimestamp(now);
                    _lastMessage = LocFmt("spanshFactionsUpToDateFmt", refreshedMeta.FactionCount.ToString("N0", CultureInfo.InvariantCulture));
                    success = true;
                    resultMsg = _lastMessage;
                }
                else if (WriteMetadata(refreshedMeta, downloadCts.Token))
                {
                    _lastMessage = LocFmt("spanshFactionsUpToDateFmt", refreshedMeta.FactionCount.ToString("N0", CultureInfo.InvariantCulture));
                    success = true;
                    resultMsg = _lastMessage;
                }
                else
                {
                    _lastMessage = Loc("spanshFactionsCancelledMsg");
                    resultMsg = _lastMessage;
                }
            }
            else if (!response.IsSuccessStatusCode)
            {
                if (CommunitySyncHelpers.IsRetryableHttpStatus(response.StatusCode))
                    CommunitySyncHelpers.ApplyRetryAfterCooldown(response, ref _cooldownUntilTicks, TimeSpan.FromSeconds(60));
                _lastMessage = $"HTTP {(int)response.StatusCode}";
                resultMsg = _lastMessage;
            }
            else if (response.Content.Headers.ContentLength is long cl && cl > MaxCompressedDumpBytes)
            {
                _lastMessage = LocFmt("spanshFactionsTooLargeFmt", cl);
                resultMsg = _lastMessage;
            }
            else
            {
                var records = new List<SpanshFactionRecord>(65536);
                var byName = new Dictionary<string, SpanshFactionRecord>(65536, StringComparer.OrdinalIgnoreCase);
                int presenceCount = 0;

                await using var rawStream = await response.Content.ReadAsStreamAsync(downloadCts.Token).ConfigureAwait(false);
                await using var boundedCompressedStream = new BoundedTimeoutStream(rawStream, MaxCompressedDumpBytes, StreamStallTimeout, downloadCts.Token, leaveOpen: true);
                await using var gzipStream = new GZipStream(boundedCompressedStream, CompressionMode.Decompress, leaveOpen: true);
                await using var boundedDecompressedStream = new BoundedTimeoutStream(gzipStream, MaxDecompressedDumpBytes, TimeSpan.Zero, downloadCts.Token, leaveOpen: true);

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
                    _lastMessage = Loc("spanshFactionsNoValidRecordsMsg");
                    resultMsg = _lastMessage;
                }
                else
                {
                    downloadCts.Token.ThrowIfCancellationRequested();
                    if (!_configService.Current.EnableSpanshFactionsDump || Volatile.Read(ref _disposed) != 0)
                    {
                        _lastMessage = Loc("spanshFactionsCancelledMsg");
                        resultMsg = _lastMessage;
                    }
                    else
                    {
                        records.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
                        string? etag = response.Headers.ETag?.ToString();
                        string? lastMod = response.Content.Headers.LastModified?.ToString("R", CultureInfo.InvariantCulture);
                        DateTimeOffset dlUtc = _timeProvider.GetUtcNow();

                        var store = GetSqliteStore(createIfMissing: true);
                        if (store is not null)
                        {
                            if (downloadCts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableSpanshFactionsDump)
                            {
                                _lastMessage = Loc("spanshFactionsCancelledMsg");
                                resultMsg = _lastMessage;
                            }
                            else
                            {
                                store.ReplaceAllFactions(records, etag, lastMod, dlUtc, presenceCount);
                                lock (_metaLock)
                                {
                                    _cachedMeta = null;
                                    _metaLoaded = false;
                                }
                                DeleteLegacyFilesBestEffort();
                                Interlocked.Exchange(ref _lastManualDownloadTicks, _timeProvider.GetUtcNow().UtcTicks);
                                _lastMessage = LocFmt("spanshFactionsIndexedFmt", records.Count.ToString("N0", CultureInfo.InvariantCulture));
                                success = true;
                                resultMsg = _lastMessage;
                            }
                        }
                        else
                        {
                            var pendingMeta = new DumpMetadata(etag, lastMod, dlUtc, records.Count, presenceCount, 0);
                            long indexBytes = await WriteCompactIndexAndMetadataAsync(records, pendingMeta, downloadCts.Token).ConfigureAwait(false);
                            if (indexBytes < 0)
                            {
                                _lastMessage = Loc("spanshFactionsCancelledMsg");
                                resultMsg = _lastMessage;
                            }
                            else
                            {
                                Interlocked.Exchange(ref _lastManualDownloadTicks, _timeProvider.GetUtcNow().UtcTicks);
                                _lastMessage = LocFmt("spanshFactionsIndexedFmt", records.Count.ToString("N0", CultureInfo.InvariantCulture));
                                success = true;
                                resultMsg = _lastMessage;
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _lifetimeToken.IsCancellationRequested || (downloadCts?.IsCancellationRequested ?? false))
        {
            _lastMessage = Loc("spanshFactionsCancelledMsg");
            resultMsg = _lastMessage;
        }
        catch (ObjectDisposedException)
        {
            _lastMessage = Loc("spanshFactionsCancelledMsg");
            resultMsg = _lastMessage;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException or IOException or UnauthorizedAccessException or UriFormatException or OperationCanceledException or Microsoft.Data.Sqlite.SqliteException)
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
            return [];

        string q = (query ?? "").Trim();
        if (string.IsNullOrWhiteSpace(q))
            return [];

        var store = EnsureSqliteIndexReady();
        if (store is null)
            return [];

        var sqlMeta = store.GetFactionsMeta();
        string updatedDisplay = sqlMeta?.DownloadedAtUtc is { } dt
            ? dt.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.InvariantCulture)
            : "Spansh Dump";

        try
        {
            return store.SearchFactions(q, maxResults, updatedDisplay);
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppDiagnosticsLogger.Warn("Spansh.Factions", $"SQLite FTS5 faction search failed: {ex.Message}");
            return [];
        }
    }

    public SpanshFactionRecord? FindFaction(string name)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableSpanshFactionsDump)
            return null;

        string clean = (name ?? "").Trim();
        if (string.IsNullOrWhiteSpace(clean))
            return null;

        var store = EnsureSqliteIndexReady();
        if (store is null)
            return null;

        try
        {
            return store.FindFaction(clean);
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppDiagnosticsLogger.Warn("Spansh.Factions", $"SQLite faction lookup failed: {ex.Message}");
            return null;
        }
    }

    public List<EliteBgsFactionWatchItem> BuildWatchlistFallbackItems(IReadOnlyCollection<string> factionNames)
    {
        var result = new List<EliteBgsFactionWatchItem>();
        if (Volatile.Read(ref _disposed) != 0 ||
            !_configService.Current.EnableSpanshFactionsDump ||
            factionNames.Count == 0)
        {
            return result;
        }

        var store = EnsureSqliteIndexReady();
        if (store is null)
            return result;

        try
        {
            var matched = store.FindFactionsByExactNames(factionNames);
            DateTimeOffset updatedAt = store.GetFactionsMeta()?.DownloadedAtUtc ?? _timeProvider.GetUtcNow();
            foreach (string rawName in factionNames)
            {
                string clean = (rawName ?? "").Trim();
                if (string.IsNullOrWhiteSpace(clean) || !matched.TryGetValue(clean, out var record))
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
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppDiagnosticsLogger.Warn("Spansh.Factions", $"SQLite watchlist fallback query failed: {ex.Message}");
        }
        return result;
    }

    public void ClearIndex()
    {
        CancellationTokenSource? toCancel;
        lock (_indexLock)
            toCancel = _activeDownloadCts;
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
                    GetSqliteStore(createIfMissing: false)?.ClearFactions();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                {
                    AppDiagnosticsLogger.Warn("Spansh.Factions", $"Failed to clear SQLite factions store: {ex.Message}");
                }
                DeleteLegacyFilesBestEffort();
            }
        }

        _lastMessage = "";
        RaiseStatusChanged();
    }

    private void DeleteLegacyFilesBestEffort()
    {
        try
        {
            if (JournalEventHelpers.HasReparsePointInPath(_cacheDir))
                return;
            if (!JournalEventHelpers.HasReparsePointInPath(_indexPath) && File.Exists(_indexPath))
                File.Delete(_indexPath);
            if (!JournalEventHelpers.HasReparsePointInPath(_metaPath) && File.Exists(_metaPath))
                File.Delete(_metaPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppDiagnosticsLogger.Warn("Spansh.Factions", $"Failed to remove legacy factions dump files: {ex.Message}");
        }
    }

    private SpanshSqliteCacheStore? EnsureSqliteIndexReady()
    {
        var existingStore = GetSqliteStore(createIfMissing: false);
        if (existingStore is not null && existingStore.GetFactionsMeta() is { FactionCount: > 0 })
            return existingStore;

        if (JournalEventHelpers.HasReparsePointInPath(_cacheDir) ||
            JournalEventHelpers.HasReparsePointInPath(_indexPath) ||
            !File.Exists(_indexPath))
            return null;

        // Transparently migrate legacy factions-index.json.gz into SQLite FTS5 while honoring size caps.
        lock (_indexLoadLock)
        {
            existingStore = GetSqliteStore(createIfMissing: false);
            if (existingStore is not null && existingStore.GetFactionsMeta() is { FactionCount: > 0 })
                return existingStore;

            if (JournalEventHelpers.HasReparsePointInPath(_cacheDir) ||
                JournalEventHelpers.HasReparsePointInPath(_indexPath) ||
                !File.Exists(_indexPath))
                return null;

            try
            {
                using var fileStream = new FileStream(_indexPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 32 * 1024);
                using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress, leaveOpen: true);
                long maxLocalBytes = MaxLocalIndexDecompressedBytesOverride ?? MaxLocalIndexDecompressedBytes;
                using var boundedDecompressed = new BoundedTimeoutStream(gzipStream, maxLocalBytes, TimeSpan.Zero, CancellationToken.None, leaveOpen: true);
                var loaded = JsonSerializer.Deserialize<List<SpanshFactionRecord>>(boundedDecompressed, JsonOptions);
                if (loaded is null || loaded.Count == 0)
                    return null;

                var cleanRecords = new List<SpanshFactionRecord>(loaded.Count);
                var seen = new HashSet<string>(loaded.Count, StringComparer.OrdinalIgnoreCase);
                int presenceCount = 0;
                foreach (var r in loaded)
                {
                    if (r is null || string.IsNullOrWhiteSpace(r.Name) || !seen.Add(r.Name))
                        continue;

                    r.Systems = r.Systems is { Count: > 0 }
                        ? r.Systems.Where(static s => s is not null && !string.IsNullOrWhiteSpace(s.SystemName)).ToList()
                        : [];
                    presenceCount += r.Systems.Count;
                    cleanRecords.Add(r);
                }

                if (cleanRecords.Count == 0)
                    return null;

                var meta = ReadMetadata();
                var store = GetSqliteStore(createIfMissing: true);
                if (store is null || Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableSpanshFactionsDump)
                    return null;

                store.ReplaceAllFactions(cleanRecords, meta?.ETag, meta?.LastModified, meta?.DownloadedAtUtc, presenceCount);
                DeleteLegacyFilesBestEffort();
                return store;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or Microsoft.Data.Sqlite.SqliteException)
            {
                AppDiagnosticsLogger.Warn("Spansh.Factions", $"Failed to migrate legacy factions index to SQLite: {ex.Message}");
                return null;
            }
        }
    }

    private async Task<long> WriteCompactIndexAndMetadataAsync(List<SpanshFactionRecord> records, DumpMetadata pendingMeta, CancellationToken ct)
    {
        if (JournalEventHelpers.HasReparsePointInPath(_cacheDir) ||
            JournalEventHelpers.HasReparsePointInPath(_indexPath) ||
            JournalEventHelpers.HasReparsePointInPath(_metaPath))
            return -1;

        Directory.CreateDirectory(_cacheDir);
        string tmpIndexPath = _indexPath + $".{Guid.NewGuid():N}.tmp";
        string tmpMetaPath = _metaPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            long indexBytes;
            await using (var fs = new FileStream(tmpIndexPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 32 * 1024, FileOptions.Asynchronous))
            {
                await using (var gz = new GZipStream(fs, CompressionLevel.Fastest, leaveOpen: true))
                {
                    await JsonSerializer.SerializeAsync(gz, records, JsonOptions, ct).ConfigureAwait(false);
                    await gz.FlushAsync(ct).ConfigureAwait(false);
                }
                await fs.FlushAsync(ct).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
                indexBytes = fs.Length;
            }
            var finalMeta = pendingMeta with { IndexSizeBytes = indexBytes };
            byte[] metaBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(finalMeta, JsonOptions));
            await using (var mfs = new FileStream(tmpMetaPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await mfs.WriteAsync(metaBytes, ct).ConfigureAwait(false);
                await mfs.FlushAsync(ct).ConfigureAwait(false);
                mfs.Flush(flushToDisk: true);
            }

            lock (_indexLoadLock)
            {
                lock (_metaLock)
                {
                    if (ct.IsCancellationRequested ||
                        Volatile.Read(ref _disposed) != 0 ||
                        !_configService.Current.EnableSpanshFactionsDump ||
                        JournalEventHelpers.HasReparsePointInPath(_cacheDir) ||
                        JournalEventHelpers.HasReparsePointInPath(_indexPath) ||
                        JournalEventHelpers.HasReparsePointInPath(_metaPath))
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
            if (JournalEventHelpers.HasReparsePointInPath(_cacheDir) ||
                JournalEventHelpers.HasReparsePointInPath(_metaPath) ||
                !File.Exists(_metaPath))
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

        if (JournalEventHelpers.HasReparsePointInPath(_cacheDir) ||
            JournalEventHelpers.HasReparsePointInPath(_metaPath))
            return false;

        Directory.CreateDirectory(_cacheDir);
        string tmpPath = _metaPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            byte[] metaBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(meta, JsonOptions));
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(metaBytes);
                fs.Flush(flushToDisk: true);
            }
            lock (_metaLock)
            {
                if (ct.IsCancellationRequested ||
                    Volatile.Read(ref _disposed) != 0 ||
                    !_configService.Current.EnableSpanshFactionsDump ||
                    JournalEventHelpers.HasReparsePointInPath(_cacheDir) ||
                    JournalEventHelpers.HasReparsePointInPath(_metaPath))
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
        lock (_sqliteLock)
        {
            _sqliteStore?.Dispose();
            _sqliteStore = null;
        }
        _httpClient.Dispose();
    }
}
