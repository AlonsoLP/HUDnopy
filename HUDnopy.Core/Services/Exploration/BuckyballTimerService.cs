// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Exploration/BuckyballTimerService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Tracks Buckyball FSD jump splits (Undocked -> FSDJump -> Docked)
//              and per-(ShipType, StationType) docking personal bests per CMDR.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using HUDnopy.Localization;
using HUDnopy.Models;
using HUDnopy.Storage.Repositories;

namespace HUDnopy.Services;

/// <summary>
/// Measures Buckyball speedrun jump splits and station docking times per ship/station type,
/// persisting personal best records per commander FID and exporting CWE-1236-safe CSV files.
/// </summary>
public sealed class BuckyballTimerService : ICommanderScopedService, IDisposable
{
    public const string FileName = "buckyball-records.json";
    public const int MaxSplitsPerRun = 200;
    private const long MaxPersistedBytes = 2 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Func<string>? _getLanguage;
    private readonly Lock _syncLock = new();
    private readonly Lock _ioLock = new();

    private readonly List<BuckyballJumpSplit> _splits = new();
    private readonly List<DockingPersonalBest> _personalBests = new();

    private CommanderHistoryDatabase? _historyDb;
    private CommanderHistoryRepository? _repository;
    private string _storagePath;
    private bool _runActive;
    private int _nextJumpIndex;
    private DateTimeOffset? _runStartedUtc;
    private DateTimeOffset? _lastJumpUtc;
    private DateTimeOffset? _lastRecordedTimestampUtc;

    private bool _dockingTimerActive;
    private DateTimeOffset? _dockingStartedUtc;
    private string _activeStationTarget = "";
    private string _activeStationType = "";
    private double? _lastDockingSeconds;
    private bool _lastDockingWasNewPb;
    private int _mutationVersion;
    private (int Version, string ShipType, bool HideLoc, string Lang, BuckyballTimerSnapshot Snapshot)? _cachedIdleSnapshot;
    private int _disposed;

    /// <summary>Raised outside locks whenever split history or docking PBs update.</summary>
    public event Action? Changed;

    public BuckyballTimerService(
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
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
    }

    /// <summary>Isolates persisted docking PBs to a specific commander profile directory.</summary>
    public void SwitchCommanderDirectory(string? commanderDirectory, bool isInitialAdoption = false)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(commanderDirectory))
            return;

        string targetPath = Path.Combine(Path.GetFullPath(commanderDirectory.Trim()), FileName);
        string currentPath;
        lock (_syncLock)
            currentPath = _storagePath;

        StringComparison pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(currentPath, targetPath, pathCmp))
            return;

        lock (_ioLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            lock (_syncLock)
            {
                if (string.Equals(_storagePath, targetPath, pathCmp))
                    return;
            }

            var (newDb, newRepo, loaded, targetHasData) = OpenAndLoadRepositorySafe(targetPath);
            CommanderHistoryDatabase? oldDb = _historyDb;
            _historyDb = newDb;
            _repository = newRepo;
            List<DockingPersonalBest>? pbsToAdopt = null;

            lock (_syncLock)
            {
                _storagePath = targetPath;
                if (targetHasData)
                {
                    _personalBests.Clear();
                    _personalBests.AddRange(SanitizePersonalBests(loaded));
                }
                else if (isInitialAdoption && newRepo is not null && _personalBests.Count > 0)
                {
                    pbsToAdopt = _personalBests.ToList();
                }
                else
                {
                    _personalBests.Clear();
                }

                ResetRunStateLocked();
            }

            if (pbsToAdopt is not null && newRepo is not null)
            {
                try { newRepo.ReplaceAllBuckyballPbs(pbsToAdopt); }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("BuckyballTimer", $"Failed adopting records: {ex.Message}"); }
            }

            oldDb?.Dispose();
        }

        PublishChanged();
    }

    /// <summary>Manually starts a Buckyball split timer run immediately.</summary>
    public BuckyballTimerSnapshot StartManualRun(DateTimeOffset? nowOverride = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return GetSnapshot(nowOverride: nowOverride);

        DateTimeOffset now = nowOverride ?? DateTimeOffset.UtcNow;
        lock (_syncLock)
        {
            _splits.Clear();
            _nextJumpIndex = 0;
            _runActive = true;
            _runStartedUtc = now;
            _lastJumpUtc = now;
            _lastRecordedTimestampUtc = now;
            _dockingTimerActive = false;
            _dockingStartedUtc = null;
            _lastDockingSeconds = null;
            _lastDockingWasNewPb = false;
            _mutationVersion++;
            _cachedIdleSnapshot = null;
        }

        var snap = GetSnapshot(nowOverride: now);
        PublishChanged();
        return snap;
    }

    /// <summary>Resets active splits and docking timer while keeping saved docking personal bests.</summary>
    public BuckyballTimerSnapshot ResetRun()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return GetSnapshot();

        lock (_syncLock)
            ResetRunStateLocked();

        var snap = GetSnapshot();
        PublishChanged();
        return snap;
    }

    /// <summary>Returns a thread-safe snapshot of current Buckyball splits and docking personal bests.</summary>
    public BuckyballTimerSnapshot GetSnapshot(
        bool hideSensitiveLocation = false,
        string? language = null,
        DateTimeOffset? nowOverride = null)
    {
        string lang = !string.IsNullOrWhiteSpace(language) ? language : (_getLanguage?.Invoke() ?? "en-GB");
        ShipState state = _fileWatcher.State;
        string shipType = string.IsNullOrWhiteSpace(state.ShipType) ? "—" : state.ShipType.Trim();
        DateTimeOffset now = nowOverride ?? DateTimeOffset.UtcNow;

        bool canCacheIdle;
        int version;
        bool runActive;
        bool dockingActive;
        double elapsedRun = 0.0;
        double currentDocking = 0.0;
        double? lastDocking;
        bool lastPb;
        string stationTarget;
        List<BuckyballJumpSplit> splitsCopy;
        List<DockingPersonalBest> pbsCopy;

        lock (_syncLock)
        {
            canCacheIdle = !_runActive && !_dockingTimerActive && !nowOverride.HasValue;
            if (canCacheIdle &&
                _cachedIdleSnapshot is { } cached &&
                cached.Version == _mutationVersion &&
                cached.HideLoc == hideSensitiveLocation &&
                string.Equals(cached.ShipType, shipType, StringComparison.Ordinal) &&
                string.Equals(cached.Lang, lang, StringComparison.OrdinalIgnoreCase))
            {
                return cached.Snapshot;
            }
            version = _mutationVersion;

            runActive = _runActive;
            dockingActive = _dockingTimerActive;
            lastDocking = _lastDockingSeconds;
            lastPb = _lastDockingWasNewPb;
            stationTarget = _activeStationTarget;
            splitsCopy = _splits.ToList();
            pbsCopy = _personalBests.ToList();

            if (_runStartedUtc.HasValue)
            {
                double fromLast = _lastRecordedTimestampUtc.HasValue
                    ? Math.Max(0.0, (_lastRecordedTimestampUtc.Value - _runStartedUtc.Value).TotalSeconds)
                    : 0.0;
                double fromWall = _runActive
                    ? Math.Max(0.0, (now - _runStartedUtc.Value).TotalSeconds)
                    : 0.0;
                elapsedRun = Math.Round(Math.Max(fromLast, fromWall), 1);
            }

            if (_dockingTimerActive && _dockingStartedUtc.HasValue)
            {
                currentDocking = Math.Round(Math.Max(0.0, (now - _dockingStartedUtc.Value).TotalSeconds), 1);
            }
            else if (_lastDockingSeconds.HasValue)
            {
                currentDocking = _lastDockingSeconds.Value;
            }
        }

        var flight = FlightTranslations.ForLanguage(lang);
        if (pbsCopy.Count > 1)
            pbsCopy.Sort(static (a, b) => a.BestDockingSeconds.CompareTo(b.BestDockingSeconds));

        if (hideSensitiveLocation)
        {
            stationTarget = string.IsNullOrWhiteSpace(stationTarget) ? "—" : StreamerPrivacyService.RedactedTag;
            for (int i = 0; i < splitsCopy.Count; i++)
                splitsCopy[i] = splitsCopy[i] with { SystemName = StreamerPrivacyService.RedactedTag };
            for (int i = 0; i < pbsCopy.Count; i++)
            {
                pbsCopy[i] = pbsCopy[i] with
                {
                    BestStationName = StreamerPrivacyService.RedactedTag,
                    BestSystemName = StreamerPrivacyService.RedactedTag
                };
            }
        }

        string elapsedDisplay = FormatElapsedRun(elapsedRun);
        string dockDisplay = string.Create(CultureInfo.InvariantCulture, $"{currentDocking:0.0} s");

        string badge = runActive
            ? (flight.TryGetValue("buckyballRunningBadge", out var rb) ? rb : "RUNNING")
            : (splitsCopy.Count > 0 || lastDocking.HasValue
                ? (flight.TryGetValue("buckyballCompletedBadge", out var cb) ? cb : "FINISHED")
                : (flight.TryGetValue("buckyballIdleBadge", out var ib) ? ib : "IDLE"));

        string summaryFmt = flight.TryGetValue("buckyballSummaryFmt", out var sf)
            ? sf
            : "{0} · {1} jumps ({2}) · Last dock: {3}{4}";
        string lastDockText = lastDocking.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"{lastDocking.Value:0.0}s")
            : "—";
        string pbSuffix = lastPb ? " ★PB" : "";
        string summary = string.Format(
            CultureInfo.InvariantCulture,
            summaryFmt,
            badge,
            splitsCopy.Count,
            elapsedDisplay,
            lastDockText,
            pbSuffix);

        var snapshot = new BuckyballTimerSnapshot(
            IsRunActive: runActive,
            IsDockingTimerActive: dockingActive,
            RunStatusBadge: badge,
            ElapsedRunSeconds: elapsedRun,
            ElapsedRunDisplay: elapsedDisplay,
            CurrentDockingSeconds: currentDocking,
            CurrentDockingDisplay: dockDisplay,
            LastDockingSeconds: lastDocking,
            LastDockingWasNewPb: lastPb,
            CurrentShipType: shipType,
            ActiveStationTarget: string.IsNullOrWhiteSpace(stationTarget) ? "—" : stationTarget,
            Summary: summary,
            CurrentSplits: splitsCopy,
            PersonalBests: pbsCopy);
        if (canCacheIdle)
        {
            lock (_syncLock)
            {
                if (_mutationVersion == version && !_runActive && !_dockingTimerActive)
                    _cachedIdleSnapshot = (version, shipType, hideSensitiveLocation, lang, snapshot);
            }
        }
        return snapshot;
    }

    /// <summary>Exports current Buckyball splits and docking personal bests to RFC4180 CSV with CWE-1236 formula neutralization.</summary>
    public string ExportSplitsCsv(bool hideSensitiveLocation = false)
    {
        var snap = GetSnapshot(hideSensitiveLocation: hideSensitiveLocation);
        var sb = new StringBuilder();
        sb.AppendLine("RecordType,IndexOrShip,SystemOrStationType,StarClassOrStation,SplitOrBestSeconds,ElapsedOrSystem,TimestampUtc");

        foreach (var sp in snap.CurrentSplits)
        {
            sb.Append(JournalEventHelpers.EscapeCsvCell("Split")).Append(',')
              .Append(JournalEventHelpers.EscapeCsvCell(sp.JumpIndex.ToString(CultureInfo.InvariantCulture))).Append(',')
              .Append(JournalEventHelpers.EscapeCsvCell(sp.SystemName)).Append(',')
              .Append(JournalEventHelpers.EscapeCsvCell(sp.StarClass)).Append(',')
              .Append(JournalEventHelpers.EscapeCsvCell(sp.SplitSeconds.ToString("0.0", CultureInfo.InvariantCulture))).Append(',')
              .Append(JournalEventHelpers.EscapeCsvCell(sp.ElapsedSeconds.ToString("0.0", CultureInfo.InvariantCulture))).Append(',')
              .Append(JournalEventHelpers.EscapeCsvCell(sp.TimestampUtc.ToString("O", CultureInfo.InvariantCulture)))
              .AppendLine();
        }

        foreach (var pb in snap.PersonalBests)
        {
            sb.Append(JournalEventHelpers.EscapeCsvCell("DockingPB")).Append(',')
              .Append(JournalEventHelpers.EscapeCsvCell(pb.ShipType)).Append(',')
              .Append(JournalEventHelpers.EscapeCsvCell(pb.StationType)).Append(',')
              .Append(JournalEventHelpers.EscapeCsvCell(pb.BestStationName)).Append(',')
              .Append(JournalEventHelpers.EscapeCsvCell(pb.BestDockingSeconds.ToString("0.0", CultureInfo.InvariantCulture))).Append(',')
              .Append(JournalEventHelpers.EscapeCsvCell(pb.BestSystemName)).Append(',')
              .Append(JournalEventHelpers.EscapeCsvCell(pb.AchievedUtc.ToString("O", CultureInfo.InvariantCulture)))
              .AppendLine();
        }

        return sb.ToString();
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (Volatile.Read(ref _disposed) != 0 || ev.IsHistorical || ev.IsReplay || _fileWatcher.IsReplayMode)
            return;

        ShipState state = _fileWatcher.State;
        bool updated = false;

        switch (ev.EventType)
        {
            case "Undocked":
            {
                lock (_syncLock)
                {
                    _splits.Clear();
                    _nextJumpIndex = 0;
                    _runActive = true;
                    _runStartedUtc = ev.Timestamp;
                    _lastJumpUtc = ev.Timestamp;
                    _lastRecordedTimestampUtc = ev.Timestamp;
                    _dockingTimerActive = false;
                    _dockingStartedUtc = null;
                    _activeStationTarget = "";
                    _activeStationType = "";
                    _lastDockingWasNewPb = false;
                    _mutationVersion++;
                    _cachedIdleSnapshot = null;
                    updated = true;
                }
                break;
            }
            case "FSDJump":
            {
                string sys = JsonElementExtensions.GetStr(ev.Data, "StarSystem") ?? "—";
                string starClass = JsonElementExtensions.GetStr(ev.Data, "StarClass") ?? "—";
                lock (_syncLock)
                {
                    if (!_runActive || !_runStartedUtc.HasValue)
                    {
                        _splits.Clear();
                        _nextJumpIndex = 0;
                        _runActive = true;
                        _runStartedUtc = ev.Timestamp;
                        _lastJumpUtc = ev.Timestamp;
                        _lastRecordedTimestampUtc = ev.Timestamp;
                    }

                    double splitSec = Math.Round(Math.Max(0.0, (ev.Timestamp - (_lastJumpUtc ?? _runStartedUtc.Value)).TotalSeconds), 1);
                    double elapsedSec = Math.Round(Math.Max(0.0, (ev.Timestamp - _runStartedUtc.Value).TotalSeconds), 1);

                    _splits.Add(new BuckyballJumpSplit(
                        JumpIndex: ++_nextJumpIndex,
                        TimestampUtc: ev.Timestamp,
                        SystemName: sys,
                        StarClass: starClass,
                        SplitSeconds: splitSec,
                        ElapsedSeconds: elapsedSec));

                    if (_splits.Count > MaxSplitsPerRun)
                        _splits.RemoveRange(0, _splits.Count - MaxSplitsPerRun);

                    if (!_lastJumpUtc.HasValue || ev.Timestamp > _lastJumpUtc.Value)
                        _lastJumpUtc = ev.Timestamp;
                    if (!_lastRecordedTimestampUtc.HasValue || ev.Timestamp > _lastRecordedTimestampUtc.Value)
                        _lastRecordedTimestampUtc = ev.Timestamp;
                    _mutationVersion++;
                    _cachedIdleSnapshot = null;
                    updated = true;
                }
                break;
            }
            case "DockingGranted":
            {
                string stationName = JsonElementExtensions.GetStr(ev.Data, "StationName") ?? "—";
                string stationType = JsonElementExtensions.GetStr(ev.Data, "StationType") ?? "Starport";
                lock (_syncLock)
                {
                    _dockingTimerActive = true;
                    _dockingStartedUtc = ev.Timestamp;
                    _activeStationTarget = stationName;
                    _activeStationType = stationType;
                    _lastDockingWasNewPb = false;
                    if (_runActive && (!_lastRecordedTimestampUtc.HasValue || ev.Timestamp > _lastRecordedTimestampUtc.Value))
                        _lastRecordedTimestampUtc = ev.Timestamp;
                    _mutationVersion++;
                    _cachedIdleSnapshot = null;
                    updated = true;
                }
                break;
            }
            case "DockingCancelled":
            case "DockingDenied":
            case "DockingTimeout":
            {
                lock (_syncLock)
                {
                    if (_dockingTimerActive)
                    {
                        _dockingTimerActive = false;
                        _dockingStartedUtc = null;
                        _mutationVersion++;
                        _cachedIdleSnapshot = null;
                        updated = true;
                    }
                }
                break;
            }
            case "Docked":
            {
                string? rawStationName = JsonElementExtensions.GetStr(ev.Data, "StationName");
                string stationType = JsonElementExtensions.GetStr(ev.Data, "StationType") ?? "";
                string sysName = JsonElementExtensions.GetStr(ev.Data, "StarSystem") ?? state.CurrentSystem;
                string shipType = string.IsNullOrWhiteSpace(state.ShipType) ? "Unknown Ship" : state.ShipType.Trim();
                bool persistPb = false;

                List<DockingPersonalBest>? pbsToWrite = null;
                lock (_ioLock)
                {
                    lock (_syncLock)
                    {
                        string stationName = string.IsNullOrWhiteSpace(rawStationName) ? _activeStationTarget : rawStationName;
                        if (string.IsNullOrWhiteSpace(stationName))
                            stationName = "—";
                        if (string.IsNullOrWhiteSpace(stationType))
                            stationType = string.IsNullOrWhiteSpace(_activeStationType) ? "Starport" : _activeStationType;

                        if (_dockingTimerActive && _dockingStartedUtc.HasValue)
                        {
                            double rawSeconds = (ev.Timestamp - _dockingStartedUtc.Value).TotalSeconds;
                            if (double.IsFinite(rawSeconds) && rawSeconds > 0.0)
                            {
                                double dockSeconds = Math.Round(Math.Max(0.1, rawSeconds), 1);
                                _lastDockingSeconds = dockSeconds;

                                int existingIdx = _personalBests.FindIndex(p =>
                                    string.Equals(p.ShipType, shipType, StringComparison.OrdinalIgnoreCase) &&
                                    string.Equals(p.StationType, stationType, StringComparison.OrdinalIgnoreCase));

                                if (existingIdx < 0)
                                {
                                    _personalBests.Add(new DockingPersonalBest(
                                        shipType, stationType, stationName, sysName, dockSeconds, ev.Timestamp));
                                    _lastDockingWasNewPb = true;
                                    persistPb = true;
                                }
                                else if (dockSeconds < _personalBests[existingIdx].BestDockingSeconds)
                                {
                                    _personalBests[existingIdx] = new DockingPersonalBest(
                                        shipType, stationType, stationName, sysName, dockSeconds, ev.Timestamp);
                                    _lastDockingWasNewPb = true;
                                    persistPb = true;
                                }
                                else
                                {
                                    _lastDockingWasNewPb = false;
                                }
                            }
                            else
                            {
                                _lastDockingWasNewPb = false;
                            }
                        }

                        _dockingTimerActive = false;
                        _dockingStartedUtc = null;
                        _activeStationTarget = stationName;
                        _activeStationType = stationType;
                        if (_runActive && (!_lastRecordedTimestampUtc.HasValue || ev.Timestamp > _lastRecordedTimestampUtc.Value))
                            _lastRecordedTimestampUtc = ev.Timestamp;
                        _runActive = false;
                        _mutationVersion++;
                        _cachedIdleSnapshot = null;
                        updated = true;

                        if (persistPb)
                            pbsToWrite = _personalBests.ToList();
                    }

                    if (pbsToWrite is not null)
                        WritePersonalBestsLocked(pbsToWrite);
                }
                break;
            }
            case "Died":
            {
                lock (_syncLock)
                {
                    if (_runActive || _dockingTimerActive)
                    {
                        if (_runActive && (!_lastRecordedTimestampUtc.HasValue || ev.Timestamp > _lastRecordedTimestampUtc.Value))
                            _lastRecordedTimestampUtc = ev.Timestamp;
                        _runActive = false;
                        _dockingTimerActive = false;
                        _dockingStartedUtc = null;
                        _mutationVersion++;
                        _cachedIdleSnapshot = null;
                        updated = true;
                    }
                }
                break;
            }
        }

        if (updated)
            PublishChanged();
    }

    private void ResetRunStateLocked()
    {
        _splits.Clear();
        _nextJumpIndex = 0;
        _runActive = false;
        _runStartedUtc = null;
        _lastJumpUtc = null;
        _lastRecordedTimestampUtc = null;
        _dockingTimerActive = false;
        _dockingStartedUtc = null;
        _activeStationTarget = "";
        _activeStationType = "";
        _lastDockingSeconds = null;
        _lastDockingWasNewPb = false;
        _mutationVersion++;
        _cachedIdleSnapshot = null;
    }

    private static string FormatElapsedRun(double elapsedSeconds)
    {
        double safe = double.IsFinite(elapsedSeconds) && elapsedSeconds > 0 ? elapsedSeconds : 0.0;
        long totalTenths = (long)Math.Min(Math.Round(safe * 10.0, MidpointRounding.AwayFromZero), 99_999L * 36_000L);
        long tenths = totalTenths % 10;
        long totalSec = totalTenths / 10;
        long sec = totalSec % 60;
        long totalMin = totalSec / 60;
        long min = totalMin % 60;
        long hours = totalMin / 60;
        return string.Create(CultureInfo.InvariantCulture, $"{hours:00}:{min:00}:{sec:00}.{tenths:0}");
    }

    private static List<DockingPersonalBest> SanitizePersonalBests(IEnumerable<DockingPersonalBest> items)
    {
        var byKey = new Dictionary<(string Ship, string Station), DockingPersonalBest>();
        foreach (var p in items)
        {
            if (p is null ||
                string.IsNullOrWhiteSpace(p.ShipType) ||
                string.IsNullOrWhiteSpace(p.StationType) ||
                !double.IsFinite(p.BestDockingSeconds) ||
                p.BestDockingSeconds <= 0)
            {
                continue;
            }

            var cleaned = p with
            {
                ShipType = p.ShipType.Trim(),
                StationType = p.StationType.Trim(),
                BestStationName = string.IsNullOrWhiteSpace(p.BestStationName) ? "—" : p.BestStationName.Trim(),
                BestSystemName = string.IsNullOrWhiteSpace(p.BestSystemName) ? "—" : p.BestSystemName.Trim()
            };
            var key = (cleaned.ShipType.ToUpperInvariant(), cleaned.StationType.ToUpperInvariant());
            if (!byKey.TryGetValue(key, out var existing) || cleaned.BestDockingSeconds < existing.BestDockingSeconds)
                byKey[key] = cleaned;
        }
        return byKey.Values.ToList();
    }

    private void LoadFromDisk()
    {
        lock (_ioLock)
        {
            string path;
            lock (_syncLock)
                path = _storagePath;
            var (db, repo, loaded, _) = OpenAndLoadRepositorySafe(path);
            _historyDb?.Dispose();
            _historyDb = db;
            _repository = repo;
            if (loaded.Count == 0)
                return;
            lock (_syncLock)
            {
                _personalBests.Clear();
                _personalBests.AddRange(SanitizePersonalBests(loaded));
                _mutationVersion++;
                _cachedIdleSnapshot = null;
            }
        }
    }

    private static (CommanderHistoryDatabase? Db, CommanderHistoryRepository? Repo, List<DockingPersonalBest> Records, bool HasData) OpenAndLoadRepositorySafe(string legacyJsonPath)
    {
        bool hasLegacyFile = File.Exists(legacyJsonPath);
        try
        {
            var res = OpenAndLoadRepository(legacyJsonPath);
            return (res.Db, res.Repo, res.Records, res.HasData || hasLegacyFile);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("BuckyballTimer", $"Failed opening SQLite database for '{legacyJsonPath}': {ex.Message}");
            return (null, null, new List<DockingPersonalBest>(), hasLegacyFile);
        }
    }

    private static (CommanderHistoryDatabase Db, CommanderHistoryRepository Repo, List<DockingPersonalBest> Records, bool HasData) OpenAndLoadRepository(string legacyJsonPath)
    {
        string dbPath = CommanderHistoryDatabase.ResolveDatabasePath(legacyJsonPath, FileName);
        var db = new CommanderHistoryDatabase(dbPath);
        CommanderHistoryRepository repo;
        bool migratedFromLegacy = false;
        try
        {
            repo = new CommanderHistoryRepository(db);
            bool hasAny = repo.HasAnyBuckyballPbs();
            if (!hasAny && File.Exists(legacyJsonPath))
            {
                var legacy = ReadFromDiskLocked(legacyJsonPath);
                if (legacy is not null)
                {
                    try
                    {
                        repo.ReplaceAllBuckyballPbs(SanitizePersonalBests(legacy), recordLegacyMigrationFromFile: Path.GetFileName(legacyJsonPath));
                        CommanderHistoryDatabase.BackupMigratedJsonFile(legacyJsonPath);
                        migratedFromLegacy = true;
                    }
                    catch (Exception ex)
                    {
                        AppDiagnosticsLogger.Warn("BuckyballTimer", $"Failed migrating legacy records to SQLite: {ex.Message}");
                    }
                }
            }
        }
        catch
        {
            db.Dispose();
            throw;
        }

        try
        {
            var loaded = repo.LoadBuckyballPbs();
            return (db, repo, loaded, loaded.Count > 0 || migratedFromLegacy);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("BuckyballTimer", $"Failed loading records from SQLite: {ex.Message}");
            return (db, repo, new List<DockingPersonalBest>(), migratedFromLegacy);
        }
    }

    private static List<DockingPersonalBest>? ReadFromDiskLocked(string path)
    {
        try
        {
            if (JournalEventHelpers.HasReparsePointInPath(path))
                return null;
            if (!File.Exists(path))
                return null;
            var fi = new FileInfo(path);
            if (fi.Length > MaxPersistedBytes)
            {
                AppDiagnosticsLogger.Warn("BuckyballTimer", $"Skipping oversized records file '{path}' ({fi.Length} bytes).");
                return null;
            }
            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<List<DockingPersonalBest>>(json, JsonOptions);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("BuckyballTimer", $"Failed reading '{path}': {ex.Message}");
            return null;
        }
    }

    private void WritePersonalBestsLocked(List<DockingPersonalBest> pbs)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        try
        {
            var repo = _repository;
            if (repo is null)
            {
                string targetPath;
                lock (_syncLock)
                    targetPath = _storagePath;
                string dbPath = CommanderHistoryDatabase.ResolveDatabasePath(targetPath, FileName);
                _historyDb = new CommanderHistoryDatabase(dbPath);
                _repository = new CommanderHistoryRepository(_historyDb);
                repo = _repository;
            }
            repo.ReplaceAllBuckyballPbs(pbs);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("BuckyballTimer", $"Failed saving records to SQLite: {ex.Message}");
        }
    }

    private void PublishChanged()
    {
        foreach (var handler in Delegate.EnumerateInvocationList(Changed))
        {
            try { handler(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("BuckyballTimer", $"Changed subscriber failed: {ex.Message}"); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        lock (_ioLock)
        {
            _historyDb?.Dispose();
            _historyDb = null;
            _repository = null;
        }
    }
}
