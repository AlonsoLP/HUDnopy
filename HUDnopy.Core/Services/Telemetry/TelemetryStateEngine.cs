// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Telemetry/TelemetryStateEngine.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: I/O-free in-memory telemetry state engine processing Journal lines and JSON snapshots.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Narrow OS/I/O/event callbacks invoked by <see cref="TelemetryStateEngine"/> without touching disk or locks.
/// </summary>
internal sealed class TelemetryEngineCallbacks
{
    public Action<ShipState> SyncPublishedSnapshot { get; init; } = static _ => { };
    public Action<GameJournalEvent> PublishJournalEvent { get; init; } = static _ => { };
    public Action<string, JsonElement> PublishSnapshotFileUpdated { get; init; } = static (_, _) => { };
    public Action<string, string, string, string, string?> RecordUnhandledMessage { get; init; } = static (_, _, _, _, _) => { };
    public Action ClearSnapshotFileStamps { get; init; } = static () => { };
}

/// <summary>
/// I/O-free in-memory telemetry state engine processing Journal lines, JSON snapshots, and external enrichment.
/// </summary>
internal sealed partial class TelemetryStateEngine
{
    private readonly ConfigService _configService;
    private readonly TelemetryEngineCallbacks _callbacks;
    private readonly TimeProvider _timeProvider;

    private readonly Dictionary<string, MaterialItem> _materialsInventory = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MissionItem> _activeMissions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ExplorationBodyItem> _explorationBodies = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ExplorationBodyNameKey, string> _explorationBodiesByNormName = new();
    private readonly Dictionary<string, HashSet<string>> _bodyKeysBySystem = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _explorationBodyOrder = new();
    private readonly HashSet<string> _explorationHistoryResolvedSystems = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingInsightBodyKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _pendingStationsByBodyKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(double Lat, double Lon)> _activeExoSampleCoords = new();
    private readonly Dictionary<string, (string SystemName, long Credits)> _unsoldCartographyByBody = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string SystemName, string RawSpecies, long Credits)> _unsoldExobiologyByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ShipModuleItem> _shipModulesBySlot = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, EngineerProgressItem> _engineersByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _miningRefinedByMineral = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (int Kills, long Credits)> _combatByFaction = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _sessionVisitedSystems = new(StringComparer.OrdinalIgnoreCase);

    private readonly record struct ExplorationBodyNameKey(string SystemName, string BodyName) : IEquatable<ExplorationBodyNameKey>
    {
        public bool Equals(ExplorationBodyNameKey other) =>
            string.Equals(SystemName, other.SystemName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(BodyName, other.BodyName, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() => HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(SystemName),
            StringComparer.OrdinalIgnoreCase.GetHashCode(BodyName));
    }

    private DateTimeOffset? _miningSessionStartedUtc;
    private int _asteroidsProspected;
    private DateTimeOffset? _combatSessionStartedUtc;
    private DateTimeOffset? _sessionStartedUtc;
    private long? _sessionStartCredits;
    private double _sessionDistanceLy;
    private int _sessionBodiesScanned;
    private int _sessionOrganicsAnalysed;
    private int _sessionMissionsCompleted;
    private bool _hasMaterialSnapshot;
    private bool? _journalSessionActive;
    private bool _inSrvJournal;
    private string? _currentSystemAddress;
    private string _currentBoxelPrefix = "";
    private ShipState _state = new();
    private bool _explorationBodiesChanged;
    private bool _materialsChanged;
    private bool _missionsChanged;
    private bool _miningChanged;
    private bool _combatChanged;
    private bool _sessionStatsChanged;
    private bool _systemNoteDirty = true;
    private string _lastSyncedNoteSystem = "";
    private GameJournalEvent? _deferredStartupLoadGame;
    private GameJournalEvent? _deferredStartupSystemEvent;
    private string _lastModuleLocalizationLang = "";
    private MarketSnapshot? _lastSyncedMarketRef;
    private ColonisationSnapshot? _lastSyncedColonisationRef;
    private IReadOnlyList<CarrierCargoItem>? _lastSyncedCarrierCargoRef;
    private DateTimeOffset _lastSessionStatsTickUtc;
    private double _lastExoProjLat = double.NaN;
    private double _lastExoProjLon = double.NaN;
    private double _lastExoProjHeading = double.NaN;
    private double _lastExoProjRadius = double.NaN;
    private int _lastExoProjCount = -1;
    private (bool Enable, long HighGBits, long EccBits, bool Shepherd, bool Grazing, bool Helium) _cachedAnomalyKey;
    private AppConfig? _cachedAnomalyConfig;
    private bool _stateDirty = true;

    private void ResetExoProjectionCache()
    {
        _lastExoProjLat = double.NaN;
        _lastExoProjLon = double.NaN;
        _lastExoProjHeading = double.NaN;
        _lastExoProjRadius = double.NaN;
        _lastExoProjCount = -1;
    }

    public TelemetryStateEngine(
        ConfigService configService,
        TelemetryEngineCallbacks? callbacks = null,
        TimeProvider? timeProvider = null)
    {
        _configService = configService;
        _callbacks = callbacks ?? new TelemetryEngineCallbacks();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public ShipState RawState => _state;
    public bool StateDirty { get => _stateDirty; set => _stateDirty = value; }
    public bool? JournalSessionActive { get => _journalSessionActive; set => _journalSessionActive = value; }
    public string? CurrentSystemAddress => _currentSystemAddress;
    public bool HasMaterialsInventory => _materialsInventory.Count > 0;
    public bool HasMaterialsChanged { get => _materialsChanged; set => _materialsChanged = value; }

    public ShipState CreateSnapshot() => _state.Snapshot();

    public void MarkSessionActive() => _state.IsGameDetected = true;
    public void ClearSessionActive() => _state.IsGameDetected = false;

    private T ReadConfig<T>(Func<AppConfig, T> selector)
    {
        lock (ConfigService.StateSyncRoot)
            return selector(_configService.Current);
    }

    private string ReadInterfaceLanguage() => ReadConfig(static c => c.InterfaceLanguage);

    public bool SyncThemeFromConfig(AppConfig cfg) =>
        SyncThemeFromConfig(cfg.ThemeAccentHex, cfg.ThemeSecondaryHex);

    public bool SyncThemeFromConfig(string accentHex, string secondaryHex)
    {
        if (string.Equals(_state.ThemeAccentHex, accentHex, StringComparison.Ordinal) &&
            string.Equals(_state.ThemeSecondaryHex, secondaryHex, StringComparison.Ordinal))
            return false;

        _state.ThemeAccentHex = accentHex;
        _state.ThemeSecondaryHex = secondaryHex;
        _stateDirty = true;
        return true;
    }

    public void SyncDeferredMaterialsIfNeeded()
    {
        if (!_materialsChanged)
            return;
        SyncMaterialsToState();
        _materialsChanged = false;
        _stateDirty = true;
    }

    public void InvalidateSystemNote() => _systemNoteDirty = true;

    public (GameJournalEvent? LoadGame, GameJournalEvent? SystemEvent) ConsumeDeferredStartupEvents()
    {
        var result = (_deferredStartupLoadGame, _deferredStartupSystemEvent);
        _deferredStartupLoadGame = null;
        _deferredStartupSystemEvent = null;
        return result;
    }

    public void ResetOnFolderChanged()
    {
        _journalSessionActive = null;
        _inSrvJournal = false;
        _currentSystemAddress = null;
        _currentBoxelPrefix = "";
        _materialsInventory.Clear();
        _activeMissions.Clear();
        ClearExplorationBodyTracking();
        _activeExoSampleCoords.Clear();
        ResetExoProjectionCache();
        _unsoldCartographyByBody.Clear();
        _unsoldExobiologyByKey.Clear();
        _shipModulesBySlot.Clear();
        _engineersByName.Clear();
        _miningRefinedByMineral.Clear();
        _combatByFaction.Clear();
        _sessionVisitedSystems.Clear();
        _hasMaterialSnapshot = false;
        _miningSessionStartedUtc = null;
        _asteroidsProspected = 0;
        _combatSessionStartedUtc = null;
        _sessionStartedUtc = null;
        _sessionStartCredits = null;
        _sessionDistanceLy = 0;
        _sessionBodiesScanned = 0;
        _sessionOrganicsAnalysed = 0;
        _sessionMissionsCompleted = 0;
        _materialsChanged = false;
        _missionsChanged = false;
        _explorationBodiesChanged = false;
        _miningChanged = false;
        _combatChanged = false;
        _sessionStatsChanged = false;
        _systemNoteDirty = true;
        _lastSyncedNoteSystem = "";
        _deferredStartupLoadGame = null;
        _deferredStartupSystemEvent = null;
        _lastSyncedMarketRef = null;
        _lastSyncedColonisationRef = null;
        _lastSyncedCarrierCargoRef = null;
        _lastSessionStatsTickUtc = default;
        _state = new ShipState
        {
            ThemeAccentHex = _state.ThemeAccentHex,
            ThemeSecondaryHex = _state.ThemeSecondaryHex
        };
        _stateDirty = true;
        CarrierJournal.Reset();
    }

    public void OnJournalFileRotated(bool isContinuationPart)
    {
        if (isContinuationPart)
            return;
        _journalSessionActive = null;
        _inSrvJournal = false;
        _materialsInventory.Clear();
        _hasMaterialSnapshot = false;
        _state.HasMaterialsTelemetry = false;
        _state.SystemAddress = "";
        _materialsChanged = true;
        _systemNoteDirty = true;
        _currentSystemAddress = null;
    }

    public bool FlushPendingJournalBatch()
    {
        bool changed = false;
        if (_materialsChanged)
        {
            SyncMaterialsToState();
            _materialsChanged = false;
            changed = true;
        }
        if (_missionsChanged)
        {
            _state.ActiveMissions = GetActiveMissions();
            SyncPassengerManifest();
            _missionsChanged = false;
            changed = true;
        }
        if (FlushPendingBodyInsights())
            changed = true;
        if (_explorationBodiesChanged)
        {
            RebuildExplorationBodiesSnapshot();
            changed = true;
        }
        if (_miningChanged)
        {
            SyncMiningSessionToState();
            _miningChanged = false;
            changed = true;
        }
        if (_combatChanged)
        {
            SyncCombatSessionToState();
            _combatChanged = false;
            changed = true;
        }
        if (SyncCurrentSystemNote())
            changed = true;
        if (_sessionStatsChanged)
        {
            SyncSessionStatsToState();
            _sessionStatsChanged = false;
            changed = true;
        }
        if (changed)
            _stateDirty = true;
        return changed;
    }

    public bool ApplyCarrierExpiryTick(DateTime nowUtc)
    {
        if (_state.Carrier is { } current)
        {
            bool hasPendingClear =
                (current.DepartureTime.HasValue && current.DepartureTime.Value <= nowUtc) ||
                (!current.DepartureTime.HasValue &&
                 (!string.IsNullOrWhiteSpace(current.Destination) || !string.IsNullOrWhiteSpace(current.DestinationBody)));
            if (hasPendingClear)
            {
                var nextCarrier = current.Snapshot();
                if (nextCarrier.ClearExpiredJump(nowUtc))
                {
                    _state.Carrier = nextCarrier;
                    CarrierJournal.SyncFromExternal(nextCarrier);
                    _stateDirty = true;
                }
            }
            return _state.Carrier?.DepartureTime is DateTimeOffset dep && dep > nowUtc;
        }
        return false;
    }

    public void ApplyHistoricalRestoreLine(string eventType, JsonElement root)
    {
        if (string.Equals(eventType, "EngineerProgress", StringComparison.Ordinal))
            ParseEngineerProgress(root);
        else
            CarrierJournal.Apply(_state, eventType, root);
    }

    public bool TryApplyEdsmShipyardFallback(string system, string station, ShipyardSnapshot snapshot)
    {
        if (!string.Equals(_state.CurrentSystem, system, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(_state.StationName, station, StringComparison.OrdinalIgnoreCase))
            return false;

        if (_state.Shipyard.Available &&
            _state.Shipyard.Items.Count > 1 &&
            string.Equals(_state.Shipyard.StationName, station, StringComparison.OrdinalIgnoreCase))
            return false;

        _state.Shipyard = snapshot;
        _state.LastUpdated = _timeProvider.GetUtcNow().UtcDateTime;
        return true;
    }

    public void AddCommandExecutedEntry(string actionId, string displayName)
    {
        if (!_state.IsGameDetected)
            return;
        AddLocalizedJournalEntry("Comando", "command", null, displayName, actionId);
        _state.LastUpdated = _timeProvider.GetUtcNow().UtcDateTime;
    }

    public bool PurgeDisabledExternalData(AppConfig cfg)
    {
        bool changed = false;

        if (!cfg.EnableSpanshSystemData)
        {
            bool spanshRemoved = PruneExplorationBodies(static body => body.IsSpanshOnly);
            if (spanshRemoved)
                changed = true;
            foreach (var b in _explorationBodies.Values)
            {
                if (string.Equals(b.DataSource, "Local+Spansh", StringComparison.OrdinalIgnoreCase))
                {
                    b.DataSource = "Local";
                    changed = true;
                }
            }
            if (changed) RebuildExplorationBodiesSnapshot();
        }

        if (!cfg.EnableEdsmSync)
        {
            if (_state.EdsmDiscoveryIntel is not null) { _state.EdsmDiscoveryIntel = null; changed = true; }
            if (PruneExplorationBodies(static body => string.Equals(body.DataSource, "EDSM", StringComparison.OrdinalIgnoreCase)))
            {
                RebuildExplorationBodiesSnapshot();
                changed = true;
            }
            if (string.Equals(_state.Shipyard.DataSource, "EDSM", StringComparison.OrdinalIgnoreCase))
            {
                _state.Shipyard = new ShipyardSnapshot();
                changed = true;
            }
            var remainingFacs = _state.SystemFactions
                .Where(static f => !string.Equals(f.DataSource, "EDSM", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (remainingFacs.Count != _state.SystemFactions.Count)
            {
                _state.SystemFactions = remainingFacs;
                changed = true;
            }
        }

        if (!cfg.EnableEliteBgsWatchlist && _state.WatchedBgsFactions.Count > 0)
        {
            _state.WatchedBgsFactions = new List<EliteBgsFactionWatchItem>();
            SyncWatchedFactionMarkers();
            changed = true;
        }

        if (!cfg.EnableInaraSync && _state.InaraProfile is not null)
        {
            _state.InaraProfile = null;
            SyncInaraProfileRows();
            changed = true;
        }

        if (!cfg.EnableEdastroDssa && _state.NearestDssaCarriers.Count > 0)
        {
            _state.NearestDssaCarriers = new List<DssaCarrierItem>();
            changed = true;
        }

        if (!cfg.EnableArdentMarketApi && _state.ArdentMarketOffers.Count > 0)
        {
            _state.ArdentMarketOffers = new List<ArdentMarketOfferItem>();
            changed = true;
        }

        return changed;
    }

    public void SyncWatchedFactionMarkers()
    {
        if (_state.SystemFactions.Count == 0)
            return;

        var watchedNames = new HashSet<string>(
            _state.WatchedBgsFactions.Select(static f => f.FactionName),
            StringComparer.OrdinalIgnoreCase);

        bool anyDiff = false;
        foreach (var f in _state.SystemFactions)
        {
            if (f.IsWatched != watchedNames.Contains(f.Name))
            {
                anyDiff = true;
                break;
            }
        }
        if (!anyDiff)
            return;

        _state.SystemFactions = _state.SystemFactions
            .Select(f =>
            {
                var copy = f.Snapshot();
                copy.IsWatched = watchedNames.Contains(copy.Name);
                return copy;
            })
            .ToList();
    }

    public void SyncInaraProfileRows()
    {
        string? wantSquadron = null;
        string? wantAllegiance = null;
        if (_state.InaraProfile is { } ip && !string.IsNullOrWhiteSpace(ip.CommanderName))
        {
            if (!string.IsNullOrWhiteSpace(ip.SquadronName))
                wantSquadron = string.IsNullOrWhiteSpace(ip.SquadronRank) ? ip.SquadronName : $"{ip.SquadronName} ({ip.SquadronRank})";
            if (!string.IsNullOrWhiteSpace(ip.PreferredAllegiance))
                wantAllegiance = ip.PreferredAllegiance;
        }

        string? curSquadron = null;
        string? curAllegiance = null;
        int curInaraCount = 0;
        foreach (var p in _state.CommanderProfile)
        {
            if (!string.Equals(p.Category, "Inara", StringComparison.OrdinalIgnoreCase))
                continue;
            curInaraCount++;
            if (string.Equals(p.Name, "Squadron", StringComparison.Ordinal))
                curSquadron = p.Value;
            else if (string.Equals(p.Name, "Allegiance", StringComparison.Ordinal))
                curAllegiance = p.Value;
        }

        int wantCount = (wantSquadron is not null ? 1 : 0) + (wantAllegiance is not null ? 1 : 0);
        if (curInaraCount == wantCount &&
            string.Equals(curSquadron, wantSquadron, StringComparison.Ordinal) &&
            string.Equals(curAllegiance, wantAllegiance, StringComparison.Ordinal))
        {
            return;
        }

        var updated = _state.CommanderProfile
            .Where(static p => !string.Equals(p.Category, "Inara", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (wantSquadron is not null)
            updated.Add(new ProfileValueItem { Category = "Inara", Name = "Squadron", Value = wantSquadron });
        if (wantAllegiance is not null)
            updated.Add(new ProfileValueItem { Category = "Inara", Name = "Allegiance", Value = wantAllegiance });
        _state.CommanderProfile = updated;
    }

    public void SyncSessionStatsToState()
    {
        DateTimeOffset utcNow = _timeProvider.GetUtcNow();
        if (_sessionStartedUtc is null && _state.IsGameDetected)
            _sessionStartedUtc = utcNow;
        if (_sessionStartCredits is null && _state.Credits > 0)
            _sessionStartCredits = _state.Credits;

        long net = _sessionStartCredits.HasValue ? _state.Credits - _sessionStartCredits.Value : 0;
        if (!_sessionStatsChanged &&
            _state.SessionStats is { } existingStats &&
            existingStats.StartedAtUtc == _sessionStartedUtc &&
            existingStats.StartCredits == _sessionStartCredits &&
            existingStats.NetCredits == net &&
            existingStats.BodiesScanned == _sessionBodiesScanned &&
            existingStats.OrganicsAnalysed == _sessionOrganicsAnalysed &&
            existingStats.MissionsCompleted == _sessionMissionsCompleted &&
            (utcNow - _lastSessionStatsTickUtc).TotalSeconds < 15)
        {
            return;
        }
        _lastSessionStatsTickUtc = utcNow;
        _sessionStatsChanged = false;

        long crPerHour = 0;
        if (_sessionStartedUtc.HasValue && net != 0)
        {
            double hours = Math.Max(1.0 / 60.0, (utcNow - _sessionStartedUtc.Value).TotalHours);
            crPerHour = JournalEventHelpers.ClampDoubleToInt64(net / hours);
        }

        int visited = _sessionVisitedSystems.Count;
        double distLy = Math.Round(_sessionDistanceLy, 1);
        var cur = _state.SessionStats;
        if (cur is not null &&
            cur.StartedAtUtc == _sessionStartedUtc &&
            cur.StartCredits == _sessionStartCredits &&
            cur.NetCredits == net &&
            cur.CreditsPerHour == crPerHour &&
            cur.SystemsVisited == visited &&
            Math.Abs(cur.TotalDistanceLy - distLy) < 0.01 &&
            cur.BodiesScanned == _sessionBodiesScanned &&
            cur.OrganicsAnalysed == _sessionOrganicsAnalysed &&
            cur.MissionsCompleted == _sessionMissionsCompleted)
        {
            return;
        }

        _state.SessionStats = new SessionStatsState
        {
            StartedAtUtc = _sessionStartedUtc,
            StartCredits = _sessionStartCredits,
            NetCredits = net,
            CreditsPerHour = crPerHour,
            SystemsVisited = visited,
            TotalDistanceLy = distLy,
            BodiesScanned = _sessionBodiesScanned,
            OrganicsAnalysed = _sessionOrganicsAnalysed,
            MissionsCompleted = _sessionMissionsCompleted
        };
    }

    public void ResetSessionStats()
    {
        _sessionStartedUtc = _timeProvider.GetUtcNow();
        _sessionStartCredits = _state.Credits;
        _sessionVisitedSystems.Clear();
        if (!string.IsNullOrWhiteSpace(_state.CurrentSystem))
            _sessionVisitedSystems.Add(_state.CurrentSystem);
        _sessionDistanceLy = 0;
        _sessionBodiesScanned = 0;
        _sessionOrganicsAnalysed = 0;
        _sessionMissionsCompleted = 0;
        SyncSessionStatsToState();
    }

    public bool SyncCurrentSystemNote(bool force = false)
    {
        string sys = _state.CurrentSystem ?? "";
        if (!force && !_systemNoteDirty && string.Equals(_lastSyncedNoteSystem, sys, StringComparison.Ordinal))
            return false;

        string prev = _state.CurrentSystemNote;
        string? note = null;
        bool found = false;
        if (!string.IsNullOrWhiteSpace(sys))
        {
            lock (ConfigService.StateSyncRoot)
            {
                found = _configService.Current.SystemNotes?.TryGetValue(sys, out note) == true;
            }
        }
        _state.CurrentSystemNote = found ? (note ?? "") : "";
        _lastSyncedNoteSystem = sys;
        _systemNoteDirty = false;
        return !string.Equals(prev, _state.CurrentSystemNote, StringComparison.Ordinal);
    }

    public void ApplyExternalEnrichment(Action<ShipState> mutator)
    {
        mutator(_state);
        SyncWatchedFactionMarkers();
        SyncInaraProfileRows();
        SyncMarketColonisationNeeds();
        _state.LastUpdated = _timeProvider.GetUtcNow().UtcDateTime;
    }

    public void MergeCommunityGoals(IReadOnlyList<CommunityGoalItem> incoming, bool isAuthoritative)
    {
        var existing = _state.CommunityGoals ?? new List<CommunityGoalItem>();
        if (isAuthoritative)
        {
            var merged = new List<CommunityGoalItem>(incoming.Count);
            foreach (var g in incoming)
            {
                var prev = FindMatchingCommunityGoal(existing, g);
                merged.Add(new CommunityGoalItem
                {
                    Id = g.Id > 0 ? g.Id : (prev?.Id ?? 0),
                    Title = g.Title,
                    StarSystem = !string.IsNullOrWhiteSpace(g.StarSystem) ? g.StarSystem : (prev?.StarSystem ?? ""),
                    StationName = !string.IsNullOrWhiteSpace(g.StationName) ? g.StationName : (prev?.StationName ?? ""),
                    ExpiryDisplay = !string.IsNullOrWhiteSpace(g.ExpiryDisplay) ? g.ExpiryDisplay : (prev?.ExpiryDisplay ?? ""),
                    CurrentTotal = g.CurrentTotal > 0 ? g.CurrentTotal : (prev?.CurrentTotal ?? 0),
                    PlayerContribution = g.PlayerContribution > 0 ? g.PlayerContribution : (prev?.PlayerContribution ?? 0),
                    TierReached = !string.IsNullOrWhiteSpace(g.TierReached) ? g.TierReached : (prev?.TierReached ?? ""),
                    TopTierName = !string.IsNullOrWhiteSpace(g.TopTierName) ? g.TopTierName : (prev?.TopTierName ?? ""),
                    TopTierBonus = !string.IsNullOrWhiteSpace(g.TopTierBonus) ? g.TopTierBonus : (prev?.TopTierBonus ?? ""),
                    NumContributors = g.NumContributors > 0 ? g.NumContributors : (prev?.NumContributors ?? 0),
                    PlayerPercentileBand = g.PlayerPercentileBand > 0 ? g.PlayerPercentileBand : (prev?.PlayerPercentileBand ?? 0),
                    PlayerInTopRank = g.PlayerInTopRank || (prev?.PlayerInTopRank ?? false),
                    IsComplete = g.IsComplete || (prev?.IsComplete ?? false),
                    ExpiryUtc = g.ExpiryUtc ?? prev?.ExpiryUtc,
                    ShipCargoCapacityHint = _state.CargoCapacity
                });
            }
            _state.CommunityGoals = merged;
        }
        else if (incoming.Count > 0)
        {
            var merged = existing.Select(static g => g.Snapshot()).ToList();

            foreach (var g in incoming)
            {
                var match = FindMatchingCommunityGoal(merged, g);
                if (match is not null)
                {
                    if (match.Id == 0 && g.Id > 0) match.Id = g.Id;
                    if (string.IsNullOrWhiteSpace(match.StarSystem)) match.StarSystem = g.StarSystem;
                    if (string.IsNullOrWhiteSpace(match.StationName)) match.StationName = g.StationName;
                    if (string.IsNullOrWhiteSpace(match.ExpiryDisplay)) match.ExpiryDisplay = g.ExpiryDisplay;
                    if (match.CurrentTotal == 0 && g.CurrentTotal > 0) match.CurrentTotal = g.CurrentTotal;
                    if (string.IsNullOrWhiteSpace(match.TierReached)) match.TierReached = g.TierReached;
                    if (string.IsNullOrWhiteSpace(match.TopTierName)) match.TopTierName = g.TopTierName;
                    if (match.NumContributors == 0 && g.NumContributors > 0) match.NumContributors = g.NumContributors;
                    if (match.PlayerPercentileBand == 0 && g.PlayerPercentileBand > 0) match.PlayerPercentileBand = g.PlayerPercentileBand;
                    if (!match.ExpiryUtc.HasValue && g.ExpiryUtc.HasValue) match.ExpiryUtc = g.ExpiryUtc;
                    match.ShipCargoCapacityHint = _state.CargoCapacity;
                }
                else
                {
                    var clone = g.Snapshot();
                    clone.ShipCargoCapacityHint = _state.CargoCapacity;
                    merged.Add(clone);
                }
            }
            _state.CommunityGoals = merged;
        }

        _state.LastUpdated = _timeProvider.GetUtcNow().UtcDateTime;
    }

    private static CommunityGoalItem? FindMatchingCommunityGoal(IReadOnlyList<CommunityGoalItem> list, CommunityGoalItem target)
    {
        if (target.Id > 0)
        {
            var byId = list.FirstOrDefault(g => g.Id == target.Id);
            if (byId is not null)
                return byId;
        }
        return list.FirstOrDefault(g => string.Equals(g.Title, target.Title, StringComparison.OrdinalIgnoreCase));
    }
}
