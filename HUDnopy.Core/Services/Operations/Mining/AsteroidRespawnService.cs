// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Operations/Mining/AsteroidRespawnService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Tracks mapped laser-mining (2h) and core-mining (6d) asteroid
//              respawn timers per ring/hotspot, persisted per commander FID.
// -----------------------------------------------------------------------------

using System;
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
/// Tracks mapped asteroid ring respawn timers (2 hours for laser mining, 6 days for core mining),
/// auto-capturing mining drops from live Journal events and supporting manual bookmarking.
/// </summary>
public sealed class AsteroidRespawnService : ICommanderScopedService, IDisposable
{
    public static readonly TimeSpan LaserCooldown = TimeSpan.FromHours(2);
    public static readonly TimeSpan CoreCooldown = TimeSpan.FromDays(6);
    public const int MaxEntries = 200;
    public const string FileName = "asteroid-respawns.json";
    private const long MaxFileBytes = 2L * 1024 * 1024;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly Func<ShipState> _getState;
    private readonly GameEventHub? _gameEvents;
    private readonly Func<string>? _getLanguage;
    private readonly Lock _syncLock = new();
    private readonly Lock _ioLock = new();
    private readonly List<AsteroidRespawnEntry> _entries = new();
    private readonly Dictionary<string, int> _currentDropMineralCounts = new(StringComparer.OrdinalIgnoreCase);

    private string _storagePath;
    private int _currentDropRefinedCount;
    private bool _currentDropHadCoreCrack;
    private long _saveVersion;
    private string _lastKnownRingOrBody = "";
    private int _disposed;

    /// <summary>Raised outside locks whenever tracked respawn entries change or finish switching CMDR directory.</summary>
    public event Action? Changed;

    public AsteroidRespawnService(
        string? storageDirectory,
        Func<ShipState> getState,
        GameEventHub? gameEvents = null,
        Func<string>? getLanguage = null)
    {
        _getState = getState ?? throw new ArgumentNullException(nameof(getState));
        _gameEvents = gameEvents;
        _getLanguage = getLanguage;
        _storagePath = string.IsNullOrWhiteSpace(storageDirectory)
            ? HttpClientHeaderDefaults.GetRoamingDataPath(FileName)
            : Path.Combine(Path.GetFullPath(storageDirectory.Trim()), FileName);

        LoadFromDisk();
        if (_gameEvents is not null)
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

        if (string.Equals(currentPath, targetPath, PathComparison))
            return;

        string? jsonToAdopt = null;
        lock (_ioLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            bool exists = File.Exists(targetPath);
            List<AsteroidRespawnEntry>? loaded = exists ? ReadFromDiskLocked(targetPath) : null;
            lock (_syncLock)
            {
                if (string.Equals(_storagePath, targetPath, PathComparison))
                    return;

                _storagePath = targetPath;
                _currentDropRefinedCount = 0;
                _currentDropHadCoreCrack = false;
                _currentDropMineralCounts.Clear();
                _lastKnownRingOrBody = "";
                _saveVersion++;

                if (loaded is not null)
                {
                    _entries.Clear();
                    AddSanitizedEntriesLocked(loaded);
                }
                else if (isInitialAdoption && !exists)
                {
                    if (_entries.Count > 0)
                        jsonToAdopt = JsonSerializer.Serialize(_entries, JsonOptions);
                }
                else
                {
                    _entries.Clear();
                }
            }

            if (jsonToAdopt is not null)
            {
                try { JournalEventHelpers.AtomicWriteUtf8File(targetPath, jsonToAdopt); }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("AsteroidRespawn", $"Failed adopting respawn file: {ex.Message}"); }
            }
        }

        PublishChanged();
    }

    public AsteroidRespawnEntry MarkRingMined(
        string mode,
        string? ringOrBody = null,
        string? hotspotMineral = null,
        string? notes = null,
        DateTimeOffset? utcNowOverride = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(AsteroidRespawnService));

        var state = _getState();
        var now = (utcNowOverride ?? DateTimeOffset.UtcNow).ToUniversalTime();
        string normalizedMode = NormalizeMode(mode);
        TimeSpan cooldown = normalizedMode == "core" ? CoreCooldown : LaserCooldown;

        string system = string.IsNullOrWhiteSpace(state.CurrentSystem) ? "Unknown System" : state.CurrentSystem.Trim();
        string mineral = !string.IsNullOrWhiteSpace(hotspotMineral)
            ? hotspotMineral.Trim()
            : (normalizedMode == "core" ? "Core" : "Laser");
        string cleanNotes = notes?.Trim() ?? "";

        AsteroidRespawnEntry result;
        string jsonToWrite;
        string pathToWrite;
        long version;

        lock (_syncLock)
        {
            string ring = !string.IsNullOrWhiteSpace(ringOrBody)
                ? ringOrBody.Trim()
                : (!string.IsNullOrWhiteSpace(_lastKnownRingOrBody)
                    ? _lastKnownRingOrBody.Trim()
                    : (!string.IsNullOrWhiteSpace(state.BodyName) ? state.BodyName.Trim() : system));

            int existingIdx = _entries.FindIndex(e =>
                string.Equals(e.SystemName, system, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.RingOrBodyName, ring, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.HotspotMineral, mineral, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.Mode, normalizedMode, StringComparison.OrdinalIgnoreCase) &&
                Math.Abs((now - e.MinedAtUtc).TotalMinutes) <= 30.0);

            if (existingIdx >= 0)
            {
                var existing = _entries[existingIdx];
                result = existing with
                {
                    MinedAtUtc = now,
                    ReadyAtUtc = SafeAddCooldown(now, cooldown),
                    Notes = string.IsNullOrWhiteSpace(cleanNotes) ? existing.Notes : cleanNotes
                };
                _entries[existingIdx] = result;
            }
            else
            {
                result = new AsteroidRespawnEntry(
                    Guid.NewGuid().ToString("N")[..12],
                    system,
                    ring,
                    mineral,
                    normalizedMode,
                    now,
                    SafeAddCooldown(now, cooldown),
                    cleanNotes);
                _entries.Insert(0, result);
                if (_entries.Count > MaxEntries)
                    _entries.RemoveRange(MaxEntries, _entries.Count - MaxEntries);
            }

            version = ++_saveVersion;
            jsonToWrite = JsonSerializer.Serialize(_entries, JsonOptions);
            pathToWrite = _storagePath;
        }

        WriteToDisk(pathToWrite, version, jsonToWrite);
        PublishChanged();
        return result;
    }

    public bool RemoveEntry(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || Volatile.Read(ref _disposed) != 0)
            return false;

        string trimmed = id.Trim();
        bool removed = false;
        string? jsonToWrite = null;
        string? pathToWrite = null;
        long version = 0;

        lock (_syncLock)
        {
            int count = _entries.RemoveAll(e => string.Equals(e.Id, trimmed, StringComparison.OrdinalIgnoreCase));
            if (count > 0)
            {
                removed = true;
                version = ++_saveVersion;
                jsonToWrite = JsonSerializer.Serialize(_entries, JsonOptions);
                pathToWrite = _storagePath;
            }
        }

        if (removed && jsonToWrite is not null && pathToWrite is not null)
        {
            WriteToDisk(pathToWrite, version, jsonToWrite);
            PublishChanged();
        }
        return removed;
    }

    public int ClearReady(DateTimeOffset? utcNowOverride = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return 0;

        var now = (utcNowOverride ?? DateTimeOffset.UtcNow).ToUniversalTime();
        int removedCount;
        string? jsonToWrite = null;
        string? pathToWrite = null;
        long version = 0;

        lock (_syncLock)
        {
            removedCount = _entries.RemoveAll(e => e.ReadyAtUtc <= now);
            if (removedCount > 0)
            {
                version = ++_saveVersion;
                jsonToWrite = JsonSerializer.Serialize(_entries, JsonOptions);
                pathToWrite = _storagePath;
            }
        }

        if (removedCount > 0 && jsonToWrite is not null && pathToWrite is not null)
        {
            WriteToDisk(pathToWrite, version, jsonToWrite);
            PublishChanged();
        }
        return removedCount;
    }

    public AsteroidRespawnSnapshot GetSnapshot(DateTimeOffset? utcNowOverride = null, string? language = null, bool hideSensitiveLocation = false)
    {
        var now = (utcNowOverride ?? DateTimeOffset.UtcNow).ToUniversalTime();
        string lang = !string.IsNullOrWhiteSpace(language) ? language : (_getLanguage?.Invoke() ?? "en-GB");
        var ops = OperationsTranslations.ForLanguage(lang);

        List<AsteroidRespawnEntry> copy;
        lock (_syncLock)
            copy = new List<AsteroidRespawnEntry>(_entries);

        if (copy.Count == 0)
        {
            return new AsteroidRespawnSnapshot(
                0,
                0,
                (int)LaserCooldown.TotalHours,
                (int)CoreCooldown.TotalDays,
                ops.TryGetValue("asteroidRespawnEmpty", out var emptyText) ? emptyText : "No asteroid respawn timers tracked.",
                Array.Empty<AsteroidRespawnRow>());
        }

        string readyLabel = ops.TryGetValue("asteroidRespawnReadyLabel", out var readyLbl) ? readyLbl : "READY";
        string coreLabel = ops.TryGetValue("asteroidRespawnModeCore", out var cLbl) ? cLbl : "Core (6d)";
        string laserLabel = ops.TryGetValue("asteroidRespawnModeLaser", out var lLbl) ? lLbl : "Laser (2h)";

        var ordered = copy
            .OrderBy(e => e.ReadyAtUtc <= now ? 1 : 0)
            .ThenBy(e => e.ReadyAtUtc <= now ? DateTimeOffset.MaxValue : e.ReadyAtUtc)
            .ThenByDescending(e => e.MinedAtUtc)
            .Select(e =>
            {
                bool isReady = e.ReadyAtUtc <= now;
                TimeSpan remaining = isReady ? TimeSpan.Zero : e.ReadyAtUtc - now;
                string remDisplay = isReady ? readyLabel : FormatRemaining(remaining);
                string modeBadge = e.Mode == "core" ? coreLabel : laserLabel;
                string statusBadge = isReady ? readyLabel : remDisplay;
                string readyUtc = e.ReadyAtUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

                return new AsteroidRespawnRow(
                    e.Id,
                    hideSensitiveLocation ? StreamerPrivacyService.RedactedTag : e.SystemName,
                    hideSensitiveLocation ? StreamerPrivacyService.RedactedTag : e.RingOrBodyName,
                    e.HotspotMineral,
                    e.Mode,
                    modeBadge,
                    e.MinedAtUtc,
                    e.ReadyAtUtc,
                    readyUtc,
                    remDisplay,
                    isReady,
                    statusBadge,
                    hideSensitiveLocation ? "" : e.Notes);
            })
            .ToList();

        int activeCount = ordered.Count(r => !r.IsReady);
        int readyCount = ordered.Count - activeCount;
        string summaryTpl = ops.TryGetValue("asteroidRespawnSummaryFmt", out var fmt)
            ? fmt
            : "{0} active cooldown(s) · {1} ready";
        string summary = string.Format(CultureInfo.InvariantCulture, summaryTpl, activeCount, readyCount);

        return new AsteroidRespawnSnapshot(
            activeCount,
            readyCount,
            (int)LaserCooldown.TotalHours,
            (int)CoreCooldown.TotalDays,
            summary,
            ordered);
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (Volatile.Read(ref _disposed) != 0 || ev.IsHistorical || ev.IsReplay)
            return;

        string evt = ev.EventType;
        var ts = ev.Timestamp == default ? DateTimeOffset.UtcNow : ev.Timestamp.ToUniversalTime();

        if (string.Equals(evt, "SupercruiseExit", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(evt, "Location", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(evt, "ApproachBody", StringComparison.OrdinalIgnoreCase))
        {
            string? body = JsonElementExtensions.GetStr(ev.Data, "Body");
            if (!string.IsNullOrWhiteSpace(body))
            {
                lock (_syncLock)
                    _lastKnownRingOrBody = body.Trim();
            }
            return;
        }

        if (string.Equals(evt, "MiningRefined", StringComparison.OrdinalIgnoreCase))
        {
            string mineral = JsonElementExtensions.GetStr(ev.Data, "Type_Localised")
                ?? JsonElementExtensions.GetStr(ev.Data, "Type")
                ?? "Mineral";
            lock (_syncLock)
            {
                _currentDropRefinedCount++;
                _currentDropMineralCounts.TryGetValue(mineral, out int cur);
                _currentDropMineralCounts[mineral] = cur + 1;
            }
            return;
        }

        if (string.Equals(evt, "AsteroidCracked", StringComparison.OrdinalIgnoreCase))
        {
            string? topMineral;
            string? bodyName = JsonElementExtensions.GetStr(ev.Data, "Body");
            lock (_syncLock)
            {
                _currentDropHadCoreCrack = true;
                topMineral = _currentDropMineralCounts.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault();
                if (string.IsNullOrWhiteSpace(bodyName))
                    bodyName = _lastKnownRingOrBody;
            }
            try { MarkRingMined("core", bodyName, topMineral ?? "Core", "Auto (AsteroidCracked)", ts); }
            catch (ObjectDisposedException) { }
            return;
        }

        if (string.Equals(evt, "SupercruiseEntry", StringComparison.OrdinalIgnoreCase))
        {
            int refinedCount;
            bool hadCoreCrack;
            string? topMineral;
            string? ringBody;
            lock (_syncLock)
            {
                refinedCount = _currentDropRefinedCount;
                hadCoreCrack = _currentDropHadCoreCrack;
                topMineral = _currentDropMineralCounts.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault();
                ringBody = _lastKnownRingOrBody;
                _currentDropRefinedCount = 0;
                _currentDropHadCoreCrack = false;
                _currentDropMineralCounts.Clear();
            }

            if (refinedCount > 0 && !hadCoreCrack)
            {
                try
                {
                    string autoNote = string.Create(CultureInfo.InvariantCulture, $"Auto ({refinedCount}t)");
                    MarkRingMined("laser", ringBody, topMineral ?? "Laser", autoNote, ts);
                }
                catch (ObjectDisposedException) { }
            }
            return;
        }

        if (string.Equals(evt, "FSDJump", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(evt, "CarrierJump", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(evt, "Docked", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(evt, "Died", StringComparison.OrdinalIgnoreCase))
        {
            lock (_syncLock)
            {
                _currentDropRefinedCount = 0;
                _currentDropHadCoreCrack = false;
                _currentDropMineralCounts.Clear();
                if (string.Equals(evt, "FSDJump", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(evt, "CarrierJump", StringComparison.OrdinalIgnoreCase))
                    _lastKnownRingOrBody = "";
            }
        }
    }

    private static DateTimeOffset SafeAddCooldown(DateTimeOffset startUtc, TimeSpan cooldown) =>
        (DateTimeOffset.MaxValue - startUtc) <= cooldown ? DateTimeOffset.MaxValue : startUtc + cooldown;

    private static string NormalizeMode(string? mode) =>
        string.Equals(mode?.Trim(), "core", StringComparison.OrdinalIgnoreCase) ? "core" : "laser";

    private static string FormatRemaining(TimeSpan ts)
    {
        if (ts <= TimeSpan.Zero)
            return "READY";
        if (ts.TotalDays >= 1.0)
            return string.Create(CultureInfo.InvariantCulture, $"{(int)ts.TotalDays}d {ts.Hours}h");
        if (ts.TotalHours >= 1.0)
            return string.Create(CultureInfo.InvariantCulture, $"{(int)ts.TotalHours}h {ts.Minutes:D2}m");
        return string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1, (int)Math.Ceiling(ts.TotalMinutes))}m");
    }

    private void AddSanitizedEntriesLocked(List<AsteroidRespawnEntry> loaded)
    {
        foreach (var e in loaded)
        {
            if (e is null || _entries.Count >= MaxEntries)
                continue;
            string mode = NormalizeMode(e.Mode);
            string id = string.IsNullOrWhiteSpace(e.Id) ? Guid.NewGuid().ToString("N")[..12] : e.Id.Trim();
            string sys = string.IsNullOrWhiteSpace(e.SystemName) ? "Unknown System" : e.SystemName.Trim();
            string ring = string.IsNullOrWhiteSpace(e.RingOrBodyName) ? sys : e.RingOrBodyName.Trim();
            string mineral = string.IsNullOrWhiteSpace(e.HotspotMineral) ? (mode == "core" ? "Core" : "Laser") : e.HotspotMineral.Trim();
            DateTimeOffset mined = e.MinedAtUtc == default ? DateTimeOffset.UtcNow : e.MinedAtUtc.ToUniversalTime();
            DateTimeOffset ready = e.ReadyAtUtc == default ? SafeAddCooldown(mined, mode == "core" ? CoreCooldown : LaserCooldown) : e.ReadyAtUtc.ToUniversalTime();
            _entries.Add(new AsteroidRespawnEntry(id, sys, ring, mineral, mode, mined, ready, e.Notes ?? ""));
        }
    }

    private void LoadFromDisk()
    {
        string path;
        lock (_syncLock)
            path = _storagePath;
        List<AsteroidRespawnEntry>? loaded;
        lock (_ioLock)
            loaded = ReadFromDiskLocked(path);
        if (loaded is null)
            return;
        lock (_syncLock)
        {
            _entries.Clear();
            AddSanitizedEntriesLocked(loaded);
        }
    }

    private static List<AsteroidRespawnEntry>? ReadFromDiskLocked(string path)
    {
        try
        {
            if (!File.Exists(path) || JournalEventHelpers.HasReparsePointInPath(path))
                return null;
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > MaxFileBytes)
                return null;
            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<List<AsteroidRespawnEntry>>(json, JsonOptions);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("AsteroidRespawn", $"Failed loading '{path}': {ex.Message}");
            return null;
        }
    }

    private void WriteToDisk(string path, long version, string json)
    {
        lock (_ioLock)
        {
            lock (_syncLock)
            {
                if (!string.Equals(_storagePath, path, PathComparison) || version != _saveVersion)
                    return;
            }
            try
            {
                JournalEventHelpers.AtomicWriteUtf8File(path, json);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("AsteroidRespawn", $"Failed saving '{path}': {ex.Message}");
            }
        }
    }

    private void PublishChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(Changed))
        {
            try { handler(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("AsteroidRespawn", $"Changed subscriber failed: {ex.Message}"); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        if (_gameEvents is not null)
            _gameEvents.JournalEventReceived -= OnJournalEventReceived;
    }
}
