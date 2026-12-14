// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/TacticalAndSurvival/CombatPostMortemService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Maintains a 120-second rolling combat telemetry window and builds
//              persistent post-mortem summaries on ShieldState loss and Died.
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
/// Captures rolling combat telemetry (UnderAttack, ShieldState, HullDamage, HeatDamage, Died, Resurrect)
/// and produces persistent per-commander post-mortem summaries with shield timing, degraded module order,
/// and exact credit loss breakdown.
/// </summary>
public sealed class CombatPostMortemService : ICommanderScopedService, IDisposable
{
    public const string FileName = "combat-postmortem.json";
    public const int MaxTimelineEntries = 64;
    public const int MaxStoredReports = 12;
    public const double RollingWindowSeconds = 120.0;
    public const double DegradedModuleThresholdPercent = 85.0;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Func<string>? _getLanguage;
    private readonly Lock _syncLock = new();
    private readonly Lock _ioLock = new();

    private readonly List<CombatTimelineEntry> _buffer = new();
    private readonly List<CombatPostMortemReport> _reports = new();
    private readonly List<string> _degradedModulesOrder = new();

    private string _storagePath;
    private DateTimeOffset? _combatStartUtc;
    private DateTimeOffset? _shieldsDownUtc;
    private string _lastAttacker = "";
    private bool _hasActiveIncident;
    private bool _shieldWasUp = true;

    // Pre-death financial snapshot preserved in case Elite resets unsold data upon Died
    private long _lastKnownRebuyCredits;
    private long _lastKnownCartographyCredits;
    private long _lastKnownExobiologyCredits;
    private long _lastKnownBountiesCredits;
    private string _lastKnownSystem = "—";
    private string _lastKnownShipName = "—";
    private string _lastKnownShipType = "";
    private int _disposed;

    /// <summary>Raised outside locks whenever a post-mortem report or timeline entry changes.</summary>
    public event Action? Changed;

    public CombatPostMortemService(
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

    /// <summary>Isolates persisted post-mortem reports to a specific commander profile directory.</summary>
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
            List<CombatPostMortemReport>? loaded = File.Exists(targetPath) ? ReadFromDisk(targetPath) : null;
            lock (_syncLock)
            {
                _storagePath = targetPath;
                if (loaded is not null)
                {
                    _reports.Clear();
                    _reports.AddRange(loaded.Take(MaxStoredReports));
                }
                else if (isInitialAdoption && _reports.Count > 0)
                {
                    jsonToAdopt = JsonSerializer.Serialize(_reports, JsonOptions);
                }
                else if (!isInitialAdoption)
                {
                    _reports.Clear();
                }

                ResetTransientIncidentLocked();
            }

            if (jsonToAdopt is not null)
            {
                try { JournalEventHelpers.AtomicWriteUtf8File(targetPath, jsonToAdopt); }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("CombatPostMortem", $"Failed adopting history: {ex.Message}"); }
            }
        }

        Changed?.Invoke();
    }

    /// <summary>Clears all stored post-mortem reports and resets the active rolling combat window.</summary>
    public CombatPostMortemSnapshot ClearHistory()
    {
        string path;
        string json;
        lock (_syncLock)
        {
            _reports.Clear();
            ResetTransientIncidentLocked();
            path = _storagePath;
            json = JsonSerializer.Serialize(_reports, JsonOptions);
        }

        WriteToDisk(path, json);
        var snap = GetSnapshot();
        Changed?.Invoke();
        return snap;
    }

    /// <summary>Returns an immutable snapshot of post-mortem reports, optionally applying streamer privacy redaction.</summary>
    public CombatPostMortemSnapshot GetSnapshot(bool hideSensitiveLocation = false, string? language = null, bool hideTargetsAndCmdr = false)
    {
        string lang = !string.IsNullOrWhiteSpace(language) ? language : (_getLanguage?.Invoke() ?? "en-GB");
        var ops = OperationsTranslations.ForLanguage(lang);
        ShipState rawState = _fileWatcher.State;

        bool hasActive;
        int recentCount;
        List<CombatPostMortemReport> reportsCopy;
        lock (_syncLock)
        {
            hasActive = _hasActiveIncident;
            recentCount = _buffer.Count;
            reportsCopy = _reports.ToList();
        }

        if ((hideSensitiveLocation || hideTargetsAndCmdr) && reportsCopy.Count > 0)
        {
            reportsCopy = reportsCopy.Select(r => RedactReport(r, rawState, hideSensitiveLocation, hideTargetsAndCmdr)).ToList();
        }

        CombatPostMortemReport? latest = reportsCopy.Count > 0 ? reportsCopy[0] : null;
        string summary;
        if (latest is null)
        {
            summary = ops.TryGetValue("postMortemEmptySummary", out var emptyText)
                ? emptyText
                : "No combat post-mortem incidents recorded.";
        }
        else
        {
            string fmt = ops.TryGetValue("postMortemSummaryFmt", out var fText)
                ? fText
                : "{0}: {1} in {2} · Shield {3} · Loss {4}";
            summary = string.Format(
                CultureInfo.InvariantCulture,
                fmt,
                latest.Outcome,
                string.IsNullOrWhiteSpace(latest.PrimaryAttacker) ? "Unknown" : latest.PrimaryAttacker,
                latest.SystemName,
                latest.ShieldSurvivalDisplay,
                latest.LossDisplay);
        }

        return new CombatPostMortemSnapshot(
            HasReport: latest is not null,
            HasActiveIncident: hasActive,
            RecentEventsCount: recentCount,
            Summary: summary,
            LatestReport: latest,
            RecentReports: reportsCopy);
    }

    private void OnShipStateUpdated(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0 || state is null || _fileWatcher.IsReplayMode)
            return;

        lock (_syncLock)
        {
            if (state.ShipRebuyCost > 0)
                _lastKnownRebuyCredits = state.ShipRebuyCost;
            if (state.UnsoldCartographyCredits > 0 || state.HullHealth > 0.01)
                _lastKnownCartographyCredits = state.UnsoldCartographyCredits;
            if (state.UnsoldExobiologyCredits > 0 || state.HullHealth > 0.01)
                _lastKnownExobiologyCredits = state.UnsoldExobiologyCredits;
            if (state.CombatSession.PendingCredits > 0 || state.HullHealth > 0.01)
                _lastKnownBountiesCredits = state.CombatSession.PendingCredits;

            if (!string.IsNullOrWhiteSpace(state.CurrentSystem))
                _lastKnownSystem = state.CurrentSystem.Trim();
            if (!string.IsNullOrWhiteSpace(state.ShipName))
                _lastKnownShipName = state.ShipName.Trim();
            if (!string.IsNullOrWhiteSpace(state.ShipType))
                _lastKnownShipType = state.ShipType.Trim();

            if (_hasActiveIncident && state.ShipModules.Count > 0)
            {
                foreach (var mod in state.ShipModules)
                    TryRecordDegradedModuleLocked(mod);
            }
        }
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (Volatile.Read(ref _disposed) != 0 || ev.IsHistorical || ev.IsReplay || _fileWatcher.IsReplayMode)
            return;

        ShipState state = _fileWatcher.State;
        CombatPostMortemReport? createdOrUpdated = null;
        bool shouldSave = false;
        string? pathToSave = null;
        string? jsonToSave = null;

        switch (ev.EventType)
        {
            case "UnderAttack":
            {
                string target = JsonElementExtensions.GetStr(ev.Data, "Target") ?? "Hostile";
                lock (_syncLock)
                {
                    PruneBufferLocked(ev.Timestamp);
                    _hasActiveIncident = true;
                    _combatStartUtc ??= ev.Timestamp;
                    _lastAttacker = target;
                    AppendEntryLocked(new CombatTimelineEntry(ev.Timestamp, "UnderAttack", $"Under attack ({target})", target));
                }
                Changed?.Invoke();
                return;
            }
            case "ShieldState":
            {
                bool shieldsUp = ev.Data.TryGetProperty("ShieldsUp", out var su) &&
                                 (su.ValueKind == JsonValueKind.True || su.ValueKind == JsonValueKind.False) &&
                                 su.GetBoolean();
                lock (_syncLock)
                {
                    PruneBufferLocked(ev.Timestamp);
                    _hasActiveIncident = true;
                    _combatStartUtc ??= ev.Timestamp;
                    AppendEntryLocked(new CombatTimelineEntry(
                        ev.Timestamp,
                        "ShieldState",
                        shieldsUp ? "Shields restored" : "Shields offline!",
                        _lastAttacker,
                        shieldsUp ? 100.0 : 0.0));

                    if (!shieldsUp && _shieldWasUp)
                    {
                        _shieldWasUp = false;
                        _shieldsDownUtc ??= ev.Timestamp;
                        createdOrUpdated = BuildReportLocked(ev.Timestamp, "Shield Collapse", state, killerOverride: null, includeCargoAndRiskLoss: false);
                        InsertReportLocked(createdOrUpdated);
                        pathToSave = _storagePath;
                        jsonToSave = JsonSerializer.Serialize(_reports, JsonOptions);
                        shouldSave = true;
                    }
                    else if (shieldsUp)
                    {
                        _shieldWasUp = true;
                        _shieldsDownUtc = null;
                    }
                }
                break;
            }
            case "HullDamage":
            {
                double healthPct = ev.Data.TryGetProperty("Health", out var hp) && hp.TryGetDouble(out double hVal)
                    ? Math.Clamp(hVal * 100.0, 0.0, 100.0)
                    : Math.Clamp(state.HullHealth * 100.0, 0.0, 100.0);
                lock (_syncLock)
                {
                    PruneBufferLocked(ev.Timestamp);
                    _hasActiveIncident = true;
                    _combatStartUtc ??= ev.Timestamp;
                    AppendEntryLocked(new CombatTimelineEntry(ev.Timestamp, "HullDamage", $"Hull integrity {healthPct:0}%", null, healthPct));
                }
                Changed?.Invoke();
                return;
            }
            case "HeatDamage":
            {
                lock (_syncLock)
                {
                    PruneBufferLocked(ev.Timestamp);
                    _hasActiveIncident = true;
                    _combatStartUtc ??= ev.Timestamp;
                    AppendEntryLocked(new CombatTimelineEntry(ev.Timestamp, "HeatDamage", "Thermal module damage", null, null));
                }
                Changed?.Invoke();
                return;
            }
            case "CockpitBreached":
            {
                lock (_syncLock)
                {
                    PruneBufferLocked(ev.Timestamp);
                    _hasActiveIncident = true;
                    _combatStartUtc ??= ev.Timestamp;
                    if (!_degradedModulesOrder.Any(m => m.Contains("Canopy", StringComparison.OrdinalIgnoreCase)))
                        _degradedModulesOrder.Add("Canopy Breached");
                    AppendEntryLocked(new CombatTimelineEntry(ev.Timestamp, "CockpitBreached", "Canopy breached", null, 0.0));
                }
                Changed?.Invoke();
                return;
            }
            case "Died":
            {
                string killer = ParseKiller(ev.Data);
                lock (_syncLock)
                {
                    PruneBufferLocked(ev.Timestamp);
                    _hasActiveIncident = true;
                    _combatStartUtc ??= ev.Timestamp;
                    if (!string.IsNullOrWhiteSpace(killer))
                        _lastAttacker = killer;
                    AppendEntryLocked(new CombatTimelineEntry(
                        ev.Timestamp,
                        "Died",
                        string.IsNullOrWhiteSpace(killer) ? "Ship destroyed" : $"Destroyed by {killer}",
                        killer,
                        0.0));
                    createdOrUpdated = BuildReportLocked(ev.Timestamp, "Ship Destroyed", state, killerOverride: killer, includeCargoAndRiskLoss: true);
                    InsertReportLocked(createdOrUpdated);
                    ResetTransientIncidentLocked();
                    pathToSave = _storagePath;
                    jsonToSave = JsonSerializer.Serialize(_reports, JsonOptions);
                    shouldSave = true;
                }
                break;
            }
            case "Resurrect":
            {
                long rebuyPaid = ev.Data.TryGetProperty("Cost", out var cProp) && cProp.TryGetInt64(out long cVal)
                    ? Math.Max(0, cVal)
                    : 0;
                if (rebuyPaid <= 0)
                    return;

                lock (_syncLock)
                {
                    if (_reports.Count > 0 && string.Equals(_reports[0].Outcome, "Ship Destroyed", StringComparison.Ordinal))
                    {
                        var latest = _reports[0];
                        long totalLoss = rebuyPaid + latest.LostCartographyCredits + latest.LostExobiologyCredits + latest.LostBountiesCredits;
                        _reports[0] = latest with
                        {
                            RebuyCostCredits = rebuyPaid,
                            EstimatedLossCredits = totalLoss
                        };
                        pathToSave = _storagePath;
                        jsonToSave = JsonSerializer.Serialize(_reports, JsonOptions);
                        shouldSave = true;
                    }
                }
                break;
            }
            default:
                return;
        }

        if (shouldSave && pathToSave is not null && jsonToSave is not null)
            WriteToDisk(pathToSave, jsonToSave);

        if (createdOrUpdated is not null || shouldSave)
            Changed?.Invoke();
    }

    private CombatPostMortemReport BuildReportLocked(
        DateTimeOffset eventTimestampUtc,
        string outcome,
        ShipState state,
        string? killerOverride,
        bool includeCargoAndRiskLoss)
    {
        double? shieldSurvivalSec = _combatStartUtc.HasValue
            ? Math.Round(Math.Max(0.0, ((_shieldsDownUtc ?? eventTimestampUtc) - _combatStartUtc.Value).TotalSeconds), 1)
            : null;

        string systemName = !string.IsNullOrWhiteSpace(state.CurrentSystem) ? state.CurrentSystem : _lastKnownSystem;
        string shipName = !string.IsNullOrWhiteSpace(state.ShipName) ? state.ShipName : _lastKnownShipName;
        string shipType = !string.IsNullOrWhiteSpace(state.ShipType) ? state.ShipType : _lastKnownShipType;
        string attacker = !string.IsNullOrWhiteSpace(killerOverride)
            ? killerOverride
            : (!string.IsNullOrWhiteSpace(_lastAttacker) ? _lastAttacker : "Unknown Hostile");

        // Capture any degraded modules currently present in ShipModules in case StateUpdated didn't run mid-volley
        foreach (var mod in state.ShipModules)
            TryRecordDegradedModuleLocked(mod);

        long rebuy = state.ShipRebuyCost > 0 ? state.ShipRebuyCost : _lastKnownRebuyCredits;
        long lostCarto = includeCargoAndRiskLoss
            ? Math.Max(state.UnsoldCartographyCredits, _lastKnownCartographyCredits)
            : 0;
        long lostExo = includeCargoAndRiskLoss
            ? Math.Max(state.UnsoldExobiologyCredits, _lastKnownExobiologyCredits)
            : 0;
        long lostBounties = includeCargoAndRiskLoss
            ? Math.Max(state.CombatSession.PendingCredits, _lastKnownBountiesCredits)
            : 0;
        long totalLoss = includeCargoAndRiskLoss
            ? rebuy + lostCarto + lostExo + lostBounties
            : 0;

        return new CombatPostMortemReport(
            TimestampUtc: eventTimestampUtc,
            Outcome: outcome,
            SystemName: string.IsNullOrWhiteSpace(systemName) ? "—" : systemName,
            ShipName: string.IsNullOrWhiteSpace(shipName) ? "—" : shipName,
            ShipType: shipType,
            PrimaryAttacker: attacker,
            ShieldSurvivalSeconds: shieldSurvivalSec,
            FailedModulesOrder: _degradedModulesOrder.ToList(),
            EstimatedLossCredits: totalLoss,
            RebuyCostCredits: includeCargoAndRiskLoss ? rebuy : 0,
            LostCartographyCredits: lostCarto,
            LostExobiologyCredits: lostExo,
            LostBountiesCredits: lostBounties,
            Timeline: _buffer.OrderByDescending(static e => e.TimestampUtc).Take(20).ToList());
    }

    private void TryRecordDegradedModuleLocked(ShipModuleItem mod)
    {
        if (mod.HealthPercent >= DegradedModuleThresholdPercent)
            return;
        string label = !string.IsNullOrWhiteSpace(mod.DisplayName) ? mod.DisplayName : mod.Slot;
        if (string.IsNullOrWhiteSpace(label))
            return;
        if (!_degradedModulesOrder.Any(m =>
                m.StartsWith(label + " (", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m, label, StringComparison.OrdinalIgnoreCase)))
        {
            _degradedModulesOrder.Add($"{label} ({mod.HealthPercent:0}%)");
        }
    }

    private void InsertReportLocked(CombatPostMortemReport report)
    {
        _reports.Insert(0, report);
        if (_reports.Count > MaxStoredReports)
            _reports.RemoveRange(MaxStoredReports, _reports.Count - MaxStoredReports);
    }

    private void AppendEntryLocked(CombatTimelineEntry entry)
    {
        _buffer.Add(entry);
        if (_buffer.Count > MaxTimelineEntries)
            _buffer.RemoveRange(0, _buffer.Count - MaxTimelineEntries);
    }

    private void PruneBufferLocked(DateTimeOffset nowUtc)
    {
        _buffer.RemoveAll(e => (nowUtc - e.TimestampUtc).TotalSeconds > RollingWindowSeconds);
        if (_buffer.Count == 0 && !_hasActiveIncident)
            _combatStartUtc = null;
    }

    private void ResetTransientIncidentLocked()
    {
        _buffer.Clear();
        _degradedModulesOrder.Clear();
        _combatStartUtc = null;
        _shieldsDownUtc = null;
        _lastAttacker = "";
        _hasActiveIncident = false;
        _shieldWasUp = true;
    }

    private static string ParseKiller(JsonElement data)
    {
        string? local = JsonElementExtensions.GetStr(data, "KillerName_Localised");
        string? name = !string.IsNullOrWhiteSpace(local) ? local : JsonElementExtensions.GetStr(data, "KillerName");
        string? ship = JsonElementExtensions.GetStr(data, "KillerShip");
        if (!string.IsNullOrWhiteSpace(name))
            return string.IsNullOrWhiteSpace(ship) ? name : $"{name} ({ship})";

        if (data.TryGetProperty("Killers", out var killers) && killers.ValueKind == JsonValueKind.Array)
        {
            var names = new List<string>();
            foreach (var k in killers.EnumerateArray())
            {
                string? kn = JsonElementExtensions.GetStr(k, "Name");
                string? ks = JsonElementExtensions.GetStr(k, "Ship");
                if (!string.IsNullOrWhiteSpace(kn))
                    names.Add(string.IsNullOrWhiteSpace(ks) ? kn : $"{kn} ({ks})");
            }
            if (names.Count > 0)
                return string.Join(", ", names.Take(3));
        }
        return "";
    }

    private static CombatPostMortemReport RedactReport(CombatPostMortemReport r, ShipState state, bool hideLocation, bool hideTargetsAndCmdr)
    {
        string systemName = hideLocation ? StreamerPrivacyService.RedactedTag : r.SystemName;
        string shipName = (hideLocation || hideTargetsAndCmdr) ? StreamerPrivacyService.RedactedTag : r.ShipName;
        string primaryAttacker = hideTargetsAndCmdr && !string.IsNullOrWhiteSpace(r.PrimaryAttacker)
            ? StreamerPrivacyService.RedactedTag
            : RedactSensitiveTokens(r.PrimaryAttacker, state, r, hideLocation, hideTargetsAndCmdr);

        return r with
        {
            SystemName = systemName,
            ShipName = shipName,
            PrimaryAttacker = primaryAttacker,
            Timeline = r.Timeline.Select(t => t with
            {
                Target = string.IsNullOrWhiteSpace(t.Target)
                    ? null
                    : ((hideLocation || hideTargetsAndCmdr) ? StreamerPrivacyService.RedactedTag : t.Target),
                Summary = RedactSensitiveTokens(t.Summary, state, r, hideLocation, hideTargetsAndCmdr)
            }).ToList()
        };
    }

    private static string RedactSensitiveTokens(string? text, ShipState state, CombatPostMortemReport report, bool hideLocation, bool hideTargetsAndCmdr)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";
        string result = text;
        if (hideLocation)
        {
            if (!string.IsNullOrWhiteSpace(state.CurrentSystem))
                result = result.Replace(state.CurrentSystem, StreamerPrivacyService.RedactedTag, StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(report.SystemName))
                result = result.Replace(report.SystemName, StreamerPrivacyService.RedactedTag, StringComparison.OrdinalIgnoreCase);
        }
        if (hideLocation || hideTargetsAndCmdr)
        {
            if (!string.IsNullOrWhiteSpace(state.ShipName))
                result = result.Replace(state.ShipName, StreamerPrivacyService.RedactedTag, StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(report.ShipName))
                result = result.Replace(report.ShipName, StreamerPrivacyService.RedactedTag, StringComparison.OrdinalIgnoreCase);
        }
        if (hideTargetsAndCmdr)
        {
            if (!string.IsNullOrWhiteSpace(state.CommanderName))
                result = result.Replace(state.CommanderName, StreamerPrivacyService.RedactedTag, StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(report.PrimaryAttacker) &&
                !string.Equals(report.PrimaryAttacker, "Unknown", StringComparison.OrdinalIgnoreCase))
            {
                result = result.Replace(report.PrimaryAttacker, StreamerPrivacyService.RedactedTag, StringComparison.OrdinalIgnoreCase);
            }
        }
        return result;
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
            _reports.Clear();
            _reports.AddRange(loaded.Take(MaxStoredReports));
        }
    }

    private List<CombatPostMortemReport>? ReadFromDisk(string path)
    {
        lock (_ioLock)
        {
            try
            {
                if (!File.Exists(path))
                    return null;
                string json = File.ReadAllText(path);
                return JsonSerializer.Deserialize<List<CombatPostMortemReport>>(json, JsonOptions);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("CombatPostMortem", $"Failed reading '{path}': {ex.Message}");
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
                AppDiagnosticsLogger.Warn("CombatPostMortem", $"Failed saving '{path}': {ex.Message}");
            }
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
