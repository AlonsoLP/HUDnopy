// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/Exploration/BuckyballTimerService.cs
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

namespace HUDnopy.Services;

/// <summary>
/// Measures Buckyball speedrun jump splits and station docking times per ship/station type,
/// persisting personal best records per commander FID and exporting CWE-1236-safe CSV files.
/// </summary>
public sealed class BuckyballTimerService : ICommanderScopedService, IDisposable
{
    public const string FileName = "buckyball-records.json";
    public const int MaxSplitsPerRun = 200;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Func<string>? _getLanguage;
    private readonly Lock _syncLock = new();
    private readonly Lock _ioLock = new();

    private readonly List<BuckyballJumpSplit> _splits = new();
    private readonly List<DockingPersonalBest> _personalBests = new();

    private string _storagePath;
    private bool _runActive;
    private DateTimeOffset? _runStartedUtc;
    private DateTimeOffset? _lastJumpUtc;
    private DateTimeOffset? _lastRecordedTimestampUtc;

    private bool _dockingTimerActive;
    private DateTimeOffset? _dockingStartedUtc;
    private string _activeStationTarget = "";
    private string _activeStationType = "";
    private double? _lastDockingSeconds;
    private bool _lastDockingWasNewPb;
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

        if (string.Equals(currentPath, targetPath, StringComparison.OrdinalIgnoreCase))
            return;

        string? jsonToAdopt = null;
        lock (_ioLock)
        {
            List<DockingPersonalBest>? loaded = File.Exists(targetPath) ? ReadFromDisk(targetPath) : null;
            lock (_syncLock)
            {
                _storagePath = targetPath;
                if (loaded is not null)
                {
                    _personalBests.Clear();
                    _personalBests.AddRange(loaded);
                }
                else if (isInitialAdoption && _personalBests.Count > 0)
                {
                    jsonToAdopt = JsonSerializer.Serialize(_personalBests, JsonOptions);
                }
                else if (!isInitialAdoption)
                {
                    _personalBests.Clear();
                }

                ResetRunStateLocked();
            }

            if (jsonToAdopt is not null)
            {
                try { JournalEventHelpers.AtomicWriteUtf8File(targetPath, jsonToAdopt); }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("BuckyballTimer", $"Failed adopting records: {ex.Message}"); }
            }
        }

        Changed?.Invoke();
    }

    /// <summary>Manually starts a Buckyball split timer run immediately.</summary>
    public BuckyballTimerSnapshot StartManualRun(DateTimeOffset? nowOverride = null)
    {
        DateTimeOffset now = nowOverride ?? DateTimeOffset.UtcNow;
        lock (_syncLock)
        {
            _splits.Clear();
            _runActive = true;
            _runStartedUtc = now;
            _lastJumpUtc = now;
            _lastRecordedTimestampUtc = now;
            _dockingTimerActive = false;
            _dockingStartedUtc = null;
            _lastDockingSeconds = null;
            _lastDockingWasNewPb = false;
        }

        var snap = GetSnapshot(nowOverride: now);
        Changed?.Invoke();
        return snap;
    }

    /// <summary>Resets active splits and docking timer while keeping saved docking personal bests.</summary>
    public BuckyballTimerSnapshot ResetRun()
    {
        lock (_syncLock)
            ResetRunStateLocked();

        var snap = GetSnapshot();
        Changed?.Invoke();
        return snap;
    }

    /// <summary>Returns a thread-safe snapshot of current Buckyball splits and docking personal bests.</summary>
    public BuckyballTimerSnapshot GetSnapshot(
        bool hideSensitiveLocation = false,
        string? language = null,
        DateTimeOffset? nowOverride = null)
    {
        string lang = !string.IsNullOrWhiteSpace(language) ? language : (_getLanguage?.Invoke() ?? "en-GB");
        var flight = FlightTranslations.ForLanguage(lang);
        ShipState state = _fileWatcher.State;
        DateTimeOffset now = nowOverride ?? DateTimeOffset.UtcNow;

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
            runActive = _runActive;
            dockingActive = _dockingTimerActive;
            lastDocking = _lastDockingSeconds;
            lastPb = _lastDockingWasNewPb;
            stationTarget = _activeStationTarget;
            splitsCopy = _splits.ToList();
            pbsCopy = _personalBests
                .OrderBy(static p => p.BestDockingSeconds)
                .ToList();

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

        if (hideSensitiveLocation)
        {
            stationTarget = string.IsNullOrWhiteSpace(stationTarget) ? "—" : StreamerPrivacyService.RedactedTag;
            splitsCopy = splitsCopy.Select(s => s with { SystemName = StreamerPrivacyService.RedactedTag }).ToList();
            pbsCopy = pbsCopy.Select(p => p with
            {
                BestStationName = StreamerPrivacyService.RedactedTag,
                BestSystemName = StreamerPrivacyService.RedactedTag
            }).ToList();
        }

        string shipType = string.IsNullOrWhiteSpace(state.ShipType) ? "—" : state.ShipType.Trim();
        string elapsedDisplay = TimeSpan.FromSeconds(Math.Max(0.0, elapsedRun)).ToString(@"hh\:mm\:ss\.f", CultureInfo.InvariantCulture);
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

        return new BuckyballTimerSnapshot(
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
    }

    /// <summary>Exports current Buckyball splits and docking personal bests to RFC4180 CSV with CWE-1236 formula neutralization.</summary>
    public string ExportSplitsCsv(bool hideSensitiveLocation = false)
    {
        var snap = GetSnapshot(hideSensitiveLocation: hideSensitiveLocation);
        var sb = new StringBuilder();
        sb.AppendLine("RecordType,IndexOrShip,SystemOrStationType,StarClassOrStation,SplitOrBestSeconds,ElapsedOrSystem,TimestampUtc");

        foreach (var sp in snap.CurrentSplits)
        {
            sb.Append(CsvCell("Split")).Append(',')
              .Append(CsvCell(sp.JumpIndex.ToString(CultureInfo.InvariantCulture))).Append(',')
              .Append(CsvCell(sp.SystemName)).Append(',')
              .Append(CsvCell(sp.StarClass)).Append(',')
              .Append(CsvCell(sp.SplitSeconds.ToString("0.0", CultureInfo.InvariantCulture))).Append(',')
              .Append(CsvCell(sp.ElapsedSeconds.ToString("0.0", CultureInfo.InvariantCulture))).Append(',')
              .Append(CsvCell(sp.TimestampUtc.ToString("O", CultureInfo.InvariantCulture)))
              .AppendLine();
        }

        foreach (var pb in snap.PersonalBests)
        {
            sb.Append(CsvCell("DockingPB")).Append(',')
              .Append(CsvCell(pb.ShipType)).Append(',')
              .Append(CsvCell(pb.StationType)).Append(',')
              .Append(CsvCell(pb.BestStationName)).Append(',')
              .Append(CsvCell(pb.BestDockingSeconds.ToString("0.0", CultureInfo.InvariantCulture))).Append(',')
              .Append(CsvCell(pb.BestSystemName)).Append(',')
              .Append(CsvCell(pb.AchievedUtc.ToString("O", CultureInfo.InvariantCulture)))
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
        string? pathToWrite = null;
        string? jsonToWrite = null;

        switch (ev.EventType)
        {
            case "Undocked":
            {
                lock (_syncLock)
                {
                    _splits.Clear();
                    _runActive = true;
                    _runStartedUtc = ev.Timestamp;
                    _lastJumpUtc = ev.Timestamp;
                    _lastRecordedTimestampUtc = ev.Timestamp;
                    _dockingTimerActive = false;
                    _dockingStartedUtc = null;
                    _activeStationTarget = "";
                    _activeStationType = "";
                    _lastDockingWasNewPb = false;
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
                        _runActive = true;
                        _runStartedUtc = ev.Timestamp;
                        _lastJumpUtc = ev.Timestamp;
                    }

                    double splitSec = Math.Round(Math.Max(0.0, (ev.Timestamp - (_lastJumpUtc ?? _runStartedUtc.Value)).TotalSeconds), 1);
                    double elapsedSec = Math.Round(Math.Max(0.0, (ev.Timestamp - _runStartedUtc.Value).TotalSeconds), 1);

                    _splits.Add(new BuckyballJumpSplit(
                        JumpIndex: _splits.Count + 1,
                        TimestampUtc: ev.Timestamp,
                        SystemName: sys,
                        StarClass: starClass,
                        SplitSeconds: splitSec,
                        ElapsedSeconds: elapsedSec));

                    if (_splits.Count > MaxSplitsPerRun)
                        _splits.RemoveRange(0, _splits.Count - MaxSplitsPerRun);

                    _lastJumpUtc = ev.Timestamp;
                    _lastRecordedTimestampUtc = ev.Timestamp;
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
                    if (_runActive)
                        _lastRecordedTimestampUtc = ev.Timestamp;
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
                        updated = true;
                    }
                }
                break;
            }
            case "Docked":
            {
                string stationName = JsonElementExtensions.GetStr(ev.Data, "StationName") ?? _activeStationTarget;
                string stationType = JsonElementExtensions.GetStr(ev.Data, "StationType") ?? "";
                string sysName = JsonElementExtensions.GetStr(ev.Data, "StarSystem") ?? state.CurrentSystem;
                string shipType = string.IsNullOrWhiteSpace(state.ShipType) ? "Unknown Ship" : state.ShipType.Trim();

                lock (_syncLock)
                {
                    if (string.IsNullOrWhiteSpace(stationType))
                        stationType = string.IsNullOrWhiteSpace(_activeStationType) ? "Starport" : _activeStationType;

                    if (_dockingTimerActive && _dockingStartedUtc.HasValue)
                    {
                        double dockSeconds = Math.Round(Math.Max(0.1, (ev.Timestamp - _dockingStartedUtc.Value).TotalSeconds), 1);
                        _lastDockingSeconds = dockSeconds;

                        int existingIdx = _personalBests.FindIndex(p =>
                            string.Equals(p.ShipType, shipType, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(p.StationType, stationType, StringComparison.OrdinalIgnoreCase));

                        if (existingIdx < 0)
                        {
                            _personalBests.Add(new DockingPersonalBest(
                                shipType, stationType, stationName, sysName, dockSeconds, ev.Timestamp));
                            _lastDockingWasNewPb = true;
                            pathToWrite = _storagePath;
                            jsonToWrite = JsonSerializer.Serialize(_personalBests, JsonOptions);
                        }
                        else if (dockSeconds < _personalBests[existingIdx].BestDockingSeconds)
                        {
                            _personalBests[existingIdx] = new DockingPersonalBest(
                                shipType, stationType, stationName, sysName, dockSeconds, ev.Timestamp);
                            _lastDockingWasNewPb = true;
                            pathToWrite = _storagePath;
                            jsonToWrite = JsonSerializer.Serialize(_personalBests, JsonOptions);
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
                    if (_runActive)
                        _lastRecordedTimestampUtc = ev.Timestamp;
                    _runActive = false;
                    updated = true;
                }
                break;
            }
        }

        if (pathToWrite is not null && jsonToWrite is not null)
            WriteToDisk(pathToWrite, jsonToWrite);

        if (updated)
            Changed?.Invoke();
    }

    private void ResetRunStateLocked()
    {
        _splits.Clear();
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
    }

    private static string CsvCell(string? value)
    {
        string text = value ?? "";
        if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            text = "'" + text;
        if (text.IndexOfAny([',', '"', '\r', '\n']) >= 0)
            return $"\"{text.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        return text;
    }

    private void LoadFromDisk()
    {
        string path;
        lock (_syncLock)
            path = _storagePath;
        var loaded = ReadFromDisk(path);
        if (loaded is null)
            return;
        lock (_syncLock)
        {
            _personalBests.Clear();
            _personalBests.AddRange(loaded);
        }
    }

    private List<DockingPersonalBest>? ReadFromDisk(string path)
    {
        lock (_ioLock)
        {
            try
            {
                if (!File.Exists(path))
                    return null;
                string json = File.ReadAllText(path);
                return JsonSerializer.Deserialize<List<DockingPersonalBest>>(json, JsonOptions);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("BuckyballTimer", $"Failed reading '{path}': {ex.Message}");
                return null;
            }
        }
    }

    private void WriteToDisk(string path, string json)
    {
        lock (_ioLock)
        {
            try
            {
                JournalEventHelpers.AtomicWriteUtf8File(path, json);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("BuckyballTimer", $"Failed saving '{path}': {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
    }
}
