// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/TacticalAndSurvival/SlfCrewTrackerService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Tracks NPC SLF crew wages, combat rank progress, launches, and
//              alerts if undocking with a Fighter Hangar and no active pilot.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Audits NPC Ship-Launched Fighter (SLF) crew historical wages across live and ZIP-archived journals,
/// tracks Elite rank progress, and raises a safety alert when undocking with an empty fighter hangar.
/// </summary>
public sealed class SlfCrewTrackerService : ICommanderScopedService, IDisposable
{
    public const string FileName = "slf-crew.json";
    private const int MaxWageDedupKeys = 50000;

    private static readonly string[] CombatRanks =
    [
        "Harmless", "Mostly Harmless", "Novice", "Competent",
        "Expert", "Master", "Dangerous", "Deadly", "Elite"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private sealed class PersistedState
    {
        public Dictionary<long, SlfCrewRecord> Crew { get; set; } = new();
        public List<string> SeenWageKeys { get; set; } = new();
    }

    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Func<string>? _getLanguage;
    private readonly Lock _syncLock = new();
    private readonly Lock _ioLock = new();
    private readonly Dictionary<long, SlfCrewRecord> _crew = new();
    private readonly HashSet<string> _seenWageKeys = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenWageOrder = new();

    private string _storagePath;
    private bool _undockWithoutPilotWarning;
    private int _disposed;

    /// <summary>Raised outside locks whenever SLF crew records or warning state changes.</summary>
    public event Action? Changed;

    /// <summary>Raised outside locks when undocking with a Fighter Hangar installed and zero active NPC pilots.</summary>
    public event Action<string>? UndockWithoutPilotDetected;

    public SlfCrewTrackerService(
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

    public static bool HasFighterHangar(ShipState? state)
    {
        if (state?.ShipModules is null || state.ShipModules.Count == 0)
            return false;
        foreach (var mod in state.ShipModules)
        {
            if (mod.Item.Contains("fighterbay", StringComparison.OrdinalIgnoreCase) ||
                mod.Item.Contains("fighter_bay", StringComparison.OrdinalIgnoreCase) ||
                mod.DisplayName.Contains("Fighter Hangar", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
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
            PersistedState? loaded = File.Exists(targetPath) ? ReadFromDisk(targetPath) : null;
            lock (_syncLock)
            {
                _storagePath = targetPath;
                _undockWithoutPilotWarning = false;

                if (loaded is not null)
                {
                    RestorePersistedLocked(loaded);
                }
                else if (isInitialAdoption && _crew.Count > 0)
                {
                    jsonToAdopt = SerializeLocked();
                }
                else if (!isInitialAdoption)
                {
                    _crew.Clear();
                    _seenWageKeys.Clear();
                    _seenWageOrder.Clear();
                }
            }

            if (jsonToAdopt is not null)
            {
                try { JournalEventHelpers.AtomicWriteUtf8File(targetPath, jsonToAdopt); }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("SlfCrew", $"Failed adopting SLF state: {ex.Message}"); }
            }
        }

        Changed?.Invoke();
    }

    public async Task<SlfCrewSnapshot> AuditHistoricalJournalsAsync(
        string? journalFolder,
        string? commanderFidFilter = null,
        int maxFiles = 400,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(journalFolder))
            return GetSnapshot();

        var parsedEvents = await Task.Run(() =>
        {
            var collected = new List<(DateTimeOffset TimestampUtc, string EventType, string RawLine)>();
            // EnumerateAllJournals returns entries newest-first; cap to the newest maxFiles before chronological replay.
            var entries = JournalArchiverService.EnumerateAllJournals(journalFolder, includeArchives: true)
                .Take(Math.Clamp(maxFiles, 1, 1000))
                .OrderBy(static e => e.LastWriteUtc)
                .ToList();

            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(commanderFidFilter) &&
                    JournalArchiverService.TryReadJournalHeader(entry, out string headerFid, out _, out _, out _) &&
                    !string.IsNullOrWhiteSpace(headerFid) &&
                    !string.Equals(headerFid, commanderFidFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string? fileFid = null;
                foreach (string line in JournalArchiverService.ReadJournalLines(entry, ct))
                {
                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    if (!line.Contains("\"Crew", StringComparison.Ordinal) &&
                        !line.Contains("\"NpcCrew", StringComparison.Ordinal) &&
                        !line.Contains("\"LaunchFighter", StringComparison.Ordinal) &&
                        !line.Contains("\"FighterDestroyed", StringComparison.Ordinal) &&
                        !line.Contains("\"LoadGame\"", StringComparison.Ordinal) &&
                        !line.Contains("\"Commander\"", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        string evt = JsonElementExtensions.GetStr(root, "event") ?? "";
                        if (evt is "Commander" or "LoadGame")
                        {
                            fileFid = JsonElementExtensions.GetStr(root, "FID") ?? fileFid;
                            continue;
                        }
                        if (!string.IsNullOrWhiteSpace(commanderFidFilter) &&
                            !string.IsNullOrWhiteSpace(fileFid) &&
                            !string.Equals(fileFid, commanderFidFilter, StringComparison.OrdinalIgnoreCase))
                        {
                            break;
                        }
                        if (IsCrewAuditEvent(evt))
                        {
                            DateTimeOffset ts = DateTimeOffset.TryParse(
                                JsonElementExtensions.GetStr(root, "timestamp"),
                                CultureInfo.InvariantCulture,
                                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                                out var parsedTs)
                                ? parsedTs
                                : entry.LastWriteUtc;
                            collected.Add((ts, evt, line));
                        }
                    }
                    catch
                    {
                    }
                }
            }

            return collected.OrderBy(static e => e.TimestampUtc).ToList();
        }, ct).ConfigureAwait(false);

        bool anyChanged = false;
        string? jsonToWrite = null;
        string? pathToWrite = null;

        lock (_syncLock)
        {
            foreach (var (tsUtc, evt, rawLine) in parsedEvents)
            {
                try
                {
                    using var doc = JsonDocument.Parse(rawLine);
                    if (ApplyCrewEventLocked(evt, doc.RootElement, tsUtc))
                        anyChanged = true;
                }
                catch
                {
                }
            }

            if (anyChanged)
            {
                jsonToWrite = SerializeLocked();
                pathToWrite = _storagePath;
            }
        }

        if (anyChanged && jsonToWrite is not null && pathToWrite is not null)
            WriteToDisk(pathToWrite, jsonToWrite);

        var snap = GetSnapshot();
        if (anyChanged)
            Changed?.Invoke();
        return snap;
    }

    public SlfCrewSnapshot GetSnapshot(string? language = null)
    {
        string lang = !string.IsNullOrWhiteSpace(language) ? language : (_getLanguage?.Invoke() ?? "en-GB");
        var ops = OperationsTranslations.ForLanguage(lang);
        bool hasHangar = HasFighterHangar(_fileWatcher.State);

        List<SlfCrewRecord> copy;
        bool undockWarning;
        lock (_syncLock)
        {
            copy = _crew.Values.ToList();
            undockWarning = _undockWithoutPilotWarning;
        }

        var rows = copy
            .OrderByDescending(static c => c.IsActive && !c.IsFired)
            .ThenBy(static c => c.IsFired ? 1 : 0)
            .ThenByDescending(static c => c.TotalWagesPaid)
            .Select(c =>
            {
                string rankName = CombatRanks[Math.Clamp(c.RankIndex, 0, CombatRanks.Length - 1)];
                string status = c.IsFired
                    ? "Fired"
                    : (c.IsActive ? "Active" : "Inactive");
                return new SlfCrewMemberRow(
                    c.CrewId,
                    string.IsNullOrWhiteSpace(c.Name) ? $"Crew #{c.CrewId}" : c.Name,
                    rankName,
                    c.RankIndex,
                    status,
                    c.IsActive && !c.IsFired,
                    c.IsFired,
                    c.TotalWagesPaid,
                    $"{c.TotalWagesPaid:N0} CR",
                    c.FighterLaunches,
                    c.FighterLosses,
                    c.LastSeenUtc);
            })
            .ToList();

        bool hasActivePilot = rows.Any(static r => r.IsActive);
        long totalWages = rows.Sum(static r => r.TotalWagesPaid);
        string wagesDisplay = $"{totalWages:N0} CR";
        bool activeWarning = undockWarning && hasHangar && !hasActivePilot;
        string warningBanner = activeWarning
            ? (ops.TryGetValue("slfCrewNoPilotWarning", out var warnTxt)
                ? warnTxt
                : "Fighter Hangar installed with NO active NPC crew pilot assigned!")
            : "";

        string summary;
        if (rows.Count == 0)
        {
            summary = ops.TryGetValue("slfCrewEmpty", out var eTxt) ? eTxt : "No NPC crew recorded yet.";
        }
        else
        {
            var active = rows.FirstOrDefault(static r => r.IsActive);
            string activeDesc = active is not null ? $"{active.Name} ({active.RankName})" : "None";
            string fmt = ops.TryGetValue("slfCrewSummaryFmt", out var sFmt)
                ? sFmt
                : "Active: {0} · Lifetime wages: {1}";
            summary = string.Format(CultureInfo.InvariantCulture, fmt, activeDesc, wagesDisplay);
        }

        return new SlfCrewSnapshot(
            hasHangar,
            hasActivePilot,
            activeWarning,
            warningBanner,
            totalWages,
            wagesDisplay,
            summary,
            rows.Count,
            rows);
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (Volatile.Read(ref _disposed) != 0 || ev.IsHistorical || ev.IsReplay || _fileWatcher.IsReplayMode)
            return;

        string evt = ev.EventType;
        var ts = ev.Timestamp == default ? DateTimeOffset.UtcNow : ev.Timestamp.ToUniversalTime();

        if (string.Equals(evt, "Docked", StringComparison.OrdinalIgnoreCase))
        {
            bool cleared = false;
            lock (_syncLock)
            {
                if (_undockWithoutPilotWarning)
                {
                    _undockWithoutPilotWarning = false;
                    cleared = true;
                }
            }
            if (cleared)
                Changed?.Invoke();
            return;
        }

        if (string.Equals(evt, "Undocked", StringComparison.OrdinalIgnoreCase))
        {
            bool hasHangar = HasFighterHangar(_fileWatcher.State);
            bool hasActive;
            lock (_syncLock)
                hasActive = _crew.Values.Any(static c => c.IsActive && !c.IsFired);

            if (hasHangar && !hasActive)
            {
                lock (_syncLock)
                    _undockWithoutPilotWarning = true;
                string lang = _getLanguage?.Invoke() ?? "en-GB";
                var ops = OperationsTranslations.ForLanguage(lang);
                string warnMsg = ops.TryGetValue("slfCrewNoPilotWarning", out var w)
                    ? w
                    : "Fighter Hangar installed with NO active NPC crew pilot assigned!";
                UndockWithoutPilotDetected?.Invoke(warnMsg);
                Changed?.Invoke();
            }
            return;
        }

        if (!IsCrewAuditEvent(evt))
            return;

        bool changed;
        string? jsonToWrite = null;
        string? pathToWrite = null;
        lock (_syncLock)
        {
            changed = ApplyCrewEventLocked(evt, ev.Data, ts);
            if (changed)
            {
                if (_crew.Values.Any(static c => c.IsActive && !c.IsFired))
                    _undockWithoutPilotWarning = false;
                jsonToWrite = SerializeLocked();
                pathToWrite = _storagePath;
            }
        }

        if (changed && jsonToWrite is not null && pathToWrite is not null)
        {
            WriteToDisk(pathToWrite, jsonToWrite);
            Changed?.Invoke();
        }
    }

    private static bool IsCrewAuditEvent(string evt) =>
        evt is "CrewHire" or "CrewAssign" or "CrewFire" or "NpcCrewPaidWage" or "NpcCrewRank" or "LaunchFighter" or "FighterDestroyed";

    private bool ApplyCrewEventLocked(string evt, JsonElement data, DateTimeOffset tsUtc)
    {
        switch (evt)
        {
            case "CrewHire":
                if (TryGetLong(data, "CrewID", out long hireId))
                {
                    var rec = GetOrCreateCrewLocked(hireId, JsonElementExtensions.GetStr(data, "Name"), tsUtc);
                    if (TryGetInt(data, "CombatRank", out int hireRank))
                        rec.RankIndex = Math.Clamp(hireRank, 0, CombatRanks.Length - 1);
                    rec.IsFired = false;
                    rec.LastSeenUtc = tsUtc;
                    return true;
                }
                return false;

            case "CrewAssign":
                if (TryGetLong(data, "CrewID", out long assignId))
                {
                    var rec = GetOrCreateCrewLocked(assignId, JsonElementExtensions.GetStr(data, "Name"), tsUtc);
                    string role = JsonElementExtensions.GetStr(data, "Role") ?? "";
                    if (role.Equals("Active", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var other in _crew.Values)
                            other.IsActive = false;
                        rec.IsActive = true;
                        rec.IsFired = false;
                    }
                    else
                    {
                        rec.IsActive = false;
                    }
                    rec.LastSeenUtc = tsUtc;
                    return true;
                }
                return false;

            case "CrewFire":
                if (TryGetLong(data, "CrewID", out long fireId))
                {
                    var rec = GetOrCreateCrewLocked(fireId, JsonElementExtensions.GetStr(data, "Name"), tsUtc);
                    rec.IsFired = true;
                    rec.IsActive = false;
                    rec.LastSeenUtc = tsUtc;
                    return true;
                }
                return false;

            case "NpcCrewPaidWage":
                if (TryGetLong(data, "NpcCrewId", out long wageCrewId) &&
                    TryGetLong(data, "Amount", out long wageAmount) &&
                    wageAmount > 0)
                {
                    string wageKey = $"{tsUtc:O}|{wageCrewId}|{wageAmount}";
                    if (!_seenWageKeys.Add(wageKey))
                        return false;
                    _seenWageOrder.Enqueue(wageKey);
                    while (_seenWageOrder.Count > MaxWageDedupKeys)
                    {
                        if (_seenWageOrder.TryDequeue(out var oldest))
                            _seenWageKeys.Remove(oldest);
                    }

                    var rec = GetOrCreateCrewLocked(wageCrewId, JsonElementExtensions.GetStr(data, "NpcCrewName"), tsUtc);
                    rec.TotalWagesPaid += wageAmount;
                    rec.LastSeenUtc = tsUtc;
                    return true;
                }
                return false;

            case "NpcCrewRank":
                if (TryGetLong(data, "NpcCrewId", out long rankCrewId) &&
                    TryGetInt(data, "RankCombat", out int rankCombat))
                {
                    var rec = GetOrCreateCrewLocked(rankCrewId, JsonElementExtensions.GetStr(data, "NpcCrewName"), tsUtc);
                    rec.RankIndex = Math.Clamp(rankCombat, 0, CombatRanks.Length - 1);
                    rec.LastSeenUtc = tsUtc;
                    return true;
                }
                return false;

            case "LaunchFighter":
                bool playerControlled = data.TryGetProperty("PlayerControlled", out var pcProp) && pcProp.ValueKind == JsonValueKind.True;
                if (!playerControlled)
                {
                    var active = _crew.Values.FirstOrDefault(static c => c.IsActive && !c.IsFired);
                    if (active is not null)
                    {
                        active.FighterLaunches++;
                        active.LastSeenUtc = tsUtc;
                        return true;
                    }
                }
                return false;

            case "FighterDestroyed":
                {
                    var active = _crew.Values.FirstOrDefault(static c => c.IsActive && !c.IsFired);
                    if (active is not null)
                    {
                        active.FighterLosses++;
                        active.LastSeenUtc = tsUtc;
                        return true;
                    }
                    return false;
                }

            default:
                return false;
        }
    }

    private SlfCrewRecord GetOrCreateCrewLocked(long crewId, string? name, DateTimeOffset tsUtc)
    {
        if (!_crew.TryGetValue(crewId, out var rec))
        {
            rec = new SlfCrewRecord { CrewId = crewId, LastSeenUtc = tsUtc };
            _crew[crewId] = rec;
        }
        if (!string.IsNullOrWhiteSpace(name))
            rec.Name = name.Trim();
        return rec;
    }

    private static bool TryGetLong(JsonElement data, string prop, out long value)
    {
        value = 0;
        return data.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out value);
    }

    private static bool TryGetInt(JsonElement data, string prop, out int value)
    {
        value = 0;
        return data.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value);
    }

    private void RestorePersistedLocked(PersistedState state)
    {
        _crew.Clear();
        _seenWageKeys.Clear();
        _seenWageOrder.Clear();
        if (state.Crew is not null)
        {
            foreach (var kv in state.Crew)
                _crew[kv.Key] = kv.Value;
        }
        if (state.SeenWageKeys is not null)
        {
            foreach (var k in state.SeenWageKeys.Take(MaxWageDedupKeys))
            {
                if (_seenWageKeys.Add(k))
                    _seenWageOrder.Enqueue(k);
            }
        }
    }

    private string SerializeLocked() =>
        JsonSerializer.Serialize(new PersistedState
        {
            Crew = new Dictionary<long, SlfCrewRecord>(_crew),
            SeenWageKeys = _seenWageOrder.ToList()
        }, JsonOptions);

    private void LoadFromDisk()
    {
        string path;
        lock (_syncLock)
            path = _storagePath;
        var loaded = ReadFromDisk(path);
        if (loaded is null)
            return;
        lock (_syncLock)
            RestorePersistedLocked(loaded);
    }

    private PersistedState? ReadFromDisk(string path)
    {
        lock (_ioLock)
        {
            try
            {
                if (!File.Exists(path))
                    return null;
                string json = File.ReadAllText(path);
                return JsonSerializer.Deserialize<PersistedState>(json, JsonOptions);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("SlfCrew", $"Failed reading '{path}': {ex.Message}");
                return null;
            }
        }
    }

    private void WriteToDisk(string path, string json)
    {
        lock (_ioLock)
        {
            try { JournalEventHelpers.AtomicWriteUtf8File(path, json); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("SlfCrew", $"Failed saving '{path}': {ex.Message}"); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
    }
}
