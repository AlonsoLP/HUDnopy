// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/SpanshSystemDataService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Spansh API client for system intel, route plotting, trade, mining rings, and station search.
// -----------------------------------------------------------------------------

using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Spansh API client for system intel, route plotting, trade, mining rings, and station search.
/// </summary>
public sealed class SpanshSystemDataService : IDisposable
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(6);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(15);
    private const int MaxDisplayedRecords = 100;
    private static readonly JsonSerializerOptions SharedJsonOptions = HttpClientHeaderDefaults.CaseInsensitiveJsonOptions;

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly TimeProvider _timeProvider;
    private readonly HttpClient _httpClient;
    private readonly string _cachePath;
    private readonly Lock _sync = new();
    private CancellationTokenSource? _activeRequest;
    private ulong? _activeId64;
    private DateTimeOffset _retryAfterUtc;
    private SpanshSystemDataState _state = new(
        SpanshSystemDataStatus.Disabled, null, false);
    private bool _disposed;

    public event Action<SpanshSystemDataState>? StateChanged;

    public SpanshSystemDataState State
    {
        get
        {
            lock (_sync)
                return _state;
        }
    }

    public SpanshSystemDataService(ConfigService configService, EliteFileWatcherService fileWatcher, TimeProvider? timeProvider = null)
    {
        _configService = configService;
        _fileWatcher = fileWatcher;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _httpClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(20));
        _cachePath = HttpClientHeaderDefaults.GetLocalDataPath("Spansh", "current-system.json");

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
        SpanshSystemDataState? changedState = null;
        ulong id64 = 0;
        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_sync)
        {
            if (_disposed)
                return;

            if (!_configService.Current.EnableSpanshSystemData)
            {
                requestToCancel = _activeRequest;
                _activeRequest = null;
                _activeId64 = null;
                _retryAfterUtc = default;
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
                _state = changedState;
        }

        if (requestToCancel is not null)
        {
            try { requestToCancel.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (changedState is not null)
        {
            if (changedState.Status is SpanshSystemDataStatus.Disabled or SpanshSystemDataStatus.WaitingForSystem)
                _fileWatcher.SyncSpanshSystemBodies(null);
            StateChanged?.Invoke(changedState);
        }
        if (requestToStart is not null)
            _ = LoadSystemAsync(id64, requestToStart);
    }

    private async Task LoadSystemAsync(ulong id64, CancellationTokenSource request)
    {
        CancellationToken cancellationToken = request.Token;
        try
        {
            SpanshSystemSnapshot? cached = await ReadCacheAsync(id64, cancellationToken);
            if (cached is not null)
            {
                bool isStale = DateTimeOffset.UtcNow - cached.FetchedAtUtc >= CacheLifetime;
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
                cancellationToken);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var dump = await JsonSerializer.DeserializeAsync<SpanshApiDump>(
                stream, SharedJsonOptions, cancellationToken);
            if (dump?.System is null ||
                dump.System.Id64.HasValue && dump.System.Id64.Value != id64)
                throw new InvalidDataException("Spansh returned a system dump with a mismatched ID64.");

            SpanshSystemSnapshot snapshot = CreateSnapshot(dump.System, id64);
            await EnrichSnapshotWithEdsmStationsAsync(snapshot, cancellationToken);
            await WriteCacheAsync(snapshot, cancellationToken);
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
                    _retryAfterUtc = DateTimeOffset.UtcNow + RetryDelay;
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
                    _retryAfterUtc = DateTimeOffset.UtcNow + RetryDelay;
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
            if (_disposed ||
                !_configService.Current.EnableSpanshSystemData ||
                _activeId64 != id64 ||
                !ReferenceEquals(_activeRequest, request))
                return false;
            _state = state;
        }

        _fileWatcher.SyncSpanshSystemBodies(state.Snapshot);
        StateChanged?.Invoke(state);
        return true;
    }

    private const int CurrentCacheSchemaVersion = 3;

    private async Task<SpanshSystemSnapshot?> ReadCacheAsync(ulong id64, CancellationToken cancellationToken)
    {
        if (!File.Exists(_cachePath))
            return null;

        try
        {
            await using var stream = new FileStream(
                _cachePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            SpanshSystemSnapshot? snapshot = await JsonSerializer.DeserializeAsync<SpanshSystemSnapshot>(
                stream, SharedJsonOptions, cancellationToken);
            if (snapshot?.Id64 != id64 || snapshot.SchemaVersion < CurrentCacheSchemaVersion)
                return null;
            return snapshot;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            AppDiagnosticsLogger.Warn("Spansh.Cache", $"Cache could not be read: {ex.Message}");
            return null;
        }
    }

    private async Task WriteCacheAsync(SpanshSystemSnapshot snapshot, CancellationToken cancellationToken)
    {
        string? directory = Path.GetDirectoryName(_cachePath);
        if (directory is null)
            return;

        string temporaryPath = _cachePath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(directory);
            await using (var stream = new FileStream(
                temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None,
                16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await JsonSerializer.SerializeAsync(stream, snapshot, SharedJsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            File.Move(temporaryPath, _cachePath, overwrite: true);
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

    private static SpanshSystemSnapshot CreateSnapshot(SpanshApiSystem source, ulong requestedId64)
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

        return new SpanshSystemSnapshot
        {
            SchemaVersion = CurrentCacheSchemaVersion,
            Id64 = source.Id64 ?? requestedId64,
            Name = systemName,
            BodyCount = source.BodyCount ?? sourceBodies.Count,
            StationCount = allStations.Count,
            FetchedAtUtc = DateTimeOffset.UtcNow,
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
            using var resp = await _httpClient.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
                return;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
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
                    if (!list.Any(existing => existing.StartsWith(stName, StringComparison.OrdinalIgnoreCase)))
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
        catch
        {
            // Non-critical enrichment
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? request;
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            request = _activeRequest;
            _activeRequest = null;
        }

        _configService.ConfigChanged -= OnConfigChanged;
        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        if (request is not null)
        {
            try { request.Cancel(); } catch (ObjectDisposedException) { }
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

    public async Task<(bool Success, List<SpanshServiceStationItem> Results, string Message)> SearchNearestServicesAsync(
        string serviceKey,
        string referenceSystem,
        double[]? referenceCoords)
    {
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshServiceStationItem>(), "Spansh está desactivado en Ajustes -> Integraciones.");
        var filters = new Dictionary<string, object>();
        switch (serviceKey)
        {
            case "material_trader":
                filters["services"] = new { value = new[] { "Material Trader" } };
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

        var payload = new Dictionary<string, object>
        {
            ["filters"] = filters,
            ["sort"] = new object[] { new { distance = new { direction = "asc" } } },
            ["size"] = 8,
            ["page"] = 0
        };

        if (referenceCoords is { Length: 3 })
            payload["reference_coords"] = new { x = referenceCoords[0], y = referenceCoords[1], z = referenceCoords[2] };
        else if (!string.IsNullOrWhiteSpace(referenceSystem))
            payload["reference_system"] = referenceSystem;
        else
            payload["reference_system"] = "Sol";

        try
        {
            string json = JsonSerializer.Serialize(payload);
            using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            using var resp = await _httpClient.PostAsync("https://spansh.co.uk/api/stations/search", content);
            if (!resp.IsSuccessStatusCode)
                return (false, new List<SpanshServiceStationItem>(), $"Spansh HTTP {(int)resp.StatusCode}");

            string body = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var results = new List<SpanshServiceStationItem>();
            if (doc.RootElement.TryGetProperty("results", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    string sys = item.TryGetProperty("system_name", out var sp) ? (sp.GetString() ?? "") : "";
                    string sta = item.TryGetProperty("name", out var np) ? (np.GetString() ?? "") : "";
                    double distLy = item.TryGetProperty("distance", out var dp) && dp.ValueKind == JsonValueKind.Number
                        ? Math.Round(dp.GetDouble(), 1) : 0;
                    double distLs = item.TryGetProperty("distance_to_arrival", out var lsP) && lsP.ValueKind == JsonValueKind.Number
                        ? Math.Round(lsP.GetDouble(), 0) : 0;
                    bool hasLarge = item.TryGetProperty("has_large_pad", out var lp) && lp.ValueKind == JsonValueKind.True;
                    string pad = hasLarge ? "L" : "M/S";
                    string type = item.TryGetProperty("type", out var tp) ? (tp.GetString() ?? "") : "";
                    if (!string.IsNullOrWhiteSpace(sys) && !string.IsNullOrWhiteSpace(sta))
                    {
                        results.Add(new SpanshServiceStationItem(
                            sys,
                            sta,
                            $"{distLy:0.0} AL",
                            pad,
                            string.IsNullOrWhiteSpace(type) ? $"{distLs:N0} LS" : $"{type} · {distLs:N0} LS"));
                    }
                }
            }

            return (true, results, $"Spansh: {results.Count}");
        }
        catch (Exception ex)
        {
            return (false, new List<SpanshServiceStationItem>(), $"Spansh: {ex.Message}");
        }
    }

    public async Task<(bool Success, List<SpanshServiceStationItem> Results, string Message)> SearchCommoditySupplierAsync(
        string commodityName,
        long minSupply,
        bool requireLargePad,
        string referenceSystem,
        double[]? referenceCoords)
    {
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshServiceStationItem>(), "Spansh está desactivado en Ajustes -> Integraciones.");
        if (string.IsNullOrWhiteSpace(commodityName))
            return (false, new List<SpanshServiceStationItem>(), "Mercancía vacía");

        var filters = new Dictionary<string, object>
        {
            ["market"] = new object[]
            {
                new { name = commodityName, supply = new { comparison = "<=>", value = new[] { Math.Max(1, minSupply), 10000000 } } }
            }
        };
        if (requireLargePad)
            filters["has_large_pad"] = new { value = true };

        return await ExecuteStationSearchAsync(filters, referenceSystem, referenceCoords);
    }

    public async Task<(bool Success, List<SpanshServiceStationItem> Results, string Message)> SearchShipOrModuleAsync(
        string query,
        bool isShip,
        bool liYongRuiDiscount,
        string referenceSystem,
        double[]? referenceCoords)
    {
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshServiceStationItem>(), "Spansh está desactivado en Ajustes -> Integraciones.");
        if (string.IsNullOrWhiteSpace(query))
            return (false, new List<SpanshServiceStationItem>(), "Introduce un nombre de nave o módulo");

        var filters = new Dictionary<string, object>();
        if (isShip)
            filters["ships"] = new object[] { new { name = new[] { query.Trim() } } };
        else
            filters["modules"] = new object[] { new { name = new[] { query.Trim() } } };

        if (liYongRuiDiscount)
            filters["controlling_power"] = new { value = new[] { "Li Yong-Rui" } };

        return await ExecuteStationSearchAsync(filters, referenceSystem, referenceCoords);
    }

    private async Task<(bool Success, List<SpanshServiceStationItem> Results, string Message)> ExecuteStationSearchAsync(
        Dictionary<string, object> filters,
        string referenceSystem,
        double[]? referenceCoords)
    {
        var payload = new Dictionary<string, object>
        {
            ["filters"] = filters,
            ["sort"] = new object[] { new { distance = new { direction = "asc" } } },
            ["size"] = 8,
            ["page"] = 0
        };

        if (referenceCoords is { Length: 3 })
            payload["reference_coords"] = new { x = referenceCoords[0], y = referenceCoords[1], z = referenceCoords[2] };
        else if (!string.IsNullOrWhiteSpace(referenceSystem))
            payload["reference_system"] = referenceSystem;
        else
            payload["reference_system"] = "Sol";

        try
        {
            string json = JsonSerializer.Serialize(payload);
            using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            using var resp = await _httpClient.PostAsync("https://spansh.co.uk/api/stations/search", content);
            if (!resp.IsSuccessStatusCode)
                return (false, new List<SpanshServiceStationItem>(), $"Spansh HTTP {(int)resp.StatusCode}");

            string body = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var results = new List<SpanshServiceStationItem>();
            if (doc.RootElement.TryGetProperty("results", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    string sys = item.TryGetProperty("system_name", out var sp) ? (sp.GetString() ?? "") : "";
                    string sta = item.TryGetProperty("name", out var np) ? (np.GetString() ?? "") : "";
                    double distLy = item.TryGetProperty("distance", out var dp) && dp.ValueKind == JsonValueKind.Number
                        ? Math.Round(dp.GetDouble(), 1) : 0;
                    double distLs = item.TryGetProperty("distance_to_arrival", out var lsP) && lsP.ValueKind == JsonValueKind.Number
                        ? Math.Round(lsP.GetDouble(), 0) : 0;
                    bool hasLarge = item.TryGetProperty("has_large_pad", out var lp) && lp.ValueKind == JsonValueKind.True;
                    string pad = hasLarge ? "L" : "M/S";
                    string type = item.TryGetProperty("type", out var tp) ? (tp.GetString() ?? "") : "";
                    if (!string.IsNullOrWhiteSpace(sys) && !string.IsNullOrWhiteSpace(sta))
                    {
                        results.Add(new SpanshServiceStationItem(
                            sys,
                            sta,
                            $"{distLy:0.0} AL",
                            pad,
                            string.IsNullOrWhiteSpace(type) ? $"{distLs:N0} LS" : $"{type} · {distLs:N0} LS"));
                    }
                }
            }

            return (true, results, $"Spansh: {results.Count}");
        }
        catch (Exception ex)
        {
            return (false, new List<SpanshServiceStationItem>(), $"Spansh: {ex.Message}");
        }
    }

    public async Task<(bool Success, List<SpanshMiningRingItem> Results, string Message)> SearchMiningRingsAsync(
        string mineralName,
        string referenceSystem,
        double[]? referenceCoords)
    {
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshMiningRingItem>(), "Spansh está desactivado en Ajustes -> Integraciones.");
        var filters = new Dictionary<string, object>
        {
            ["reserve_level"] = new { value = new[] { "Pristine" } },
            ["rings"] = new object[]
            {
                new
                {
                    signals = new object[]
                    {
                        new { name = new[] { mineralName }, count = new { comparison = "<=>", value = new[] { 1, 20 } } }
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

        if (referenceCoords is { Length: 3 })
            payload["reference_coords"] = new { x = referenceCoords[0], y = referenceCoords[1], z = referenceCoords[2] };
        else if (!string.IsNullOrWhiteSpace(referenceSystem))
            payload["reference_system"] = referenceSystem;
        else
            payload["reference_system"] = "Sol";

        try
        {
            string json = JsonSerializer.Serialize(payload);
            using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            using var resp = await _httpClient.PostAsync("https://spansh.co.uk/api/bodies/search", content);
            if (!resp.IsSuccessStatusCode)
                return (false, new List<SpanshMiningRingItem>(), $"Spansh HTTP {(int)resp.StatusCode}");

            string body = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var list = new List<SpanshMiningRingItem>();
            if (doc.RootElement.TryGetProperty("results", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    string sys = item.TryGetProperty("system_name", out var sp) ? (sp.GetString() ?? "") : "";
                    string bName = item.TryGetProperty("name", out var np) ? (np.GetString() ?? "") : "";
                    double distLy = item.TryGetProperty("distance", out var dp) && dp.ValueKind == JsonValueKind.Number
                        ? Math.Round(dp.GetDouble(), 1) : 0;

                    string ringName = bName;
                    string ringType = "";
                    string signalsText = mineralName;
                    if (item.TryGetProperty("rings", out var rings) && rings.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var r in rings.EnumerateArray())
                        {
                            if (r.TryGetProperty("signals", out var sigs) && sigs.ValueKind == JsonValueKind.Array)
                            {
                                var matched = new List<string>();
                                foreach (var s in sigs.EnumerateArray())
                                {
                                    string sn = s.TryGetProperty("name", out var snp) ? (snp.GetString() ?? "") : "";
                                    int cnt = s.TryGetProperty("count", out var cp) && cp.ValueKind == JsonValueKind.Number ? cp.GetInt32() : 0;
                                    if (sn.Equals(mineralName, StringComparison.OrdinalIgnoreCase) && cnt > 0)
                                        matched.Add($"{sn} ×{cnt}");
                                }
                                if (matched.Count > 0)
                                {
                                    ringName = r.TryGetProperty("name", out var rnp) ? (rnp.GetString() ?? bName) : bName;
                                    ringType = r.TryGetProperty("type", out var rtp) ? (rtp.GetString() ?? "") : "";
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
            return (true, list, $"Spansh: {list.Count}");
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
        double maxDistanceLy = 100)
    {
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshBodySearchItem>(), "Spansh API is disabled.");

        string cleanQuery = (query ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanQuery))
            return (false, new List<SpanshBodySearchItem>(), "Enter a material or body type.");

        var filters = new Dictionary<string, object>
        {
            ["is_landable"] = new { value = true },
            ["distance"] = new { min = "0", max = Math.Clamp(maxDistanceLy, 10, 500).ToString("0", CultureInfo.InvariantCulture) },
            ["materials"] = new[] { new { name = cleanQuery, value = new[] { 1.0, 100.0 } } }
        };

        var payload = new Dictionary<string, object>
        {
            ["filters"] = filters,
            ["sort"] = new[] { new Dictionary<string, object> { ["distance"] = new { direction = "asc" } } },
            ["size"] = 20,
            ["page"] = 0
        };
        if (starPos is { Length: >= 3 })
            payload["reference_coords"] = new { x = starPos[0], y = starPos[1], z = starPos[2] };
        else
            payload["reference_system"] = string.IsNullOrWhiteSpace(referenceSystem) || referenceSystem == "---" ? "Sol" : referenceSystem;

        try
        {
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await _httpClient.PostAsync("https://spansh.co.uk/api/bodies/search", content);
            if (!resp.IsSuccessStatusCode)
                return (false, new List<SpanshBodySearchItem>(), $"Spansh HTTP {(int)resp.StatusCode}");

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var list = new List<SpanshBodySearchItem>();
            if (doc.RootElement.TryGetProperty("results", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var b in arr.EnumerateArray())
                {
                    string sys = b.TryGetProperty("system_name", out var sp) ? (sp.GetString() ?? "") : "";
                    string name = b.TryGetProperty("name", out var np) ? (np.GetString() ?? "") : "";
                    string subType = b.TryGetProperty("subtype", out var stp) ? (stp.GetString() ?? "") : "";
                    double dist = b.TryGetProperty("distance", out var dp) && dp.ValueKind == JsonValueKind.Number ? Math.Round(dp.GetDouble(), 1) : 0;
                    double? grav = b.TryGetProperty("gravity", out var gp) && gp.ValueKind == JsonValueKind.Number ? Math.Round(gp.GetDouble(), 2) : null;
                    bool landable = b.TryGetProperty("is_landable", out var lp) && lp.ValueKind == JsonValueKind.True;

                    string mats = "";
                    if (b.TryGetProperty("materials", out var mArr) && mArr.ValueKind == JsonValueKind.Array)
                    {
                        mats = string.Join(", ", mArr.EnumerateArray().Take(4).Select(m =>
                        {
                            string mn = m.TryGetProperty("name", out var mnp) ? (mnp.GetString() ?? "") : "";
                            double pct = m.TryGetProperty("share", out var msp) && msp.ValueKind == JsonValueKind.Number ? msp.GetDouble() : 0;
                            return !string.IsNullOrWhiteSpace(mn) ? $"{mn} {pct:0.0}%" : "";
                        }).Where(static s => !string.IsNullOrWhiteSpace(s)));
                    }

                    if (!string.IsNullOrWhiteSpace(name))
                        list.Add(new SpanshBodySearchItem(sys, name, subType, dist, grav, landable, mats));
                }
            }

            return (true, list, $"Spansh Bodies: {list.Count}");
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
        double maxDistanceLy = 500)
    {
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshCarrierSearchItem>(), "Spansh API is disabled.");

        var filters = new Dictionary<string, object>
        {
            ["type"] = new { value = new[] { "Drake-Class Carrier" } },
            ["distance"] = new { min = "0", max = Math.Clamp(maxDistanceLy, 25, 2500).ToString("0", CultureInfo.InvariantCulture) }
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
        if (starPos is { Length: >= 3 })
            payload["reference_coords"] = new { x = starPos[0], y = starPos[1], z = starPos[2] };
        else
            payload["reference_system"] = string.IsNullOrWhiteSpace(referenceSystem) || referenceSystem == "---" ? "Sol" : referenceSystem;

        try
        {
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await _httpClient.PostAsync("https://spansh.co.uk/api/stations/search", content);
            if (!resp.IsSuccessStatusCode)
                return (false, new List<SpanshCarrierSearchItem>(), $"Spansh HTTP {(int)resp.StatusCode}");

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var list = new List<SpanshCarrierSearchItem>();
            if (doc.RootElement.TryGetProperty("results", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var st in arr.EnumerateArray())
                {
                    string callsign = st.TryGetProperty("name", out var np) ? (np.GetString() ?? "") : "";
                    string sys = st.TryGetProperty("system_name", out var sp) ? (sp.GetString() ?? "") : "";
                    double dist = st.TryGetProperty("distance", out var dp) && dp.ValueKind == JsonValueKind.Number ? Math.Round(dp.GetDouble(), 1) : 0;
                    string updatedRaw = st.TryGetProperty("updated_at", out var up) ? (up.GetString() ?? "") : "";
                    string updatedDisp = DateTimeOffset.TryParse(updatedRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
                        ? dt.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.CurrentCulture)
                        : "—";

                    string servicesSummary = "";
                    if (st.TryGetProperty("services", out var svArr) && svArr.ValueKind == JsonValueKind.Array)
                    {
                        servicesSummary = string.Join(", ", svArr.EnumerateArray().Take(5)
                            .Select(static s => s.ValueKind == JsonValueKind.Object && s.TryGetProperty("name", out var sn) ? sn.GetString() ?? "" : s.GetString() ?? "")
                            .Where(static x => !string.IsNullOrWhiteSpace(x)));
                    }

                    if (!string.IsNullOrWhiteSpace(callsign))
                        list.Add(new SpanshCarrierSearchItem(callsign, sys, dist, servicesSummary, updatedDisp));
                }
            }

            return (true, list, $"Spansh Carriers: {list.Count}");
        }
        catch (Exception ex)
        {
            return (false, new List<SpanshCarrierSearchItem>(), $"Spansh: {ex.Message}");
        }
    }

    public async Task<(bool Success, List<SpanshRouteWaypoint> Waypoints, string Message)> PlotSpanshRouteAsync(
        string mode,
        string fromSystem,
        string toSystem,
        double jumpRange,
        long carrierUsedMass = 0)
    {
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshRouteWaypoint>(), "Spansh está desactivado en Ajustes -> Integraciones.");
        if (string.IsNullOrWhiteSpace(fromSystem))
            return (false, new List<SpanshRouteWaypoint>(), "Sistema de origen desconocido");

        string endpoint;
        var form = new List<KeyValuePair<string, string>>();
        if (mode is not ("carrier" or "tourist" or "galaxy"))
            form.Add(new("from", fromSystem.Trim()));

        switch (mode)
        {
            case "neutron":
                if (string.IsNullOrWhiteSpace(toSystem))
                    return (false, new List<SpanshRouteWaypoint>(), "Introduce sistema de destino");
                endpoint = "https://spansh.co.uk/api/route";
                form.Add(new("to", toSystem.Trim()));
                form.Add(new("range", Math.Clamp(jumpRange, 10, 120).ToString("0.0", CultureInfo.InvariantCulture)));
                form.Add(new("efficiency", "60"));
                break;

            case "riches":
                endpoint = "https://spansh.co.uk/api/riches/route";
                if (!string.IsNullOrWhiteSpace(toSystem))
                    form.Add(new("to", toSystem.Trim()));
                form.Add(new("range", Math.Clamp(jumpRange, 10, 120).ToString("0.0", CultureInfo.InvariantCulture)));
                form.Add(new("radius", "30"));
                form.Add(new("max_results", "20"));
                form.Add(new("min_value", "300000"));
                form.Add(new("max_distance", "5000"));
                form.Add(new("loop", string.IsNullOrWhiteSpace(toSystem) ? "1" : "0"));
                break;

            case "exomastery":
                endpoint = "https://spansh.co.uk/api/exomastery/route";
                if (!string.IsNullOrWhiteSpace(toSystem))
                    form.Add(new("to", toSystem.Trim()));
                form.Add(new("range", Math.Clamp(jumpRange, 10, 120).ToString("0.0", CultureInfo.InvariantCulture)));
                form.Add(new("radius", "30"));
                form.Add(new("max_results", "20"));
                form.Add(new("min_value", "1000000"));
                form.Add(new("max_distance", "5000"));
                form.Add(new("loop", string.IsNullOrWhiteSpace(toSystem) ? "1" : "0"));
                break;

            case "carrier":
                if (string.IsNullOrWhiteSpace(toSystem))
                    return (false, new List<SpanshRouteWaypoint>(), "Introduce sistema de destino");
                endpoint = "https://spansh.co.uk/api/fleetcarrier/route";
                form.Add(new("source", fromSystem.Trim()));
                form.Add(new("destinations", toSystem.Trim()));
                form.Add(new("capacity_used", Math.Max(0, carrierUsedMass).ToString(CultureInfo.InvariantCulture)));
                break;

            case "ammonia":
                endpoint = "https://spansh.co.uk/api/ammonia/route";
                if (!string.IsNullOrWhiteSpace(toSystem))
                    form.Add(new("to", toSystem.Trim()));
                form.Add(new("range", Math.Clamp(jumpRange, 10, 120).ToString("0.0", CultureInfo.InvariantCulture)));
                form.Add(new("radius", "40"));
                form.Add(new("max_results", "20"));
                form.Add(new("max_distance", "5000"));
                form.Add(new("loop", string.IsNullOrWhiteSpace(toSystem) ? "1" : "0"));
                break;

            case "tourist":
                endpoint = "https://spansh.co.uk/api/tourist/route";
                if (!string.IsNullOrWhiteSpace(toSystem))
                    form.Add(new("destination", toSystem.Trim()));
                form.Add(new("source", fromSystem.Trim()));
                form.Add(new("range", Math.Clamp(jumpRange, 10, 120).ToString("0.0", CultureInfo.InvariantCulture)));
                form.Add(new("loop", string.IsNullOrWhiteSpace(toSystem) ? "1" : "0"));
                break;

            case "galaxy":
                if (string.IsNullOrWhiteSpace(toSystem))
                    return (false, new List<SpanshRouteWaypoint>(), "Introduce sistema de destino");
                endpoint = "https://spansh.co.uk/api/generic/route";
                form.Add(new("source", fromSystem.Trim()));
                form.Add(new("destination", toSystem.Trim()));
                form.Add(new("range", Math.Clamp(jumpRange, 10, 120).ToString("0.0", CultureInfo.InvariantCulture)));
                form.Add(new("supercharge_multiplier", "4"));
                break;

            default:
                return (false, new List<SpanshRouteWaypoint>(), "Modo de ruta desconocido");
        }

        try
        {
            using var content = new FormUrlEncodedContent(form);
            using var postResp = await _httpClient.PostAsync(endpoint, content);
            if (!postResp.IsSuccessStatusCode)
                return (false, new List<SpanshRouteWaypoint>(), $"Spansh HTTP {(int)postResp.StatusCode}");

            using var postDoc = JsonDocument.Parse(await postResp.Content.ReadAsStringAsync());
            string? jobId = postDoc.RootElement.TryGetProperty("job", out var jp) ? jp.GetString() : null;
            if (string.IsNullOrWhiteSpace(jobId))
                return (false, new List<SpanshRouteWaypoint>(), "Spansh no devolvió job ID");

            JsonDocument? resultDoc = await PollSpanshJobAsync(jobId);
            if (resultDoc is null)
                return (false, new List<SpanshRouteWaypoint>(), "Tiempo de espera agotado en Spansh");

            using (resultDoc)
            {
                var waypoints = ParseSpanshRouteResult(mode, resultDoc.RootElement);
                return (true, waypoints, $"Spansh: {waypoints.Count} paradas");
            }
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
        bool requireLargePad)
    {
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshTradeHopItem>(), "Spansh está desactivado en Ajustes -> Integraciones.");
        if (string.IsNullOrWhiteSpace(fromSystem))
            return (false, new List<SpanshTradeHopItem>(), "Sistema actual desconocido");

        var form = new List<KeyValuePair<string, string>>
        {
            new("system", fromSystem.Trim()),
            new("max_hops", "4"),
            new("max_hop_distance", Math.Clamp(jumpRange, 15, 80).ToString("0.0", CultureInfo.InvariantCulture)),
            new("max_cargo", Math.Clamp(cargoCapacity > 0 ? cargoCapacity : 100, 1, 794).ToString(CultureInfo.InvariantCulture)),
            new("max_price", Math.Clamp(maxBudget > 0 ? maxBudget : 10_000_000, 10_000, 500_000_000).ToString(CultureInfo.InvariantCulture)),
            new("requires_large_pad", requireLargePad ? "1" : "0"),
            new("allow_planetary", "0"),
            new("allow_player_owned", "0"),
            new("unique", "0")
        };
        if (!string.IsNullOrWhiteSpace(fromStation))
            form.Add(new("station", fromStation.Trim()));

        try
        {
            using var content = new FormUrlEncodedContent(form);
            using var postResp = await _httpClient.PostAsync("https://spansh.co.uk/api/trade/route", content);
            if (!postResp.IsSuccessStatusCode)
                return (false, new List<SpanshTradeHopItem>(), $"Spansh HTTP {(int)postResp.StatusCode}");

            using var postDoc = JsonDocument.Parse(await postResp.Content.ReadAsStringAsync());
            string? jobId = postDoc.RootElement.TryGetProperty("job", out var jp) ? jp.GetString() : null;
            if (string.IsNullOrWhiteSpace(jobId))
                return (false, new List<SpanshTradeHopItem>(), "Spansh no devolvió job ID");

            JsonDocument? resultDoc = await PollSpanshJobAsync(jobId);
            if (resultDoc is null)
                return (false, new List<SpanshTradeHopItem>(), "Tiempo de espera agotado en Spansh");

            using (resultDoc)
            {
                var hops = new List<SpanshTradeHopItem>();
                if (resultDoc.RootElement.TryGetProperty("result", out var resArr) && resArr.ValueKind == JsonValueKind.Array)
                {
                    int idx = 1;
                    foreach (var hop in resArr.EnumerateArray())
                    {
                        string srcSys = hop.TryGetProperty("source", out var sObj) && sObj.TryGetProperty("system", out var ss) ? (ss.GetString() ?? "") : "";
                        string srcSta = hop.TryGetProperty("source", out var sObj2) && sObj2.TryGetProperty("station", out var sst) ? (sst.GetString() ?? "") : "";
                        string dstSys = hop.TryGetProperty("destination", out var dObj) && dObj.TryGetProperty("system", out var ds) ? (ds.GetString() ?? "") : "";
                        string dstSta = hop.TryGetProperty("destination", out var dObj2) && dObj2.TryGetProperty("station", out var dst) ? (dst.GetString() ?? "") : "";
                        double dist = hop.TryGetProperty("distance", out var dp) && dp.ValueKind == JsonValueKind.Number ? Math.Round(dp.GetDouble(), 1) : 0;
                        long profit = hop.TryGetProperty("total_profit", out var pp) && pp.ValueKind == JsonValueKind.Number ? pp.GetInt64() : 0;

                        string commSummary = "";
                        if (hop.TryGetProperty("commodities", out var cArr) && cArr.ValueKind == JsonValueKind.Array)
                        {
                            commSummary = string.Join(", ", cArr.EnumerateArray().Select(c =>
                            {
                                string cn = c.TryGetProperty("name", out var np) ? (np.GetString() ?? "") : "";
                                int amt = c.TryGetProperty("amount", out var ap) && ap.ValueKind == JsonValueKind.Number ? ap.GetInt32() : 0;
                                return amt > 0 ? $"{cn} ×{amt}" : cn;
                            }).Where(static x => !string.IsNullOrWhiteSpace(x)));
                        }

                        hops.Add(new SpanshTradeHopItem(idx++, srcSys, srcSta, dstSys, dstSta, commSummary, $"{profit:N0} CR", $"{dist:0.0} AL"));
                    }
                }
                return (true, hops, $"Spansh: {hops.Count} tramos");
            }
        }
        catch (Exception ex)
        {
            return (false, new List<SpanshTradeHopItem>(), $"Spansh: {ex.Message}");
        }
    }

    private async Task<JsonDocument?> PollSpanshJobAsync(string jobId, CancellationToken ct = default)
    {
        string url = $"https://spansh.co.uk/api/results/{Uri.EscapeDataString(jobId)}";
        for (int attempt = 0; attempt < 25; attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1200), _timeProvider, ct);
            using var resp = await _httpClient.GetAsync(url, ct);
            int code = (int)resp.StatusCode;
            if (!resp.IsSuccessStatusCode)
            {
                if (code == 429)
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), _timeProvider, ct);
                    continue;
                }
                if (code >= 400 && code < 500)
                    return null;
                continue;
            }
            string body = await resp.Content.ReadAsStringAsync(ct);
            JsonDocument? doc = null;
            try
            {
                doc = JsonDocument.Parse(body);
                string status = doc.RootElement.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String
                    ? (st.GetString() ?? "")
                    : "";
                if (status.Equals("ok", StringComparison.OrdinalIgnoreCase))
                {
                    var resultDoc = doc;
                    doc = null;
                    return resultDoc;
                }
                if (status.Equals("error", StringComparison.OrdinalIgnoreCase))
                    return null;
            }
            finally
            {
                doc?.Dispose();
            }
        }
        return null;
    }

    private static List<SpanshRouteWaypoint> ParseSpanshRouteResult(string mode, JsonElement root)
    {
        var list = new List<SpanshRouteWaypoint>();
        if (!root.TryGetProperty("result", out var res))
            return list;

        JsonElement jumpsArr;
        if (res.ValueKind == JsonValueKind.Array)
            jumpsArr = res;
        else if (res.TryGetProperty("system_jumps", out var sj) && sj.ValueKind == JsonValueKind.Array)
            jumpsArr = sj;
        else if (res.TryGetProperty("jumps", out var j) && j.ValueKind == JsonValueKind.Array)
            jumpsArr = j;
        else
            return list;

        int idx = 1;
        foreach (var item in jumpsArr.EnumerateArray())
        {
            string sys = item.TryGetProperty("system", out var sp) ? (sp.GetString() ?? "")
                : item.TryGetProperty("name", out var np) ? (np.GetString() ?? "") : "";
            if (string.IsNullOrWhiteSpace(sys))
                continue;

            double dist = item.TryGetProperty("distance_jumped", out var dj) && dj.ValueKind == JsonValueKind.Number ? dj.GetDouble()
                : item.TryGetProperty("distance", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 0;
            bool isNeutron = item.TryGetProperty("neutron_star", out var nsp) && nsp.ValueKind == JsonValueKind.True;

            var detailParts = new List<string>();
            if (isNeutron) detailParts.Add("⚡ Neutrones");
            if (item.TryGetProperty("fuel_used", out var fu) && fu.ValueKind == JsonValueKind.Number && fu.TryGetDouble(out double fuelUsed))
                detailParts.Add($"Fuel: {fuelUsed.ToString("0.#", CultureInfo.InvariantCulture)} t");
            if (item.TryGetProperty("bodies", out var bArr) && bArr.ValueKind == JsonValueKind.Array && bArr.GetArrayLength() > 0)
            {
                var bodies = bArr.EnumerateArray()
                    .Select(b => b.TryGetProperty("name", out var bn) ? (bn.GetString() ?? "") : "")
                    .Where(static n => !string.IsNullOrWhiteSpace(n))
                    .Take(3);
                detailParts.Add(string.Join(", ", bodies));
            }

            list.Add(new SpanshRouteWaypoint(idx++, sys, dist > 0 ? $"{dist:0.0} AL" : "—", string.Join(" · ", detailParts), isNeutron, false));
        }

        return list;
    }

    public static List<SpanshRouteWaypoint> ParseSpanshCsvRoute(string filePath)
    {
        var list = new List<SpanshRouteWaypoint>();
        if (!File.Exists(filePath))
            return list;

        string[] lines;
        try
        {
            lines = File.ReadAllLines(filePath);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Spansh", $"Failed to read Spansh CSV route file '{filePath}': {ex.Message}");
            return list;
        }

        if (lines.Length < 2)
            return list;

        static string[] SplitCsv(string line)
        {
            var res = new List<string>();
            var sb = new System.Text.StringBuilder();
            bool inQuotes = false;
            foreach (char c in line)
            {
                if (c == '"') { inQuotes = !inQuotes; continue; }
                if (c == ',' && !inQuotes) { res.Add(sb.ToString().Trim()); sb.Clear(); continue; }
                sb.Append(c);
            }
            res.Add(sb.ToString().Trim());
            return res.ToArray();
        }

        string[] headers = SplitCsv(lines[0]);
        int sysIdx = Array.FindIndex(headers, static h => h.Contains("System", StringComparison.OrdinalIgnoreCase));
        if (sysIdx < 0) sysIdx = 0;
        int distIdx = Array.FindIndex(headers, static h => h.Contains("Distance", StringComparison.OrdinalIgnoreCase));
        int bodyIdx = Array.FindIndex(headers, static h => h.Contains("Body", StringComparison.OrdinalIgnoreCase));
        int fuelIdx = Array.FindIndex(headers, static h => h.Contains("Fuel", StringComparison.OrdinalIgnoreCase) || h.Contains("Tritium", StringComparison.OrdinalIgnoreCase));

        int idx = 1;
        for (int i = 1; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i])) continue;
            string[] cols = SplitCsv(lines[i]);
            if (sysIdx >= cols.Length || string.IsNullOrWhiteSpace(cols[sysIdx])) continue;

            string sys = cols[sysIdx];
            string dist = distIdx >= 0 && distIdx < cols.Length && !string.IsNullOrWhiteSpace(cols[distIdx]) ? $"{cols[distIdx]} AL" : "—";
            var details = new List<string>();
            if (bodyIdx >= 0 && bodyIdx < cols.Length && !string.IsNullOrWhiteSpace(cols[bodyIdx]))
                details.Add(cols[bodyIdx]);
            if (fuelIdx >= 0 && fuelIdx < cols.Length && !string.IsNullOrWhiteSpace(cols[fuelIdx]))
                details.Add($"Tritio: {cols[fuelIdx]} t");

            list.Add(new SpanshRouteWaypoint(idx++, sys, dist, string.Join(" · ", details), false, false));
        }

        return list;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, RouteSystemSpanshSummary> _routeSpanshCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Side-effect-free, cached Spansh system lookup for a route jump (stations, bodies, economy, security, Powerplay).
    /// Respects AppConfig.EnableSpanshSystemData and never mutates the active system snapshot.
    /// </summary>
    public async Task<RouteSystemSpanshSummary?> LookupRouteSystemSpanshAsync(string systemName, CancellationToken ct = default)
    {
        if (!_configService.Current.EnableSpanshSystemData || string.IsNullOrWhiteSpace(systemName) || systemName == "---")
            return null;

        string key = systemName.Trim();
        if (_routeSpanshCache.TryGetValue(key, out var cached))
            return cached;
        if (_routeSpanshCache.Count >= 250)
            _routeSpanshCache.Clear();

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            var token = timeoutCts.Token;

            var payload = new
            {
                filters = new { name = new { value = key } },
                size = 1,
                page = 0
            };
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await _httpClient.PostAsync("https://spansh.co.uk/api/systems/search", content, token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            if (!doc.RootElement.TryGetProperty("results", out var results) ||
                results.ValueKind != JsonValueKind.Array ||
                results.GetArrayLength() == 0)
            {
                return null;
            }

            var sys = results[0];
            string matchedName = sys.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() ?? "" : "";
            if (!string.Equals(matchedName.Trim(), key, StringComparison.OrdinalIgnoreCase))
                return null;

            int bodyCount = sys.TryGetProperty("body_count", out var bcEl) && bcEl.ValueKind == JsonValueKind.Number ? bcEl.GetInt32() : 0;
            string allegiance = sys.TryGetProperty("allegiance", out var alEl) && alEl.ValueKind == JsonValueKind.String ? alEl.GetString() ?? "" : "";
            string government = sys.TryGetProperty("government", out var gvEl) && gvEl.ValueKind == JsonValueKind.String ? gvEl.GetString() ?? "" : "";
            string economy = sys.TryGetProperty("primary_economy", out var ecEl) && ecEl.ValueKind == JsonValueKind.String ? ecEl.GetString() ?? "" : "";
            string security = sys.TryGetProperty("security", out var scEl) && scEl.ValueKind == JsonValueKind.String ? scEl.GetString() ?? "" : "";
            long population = sys.TryGetProperty("population", out var popEl) && popEl.ValueKind == JsonValueKind.Number ? popEl.GetInt64() : 0;

            string power = sys.TryGetProperty("controlling_power", out var cpEl) && cpEl.ValueKind == JsonValueKind.String ? cpEl.GetString() ?? "" : "";
            string powerState = sys.TryGetProperty("power_state", out var psEl) && psEl.ValueKind == JsonValueKind.String ? psEl.GetString() ?? "" : "";
            string powerInfo = !string.IsNullOrWhiteSpace(power)
                ? (!string.IsNullOrWhiteSpace(powerState) ? $"{power} ({powerState})" : power)
                : "";

            int stationCount = 0;
            var topStations = new List<string>();
            if (sys.TryGetProperty("stations", out var stArr) && stArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var st in stArr.EnumerateArray())
                {
                    string stType = st.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() ?? "" : "";
                    if (stType.Contains("Fleet Carrier", StringComparison.OrdinalIgnoreCase))
                        continue;
                    stationCount++;
                    if (topStations.Count < 4)
                    {
                        string sn = st.TryGetProperty("name", out var snEl) && snEl.ValueKind == JsonValueKind.String ? snEl.GetString() ?? "" : "";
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
            _routeSpanshCache[key] = summary;
            return summary;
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
    string Detail);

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
    bool Completed)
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
