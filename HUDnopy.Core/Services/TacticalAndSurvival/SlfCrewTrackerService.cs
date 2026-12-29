// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/TacticalAndSurvival/SlfCrewTrackerService.cs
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
    private const long MaxFileBytes = 2L * 1024 * 1024;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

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

    private readonly record struct ParsedCrewEvent(
        DateTimeOffset TimestampUtc,
        string EventType,
        long? CrewId,
        string? Name,
        int? Rank,
        string? Role,
        long? WageAmount,
        bool PlayerControlled);

    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Func<string>? _getLanguage;
    private readonly Lock _syncLock = new();
    private readonly Lock _ioLock = new();
    private readonly Dictionary<long, SlfCrewRecord> _crew = new();
    private readonly HashSet<string> _seenWageKeys = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenWageOrder = new();

    private sealed record CachedSlfSnapshot(
        long Version,
        IReadOnlyList<ShipModuleItem>? ModulesRef,
        int ModulesCount,
        string Lang,
        bool HideCredits,
        SlfCrewSnapshot Snapshot);

    private string _storagePath;
    private bool _undockWithoutPilotWarning;
    private long _commanderGeneration;
    private long _stateVersion;
    private CachedSlfSnapshot? _cachedSnapshot;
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
            if (mod is null)
                continue;
            string item = mod.Item ?? "";
            string disp = mod.DisplayName ?? "";
            if (item.Contains("fighterbay", StringComparison.OrdinalIgnoreCase) ||
                item.Contains("fighter_bay", StringComparison.OrdinalIgnoreCase) ||
                disp.Contains("Fighter Hangar", StringComparison.OrdinalIgnoreCase))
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
        lock (_syncLock)
        {
            if (string.Equals(_storagePath, targetPath, PathComparison))
                return;
        }

        lock (_ioLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            bool exists = File.Exists(targetPath);
            PersistedState? loaded = exists ? ReadFromDiskLocked(targetPath) : null;
            string? jsonToAdopt = null;
            lock (_syncLock)
            {
                if (string.Equals(_storagePath, targetPath, PathComparison))
                    return;

                _storagePath = targetPath;
                _commanderGeneration++;
                _undockWithoutPilotWarning = false;

                if (loaded is not null)
                {
                    RestorePersistedLocked(loaded);
                }
                else if (isInitialAdoption && !exists)
                {
                    if (_crew.Count > 0)
                        jsonToAdopt = SerializeLocked();
                }
                else
                {
                    _crew.Clear();
                    _seenWageKeys.Clear();
                    _seenWageOrder.Clear();
                }
                Interlocked.Increment(ref _stateVersion);
            }

            if (jsonToAdopt is not null)
            {
                try { JournalEventHelpers.AtomicWriteUtf8File(targetPath, jsonToAdopt); }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("SlfCrew", $"Failed adopting SLF state: {ex.Message}"); }
            }
        }

        PublishChanged();
    }

    public async Task<SlfCrewSnapshot> AuditHistoricalJournalsAsync(
        string? journalFolder,
        string? commanderFidFilter = null,
        int maxFiles = 400,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(journalFolder))
            return GetSnapshot();

        long gen;
        string expectedPath;
        lock (_syncLock)
        {
            gen = _commanderGeneration;
            expectedPath = _storagePath;
        }

        string fidNorm = CommanderProfileService.SanitizeFid(commanderFidFilter ?? "");

        var parsedEvents = await Task.Run(() =>
        {
            var collected = new List<ParsedCrewEvent>();
            // EnumerateAllJournals returns entries newest-first; cap to the newest maxFiles before chronological replay.
            var entries = JournalArchiverService.EnumerateAllJournals(journalFolder, includeArchives: true)
                .Take(Math.Clamp(maxFiles, 1, 1000))
                .OrderBy(static e => e.LastWriteUtc)
                .ThenBy(static e => e.FileName, Comparer<string>.Create(EliteFileWatcherService.CompareJournalFileRecency))
                .ToList();

            var sessionFids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                string sessionPrefix = JournalArchiverService.GetJournalSessionPrefix(entry.FileName);
                bool fidChecked = string.IsNullOrEmpty(fidNorm);
                bool fidMatches = fidChecked;

                if (!fidChecked && sessionFids.TryGetValue(sessionPrefix, out string? inheritedFid))
                {
                    fidChecked = true;
                    fidMatches = string.Equals(inheritedFid, fidNorm, StringComparison.OrdinalIgnoreCase);
                    if (!fidMatches)
                        continue;
                }

                try
                {
                    foreach (string line in JournalArchiverService.ReadJournalLines(entry, ct))
                    {
                        if (string.IsNullOrWhiteSpace(line))
                            continue;

                        bool hasCrew = line.Contains("\"Crew", StringComparison.Ordinal) ||
                                       line.Contains("\"NpcCrew", StringComparison.Ordinal) ||
                                       line.Contains("\"LaunchFighter", StringComparison.Ordinal) ||
                                       line.Contains("\"FighterDestroyed", StringComparison.Ordinal);
                        bool hasFidMarker = line.Contains("\"LoadGame\"", StringComparison.Ordinal) ||
                                            line.Contains("\"Commander\"", StringComparison.Ordinal);
                        if (!hasCrew && !hasFidMarker)
                            continue;

                        try
                        {
                            using var doc = JsonDocument.Parse(line);
                            var root = doc.RootElement;
                            if (root.ValueKind != JsonValueKind.Object)
                                continue;
                            string evt = JsonElementExtensions.GetStr(root, "event") ?? "";
                            if (string.Equals(evt, "Commander", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(evt, "LoadGame", StringComparison.OrdinalIgnoreCase))
                            {
                                string norm = CommanderProfileService.SanitizeFid(JsonElementExtensions.GetStr(root, "FID") ?? "");
                                if (!string.IsNullOrEmpty(norm))
                                {
                                    sessionFids[sessionPrefix] = norm;
                                    if (!string.IsNullOrEmpty(fidNorm))
                                    {
                                        fidChecked = true;
                                        fidMatches = string.Equals(norm, fidNorm, StringComparison.OrdinalIgnoreCase);
                                        if (!fidMatches)
                                            break;
                                    }
                                }
                                continue;
                            }

                            if (!string.IsNullOrEmpty(fidNorm) && !fidMatches)
                                continue;

                            if (IsCrewAuditEvent(evt))
                            {
                                DateTimeOffset ts = DateTimeOffset.TryParse(
                                    JsonElementExtensions.GetStr(root, "timestamp"),
                                    CultureInfo.InvariantCulture,
                                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                                    out var parsedTs)
                                    ? parsedTs
                                    : entry.LastWriteUtc;
                                collected.Add(ExtractParsedCrewEvent(evt, root, ts));
                            }
                        }
                        catch
                        {
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppDiagnosticsLogger.Warn("SlfCrew", $"Skipped unreadable journal '{entry.FileName}': {ex.Message}");
                }
            }

            return collected.OrderBy(static e => e.TimestampUtc).ToList();
        }, ct).ConfigureAwait(false);

        bool anyChanged = false;
        lock (_ioLock)
        {
            string? jsonToWrite = null;
            string? pathToWrite = null;
            lock (_syncLock)
            {
                if (gen != _commanderGeneration || !string.Equals(_storagePath, expectedPath, PathComparison) || Volatile.Read(ref _disposed) != 0)
                    return GetSnapshot();

                foreach (var parsed in parsedEvents)
                {
                    if (ApplyParsedCrewEventLocked(parsed))
                        anyChanged = true;
                }

                if (anyChanged)
                {
                    Interlocked.Increment(ref _stateVersion);
                    jsonToWrite = SerializeLocked();
                    pathToWrite = _storagePath;
                }
            }

            if (anyChanged && jsonToWrite is not null && pathToWrite is not null)
                WriteToDiskLocked(pathToWrite, jsonToWrite);
        }

        var snap = GetSnapshot();
        if (anyChanged)
            PublishChanged();
        return snap;
    }

    public SlfCrewSnapshot GetSnapshot(string? language = null, bool hideCredits = false)
    {
        string lang = !string.IsNullOrWhiteSpace(language) ? language : (_getLanguage?.Invoke() ?? "en-GB");
        var modules = _fileWatcher.State.ShipModules;
        int modCount = modules?.Count ?? 0;
        long curVer = Volatile.Read(ref _stateVersion);
        var cached = Volatile.Read(ref _cachedSnapshot);
        if (cached is not null &&
            cached.Version == curVer &&
            ReferenceEquals(cached.ModulesRef, modules) &&
            cached.ModulesCount == modCount &&
            cached.HideCredits == hideCredits &&
            string.Equals(cached.Lang, lang, StringComparison.Ordinal))
        {
            return cached.Snapshot;
        }

        var ops = OperationsTranslations.ForLanguage(lang);
        bool hasHangar = HasFighterHangar(_fileWatcher.State);

        List<SlfCrewRecord> copy;
        bool undockWarning;
        long lockedVer;
        lock (_syncLock)
        {
            copy = _crew.Values.ToList();
            undockWarning = _undockWithoutPilotWarning;
            lockedVer = Volatile.Read(ref _stateVersion);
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
                long wages = hideCredits ? 0 : c.TotalWagesPaid;
                string wagesText = hideCredits
                    ? StreamerPrivacyService.RedactedTag
                    : string.Create(CultureInfo.InvariantCulture, $"{c.TotalWagesPaid:N0} CR");
                return new SlfCrewMemberRow(
                    c.CrewId,
                    string.IsNullOrWhiteSpace(c.Name) ? $"Crew #{c.CrewId}" : c.Name,
                    rankName,
                    c.RankIndex,
                    status,
                    c.IsActive && !c.IsFired,
                    c.IsFired,
                    wages,
                    wagesText,
                    c.FighterLaunches,
                    c.FighterLosses,
                    c.LastSeenUtc);
            })
            .ToList();

        bool hasActivePilot = rows.Any(static r => r.IsActive);
        long totalWages = 0;
        if (!hideCredits)
        {
            foreach (var r in rows)
                totalWages = JournalEventHelpers.SaturatingAdd(totalWages, r.TotalWagesPaid, 0, 0);
        }
        string wagesDisplay = hideCredits
            ? StreamerPrivacyService.RedactedTag
            : string.Create(CultureInfo.InvariantCulture, $"{totalWages:N0} CR");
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

        var snap = new SlfCrewSnapshot(
            hasHangar,
            hasActivePilot,
            activeWarning,
            warningBanner,
            totalWages,
            wagesDisplay,
            summary,
            rows.Count,
            rows);
        Volatile.Write(ref _cachedSnapshot, new CachedSlfSnapshot(lockedVer, modules, modCount, lang, hideCredits, snap));
        return snap;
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
                    Interlocked.Increment(ref _stateVersion);
                    cleared = true;
                }
            }
            if (cleared)
                PublishChanged();
            return;
        }

        if (string.Equals(evt, "Undocked", StringComparison.OrdinalIgnoreCase))
        {
            bool hasHangar = HasFighterHangar(_fileWatcher.State);
            bool triggered = false;
            lock (_syncLock)
            {
                bool hasActive = _crew.Values.Any(static c => c.IsActive && !c.IsFired);
                if (hasHangar && !hasActive)
                {
                    _undockWithoutPilotWarning = true;
                    Interlocked.Increment(ref _stateVersion);
                    triggered = true;
                }
            }

            if (triggered)
            {
                string lang = _getLanguage?.Invoke() ?? "en-GB";
                var ops = OperationsTranslations.ForLanguage(lang);
                string warnMsg = ops.TryGetValue("slfCrewNoPilotWarning", out var w)
                    ? w
                    : "Fighter Hangar installed with NO active NPC crew pilot assigned!";
                PublishUndockWarning(warnMsg);
                PublishChanged();
            }
            return;
        }

        if (!IsCrewAuditEvent(evt))
            return;

        bool changed = false;
        lock (_ioLock)
        {
            string? jsonToWrite = null;
            string? pathToWrite = null;
            lock (_syncLock)
            {
                changed = ApplyCrewEventLocked(evt, ev.Data, ts);
                if (changed)
                {
                    if (_crew.Values.Any(static c => c.IsActive && !c.IsFired))
                        _undockWithoutPilotWarning = false;
                    Interlocked.Increment(ref _stateVersion);
                    jsonToWrite = SerializeLocked();
                    pathToWrite = _storagePath;
                }
            }

            if (changed && jsonToWrite is not null && pathToWrite is not null)
                WriteToDiskLocked(pathToWrite, jsonToWrite);
        }

        if (changed)
            PublishChanged();
    }

    private static bool IsCrewAuditEvent(string evt) =>
        evt is "CrewHire" or "CrewAssign" or "CrewFire" or "NpcCrewPaidWage" or "NpcCrewRank" or "LaunchFighter" or "FighterDestroyed";

    private bool TrackDedupKeyLocked(string key)
    {
        if (!_seenWageKeys.Add(key))
            return false;
        _seenWageOrder.Enqueue(key);
        while (_seenWageOrder.Count > MaxWageDedupKeys)
        {
            if (_seenWageOrder.TryDequeue(out var oldest))
                _seenWageKeys.Remove(oldest);
        }
        return true;
    }

    private static ParsedCrewEvent ExtractParsedCrewEvent(string evt, JsonElement data, DateTimeOffset tsUtc) => evt switch
    {
        "CrewHire" => new ParsedCrewEvent(tsUtc, evt, JsonElementExtensions.GetLong(data, "CrewID"), JsonElementExtensions.GetStr(data, "Name"), JsonElementExtensions.GetInt(data, "CombatRank"), null, null, false),
        "CrewAssign" => new ParsedCrewEvent(tsUtc, evt, JsonElementExtensions.GetLong(data, "CrewID"), JsonElementExtensions.GetStr(data, "Name"), null, JsonElementExtensions.GetStr(data, "Role") ?? "", null, false),
        "CrewFire" => new ParsedCrewEvent(tsUtc, evt, JsonElementExtensions.GetLong(data, "CrewID"), JsonElementExtensions.GetStr(data, "Name"), null, null, null, false),
        "NpcCrewPaidWage" => new ParsedCrewEvent(tsUtc, evt, JsonElementExtensions.GetLong(data, "NpcCrewId"), JsonElementExtensions.GetStr(data, "NpcCrewName"), null, null, JsonElementExtensions.GetLong(data, "Amount"), false),
        "NpcCrewRank" => new ParsedCrewEvent(tsUtc, evt, JsonElementExtensions.GetLong(data, "NpcCrewId"), JsonElementExtensions.GetStr(data, "NpcCrewName"), JsonElementExtensions.GetInt(data, "RankCombat"), null, null, false),
        "LaunchFighter" => new ParsedCrewEvent(tsUtc, evt, null, null, null, null, null, data.TryGetProperty("PlayerControlled", out var pcProp) && pcProp.ValueKind == JsonValueKind.True),
        _ => new ParsedCrewEvent(tsUtc, evt, null, null, null, null, null, false)
    };

    private bool ApplyCrewEventLocked(string evt, JsonElement data, DateTimeOffset tsUtc)
    {
        if (data.ValueKind != JsonValueKind.Object)
            return false;
        return ApplyParsedCrewEventLocked(ExtractParsedCrewEvent(evt, data, tsUtc));
    }

    private bool ApplyParsedCrewEventLocked(ParsedCrewEvent ev)
    {
        var tsUtc = ev.TimestampUtc;
        switch (ev.EventType)
        {
            case "CrewHire":
                if (ev.CrewId is long hireId)
                {
                    var rec = GetOrCreateCrewLocked(hireId, ev.Name, tsUtc);
                    if (tsUtc >= rec.LastSeenUtc)
                    {
                        if (ev.Rank is int hireRank)
                            rec.RankIndex = Math.Clamp(hireRank, 0, CombatRanks.Length - 1);
                        rec.IsFired = false;
                        rec.LastSeenUtc = tsUtc;
                    }
                    return true;
                }
                return false;

            case "CrewAssign":
                if (ev.CrewId is long assignId)
                {
                    var rec = GetOrCreateCrewLocked(assignId, ev.Name, tsUtc);
                    if (tsUtc >= rec.LastSeenUtc)
                    {
                        string role = ev.Role ?? "";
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
                    }
                    return true;
                }
                return false;

            case "CrewFire":
                if (ev.CrewId is long fireId)
                {
                    var rec = GetOrCreateCrewLocked(fireId, ev.Name, tsUtc);
                    if (tsUtc >= rec.LastSeenUtc)
                    {
                        rec.IsFired = true;
                        rec.IsActive = false;
                        rec.LastSeenUtc = tsUtc;
                    }
                    return true;
                }
                return false;

            case "NpcCrewPaidWage":
                if (ev.CrewId is long wageCrewId &&
                    ev.WageAmount is long wageAmount &&
                    wageAmount > 0)
                {
                    string wageKey = string.Create(CultureInfo.InvariantCulture, $"{tsUtc:O}|{wageCrewId}|{wageAmount}");
                    if (!TrackDedupKeyLocked(wageKey))
                        return false;

                    var rec = GetOrCreateCrewLocked(wageCrewId, ev.Name, tsUtc);
                    rec.TotalWagesPaid = JournalEventHelpers.SaturatingAdd(rec.TotalWagesPaid, wageAmount, 0, 0);
                    if (tsUtc > rec.LastSeenUtc)
                        rec.LastSeenUtc = tsUtc;
                    return true;
                }
                return false;

            case "NpcCrewRank":
                if (ev.CrewId is long rankCrewId &&
                    ev.Rank is int rankCombat)
                {
                    var rec = GetOrCreateCrewLocked(rankCrewId, ev.Name, tsUtc);
                    if (tsUtc >= rec.LastSeenUtc)
                    {
                        rec.RankIndex = Math.Clamp(rankCombat, 0, CombatRanks.Length - 1);
                        rec.LastSeenUtc = tsUtc;
                    }
                    return true;
                }
                return false;

            case "LaunchFighter":
                if (!ev.PlayerControlled)
                {
                    var active = _crew.Values.FirstOrDefault(static c => c.IsActive && !c.IsFired);
                    if (active is not null)
                    {
                        string launchKey = string.Create(CultureInfo.InvariantCulture, $"LF|{tsUtc:O}|{active.CrewId}");
                        if (!TrackDedupKeyLocked(launchKey))
                            return false;
                        active.FighterLaunches++;
                        if (tsUtc > active.LastSeenUtc)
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
                        string lossKey = string.Create(CultureInfo.InvariantCulture, $"FD|{tsUtc:O}|{active.CrewId}");
                        if (!TrackDedupKeyLocked(lossKey))
                            return false;
                        active.FighterLosses++;
                        if (tsUtc > active.LastSeenUtc)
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

    private void RestorePersistedLocked(PersistedState state)
    {
        _crew.Clear();
        _seenWageKeys.Clear();
        _seenWageOrder.Clear();
        if (state.Crew is not null)
        {
            foreach (var kv in state.Crew)
            {
                if (kv.Value is null)
                    continue;
                kv.Value.CrewId = kv.Key;
                kv.Value.Name ??= "";
                kv.Value.RankIndex = Math.Clamp(kv.Value.RankIndex, 0, CombatRanks.Length - 1);
                kv.Value.TotalWagesPaid = Math.Max(0, kv.Value.TotalWagesPaid);
                kv.Value.FighterLaunches = Math.Max(0, kv.Value.FighterLaunches);
                kv.Value.FighterLosses = Math.Max(0, kv.Value.FighterLosses);
                _crew[kv.Key] = kv.Value;
            }
        }
        if (state.SeenWageKeys is not null)
        {
            foreach (var k in state.SeenWageKeys.Take(MaxWageDedupKeys))
            {
                if (!string.IsNullOrWhiteSpace(k) && _seenWageKeys.Add(k))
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
                RestorePersistedLocked(loaded);
                Interlocked.Increment(ref _stateVersion);
            }
        }
    }

    private static PersistedState? ReadFromDiskLocked(string path)
    {
        try
        {
            if (!File.Exists(path) || JournalEventHelpers.HasReparsePointInPath(path))
                return null;
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > MaxFileBytes)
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

    private static void WriteToDiskLocked(string path, string json)
    {
        try { JournalEventHelpers.AtomicWriteUtf8File(path, json); }
        catch (Exception ex) { AppDiagnosticsLogger.Warn("SlfCrew", $"Failed saving '{path}': {ex.Message}"); }
    }

    private void PublishChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(Changed))
        {
            try { handler(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("SlfCrew", $"Changed subscriber failed: {ex.Message}"); }
        }
    }

    private void PublishUndockWarning(string warnMsg)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(UndockWithoutPilotDetected))
        {
            try { handler(warnMsg); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("SlfCrew", $"UndockWarning subscriber failed: {ex.Message}"); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
    }
}
