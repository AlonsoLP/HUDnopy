// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Exploration/LoreRadarService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Evaluates 3D proximity to unvisited Generation Ships, INRA bases,
//              and historic beacons, raising discreet alerts within 50 LY.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Tracks visited lore systems per commander FID and discreetly notifies explorers when flying within
/// 50 LY of an unvisited Generation Ship, INRA settlement, or historic beacon.
/// </summary>
public sealed class LoreRadarService : ICommanderScopedService, IDisposable
{
    public const string FileName = "lore-visited.json";
    public const double DefaultAlertRadiusLy = 50.0;
    private const long MaxPersistedBytes = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly FrozenSet<string> ValidSiteIds =
        LoreRadarCatalog.Sites.Select(static s => s.Id).ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Func<string>? _getLanguage;
    private readonly Lock _syncLock = new();
    private readonly Lock _ioLock = new();

    private sealed record LastPosKey(double X, double Y, double Z);

    private readonly HashSet<string> _visitedIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _notifiedThisSessionIds = new(StringComparer.OrdinalIgnoreCase);
    private string _storagePath;
    private LastPosKey? _lastPosKey;
    private int _mutationVersion;
    private (int Version, bool HasPos, double Sx, double Sy, double Sz, bool HideLoc, string Lang, LoreRadarSnapshot Snapshot)? _cachedSnapshot;
    private int _disposed;

    public event Action? Changed;
    public event Action<LoreLandmarkRow>? NearbyLoreDetected;

    public LoreRadarService(
        string? storageDirectory,
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents,
        Func<string>? getLanguage = null)
    {
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _getLanguage = getLanguage;
        _storagePath = string.IsNullOrWhiteSpace(storageDirectory)
            ? HttpClientHeaderDefaults.GetRoamingDataPath(FileName)
            : Path.Combine(Path.GetFullPath(storageDirectory.Trim()), FileName);

        LoadFromDisk();
        _fileWatcher.StateUpdated += OnShipStateUpdated;
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
    }

    public void SwitchCommanderDirectory(string? commanderDirectory, bool isInitialAdoption = false)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(commanderDirectory))
            return;

        string targetPath = Path.Combine(Path.GetFullPath(commanderDirectory.Trim()), FileName);
        string currentPath;
        lock (_syncLock) currentPath = _storagePath;
        StringComparison pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(currentPath, targetPath, pathCmp))
            return;

        string? jsonToAdopt = null;
        lock (_ioLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            lock (_syncLock)
            {
                if (string.Equals(_storagePath, targetPath, pathCmp))
                    return;
            }

            bool targetExists = File.Exists(targetPath);
            var loaded = targetExists ? ReadFromDiskLocked(targetPath) : null;
            List<string>? adoptList = null;
            lock (_syncLock)
            {
                _storagePath = targetPath;
                _notifiedThisSessionIds.Clear();
                Volatile.Write(ref _lastPosKey, null);
                _mutationVersion++;
                _cachedSnapshot = null;
                if (loaded is not null)
                {
                    _visitedIds.Clear();
                    foreach (var id in loaded)
                    {
                        if (!string.IsNullOrWhiteSpace(id) && ValidSiteIds.Contains(id.Trim()))
                            _visitedIds.Add(id.Trim());
                    }
                }
                else if (!targetExists && isInitialAdoption && _visitedIds.Count > 0)
                {
                    adoptList = _visitedIds.OrderBy(static x => x).ToList();
                }
                else
                {
                    _visitedIds.Clear();
                }
            }

            if (adoptList is not null)
                jsonToAdopt = JsonSerializer.Serialize(adoptList, JsonOptions);

            if (jsonToAdopt is not null)
                WriteToDiskLocked(targetPath, jsonToAdopt);
        }

        PublishChanged();
    }

    public LoreRadarSnapshot ToggleVisited(string landmarkId) => UpdateVisited(landmarkId, forcedValue: null);

    public LoreRadarSnapshot MarkVisited(string landmarkId, bool visited = true) => UpdateVisited(landmarkId, forcedValue: visited);

    private LoreRadarSnapshot UpdateVisited(string landmarkId, bool? forcedValue)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(landmarkId))
            return GetSnapshot();

        string trimmed = landmarkId.Trim();
        if (!ValidSiteIds.Contains(trimmed))
            return GetSnapshot();

        bool changed = false;
        lock (_ioLock)
        {
            string path = "";
            string json = "";
            lock (_syncLock)
            {
                if (forcedValue is null)
                {
                    if (!_visitedIds.Add(trimmed))
                        _visitedIds.Remove(trimmed);
                    changed = true;
                }
                else if (forcedValue.Value)
                {
                    changed = _visitedIds.Add(trimmed);
                }
                else
                {
                    changed = _visitedIds.Remove(trimmed);
                }

                if (changed)
                {
                    _mutationVersion++;
                    _cachedSnapshot = null;
                    path = _storagePath;
                    json = JsonSerializer.Serialize(_visitedIds.OrderBy(static x => x).ToList(), JsonOptions);
                }
            }

            if (changed)
                WriteToDiskLocked(path, json);
        }

        if (changed)
            PublishChanged();
        return GetSnapshot();
    }

    public LoreRadarSnapshot GetSnapshot(bool hideSensitiveLocation = false, string? language = null)
    {
        string lang = !string.IsNullOrWhiteSpace(language) ? language : (_getLanguage?.Invoke() ?? "en-GB");
        ShipState state = _fileWatcher.State;
        bool hasPos = state.StarPos is { Length: >= 3 } &&
                      double.IsFinite(state.StarPos[0]) &&
                      double.IsFinite(state.StarPos[1]) &&
                      double.IsFinite(state.StarPos[2]);
        double sx = hasPos ? state.StarPos![0] : 0;
        double sy = hasPos ? state.StarPos![1] : 0;
        double sz = hasPos ? state.StarPos![2] : 0;

        int version;
        HashSet<string> visitedCopy;
        lock (_syncLock)
        {
            if (_cachedSnapshot is { } cached &&
                cached.Version == _mutationVersion &&
                cached.HasPos == hasPos &&
                cached.Sx == sx &&
                cached.Sy == sy &&
                cached.Sz == sz &&
                cached.HideLoc == hideSensitiveLocation &&
                string.Equals(cached.Lang, lang, StringComparison.OrdinalIgnoreCase))
            {
                return cached.Snapshot;
            }
            version = _mutationVersion;
            visitedCopy = _visitedIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        var flight = FlightTranslations.ForLanguage(lang);

        var rows = new List<LoreLandmarkRow>(LoreRadarCatalog.Sites.Length);
        int nearbyUnvisited = 0;
        LoreLandmarkRow? nearestUnvisited = null;
        foreach (var site in LoreRadarCatalog.Sites)
        {
            bool isVisited = visitedCopy.Contains(site.Id);
            if (hideSensitiveLocation)
            {
                rows.Add(new LoreLandmarkRow(
                    site.Id,
                    site.Category,
                    StreamerPrivacyService.RedactedTag,
                    StreamerPrivacyService.RedactedTag,
                    StreamerPrivacyService.RedactedTag,
                    999999.0,
                    isVisited,
                    false,
                    StreamerPrivacyService.RedactedTag));
                continue;
            }

            double dist = 999999.0;
            if (hasPos)
            {
                double dx = site.X - sx;
                double dy = site.Y - sy;
                double dz = site.Z - sz;
                double rawDist = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
                if (double.IsFinite(rawDist))
                    dist = Math.Round(rawDist, 1);
            }

            bool within = hasPos && !isVisited && dist <= DefaultAlertRadiusLy;
            if (within)
                nearbyUnvisited++;

            var row = new LoreLandmarkRow(
                site.Id,
                site.Category,
                site.Name,
                site.SystemName,
                site.BodyOrLocation,
                dist,
                isVisited,
                within,
                site.LoreTeaser);
            rows.Add(row);

            if (!isVisited && (nearestUnvisited is null || dist < nearestUnvisited.DistanceLy))
                nearestUnvisited = row;
        }

        // Preserve stable ordering when distances are masked (no leaking nearest rank order).
        var ordered = hideSensitiveLocation
            ? rows.Take(12).ToList()
            : rows
                .OrderByDescending(static r => r.WithinAlertRadius)
                .ThenBy(static r => r.DistanceLy)
                .Take(12)
                .ToList();

        string alertBanner = "";
        if (!hideSensitiveLocation && nearbyUnvisited > 0 && nearestUnvisited is not null)
        {
            string bFmt = flight.TryGetValue("loreRadarAlertFmt", out var af)
                ? af
                : "📡 {0} unvisited lore site(s) within 50 LY — {1} ({2}) in {3}";
            alertBanner = string.Format(
                CultureInfo.InvariantCulture,
                bFmt,
                nearbyUnvisited,
                nearestUnvisited.Name,
                nearestUnvisited.DistanceDisplay,
                nearestUnvisited.SystemName);
        }

        string sumFmt = flight.TryGetValue("loreRadarSummaryFmt", out var sf)
            ? sf
            : "{0}/{1} visited · Nearest unvisited: {2}";
        string nearestText = hideSensitiveLocation
            ? StreamerPrivacyService.RedactedTag
            : (nearestUnvisited is null
                ? "—"
                : $"{nearestUnvisited.Name} ({nearestUnvisited.DistanceDisplay})");
        string summary = string.Format(
            CultureInfo.InvariantCulture,
            sumFmt,
            visitedCopy.Count,
            LoreRadarCatalog.Sites.Length,
            nearestText);

        var snapshot = new LoreRadarSnapshot(
            AlertRadiusLy: DefaultAlertRadiusLy,
            NearbyUnvisitedCount: hideSensitiveLocation ? 0 : nearbyUnvisited,
            TotalVisitedCount: visitedCopy.Count,
            TotalCatalogCount: LoreRadarCatalog.Sites.Length,
            AlertBanner: alertBanner,
            Summary: summary,
            NearestLandmarks: ordered);
        lock (_syncLock)
        {
            if (_mutationVersion == version)
                _cachedSnapshot = (version, hasPos, sx, sy, sz, hideSensitiveLocation, lang, snapshot);
        }
        return snapshot;
    }

    private void OnShipStateUpdated(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0 || state is null || _fileWatcher.IsReplayMode || state.StarPos is not { Length: >= 3 })
            return;

        CheckProximityAlerts(state);
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (Volatile.Read(ref _disposed) != 0 || ev.IsHistorical || ev.IsReplay || _fileWatcher.IsReplayMode)
            return;

        if (ev.EventType is not ("FSDJump" or "Location" or "CarrierJump"))
            return;

        string sysName = (JsonElementExtensions.GetStr(ev.Data, "StarSystem") ?? _fileWatcher.State.CurrentSystem).Trim();
        if (!string.IsNullOrWhiteSpace(sysName))
        {
            bool newlyVisited = false;
            lock (_ioLock)
            {
                string path = "";
                string json = "";
                lock (_syncLock)
                {
                    foreach (var site in LoreRadarCatalog.Sites)
                    {
                        if (string.Equals(site.SystemName, sysName, StringComparison.OrdinalIgnoreCase) &&
                            _visitedIds.Add(site.Id))
                        {
                            newlyVisited = true;
                        }
                    }
                    if (newlyVisited)
                    {
                        _mutationVersion++;
                        _cachedSnapshot = null;
                        path = _storagePath;
                        json = JsonSerializer.Serialize(_visitedIds.OrderBy(static x => x).ToList(), JsonOptions);
                    }
                }
                if (newlyVisited)
                    WriteToDiskLocked(path, json);
            }
            if (newlyVisited)
                PublishChanged();
        }

        CheckProximityAlerts(_fileWatcher.State);
    }

    private void CheckProximityAlerts(ShipState state)
    {
        if (state.StarPos is not { Length: >= 3 })
            return;
        double sx = state.StarPos[0], sy = state.StarPos[1], sz = state.StarPos[2];
        if (!double.IsFinite(sx) || !double.IsFinite(sy) || !double.IsFinite(sz))
            return;

        var prevPos = Volatile.Read(ref _lastPosKey);
        if (prevPos is not null && prevPos.X == sx && prevPos.Y == sy && prevPos.Z == sz)
            return;

        List<LoreLandmarkRow>? newlyTriggered = null;
        const double radiusSq = DefaultAlertRadiusLy * DefaultAlertRadiusLy;
        lock (_syncLock)
        {
            if (_lastPosKey is { } lockedPrev && lockedPrev.X == sx && lockedPrev.Y == sy && lockedPrev.Z == sz)
                return;
            Volatile.Write(ref _lastPosKey, new LastPosKey(sx, sy, sz));

            foreach (var site in LoreRadarCatalog.Sites)
            {
                if (_visitedIds.Contains(site.Id) || _notifiedThisSessionIds.Contains(site.Id))
                    continue;
                double dx = site.X - sx;
                double dy = site.Y - sy;
                double dz = site.Z - sz;
                double distSq = (dx * dx) + (dy * dy) + (dz * dz);
                if (!double.IsFinite(distSq) || distSq > radiusSq)
                    continue;

                double dist = Math.Round(Math.Sqrt(distSq), 1);
                if (dist <= DefaultAlertRadiusLy)
                {
                    _notifiedThisSessionIds.Add(site.Id);
                    newlyTriggered ??= new List<LoreLandmarkRow>();
                    newlyTriggered.Add(new LoreLandmarkRow(
                        site.Id,
                        site.Category,
                        site.Name,
                        site.SystemName,
                        site.BodyOrLocation,
                        dist,
                        IsVisited: false,
                        WithinAlertRadius: true,
                        site.LoreTeaser));
                }
            }
        }

        if (newlyTriggered is { Count: > 0 })
        {
            foreach (var hit in newlyTriggered)
                PublishNearbyLore(hit);
            PublishChanged();
        }
    }

    private void LoadFromDisk()
    {
        lock (_ioLock)
        {
            string path;
            lock (_syncLock) path = _storagePath;
            var loaded = ReadFromDiskLocked(path);
            if (loaded is null) return;
            lock (_syncLock)
            {
                _visitedIds.Clear();
                foreach (var id in loaded)
                {
                    if (!string.IsNullOrWhiteSpace(id) && ValidSiteIds.Contains(id.Trim()))
                        _visitedIds.Add(id.Trim());
                }
                _mutationVersion++;
                _cachedSnapshot = null;
            }
        }
    }

    private static List<string>? ReadFromDiskLocked(string path)
    {
        try
        {
            if (JournalEventHelpers.HasReparsePointInPath(path)) return null;
            if (!File.Exists(path)) return null;
            var fi = new FileInfo(path);
            if (fi.Length > MaxPersistedBytes)
            {
                AppDiagnosticsLogger.Warn("LoreRadar", $"Skipping oversized visited file '{path}' ({fi.Length} bytes).");
                return null;
            }
            return JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path), JsonOptions);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("LoreRadar", $"Failed reading '{path}': {ex.Message}");
            return null;
        }
    }

    private static void WriteToDiskLocked(string path, string json)
    {
        try
        {
            if (JournalEventHelpers.HasReparsePointInPath(path))
            {
                AppDiagnosticsLogger.Warn("LoreRadar", $"Refusing to write reparse-point path '{path}'.");
                return;
            }
            JournalEventHelpers.AtomicWriteUtf8File(path, json);
        }
        catch (Exception ex) { AppDiagnosticsLogger.Warn("LoreRadar", $"Failed saving '{path}': {ex.Message}"); }
    }

    private void PublishChanged()
    {
        foreach (var handler in Delegate.EnumerateInvocationList(Changed))
        {
            try { handler(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("LoreRadar", $"Changed subscriber failed: {ex.Message}"); }
        }
    }

    private void PublishNearbyLore(LoreLandmarkRow hit)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(NearbyLoreDetected))
        {
            try { handler(hit); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("LoreRadar", $"NearbyLoreDetected subscriber failed: {ex.Message}"); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        lock (_ioLock) { }
    }
}
