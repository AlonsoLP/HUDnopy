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
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HUDnopy.Models;
using static HUDnopy.Services.JsonElementExtensions;

namespace HUDnopy.Services;

/// <summary>
/// Spansh API client for system intel, route plotting, trade, mining rings, and station search.
/// </summary>
public sealed class SpanshSystemDataService : IDisposable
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
    private readonly ConcurrentDictionary<string, CachedSearchEntry> _searchCache = new(StringComparer.Ordinal);
    private int _searchCachePruneLock;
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
        _httpClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(20));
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
            if (Volatile.Read(ref _disposed) != 0)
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
            PublishOrderedState(seqToPublish.Value);
        if (requestToStart is not null)
            _ = Task.Run(() => LoadSystemAsync(id64, requestToStart));
    }

    private async Task LoadSystemAsync(ulong id64, CancellationTokenSource request)
    {
        CancellationToken cancellationToken = request.Token;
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
            byte[] dumpBytes = await HttpClientHeaderDefaults.ReadBoundedBytesAsync(
                response.Content, 25 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
            var dump = JsonSerializer.Deserialize<SpanshApiDump>(dumpBytes, SharedJsonOptions);
            if (dump?.System is null ||
                dump.System.Id64.HasValue && dump.System.Id64.Value != id64)
                throw new InvalidDataException("Spansh returned a system dump with a mismatched ID64.");

            SpanshSystemSnapshot snapshot = CreateSnapshot(dump.System, id64, _timeProvider.GetUtcNow());
            await EnrichSnapshotWithEdsmStationsAsync(snapshot, cancellationToken).ConfigureAwait(false);
            await WriteCacheAsync(snapshot, cancellationToken).ConfigureAwait(false);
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
        long seq;
        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                !_configService.Current.EnableSpanshSystemData ||
                _activeId64 != id64 ||
                !ReferenceEquals(_activeRequest, request))
                return false;
            _state = state;
            seq = ++_publishSequence;
        }

        PublishOrderedState(seq);
        return true;
    }

    private void PublishOrderedState(long targetSeq)
    {
        lock (_publishGate)
        {
            SpanshSystemDataState snapshot;
            lock (_sync)
            {
                long currentSeq = _publishSequence;
                if (Volatile.Read(ref _disposed) != 0 ||
                    targetSeq < currentSeq ||
                    currentSeq <= _lastPublishedSequence)
                    return;

                snapshot = _state;
                _lastPublishedSequence = currentSeq;
            }

            if (snapshot.Status is SpanshSystemDataStatus.Disabled or SpanshSystemDataStatus.WaitingForSystem)
                _fileWatcher.SyncSpanshSystemBodies(null);
            else if (snapshot.Status == SpanshSystemDataStatus.Ready && snapshot.Snapshot is not null)
                _fileWatcher.SyncSpanshSystemBodies(snapshot.Snapshot);

            StateChanged?.Invoke(snapshot);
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
                _systemNameToId64[snapshot.Name.Trim()] = snapshot.Id64;

            while (_memorySystemCache.Count > MaxMemoryCachedSystems)
            {
                ulong oldestId = 0;
                DateTimeOffset oldestTs = DateTimeOffset.MaxValue;
                foreach (var kv in _memorySystemCache)
                {
                    if (kv.Value.LastUsedUtc < oldestTs)
                    {
                        oldestTs = kv.Value.LastUsedUtc;
                        oldestId = kv.Key;
                    }
                }
                if (oldestId == 0 || !_memorySystemCache.Remove(oldestId, out var removed))
                    break;
                if (!string.IsNullOrWhiteSpace(removed.Snapshot.Name) &&
                    _systemNameToId64.TryGetValue(removed.Snapshot.Name.Trim(), out ulong mapped) &&
                    mapped == oldestId)
                {
                    _systemNameToId64.Remove(removed.Snapshot.Name.Trim());
                }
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
                    path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
                SpanshSystemSnapshot? snapshot = await JsonSerializer.DeserializeAsync<SpanshSystemSnapshot>(
                    gzipStream, SharedJsonOptions, cancellationToken).ConfigureAwait(false);
                if (snapshot?.Id64 == id64 && snapshot.SchemaVersion >= CurrentCacheSchemaVersion)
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
                    _legacyCachePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                SpanshSystemSnapshot? legacy = await JsonSerializer.DeserializeAsync<SpanshSystemSnapshot>(
                    stream, SharedJsonOptions, cancellationToken).ConfigureAwait(false);
                if (legacy?.Id64 == id64 && legacy.SchemaVersion >= CurrentCacheSchemaVersion)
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

    private async Task WriteCacheAsync(SpanshSystemSnapshot snapshot, CancellationToken cancellationToken)
    {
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
        foreach (var body in sourceBodies)
        {
            if (body.Stations is null)
                continue;
            foreach (var st in body.Stations)
                allStations.Add((body.Name ?? "", body.BodyId, st));
        }
        if (source.Stations is not null)
        {
            foreach (var st in source.Stations)
            {
                string stBodyName = st.Body?.Name ?? st.BodyName ?? "";
                int? stBodyId = st.Body?.Id ?? st.BodyId;
                if (string.IsNullOrWhiteSpace(stBodyName) && stBodyId.HasValue)
                {
                    stBodyName = sourceBodies.FirstOrDefault(b => b.BodyId == stBodyId.Value)?.Name ?? "";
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
                            string.Equals(b.Name, $"{systemName} A", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(b.Name, systemName, StringComparison.OrdinalIgnoreCase)) ?? sourceBodies[0];
                        stBodyName = primaryStar.Name ?? systemName;
                        stBodyId ??= primaryStar.BodyId;
                    }
                    else
                    {
                        var closestBody = sourceBodies
                            .Where(static b => b.DistanceToArrival.HasValue)
                            .Select(b => (Body: b, Diff: Math.Abs(b.DistanceToArrival!.Value - st.DistanceToArrival.Value)))
                            .Where(static x => x.Diff <= 15.0)
                            .OrderBy(static x => x.Diff)
                            .FirstOrDefault().Body;
                        if (closestBody is not null)
                        {
                            stBodyName = closestBody.Name ?? "";
                            stBodyId ??= closestBody.BodyId;
                        }
                    }
                }
                bool isDup = allStations.Any(x =>
                    string.Equals(x.Station.Name, st.Name, StringComparison.OrdinalIgnoreCase));
                if (!isDup && !string.IsNullOrWhiteSpace(st.Name))
                    allStations.Add((stBodyName, stBodyId, st));
            }
        }

        List<string> GetStationsForBody(SpanshApiBody body)
        {
            var list = new List<string>();
            foreach (var item in allStations)
            {
                bool matches = (body.BodyId.HasValue && item.BodyId.HasValue && body.BodyId.Value == item.BodyId.Value) ||
                               (!string.IsNullOrWhiteSpace(body.Name) && string.Equals(item.BodyName, body.Name, StringComparison.OrdinalIgnoreCase));
                if (!matches || !IsSystemMapDisplayableStationType(item.Station.Type, item.Station.Name))
                    continue;
                string label = string.IsNullOrWhiteSpace(item.Station.Type)
                    ? (item.Station.Name ?? "")
                    : $"{item.Station.Name} ({item.Station.Type})";
                if (!string.IsNullOrWhiteSpace(label) && !list.Contains(label, StringComparer.OrdinalIgnoreCase))
                    list.Add(label);
            }
            return list;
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

        try
        {
            string url = $"https://www.edsm.net/api-system-v1/stations?systemName={Uri.EscapeDataString(snapshot.Name)}";
            using var resp = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return;

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 4 * 1024 * 1024, ct).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("stations", out var stArr) ||
                stArr.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var st in stArr.EnumerateArray())
            {
                string stName = st.TryGetProperty("name", out var np) && np.ValueKind == JsonValueKind.String ? (np.GetString() ?? "") : "";
                string stType = st.TryGetProperty("type", out var tp) && tp.ValueKind == JsonValueKind.String ? (tp.GetString() ?? "") : "";
                if (string.IsNullOrWhiteSpace(stName) || !IsSystemMapDisplayableStationType(stType, stName))
                    continue;

                string bodyName = "";
                int? bodyId = null;
                if (st.TryGetProperty("body", out var bp) && bp.ValueKind == JsonValueKind.Object)
                {
                    bodyName = bp.TryGetProperty("name", out var bnp) && bnp.ValueKind == JsonValueKind.String ? (bnp.GetString() ?? "") : "";
                    if (bp.TryGetProperty("id", out var bip) && bip.ValueKind == JsonValueKind.Number && bip.TryGetInt32(out int parsedId))
                        bodyId = parsedId;
                }

                double? distLs = st.TryGetProperty("distanceToArrival", out var dp) && dp.ValueKind == JsonValueKind.Number && dp.TryGetDouble(out double dVal)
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

    /// <summary>
    /// Returns true when a Spansh/EDSM station type represents an orbital starport, orbital outpost,
    /// megaship, or orbital installation shown on the 2D System Map (excluding surface ports,
    /// planetary outposts, Odyssey settlements, and Fleet Carriers).
    /// </summary>
    internal static bool IsSystemMapDisplayableStationType(string? stationType, string? stationName = null)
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

    private static double FiniteClamp(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static object? TryBuildReferenceCoords(double[]? coords) =>
        coords is { Length: >= 3 } &&
        double.IsFinite(coords[0]) &&
        double.IsFinite(coords[1]) &&
        double.IsFinite(coords[2])
            ? new { x = coords[0], y = coords[1], z = coords[2] }
            : null;

    private static void SetReferenceLocation(Dictionary<string, object> payload, string referenceSystem, double[]? coords)
    {
        if (TryBuildReferenceCoords(coords) is { } refCoords)
            payload["reference_coords"] = refCoords;
        else if (HttpClientHeaderDefaults.IsValidSystemName(referenceSystem))
            payload["reference_system"] = referenceSystem.Trim();
        else
            payload["reference_system"] = "Sol";
    }

    private static string BuildSearchCacheKey(string kind, string param, string referenceSystem, double[]? coords)
    {
        string locKey = TryBuildReferenceCoords(coords) is not null
            ? $"pos:{Math.Round(coords![0] / 2.0) * 2:0},{Math.Round(coords[1] / 2.0) * 2:0},{Math.Round(coords[2] / 2.0) * 2:0}"
            : (HttpClientHeaderDefaults.IsValidSystemName(referenceSystem)
                ? $"sys:{referenceSystem.Trim().ToUpperInvariant()}"
                : "sys:SOL");
        return $"{kind}|{param.Trim().ToUpperInvariant()}|{locKey}";
    }

    private bool TryGetCachedSearch<T>(string key, bool forceRefresh, out List<T> results, out string message)
    {
        if (!forceRefresh && _searchCache.TryGetValue(key, out var entry) &&
            _timeProvider.GetUtcNow() < entry.ExpiresAtUtc &&
            entry.Payload is List<T> typed)
        {
            results = new List<T>(typed);
            message = entry.Message;
            return true;
        }
        results = default!;
        message = "";
        return false;
    }

    private void StoreCachedSearch<T>(string key, List<T> results, string message, TimeSpan ttl)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (_searchCache.Count >= MaxSearchCacheEntries &&
            Interlocked.CompareExchange(ref _searchCachePruneLock, 1, 0) == 0)
        {
            try
            {
                foreach (string k in _searchCache.Where(kv => now >= kv.Value.ExpiresAtUtc).Select(static kv => kv.Key).ToList())
                    _searchCache.TryRemove(k, out _);
                if (_searchCache.Count >= MaxSearchCacheEntries)
                {
                    foreach (string k in _searchCache.OrderBy(static kv => kv.Value.CachedAtUtc).Take(32).Select(static kv => kv.Key).ToList())
                        _searchCache.TryRemove(k, out _);
                }
            }
            finally
            {
                Volatile.Write(ref _searchCachePruneLock, 0);
            }
        }
        _searchCache[key] = new CachedSearchEntry(new List<T>(results), message, now + ttl, now);
    }

    public async Task<(bool Success, List<SpanshServiceStationItem> Results, string Message)> SearchNearestServicesAsync(
        string serviceKey,
        string referenceSystem,
        double[]? referenceCoords,
        CancellationToken ct = default,
        bool forceRefresh = false,
        bool requireLargePad = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<SpanshServiceStationItem>(), "Spansh service disposed.");
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshServiceStationItem>(), "Spansh está desactivado en Ajustes -> Integraciones.");
        var filters = new Dictionary<string, object>();
        switch (serviceKey)
        {
            case "material_trader":
                filters["services"] = new { value = new[] { "Material Trader" } };
                break;
            case "material_trader_raw":
                filters["services"] = new { value = new[] { "Material Trader" } };
                filters["primary_economy"] = new { value = new[] { "Extraction", "Refinery" } };
                break;
            case "material_trader_manufactured":
                filters["services"] = new { value = new[] { "Material Trader" } };
                filters["primary_economy"] = new { value = new[] { "Industrial" } };
                break;
            case "material_trader_encoded":
                filters["services"] = new { value = new[] { "Material Trader" } };
                filters["primary_economy"] = new { value = new[] { "High Tech", "Military" } };
                break;
            case "tech_broker":
                filters["services"] = new { value = new[] { "Technology Broker" } };
                break;
            case "interstellar_factors":
                filters["services"] = new { value = new[] { "Interstellar Factors Contact" } };
                break;
            case "tritium":
                filters["market"] = new object[]
                {
                    new { name = "Tritium", supply = new { comparison = "<=>", value = new[] { 100, 10000000 } } }
                };
                break;
            default:
                return (false, new List<SpanshServiceStationItem>(), "Servicio desconocido");
        }
        if (requireLargePad)
            filters["has_large_pad"] = new { value = true };

        string cacheKey = BuildSearchCacheKey("svc", $"{serviceKey}|{(requireLargePad ? "L" : "ANY")}", referenceSystem, referenceCoords);
        if (TryGetCachedSearch<SpanshServiceStationItem>(cacheKey, forceRefresh, out var cachedList, out string cachedMsg))
            return (true, cachedList, cachedMsg);

        var res = await ExecuteStationSearchAsync(filters, referenceSystem, referenceCoords, ct);
        if (res.Success)
        {
            TimeSpan ttl = serviceKey == "tritium" ? DynamicSearchCacheTtl : StaticSearchCacheTtl;
            StoreCachedSearch(cacheKey, res.Results, res.Message, ttl);
        }
        return res;
    }

    public async Task<(bool Success, List<SpanshServiceStationItem> Results, string Message)> SearchCommoditySupplierAsync(
        string commodityName,
        long minSupply,
        bool requireLargePad,
        string referenceSystem,
        double[]? referenceCoords,
        CancellationToken ct = default,
        bool forceRefresh = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<SpanshServiceStationItem>(), "Spansh service disposed.");
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshServiceStationItem>(), "Spansh está desactivado en Ajustes -> Integraciones.");
        if (string.IsNullOrWhiteSpace(commodityName))
            return (false, new List<SpanshServiceStationItem>(), "Mercancía vacía");

        string cacheKey = BuildSearchCacheKey("comm", $"{commodityName.Trim()}|{Math.Max(1, minSupply)}|{(requireLargePad ? 1 : 0)}", referenceSystem, referenceCoords);
        if (TryGetCachedSearch<SpanshServiceStationItem>(cacheKey, forceRefresh, out var cachedList, out string cachedMsg))
            return (true, cachedList, cachedMsg);

        var filters = new Dictionary<string, object>
        {
            ["market"] = new object[]
            {
                new { name = commodityName.Trim(), supply = new { comparison = "<=>", value = new[] { Math.Max(1, minSupply), 10000000 } } }
            }
        };
        if (requireLargePad)
            filters["has_large_pad"] = new { value = true };

        var res = await ExecuteStationSearchAsync(filters, referenceSystem, referenceCoords, ct);
        if (res.Success)
            StoreCachedSearch(cacheKey, res.Results, res.Message, DynamicSearchCacheTtl);
        return res;
    }

    public async Task<(bool Success, List<SpanshServiceStationItem> Results, string Message)> SearchShipOrModuleAsync(
        string query,
        bool isShip,
        bool liYongRuiDiscount,
        string referenceSystem,
        double[]? referenceCoords,
        CancellationToken ct = default,
        bool forceRefresh = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<SpanshServiceStationItem>(), "Spansh service disposed.");
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshServiceStationItem>(), "Spansh está desactivado en Ajustes -> Integraciones.");
        if (string.IsNullOrWhiteSpace(query))
            return (false, new List<SpanshServiceStationItem>(), "Introduce un nombre de nave o módulo");

        string cacheKey = BuildSearchCacheKey("item", $"{(isShip ? "S" : "M")}|{query.Trim()}|{(liYongRuiDiscount ? 1 : 0)}", referenceSystem, referenceCoords);
        if (TryGetCachedSearch<SpanshServiceStationItem>(cacheKey, forceRefresh, out var cachedList, out string cachedMsg))
            return (true, cachedList, cachedMsg);

        var filters = new Dictionary<string, object>();
        if (isShip)
            filters["ships"] = new object[] { new { name = new[] { query.Trim() } } };
        else
            filters["modules"] = new object[] { new { name = new[] { query.Trim() } } };

        if (liYongRuiDiscount)
            filters["controlling_power"] = new { value = new[] { "Li Yong-Rui" } };

        var res = await ExecuteStationSearchAsync(filters, referenceSystem, referenceCoords, ct);
        if (res.Success)
            StoreCachedSearch(cacheKey, res.Results, res.Message, DynamicSearchCacheTtl);
        return res;
    }

    private async Task<(bool Success, List<SpanshServiceStationItem> Results, string Message)> ExecuteStationSearchAsync(
        Dictionary<string, object> filters,
        string referenceSystem,
        double[]? referenceCoords,
        CancellationToken ct)
    {
        var payload = new Dictionary<string, object>
        {
            ["filters"] = filters,
            ["sort"] = new object[] { new { distance = new { direction = "asc" } } },
            ["size"] = 8,
            ["page"] = 0
        };
        SetReferenceLocation(payload, referenceSystem, referenceCoords);

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            string json = JsonSerializer.Serialize(payload);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await _httpClient.PostHeadersReadAsync("https://spansh.co.uk/api/stations/search", content, effectiveCt).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, new List<SpanshServiceStationItem>(), $"Spansh HTTP {(int)resp.StatusCode}");

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 4 * 1024 * 1024, effectiveCt).ConfigureAwait(false);
            var results = ParseStationSearchResults(doc.RootElement);
            return (true, results, $"Spansh: {results.Count}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            return (false, new List<SpanshServiceStationItem>(), "Spansh service disposed.");
        }
        catch (Exception ex)
        {
            return (false, new List<SpanshServiceStationItem>(), $"Spansh: {ex.Message}");
        }
    }

    internal static List<SpanshServiceStationItem> ParseStationSearchResults(JsonElement root)
    {
        var results = new List<SpanshServiceStationItem>();
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("results", out var arr) ||
            arr.ValueKind != JsonValueKind.Array)
            return results;

        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            string sys = GetStr(item, "system_name") ?? "";
            string sta = GetStr(item, "name") ?? "";
            double distLy = Math.Round(GetDouble(item, "distance") ?? 0, 1);
            double distLs = Math.Round(GetDouble(item, "distance_to_arrival") ?? 0, 0);
            bool hasLarge = item.TryGetProperty("has_large_pad", out var lp) && lp.ValueKind == JsonValueKind.True;
            string pad = hasLarge ? "L" : "M/S";
            string type = GetStr(item, "type") ?? "";
            double? sx = GetDouble(item, "system_x") ?? GetDouble(item, "x");
            double? sy = GetDouble(item, "system_y") ?? GetDouble(item, "y");
            double? sz = GetDouble(item, "system_z") ?? GetDouble(item, "z");
            if (!string.IsNullOrWhiteSpace(sys) && !string.IsNullOrWhiteSpace(sta))
            {
                results.Add(new SpanshServiceStationItem(
                    sys,
                    sta,
                    $"{distLy:0.0} AL",
                    pad,
                    string.IsNullOrWhiteSpace(type) ? $"{distLs:N0} LS" : $"{type} · {distLs:N0} LS",
                    sx, sy, sz));
            }
        }
        return results;
    }

    public async Task<(bool Success, List<SpanshMiningRingItem> Results, string Message)> SearchMiningRingsAsync(
        string mineralName,
        string referenceSystem,
        double[]? referenceCoords,
        CancellationToken ct = default,
        bool forceRefresh = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<SpanshMiningRingItem>(), "Spansh service disposed.");
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshMiningRingItem>(), "Spansh está desactivado en Ajustes -> Integraciones.");
        if (string.IsNullOrWhiteSpace(mineralName))
            return (false, new List<SpanshMiningRingItem>(), "Mineral vacío");

        string cleanMineral = mineralName.Trim();
        string cacheKey = BuildSearchCacheKey("mining", cleanMineral, referenceSystem, referenceCoords);
        if (TryGetCachedSearch<SpanshMiningRingItem>(cacheKey, forceRefresh, out var cachedList, out string cachedMsg))
            return (true, cachedList, cachedMsg);

        var filters = new Dictionary<string, object>
        {
            ["reserve_level"] = new { value = new[] { "Pristine" } },
            ["rings"] = new object[]
            {
                new
                {
                    signals = new object[]
                    {
                        new { name = new[] { cleanMineral }, count = new { comparison = "<=>", value = new[] { 1, 20 } } }
                    }
                }
            }
        };

        var payload = new Dictionary<string, object>
        {
            ["filters"] = filters,
            ["sort"] = new object[] { new { distance = new { direction = "asc" } } },
            ["size"] = 8,
            ["page"] = 0
        };
        SetReferenceLocation(payload, referenceSystem, referenceCoords);

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            string json = JsonSerializer.Serialize(payload);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await _httpClient.PostHeadersReadAsync("https://spansh.co.uk/api/bodies/search", content, effectiveCt).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, new List<SpanshMiningRingItem>(), $"Spansh HTTP {(int)resp.StatusCode}");

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 4 * 1024 * 1024, effectiveCt).ConfigureAwait(false);
            var list = new List<SpanshMiningRingItem>();
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("results", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;
                    string sys = GetStr(item, "system_name") ?? "";
                    string bName = GetStr(item, "name") ?? "";
                    double distLy = Math.Round(GetDouble(item, "distance") ?? 0, 1);

                    string ringName = bName;
                    string ringType = "";
                    string signalsText = cleanMineral;
                    if (item.TryGetProperty("rings", out var rings) && rings.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var r in rings.EnumerateArray())
                        {
                            if (r.ValueKind == JsonValueKind.Object &&
                                r.TryGetProperty("signals", out var sigs) &&
                                sigs.ValueKind == JsonValueKind.Array)
                            {
                                var matched = new List<string>();
                                foreach (var s in sigs.EnumerateArray())
                                {
                                    if (s.ValueKind != JsonValueKind.Object)
                                        continue;
                                    string sn = GetStr(s, "name") ?? "";
                                    int cnt = GetInt(s, "count") ?? 0;
                                    if (sn.Equals(cleanMineral, StringComparison.OrdinalIgnoreCase) && cnt > 0)
                                        matched.Add($"{sn} ×{cnt}");
                                }
                                if (matched.Count > 0)
                                {
                                    ringName = GetStr(r, "name") ?? bName;
                                    ringType = GetStr(r, "type") ?? "";
                                    signalsText = string.Join(", ", matched);
                                    break;
                                }
                            }
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(sys))
                        list.Add(new SpanshMiningRingItem(sys, bName, ringName, ringType, $"{distLy:0.0} AL", signalsText));
                }
            }
            string msg = $"Spansh: {list.Count}";
            StoreCachedSearch(cacheKey, list, msg, StaticSearchCacheTtl);
            return (true, list, msg);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            return (false, new List<SpanshMiningRingItem>(), "Spansh service disposed.");
        }
        catch (Exception ex)
        {
            return (false, new List<SpanshMiningRingItem>(), $"Spansh: {ex.Message}");
        }
    }

    /// <summary>
    /// Searches nearby landable planetary bodies containing a target raw material or matching a subtype via Spansh /api/bodies/search.
    /// </summary>
    public async Task<(bool Success, List<SpanshBodySearchItem> Results, string Message)> SearchBodiesAsync(
        string query,
        string referenceSystem,
        double[]? starPos,
        double maxDistanceLy = 100,
        CancellationToken ct = default,
        bool forceRefresh = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<SpanshBodySearchItem>(), "Spansh service disposed.");
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshBodySearchItem>(), "Spansh API is disabled.");

        string cleanQuery = (query ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanQuery))
            return (false, new List<SpanshBodySearchItem>(), "Enter a material or body type.");

        double clampedDist = FiniteClamp(maxDistanceLy, 10, 500, 100);
        string cacheKey = BuildSearchCacheKey("bodies", $"{cleanQuery}|{clampedDist:0}", referenceSystem, starPos);
        if (TryGetCachedSearch<SpanshBodySearchItem>(cacheKey, forceRefresh, out var cachedList, out string cachedMsg))
            return (true, cachedList, cachedMsg);

        var filters = new Dictionary<string, object>
        {
            ["is_landable"] = new { value = true },
            ["distance"] = new { min = "0", max = clampedDist.ToString("0", CultureInfo.InvariantCulture) },
            ["materials"] = new[] { new { name = cleanQuery, value = new[] { 1.0, 100.0 } } }
        };

        var payload = new Dictionary<string, object>
        {
            ["filters"] = filters,
            ["sort"] = new[] { new Dictionary<string, object> { ["distance"] = new { direction = "asc" } } },
            ["size"] = 20,
            ["page"] = 0
        };
        SetReferenceLocation(payload, referenceSystem, starPos);

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await _httpClient.PostHeadersReadAsync("https://spansh.co.uk/api/bodies/search", content, effectiveCt).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, new List<SpanshBodySearchItem>(), $"Spansh HTTP {(int)resp.StatusCode}");

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 4 * 1024 * 1024, effectiveCt).ConfigureAwait(false);
            var list = new List<SpanshBodySearchItem>();
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("results", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var b in arr.EnumerateArray())
                {
                    if (b.ValueKind != JsonValueKind.Object)
                        continue;
                    string sys = GetStr(b, "system_name") ?? "";
                    string name = GetStr(b, "name") ?? "";
                    string subType = GetStr(b, "subtype") ?? "";
                    double dist = Math.Round(GetDouble(b, "distance") ?? 0, 1);
                    double? grav = GetDouble(b, "gravity") is double g ? Math.Round(g, 2) : null;
                    bool landable = b.TryGetProperty("is_landable", out var lp) && lp.ValueKind == JsonValueKind.True;

                    string mats = "";
                    if (b.TryGetProperty("materials", out var mArr) && mArr.ValueKind == JsonValueKind.Array)
                    {
                        mats = string.Join(", ", mArr.EnumerateArray().Take(4).Select(static m =>
                        {
                            if (m.ValueKind != JsonValueKind.Object)
                                return "";
                            string mn = GetStr(m, "name") ?? "";
                            double pct = GetDouble(m, "share") ?? 0;
                            return !string.IsNullOrWhiteSpace(mn) ? $"{mn} {pct:0.0}%" : "";
                        }).Where(static s => !string.IsNullOrWhiteSpace(s)));
                    }

                    if (!string.IsNullOrWhiteSpace(name))
                        list.Add(new SpanshBodySearchItem(sys, name, subType, dist, grav, landable, mats));
                }
            }

            string msg = $"Spansh Bodies: {list.Count}";
            StoreCachedSearch(cacheKey, list, msg, StaticSearchCacheTtl);
            return (true, list, msg);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            return (false, new List<SpanshBodySearchItem>(), "Spansh service disposed.");
        }
        catch (Exception ex)
        {
            return (false, new List<SpanshBodySearchItem>(), $"Spansh: {ex.Message}");
        }
    }

    /// <summary>
    /// Searches nearby Fleet Carriers offering a specific service (e.g., Vista Genomics, Repair, Shipyard) via Spansh /api/stations/search.
    /// </summary>
    public async Task<(bool Success, List<SpanshCarrierSearchItem> Results, string Message)> SearchFleetCarriersAsync(
        string requiredService,
        string referenceSystem,
        double[]? starPos,
        double maxDistanceLy = 500,
        CancellationToken ct = default,
        bool forceRefresh = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<SpanshCarrierSearchItem>(), "Spansh service disposed.");
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshCarrierSearchItem>(), "Spansh API is disabled.");

        double clampedDist = FiniteClamp(maxDistanceLy, 25, 2500, 500);
        string cacheKey = BuildSearchCacheKey("carriers", $"{(requiredService ?? "").Trim()}|{clampedDist:0}", referenceSystem, starPos);
        if (TryGetCachedSearch<SpanshCarrierSearchItem>(cacheKey, forceRefresh, out var cachedList, out string cachedMsg))
            return (true, cachedList, cachedMsg);

        var filters = new Dictionary<string, object>
        {
            ["type"] = new { value = new[] { "Drake-Class Carrier" } },
            ["distance"] = new { min = "0", max = clampedDist.ToString("0", CultureInfo.InvariantCulture) }
        };
        if (!string.IsNullOrWhiteSpace(requiredService))
            filters["services"] = new { value = new[] { requiredService.Trim() } };

        var payload = new Dictionary<string, object>
        {
            ["filters"] = filters,
            ["sort"] = new[] { new Dictionary<string, object> { ["distance"] = new { direction = "asc" } } },
            ["size"] = 20,
            ["page"] = 0
        };
        SetReferenceLocation(payload, referenceSystem, starPos);

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await _httpClient.PostHeadersReadAsync("https://spansh.co.uk/api/stations/search", content, effectiveCt).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, new List<SpanshCarrierSearchItem>(), $"Spansh HTTP {(int)resp.StatusCode}");

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 4 * 1024 * 1024, effectiveCt).ConfigureAwait(false);
            var list = ParseCarrierSearchResults(doc.RootElement);
            string msg = $"Spansh Carriers: {list.Count}";
            StoreCachedSearch(cacheKey, list, msg, DynamicSearchCacheTtl);
            return (true, list, msg);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            return (false, new List<SpanshCarrierSearchItem>(), "Spansh service disposed.");
        }
        catch (Exception ex)
        {
            return (false, new List<SpanshCarrierSearchItem>(), $"Spansh: {ex.Message}");
        }
    }

    internal static List<SpanshCarrierSearchItem> ParseCarrierSearchResults(JsonElement root)
    {
        var list = new List<SpanshCarrierSearchItem>();
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("results", out var arr) ||
            arr.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var st in arr.EnumerateArray())
        {
            if (st.ValueKind != JsonValueKind.Object)
                continue;
            string callsign = GetStr(st, "name") ?? "";
            string sys = GetStr(st, "system_name") ?? "";
            double dist = Math.Round(GetDouble(st, "distance") ?? 0, 1);
            string updatedRaw = GetStr(st, "updated_at") ?? "";
            string updatedDisp = DateTimeOffset.TryParse(updatedRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
                ? dt.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.CurrentCulture)
                : "—";

            string servicesSummary = "";
            if (st.TryGetProperty("services", out var svArr) && svArr.ValueKind == JsonValueKind.Array)
            {
                servicesSummary = string.Join(", ", svArr.EnumerateArray().Take(5)
                    .Select(static s => s.ValueKind switch
                    {
                        JsonValueKind.Object => GetStr(s, "name") ?? "",
                        JsonValueKind.String => s.GetString() ?? "",
                        _ => ""
                    })
                    .Where(static x => !string.IsNullOrWhiteSpace(x)));
            }

            if (!string.IsNullOrWhiteSpace(callsign))
                list.Add(new SpanshCarrierSearchItem(callsign, sys, dist, servicesSummary, updatedDisp));
        }

        return list;
    }

    public async Task<(bool Success, List<SpanshRouteWaypoint> Waypoints, string Message)> PlotSpanshRouteAsync(
        string mode,
        string fromSystem,
        string toSystem,
        double jumpRange,
        long carrierUsedMass = 0,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<SpanshRouteWaypoint>(), "Spansh service disposed.");
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshRouteWaypoint>(), "Spansh está desactivado en Ajustes -> Integraciones.");
        if (!HttpClientHeaderDefaults.IsValidSystemName(fromSystem))
            return (false, new List<SpanshRouteWaypoint>(), "Sistema de origen desconocido");

        string clampedRange = FiniteClamp(jumpRange, 10, 120, 40).ToString("0.0", CultureInfo.InvariantCulture);
        string endpoint;
        var form = new List<KeyValuePair<string, string>>();
        if (mode is not ("carrier" or "tourist" or "galaxy"))
            form.Add(new("from", fromSystem.Trim()));

        switch (mode)
        {
            case "neutron":
                if (!HttpClientHeaderDefaults.IsValidSystemName(toSystem))
                    return (false, new List<SpanshRouteWaypoint>(), "Introduce sistema de destino");
                endpoint = "https://spansh.co.uk/api/route";
                form.Add(new("to", toSystem.Trim()));
                form.Add(new("range", clampedRange));
                form.Add(new("efficiency", "60"));
                break;

            case "riches":
                endpoint = "https://spansh.co.uk/api/riches/route";
                if (HttpClientHeaderDefaults.IsValidSystemName(toSystem))
                    form.Add(new("to", toSystem.Trim()));
                form.Add(new("range", clampedRange));
                form.Add(new("radius", "30"));
                form.Add(new("max_results", "20"));
                form.Add(new("min_value", "300000"));
                form.Add(new("max_distance", "5000"));
                form.Add(new("loop", HttpClientHeaderDefaults.IsValidSystemName(toSystem) ? "0" : "1"));
                break;

            case "exomastery":
                endpoint = "https://spansh.co.uk/api/exomastery/route";
                if (HttpClientHeaderDefaults.IsValidSystemName(toSystem))
                    form.Add(new("to", toSystem.Trim()));
                form.Add(new("range", clampedRange));
                form.Add(new("radius", "30"));
                form.Add(new("max_results", "20"));
                form.Add(new("min_value", "1000000"));
                form.Add(new("max_distance", "5000"));
                form.Add(new("loop", HttpClientHeaderDefaults.IsValidSystemName(toSystem) ? "0" : "1"));
                break;

            case "carrier":
                if (!HttpClientHeaderDefaults.IsValidSystemName(toSystem))
                    return (false, new List<SpanshRouteWaypoint>(), "Introduce sistema de destino");
                endpoint = "https://spansh.co.uk/api/fleetcarrier/route";
                form.Add(new("source", fromSystem.Trim()));
                form.Add(new("destinations", toSystem.Trim()));
                form.Add(new("capacity_used", Math.Max(0, carrierUsedMass).ToString(CultureInfo.InvariantCulture)));
                break;

            case "ammonia":
                endpoint = "https://spansh.co.uk/api/ammonia/route";
                if (HttpClientHeaderDefaults.IsValidSystemName(toSystem))
                    form.Add(new("to", toSystem.Trim()));
                form.Add(new("range", clampedRange));
                form.Add(new("radius", "40"));
                form.Add(new("max_results", "20"));
                form.Add(new("max_distance", "5000"));
                form.Add(new("loop", HttpClientHeaderDefaults.IsValidSystemName(toSystem) ? "0" : "1"));
                break;

            case "tourist":
                endpoint = "https://spansh.co.uk/api/tourist/route";
                if (HttpClientHeaderDefaults.IsValidSystemName(toSystem))
                    form.Add(new("destination", toSystem.Trim()));
                form.Add(new("source", fromSystem.Trim()));
                form.Add(new("range", clampedRange));
                form.Add(new("loop", HttpClientHeaderDefaults.IsValidSystemName(toSystem) ? "0" : "1"));
                break;

            case "galaxy":
                if (!HttpClientHeaderDefaults.IsValidSystemName(toSystem))
                    return (false, new List<SpanshRouteWaypoint>(), "Introduce sistema de destino");
                endpoint = "https://spansh.co.uk/api/generic/route";
                form.Add(new("source", fromSystem.Trim()));
                form.Add(new("destination", toSystem.Trim()));
                form.Add(new("range", clampedRange));
                form.Add(new("supercharge_multiplier", "4"));
                break;

            default:
                return (false, new List<SpanshRouteWaypoint>(), "Modo de ruta desconocido");
        }

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            using var content = new FormUrlEncodedContent(form);
            using var postResp = await _httpClient.PostHeadersReadAsync(endpoint, content, effectiveCt).ConfigureAwait(false);
            if (!postResp.IsSuccessStatusCode)
                return (false, new List<SpanshRouteWaypoint>(), $"Spansh HTTP {(int)postResp.StatusCode}");

            using var postDoc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(postResp.Content, 1024 * 1024, effectiveCt).ConfigureAwait(false);
            string? jobId = GetStr(postDoc.RootElement, "job");
            if (string.IsNullOrWhiteSpace(jobId))
                return (false, new List<SpanshRouteWaypoint>(), GetStr(postDoc.RootElement, "error") ?? "Spansh no devolvió job ID");

            var (resultDoc, pollError) = await PollSpanshJobAsync(jobId, effectiveCt).ConfigureAwait(false);
            if (resultDoc is null)
                return (false, new List<SpanshRouteWaypoint>(), pollError ?? "Tiempo de espera agotado en Spansh");

            using (resultDoc)
            {
                var waypoints = ParseSpanshRouteResult(mode, resultDoc.RootElement);
                return (true, waypoints, $"Spansh: {waypoints.Count} paradas");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            return (false, new List<SpanshRouteWaypoint>(), "Spansh service disposed.");
        }
        catch (Exception ex)
        {
            return (false, new List<SpanshRouteWaypoint>(), $"Spansh: {ex.Message}");
        }
    }

    public async Task<(bool Success, List<SpanshTradeHopItem> Hops, string Message)> PlotTradeRouteAsync(
        string fromSystem,
        string fromStation,
        int cargoCapacity,
        long maxBudget,
        double jumpRange,
        bool requireLargePad,
        CancellationToken ct = default,
        bool forceRefresh = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<SpanshTradeHopItem>(), "Spansh service disposed.");
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshTradeHopItem>(), "Spansh está desactivado en Ajustes -> Integraciones.");
        if (!HttpClientHeaderDefaults.IsValidSystemName(fromSystem))
            return (false, new List<SpanshTradeHopItem>(), "Sistema actual desconocido");

        double clampedJump = FiniteClamp(jumpRange, 15, 80, 30);
        int clampedCargo = Math.Clamp(cargoCapacity > 0 ? cargoCapacity : 100, 1, 794);
        long clampedBudget = Math.Clamp(maxBudget > 0 ? maxBudget : 10_000_000, 10_000, 500_000_000);
        string cacheKey = $"trade|{fromSystem.Trim().ToUpperInvariant()}|{(fromStation ?? "").Trim().ToUpperInvariant()}|{clampedCargo}|{clampedBudget}|{clampedJump:0.0}|{(requireLargePad ? 1 : 0)}";
        if (TryGetCachedSearch<SpanshTradeHopItem>(cacheKey, forceRefresh, out var cachedList, out string cachedMsg))
            return (true, cachedList, cachedMsg);

        var form = new List<KeyValuePair<string, string>>
        {
            new("system", fromSystem.Trim()),
            new("max_hops", "4"),
            new("max_hop_distance", clampedJump.ToString("0.0", CultureInfo.InvariantCulture)),
            new("max_cargo", clampedCargo.ToString(CultureInfo.InvariantCulture)),
            new("max_price", clampedBudget.ToString(CultureInfo.InvariantCulture)),
            new("requires_large_pad", requireLargePad ? "1" : "0"),
            new("allow_planetary", "0"),
            new("allow_player_owned", "0"),
            new("unique", "0")
        };
        if (!string.IsNullOrWhiteSpace(fromStation))
            form.Add(new("station", fromStation.Trim()));

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            using var content = new FormUrlEncodedContent(form);
            using var postResp = await _httpClient.PostHeadersReadAsync("https://spansh.co.uk/api/trade/route", content, effectiveCt).ConfigureAwait(false);
            if (!postResp.IsSuccessStatusCode)
                return (false, new List<SpanshTradeHopItem>(), $"Spansh HTTP {(int)postResp.StatusCode}");

            using var postDoc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(postResp.Content, 1024 * 1024, effectiveCt).ConfigureAwait(false);
            string? jobId = GetStr(postDoc.RootElement, "job");
            if (string.IsNullOrWhiteSpace(jobId))
                return (false, new List<SpanshTradeHopItem>(), GetStr(postDoc.RootElement, "error") ?? "Spansh no devolvió job ID");

            var (resultDoc, pollError) = await PollSpanshJobAsync(jobId, effectiveCt).ConfigureAwait(false);
            if (resultDoc is null)
                return (false, new List<SpanshTradeHopItem>(), pollError ?? "Tiempo de espera agotado en Spansh");

            using (resultDoc)
            {
                var hops = ParseTradeRouteHops(resultDoc.RootElement);
                string msg = $"Spansh: {hops.Count} tramos";
                StoreCachedSearch(cacheKey, hops, msg, DynamicSearchCacheTtl);
                return (true, hops, msg);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            return (false, new List<SpanshTradeHopItem>(), "Spansh service disposed.");
        }
        catch (Exception ex)
        {
            return (false, new List<SpanshTradeHopItem>(), $"Spansh: {ex.Message}");
        }
    }

    internal static List<SpanshTradeHopItem> ParseTradeRouteHops(JsonElement root)
    {
        var hops = new List<SpanshTradeHopItem>();
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("result", out var resArr) ||
            resArr.ValueKind != JsonValueKind.Array)
            return hops;

        int idx = 1;
        foreach (var hop in resArr.EnumerateArray())
        {
            if (hop.ValueKind != JsonValueKind.Object)
                continue;
            string srcSys = GetStr(hop, "source", "system") ?? "";
            string srcSta = GetStr(hop, "source", "station") ?? "";
            string dstSys = GetStr(hop, "destination", "system") ?? "";
            string dstSta = GetStr(hop, "destination", "station") ?? "";
            double dist = Math.Round(GetDouble(hop, "distance") ?? 0, 1);
            long profit = GetLong(hop, "total_profit") ?? 0;

            string commSummary = "";
            if (hop.TryGetProperty("commodities", out var cArr) && cArr.ValueKind == JsonValueKind.Array)
            {
                commSummary = string.Join(", ", cArr.EnumerateArray().Select(static c =>
                {
                    if (c.ValueKind != JsonValueKind.Object)
                        return "";
                    string cn = GetStr(c, "name") ?? "";
                    int amt = GetInt(c, "amount") ?? 0;
                    return amt > 0 ? $"{cn} ×{amt}" : cn;
                }).Where(static x => !string.IsNullOrWhiteSpace(x)));
            }

            hops.Add(new SpanshTradeHopItem(idx++, srcSys, srcSta, dstSys, dstSta, commSummary, $"{profit:N0} CR", $"{dist:0.0} AL"));
        }

        return hops;
    }

    private async Task<(JsonDocument? Doc, string? Error)> PollSpanshJobAsync(string jobId, CancellationToken ct = default)
    {
        string url = $"https://spansh.co.uk/api/results/{Uri.EscapeDataString(jobId)}";
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadlineCts.CancelAfter(TimeSpan.FromSeconds(50));
        CancellationToken pollCt = deadlineCts.Token;

        try
        {
            for (int attempt = 0; attempt < 25; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1200), _timeProvider, pollCt).ConfigureAwait(false);
                using var resp = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, pollCt).ConfigureAwait(false);
                int code = (int)resp.StatusCode;
                if (!resp.IsSuccessStatusCode)
                {
                    if (code == 429)
                    {
                        TimeSpan wait = HttpClientHeaderDefaults.TryGetRetryAfterDelay(resp, TimeSpan.FromSeconds(15), _timeProvider)
                            ?? TimeSpan.FromSeconds(3);
                        await Task.Delay(wait, _timeProvider, pollCt).ConfigureAwait(false);
                        continue;
                    }
                    if (code >= 400 && code < 500)
                    {
                        string? errText = null;
                        try
                        {
                            using var errDoc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 64 * 1024, pollCt).ConfigureAwait(false);
                            errText = GetStr(errDoc.RootElement, "error");
                        }
                        catch
                        {
                        }
                        return (null, !string.IsNullOrWhiteSpace(errText) ? $"Spansh: {errText}" : $"Spansh HTTP {code}");
                    }
                    continue;
                }

                JsonDocument? doc = null;
                try
                {
                    doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 4 * 1024 * 1024, pollCt).ConfigureAwait(false);
                    string? errProp = GetStr(doc.RootElement, "error");
                    if (!string.IsNullOrWhiteSpace(errProp))
                        return (null, $"Spansh: {errProp}");

                    string status = GetStr(doc.RootElement, "status") ?? "";
                    if (status.Equals("ok", StringComparison.OrdinalIgnoreCase))
                    {
                        var resultDoc = doc;
                        doc = null;
                        return (resultDoc, null);
                    }
                    if (status.Equals("error", StringComparison.OrdinalIgnoreCase) ||
                        status.Equals("failed", StringComparison.OrdinalIgnoreCase))
                    {
                        return (null, "Spansh devolvió error al calcular la ruta.");
                    }
                }
                finally
                {
                    doc?.Dispose();
                }
            }
            return (null, "Tiempo de espera agotado en Spansh");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadlineCts.IsCancellationRequested)
        {
            return (null, "Tiempo de espera agotado en Spansh");
        }
    }

    internal static List<SpanshRouteWaypoint> ParseSpanshRouteResult(string mode, JsonElement root)
    {
        var list = new List<SpanshRouteWaypoint>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("result", out var res))
            return list;

        JsonElement jumpsArr;
        if (res.ValueKind == JsonValueKind.Array)
            jumpsArr = res;
        else if (res.ValueKind == JsonValueKind.Object &&
                 res.TryGetProperty("system_jumps", out var sj) &&
                 sj.ValueKind == JsonValueKind.Array)
            jumpsArr = sj;
        else if (res.ValueKind == JsonValueKind.Object &&
                 res.TryGetProperty("jumps", out var j) &&
                 j.ValueKind == JsonValueKind.Array)
            jumpsArr = j;
        else
            return list;

        int idx = 1;
        foreach (var item in jumpsArr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            string sys = GetStr(item, "system") ?? GetStr(item, "name") ?? "";
            if (string.IsNullOrWhiteSpace(sys))
                continue;

            double dist = GetDouble(item, "distance_jumped") ?? GetDouble(item, "distance") ?? 0;
            bool isNeutron = (item.TryGetProperty("neutron_star", out var nsp) && nsp.ValueKind == JsonValueKind.True) ||
                             (item.TryGetProperty("has_neutron", out var hnp) && hnp.ValueKind == JsonValueKind.True);
            double? wx = GetDouble(item, "x");
            double? wy = GetDouble(item, "y");
            double? wz = GetDouble(item, "z");
            string? starClass = GetStr(item, "star_class") ?? GetStr(item, "subtype");

            var detailParts = new List<string>();
            if (isNeutron) detailParts.Add("⚡ Neutrones");
            if (GetDouble(item, "fuel_used") is double fuelUsed)
                detailParts.Add($"Fuel: {fuelUsed.ToString("0.#", CultureInfo.InvariantCulture)} t");
            if (item.TryGetProperty("bodies", out var bArr) && bArr.ValueKind == JsonValueKind.Array && bArr.GetArrayLength() > 0)
            {
                var bodies = bArr.EnumerateArray()
                    .Select(static b => GetStr(b, "name") ?? "")
                    .Where(static n => !string.IsNullOrWhiteSpace(n))
                    .Take(3);
                detailParts.Add(string.Join(", ", bodies));
            }

            list.Add(new SpanshRouteWaypoint(idx++, sys, dist > 0 ? $"{dist:0.0} AL" : "—", string.Join(" · ", detailParts), isNeutron, false, wx, wy, wz, starClass));
        }

        return list;
    }

    public static List<SpanshRouteWaypoint> ParseSpanshCsvRoute(string filePath)
    {
        var list = new List<SpanshRouteWaypoint>();
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return list;

        try
        {
            var info = new FileInfo(filePath);
            if (info.Length > 10 * 1024 * 1024)
            {
                AppDiagnosticsLogger.Warn("Spansh", $"Refused oversized CSV route file ({info.Length} bytes).");
                return list;
            }
        }
        catch
        {
            return list;
        }

        static string[] SplitCsv(string line)
        {
            var res = new List<string>();
            var sb = new StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"')
                {
                    if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = !inQuotes;
                    }
                    continue;
                }
                if (c == ',' && !inQuotes)
                {
                    res.Add(sb.ToString().Trim());
                    sb.Clear();
                    continue;
                }
                sb.Append(c);
            }
            res.Add(sb.ToString().Trim());
            return res.ToArray();
        }

        try
        {
            using var enumerator = File.ReadLines(filePath).GetEnumerator();
            if (!enumerator.MoveNext())
                return list;

            string[] headers = SplitCsv(enumerator.Current);
            int sysIdx = Array.FindIndex(headers, static h => h.Contains("System", StringComparison.OrdinalIgnoreCase));
            if (sysIdx < 0) sysIdx = 0;

            int distIdx = Array.FindIndex(headers, static h => h.Equals("Distance", StringComparison.OrdinalIgnoreCase));
            if (distIdx < 0)
                distIdx = Array.FindIndex(headers, static h => h.Contains("Distance To Jump", StringComparison.OrdinalIgnoreCase));
            bool distIsArrivalLs = false;
            if (distIdx < 0)
            {
                distIdx = Array.FindIndex(headers, static h =>
                    h.Contains("Distance To Arrival", StringComparison.OrdinalIgnoreCase));
                if (distIdx >= 0)
                    distIsArrivalLs = true;
            }
            if (distIdx < 0)
                distIdx = Array.FindIndex(headers, static h => h.Contains("Distance", StringComparison.OrdinalIgnoreCase));

            int bodyIdx = Array.FindIndex(headers, static h => h.Contains("Body", StringComparison.OrdinalIgnoreCase));

            int fuelIdx = Array.FindIndex(headers, static h => h.Contains("Tritium", StringComparison.OrdinalIgnoreCase));
            string fuelLabel = "Tritio";
            if (fuelIdx < 0)
            {
                fuelIdx = Array.FindIndex(headers, static h => h.Contains("Fuel Used", StringComparison.OrdinalIgnoreCase));
                fuelLabel = "Combustible";
            }
            if (fuelIdx < 0)
            {
                fuelIdx = Array.FindIndex(headers, static h => h.Contains("Fuel", StringComparison.OrdinalIgnoreCase));
                fuelLabel = "Combustible";
            }

            int neutronIdx = Array.FindIndex(headers, static h => h.Contains("Neutron", StringComparison.OrdinalIgnoreCase));

            int idx = 1;
            int rows = 0;
            while (enumerator.MoveNext() && rows < 10_000)
            {
                rows++;
                string line = enumerator.Current;
                if (string.IsNullOrWhiteSpace(line)) continue;
                string[] cols = SplitCsv(line);
                if (sysIdx >= cols.Length || string.IsNullOrWhiteSpace(cols[sysIdx])) continue;

                string sys = cols[sysIdx];
                string dist = distIdx >= 0 && distIdx < cols.Length && !string.IsNullOrWhiteSpace(cols[distIdx])
                    ? $"{cols[distIdx]} {(distIsArrivalLs ? "LS" : "AL")}"
                    : "—";

                bool isNeutron = neutronIdx >= 0 && neutronIdx < cols.Length &&
                    (cols[neutronIdx].Equals("true", StringComparison.OrdinalIgnoreCase) ||
                     cols[neutronIdx].Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                     cols[neutronIdx].Equals("1", StringComparison.Ordinal));

                var details = new List<string>();
                if (isNeutron)
                    details.Add("⚡ Neutrones");
                if (bodyIdx >= 0 && bodyIdx < cols.Length && !string.IsNullOrWhiteSpace(cols[bodyIdx]))
                    details.Add(cols[bodyIdx]);
                if (fuelIdx >= 0 && fuelIdx < cols.Length && !string.IsNullOrWhiteSpace(cols[fuelIdx]))
                    details.Add($"{fuelLabel}: {cols[fuelIdx]} t");

                list.Add(new SpanshRouteWaypoint(idx++, sys, dist, string.Join(" · ", details), isNeutron, false));
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Spansh", $"Failed to read Spansh CSV route file '{filePath}': {ex.Message}");
        }

        return list;
    }

    private sealed record CachedRouteSpansh(RouteSystemSpanshSummary Summary, DateTimeOffset CachedAtUtc);
    private static readonly TimeSpan RouteSummaryCacheTtl = TimeSpan.FromMinutes(30);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CachedRouteSpansh> _routeSpanshCache =
        new(StringComparer.OrdinalIgnoreCase);
    private int _routeCachePruneLock;

    private async Task<RouteSystemSpanshSummary?> TryBuildRouteSummaryFromLocalCacheAsync(
        string systemName,
        DateTimeOffset now,
        CancellationToken ct)
    {
        SpanshSystemSnapshot? snap = null;
        var current = State.Snapshot;
        if (current is not null &&
            string.Equals(current.Name.Trim(), systemName, StringComparison.OrdinalIgnoreCase) &&
            now - current.FetchedAtUtc < CacheLifetime)
        {
            snap = current;
        }
        else
        {
            ulong cachedId64 = 0;
            lock (_cacheLock)
            {
                _systemNameToId64.TryGetValue(systemName, out cachedId64);
            }
            if (cachedId64 != 0)
            {
                var diskOrMem = await ReadCacheAsync(cachedId64, ct).ConfigureAwait(false);
                if (diskOrMem is not null &&
                    string.Equals(diskOrMem.Name.Trim(), systemName, StringComparison.OrdinalIgnoreCase) &&
                    now - diskOrMem.FetchedAtUtc < CacheLifetime)
                {
                    snap = diskOrMem;
                }
            }
        }

        if (snap is null)
            return null;

        int stationCount = 0;
        var topStations = new List<string>(4);
        foreach (var st in snap.Stations)
        {
            if (st.Type.Contains("Fleet Carrier", StringComparison.OrdinalIgnoreCase))
                continue;
            stationCount++;
            if (topStations.Count < 4 && !string.IsNullOrWhiteSpace(st.Name))
                topStations.Add(st.Name);
        }

        return new RouteSystemSpanshSummary(
            systemName,
            snap.BodyCount > 0 ? snap.BodyCount : snap.Bodies.Count,
            stationCount,
            string.Join(", ", topStations),
            snap.Allegiance,
            snap.Government,
            snap.Economy,
            snap.Security,
            snap.Population,
            snap.PowerInfo);
    }

    /// <summary>
    /// Side-effect-free, cached Spansh system lookup for a route jump (stations, bodies, economy, security, Powerplay).
    /// Respects AppConfig.EnableSpanshSystemData and never mutates the active system snapshot.
    /// </summary>
    public async Task<RouteSystemSpanshSummary?> LookupRouteSystemSpanshAsync(string systemName, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            !_configService.Current.EnableSpanshSystemData ||
            !HttpClientHeaderDefaults.IsValidSystemName(systemName))
            return null;

        string key = systemName.Trim();
        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (_routeSpanshCache.TryGetValue(key, out var cached) && now - cached.CachedAtUtc < RouteSummaryCacheTtl)
            return cached.Summary;

        if (await TryBuildRouteSummaryFromLocalCacheAsync(key, now, ct).ConfigureAwait(false) is { } localSummary)
        {
            _routeSpanshCache[key] = new CachedRouteSpansh(localSummary, now);
            return localSummary;
        }
        if (_routeSpanshCache.Count >= 250 && Interlocked.CompareExchange(ref _routeCachePruneLock, 1, 0) == 0)
        {
            try
            {
                foreach (string k in _routeSpanshCache.Where(kv => now - kv.Value.CachedAtUtc >= RouteSummaryCacheTtl).Select(static kv => kv.Key).ToList())
                    _routeSpanshCache.TryRemove(k, out _);
                if (_routeSpanshCache.Count >= 250)
                {
                    foreach (string k in _routeSpanshCache.OrderBy(static kv => kv.Value.CachedAtUtc).Take(50).Select(static kv => kv.Key).ToList())
                        _routeSpanshCache.TryRemove(k, out _);
                }
            }
            finally
            {
                Volatile.Write(ref _routeCachePruneLock, 0);
            }
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            var token = timeoutCts.Token;

            var payload = new
            {
                filters = new { name = new { value = key } },
                size = 1,
                page = 0
            };
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await _httpClient.PostHeadersReadAsync("https://spansh.co.uk/api/systems/search", content, token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 2 * 1024 * 1024, token).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("results", out var results) ||
                results.ValueKind != JsonValueKind.Array ||
                results.GetArrayLength() == 0)
            {
                return null;
            }

            var sys = results[0];
            if (sys.ValueKind != JsonValueKind.Object)
                return null;
            string matchedName = GetStr(sys, "name") ?? "";
            if (!string.Equals(matchedName.Trim(), key, StringComparison.OrdinalIgnoreCase))
                return null;

            int bodyCount = GetInt(sys, "body_count") ?? 0;
            string allegiance = GetStr(sys, "allegiance") ?? "";
            string government = GetStr(sys, "government") ?? "";
            string economy = GetStr(sys, "primary_economy") ?? "";
            string security = GetStr(sys, "security") ?? "";
            long population = GetLong(sys, "population") ?? 0;

            string power = GetStr(sys, "controlling_power") ?? "";
            string powerState = GetStr(sys, "power_state") ?? "";
            string powerInfo = !string.IsNullOrWhiteSpace(power)
                ? (!string.IsNullOrWhiteSpace(powerState) ? $"{power} ({powerState})" : power)
                : "";

            int stationCount = 0;
            var topStations = new List<string>();
            if (sys.TryGetProperty("stations", out var stArr) && stArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var st in stArr.EnumerateArray())
                {
                    if (st.ValueKind != JsonValueKind.Object)
                        continue;
                    string stType = GetStr(st, "type") ?? "";
                    if (stType.Contains("Fleet Carrier", StringComparison.OrdinalIgnoreCase))
                        continue;
                    stationCount++;
                    if (topStations.Count < 4)
                    {
                        string sn = GetStr(st, "name") ?? "";
                        if (!string.IsNullOrWhiteSpace(sn))
                            topStations.Add(sn);
                    }
                }
            }

            var summary = new RouteSystemSpanshSummary(
                key,
                bodyCount,
                stationCount,
                string.Join(", ", topStations),
                allegiance,
                government,
                economy,
                security,
                population,
                powerInfo);
            _routeSpanshCache[key] = new CachedRouteSpansh(summary, now);
            return summary;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}

public sealed record SpanshServiceStationItem(
    string SystemName,
    string StationName,
    string DistanceDisplay,
    string LandingPad,
    string Detail,
    double? X = null,
    double? Y = null,
    double? Z = null);

public sealed record SpanshMiningRingItem(
    string SystemName,
    string BodyName,
    string RingName,
    string RingType,
    string DistanceDisplay,
    string Signals);

public sealed record SpanshRouteWaypoint(
    int Index,
    string SystemName,
    string DistanceDisplay,
    string Details,
    bool IsNeutron,
    bool Completed,
    double? X = null,
    double? Y = null,
    double? Z = null,
    string? StarClass = null)
{
    public string StatusDisplay => Completed ? "✓" : (IsNeutron ? "⚡" : "•");
}

public sealed record SpanshTradeHopItem(
    int Hop,
    string FromSystem,
    string FromStation,
    string ToSystem,
    string ToStation,
    string Commodity,
    string ProfitDisplay,
    string DistanceDisplay)
{
    public string RouteDisplay => $"{FromSystem} ({FromStation}) → {ToSystem} ({ToStation})";
}
