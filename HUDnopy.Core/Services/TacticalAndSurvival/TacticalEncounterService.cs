// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/TacticalEncounterService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Atomic JSON LRU encounter history for targeted CMDRs and NPCs,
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

namespace HUDnopy.Services;

/// <summary>
/// Persists a bounded LRU history of encountered CMDRs and NPCs (zero native SQLite dependencies)
/// and tracks interdictions, kills, and manual Watchlist annotations.
/// </summary>
public sealed class TacticalEncounterService : ICommanderScopedService, IDisposable
{
    public const int MaxEntries = 5000;
    public const int MaxCsvImportRows = 2000;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly GameEventHub _gameEvents;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly Lock _syncLock = new();
    private readonly Lock _ioLock = new();
    private readonly Dictionary<string, TacticalEncounterRecord> _records = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _saveTimer;

    private string _storagePath;
    private string _activeTargetPilotKey = "";
    private string _lastLockedPilotKey = "";
    private DateTimeOffset _lastLockedUtc = DateTimeOffset.MinValue;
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
            ? HttpClientHeaderDefaults.GetRoamingDataPath("tactical-encounters.json")
            : storageFilePath;
        _saveTimer = new Timer(_ => FlushPendingSave(), null, Timeout.Infinite, Timeout.Infinite);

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

        string targetPath = Path.Combine(Path.GetFullPath(commanderDirectory.Trim()), "tactical-encounters.json");
        string? currentPath;
        lock (_syncLock)
            currentPath = _storagePath;

        if (string.Equals(currentPath, targetPath, StringComparison.OrdinalIgnoreCase))
            return;

        FlushPendingSave();

        string? jsonToAdopt = null;
        lock (_ioLock)
        {
            List<TacticalEncounterRecord>? loaded = File.Exists(targetPath) ? ReadFromDiskFile(targetPath) : null;
            lock (_syncLock)
            {
                _storagePath = targetPath;
                _activeTargetPilotKey = "";
                _lastLockedPilotKey = "";
                _lastLockedUtc = DateTimeOffset.MinValue;
                _dirty = false;

                if (loaded is not null)
                {
                    _records.Clear();
                    foreach (var rec in loaded.Take(MaxEntries))
                    {
                        string key = NormalizePilotKey(rec.PilotName);
                        if (!string.IsNullOrEmpty(key))
                            _records[key] = rec;
                    }
                }
                else if (isInitialAdoption && _records.Count > 0)
                {
                    var snapshot = _records.Values.OrderByDescending(static r => r.LastSeenUtc).Select(static r => r.Snapshot()).ToList();
                    jsonToAdopt = JsonSerializer.Serialize(snapshot, JsonOptions);
                }
                else if (!isInitialAdoption)
                {
                    _records.Clear();
                }
            }

            if (jsonToAdopt is not null)
            {
                try
                {
                    JournalEventHelpers.AtomicWriteUtf8File(targetPath, jsonToAdopt);
                }
                catch (Exception ex)
                {
                    AppDiagnosticsLogger.Warn("TacticalEncounters", $"Failed adopting encounter store for CMDR profile: {ex.Message}");
                }
            }
        }

        if (Volatile.Read(ref _disposed) == 0)
            EncountersChanged?.Invoke();
    }

    /// <summary>
    /// Reloads the tactical encounter store and watchlist from disk (e.g. after importing a profile bundle).
    /// </summary>
    public void ReloadFromDisk()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_ioLock)
        {
            string targetPath;
            lock (_syncLock)
                targetPath = _storagePath;

            var loaded = ReadFromDiskFile(targetPath);
            lock (_syncLock)
            {
                _dirty = false;
                _records.Clear();
                if (loaded is not null)
                {
                    foreach (var rec in loaded.Take(MaxEntries))
                    {
                        if (rec is null)
                            continue;
                        string key = NormalizePilotKey(rec.PilotName);
                        if (!string.IsNullOrEmpty(key))
                            _records[key] = rec;
                    }
                }
            }
        }

        if (Volatile.Read(ref _disposed) == 0)
            EncountersChanged?.Invoke();
    }

    public int Count
    {
        get
        {
            lock (_syncLock)
                return _records.Count;
        }
    }

    public TacticalEncounterRecord? Lookup(string? pilotName)
    {
        string key = NormalizePilotKey(pilotName);
        if (string.IsNullOrEmpty(key))
            return null;

        lock (_syncLock)
            return _records.TryGetValue(key, out var rec) ? rec.Snapshot() : null;
    }

    public IReadOnlyList<TacticalEncounterRecord> GetRecent(int limit = 25)
    {
        int capped = Math.Clamp(limit, 1, 500);
        lock (_syncLock)
        {
            return _records.Values
                .OrderByDescending(static r => !string.IsNullOrEmpty(r.WatchlistTag))
                .ThenByDescending(static r => r.LastSeenUtc)
                .Take(capped)
                .Select(static r => r.Snapshot())
                .ToArray();
        }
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
            _dirty = true;
        }

        FlushPendingSave();
        if (Volatile.Read(ref _disposed) == 0)
            EncountersChanged?.Invoke();
        return true;
    }

    public bool RemoveEntry(string? pilotName)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        string key = NormalizePilotKey(pilotName);
        if (string.IsNullOrEmpty(key))
            return false;

        bool removed;
        lock (_syncLock)
        {
            removed = _records.Remove(key);
            if (removed)
                _dirty = true;
        }

        if (removed)
        {
            FlushPendingSave();
            if (Volatile.Read(ref _disposed) == 0)
                EncountersChanged?.Invoke();
        }
        return removed;
    }

    public string ExportCsv()
    {
        List<TacticalEncounterRecord> snapshot;
        lock (_syncLock)
        {
            snapshot = _records.Values
                .OrderByDescending(static r => r.LastSeenUtc)
                .Select(static r => r.Snapshot())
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

    public int ImportWatchlistCsv(string csvText)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(csvText))
            return 0;

        int imported = 0;
        DateTimeOffset now = DateTimeOffset.UtcNow;

        lock (_syncLock)
        {
            using var reader = new StringReader(csvText);
            string? line;
            int rowsRead = 0;
            while ((line = reader.ReadLine()) is not null && rowsRead < MaxCsvImportRows)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                string[] cols = SplitCsvLine(line);
                if (cols.Length < 2)
                    continue;

                if (rowsRead == 0 && cols[0].Equals("Pilot", StringComparison.OrdinalIgnoreCase))
                    continue;

                rowsRead++;
                string pilot = UnescapeCsvPrefix(cols[0]);
                string key = NormalizePilotKey(pilot);
                if (string.IsNullOrEmpty(key))
                    continue;

                // Supports compact 3-col ("Pilot,Tag,Notes") or full ExportCsv 11-col format
                string rawTag = cols.Length >= 9 ? cols[8] : cols[1];
                string rawNotes = cols.Length >= 10 ? cols[9] : (cols.Length >= 3 ? cols[2] : "");
                string tag = NormalizeWatchlistTag(UnescapeCsvPrefix(rawTag));
                string notes = TrimBounded(UnescapeCsvPrefix(rawNotes), 240);

                if (!_records.TryGetValue(key, out var rec))
                {
                    rec = new TacticalEncounterRecord
                    {
                        PilotName = pilot,
                        IsCommander = pilot.StartsWith("CMDR ", StringComparison.OrdinalIgnoreCase),
                        FirstSeenUtc = now,
                        LastSeenUtc = now
                    };
                    _records[key] = rec;
                    EnforceCapacityLocked();
                }

                rec.WatchlistTag = tag;
                if (!string.IsNullOrWhiteSpace(notes))
                    rec.WatchlistNotes = notes;
                imported++;
            }

            if (imported > 0)
                _dirty = true;
        }

        if (imported > 0)
        {
            FlushPendingSave();
            if (Volatile.Read(ref _disposed) == 0)
                EncountersChanged?.Invoke();
        }
        return imported;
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
        string system = _fileWatcher.State.CurrentSystem ?? "";
        DateTimeOffset ts = gameEvent.Timestamp.ToUniversalTime();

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
                            (ts - _lastLockedUtc).TotalSeconds <= 60 &&
                            _records.TryGetValue(_lastLockedPilotKey, out var rec))
                        {
                            rec.KillsOfPilot++;
                            rec.LastSeenUtc = ts;
                            // Consume the last-locked target so multi-bounty or wing payouts do not double-count kills.
                            _lastLockedPilotKey = "";
                            _lastLockedUtc = DateTimeOffset.MinValue;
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
            if (Volatile.Read(ref _disposed) == 0)
                EncountersChanged?.Invoke();
        }
    }

    private void EnforceCapacityLocked()
    {
        if (_records.Count <= MaxEntries)
            return;

        int toRemove = _records.Count - MaxEntries;
        var candidates = _records
            .Where(static kv => string.IsNullOrEmpty(kv.Value.WatchlistTag))
            .OrderBy(static kv => kv.Value.LastSeenUtc)
            .Take(toRemove)
            .Select(static kv => kv.Key)
            .ToArray();

        foreach (string k in candidates)
            _records.Remove(k);

        if (_records.Count > MaxEntries)
        {
            foreach (string k in _records.OrderBy(static kv => kv.Value.LastSeenUtc).Take(_records.Count - MaxEntries).Select(static kv => kv.Key).ToArray())
                _records.Remove(k);
        }
    }

    private void LoadFromDisk()
    {
        var list = ReadFromDiskFile(_storagePath);
        if (list is null)
            return;

        lock (_syncLock)
        {
            _records.Clear();
            foreach (var rec in list.Take(MaxEntries))
            {
                if (rec is null)
                    continue;
                string key = NormalizePilotKey(rec.PilotName);
                if (!string.IsNullOrEmpty(key))
                    _records[key] = rec;
            }
        }
    }

    private static List<TacticalEncounterRecord>? ReadFromDiskFile(string path)
    {
        try
        {
            if (!File.Exists(path))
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
        {
            string targetPath;
            List<TacticalEncounterRecord>? snapshot;
            lock (_syncLock)
            {
                if (!_dirty)
                    return;
                targetPath = _storagePath;
                snapshot = _records.Values
                    .OrderByDescending(static r => r.LastSeenUtc)
                    .Select(static r => r.Snapshot())
                    .ToList();
                _dirty = false;
            }

            try
            {
                string json = JsonSerializer.Serialize(snapshot, JsonOptions);
                JournalEventHelpers.AtomicWriteUtf8File(targetPath, json);
            }
            catch (Exception ex)
            {
                lock (_syncLock)
                    _dirty = true;
                AppDiagnosticsLogger.Warn("TacticalEncounters", $"Failed saving encounter store: {ex.Message}");
            }
        }
    }

    private static string NormalizePilotKey(string? rawName) =>
        (rawName ?? "").Trim();

    private static bool IsCommanderName(string? rawName, string? localisedName) =>
        (!string.IsNullOrWhiteSpace(rawName) && rawName.StartsWith("CMDR ", StringComparison.OrdinalIgnoreCase)) ||
        (!string.IsNullOrWhiteSpace(localisedName) && localisedName.StartsWith("CMDR ", StringComparison.OrdinalIgnoreCase));

    private static string TrimBounded(string? text, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";
        string t = text.Trim();
        return t.Length > maxLen ? t[..maxLen] : t;
    }

    private static string UnescapeCsvPrefix(string cell)
    {
        string trimmed = cell.Trim();
        if (trimmed.StartsWith("'", StringComparison.Ordinal) &&
            trimmed.Length >= 2 &&
            trimmed[1] is '=' or '+' or '-' or '@')
        {
            return trimmed[1..];
        }
        return trimmed;
    }

    private static string[] SplitCsvLine(string line)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else if (c == '"')
                {
                    inQuotes = false;
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == ',')
            {
                result.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }
        result.Add(current.ToString());
        return result.ToArray();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        try { _saveTimer.Dispose(); } catch { }
        FlushPendingSave();
    }
}
