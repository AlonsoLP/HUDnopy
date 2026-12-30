// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Integrations/SpanshSystemDataService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Spansh API client for system intel, route plotting, trade, mining rings, and station search.
// -----------------------------------------------------------------------------

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using HUDnopy.Localization;
using HUDnopy.Models;
using HUDnopy.Storage.Caches;

namespace HUDnopy.Services;

/// <summary>
/// Spansh API client for system intel, route plotting, trade, mining rings, and station search.
/// </summary>
public sealed partial class SpanshSystemDataService : IDisposable
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(6);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan StaticSearchCacheTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan DynamicSearchCacheTtl = TimeSpan.FromMinutes(5);
    private const int MaxDisplayedRecords = 100;
    private const int MaxMemoryCachedSystems = 20;
    private const int MaxDiskCachedSystems = 500;
    private const long MaxDiskCacheBytes = 50L * 1024 * 1024;
    private const long MaxCachedSnapshotBytes = 25L * 1024 * 1024;
    private const int MaxSearchCacheEntries = 128;
    private static readonly JsonSerializerOptions SharedJsonOptions = HttpClientHeaderDefaults.CaseInsensitiveJsonOptions;

    private sealed record CachedSearchEntry(object Payload, string Message, DateTimeOffset ExpiresAtUtc);
    private sealed record EvaluateFastPath(string Address, long ValidUntilUtcTicks);

    public bool IsEnabled => _configService.Current.EnableSpanshSystemData && Volatile.Read(ref _disposed) == 0;

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly TimeProvider _timeProvider;
    private readonly HttpClient _httpClient;
    private readonly string _cacheDir;
    private readonly string _systemsCacheDir;
    private readonly string _legacyCachePath;
    private readonly Lock _sync = new();
    private readonly Lock _publishGate = new();
    private readonly Lock _cacheLock = new();
    private readonly Lock _sqliteLock = new();
    private SpanshSqliteCacheStore? _sqliteStore;
    private bool _sqliteUnavailable;
    private readonly Dictionary<ulong, (SpanshSystemSnapshot Snapshot, DateTimeOffset LastUsedUtc)> _memorySystemCache = new();
    private readonly Dictionary<string, ulong> _systemNameToId64 = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _systemNameLruOrder = new();
    private readonly ConcurrentDictionary<string, CachedSearchEntry> _searchCache = new(StringComparer.Ordinal);
    private int _searchCachePruneLock;
    private int _cacheGeneration;
    private long _rateLimitCooldownUntilTicks;
    private bool _isPublishing;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _lifetimeToken;
    private CancellationTokenSource? _activeRequest;
    private ulong? _activeId64;
    private DateTimeOffset _retryAfterUtc;
    private long _publishSequence;
    private long _lastPublishedSequence;
    private volatile SpanshSystemDataState _state = new(
        SpanshSystemDataStatus.Disabled, null, false);
    private volatile EvaluateFastPath? _evaluateFastPath;
    private int _hasActiveRequest;
    private int _disposed;

    public event Action<SpanshSystemDataState>? StateChanged;

    public SpanshSystemDataState State => _state;

    public SpanshSystemDataService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        TimeProvider? timeProvider = null,
        string? cacheDirectory = null)
    {
        _configService = configService;
        _fileWatcher = fileWatcher;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _lifetimeToken = _disposeCts.Token;
        _httpClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(20), allowAutoRedirect: false);
        _cacheDir = string.IsNullOrWhiteSpace(cacheDirectory)
            ? HttpClientHeaderDefaults.GetLocalDataPath("Spansh")
            : cacheDirectory;
        _systemsCacheDir = Path.Combine(_cacheDir, "systems");
        _legacyCachePath = Path.Combine(_cacheDir, "current-system.json");

        _configService.ConfigChanged += OnConfigChanged;
        _fileWatcher.StateUpdated += OnShipStateUpdated;
        Evaluate(_fileWatcher.State, bypassFastPath: true);
    }

    private string SpanshLoc(string key)
    {
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;
        return SettingsTranslations.ForLanguage(lang)[key];
    }

    private void OnConfigChanged(AppConfig config) => Evaluate(_fileWatcher.State, bypassFastPath: true);

    private void OnShipStateUpdated(ShipState state) => Evaluate(state, bypassFastPath: false);

    private void SetActiveRequestLocked(CancellationTokenSource? request)
    {
        _activeRequest = request;
        Volatile.Write(ref _hasActiveRequest, request is not null ? 1 : 0);
    }

    private void InvalidateEvaluateFastPathLocked() => _evaluateFastPath = null;

    private void SetEvaluateFastPathLocked(string? systemAddress, long validUntilUtcTicks) =>
        _evaluateFastPath = string.IsNullOrEmpty(systemAddress)
            ? null
            : new EvaluateFastPath(systemAddress, validUntilUtcTicks);

    private void Evaluate(ShipState shipState, bool bypassFastPath = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (!bypassFastPath)
        {
            if (!_configService.Current.EnableSpanshSystemData)
            {
                var curState = _state;
                if (curState.Status == SpanshSystemDataStatus.Disabled &&
                    curState.Snapshot is null &&
                    Volatile.Read(ref _hasActiveRequest) == 0)
                {
                    return;
                }
            }
            else if (!_fileWatcher.IsReplayMode)
            {
                string? addr = shipState.SystemAddress;
                if (!string.IsNullOrEmpty(addr) &&
                    _evaluateFastPath is { } fp &&
                    string.Equals(addr, fp.Address, StringComparison.Ordinal) &&
                    (fp.ValidUntilUtcTicks == long.MaxValue ||
                     (fp.ValidUntilUtcTicks > 0 && _timeProvider.GetUtcNow().UtcTicks < fp.ValidUntilUtcTicks)))
                {
                    return;
                }
            }
        }

        CancellationTokenSource? requestToCancel = null;
        CancellationTokenSource? requestToStart = null;
        long? seqToPublish = null;
        ulong id64 = 0;
        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            SpanshSystemDataState? changedState = null;
            if (!_configService.Current.EnableSpanshSystemData)
            {
                requestToCancel = _activeRequest;
                SetActiveRequestLocked(null);
                _activeId64 = null;
                _retryAfterUtc = default;
                InvalidateEvaluateFastPathLocked();
                ClearInMemoryCaches();
                if (_state.Status != SpanshSystemDataStatus.Disabled || _state.Snapshot is not null)
                    changedState = new(SpanshSystemDataStatus.Disabled, null, false);
            }
            else if (_fileWatcher.IsReplayMode)
            {
                requestToCancel = _activeRequest;
                SetActiveRequestLocked(null);
                _activeId64 = null;
                InvalidateEvaluateFastPathLocked();
                if (_state.Status == SpanshSystemDataStatus.Loading)
                {
                    changedState = _state.Snapshot is not null
                        ? new(SpanshSystemDataStatus.Ready, _state.Snapshot, _state.IsStale)
                        : new(SpanshSystemDataStatus.WaitingForSystem, null, false);
                }
            }
            else if (!ulong.TryParse(shipState.SystemAddress, NumberStyles.None, CultureInfo.InvariantCulture, out id64))
            {
                requestToCancel = _activeRequest;
                SetActiveRequestLocked(null);
                _activeId64 = null;
                _retryAfterUtc = default;
                InvalidateEvaluateFastPathLocked();
                if (_state.Status != SpanshSystemDataStatus.WaitingForSystem || _state.Snapshot is not null)
                    changedState = new(SpanshSystemDataStatus.WaitingForSystem, null, false);
            }
            else
            {
                bool systemChanged = _activeId64 != id64;
                bool requestInProgress = _activeRequest is not null;
                bool cacheIsFresh = _state.Snapshot is { } current &&
                    current.Id64 == id64 &&
                    now - current.FetchedAtUtc < CacheLifetime &&
                    !_state.IsStale;

                if (!systemChanged &&
                    (requestInProgress || cacheIsFresh || now < _retryAfterUtc))
                {
                    long validUntil = requestInProgress
                        ? long.MaxValue
                        : Math.Max(
                            cacheIsFresh ? (_state.Snapshot!.FetchedAtUtc + CacheLifetime).UtcTicks : 0,
                            now < _retryAfterUtc ? _retryAfterUtc.UtcTicks : 0);
                    SetEvaluateFastPathLocked(shipState.SystemAddress, validUntil);
                    return;
                }

                requestToCancel = _activeRequest;
                _activeId64 = id64;
                _retryAfterUtc = default;
                SpanshSystemSnapshot? cached = _state.Snapshot is { } existing && existing.Id64 == id64
                    ? existing
                    : null;
                bool isStale = cached is not null && now - cached.FetchedAtUtc >= CacheLifetime;
                requestToStart = new CancellationTokenSource();
                SetActiveRequestLocked(requestToStart);
                SetEvaluateFastPathLocked(shipState.SystemAddress, long.MaxValue);
                changedState = new(
                    SpanshSystemDataStatus.Loading,
                    cached,
                    isStale);
            }

            if (changedState is not null)
            {
                _state = changedState;
                seqToPublish = ++_publishSequence;
            }
        }

        if (requestToCancel is not null)
        {
            try { requestToCancel.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (seqToPublish.HasValue)
            PublishOrderedState();
        if (requestToStart is not null)
            _ = Task.Run(() => LoadSystemAsync(id64, requestToStart));
    }

    private async Task LoadSystemAsync(ulong id64, CancellationTokenSource request)
    {
        CancellationToken cancellationToken = request.Token;
        int startCacheGen = Volatile.Read(ref _cacheGeneration);
        try
        {
            SpanshSystemSnapshot? cached = await ReadCacheAsync(id64, startCacheGen, cancellationToken).ConfigureAwait(false);
            if (cached is not null)
            {
                bool isStale = _timeProvider.GetUtcNow() - cached.FetchedAtUtc >= CacheLifetime;
                if (!isStale)
                {
                    PublishIfCurrent(id64, request, new(
                        SpanshSystemDataStatus.Ready, cached, false));
                    return;
                }

                PublishIfCurrent(id64, request, new(
                    SpanshSystemDataStatus.Loading, cached, true));
            }

            using var response = await _httpClient.GetAsync(
                $"https://spansh.co.uk/api/dump/{id64}",
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var dump = await HttpClientHeaderDefaults.ReadBoundedDeserializeAsync<SpanshApiDump>(
                response.Content, 25 * 1024 * 1024, SharedJsonOptions, cancellationToken).ConfigureAwait(false);
            if (dump?.System is null ||
                dump.System.Id64.HasValue && dump.System.Id64.Value != id64)
                throw new InvalidDataException("Spansh returned a system dump with a mismatched ID64.");

            SpanshSystemSnapshot snapshot = CreateSnapshot(dump.System, id64, _timeProvider.GetUtcNow());
            await EnrichSnapshotWithEdsmStationsAsync(snapshot, cancellationToken).ConfigureAwait(false);
            await WriteCacheAsync(snapshot, startCacheGen, cancellationToken).ConfigureAwait(false);
            PublishIfCurrent(id64, request, new(
                SpanshSystemDataStatus.Ready, snapshot, false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or
                                   JsonException or IOException or InvalidDataException)
        {
            AppDiagnosticsLogger.ExternalFailure("Spansh", $"System lookup failed for {id64}", ex);
            SpanshSystemDataState current = State;
            SpanshSystemDataState failedState = current.Snapshot is { } snapshot && snapshot.Id64 == id64
                ? new(SpanshSystemDataStatus.Ready, snapshot, true)
                : new(SpanshSystemDataStatus.Error, null, false);
            PublishIfCurrent(id64, request, failedState);
            lock (_sync)
            {
                if (ReferenceEquals(_activeRequest, request))
                {
                    _retryAfterUtc = _timeProvider.GetUtcNow() + RetryDelay;
                    SetEvaluateFastPathLocked(id64.ToString(CultureInfo.InvariantCulture), _retryAfterUtc.UtcTicks);
                }
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Error("Spansh", $"Unexpected error loading system {id64}.", ex);
            SpanshSystemDataState current = State;
            SpanshSystemDataState failedState = current.Snapshot is { } snapshot && snapshot.Id64 == id64
                ? new(SpanshSystemDataStatus.Ready, snapshot, true)
                : new(SpanshSystemDataStatus.Error, null, false);
            PublishIfCurrent(id64, request, failedState);
            lock (_sync)
            {
                if (ReferenceEquals(_activeRequest, request))
                {
                    _retryAfterUtc = _timeProvider.GetUtcNow() + RetryDelay;
                    SetEvaluateFastPathLocked(id64.ToString(CultureInfo.InvariantCulture), _retryAfterUtc.UtcTicks);
                }
            }
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_activeRequest, request))
                {
                    SetActiveRequestLocked(null);
                    if (_evaluateFastPath?.ValidUntilUtcTicks == long.MaxValue)
                        InvalidateEvaluateFastPathLocked();
                }
            }
            request.Dispose();
        }
    }

    private bool PublishIfCurrent(
        ulong id64,
        CancellationTokenSource request,
        SpanshSystemDataState state)
    {
        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                _fileWatcher.IsReplayMode ||
                !_configService.Current.EnableSpanshSystemData ||
                _activeId64 != id64 ||
                !ReferenceEquals(_activeRequest, request))
                return false;
            _state = state;
            if (state.Status == SpanshSystemDataStatus.Ready && !state.IsStale && state.Snapshot is { } snap)
                SetEvaluateFastPathLocked(snap.Id64.ToString(CultureInfo.InvariantCulture), (snap.FetchedAtUtc + CacheLifetime).UtcTicks);
            else
                InvalidateEvaluateFastPathLocked();
            ++_publishSequence;
        }

        PublishOrderedState();
        return true;
    }

    private void PublishOrderedState()
    {
        lock (_publishGate)
        {
            if (_isPublishing)
                return;
            _isPublishing = true;
        }

        try
        {
            while (true)
            {
                SpanshSystemDataState snapshot;
                lock (_publishGate)
                {
                    lock (_sync)
                    {
                        if (Volatile.Read(ref _disposed) != 0 ||
                            _publishSequence <= _lastPublishedSequence)
                        {
                            _isPublishing = false;
                            return;
                        }

                        snapshot = _state;
                        _lastPublishedSequence = _publishSequence;
                    }
                }

                // Invoke external subscribers and telemetry updates outside all locks.
                if (snapshot.Status is SpanshSystemDataStatus.Disabled or SpanshSystemDataStatus.WaitingForSystem)
                    _fileWatcher.SyncSpanshSystemBodies(null);
                else if (snapshot.Status == SpanshSystemDataStatus.Ready && snapshot.Snapshot is not null)
                    _fileWatcher.SyncSpanshSystemBodies(snapshot.Snapshot);

                RaiseStateChanged(snapshot);
            }
        }
        finally
        {
            lock (_publishGate)
                _isPublishing = false;
        }
    }

    private void RaiseStateChanged(SpanshSystemDataState snapshot)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        foreach (var handler in Delegate.EnumerateInvocationList(StateChanged))
        {
            try
            {
                handler.Invoke(snapshot);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("Spansh", $"StateChanged handler failed: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
            }
        }
    }

    private const int CurrentCacheSchemaVersion = 3;

    private string GetSystemCachePath(ulong id64) => Path.Combine(_systemsCacheDir, $"{id64}.json.gz");

    private void ClearInMemoryCaches()
    {
        lock (_cacheLock)
        {
            Interlocked.Increment(ref _cacheGeneration);
            _memorySystemCache.Clear();
            _systemNameToId64.Clear();
            _systemNameLruOrder.Clear();
        }
        _searchCache.Clear();
        _routeSpanshCache.Clear();
    }

    private void StoreMemorySystemCache(SpanshSystemSnapshot snapshot, int expectedCacheGen)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_cacheLock)
        {
            if (!IsEnabled || Volatile.Read(ref _cacheGeneration) != expectedCacheGen)
                return;
            _memorySystemCache[snapshot.Id64] = (snapshot, now);
            if (!string.IsNullOrWhiteSpace(snapshot.Name))
            {
                string trimmedName = snapshot.Name.Trim();
                bool isNew = !_systemNameToId64.ContainsKey(trimmedName);
                _systemNameToId64[trimmedName] = snapshot.Id64;
                if (isNew)
                    _systemNameLruOrder.Enqueue(trimmedName);
                while (_systemNameToId64.Count > MaxDiskCachedSystems && _systemNameLruOrder.Count > 0)
                {
                    string oldestName = _systemNameLruOrder.Dequeue();
                    _systemNameToId64.Remove(oldestName);
                }
            }

            while (_memorySystemCache.Count > MaxMemoryCachedSystems)
            {
                bool found = false;
                ulong oldestId = 0;
                DateTimeOffset oldestTs = DateTimeOffset.MaxValue;
                foreach (var kv in _memorySystemCache)
                {
                    if (!found || kv.Value.LastUsedUtc < oldestTs)
                    {
                        found = true;
                        oldestTs = kv.Value.LastUsedUtc;
                        oldestId = kv.Key;
                    }
                }
                if (!found || !_memorySystemCache.Remove(oldestId))
                    break;
            }
        }
    }

    /// <summary>
    /// Lazily opens the SQLite cache store so zero database files are created while Spansh is disabled.
    /// </summary>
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
                AppDiagnosticsLogger.Warn("Spansh.Cache", $"Failed to initialize SQLite cache store: {ex.Message}");
                return null;
            }
        }
    }

    /// <summary>
    /// Returns the number of cached system entries, total payload bytes, and cached search query count.
    /// </summary>
    public (int SystemCount, long TotalBytes, int SearchCacheCount) GetCacheStats()
    {
        int count = 0;
        long totalBytes = 0;
        try
        {
            var store = GetSqliteStore(createIfMissing: false);
            if (store is not null)
            {
                var (sqlCount, sqlBytes) = store.GetSystemCacheStats();
                count += sqlCount;
                totalBytes += sqlBytes;
            }
            if (!JournalEventHelpers.HasReparsePointInPath(_systemsCacheDir) && Directory.Exists(_systemsCacheDir))
            {
                foreach (var fi in new DirectoryInfo(_systemsCacheDir).EnumerateFiles("*.json.gz"))
                {
                    if (JournalEventHelpers.HasReparsePointInPath(fi.FullName))
                        continue;
                    count++;
                    totalBytes += fi.Length;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppDiagnosticsLogger.Warn("Spansh.Cache", $"Failed to inspect Spansh cache store: {ex.Message}");
        }
        return (count, totalBytes, _searchCache.Count);
    }

    /// <summary>
    /// Clears all in-memory, SQLite, and legacy disk-persisted Spansh system and search caches.
    /// </summary>
    public void ClearCache()
    {
        CancellationTokenSource? requestToCancel;
        long? seqToPublish = null;
        ClearInMemoryCaches();
        lock (_sync)
        {
            requestToCancel = _activeRequest;
            SetActiveRequestLocked(null);
            _activeId64 = null;
            _retryAfterUtc = default;
            InvalidateEvaluateFastPathLocked();
            var targetStatus = _configService.Current.EnableSpanshSystemData
                ? SpanshSystemDataStatus.WaitingForSystem
                : SpanshSystemDataStatus.Disabled;
            if (_state.Status != targetStatus || _state.Snapshot is not null || _state.IsStale)
            {
                _state = new(targetStatus, null, false);
                seqToPublish = ++_publishSequence;
            }
        }
        if (requestToCancel is not null)
        {
            try { requestToCancel.Cancel(); } catch (ObjectDisposedException) { }
        }
        try
        {
            GetSqliteStore(createIfMissing: false)?.ClearSystems();
            if (!JournalEventHelpers.HasReparsePointInPath(_systemsCacheDir) && Directory.Exists(_systemsCacheDir))
            {
                foreach (string file in Directory.EnumerateFiles(_systemsCacheDir, "*.json.gz"))
                {
                    if (JournalEventHelpers.HasReparsePointInPath(file))
                        continue;
                    try { File.Delete(file); } catch { }
                }
            }
            if (!JournalEventHelpers.HasReparsePointInPath(_legacyCachePath) && File.Exists(_legacyCachePath))
            {
                try { File.Delete(_legacyCachePath); } catch { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppDiagnosticsLogger.Warn("Spansh.Cache", $"Failed to clear Spansh disk cache: {ex.Message}");
        }
        if (seqToPublish.HasValue)
            PublishOrderedState();
    }

    private sealed class BoundedCacheReadStream(Stream inner, long maxBytes) : Stream
    {
        private long _bytesRead;
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _bytesRead; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = inner.Read(buffer, offset, count);
            if (read > 0 && (_bytesRead += read) > maxBytes)
                throw new InvalidDataException($"Spansh cache exceeded max allowed size ({maxBytes} bytes).");
            return read;
        }
        public override int Read(Span<byte> buffer)
        {
            int read = inner.Read(buffer);
            if (read > 0 && (_bytesRead += read) > maxBytes)
                throw new InvalidDataException($"Spansh cache exceeded max allowed size ({maxBytes} bytes).");
            return read;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read > 0 && (_bytesRead += read) > maxBytes)
                throw new InvalidDataException($"Spansh cache exceeded max allowed size ({maxBytes} bytes).");
            return read;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private async Task<SpanshSystemSnapshot?> ReadCacheAsync(ulong id64, int expectedCacheGen, CancellationToken cancellationToken)
    {
        lock (_cacheLock)
        {
            if (_memorySystemCache.TryGetValue(id64, out var memEntry) &&
                memEntry.Snapshot.SchemaVersion >= CurrentCacheSchemaVersion)
            {
                _memorySystemCache[id64] = (memEntry.Snapshot, _timeProvider.GetUtcNow());
                return memEntry.Snapshot;
            }
        }

        // L2 SQLite cache lookup
        try
        {
            var store = GetSqliteStore(createIfMissing: false);
            if (store is not null && store.TryGetSystem(id64, out byte[] gzBytes))
            {
                await using var ms = new MemoryStream(gzBytes, writable: false);
                await using var gzipStream = new GZipStream(ms, CompressionMode.Decompress);
                await using var boundedStream = new BoundedCacheReadStream(gzipStream, MaxCachedSnapshotBytes);
                SpanshSystemSnapshot? sqlSnap = await JsonSerializer.DeserializeAsync<SpanshSystemSnapshot>(
                    boundedStream, SharedJsonOptions, cancellationToken).ConfigureAwait(false);
                if (IsValidCachedSnapshot(sqlSnap, id64))
                {
                    if (!cancellationToken.IsCancellationRequested && IsEnabled && Volatile.Read(ref _cacheGeneration) == expectedCacheGen)
                        StoreMemorySystemCache(sqlSnap, expectedCacheGen);
                    return sqlSnap;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppDiagnosticsLogger.Warn("Spansh.Cache", $"SQLite system cache could not be read for {id64}: {ex.Message}");
        }

        // Legacy .json.gz fallback with transparent migration into SQLite
        string path = GetSystemCachePath(id64);
        if (!JournalEventHelpers.HasReparsePointInPath(_systemsCacheDir) &&
            !JournalEventHelpers.HasReparsePointInPath(path) &&
            File.Exists(path))
        {
            try
            {
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > 0 && fi.Length <= MaxDiskCacheBytes)
                {
                    byte[] gzBytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                    await using var ms = new MemoryStream(gzBytes, writable: false);
                    await using var gzipStream = new GZipStream(ms, CompressionMode.Decompress);
                    await using var boundedStream = new BoundedCacheReadStream(gzipStream, MaxCachedSnapshotBytes);
                    SpanshSystemSnapshot? snapshot = await JsonSerializer.DeserializeAsync<SpanshSystemSnapshot>(
                        boundedStream, SharedJsonOptions, cancellationToken).ConfigureAwait(false);
                    if (IsValidCachedSnapshot(snapshot, id64))
                    {
                        if (!cancellationToken.IsCancellationRequested && IsEnabled && Volatile.Read(ref _cacheGeneration) == expectedCacheGen)
                        {
                            StoreMemorySystemCache(snapshot, expectedCacheGen);
                            try
                            {
                                GetSqliteStore(createIfMissing: true)?.UpsertSystem(
                                    snapshot.Id64, snapshot.Name, snapshot.SchemaVersion, snapshot.FetchedAtUtc, gzBytes,
                                    MaxDiskCachedSystems, MaxDiskCacheBytes);
                                if (!JournalEventHelpers.HasReparsePointInPath(path))
                                    File.Delete(path);
                            }
                            catch { }
                        }
                        return snapshot;
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                AppDiagnosticsLogger.Warn("Spansh.Cache", $"GZip system cache could not be read for {id64}: {ex.Message}");
            }
        }

        if (!JournalEventHelpers.HasReparsePointInPath(_legacyCachePath) && File.Exists(_legacyCachePath))
        {
            try
            {
                await using var stream = new FileStream(
                    _legacyCachePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                    16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (stream.Length <= MaxCachedSnapshotBytes)
                {
                    await using var boundedStream = new BoundedCacheReadStream(stream, MaxCachedSnapshotBytes);
                    SpanshSystemSnapshot? legacy = await JsonSerializer.DeserializeAsync<SpanshSystemSnapshot>(
                        boundedStream, SharedJsonOptions, cancellationToken).ConfigureAwait(false);
                    if (IsValidCachedSnapshot(legacy, id64))
                    {
                        if (!cancellationToken.IsCancellationRequested && IsEnabled && Volatile.Read(ref _cacheGeneration) == expectedCacheGen)
                            await WriteCacheAsync(legacy, expectedCacheGen, cancellationToken).ConfigureAwait(false);
                        return legacy;
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                AppDiagnosticsLogger.Warn("Spansh.Cache", $"Legacy cache could not be read: {ex.Message}");
            }
        }

        return null;
    }

    private async Task WriteCacheAsync(SpanshSystemSnapshot snapshot, int expectedCacheGen, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested ||
            Volatile.Read(ref _disposed) != 0 ||
            !_configService.Current.EnableSpanshSystemData ||
            Volatile.Read(ref _cacheGeneration) != expectedCacheGen)
        {
            return;
        }

        StoreMemorySystemCache(snapshot, expectedCacheGen);
        try
        {
            byte[] gzBytes;
            using (var ms = new MemoryStream())
            {
                await using (var gzipStream = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                {
                    await JsonSerializer.SerializeAsync(gzipStream, snapshot, SharedJsonOptions, cancellationToken).ConfigureAwait(false);
                    await gzipStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
                gzBytes = ms.ToArray();
            }

            if (cancellationToken.IsCancellationRequested ||
                Volatile.Read(ref _disposed) != 0 ||
                !_configService.Current.EnableSpanshSystemData ||
                Volatile.Read(ref _cacheGeneration) != expectedCacheGen)
            {
                return;
            }

            var store = GetSqliteStore(createIfMissing: true);
            if (store is not null)
            {
                store.UpsertSystem(
                    snapshot.Id64,
                    snapshot.Name,
                    snapshot.SchemaVersion,
                    snapshot.FetchedAtUtc,
                    gzBytes,
                    MaxDiskCachedSystems,
                    MaxDiskCacheBytes);
                if (!JournalEventHelpers.HasReparsePointInPath(_legacyCachePath) && File.Exists(_legacyCachePath))
                {
                    try { File.Delete(_legacyCachePath); } catch { }
                }
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppDiagnosticsLogger.Warn("Spansh.Cache", $"SQLite cache write failed: {ex.Message}");
        }

        // Fallback to legacy per-file GZip cache if SQLite is unavailable
        string targetPath = GetSystemCachePath(snapshot.Id64);
        string temporaryPath = targetPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            if (JournalEventHelpers.HasReparsePointInPath(_systemsCacheDir) ||
                JournalEventHelpers.HasReparsePointInPath(targetPath))
            {
                return;
            }
            Directory.CreateDirectory(_systemsCacheDir);
            await using (var fileStream = new FileStream(
                temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await using (var gzipStream = new GZipStream(fileStream, CompressionLevel.Fastest, leaveOpen: true))
                {
                    await JsonSerializer.SerializeAsync(gzipStream, snapshot, SharedJsonOptions, cancellationToken).ConfigureAwait(false);
                    await gzipStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
                await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                fileStream.Flush(flushToDisk: true);
            }
            if (cancellationToken.IsCancellationRequested ||
                Volatile.Read(ref _disposed) != 0 ||
                !_configService.Current.EnableSpanshSystemData ||
                Volatile.Read(ref _cacheGeneration) != expectedCacheGen)
            {
                return;
            }
            if (JournalEventHelpers.HasReparsePointInPath(_systemsCacheDir) ||
                JournalEventHelpers.HasReparsePointInPath(targetPath))
            {
                return;
            }
            File.Move(temporaryPath, targetPath, overwrite: true);
            try { File.SetLastWriteTimeUtc(targetPath, _timeProvider.GetUtcNow().UtcDateTime); } catch { }
            if (!JournalEventHelpers.HasReparsePointInPath(_legacyCachePath) && File.Exists(_legacyCachePath))
            {
                try { File.Delete(_legacyCachePath); } catch { }
            }
            PruneDiskCache();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppDiagnosticsLogger.Warn("Spansh.Cache", $"Cache could not be written: {ex.Message}");
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Debug.WriteLine($"Temporary Spansh cache could not be removed: {ex.Message}");
                }
            }
        }
    }

    private void PruneDiskCache()
    {
        try
        {
            if (JournalEventHelpers.HasReparsePointInPath(_systemsCacheDir) || !Directory.Exists(_systemsCacheDir))
                return;

            var files = new DirectoryInfo(_systemsCacheDir).GetFiles("*.json.gz");
            long totalBytes = 0;
            for (int i = 0; i < files.Length; i++)
                totalBytes += files[i].Length;

            if (files.Length <= MaxDiskCachedSystems && totalBytes <= MaxDiskCacheBytes)
                return;

            Array.Sort(files, static (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            int remainingCount = files.Length;
            for (int i = 0; i < files.Length && (remainingCount > MaxDiskCachedSystems || totalBytes > MaxDiskCacheBytes); i++)
            {
                if (JournalEventHelpers.HasReparsePointInPath(files[i].FullName))
                    continue;
                long len = files[i].Length;
                try
                {
                    files[i].Delete();
                    remainingCount--;
                    totalBytes -= len;
                }
                catch { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppDiagnosticsLogger.Warn("Spansh.Cache", $"Cache pruning skipped: {ex.Message}");
        }
    }

    private static SpanshSystemSnapshot CreateSnapshot(SpanshApiSystem source, ulong requestedId64, DateTimeOffset fetchedAtUtc)
    {
        List<SpanshApiBody> sourceBodies = source.Bodies ?? new();
        string systemName = source.Name ?? "";

        // Build per-body station lists combining body.Stations and system-level source.Stations
        var allStations = new List<(string BodyName, int? BodyId, SpanshApiStation Station)>();
        var seenStationNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var bodyById = new Dictionary<int, SpanshApiBody>(sourceBodies.Count);
        foreach (var body in sourceBodies)
        {
            if (body is null)
                continue;
            if (body.BodyId.HasValue)
                bodyById.TryAdd(body.BodyId.Value, body);
            if (body.Stations is null)
                continue;
            foreach (var st in body.Stations)
            {
                if (st is null || string.IsNullOrWhiteSpace(st.Name))
                    continue;
                string trimmedStName = st.Name.Trim();
                if (seenStationNames.Add(trimmedStName))
                    allStations.Add((body.Name ?? "", body.BodyId, st));
            }
        }
        if (source.Stations is not null)
        {
            string starAName = $"{systemName} A";
            SpanshApiBody? primaryStar = null;
            bool primaryStarResolved = false;
            foreach (var st in source.Stations)
            {
                if (st is null)
                    continue;
                string stBodyName = st.Body?.Name ?? st.BodyName ?? "";
                int? stBodyId = st.Body?.Id ?? st.BodyId;
                if (string.IsNullOrWhiteSpace(stBodyName) && stBodyId.HasValue &&
                    bodyById.TryGetValue(stBodyId.Value, out var matchedById))
                {
                    stBodyName = matchedById.Name ?? "";
                }
                if (string.IsNullOrWhiteSpace(stBodyName) && sourceBodies.Count > 0)
                {
                    // Root-level orbital starport/installation without explicit body field:
                    // only match to primary Star A if arrival distance is near arrival (< 100 ls);
                    // otherwise match to the body with closest DistanceToArrival within 15 ls so outer companion stars (like Star C)
                    // never receive false-positive station icons!
                    if (!st.DistanceToArrival.HasValue || st.DistanceToArrival.Value < 100.0)
                    {
                        if (!primaryStarResolved)
                        {
                            primaryStar = sourceBodies.FirstOrDefault(b =>
                                b is not null &&
                                (string.Equals(b.Name, starAName, StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(b.Name, systemName, StringComparison.OrdinalIgnoreCase)))
                                ?? sourceBodies.FirstOrDefault(static b => b is not null);
                            primaryStarResolved = true;
                        }
                        if (primaryStar is not null)
                        {
                            stBodyName = primaryStar.Name ?? systemName;
                            stBodyId ??= primaryStar.BodyId;
                        }
                    }
                    else
                    {
                        SpanshApiBody? closestBody = null;
                        double bestDiff = 15.0;
                        foreach (var b in sourceBodies)
                        {
                            if (b is null || !b.DistanceToArrival.HasValue)
                                continue;
                            double diff = Math.Abs(b.DistanceToArrival.Value - st.DistanceToArrival.Value);
                            if (diff <= bestDiff)
                            {
                                bestDiff = diff;
                                closestBody = b;
                            }
                        }
                        if (closestBody is not null)
                        {
                            stBodyName = closestBody.Name ?? "";
                            stBodyId ??= closestBody.BodyId;
                        }
                    }
                }
                if (!string.IsNullOrWhiteSpace(st.Name))
                {
                    string trimmedStName = st.Name.Trim();
                    if (seenStationNames.Add(trimmedStName))
                        allStations.Add((stBodyName, stBodyId, st));
                }
            }
        }

        // Pre-group displayable stations by BodyId and BodyName to avoid O(B * S) scans.
        var stationsByBodyId = new Dictionary<int, List<string>>();
        var stationsByBodyName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in allStations)
        {
            if (string.IsNullOrWhiteSpace(item.Station.Name) ||
                !IsSystemMapDisplayableStationType(item.Station.Type))
                continue;
            string cleanName = item.Station.Name.Trim();
            string label = string.IsNullOrWhiteSpace(item.Station.Type)
                ? cleanName
                : $"{cleanName} ({item.Station.Type})";

            if (item.BodyId.HasValue)
            {
                if (!stationsByBodyId.TryGetValue(item.BodyId.Value, out var byIdList))
                    stationsByBodyId[item.BodyId.Value] = byIdList = new List<string>();
                if (!byIdList.Contains(label, StringComparer.OrdinalIgnoreCase))
                    byIdList.Add(label);
            }
            if (!string.IsNullOrWhiteSpace(item.BodyName))
            {
                if (!stationsByBodyName.TryGetValue(item.BodyName, out var byNameList))
                    stationsByBodyName[item.BodyName] = byNameList = new List<string>();
                if (!byNameList.Contains(label, StringComparer.OrdinalIgnoreCase))
                    byNameList.Add(label);
            }
        }

        List<string> GetStationsForBody(SpanshApiBody body)
        {
            List<string>? byIdList = body.BodyId.HasValue && stationsByBodyId.TryGetValue(body.BodyId.Value, out var idHits)
                ? idHits
                : null;
            List<string>? byNameList = !string.IsNullOrWhiteSpace(body.Name) && stationsByBodyName.TryGetValue(body.Name, out var nameHits)
                ? nameHits
                : null;

            if (byIdList is null && byNameList is null)
                return new List<string>(0);
            if (byIdList is not null && byNameList is null)
                return new List<string>(byIdList);
            if (byNameList is not null && byIdList is null)
                return new List<string>(byNameList);

            var merged = new List<string>(byIdList!);
            foreach (string lbl in byNameList!)
            {
                if (!merged.Contains(lbl, StringComparer.OrdinalIgnoreCase))
                    merged.Add(lbl);
            }
            return merged;
        }

        string power = (source.ControllingPower ?? "").Trim();
        string powerState = (source.PowerState ?? "").Trim();
        string powerInfo = !string.IsNullOrWhiteSpace(power)
            ? (!string.IsNullOrWhiteSpace(powerState) ? $"{power} ({powerState})" : power)
            : "";

        int nonNullBodyCount = 0;
        for (int i = 0; i < sourceBodies.Count; i++)
        {
            if (sourceBodies[i] is not null)
                nonNullBodyCount++;
        }

        return new SpanshSystemSnapshot
        {
            SchemaVersion = CurrentCacheSchemaVersion,
            Id64 = source.Id64 ?? requestedId64,
            Name = systemName,
            BodyCount = Math.Max(0, source.BodyCount ?? nonNullBodyCount),
            StationCount = allStations.Count,
            Allegiance = (source.Allegiance ?? "").Trim(),
            Government = (source.Government ?? "").Trim(),
            Economy = (source.PrimaryEconomy ?? "").Trim(),
            Security = (source.Security ?? "").Trim(),
            Population = Math.Max(0L, source.Population ?? 0L),
            PowerInfo = powerInfo,
            FetchedAtUtc = fetchedAtUtc,
            Bodies = sourceBodies
                .Where(static body => body is not null)
                .OrderBy(body => body.DistanceToArrival ?? double.MaxValue)
                .ThenBy(body => body.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaxDisplayedRecords)
                .Select(body => new SpanshBodySummary(
                    body.Name ?? "",
                    body.SubType ?? body.Type ?? "",
                    body.DistanceToArrival,
                    body.IsLandable,
                    body.BodyId,
                    body.Gravity.HasValue ? body.Gravity.Value * JournalEventHelpers.StandardGravityMs2 : null,
                    body.SurfaceTemperature,
                    body.AtmosphereType,
                    HasRings: HasPlanetaryRing(body.Rings),
                    Parents: ExtractSpanshParents(body.Parents),
                    BeltNames: ExtractSpanshBeltNames(body.Belts, body.Rings),
                    StationNames: GetStationsForBody(body)))
                .ToList(),
            Stations = allStations
                .OrderBy(item => item.Station.DistanceToArrival ?? double.MaxValue)
                .ThenBy(item => item.Station.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaxDisplayedRecords)
                .Select(item => new SpanshStationSummary(
                    item.Station.Name?.Trim() ?? "",
                    item.Station.Type ?? "",
                    item.BodyName,
                    item.Station.DistanceToArrival,
                    item.Station.ControllingFaction ?? ""))
                .ToList()
        };
    }

    /// <summary>
    /// Queries EDSM /api-system-v1/stations for orbital stations in the system that Spansh's dump
    /// omitted from per-body station lists (e.g., orbital stations around Star A or outer gas giants).
    /// </summary>
    private async Task EnrichSnapshotWithEdsmStationsAsync(SpanshSystemSnapshot snapshot, CancellationToken ct)
    {
        if (!_configService.Current.EnableEdsmSync ||
            CommunitySyncHelpers.IsGlobalEddnOrEdsmPaused(_configService) ||
            string.IsNullOrWhiteSpace(snapshot.Name))
            return;

        using var edsmTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        edsmTimeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
        CancellationToken edsmCt = edsmTimeoutCts.Token;

        try
        {
            string url = $"https://www.edsm.net/api-system-v1/stations?systemName={Uri.EscapeDataString(snapshot.Name)}";
            using var resp = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, edsmCt).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return;

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 4 * 1024 * 1024, edsmCt).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("stations", out var stArr) ||
                stArr.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            // Pre-index snapshot bodies by BodyId and Name once to avoid O(S * B) LINQ scans.
            var bodyById = new Dictionary<int, SpanshBodySummary>(snapshot.Bodies.Count);
            var bodyByName = new Dictionary<string, SpanshBodySummary>(snapshot.Bodies.Count, StringComparer.OrdinalIgnoreCase);
            SpanshBodySummary? primaryStar = null;
            string starAName = $"{snapshot.Name} A";
            foreach (var b in snapshot.Bodies)
            {
                if (b is null)
                    continue;
                if (b.BodyId.HasValue)
                    bodyById.TryAdd(b.BodyId.Value, b);
                if (!string.IsNullOrWhiteSpace(b.Name))
                {
                    bodyByName.TryAdd(b.Name, b);
                    if (primaryStar is null &&
                        (string.Equals(b.Name, starAName, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(b.Name, snapshot.Name, StringComparison.OrdinalIgnoreCase)))
                    {
                        primaryStar = b;
                    }
                }
            }
            if (primaryStar is null && snapshot.Bodies.Count > 0)
                primaryStar = snapshot.Bodies[0];

            foreach (var st in stArr.EnumerateArray())
            {
                if (st.ValueKind != JsonValueKind.Object)
                    continue;
                string stName = st.TryGetProperty("name", out var np) && np.ValueKind == JsonValueKind.String ? (np.GetString() ?? "") : "";
                string stType = st.TryGetProperty("type", out var tp) && tp.ValueKind == JsonValueKind.String ? (tp.GetString() ?? "") : "";
                if (string.IsNullOrWhiteSpace(stName) || !IsSystemMapDisplayableStationType(stType))
                    continue;

                string bodyName = "";
                int? bodyId = null;
                if (st.TryGetProperty("body", out var bp) && bp.ValueKind == JsonValueKind.Object)
                {
                    bodyName = bp.TryGetProperty("name", out var bnp) && bnp.ValueKind == JsonValueKind.String ? (bnp.GetString() ?? "") : "";
                    if (bp.TryGetProperty("id", out var bip) && bip.ValueKind == JsonValueKind.Number && bip.TryGetInt32(out int parsedId))
                        bodyId = parsedId;
                }

                double? distLs = st.TryGetProperty("distanceToArrival", out var dp) &&
                                 dp.ValueKind == JsonValueKind.Number &&
                                 dp.TryGetDouble(out double dVal) &&
                                 double.IsFinite(dVal)
                    ? dVal
                    : null;

                SpanshBodySummary? targetBody = null;
                if (bodyId.HasValue)
                    bodyById.TryGetValue(bodyId.Value, out targetBody);
                if (targetBody is null && !string.IsNullOrWhiteSpace(bodyName))
                {
                    if (!bodyByName.TryGetValue(bodyName, out targetBody) &&
                        string.Equals(bodyName, snapshot.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        bodyByName.TryGetValue(starAName, out targetBody);
                    }
                }
                if (targetBody is null && distLs.HasValue && snapshot.Bodies.Count > 0)
                {
                    if (distLs.Value < 100.0)
                    {
                        targetBody = primaryStar;
                    }
                    else
                    {
                        double bestDiff = 15.0;
                        foreach (var b in snapshot.Bodies)
                        {
                            if (b is null || b.DistanceToArrival is not double bDist || !double.IsFinite(bDist))
                                continue;
                            double diff = Math.Abs(bDist - distLs.Value);
                            if (diff <= bestDiff)
                            {
                                bestDiff = diff;
                                targetBody = b;
                            }
                        }
                    }
                }

                if (targetBody is not null)
                {
                    string formatted = string.IsNullOrWhiteSpace(stType) ? stName : $"{stName} ({stType})";
                    var list = targetBody.StationNames;
                    if (list is null)
                    {
                        list = new List<string>();
                        int idx = snapshot.Bodies.IndexOf(targetBody);
                        if (idx >= 0)
                        {
                            var replaced = targetBody with { StationNames = list };
                            snapshot.Bodies[idx] = replaced;
                            if (replaced.BodyId.HasValue)
                                bodyById[replaced.BodyId.Value] = replaced;
                            if (!string.IsNullOrWhiteSpace(replaced.Name))
                                bodyByName[replaced.Name] = replaced;
                            if (ReferenceEquals(primaryStar, targetBody))
                                primaryStar = replaced;
                        }
                    }
                    bool exists = false;
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (string.Equals(ExtractStationBaseName(list[i]), stName, StringComparison.OrdinalIgnoreCase))
                        {
                            exists = true;
                            break;
                        }
                    }
                    if (!exists)
                        list.Add(formatted);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Non-critical enrichment
        }
    }

    private static string ExtractStationBaseName(string formatted)
    {
        int paren = formatted.LastIndexOf(" (", StringComparison.Ordinal);
        return paren > 0 && formatted.EndsWith(')') ? formatted[..paren] : formatted;
    }

    public void Dispose()
    {
        CancellationTokenSource? request;
        lock (_sync)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            request = _activeRequest;
            SetActiveRequestLocked(null);
            InvalidateEvaluateFastPathLocked();
        }

        _configService.ConfigChanged -= OnConfigChanged;
        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        if (request is not null)
        {
            try { request.Cancel(); } catch (ObjectDisposedException) { }
        }
        try { _disposeCts.Dispose(); } catch { }
        lock (_sqliteLock)
        {
            _sqliteStore?.Dispose();
            _sqliteStore = null;
        }
        _httpClient.Dispose();
    }

    private sealed class SpanshApiDump
    {
        [JsonPropertyName("system")]
        public SpanshApiSystem? System { get; set; }
    }

    private sealed class SpanshApiSystem
    {
        [JsonPropertyName("id64")]
        public ulong? Id64 { get; set; }
        [JsonPropertyName("name")]
        public string? Name { get; set; }
        [JsonPropertyName("bodyCount")]
        public int? BodyCount { get; set; }
        [JsonPropertyName("allegiance")]
        public string? Allegiance { get; set; }
        [JsonPropertyName("government")]
        public string? Government { get; set; }
        [JsonPropertyName("primaryEconomy")]
        public string? PrimaryEconomy { get; set; }
        [JsonPropertyName("security")]
        public string? Security { get; set; }
        [JsonPropertyName("population")]
        public long? Population { get; set; }
        [JsonPropertyName("controllingPower")]
        public string? ControllingPower { get; set; }
        [JsonPropertyName("powerState")]
        public string? PowerState { get; set; }
        [JsonPropertyName("bodies")]
        public List<SpanshApiBody>? Bodies { get; set; }
        [JsonPropertyName("stations")]
        public List<SpanshApiStation>? Stations { get; set; }
    }

    private sealed class SpanshApiBody
    {
        [JsonPropertyName("bodyId")]
        public int? BodyId { get; set; }
        [JsonPropertyName("name")]
        public string? Name { get; set; }
        [JsonPropertyName("type")]
        public string? Type { get; set; }
        [JsonPropertyName("subType")]
        public string? SubType { get; set; }
        [JsonPropertyName("distanceToArrival")]
        public double? DistanceToArrival { get; set; }
        [JsonPropertyName("isLandable")]
        public bool? IsLandable { get; set; }
        [JsonPropertyName("gravity")]
        public double? Gravity { get; set; }
        [JsonPropertyName("surfaceTemperature")]
        public double? SurfaceTemperature { get; set; }
        [JsonPropertyName("atmosphereType")]
        public string? AtmosphereType { get; set; }
        [JsonPropertyName("rings")]
        public List<JsonElement>? Rings { get; set; }
        [JsonPropertyName("belts")]
        public List<JsonElement>? Belts { get; set; }
        [JsonPropertyName("parents")]
        public List<JsonElement>? Parents { get; set; }
        [JsonPropertyName("stations")]
        public List<SpanshApiStation>? Stations { get; set; }
    }

    private static bool IsValidCachedSnapshot([NotNullWhen(true)] SpanshSystemSnapshot? snapshot, ulong id64)
    {
        if (snapshot is null ||
            snapshot.Id64 != id64 ||
            snapshot.SchemaVersion < CurrentCacheSchemaVersion ||
            snapshot.Name is null ||
            snapshot.Bodies is null ||
            snapshot.Stations is null)
        {
            return false;
        }
        foreach (var b in snapshot.Bodies)
        {
            if (b is null || b.Name is null)
                return false;
        }
        foreach (var s in snapshot.Stations)
        {
            if (s is null || s.Name is null || s.Type is null)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Returns true when a Spansh/EDSM station type represents an orbital starport, orbital outpost,
    /// megaship, or orbital installation shown on the 2D System Map (excluding surface ports,
    /// planetary outposts, Odyssey settlements, and Fleet Carriers).
    /// </summary>
    private static bool IsFleetCarrierStationType(string? type) =>
        !string.IsNullOrWhiteSpace(type) &&
        (type.Contains("Fleet Carrier", StringComparison.OrdinalIgnoreCase) ||
         type.Contains("Drake-Class", StringComparison.OrdinalIgnoreCase));

    internal static bool IsSystemMapDisplayableStationType(string? stationType)
    {
        string t = (stationType ?? "").Trim();
        if (string.IsNullOrWhiteSpace(t))
            return false;
        if (t.Equals("Settlement", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("Odyssey Settlement", StringComparison.OrdinalIgnoreCase) ||
            t.Contains("Planetary", StringComparison.OrdinalIgnoreCase) ||
            t.Contains("Surface", StringComparison.OrdinalIgnoreCase) ||
            t.Contains("Crater", StringComparison.OrdinalIgnoreCase) ||
            IsFleetCarrierStationType(t))
            return false;
        return true;
    }

    private static List<ExplorationParentRef>? ExtractSpanshParents(List<JsonElement>? parents)
    {
        if (parents is null || parents.Count == 0)
            return null;
        var list = new List<ExplorationParentRef>(parents.Count);
        foreach (var pObj in parents)
        {
            if (pObj.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var prop in pObj.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out int pId))
                {
                    list.Add(new ExplorationParentRef(prop.Name, pId));
                    break;
                }
            }
        }
        return list.Count > 0 ? list : null;
    }

    internal static bool HasPlanetaryRing(List<JsonElement>? rings)
    {
        if (rings is null || rings.Count == 0)
            return false;
        foreach (var el in rings)
        {
            if (el.ValueKind != JsonValueKind.Object)
                continue;
            string name = el.TryGetProperty("name", out var np) && np.ValueKind == JsonValueKind.String
                ? (np.GetString() ?? "")
                : "";
            string type = el.TryGetProperty("type", out var tp) && tp.ValueKind == JsonValueKind.String
                ? (tp.GetString() ?? "")
                : "";
            if (!name.Contains("Belt", StringComparison.OrdinalIgnoreCase) &&
                !type.Contains("Belt", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static List<string>? ExtractSpanshBeltNames(List<JsonElement>? belts, List<JsonElement>? rings)
    {
        var list = new List<string>();
        static void CollectBelts(List<JsonElement>? source, List<string> target, bool forceBelt)
        {
            if (source is null)
                return;
            foreach (var el in source)
            {
                if (el.ValueKind != JsonValueKind.Object)
                    continue;
                string name = el.TryGetProperty("name", out var np) && np.ValueKind == JsonValueKind.String
                    ? (np.GetString() ?? "")
                    : "";
                string type = el.TryGetProperty("type", out var tp) && tp.ValueKind == JsonValueKind.String
                    ? (tp.GetString() ?? "")
                    : "";
                if (forceBelt ||
                    name.Contains("Belt", StringComparison.OrdinalIgnoreCase) ||
                    type.Contains("Belt", StringComparison.OrdinalIgnoreCase))
                {
                    string beltLabel = !string.IsNullOrWhiteSpace(name) ? name : "Asteroid Belt";
                    if (!target.Contains(beltLabel, StringComparer.OrdinalIgnoreCase))
                        target.Add(beltLabel);
                }
            }
        }
        CollectBelts(belts, list, forceBelt: true);
        CollectBelts(rings, list, forceBelt: false);
        return list.Count > 0 ? list : null;
    }

    private sealed class SpanshApiStation
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }
        [JsonPropertyName("type")]
        public string? Type { get; set; }
        [JsonPropertyName("distanceToArrival")]
        public double? DistanceToArrival { get; set; }
        [JsonPropertyName("controllingFaction")]
        public string? ControllingFaction { get; set; }
        [JsonPropertyName("body")]
        public SpanshApiStationBodyRef? Body { get; set; }
        [JsonPropertyName("bodyName")]
        public string? BodyName { get; set; }
        [JsonPropertyName("bodyId")]
        public int? BodyId { get; set; }
    }

    private sealed class SpanshApiStationBodyRef
    {
        [JsonPropertyName("id")]
        public int? Id { get; set; }
        [JsonPropertyName("name")]
        public string? Name { get; set; }
    }

}
