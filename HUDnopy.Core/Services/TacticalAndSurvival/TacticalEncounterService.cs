// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/TacticalAndSurvival/TacticalEncounterService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: SQLite-backed encounter history for targeted CMDRs and NPCs,
//              tracking interdictions, kills, and local user Watchlist tags.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using HUDnopy.Models;
using HUDnopy.Storage.Repositories;

namespace HUDnopy.Services;

/// <summary>
/// Persists a bounded LRU history of encountered CMDRs and NPCs in SQLite WAL storage
/// (<c>hudnopy-history.db</c>) with automatic non-destructive migration from legacy JSON,
/// and tracks interdictions, kills, and manual Watchlist annotations.
/// </summary>
public sealed class TacticalEncounterService : ICommanderScopedService, IDisposable
{
    public const string LegacyFileName = "tactical-encounters.json";
    public const int MaxEntries = 5000;
    private const long MaxFileBytes = 2L * 1024 * 1024;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly GameEventHub _gameEvents;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly Lock _syncLock = new();
    private readonly Lock _ioLock = new();
    private readonly Dictionary<string, TacticalEncounterRecord> _records = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _saveTimer;

    private CommanderHistoryDatabase? _historyDb;
    private TacticalEncounterRepository? _repository;
    private string _storagePath;
    private string _activeTargetPilotKey = "";
    private string _lastLockedPilotKey = "";
    private DateTimeOffset _lastLockedUtc = DateTimeOffset.MinValue;
    private int _recordCount;
    private TacticalEncounterRecord[]? _cachedRecentTop20;
    private bool _dirty;
    private int _disposed;

    public event Action? EncountersChanged;

    public TacticalEncounterService(
        GameEventHub gameEvents,
        EliteFileWatcherService fileWatcher,
        string? storageFilePath = null)
    {
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _storagePath = string.IsNullOrWhiteSpace(storageFilePath)
            ? HttpClientHeaderDefaults.GetRoamingDataPath(LegacyFileName)
            : storageFilePath;
        _saveTimer = new Timer(_ => AppDiagnosticsLogger.RunSafeTimerCallback("TacticalEncounters", "FlushPendingSave", FlushPendingSave), null, Timeout.Infinite, Timeout.Infinite);

        LoadFromDisk();
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
    }

    /// <summary>
    /// Isolates tactical encounter history and watchlist to a specific commander profile directory.
    /// </summary>
    public void SwitchCommanderDirectory(string? commanderDirectory, bool isInitialAdoption = false)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(commanderDirectory))
            return;

        string targetPath = Path.Combine(Path.GetFullPath(commanderDirectory.Trim()), LegacyFileName);
        string? currentPath;
        lock (_syncLock)
            currentPath = _storagePath;

        if (string.Equals(currentPath, targetPath, PathComparison))
            return;

        lock (_ioLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            try { _saveTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch (ObjectDisposedException) { }
            FlushPendingSaveLocked();

            lock (_syncLock)
            {
                if (string.Equals(_storagePath, targetPath, PathComparison))
                    return;
            }

            var (newDb, newRepo, loaded, targetHasData) = OpenAndLoadRepository(targetPath, preferLegacyFile: false);
            CommanderHistoryDatabase? oldDb = _historyDb;
            _historyDb = newDb;
            _repository = newRepo;

            List<TacticalEncounterRecord>? recordsToAdopt = null;
            lock (_syncLock)
            {
                if (string.Equals(_storagePath, targetPath, PathComparison))
                {
                    _historyDb = oldDb;
                    _repository = oldDb is not null ? new TacticalEncounterRepository(oldDb) : null;
                    newDb?.Dispose();
                    return;
                }

                _storagePath = targetPath;
                _activeTargetPilotKey = "";
                _lastLockedPilotKey = "";
                _lastLockedUtc = DateTimeOffset.MinValue;
                Volatile.Write(ref _cachedRecentTop20, null);
                _dirty = false;

                if (targetHasData)
                {
                    AddSanitizedRecordsLocked(loaded);
                }
                else if (isInitialAdoption && newRepo is not null)
                {
                    if (_records.Count > 0)
                        recordsToAdopt = _records.Values.OrderByDescending(static r => r.LastSeenUtc).Select(static r => r.Snapshot()).ToList();
                }
                else
                {
                    _records.Clear();
                    Volatile.Write(ref _recordCount, 0);
                }
            }

            if (recordsToAdopt is not null && newRepo is not null)
            {
                try
                {
                    newRepo.ReplaceAll(recordsToAdopt);
                }
                catch (Exception ex)
                {
                    AppDiagnosticsLogger.Warn("TacticalEncounters", $"Failed adopting encounter store for CMDR profile: {ex.Message}");
                }
            }

            oldDb?.Dispose();
        }

        PublishEncountersChanged();
    }

    /// <summary>
    /// Reloads the tactical encounter store and watchlist from SQLite (or migrates a freshly imported JSON file).
    /// </summary>
    public void ReloadFromDisk()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_ioLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            string targetPath;
            lock (_syncLock)
                targetPath = _storagePath;

            var loaded = EnsureRepositoryAndLoadLocked(targetPath, preferLegacyFile: true, out _);
            lock (_syncLock)
            {
                _dirty = false;
                Volatile.Write(ref _cachedRecentTop20, null);
                _records.Clear();
                Volatile.Write(ref _recordCount, 0);
                if (loaded.Count > 0)
                    AddSanitizedRecordsLocked(loaded);
            }
        }

        PublishEncountersChanged();
    }

    public int Count => Volatile.Read(ref _recordCount);

    public TacticalEncounterRecord? Lookup(string? pilotName) => Lookup(pilotName, hideLocation: false, hideTargetsAndCmdr: false);

    public TacticalEncounterRecord? Lookup(string? pilotName, bool hideLocation, bool hideTargetsAndCmdr)
    {
        string key = NormalizePilotKey(pilotName);
        if (string.IsNullOrEmpty(key))
            return null;

        lock (_syncLock)
        {
            if (!_records.TryGetValue(key, out var rec))
                return null;
            return RedactRecord(rec.Snapshot(), hideLocation, hideTargetsAndCmdr);
        }
    }

    public IReadOnlyList<TacticalEncounterRecord> GetRecent(int limit = 25) =>
        GetRecent(limit, hideLocation: false, hideTargetsAndCmdr: false);

    public IReadOnlyList<TacticalEncounterRecord> GetRecent(int limit, bool hideLocation, bool hideTargetsAndCmdr)
    {
        int capped = Math.Clamp(limit, 1, 500);
        TacticalEncounterRecord[] raw;
        if (capped <= 20 && Volatile.Read(ref _cachedRecentTop20) is { } cachedTop20)
        {
            raw = cachedTop20.Length <= capped ? cachedTop20 : cachedTop20[..capped];
        }
        else
        {
            lock (_syncLock)
            {
                if (capped <= 20)
                {
                    var top20 = Volatile.Read(ref _cachedRecentTop20);
                    if (top20 is null)
                    {
                        top20 = _records.Values
                            .OrderByDescending(static r => !string.IsNullOrEmpty(r.WatchlistTag))
                            .ThenByDescending(static r => r.LastSeenUtc)
                            .Take(20)
                            .Select(static r => r.Snapshot())
                            .ToArray();
                        Volatile.Write(ref _cachedRecentTop20, top20);
                    }
                    raw = top20.Length <= capped ? top20 : top20[..capped];
                }
                else
                {
                    raw = _records.Values
                        .OrderByDescending(static r => !string.IsNullOrEmpty(r.WatchlistTag))
                        .ThenByDescending(static r => r.LastSeenUtc)
                        .Take(capped)
                        .Select(static r => r.Snapshot())
                        .ToArray();
                }
            }
        }

        if (!hideLocation && !hideTargetsAndCmdr)
            return raw;

        var masked = new TacticalEncounterRecord[raw.Length];
        for (int i = 0; i < raw.Length; i++)
            masked[i] = RedactRecord(raw[i], hideLocation, hideTargetsAndCmdr);
        return masked;
    }

    private static TacticalEncounterRecord RedactRecord(TacticalEncounterRecord r, bool hideLocation, bool hideTargetsAndCmdr)
    {
        if (!hideLocation && !hideTargetsAndCmdr)
            return r;
        var copy = r.Snapshot();
        if (hideLocation && !string.IsNullOrWhiteSpace(copy.LastSystem))
            copy.LastSystem = StreamerPrivacyService.RedactedTag;
        if (hideTargetsAndCmdr)
        {
            copy.PilotName = StreamerPrivacyService.RedactedTag;
            copy.WatchlistNotes = "";
        }
        return copy;
    }

    public static string NormalizeWatchlistTag(string? tag) =>
        (tag ?? "").Trim().ToLowerInvariant() switch
        {
            "hostile" or "hostil" => "Hostile",
            "ganker" or "gank" => "Ganker",
            "ally" or "aliado" or "friend" => "Ally",
            _ => ""
        };

    public bool SetWatchlistTag(string? pilotName, string? tag, string? notes = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        string cleanName = (pilotName ?? "").Trim();
        string key = NormalizePilotKey(cleanName);
        if (string.IsNullOrEmpty(key))
            return false;

        string normalizedTag = NormalizeWatchlistTag(tag);
        string cleanNotes = TrimBounded(notes, 240);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        lock (_syncLock)
        {
            if (!_records.TryGetValue(key, out var rec))
            {
                rec = new TacticalEncounterRecord
                {
                    PilotName = cleanName,
                    IsCommander = cleanName.StartsWith("CMDR ", StringComparison.OrdinalIgnoreCase),
                    TimesSeen = 0,
                    FirstSeenUtc = now,
                    LastSeenUtc = now
                };
                _records[key] = rec;
                EnforceCapacityLocked();
            }

            rec.WatchlistTag = normalizedTag;
            if (notes is not null)
                rec.WatchlistNotes = cleanNotes;
            rec.LastSeenUtc = now;
            Volatile.Write(ref _recordCount, _records.Count);
            Volatile.Write(ref _cachedRecentTop20, null);
            _dirty = true;
        }

        FlushPendingSave();
        if (Volatile.Read(ref _disposed) == 0)
            PublishEncountersChanged();
        return true;
    }

    public string ExportCsv(bool hideLocation = false, bool hideTargetsAndCmdr = false)
    {
        List<TacticalEncounterRecord> snapshot;
        lock (_syncLock)
        {
            snapshot = _records.Values
                .OrderByDescending(static r => r.LastSeenUtc)
                .Select(r => RedactRecord(r.Snapshot(), hideLocation, hideTargetsAndCmdr))
                .ToList();
        }

        var sb = new StringBuilder();
        sb.AppendLine("Pilot,Role,Ship,Faction,System,TimesSeen,Interdictions,Kills,WatchlistTag,Notes,LastSeenUtc");
        foreach (var r in snapshot)
        {
            sb.Append(JournalEventHelpers.EscapeCsvCell(r.PilotName)).Append(',');
            sb.Append(JournalEventHelpers.EscapeCsvCell(r.RoleDisplay)).Append(',');
            sb.Append(JournalEventHelpers.EscapeCsvCell(r.LastShip)).Append(',');
            sb.Append(JournalEventHelpers.EscapeCsvCell(r.LastFaction)).Append(',');
            sb.Append(JournalEventHelpers.EscapeCsvCell(r.LastSystem)).Append(',');
            sb.Append(r.TimesSeen.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(r.InterdictionsByPilot.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(r.KillsOfPilot.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(JournalEventHelpers.EscapeCsvCell(r.WatchlistTag)).Append(',');
            sb.Append(JournalEventHelpers.EscapeCsvCell(r.WatchlistNotes)).Append(',');
            sb.Append(JournalEventHelpers.EscapeCsvCell(r.LastSeenUtc.ToString("O", CultureInfo.InvariantCulture))).AppendLine();
        }
        return sb.ToString();
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            gameEvent.IsHistorical ||
            gameEvent.IsReplay ||
            _fileWatcher.IsReplayMode)
        {
            return;
        }

        bool changed = false;
        var data = gameEvent.Data;
        if (data.ValueKind != JsonValueKind.Object)
            return;
        string system = _fileWatcher.State.CurrentSystem ?? "";
        DateTimeOffset ts = gameEvent.Timestamp == default ? DateTimeOffset.UtcNow : gameEvent.Timestamp.ToUniversalTime();

        switch (gameEvent.EventType)
        {
            case "ShipTargeted":
                {
                    bool locked = data.TryGetProperty("TargetLocked", out var tl) && tl.ValueKind == JsonValueKind.True;
                    if (!locked)
                    {
                        lock (_syncLock)
                            _activeTargetPilotKey = "";
                        break;
                    }

                    int scanStage = data.TryGetProperty("ScanStage", out var stProp) &&
                                    stProp.ValueKind == JsonValueKind.Number &&
                                    stProp.TryGetInt32(out int st)
                        ? st
                        : 0;
                    if (scanStage < 1)
                        break;

                    string? rawPilot = JsonElementExtensions.GetStr(data, "PilotName_Localised")
                        ?? JsonElementExtensions.GetStr(data, "PilotName");
                    string key = NormalizePilotKey(rawPilot);
                    if (string.IsNullOrEmpty(key))
                        break;

                    string ship = JsonElementExtensions.GetStr(data, "Ship_Localised")
                        ?? JsonElementExtensions.GetStr(data, "Ship") ?? "";
                    string faction = JsonElementExtensions.GetStr(data, "Faction") ?? "";
                    bool isCmdr = IsCommanderName(JsonElementExtensions.GetStr(data, "PilotName"), rawPilot);

                    lock (_syncLock)
                    {
                        bool newLock = !string.Equals(_activeTargetPilotKey, key, StringComparison.OrdinalIgnoreCase);
                        _activeTargetPilotKey = key;
                        _lastLockedPilotKey = key;
                        _lastLockedUtc = ts;

                        if (!_records.TryGetValue(key, out var rec))
                        {
                            rec = new TacticalEncounterRecord
                            {
                                PilotName = rawPilot!.Trim(),
                                IsCommander = isCmdr,
                                FirstSeenUtc = ts,
                                LastSeenUtc = ts
                            };
                            _records[key] = rec;
                            EnforceCapacityLocked();
                        }

                        if (isCmdr) rec.IsCommander = true;
                        if (!string.IsNullOrWhiteSpace(ship)) rec.LastShip = ship;
                        if (!string.IsNullOrWhiteSpace(faction)) rec.LastFaction = faction;
                        if (!string.IsNullOrWhiteSpace(system) && system != "---") rec.LastSystem = system;
                        if (newLock) rec.TimesSeen++;
                        rec.LastSeenUtc = ts;
                        Volatile.Write(ref _recordCount, _records.Count);
                        Volatile.Write(ref _cachedRecentTop20, null);
                        _dirty = true;
                        changed = true;
                    }
                    break;
                }

            case "Interdicted":
                {
                    string? interdictor = JsonElementExtensions.GetStr(data, "Interdictor");
                    string key = NormalizePilotKey(interdictor);
                    if (string.IsNullOrEmpty(key))
                        break;

                    bool isPlayer = data.TryGetProperty("IsPlayer", out var ip) && ip.ValueKind == JsonValueKind.True;
                    lock (_syncLock)
                    {
                        if (!_records.TryGetValue(key, out var rec))
                        {
                            rec = new TacticalEncounterRecord
                            {
                                PilotName = interdictor!.Trim(),
                                IsCommander = isPlayer || interdictor.Trim().StartsWith("CMDR ", StringComparison.OrdinalIgnoreCase),
                                FirstSeenUtc = ts,
                                LastSeenUtc = ts
                            };
                            _records[key] = rec;
                            EnforceCapacityLocked();
                        }
                        if (isPlayer) rec.IsCommander = true;
                        rec.InterdictionsByPilot++;
                        if (!string.IsNullOrWhiteSpace(system) && system != "---") rec.LastSystem = system;
                        rec.LastSeenUtc = ts;
                        Volatile.Write(ref _recordCount, _records.Count);
                        Volatile.Write(ref _cachedRecentTop20, null);
                        _dirty = true;
                        changed = true;
                    }
                    break;
                }

            case "Bounty":
            case "FactionKillBond":
                {
                    lock (_syncLock)
                    {
                        if (!string.IsNullOrEmpty(_lastLockedPilotKey) &&
                            (ts - _lastLockedUtc).TotalSeconds is >= -5.0 and <= 60.0 &&
                            _records.TryGetValue(_lastLockedPilotKey, out var rec))
                        {
                            rec.KillsOfPilot++;
                            rec.LastSeenUtc = ts;
                            // Consume the last-locked target so multi-bounty or wing payouts do not double-count kills.
                            _lastLockedPilotKey = "";
                            _lastLockedUtc = DateTimeOffset.MinValue;
                            Volatile.Write(ref _cachedRecentTop20, null);
                            _dirty = true;
                            changed = true;
                        }
                    }
                    break;
                }
        }

        if (changed)
        {
            ScheduleSave();
            PublishEncountersChanged();
        }
    }

    private void EnforceCapacityLocked()
    {
        while (_records.Count > MaxEntries)
        {
            string? oldestKey = null;
            DateTimeOffset oldestTs = DateTimeOffset.MaxValue;
            foreach (var kv in _records)
            {
                if (!string.IsNullOrEmpty(kv.Value.WatchlistTag))
                    continue;
                if (oldestKey is null || kv.Value.LastSeenUtc < oldestTs)
                {
                    oldestKey = kv.Key;
                    oldestTs = kv.Value.LastSeenUtc;
                }
            }

            if (oldestKey is null)
            {
                foreach (var kv in _records)
                {
                    if (oldestKey is null || kv.Value.LastSeenUtc < oldestTs)
                    {
                        oldestKey = kv.Key;
                        oldestTs = kv.Value.LastSeenUtc;
                    }
                }
            }

            if (oldestKey is null)
                break;
            _records.Remove(oldestKey);
        }
        Volatile.Write(ref _recordCount, _records.Count);
    }

    private void AddSanitizedRecordsLocked(List<TacticalEncounterRecord> loaded)
    {
        _records.Clear();
        foreach (var rec in loaded.Take(MaxEntries))
        {
            if (rec is null)
                continue;
            string key = NormalizePilotKey(rec.PilotName);
            if (string.IsNullOrEmpty(key))
                continue;
            rec.PilotName = rec.PilotName.Trim();
            rec.LastShip ??= "";
            rec.LastFaction ??= "";
            rec.LastSystem ??= "";
            rec.WatchlistTag = NormalizeWatchlistTag(rec.WatchlistTag);
            rec.WatchlistNotes ??= "";
            rec.TimesSeen = Math.Max(0, rec.TimesSeen);
            rec.InterdictionsByPilot = Math.Max(0, rec.InterdictionsByPilot);
            rec.KillsOfPilot = Math.Max(0, rec.KillsOfPilot);
            _records[key] = rec;
        }
        Volatile.Write(ref _recordCount, _records.Count);
        Volatile.Write(ref _cachedRecentTop20, null);
    }

    private void LoadFromDisk()
    {
        lock (_ioLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            string targetPath;
            lock (_syncLock)
                targetPath = _storagePath;

            var loaded = EnsureRepositoryAndLoadLocked(targetPath, preferLegacyFile: false, out _);
            if (loaded.Count == 0)
                return;

            lock (_syncLock)
                AddSanitizedRecordsLocked(loaded);
        }
    }

    private List<TacticalEncounterRecord> EnsureRepositoryAndLoadLocked(string legacyJsonPath, bool preferLegacyFile, out bool hasData)
    {
        string dbPath = CommanderHistoryDatabase.ResolveDatabasePath(legacyJsonPath, LegacyFileName);
        if (_historyDb is null || !string.Equals(_historyDb.DbPath, dbPath, PathComparison))
        {
            var oldDb = _historyDb;
            var (newDb, newRepo, loaded, targetHasData) = OpenAndLoadRepository(legacyJsonPath, preferLegacyFile);
            _historyDb = newDb;
            _repository = newRepo;
            oldDb?.Dispose();
            hasData = targetHasData;
            return loaded;
        }

        return MigrateAndLoadFromRepository(_repository!, legacyJsonPath, preferLegacyFile, out hasData);
    }

    private static (CommanderHistoryDatabase? Db, TacticalEncounterRepository? Repo, List<TacticalEncounterRecord> Records, bool HasData) OpenAndLoadRepository(
        string legacyJsonPath,
        bool preferLegacyFile)
    {
        string dbPath = CommanderHistoryDatabase.ResolveDatabasePath(legacyJsonPath, LegacyFileName);
        CommanderHistoryDatabase? db = null;
        try
        {
            db = new CommanderHistoryDatabase(dbPath);
            var repo = new TacticalEncounterRepository(db);
            var records = MigrateAndLoadFromRepository(repo, legacyJsonPath, preferLegacyFile, out bool hasData);
            return (db, repo, records, hasData);
        }
        catch (Exception ex)
        {
            db?.Dispose();
            AppDiagnosticsLogger.Warn("TacticalEncounters", $"Failed opening encounter SQLite DB '{dbPath}': {ex.Message}");
            return (null, null, new List<TacticalEncounterRecord>(), File.Exists(legacyJsonPath) || File.Exists(dbPath));
        }
    }

    private static List<TacticalEncounterRecord> MigrateAndLoadFromRepository(
        TacticalEncounterRepository repo,
        string legacyJsonPath,
        bool preferLegacyFile,
        out bool hasData)
    {
        bool migratedFromLegacy = false;
        bool legacyFileOnDisk = File.Exists(legacyJsonPath);
        if (legacyFileOnDisk && !JournalEventHelpers.HasReparsePointInPath(legacyJsonPath) && (preferLegacyFile || !repo.HasAnyRows()))
        {
            var legacyRecords = ReadFromDiskFile(legacyJsonPath);
            if (legacyRecords is not null)
            {
                var sanitized = legacyRecords
                    .Where(static r => r is not null && !string.IsNullOrWhiteSpace(r.PilotName))
                    .Take(MaxEntries)
                    .Select(static r => new TacticalEncounterRecord
                    {
                        PilotName = r.PilotName.Trim(),
                        IsCommander = r.IsCommander,
                        LastShip = r.LastShip ?? "",
                        LastFaction = r.LastFaction ?? "",
                        LastSystem = r.LastSystem ?? "",
                        TimesSeen = Math.Max(0, r.TimesSeen),
                        InterdictionsByPilot = Math.Max(0, r.InterdictionsByPilot),
                        KillsOfPilot = Math.Max(0, r.KillsOfPilot),
                        WatchlistTag = NormalizeWatchlistTag(r.WatchlistTag),
                        WatchlistNotes = r.WatchlistNotes ?? "",
                        FirstSeenUtc = r.FirstSeenUtc,
                        LastSeenUtc = r.LastSeenUtc
                    })
                    .ToList();
                try
                {
                    repo.ReplaceAll(sanitized, recordLegacyMigrationFromFile: Path.GetFileName(legacyJsonPath));
                    CommanderHistoryDatabase.BackupMigratedJsonFile(legacyJsonPath);
                    migratedFromLegacy = true;
                }
                catch (Exception ex)
                {
                    AppDiagnosticsLogger.Warn("TacticalEncounters", $"Failed migrating legacy encounter store to SQLite: {ex.Message}");
                }
            }
        }

        try
        {
            var loaded = repo.LoadAll(MaxEntries);
            hasData = loaded.Count > 0 || migratedFromLegacy || legacyFileOnDisk;
            return loaded;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("TacticalEncounters", $"Failed loading encounter store from SQLite: {ex.Message}");
            hasData = migratedFromLegacy || legacyFileOnDisk;
            return new List<TacticalEncounterRecord>();
        }
    }

    private static List<TacticalEncounterRecord>? ReadFromDiskFile(string path)
    {
        try
        {
            if (!File.Exists(path) || JournalEventHelpers.HasReparsePointInPath(path))
                return null;
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > MaxFileBytes)
                return null;

            string json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<TacticalEncounterRecord>>(json, JsonOptions);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("TacticalEncounters", $"Failed loading encounter store: {ex.Message}");
            return null;
        }
    }

    private void ScheduleSave()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        try { _saveTimer.Change(350, Timeout.Infinite); } catch (ObjectDisposedException) { }
    }

    private void FlushPendingSave()
    {
        lock (_ioLock)
            FlushPendingSaveLocked();
    }

    private void FlushPendingSaveLocked(bool allowDuringDispose = false)
    {
        if (!allowDuringDispose && Volatile.Read(ref _disposed) != 0)
            return;

        List<TacticalEncounterRecord>? snapshot;
        lock (_syncLock)
        {
            if (!_dirty)
                return;
            snapshot = _records.Values
                .OrderByDescending(static r => r.LastSeenUtc)
                .Select(static r => r.Snapshot())
                .ToList();
            _dirty = false;
        }

        try
        {
            var repo = _repository;
            if (repo is null)
            {
                string targetPath;
                lock (_syncLock)
                    targetPath = _storagePath;
                string dbPath = CommanderHistoryDatabase.ResolveDatabasePath(targetPath, LegacyFileName);
                _historyDb = new CommanderHistoryDatabase(dbPath);
                _repository = new TacticalEncounterRepository(_historyDb);
                repo = _repository;
            }
            repo.ReplaceAll(snapshot);
        }
        catch (Exception ex)
        {
            lock (_syncLock)
                _dirty = true;
            AppDiagnosticsLogger.Warn("TacticalEncounters", $"Failed saving encounter store: {ex.Message}");
        }
    }

    private void PublishEncountersChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(EncountersChanged))
        {
            try { handler(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("TacticalEncounters", $"EncountersChanged subscriber failed: {ex.Message}"); }
        }
    }

    private static string NormalizePilotKey(string? rawName) =>
        (rawName ?? "").Trim();

    private static bool IsCommanderName(string? rawName, string? localisedName) =>
        (!string.IsNullOrWhiteSpace(rawName) && rawName.StartsWith("CMDR ", StringComparison.OrdinalIgnoreCase)) ||
        (!string.IsNullOrWhiteSpace(localisedName) && localisedName.StartsWith("CMDR ", StringComparison.OrdinalIgnoreCase));

    private static string TrimBounded(string? text, int maxLen) =>
        JournalEventHelpers.TruncateSafe(text, maxLen);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        try { _saveTimer.Dispose(); } catch { }
        lock (_ioLock)
        {
            FlushPendingSaveLocked(allowDuringDispose: true);
            _historyDb?.Dispose();
            _historyDb = null;
            _repository = null;
        }
    }
}
