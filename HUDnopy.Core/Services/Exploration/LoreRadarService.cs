// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/Exploration/LoreRadarService.cs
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
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly FrozenSet<string> ValidSiteIds =
        LoreRadarCatalog.Sites.Select(static s => s.Id).ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Func<string>? _getLanguage;
    private readonly Lock _syncLock = new();
    private readonly Lock _ioLock = new();

    private readonly HashSet<string> _visitedIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _notifiedThisSessionIds = new(StringComparer.OrdinalIgnoreCase);
    private string _storagePath;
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
        if (string.Equals(currentPath, targetPath, StringComparison.OrdinalIgnoreCase))
            return;

        string? jsonToAdopt = null;
        lock (_ioLock)
        {
            var loaded = File.Exists(targetPath) ? ReadFromDisk(targetPath) : null;
            lock (_syncLock)
            {
                _storagePath = targetPath;
                _notifiedThisSessionIds.Clear();
                if (loaded is not null)
                {
                    _visitedIds.Clear();
                    foreach (var id in loaded)
                    {
                        if (!string.IsNullOrWhiteSpace(id) && ValidSiteIds.Contains(id.Trim()))
                            _visitedIds.Add(id.Trim());
                    }
                }
                else if (isInitialAdoption && _visitedIds.Count > 0)
                {
                    jsonToAdopt = JsonSerializer.Serialize(_visitedIds.OrderBy(static x => x).ToList(), JsonOptions);
                }
                else if (!isInitialAdoption)
                {
                    _visitedIds.Clear();
                }
            }

            if (jsonToAdopt is not null)
            {
                try { JournalEventHelpers.AtomicWriteUtf8File(targetPath, jsonToAdopt); }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("LoreRadar", $"Failed adopting visited state: {ex.Message}"); }
            }
        }

        PublishChanged();
    }

    public LoreRadarSnapshot MarkVisited(string landmarkId, bool visited = true)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(landmarkId))
            return GetSnapshot();

        string trimmed = landmarkId.Trim();
        if (!ValidSiteIds.Contains(trimmed))
            return GetSnapshot();

        lock (_ioLock)
        {
            string path;
            string json;
            lock (_syncLock)
            {
                if (visited)
                    _visitedIds.Add(trimmed);
                else
                    _visitedIds.Remove(trimmed);
                path = _storagePath;
                json = JsonSerializer.Serialize(_visitedIds.OrderBy(static x => x).ToList(), JsonOptions);
            }

            WriteToDiskLocked(path, json);
        }

        PublishChanged();
        return GetSnapshot();
    }

    public LoreRadarSnapshot GetSnapshot(bool hideSensitiveLocation = false, string? language = null)
    {
        string lang = !string.IsNullOrWhiteSpace(language) ? language : (_getLanguage?.Invoke() ?? "en-GB");
        var flight = FlightTranslations.ForLanguage(lang);
        ShipState state = _fileWatcher.State;
        bool hasPos = state.StarPos is { Length: >= 3 } &&
                      double.IsFinite(state.StarPos[0]) &&
                      double.IsFinite(state.StarPos[1]) &&
                      double.IsFinite(state.StarPos[2]);
        double sx = hasPos ? state.StarPos![0] : 0;
        double sy = hasPos ? state.StarPos![1] : 0;
        double sz = hasPos ? state.StarPos![2] : 0;

        HashSet<string> visitedCopy;
        lock (_syncLock)
            visitedCopy = _visitedIds.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var rows = new List<LoreLandmarkRow>(LoreRadarCatalog.Sites.Length);
        foreach (var site in LoreRadarCatalog.Sites)
        {
            double dist = hasPos
                ? Math.Round(Math.Sqrt(
                    ((site.X - sx) * (site.X - sx)) +
                    ((site.Y - sy) * (site.Y - sy)) +
                    ((site.Z - sz) * (site.Z - sz))), 1)
                : 999999.0;

            bool isVisited = visitedCopy.Contains(site.Id);
            bool within = hasPos && !isVisited && dist <= DefaultAlertRadiusLy;
            string sysDisp = hideSensitiveLocation ? StreamerPrivacyService.RedactedTag : site.SystemName;
            string locDisp = hideSensitiveLocation ? StreamerPrivacyService.RedactedTag : site.BodyOrLocation;

            rows.Add(new LoreLandmarkRow(
                site.Id,
                site.Category,
                site.Name,
                sysDisp,
                locDisp,
                dist,
                isVisited,
                within,
                site.LoreTeaser));
        }

        var ordered = rows
            .OrderByDescending(static r => r.WithinAlertRadius)
            .ThenBy(static r => r.DistanceLy)
            .Take(12)
            .ToList();

        int nearbyUnvisited = rows.Count(static r => r.WithinAlertRadius);
        var nearestUnvisited = ordered.FirstOrDefault(static r => !r.IsVisited);
        string alertBanner = "";
        if (nearbyUnvisited > 0 && nearestUnvisited is not null)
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
        string nearestText = nearestUnvisited is null
            ? "—"
            : $"{nearestUnvisited.Name} ({nearestUnvisited.DistanceDisplay})";
        string summary = string.Format(
            CultureInfo.InvariantCulture,
            sumFmt,
            visitedCopy.Count,
            LoreRadarCatalog.Sites.Length,
            nearestText);

        return new LoreRadarSnapshot(
            AlertRadiusLy: DefaultAlertRadiusLy,
            NearbyUnvisitedCount: nearbyUnvisited,
            TotalVisitedCount: visitedCopy.Count,
            TotalCatalogCount: LoreRadarCatalog.Sites.Length,
            AlertBanner: alertBanner,
            Summary: summary,
            NearestLandmarks: ordered);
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

        if (ev.EventType is not ("FSDJump" or "Location"))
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

        var newlyTriggered = new List<LoreLandmarkRow>();
        lock (_syncLock)
        {
            foreach (var site in LoreRadarCatalog.Sites)
            {
                if (_visitedIds.Contains(site.Id) || _notifiedThisSessionIds.Contains(site.Id))
                    continue;
                double dist = Math.Round(Math.Sqrt(
                    ((site.X - sx) * (site.X - sx)) +
                    ((site.Y - sy) * (site.Y - sy)) +
                    ((site.Z - sz) * (site.Z - sz))), 1);
                if (dist <= DefaultAlertRadiusLy)
                {
                    _notifiedThisSessionIds.Add(site.Id);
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

        foreach (var hit in newlyTriggered)
            PublishNearbyLore(hit);
        if (newlyTriggered.Count > 0)
            PublishChanged();
    }

    private void LoadFromDisk()
    {
        string path;
        lock (_syncLock) path = _storagePath;
        var loaded = ReadFromDisk(path);
        if (loaded is null) return;
        lock (_syncLock)
        {
            _visitedIds.Clear();
            foreach (var id in loaded)
            {
                if (!string.IsNullOrWhiteSpace(id) && ValidSiteIds.Contains(id.Trim()))
                    _visitedIds.Add(id.Trim());
            }
        }
    }

    private List<string>? ReadFromDisk(string path)
    {
        lock (_ioLock)
        {
            try
            {
                if (!File.Exists(path)) return null;
                return JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path), JsonOptions);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("LoreRadar", $"Failed reading '{path}': {ex.Message}");
                return null;
            }
        }
    }

    private static void WriteToDiskLocked(string path, string json)
    {
        try { JournalEventHelpers.AtomicWriteUtf8File(path, json); }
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
    }
}
