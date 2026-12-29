// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/TacticalAndSurvival/CombatPostMortemService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Maintains a 120-second rolling combat telemetry window and builds
//              persistent post-mortem summaries on ShieldState loss and Died.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using HUDnopy.Localization;
using HUDnopy.Models;
using HUDnopy.Storage.Repositories;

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
    private const long MaxFileBytes = 2L * 1024 * 1024;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly FrozenSet<string> TrackedJournalEvents = new[]
    {
        "Docked", "FSDJump", "SupercruiseEntry", "LoadGame",
        "UnderAttack", "ShieldState", "HullDamage", "HeatDamage",
        "CockpitBreached", "Died", "Resurrect"
    }.ToFrozenSet(StringComparer.Ordinal);

    private sealed record CachedPostMortemSnapshot(
        long Version,
        string Lang,
        bool HideLoc,
        bool HideCmdr,
        bool HideCredits,
        CombatPostMortemSnapshot Snapshot);

    private sealed record LastSeenTelemetry(
        bool AliveOrNoHull,
        long Rebuy,
        long Carto,
        long Exo,
        long Bounties,
        string? System,
        string? ShipName,
        string? ShipType);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Func<string>? _getLanguage;
    private readonly Lock _syncLock = new();
    private readonly Lock _ioLock = new();

    private readonly List<CombatTimelineEntry> _buffer = new();
    private readonly List<CombatPostMortemReport> _reports = new();
    private readonly List<string> _degradedModulesOrder = new();
    private readonly HashSet<string> _degradedModulesSet = new(StringComparer.OrdinalIgnoreCase);

    private CommanderHistoryDatabase? _historyDb;
    private CommanderHistoryRepository? _repository;
    private string _storagePath;
    private DateTimeOffset? _combatStartUtc;
    private DateTimeOffset? _shieldsDownUtc;
    private string _lastAttacker = "";
    private volatile bool _hasActiveIncident;
    private bool _shieldWasUp = true;
    private long _stateVersion;
    private int _reportsCount;
    private CachedPostMortemSnapshot? _cachedSnapshot;

    // Pre-death financial snapshot preserved in case Elite resets unsold data upon Died
    private long _lastKnownRebuyCredits;
    private long _lastKnownCartographyCredits;
    private long _lastKnownExobiologyCredits;
    private long _lastKnownBountiesCredits;
    private string _lastKnownSystem = "—";
    private string _lastKnownShipName = "—";
    private string _lastKnownShipType = "";
    private volatile LastSeenTelemetry? _lastSeenTelemetry;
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
        lock (_syncLock)
        {
            if (string.Equals(_storagePath, targetPath, PathComparison))
                return;
        }

        lock (_ioLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            lock (_syncLock)
            {
                if (string.Equals(_storagePath, targetPath, PathComparison))
                    return;
            }

            var (newDb, newRepo, loaded, targetHasData) = OpenAndLoadRepository(targetPath);
            CommanderHistoryDatabase? oldDb = _historyDb;
            _historyDb = newDb;
            _repository = newRepo;
            List<CombatPostMortemReport>? reportsToAdopt = null;

            lock (_syncLock)
            {
                if (string.Equals(_storagePath, targetPath, PathComparison))
                {
                    _historyDb = oldDb;
                    _repository = oldDb is not null ? new CommanderHistoryRepository(oldDb) : null;
                    newDb?.Dispose();
                    return;
                }

                _storagePath = targetPath;
                if (targetHasData)
                {
                    _reports.Clear();
                    _reports.AddRange(loaded);
                    Volatile.Write(ref _reportsCount, _reports.Count);
                }
                else if (isInitialAdoption && newRepo is not null)
                {
                    if (_reports.Count > 0)
                        reportsToAdopt = _reports.ToList();
                }
                else
                {
                    _reports.Clear();
                    Volatile.Write(ref _reportsCount, 0);
                }

                ResetTransientIncidentLocked();
                ResetLastKnownLocked();
                Interlocked.Increment(ref _stateVersion);
            }

            if (reportsToAdopt is not null && newRepo is not null)
            {
                try { newRepo.ReplaceAllCombatPostMortems(reportsToAdopt); }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("CombatPostMortem", $"Failed adopting history: {ex.Message}"); }
            }

            oldDb?.Dispose();
        }

        PublishChanged();
    }

    /// <summary>Clears all stored post-mortem reports and resets the active rolling combat window.</summary>
    public CombatPostMortemSnapshot ClearHistory()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return GetSnapshot();

        bool disposed = false;
        lock (_ioLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                disposed = true;
            }
            else
            {
                List<CombatPostMortemReport> empty;
                lock (_syncLock)
                {
                    _reports.Clear();
                    Volatile.Write(ref _reportsCount, 0);
                    ResetTransientIncidentLocked();
                    Interlocked.Increment(ref _stateVersion);
                    empty = new List<CombatPostMortemReport>();
                }
                WriteReportsLocked(empty);
            }
        }

        var snap = GetSnapshot();
        if (!disposed)
            PublishChanged();
        return snap;
    }

    /// <summary>Returns an immutable snapshot of post-mortem reports, optionally applying streamer privacy redaction.</summary>
    public CombatPostMortemSnapshot GetSnapshot(bool hideSensitiveLocation = false, string? language = null, bool hideTargetsAndCmdr = false, bool hideCredits = false)
    {
        string lang = !string.IsNullOrWhiteSpace(language) ? language : (_getLanguage?.Invoke() ?? "en-GB");
        bool hasNoRedaction = !hideSensitiveLocation && !hideTargetsAndCmdr && !hideCredits;
        bool canCache = hasNoRedaction || Volatile.Read(ref _reportsCount) == 0;
        if (canCache)
        {
            var cached = Volatile.Read(ref _cachedSnapshot);
            long curVer = Volatile.Read(ref _stateVersion);
            if (cached is not null &&
                cached.Version == curVer &&
                cached.HideLoc == hideSensitiveLocation &&
                cached.HideCmdr == hideTargetsAndCmdr &&
                cached.HideCredits == hideCredits &&
                string.Equals(cached.Lang, lang, StringComparison.Ordinal))
            {
                return cached.Snapshot;
            }
        }

        var ops = OperationsTranslations.ForLanguage(lang);
        ShipState rawState = _fileWatcher.State;

        bool hasActive;
        int recentCount;
        List<CombatPostMortemReport> reportsCopy;
        long lockedVersion;
        lock (_syncLock)
        {
            hasActive = _hasActiveIncident;
            recentCount = _buffer.Count;
            reportsCopy = _reports.ToList();
            lockedVersion = Volatile.Read(ref _stateVersion);
        }

        if (!hasNoRedaction && reportsCopy.Count > 0)
        {
            reportsCopy = reportsCopy.Select(r => RedactReport(r, rawState, hideSensitiveLocation, hideTargetsAndCmdr, hideCredits)).ToList();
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
            string lossDisplay = hideCredits ? StreamerPrivacyService.RedactedTag : latest.LossDisplay;
            summary = string.Format(
                CultureInfo.InvariantCulture,
                fmt,
                latest.Outcome,
                string.IsNullOrWhiteSpace(latest.PrimaryAttacker) ? "Unknown" : latest.PrimaryAttacker,
                latest.SystemName,
                latest.ShieldSurvivalDisplay,
                lossDisplay);
        }

        var result = new CombatPostMortemSnapshot(
            HasReport: latest is not null,
            HasActiveIncident: hasActive,
            RecentEventsCount: recentCount,
            Summary: summary,
            LatestReport: latest,
            RecentReports: reportsCopy);

        if (hasNoRedaction || reportsCopy.Count == 0)
        {
            Volatile.Write(
                ref _cachedSnapshot,
                new CachedPostMortemSnapshot(lockedVersion, lang, hideSensitiveLocation, hideTargetsAndCmdr, hideCredits, result));
        }
        return result;
    }

    private void OnShipStateUpdated(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0 || state is null || _fileWatcher.IsReplayMode)
            return;

        bool aliveOrNoHull = !state.HasHullTelemetry || (double.IsFinite(state.HullHealth) && state.HullHealth > 0.01);
        long pendingBounties = state.CombatSession.PendingCredits;
        if (!_hasActiveIncident &&
            _lastSeenTelemetry is { } prev &&
            aliveOrNoHull == prev.AliveOrNoHull &&
            state.ShipRebuyCost == prev.Rebuy &&
            state.UnsoldCartographyCredits == prev.Carto &&
            state.UnsoldExobiologyCredits == prev.Exo &&
            pendingBounties == prev.Bounties &&
            string.Equals(state.CurrentSystem, prev.System, StringComparison.Ordinal) &&
            string.Equals(state.ShipName, prev.ShipName, StringComparison.Ordinal) &&
            string.Equals(state.ShipType, prev.ShipType, StringComparison.Ordinal))
        {
            return;
        }

        lock (_syncLock)
        {
            var prevLocked = _lastSeenTelemetry;
            if (state.ShipRebuyCost > 0)
                _lastKnownRebuyCredits = state.ShipRebuyCost;
            if (state.UnsoldCartographyCredits > 0 || aliveOrNoHull)
                _lastKnownCartographyCredits = state.UnsoldCartographyCredits;
            if (state.UnsoldExobiologyCredits > 0 || aliveOrNoHull)
                _lastKnownExobiologyCredits = state.UnsoldExobiologyCredits;
            if (pendingBounties > 0 || aliveOrNoHull)
                _lastKnownBountiesCredits = pendingBounties;

            if (!string.IsNullOrWhiteSpace(state.CurrentSystem) && !string.Equals(state.CurrentSystem, prevLocked?.System, StringComparison.Ordinal))
                _lastKnownSystem = state.CurrentSystem.Trim();
            if (!string.IsNullOrWhiteSpace(state.ShipName) && !string.Equals(state.ShipName, prevLocked?.ShipName, StringComparison.Ordinal))
                _lastKnownShipName = state.ShipName.Trim();
            if (!string.IsNullOrWhiteSpace(state.ShipType) && !string.Equals(state.ShipType, prevLocked?.ShipType, StringComparison.Ordinal))
                _lastKnownShipType = state.ShipType.Trim();

            _lastSeenTelemetry = new LastSeenTelemetry(
                aliveOrNoHull,
                state.ShipRebuyCost,
                state.UnsoldCartographyCredits,
                state.UnsoldExobiologyCredits,
                pendingBounties,
                state.CurrentSystem,
                state.ShipName,
                state.ShipType);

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

        if (!TrackedJournalEvents.Contains(ev.EventType))
            return;

        ShipState state = _fileWatcher.State;
        DateTimeOffset evUtc = ev.Timestamp == default ? DateTimeOffset.UtcNow : ev.Timestamp.ToUniversalTime();
        bool shouldSave = false;
        bool shouldNotify = false;

        if (ev.EventType is not ("ShieldState" or "Died" or "Resurrect"))
        {
            switch (ev.EventType)
            {
                case "Docked":
                case "FSDJump":
                case "SupercruiseEntry":
                case "LoadGame":
                {
                    lock (_syncLock)
                    {
                        if (_hasActiveIncident || _buffer.Count > 0)
                        {
                            ResetTransientIncidentLocked();
                            shouldNotify = true;
                        }
                    }
                    break;
                }
                case "UnderAttack":
                {
                    string target = JsonElementExtensions.GetStr(ev.Data, "Target") ?? "Hostile";
                    lock (_syncLock)
                    {
                        PruneBufferLocked(evUtc);
                        _hasActiveIncident = true;
                        _combatStartUtc ??= evUtc;
                        _lastAttacker = target;
                        AppendEntryLocked(new CombatTimelineEntry(evUtc, "UnderAttack", $"Under attack ({target})", target));
                        shouldNotify = true;
                    }
                    break;
                }
                case "HullDamage":
                {
                    bool isFighter = ev.Data.ValueKind == JsonValueKind.Object &&
                                     ev.Data.TryGetProperty("Fighter", out var fProp) &&
                                     fProp.ValueKind == JsonValueKind.True;
                    bool playerPilot = ev.Data.ValueKind != JsonValueKind.Object ||
                                       !ev.Data.TryGetProperty("PlayerPilot", out var ppProp) ||
                                       ppProp.ValueKind != JsonValueKind.False;
                    if (isFighter || !playerPilot)
                        break;

                    double healthPct = ev.Data.ValueKind == JsonValueKind.Object &&
                                       ev.Data.TryGetProperty("Health", out var hp) &&
                                       hp.ValueKind == JsonValueKind.Number &&
                                       hp.TryGetDouble(out double hVal) &&
                                       double.IsFinite(hVal)
                        ? Math.Clamp(hVal * 100.0, 0.0, 100.0)
                        : (double.IsFinite(state.HullHealth) ? Math.Clamp(state.HullHealth, 0.0, 100.0) : 0.0);
                    lock (_syncLock)
                    {
                        PruneBufferLocked(evUtc);
                        _hasActiveIncident = true;
                        _combatStartUtc ??= evUtc;
                        AppendEntryLocked(new CombatTimelineEntry(evUtc, "HullDamage", string.Create(CultureInfo.InvariantCulture, $"Hull integrity {healthPct:0}%"), null, healthPct));
                        shouldNotify = true;
                    }
                    break;
                }
                case "HeatDamage":
                {
                    lock (_syncLock)
                    {
                        PruneBufferLocked(evUtc);
                        _hasActiveIncident = true;
                        _combatStartUtc ??= evUtc;
                        AppendEntryLocked(new CombatTimelineEntry(evUtc, "HeatDamage", "Thermal module damage", null, null));
                        shouldNotify = true;
                    }
                    break;
                }
                case "CockpitBreached":
                {
                    lock (_syncLock)
                    {
                        PruneBufferLocked(evUtc);
                        _hasActiveIncident = true;
                        _combatStartUtc ??= evUtc;
                        if (_degradedModulesSet.Add("Canopy Breached"))
                            _degradedModulesOrder.Add("Canopy Breached");
                        AppendEntryLocked(new CombatTimelineEntry(evUtc, "CockpitBreached", "Canopy breached", null, 0.0));
                        shouldNotify = true;
                    }
                    break;
                }
            }

            if (shouldNotify)
                PublishChanged();
            return;
        }

        lock (_ioLock)
        {
            CombatPostMortemReport? createdOrUpdated = null;
            List<CombatPostMortemReport>? reportsToSave = null;

            switch (ev.EventType)
            {
                case "ShieldState":
                {
                    if (ev.Data.ValueKind != JsonValueKind.Object ||
                        !ev.Data.TryGetProperty("ShieldsUp", out var su) ||
                        (su.ValueKind != JsonValueKind.True && su.ValueKind != JsonValueKind.False))
                    {
                        break;
                    }
                    bool shieldsUp = su.GetBoolean();
                    lock (_syncLock)
                    {
                        PruneBufferLocked(evUtc);
                        bool inCombat = _hasActiveIncident || state.IsInDanger;
                        if (!shieldsUp && _shieldWasUp && inCombat)
                        {
                            _hasActiveIncident = true;
                            _combatStartUtc ??= evUtc;
                            _shieldWasUp = false;
                            _shieldsDownUtc ??= evUtc;
                            AppendEntryLocked(new CombatTimelineEntry(evUtc, "ShieldState", "Shields offline!", _lastAttacker, 0.0));
                            createdOrUpdated = BuildReportLocked(evUtc, "Shield Collapse", state, killerOverride: null, includeCargoAndRiskLoss: false);
                            InsertReportLocked(createdOrUpdated);
                            reportsToSave = _reports.ToList();
                            shouldSave = true;
                            shouldNotify = true;
                        }
                        else if (!shieldsUp)
                        {
                            _shieldWasUp = false;
                        }
                        else
                        {
                            _shieldWasUp = true;
                            _shieldsDownUtc = null;
                            if (_hasActiveIncident)
                            {
                                AppendEntryLocked(new CombatTimelineEntry(evUtc, "ShieldState", "Shields restored", _lastAttacker, 100.0));
                                shouldNotify = true;
                            }
                        }
                    }
                    break;
                }
                case "Died":
                {
                    string killer = ParseKiller(ev.Data);
                    lock (_syncLock)
                    {
                        PruneBufferLocked(evUtc);
                        _hasActiveIncident = true;
                        _combatStartUtc ??= evUtc;
                        if (!string.IsNullOrWhiteSpace(killer))
                            _lastAttacker = killer;
                        AppendEntryLocked(new CombatTimelineEntry(
                            evUtc,
                            "Died",
                            string.IsNullOrWhiteSpace(killer) ? "Ship destroyed" : $"Destroyed by {killer}",
                            killer,
                            0.0));
                        createdOrUpdated = BuildReportLocked(evUtc, "Ship Destroyed", state, killerOverride: killer, includeCargoAndRiskLoss: true);
                        InsertReportLocked(createdOrUpdated);
                        ResetTransientIncidentLocked();
                        _lastKnownCartographyCredits = 0;
                        _lastKnownExobiologyCredits = 0;
                        _lastKnownBountiesCredits = 0;
                        reportsToSave = _reports.ToList();
                        shouldSave = true;
                        shouldNotify = true;
                    }
                    break;
                }
                case "Resurrect":
                {
                    long rebuyPaid = ev.Data.ValueKind == JsonValueKind.Object &&
                                     ev.Data.TryGetProperty("Cost", out var cProp) &&
                                     cProp.ValueKind == JsonValueKind.Number &&
                                     cProp.TryGetInt64(out long cVal)
                        ? Math.Max(0, cVal)
                        : 0;
                    if (rebuyPaid <= 0)
                        return;

                    lock (_syncLock)
                    {
                        if (_reports.Count > 0 && string.Equals(_reports[0].Outcome, "Ship Destroyed", StringComparison.Ordinal))
                        {
                            var latest = _reports[0];
                            long totalLoss = SaturatingAddLoss(rebuyPaid, latest.LostCartographyCredits, latest.LostExobiologyCredits, latest.LostBountiesCredits);
                            _reports[0] = latest with
                            {
                                RebuyCostCredits = rebuyPaid,
                                EstimatedLossCredits = totalLoss
                            };
                            Interlocked.Increment(ref _stateVersion);
                            reportsToSave = _reports.ToList();
                            shouldSave = true;
                            shouldNotify = true;
                        }
                    }
                    break;
                }
            }

            if (shouldSave && reportsToSave is not null)
                WriteReportsLocked(reportsToSave);
        }

        if (shouldNotify)
            PublishChanged();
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
            ? SaturatingAddLoss(rebuy, lostCarto, lostExo, lostBounties)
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
        if (mod is null || !double.IsFinite(mod.HealthPercent) || mod.HealthPercent >= DegradedModuleThresholdPercent)
            return;
        string label = !string.IsNullOrWhiteSpace(mod.DisplayName) ? mod.DisplayName : mod.Slot;
        if (string.IsNullOrWhiteSpace(label))
            return;
        if (_degradedModulesSet.Add(label))
            _degradedModulesOrder.Add(string.Create(CultureInfo.InvariantCulture, $"{label} ({mod.HealthPercent:0}%)"));
    }

    private void InsertReportLocked(CombatPostMortemReport report)
    {
        _reports.Insert(0, report);
        if (_reports.Count > MaxStoredReports)
            _reports.RemoveRange(MaxStoredReports, _reports.Count - MaxStoredReports);
        Volatile.Write(ref _reportsCount, _reports.Count);
        Interlocked.Increment(ref _stateVersion);
    }

    private void AppendEntryLocked(CombatTimelineEntry entry)
    {
        _buffer.Add(entry);
        if (_buffer.Count > MaxTimelineEntries)
            _buffer.RemoveRange(0, _buffer.Count - MaxTimelineEntries);
        Interlocked.Increment(ref _stateVersion);
    }

    private void PruneBufferLocked(DateTimeOffset nowUtc)
    {
        _buffer.RemoveAll(e => (nowUtc - e.TimestampUtc).TotalSeconds > RollingWindowSeconds);
        if (_buffer.Count == 0 && _hasActiveIncident)
        {
            _hasActiveIncident = false;
            _combatStartUtc = null;
            _shieldsDownUtc = null;
            _lastAttacker = "";
            _degradedModulesOrder.Clear();
            _degradedModulesSet.Clear();
            Interlocked.Increment(ref _stateVersion);
        }
    }

    private void ResetTransientIncidentLocked()
    {
        _buffer.Clear();
        _degradedModulesOrder.Clear();
        _degradedModulesSet.Clear();
        _combatStartUtc = null;
        _shieldsDownUtc = null;
        _lastAttacker = "";
        _hasActiveIncident = false;
        _shieldWasUp = true;
        Interlocked.Increment(ref _stateVersion);
    }

    private void ResetLastKnownLocked()
    {
        _lastKnownRebuyCredits = 0;
        _lastKnownCartographyCredits = 0;
        _lastKnownExobiologyCredits = 0;
        _lastKnownBountiesCredits = 0;
        _lastKnownSystem = "—";
        _lastKnownShipName = "—";
        _lastKnownShipType = "";
        _lastSeenTelemetry = null;
    }

    private static long SaturatingAddLoss(long a, long b, long c, long d) =>
        JournalEventHelpers.SaturatingAdd(a, b, c, d);

    private static string ParseKiller(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
            return "";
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

    private static CombatPostMortemReport RedactReport(CombatPostMortemReport r, ShipState state, bool hideLocation, bool hideTargetsAndCmdr, bool hideCredits)
    {
        string systemName = hideLocation ? StreamerPrivacyService.RedactedTag : r.SystemName;
        string shipName = (hideLocation || hideTargetsAndCmdr) ? StreamerPrivacyService.RedactedTag : r.ShipName;
        string primaryAttacker = hideTargetsAndCmdr && !string.IsNullOrWhiteSpace(r.PrimaryAttacker)
            ? StreamerPrivacyService.RedactedTag
            : RedactSensitiveTokens(r.PrimaryAttacker, state, r, timelineTarget: null, hideLocation, hideTargetsAndCmdr);

        var timeline = r.Timeline is null
            ? new List<CombatTimelineEntry>()
            : r.Timeline
                .Where(static t => t is not null)
                .Select(t => t with
                {
                    Target = string.IsNullOrWhiteSpace(t.Target)
                        ? null
                        : ((hideLocation || hideTargetsAndCmdr) ? StreamerPrivacyService.RedactedTag : t.Target),
                    Summary = RedactSensitiveTokens(t.Summary, state, r, t.Target, hideLocation, hideTargetsAndCmdr)
                })
                .ToList();

        return r with
        {
            SystemName = systemName,
            ShipName = shipName,
            PrimaryAttacker = primaryAttacker,
            EstimatedLossCredits = hideCredits ? 0 : r.EstimatedLossCredits,
            RebuyCostCredits = hideCredits ? 0 : r.RebuyCostCredits,
            LostCartographyCredits = hideCredits ? 0 : r.LostCartographyCredits,
            LostExobiologyCredits = hideCredits ? 0 : r.LostExobiologyCredits,
            LostBountiesCredits = hideCredits ? 0 : r.LostBountiesCredits,
            Timeline = timeline
        };
    }

    private static string RedactSensitiveTokens(string? text, ShipState state, CombatPostMortemReport report, string? timelineTarget, bool hideLocation, bool hideTargetsAndCmdr)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";
        string result = text;
        if (hideLocation)
        {
            result = ReplaceSensitiveToken(result, state.CurrentSystem);
            result = ReplaceSensitiveToken(result, report.SystemName);
        }
        if (hideLocation || hideTargetsAndCmdr)
        {
            result = ReplaceSensitiveToken(result, state.ShipName);
            result = ReplaceSensitiveToken(result, report.ShipName);
        }
        if (hideTargetsAndCmdr)
        {
            result = ReplaceSensitiveToken(result, state.CommanderName);
            result = ReplaceSensitiveToken(result, report.PrimaryAttacker);
            if (!string.Equals(timelineTarget, "Hostile", StringComparison.OrdinalIgnoreCase))
                result = ReplaceSensitiveToken(result, timelineTarget);
        }
        return result;
    }

    private static string ReplaceSensitiveToken(string input, string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return input;
        string clean = token.Trim();
        if (clean.Length < 3 ||
            clean is "---" or "Unknown" or "Unknown Hostile" ||
            string.Equals(clean, StreamerPrivacyService.RedactedTag, StringComparison.Ordinal))
        {
            return input;
        }
        if (clean.Length > 4)
        {
            return input.Contains(clean, StringComparison.OrdinalIgnoreCase)
                ? input.Replace(clean, StreamerPrivacyService.RedactedTag, StringComparison.OrdinalIgnoreCase)
                : input;
        }

        int searchStart = 0;
        int idx = input.IndexOf(clean, searchStart, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return input;

        System.Text.StringBuilder? sb = null;
        int copiedUntil = 0;
        while (idx >= 0)
        {
            bool startOk = idx == 0 || !char.IsLetterOrDigit(input[idx - 1]);
            int afterIdx = idx + clean.Length;
            bool endOk = afterIdx >= input.Length || !char.IsLetterOrDigit(input[afterIdx]);
            if (startOk && endOk)
            {
                sb ??= new System.Text.StringBuilder(input.Length + 16);
                sb.Append(input, copiedUntil, idx - copiedUntil);
                sb.Append(StreamerPrivacyService.RedactedTag);
                copiedUntil = afterIdx;
                searchStart = afterIdx;
            }
            else
            {
                searchStart = idx + 1;
            }

            if (searchStart >= input.Length)
                break;
            idx = input.IndexOf(clean, searchStart, StringComparison.OrdinalIgnoreCase);
        }

        if (sb is null)
            return input;

        sb.Append(input, copiedUntil, input.Length - copiedUntil);
        return sb.ToString();
    }

    private void LoadFromDisk()
    {
        lock (_ioLock)
        {
            string path;
            lock (_syncLock)
                path = _storagePath;
            var (db, repo, loaded, _) = OpenAndLoadRepository(path);
            _historyDb?.Dispose();
            _historyDb = db;
            _repository = repo;
            if (loaded.Count == 0)
                return;
            lock (_syncLock)
            {
                _reports.Clear();
                _reports.AddRange(loaded);
                Volatile.Write(ref _reportsCount, _reports.Count);
                Interlocked.Increment(ref _stateVersion);
            }
        }
    }

    private static (CommanderHistoryDatabase? Db, CommanderHistoryRepository? Repo, List<CombatPostMortemReport> Reports, bool HasData) OpenAndLoadRepository(string legacyJsonPath)
    {
        string dbPath = CommanderHistoryDatabase.ResolveDatabasePath(legacyJsonPath, FileName);
        CommanderHistoryDatabase? db = null;
        bool legacyFileOnDisk = File.Exists(legacyJsonPath);
        try
        {
            db = new CommanderHistoryDatabase(dbPath);
            var repo = new CommanderHistoryRepository(db);
            bool migratedFromLegacy = false;

            if (legacyFileOnDisk && !JournalEventHelpers.HasReparsePointInPath(legacyJsonPath) && !repo.HasAnyCombatPostMortems())
            {
                var legacy = ReadFromDiskLocked(legacyJsonPath);
                if (legacy is not null)
                {
                    try
                    {
                        repo.ReplaceAllCombatPostMortems(legacy, recordLegacyMigrationFromFile: Path.GetFileName(legacyJsonPath));
                        CommanderHistoryDatabase.BackupMigratedJsonFile(legacyJsonPath);
                        migratedFromLegacy = true;
                    }
                    catch (Exception ex)
                    {
                        AppDiagnosticsLogger.Warn("CombatPostMortem", $"Failed migrating legacy post-mortems to SQLite: {ex.Message}");
                    }
                }
            }

            try
            {
                var loaded = repo.LoadCombatPostMortems(MaxStoredReports);
                return (db, repo, loaded, loaded.Count > 0 || migratedFromLegacy || legacyFileOnDisk);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("CombatPostMortem", $"Failed loading post-mortems from SQLite: {ex.Message}");
                return (db, repo, new List<CombatPostMortemReport>(), migratedFromLegacy || legacyFileOnDisk);
            }
        }
        catch (Exception ex)
        {
            db?.Dispose();
            AppDiagnosticsLogger.Warn("CombatPostMortem", $"Failed opening post-mortems SQLite DB '{dbPath}': {ex.Message}");
            return (null, null, new List<CombatPostMortemReport>(), legacyFileOnDisk || File.Exists(dbPath));
        }
    }

    private static List<CombatPostMortemReport>? ReadFromDiskLocked(string path)
    {
        try
        {
            if (!File.Exists(path) || JournalEventHelpers.HasReparsePointInPath(path))
                return null;
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > MaxFileBytes)
                return null;
            string json = File.ReadAllText(path);
            var raw = JsonSerializer.Deserialize<List<CombatPostMortemReport>>(json, JsonOptions);
            if (raw is null)
                return null;
            var sanitized = new List<CombatPostMortemReport>();
            foreach (var r in raw)
            {
                if (r is null || sanitized.Count >= MaxStoredReports)
                    continue;
                double? shieldSec = r.ShieldSurvivalSeconds is double ds && double.IsFinite(ds) && ds >= 0 ? ds : null;
                var failed = r.FailedModulesOrder is null
                    ? new List<string>()
                    : r.FailedModulesOrder.Where(static m => !string.IsNullOrWhiteSpace(m)).ToList();
                var tl = r.Timeline is null
                    ? new List<CombatTimelineEntry>()
                    : r.Timeline.Where(static t => t is not null).ToList();
                sanitized.Add(r with
                {
                    Outcome = string.IsNullOrWhiteSpace(r.Outcome) ? "Incident" : r.Outcome,
                    SystemName = string.IsNullOrWhiteSpace(r.SystemName) ? "—" : r.SystemName,
                    ShipName = string.IsNullOrWhiteSpace(r.ShipName) ? "—" : r.ShipName,
                    ShipType = r.ShipType ?? "",
                    PrimaryAttacker = string.IsNullOrWhiteSpace(r.PrimaryAttacker) ? "Unknown Hostile" : r.PrimaryAttacker,
                    ShieldSurvivalSeconds = shieldSec,
                    FailedModulesOrder = failed,
                    EstimatedLossCredits = Math.Max(0, r.EstimatedLossCredits),
                    RebuyCostCredits = Math.Max(0, r.RebuyCostCredits),
                    LostCartographyCredits = Math.Max(0, r.LostCartographyCredits),
                    LostExobiologyCredits = Math.Max(0, r.LostExobiologyCredits),
                    LostBountiesCredits = Math.Max(0, r.LostBountiesCredits),
                    Timeline = tl
                });
            }
            return sanitized;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("CombatPostMortem", $"Failed reading '{path}': {ex.Message}");
            return null;
        }
    }

    private void WriteReportsLocked(List<CombatPostMortemReport> reports)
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
            repo.ReplaceAllCombatPostMortems(reports);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("CombatPostMortem", $"Failed saving post-mortems to SQLite: {ex.Message}");
        }
    }

    private void PublishChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(Changed))
        {
            try { handler(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("CombatPostMortem", $"Changed subscriber failed: {ex.Message}"); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        lock (_ioLock)
        {
            _historyDb?.Dispose();
            _historyDb = null;
            _repository = null;
        }
    }
}
