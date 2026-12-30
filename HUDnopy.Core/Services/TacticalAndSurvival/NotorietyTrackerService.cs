// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/TacticalAndSurvival/NotorietyTrackerService.cs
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
    private const long MaxFileBytes = 2L * 1024 * 1024;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly TimeSpan PersistInterval = TimeSpan.FromSeconds(30);
    private const int IdleTickIntervalMs = 15_000;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Func<string>? _getLanguage;
    private readonly Lock _syncLock = new();
    private readonly Lock _ioLock = new();
    private readonly Timer _idleTimer;

    private sealed record CachedNotorietySnapshot(
        int Level,
        long CurTenths,
        long CurDisplaySec,
        bool IsTicking,
        string Lang,
        NotorietySnapshot Snapshot);

    private string _storagePath;
    private int _notorietyLevel;
    private CachedNotorietySnapshot? _cachedSnapshot;
    private double _remainingDecaySeconds;
    private DateTimeOffset _lastTickUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastPersistUtc = DateTimeOffset.MinValue;
    private int _lastPublishedLevel = -1;
    private long _lastPublishedDisplaySec = -1;
    private bool _dirty;
    private long _saveVersion;
    private bool _lastGameActive;
    private bool _timerDisposed;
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
        _idleTimer = new Timer(_ => AppDiagnosticsLogger.RunSafeTimerCallback("NotorietyTracker", "OnIdleTick", OnIdleTick), null, Timeout.Infinite, Timeout.Infinite);

        LoadFromDisk();
        UpdateIdleTimer();
        _fileWatcher.StateUpdated += OnShipStateUpdated;
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
    }

    public void SwitchCommanderDirectory(string? commanderDirectory, bool isInitialAdoption = false)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(commanderDirectory))
            return;

        string targetPath = Path.Combine(Path.GetFullPath(commanderDirectory.Trim()), FileName);
        lock (_syncLock)
        {
            if (string.Equals(_storagePath, targetPath, PathComparison))
                return;
        }

        PersistIfDirty();

        lock (_ioLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            bool exists = File.Exists(targetPath);
            NotorietyStateRecord? loaded = exists ? ReadFromDiskLocked(targetPath) : null;
            string? jsonToAdopt = null;

            lock (_syncLock)
            {
                if (string.Equals(_storagePath, targetPath, PathComparison))
                    return;

                _storagePath = targetPath;
                _lastTickUtc = DateTimeOffset.MinValue;
                _lastGameActive = false;
                _dirty = false;
                _saveVersion++;

                if (loaded is not null)
                {
                    _notorietyLevel = Math.Clamp(loaded.NotorietyLevel, 0, MaxNotoriety);
                    double rem = double.IsFinite(loaded.RemainingDecaySeconds) ? loaded.RemainingDecaySeconds : SecondsPerPoint;
                    _remainingDecaySeconds = _notorietyLevel > 0 ? Math.Clamp(rem, 0.0, SecondsPerPoint) : 0.0;
                }
                else if (isInitialAdoption && !exists)
                {
                    if (_notorietyLevel > 0)
                    {
                        jsonToAdopt = JsonSerializer.Serialize(
                            new NotorietyStateRecord(_notorietyLevel, _remainingDecaySeconds, DateTimeOffset.UtcNow),
                            JsonOptions);
                    }
                }
                else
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

        UpdateIdleTimer();
        PublishChanged();
    }

    public NotorietySnapshot AdjustNotoriety(int delta)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return GetSnapshot();

        lock (_ioLock)
        {
            string path;
            string json;
            lock (_syncLock)
            {
                int target = (int)Math.Clamp((long)_notorietyLevel + delta, 0L, MaxNotoriety);
                ApplyLevelLocked(target);
                path = _storagePath;
                json = SerializeAndMarkCleanLocked();
            }
            WriteToDiskLocked(path, json);
        }

        UpdateIdleTimer();
        var snap = GetSnapshot();
        PublishChanged();
        return snap;
    }

    public NotorietySnapshot SetNotoriety(int level)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return GetSnapshot();

        lock (_ioLock)
        {
            string path;
            string json;
            lock (_syncLock)
            {
                ApplyLevelLocked(level);
                path = _storagePath;
                json = SerializeAndMarkCleanLocked();
            }
            WriteToDiskLocked(path, json);
        }

        UpdateIdleTimer();
        var snap = GetSnapshot();
        PublishChanged();
        return snap;
    }

    private void ApplyLevelLocked(int level)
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
            if (_notorietyLevel == 0)
            {
                _lastTickUtc = DateTimeOffset.UtcNow;
                _lastGameActive = _fileWatcher.State.IsGameDetected && !_fileWatcher.IsReplayMode;
            }
            _notorietyLevel = clamped;
        }
        _dirty = true;
        _saveVersion++;
    }

    private string SerializeAndMarkCleanLocked()
    {
        var now = DateTimeOffset.UtcNow;
        _lastPersistUtc = now;
        _dirty = false;
        return JsonSerializer.Serialize(new NotorietyStateRecord(_notorietyLevel, _remainingDecaySeconds, now), JsonOptions);
    }

    public NotorietySnapshot ResetNotoriety() => SetNotoriety(0);

    internal NotorietySnapshot AdvanceActiveGameSeconds(double seconds, bool isGameActive)
    {
        if (!double.IsFinite(seconds) || seconds <= 0 || !isGameActive)
            return GetSnapshot(isGameActiveOverride: isGameActive);

        bool levelChanged = false;
        bool shouldPersist = false;
        bool shouldNotify = false;
        DateTimeOffset now = DateTimeOffset.UtcNow;

        lock (_syncLock)
        {
            if (_notorietyLevel > 0)
            {
                int prevLevel = _notorietyLevel;
                double rem = _remainingDecaySeconds > 0 ? _remainingDecaySeconds : SecondsPerPoint;
                rem -= seconds;
                while (rem <= 0 && _notorietyLevel > 0)
                {
                    _notorietyLevel--;
                    rem = _notorietyLevel > 0 ? rem + SecondsPerPoint : 0.0;
                }
                _remainingDecaySeconds = _notorietyLevel > 0 ? Math.Clamp(rem, 0.0, SecondsPerPoint) : 0.0;
                _dirty = true;
                _saveVersion++;

                levelChanged = _notorietyLevel != prevLevel;
                shouldPersist = levelChanged || (now - _lastPersistUtc) >= PersistInterval;

                long dispSec = _notorietyLevel > 0 ? (long)Math.Ceiling(_remainingDecaySeconds) : 0;
                if (levelChanged || _notorietyLevel != _lastPublishedLevel || dispSec != _lastPublishedDisplaySec)
                {
                    _lastPublishedLevel = _notorietyLevel;
                    _lastPublishedDisplaySec = dispSec;
                    shouldNotify = true;
                }
            }
        }

        if (shouldPersist)
            PersistIfDirty();
        if (levelChanged)
            UpdateIdleTimer();

        var snap = GetSnapshot(isGameActiveOverride: isGameActive);
        if (shouldNotify)
            PublishChanged();
        return snap;
    }

    public NotorietySnapshot GetSnapshot(string? language = null, bool? isGameActiveOverride = null)
    {
        string lang = !string.IsNullOrWhiteSpace(language) ? language : (_getLanguage?.Invoke() ?? "en-GB");
        if (Volatile.Read(ref _notorietyLevel) == 0)
        {
            bool tickingZero = isGameActiveOverride ?? false;
            var zeroCached = Volatile.Read(ref _cachedSnapshot);
            if (zeroCached is not null &&
                zeroCached.Level == 0 &&
                zeroCached.CurTenths == 0L &&
                zeroCached.CurDisplaySec == 0L &&
                zeroCached.IsTicking == tickingZero &&
                string.Equals(zeroCached.Lang, lang, StringComparison.Ordinal))
            {
                return zeroCached.Snapshot;
            }
        }

        int level;
        double curPointRem;
        lock (_syncLock)
        {
            level = _notorietyLevel;
            curPointRem = level > 0 ? (_remainingDecaySeconds > 0 ? _remainingDecaySeconds : SecondsPerPoint) : 0.0;
        }

        bool isTicking = isGameActiveOverride ?? (_fileWatcher.State.IsGameDetected && !_fileWatcher.IsReplayMode && level > 0);
        long curTenths = level > 0 ? (long)Math.Round(curPointRem * 10.0, MidpointRounding.AwayFromZero) : 0L;
        long curDisplaySec = level > 0 ? (long)Math.Ceiling(curPointRem) : 0L;
        var cached = Volatile.Read(ref _cachedSnapshot);
        if (cached is not null &&
            cached.Level == level &&
            cached.CurTenths == curTenths &&
            cached.CurDisplaySec == curDisplaySec &&
            cached.IsTicking == isTicking &&
            string.Equals(cached.Lang, lang, StringComparison.Ordinal))
        {
            return cached.Snapshot;
        }

        var ops = OperationsTranslations.ForLanguage(lang);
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
                : "Notoriety 0 — Interstellar Factors ready";
            summary = statusBadge;
        }
        else
        {
            string fmt = ops.TryGetValue("notorietyCooldownFmt", out var cFmt)
                ? cFmt
                : "Notoriety {0}/10 · Next point: {1} (Total {2})";
            summary = string.Format(CultureInfo.InvariantCulture, fmt, level, curDisplay, totalDisplay);
            statusBadge = isTicking ? $"⏱ {level}/10 · {curDisplay}" : $"⏸ {level}/10 · {curDisplay}";
        }

        var snap = new NotorietySnapshot(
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
        Volatile.Write(ref _cachedSnapshot, new CachedNotorietySnapshot(level, curTenths, curDisplaySec, isTicking, lang, snap));
        return snap;
    }

    private void OnShipStateUpdated(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0 || state is null)
            return;

        if (Volatile.Read(ref _notorietyLevel) <= 0)
            return;

        if (_fileWatcher.IsReplayMode)
        {
            lock (_syncLock)
            {
                _lastGameActive = false;
                _lastTickUtc = DateTimeOffset.MinValue;
            }
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool active = state.IsGameDetected;
        double elapsedToApply = 0;

        lock (_syncLock)
        {
            bool preserveAnchor = false;
            if (active && _lastGameActive && _lastTickUtc > DateTimeOffset.MinValue)
            {
                double dt = (now - _lastTickUtc).TotalSeconds;
                if (dt >= 0.0 && dt < 0.5)
                    preserveAnchor = true;
                else if (dt >= 0.5 && dt <= 60.0)
                    elapsedToApply = dt;
            }
            _lastGameActive = active;
            if (!preserveAnchor)
                _lastTickUtc = now;
        }

        if (elapsedToApply > 0)
            AdvanceActiveGameSeconds(elapsedToApply, isGameActive: true);
    }

    private void OnIdleTick()
    {
        if (Volatile.Read(ref _disposed) != 0 || _fileWatcher.IsReplayMode)
            return;

        bool active = _fileWatcher.State.IsGameDetected;
        if (!active)
        {
            lock (_syncLock)
            {
                _lastGameActive = false;
                _lastTickUtc = DateTimeOffset.MinValue;
            }
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        double elapsed = 0;
        lock (_syncLock)
        {
            if (_notorietyLevel <= 0)
                return;
            if (_lastGameActive && _lastTickUtc > DateTimeOffset.MinValue)
            {
                double dt = (now - _lastTickUtc).TotalSeconds;
                if (dt >= 1.0 && dt <= 120.0)
                    elapsed = dt;
            }
            _lastGameActive = true;
            _lastTickUtc = now;
        }

        if (elapsed > 0)
            AdvanceActiveGameSeconds(elapsed, isGameActive: true);
    }

    private void UpdateIdleTimer()
    {
        lock (_syncLock)
        {
            if (_timerDisposed || Volatile.Read(ref _disposed) != 0)
                return;
            try
            {
                if (_notorietyLevel > 0)
                    _idleTimer.Change(IdleTickIntervalMs, IdleTickIntervalMs);
                else
                    _idleTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }
            catch (ObjectDisposedException) { }
        }
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (Volatile.Read(ref _disposed) != 0 || ev.IsReplay || _fileWatcher.IsReplayMode)
            return;

        if (!ev.IsHistorical && string.Equals(ev.EventType, "CommitCrime", StringComparison.OrdinalIgnoreCase))
        {
            string? crimeType = JsonElementExtensions.GetStr(ev.Data, "CrimeType");
            if (!string.IsNullOrWhiteSpace(crimeType) && crimeType.Contains("murder", StringComparison.OrdinalIgnoreCase))
                AdjustNotoriety(1);
            return;
        }

        if (string.Equals(ev.EventType, "Statistics", StringComparison.OrdinalIgnoreCase) &&
            ev.Data.ValueKind == JsonValueKind.Object &&
            ev.Data.TryGetProperty("Crime", out var crimeObj) &&
            crimeObj.ValueKind == JsonValueKind.Object &&
            crimeObj.TryGetProperty("Notoriety", out var notProp) &&
            notProp.ValueKind == JsonValueKind.Number &&
            notProp.TryGetInt32(out int statNotoriety))
        {
            if (!ev.IsHistorical)
            {
                SetNotoriety(statNotoriety);
            }
            else
            {
                int clamped = Math.Clamp(statNotoriety, 0, MaxNotoriety);
                bool raised = false;
                lock (_syncLock)
                {
                    if (clamped > _notorietyLevel)
                    {
                        ApplyLevelLocked(clamped);
                        raised = true;
                    }
                }
                if (raised)
                {
                    UpdateIdleTimer();
                    PublishChanged();
                }
            }
        }
    }

    private static string FormatHms(double totalSeconds)
    {
        if (!double.IsFinite(totalSeconds) || totalSeconds <= 0)
            return "00:00:00";
        var ts = TimeSpan.FromSeconds(Math.Clamp(Math.Ceiling(totalSeconds), 0, 99 * 3600));
        int totalHours = (int)ts.TotalHours;
        return string.Create(CultureInfo.InvariantCulture, $"{totalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}");
    }

    private void LoadFromDisk()
    {
        lock (_ioLock)
        {
            string path;
            lock (_syncLock)
                path = _storagePath;
            var loaded = ReadFromDiskLocked(path);
            if (loaded is null)
                return;
            lock (_syncLock)
            {
                _notorietyLevel = Math.Clamp(loaded.NotorietyLevel, 0, MaxNotoriety);
                double rem = double.IsFinite(loaded.RemainingDecaySeconds) ? loaded.RemainingDecaySeconds : SecondsPerPoint;
                _remainingDecaySeconds = _notorietyLevel > 0 ? Math.Clamp(rem, 0.0, SecondsPerPoint) : 0.0;
            }
        }
    }

    private void PersistIfDirty()
    {
        lock (_ioLock)
        {
            string path;
            string json;
            long version;
            lock (_syncLock)
            {
                if (!_dirty)
                    return;
                path = _storagePath;
                version = _saveVersion;
                json = JsonSerializer.Serialize(new NotorietyStateRecord(_notorietyLevel, _remainingDecaySeconds, DateTimeOffset.UtcNow), JsonOptions);
            }
            if (WriteToDiskLocked(path, json))
            {
                lock (_syncLock)
                {
                    if (_saveVersion == version && string.Equals(_storagePath, path, PathComparison))
                    {
                        _dirty = false;
                        _lastPersistUtc = DateTimeOffset.UtcNow;
                    }
                }
            }
        }
    }

    private static NotorietyStateRecord? ReadFromDiskLocked(string path)
    {
        try
        {
            if (!File.Exists(path) || JournalEventHelpers.HasReparsePointInPath(path))
                return null;
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > MaxFileBytes)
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

    private static bool WriteToDiskLocked(string path, string json)
    {
        try
        {
            JournalEventHelpers.AtomicWriteUtf8File(path, json);
            return true;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("NotorietyTracker", $"Failed saving '{path}': {ex.Message}");
            return false;
        }
    }

    private void PublishChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(Changed))
        {
            try { handler(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("NotorietyTracker", $"Changed subscriber failed: {ex.Message}"); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        lock (_syncLock)
        {
            _timerDisposed = true;
            try { _idleTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        }
        PersistIfDirty();
        lock (_syncLock)
        {
            try { _idleTimer.Dispose(); } catch { }
        }
    }
}
