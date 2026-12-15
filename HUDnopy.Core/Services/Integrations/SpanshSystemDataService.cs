// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/SpanshSystemDataService.cs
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
using HUDnopy.Models;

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
    private const int MaxDiskCachedSystems = 100;
    private const long MaxDiskCacheBytes = 20L * 1024 * 1024;
    private const int MaxSearchCacheEntries = 128;
    private static readonly JsonSerializerOptions SharedJsonOptions = HttpClientHeaderDefaults.CaseInsensitiveJsonOptions;

    private sealed record CachedSearchEntry(object Payload, string Message, DateTimeOffset ExpiresAtUtc, DateTimeOffset CachedAtUtc);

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
    private readonly Dictionary<ulong, (SpanshSystemSnapshot Snapshot, DateTimeOffset LastUsedUtc)> _memorySystemCache = new();
    private readonly Dictionary<string, ulong> _systemNameToId64 = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _systemNameLruOrder = new();
    private readonly ConcurrentDictionary<string, CachedSearchEntry> _searchCache = new(StringComparer.Ordinal);
    private int _searchCachePruneLock;
    private int _cacheGeneration;
    private bool _isPublishing;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _lifetimeToken;
    private CancellationTokenSource? _activeRequest;
    private ulong? _activeId64;
    private DateTimeOffset _retryAfterUtc;
    private long _publishSequence;
    private long _lastPublishedSequence;
    private SpanshSystemDataState _state = new(
        SpanshSystemDataStatus.Disabled, null, false);
    private int _disposed;

    public event Action<SpanshSystemDataState>? StateChanged;

    public SpanshSystemDataState State
    {
        get
        {
            lock (_sync)
                return _state;
        }
    }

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
        Evaluate(_fileWatcher.State);
    }

    private void OnConfigChanged(AppConfig config) => Evaluate(_fileWatcher.State);

    private void OnShipStateUpdated(ShipState state) => Evaluate(state);

    private void Evaluate(ShipState shipState)
    {
        CancellationTokenSource? requestToCancel = null;
        CancellationTokenSource? requestToStart = null;
        long? seqToPublish = null;
        ulong id64 = 0;
        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0 || _fileWatcher.IsReplayMode)
                return;

            SpanshSystemDataState? changedState = null;
            if (!_configService.Current.EnableSpanshSystemData)
            {
                requestToCancel = _activeRequest;
                _activeRequest = null;
                _activeId64 = null;
                _retryAfterUtc = default;
                ClearInMemoryCaches();
                if (_state.Status != SpanshSystemDataStatus.Disabled || _state.Snapshot is not null)
                    changedState = new(SpanshSystemDataStatus.Disabled, null, false);
            }
            else if (!ulong.TryParse(shipState.SystemAddress, NumberStyles.None, CultureInfo.InvariantCulture, out id64))
            {
                requestToCancel = _activeRequest;
                _activeRequest = null;
                _activeId64 = null;
                _retryAfterUtc = default;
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
                    return;

                requestToCancel = _activeRequest;
                _activeId64 = id64;
                _retryAfterUtc = default;
                SpanshSystemSnapshot? cached = _state.Snapshot is { } existing && existing.Id64 == id64
                    ? existing
                    : null;
                bool isStale = cached is not null && now - cached.FetchedAtUtc >= CacheLifetime;
                requestToStart = new CancellationTokenSource();
                _activeRequest = requestToStart;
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
            SpanshSystemSnapshot? cached = await ReadCacheAsync(id64, cancellationToken).ConfigureAwait(false);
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
                    _retryAfterUtc = _timeProvider.GetUtcNow() + RetryDelay;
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
                    _retryAfterUtc = _timeProvider.GetUtcNow() + RetryDelay;
            }
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_activeRequest, request))
                    _activeRequest = null;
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
                !_configService.Current.EnableSpanshSystemData ||
                _activeId64 != id64 ||
                !ReferenceEquals(_activeRequest, request))
                return false;
            _state = state;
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
            _memorySystemCache.Clear();
            _systemNameToId64.Clear();
            _systemNameLruOrder.Clear();
        }
        _searchCache.Clear();
        _routeSpanshCache.Clear();
    }

    private void StoreMemorySystemCache(SpanshSystemSnapshot snapshot)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_cacheLock)
        {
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
    /// Returns the number of cached system files, total disk bytes used, and cached search query count.
    /// </summary>
    public (int SystemCount, long TotalBytes, int SearchCacheCount) GetCacheStats()
    {
        int count = 0;
        long totalBytes = 0;
        try
        {
            if (Directory.Exists(_systemsCacheDir))
            {
                foreach (var fi in new DirectoryInfo(_systemsCacheDir).EnumerateFiles("*.json.gz"))
                {
                    count++;
                    totalBytes += fi.Length;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppDiagnosticsLogger.Warn("Spansh.Cache", $"Failed to inspect Spansh cache directory: {ex.Message}");
        }
        return (count, totalBytes, _searchCache.Count);
    }

    /// <summary>
    /// Clears all in-memory and disk-persisted Spansh system and search caches.
    /// </summary>
    public void ClearCache()
    {
        CancellationTokenSource? requestToCancel;
        long? seqToPublish = null;
        Interlocked.Increment(ref _cacheGeneration);
        lock (_sync)
        {
            requestToCancel = _activeRequest;
            _activeRequest = null;
            _activeId64 = null;
            _retryAfterUtc = default;
            if (_state.Snapshot is not null || _state.IsStale || _state.Status == SpanshSystemDataStatus.Error)
            {
                _state = _configService.Current.EnableSpanshSystemData
                    ? new(SpanshSystemDataStatus.WaitingForSystem, null, false)
                    : new(SpanshSystemDataStatus.Disabled, null, false);
                seqToPublish = ++_publishSequence;
            }
        }
        if (requestToCancel is not null)
        {
            try { requestToCancel.Cancel(); } catch (ObjectDisposedException) { }
        }
        ClearInMemoryCaches();
        try
        {
            if (Directory.Exists(_systemsCacheDir))
            {
                foreach (string file in Directory.EnumerateFiles(_systemsCacheDir, "*.json.gz"))
                {
                    try { File.Delete(file); } catch { }
                }
            }
            if (File.Exists(_legacyCachePath))
            {
                try { File.Delete(_legacyCachePath); } catch { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppDiagnosticsLogger.Warn("Spansh.Cache", $"Failed to clear Spansh disk cache: {ex.Message}");
        }
        if (seqToPublish.HasValue)
            PublishOrderedState();
    }

    private async Task<SpanshSystemSnapshot?> ReadCacheAsync(ulong id64, CancellationToken cancellationToken)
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

        string path = GetSystemCachePath(id64);
        if (File.Exists(path))
        {
            try
            {
                await using var fileStream = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                    16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
                SpanshSystemSnapshot? snapshot = await JsonSerializer.DeserializeAsync<SpanshSystemSnapshot>(
                    gzipStream, SharedJsonOptions, cancellationToken).ConfigureAwait(false);
                if (IsValidCachedSnapshot(snapshot, id64))
                {
                    try { File.SetLastWriteTimeUtc(path, _timeProvider.GetUtcNow().UtcDateTime); } catch { }
                    StoreMemorySystemCache(snapshot);
                    return snapshot;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                AppDiagnosticsLogger.Warn("Spansh.Cache", $"GZip system cache could not be read for {id64}: {ex.Message}");
            }
        }

        if (File.Exists(_legacyCachePath))
        {
            try
            {
                await using var stream = new FileStream(
                    _legacyCachePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                    16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                SpanshSystemSnapshot? legacy = await JsonSerializer.DeserializeAsync<SpanshSystemSnapshot>(
                    stream, SharedJsonOptions, cancellationToken).ConfigureAwait(false);
                if (IsValidCachedSnapshot(legacy, id64))
                {
                    StoreMemorySystemCache(legacy);
                    return legacy;
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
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

        StoreMemorySystemCache(snapshot);
        string targetPath = GetSystemCachePath(snapshot.Id64);
        string temporaryPath = targetPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(_systemsCacheDir);
            await using (var fileStream = new FileStream(
                temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None,
                16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var gzipStream = new GZipStream(fileStream, CompressionLevel.Fastest, leaveOpen: true))
            {
                await JsonSerializer.SerializeAsync(gzipStream, snapshot, SharedJsonOptions, cancellationToken).ConfigureAwait(false);
                await gzipStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            if (cancellationToken.IsCancellationRequested ||
                Volatile.Read(ref _disposed) != 0 ||
                !_configService.Current.EnableSpanshSystemData ||
                Volatile.Read(ref _cacheGeneration) != expectedCacheGen)
            {
                return;
            }
            File.Move(temporaryPath, targetPath, overwrite: true);
            try { File.SetLastWriteTimeUtc(targetPath, _timeProvider.GetUtcNow().UtcDateTime); } catch { }
            if (File.Exists(_legacyCachePath))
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
            if (!Directory.Exists(_systemsCacheDir))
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
                if (st is null)
                    continue;
                allStations.Add((body.Name ?? "", body.BodyId, st));
                if (!string.IsNullOrWhiteSpace(st.Name))
                    seenStationNames.Add(st.Name);
            }
        }
        if (source.Stations is not null)
        {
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
                        var primaryStar = sourceBodies.FirstOrDefault(b =>
                            b is not null &&
                            (string.Equals(b.Name, $"{systemName} A", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(b.Name, systemName, StringComparison.OrdinalIgnoreCase)))
                            ?? sourceBodies.FirstOrDefault(static b => b is not null);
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
                if (!string.IsNullOrWhiteSpace(st.Name) && seenStationNames.Add(st.Name))
                    allStations.Add((stBodyName, stBodyId, st));
            }
        }

        // Pre-group displayable stations by BodyId and BodyName to avoid O(B * S) scans.
        var stationsByBodyId = new Dictionary<int, List<string>>();
        var stationsByBodyName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in allStations)
        {
            if (!IsSystemMapDisplayableStationType(item.Station.Type))
                continue;
            string label = string.IsNullOrWhiteSpace(item.Station.Type)
                ? (item.Station.Name ?? "")
                : $"{item.Station.Name} ({item.Station.Type})";
            if (string.IsNullOrWhiteSpace(label))
                continue;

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

        return new SpanshSystemSnapshot
        {
            SchemaVersion = CurrentCacheSchemaVersion,
            Id64 = source.Id64 ?? requestedId64,
            Name = systemName,
            BodyCount = source.BodyCount ?? sourceBodies.Count,
            StationCount = allStations.Count,
            Allegiance = (source.Allegiance ?? "").Trim(),
            Government = (source.Government ?? "").Trim(),
            Economy = (source.PrimaryEconomy ?? "").Trim(),
            Security = (source.Security ?? "").Trim(),
            Population = source.Population ?? 0,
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
                    body.Gravity.HasValue ? body.Gravity.Value * 9.80665 : null,
                    body.SurfaceTemperature,
                    body.AtmosphereType,
                    HasRings: body.Rings is { Count: > 0 },
                    Parents: ExtractSpanshParents(body.Parents),
                    BeltNames: ExtractSpanshBeltNames(body.Belts, body.Rings),
                    StationNames: GetStationsForBody(body)))
                .ToList(),
            Stations = allStations
                .OrderBy(item => item.Station.DistanceToArrival ?? double.MaxValue)
                .ThenBy(item => item.Station.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaxDisplayedRecords)
                .Select(item => new SpanshStationSummary(
                    item.Station.Name ?? "",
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
        if (!_configService.Current.EnableEdsmSync || string.IsNullOrWhiteSpace(snapshot.Name))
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

                // Match target body in snapshot.Bodies by BodyId, exact BodyName, or closest arrival distance for orbital starports
                SpanshBodySummary? targetBody = null;
                if (bodyId.HasValue)
                    targetBody = snapshot.Bodies.FirstOrDefault(b => b.BodyId == bodyId.Value);
                if (targetBody is null && !string.IsNullOrWhiteSpace(bodyName))
                {
                    targetBody = snapshot.Bodies.FirstOrDefault(b =>
                        string.Equals(b.Name, bodyName, StringComparison.OrdinalIgnoreCase) ||
                        (string.Equals(bodyName, snapshot.Name, StringComparison.OrdinalIgnoreCase) &&
                         string.Equals(b.Name, $"{snapshot.Name} A", StringComparison.OrdinalIgnoreCase)));
                }
                if (targetBody is null && distLs.HasValue && snapshot.Bodies.Count > 0)
                {
                    // Fallback for orbital stations without an explicit body object in EDSM:
                    // if distance is near arrival (< 100 ls), attach to primary Star A; otherwise to the body with closest DistanceToArrival
                    if (distLs.Value < 100.0)
                    {
                        targetBody = snapshot.Bodies.FirstOrDefault(b =>
                            string.Equals(b.Name, $"{snapshot.Name} A", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(b.Name, snapshot.Name, StringComparison.OrdinalIgnoreCase)) ?? snapshot.Bodies[0];
                    }
                    else
                    {
                        targetBody = snapshot.Bodies
                            .Where(static b => b.DistanceToArrival.HasValue)
                            .Select(b => (Body: b, Diff: Math.Abs(b.DistanceToArrival!.Value - distLs.Value)))
                            .Where(static x => x.Diff <= 15.0)
                            .OrderBy(static x => x.Diff)
                            .FirstOrDefault().Body;
                    }
                }

                if (targetBody is not null)
                {
                    string formatted = string.IsNullOrWhiteSpace(stType) ? stName : $"{stName} ({stType})";
                    var list = targetBody.StationNames ?? new List<string>();
                    if (!list.Any(existing => string.Equals(ExtractStationBaseName(existing), stName, StringComparison.OrdinalIgnoreCase)))
                    {
                        list.Add(formatted);
                        if (targetBody.StationNames is null)
                        {
                            int idx = snapshot.Bodies.IndexOf(targetBody);
                            if (idx >= 0)
                                snapshot.Bodies[idx] = targetBody with { StationNames = list };
                        }
                    }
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
            _activeRequest = null;
        }

        _configService.ConfigChanged -= OnConfigChanged;
        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        if (request is not null)
        {
            try { request.Cancel(); } catch (ObjectDisposedException) { }
        }
        try { _disposeCts.Dispose(); } catch { }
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

    private static bool IsValidCachedSnapshot([NotNullWhen(true)] SpanshSystemSnapshot? snapshot, ulong id64) =>
        snapshot is not null &&
        snapshot.Id64 == id64 &&
        snapshot.SchemaVersion >= CurrentCacheSchemaVersion &&
        snapshot.Name is not null &&
        snapshot.Bodies is not null &&
        snapshot.Stations is not null;

    /// <summary>
    /// Returns true when a Spansh/EDSM station type represents an orbital starport, orbital outpost,
    /// megaship, or orbital installation shown on the 2D System Map (excluding surface ports,
    /// planetary outposts, Odyssey settlements, and Fleet Carriers).
    /// </summary>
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
            t.Contains("Fleet Carrier", StringComparison.OrdinalIgnoreCase) ||
            t.Contains("Drake-Class", StringComparison.OrdinalIgnoreCase))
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
