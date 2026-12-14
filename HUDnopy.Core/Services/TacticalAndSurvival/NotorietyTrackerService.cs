// -----------------------------------------------------------------------------
// Project:     HUDnopy â€” Elite Dangerous Telemetry HUD & Copilot
// File:        Services/TacticalAndSurvival/NotorietyTrackerService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Tracks Commander Notoriety cooldown (2 hours active in-game time
//              per point), syncing CommitCrime/Statistics and per-FID persistence.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Tracks Elite Dangerous Notoriety cooldown (2h active game time per point) per commander FID
/// and signals when bounties/fines can safely be cleared at Interstellar Factors.
/// </summary>
public sealed class NotorietyTrackerService : ICommanderScopedService, IDisposable
{
    public const double SecondsPerPoint = 7200.0;
    public const int MaxNotoriety = 10;
    public const string FileName = "notoriety-tracker.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Func<string>? _getLanguage;
    private readonly Lock _syncLock = new();
    private readonly Lock _ioLock = new();

    private string _storagePath;
    private int _notorietyLevel;
    private double _remainingDecaySeconds;
    private DateTimeOffset _lastTickUtc = DateTimeOffset.MinValue;
    private bool _lastGameActive;
    private int _disposed;

    /// <summary>Raised outside locks whenever notoriety level or decay state updates.</summary>
    public event Action? Changed;

    public NotorietyTrackerService(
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
        lock (_syncLock)
            currentPath = _storagePath;

        if (string.Equals(currentPath, targetPath, StringComparison.OrdinalIgnoreCase))
            return;

        string? jsonToAdopt = null;
        lock (_ioLock)
        {
            NotorietyStateRecord? loaded = File.Exists(targetPath) ? ReadFromDisk(targetPath) : null;
            lock (_syncLock)
            {
                _storagePath = targetPath;
                _lastTickUtc = DateTimeOffset.MinValue;
                _lastGameActive = false;

                if (loaded is not null)
                {
                    _notorietyLevel = Math.Clamp(loaded.NotorietyLevel, 0, MaxNotoriety);
                    _remainingDecaySeconds = _notorietyLevel > 0
                        ? Math.Clamp(loaded.RemainingDecaySeconds, 0.0, SecondsPerPoint)
                        : 0.0;
                }
                else if (isInitialAdoption && _notorietyLevel > 0)
                {
                    jsonToAdopt = JsonSerializer.Serialize(
                        new NotorietyStateRecord(_notorietyLevel, _remainingDecaySeconds, DateTimeOffset.UtcNow),
                        JsonOptions);
                }
                else if (!isInitialAdoption)
                {
                    _notorietyLevel = 0;
                    _remainingDecaySeconds = 0.0;
                }
            }

            if (jsonToAdopt is not null)
            {
                try { JournalEventHelpers.AtomicWriteUtf8File(targetPath, jsonToAdopt); }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("NotorietyTracker", $"Failed adopting state: {ex.Message}"); }
            }
        }

        Changed?.Invoke();
    }

    public NotorietySnapshot AdjustNotoriety(int delta)
    {
        int target;
        lock (_syncLock)
            target = Math.Clamp(_notorietyLevel + delta, 0, MaxNotoriety);
        return SetNotoriety(target);
    }

    public NotorietySnapshot SetNotoriety(int level)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return GetSnapshot();

        string json;
        string path;
        lock (_syncLock)
        {
            int clamped = Math.Clamp(level, 0, MaxNotoriety);
            if (clamped == 0)
            {
                _notorietyLevel = 0;
                _remainingDecaySeconds = 0;
            }
            else
            {
                if (_notorietyLevel == 0 || _remainingDecaySeconds <= 0)
                    _remainingDecaySeconds = SecondsPerPoint;
                _notorietyLevel = clamped;
            }
            json = JsonSerializer.Serialize(new NotorietyStateRecord(_notorietyLevel, _remainingDecaySeconds, DateTimeOffset.UtcNow), JsonOptions);
            path = _storagePath;
        }

        WriteToDisk(path, json);
        var snap = GetSnapshot();
        Changed?.Invoke();
        return snap;
    }

    public NotorietySnapshot ResetNotoriety() => SetNotoriety(0);

    internal NotorietySnapshot AdvanceActiveGameSeconds(double seconds, bool isGameActive)
    {
        if (!double.IsFinite(seconds) || seconds <= 0 || !isGameActive)
            return GetSnapshot(isGameActiveOverride: isGameActive);

        bool changed = false;
        string? jsonToWrite = null;
        string? pathToWrite = null;

        lock (_syncLock)
        {
            if (_notorietyLevel > 0)
            {
                double rem = _remainingDecaySeconds > 0 ? _remainingDecaySeconds : SecondsPerPoint;
                rem -= seconds;
                while (rem <= 0 && _notorietyLevel > 0)
                {
                    _notorietyLevel--;
                    rem = _notorietyLevel > 0 ? rem + SecondsPerPoint : 0.0;
                }
                _remainingDecaySeconds = _notorietyLevel > 0 ? Math.Clamp(rem, 0.0, SecondsPerPoint) : 0.0;
                changed = true;
                jsonToWrite = JsonSerializer.Serialize(new NotorietyStateRecord(_notorietyLevel, _remainingDecaySeconds, DateTimeOffset.UtcNow), JsonOptions);
                pathToWrite = _storagePath;
            }
        }

        if (changed && jsonToWrite is not null && pathToWrite is not null)
            WriteToDisk(pathToWrite, jsonToWrite);

        var snap = GetSnapshot(isGameActiveOverride: isGameActive);
        if (changed)
            Changed?.Invoke();
        return snap;
    }

    public NotorietySnapshot GetSnapshot(string? language = null, bool? isGameActiveOverride = null)
    {
        string lang = !string.IsNullOrWhiteSpace(language) ? language : (_getLanguage?.Invoke() ?? "en-GB");
        var ops = OperationsTranslations.ForLanguage(lang);

        int level;
        double curPointRem;
        lock (_syncLock)
        {
            level = _notorietyLevel;
            curPointRem = level > 0 ? (_remainingDecaySeconds > 0 ? _remainingDecaySeconds : SecondsPerPoint) : 0.0;
        }

        bool isTicking = isGameActiveOverride ?? (_fileWatcher.State.IsGameDetected && !_fileWatcher.IsReplayMode && level > 0);
        double totalRem = level > 0 ? curPointRem + Math.Max(0, level - 1) * SecondsPerPoint : 0.0;
        string curDisplay = FormatHms(curPointRem);
        string totalDisplay = FormatHms(totalRem);
        bool canIf = level == 0;

        string statusBadge;
        string summary;
        if (canIf)
        {
            statusBadge = ops.TryGetValue("notorietyCleanBadge", out var cBadge)
                ? cBadge
                : "Notoriety 0 â€” Interstellar Factors ready";
            summary = statusBadge;
        }
        else
        {
            string fmt = ops.TryGetValue("notorietyCooldownFmt", out var cFmt)
                ? cFmt
                : "Notoriety {0}/10 Â· Next point: {1} (Total {2})";
            summary = string.Format(CultureInfo.InvariantCulture, fmt, level, curDisplay, totalDisplay);
            statusBadge = isTicking ? $"â± {level}/10 Â· {curDisplay}" : $"â¸ {level}/10 Â· {curDisplay}";
        }

        return new NotorietySnapshot(
            level,
            MaxNotoriety,
            isTicking,
            Math.Round(curPointRem, 1),
            Math.Round(totalRem, 1),
            curDisplay,
            totalDisplay,
            canIf,
            statusBadge,
            summary);
    }

    private void OnShipStateUpdated(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0 || state is null)
            return;

        if (_fileWatcher.IsReplayMode)
            return;

        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool active = state.IsGameDetected;
        double elapsedToApply = 0;

        lock (_syncLock)
        {
            if (active && _lastGameActive && _lastTickUtc > DateTimeOffset.MinValue)
            {
                double dt = (now - _lastTickUtc).TotalSeconds;
                if (dt >= 0.5 && dt <= 60.0)
                    elapsedToApply = dt;
            }
            _lastGameActive = active;
            _lastTickUtc = now;
        }

        if (elapsedToApply > 0)
            AdvanceActiveGameSeconds(elapsedToApply, isGameActive: true);
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (Volatile.Read(ref _disposed) != 0 || ev.IsHistorical || ev.IsReplay || _fileWatcher.IsReplayMode)
            return;

        if (string.Equals(ev.EventType, "CommitCrime", StringComparison.OrdinalIgnoreCase))
        {
            string? crimeType = JsonElementExtensions.GetStr(ev.Data, "CrimeType");
            if (!string.IsNullOrWhiteSpace(crimeType) && crimeType.Contains("murder", StringComparison.OrdinalIgnoreCase))
                AdjustNotoriety(1);
            return;
        }

        if (string.Equals(ev.EventType, "Statistics", StringComparison.OrdinalIgnoreCase) &&
            ev.Data.TryGetProperty("Crime", out var crimeObj) &&
            crimeObj.ValueKind == JsonValueKind.Object &&
            crimeObj.TryGetProperty("Notoriety", out var notProp) &&
            notProp.ValueKind == JsonValueKind.Number &&
            notProp.TryGetInt32(out int statNotoriety))
        {
            SetNotoriety(statNotoriety);
        }
    }

    private static string FormatHms(double totalSeconds)
    {
        if (!double.IsFinite(totalSeconds) || totalSeconds <= 0)
            return "00:00:00";
        var ts = TimeSpan.FromSeconds(Math.Ceiling(totalSeconds));
        int totalHours = (int)ts.TotalHours;
        return $"{totalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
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
            _notorietyLevel = Math.Clamp(loaded.NotorietyLevel, 0, MaxNotoriety);
            _remainingDecaySeconds = _notorietyLevel > 0
                ? Math.Clamp(loaded.RemainingDecaySeconds, 0.0, SecondsPerPoint)
                : 0.0;
        }
    }

    private NotorietyStateRecord? ReadFromDisk(string path)
    {
        lock (_ioLock)
        {
            try
            {
                if (!File.Exists(path))
                    return null;
                string json = File.ReadAllText(path);
                return JsonSerializer.Deserialize<NotorietyStateRecord>(json, JsonOptions);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("NotorietyTracker", $"Failed reading '{path}': {ex.Message}");
                return null;
            }
        }
    }

    private void WriteToDisk(string path, string json)
    {
        lock (_ioLock)
        {
            try { JournalEventHelpers.AtomicWriteUtf8File(path, json); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("NotorietyTracker", $"Failed saving '{path}': {ex.Message}"); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
    }
}
