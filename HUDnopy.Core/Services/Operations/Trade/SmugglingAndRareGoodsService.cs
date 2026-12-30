// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Operations/Trade/SmugglingAndRareGoodsService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Headless preventive smuggling & illicit cargo protocol plus
//              persistent ~160 Ly Rare Goods route profit tracker.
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
/// Monitors stolen cargo, wanted passengers, heatsink ammo, and station/high-security approaches
/// for preventive smuggling alerts, while persisting and tracking Rare Goods distances toward ~160 Ly.
/// </summary>
public sealed class SmugglingAndRareGoodsService : ICommanderScopedService, IDisposable
{
    private readonly EliteFileWatcherService _watcher;

    private string OpsLoc(string key)
    {
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;
        return OperationsTranslations.ForLanguage(lang)[key];
    }

    private string OpsLocFmt(string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, OpsLoc(key), args);

    public void RefreshForLanguage()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        SmugglingProtocolSnapshot smuggleSnap;
        RareGoodsSnapshot rareSnap;
        double targetLy = ReadOptimalDistanceLy();
        lock (_sync)
        {
            smuggleSnap = BuildSmugglingSnapshotLocked();
            Volatile.Write(ref _currentSmuggling, smuggleSnap);
            rareSnap = BuildRareGoodsSnapshotLocked(targetLy);
            Volatile.Write(ref _currentRareGoods, rareSnap);
        }
        PublishSmugglingSnapshot(smuggleSnap);
        PublishRareGoodsSnapshot(rareSnap);
    }
    private readonly IGameEventSource _eventHub;
    private readonly ConfigService _configService;
    private string _persistencePath;
    private readonly Lock _sync = new();
    private readonly Lock _ioSync = new();
    private long _saveVersion;

    private IReadOnlyList<CargoItem>? _lastCargoRef;
    private int _lastCargoCount = -1;
    private IReadOnlyList<PassengerItem>? _lastPaxRef;
    private int _lastPaxCount = -1;
    private IReadOnlyList<ShipModuleItem>? _lastModulesRef;
    private int _lastModulesCount = -1;

    private readonly List<RareGoodPersistedLot> _rareLots = new();

    private SmugglingProtocolSnapshot _currentSmuggling = SmugglingProtocolSnapshot.Empty;
    private RareGoodsSnapshot _currentRareGoods = RareGoodsSnapshot.Empty;

    private string _currentSystem = "";
    private double[] _currentStarPos = new double[3];
    private bool _hasStarPos;

    private int _stolenTons;
    private int _wantedPassengers;
    private int _heatsinkAmmoRemaining;
    private string _currentSecurity = "";
    private string _destinationSystem = "";
    private string _destinationSecurity = "";
    private bool _atStationApproach;
    private bool _stationAlertFiredForCurrentApproach;
    private string _lastWarnedJumpSystem = "";
    private bool _docked;

    private int _disposed;

    /// <summary>Raised outside internal locks whenever the smuggling protocol snapshot changes.</summary>
    public event Action<SmugglingProtocolSnapshot>? SmugglingSnapshotUpdated;

    /// <summary>Raised outside internal locks whenever the rare goods snapshot changes.</summary>
    public event Action<RareGoodsSnapshot>? RareGoodsSnapshotUpdated;

    /// <summary>Raised outside internal locks for live tactical alerts: (title, message, isCritical).</summary>
    public event Action<string, string, bool>? TacticalAlertRequested;

    /// <summary>Latest immutable smuggling protocol snapshot.</summary>
    public SmugglingProtocolSnapshot CurrentSmugglingSnapshot => Volatile.Read(ref _currentSmuggling);

    /// <summary>Latest immutable rare goods route snapshot.</summary>
    public RareGoodsSnapshot CurrentRareGoodsSnapshot => Volatile.Read(ref _currentRareGoods);

    private const long MaxFileBytes = 2L * 1024 * 1024;
    private const int MaxRareLots = 200;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Returns a smuggling snapshot redacted for Streamer Privacy when requested.</summary>
    public SmugglingProtocolSnapshot GetSmugglingSnapshot(bool hideLocation)
    {
        var snap = CurrentSmugglingSnapshot;
        if (!hideLocation || string.IsNullOrWhiteSpace(snap.DestinationSystem))
            return snap;
        return snap with { DestinationSystem = StreamerPrivacyService.RedactedTag };
    }

    /// <summary>Returns a rare goods snapshot redacted for Streamer Privacy when requested.</summary>
    public RareGoodsSnapshot GetRareGoodsSnapshot(bool hideLocation)
    {
        var snap = CurrentRareGoodsSnapshot;
        if (!hideLocation || snap.ActiveLots == 0)
            return snap;
        var masked = new List<RareGoodLotItem>(snap.Lots.Count);
        foreach (var lot in snap.Lots)
        {
            masked.Add(lot with
            {
                OriginSystem = StreamerPrivacyService.RedactedTag,
                OriginX = 0,
                OriginY = 0,
                OriginZ = 0
            });
        }
        return snap with { Lots = masked };
    }

    /// <summary>
    /// Initializes the smuggling and rare goods service, loading any persisted rare lots from disk.
    /// </summary>
    public SmugglingAndRareGoodsService(
        EliteFileWatcherService watcher,
        IGameEventSource eventHub,
        ConfigService configService,
        string? persistencePath = null)
    {
        _watcher = watcher ?? throw new ArgumentNullException(nameof(watcher));
        _eventHub = eventHub ?? throw new ArgumentNullException(nameof(eventHub));
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _persistencePath = ResolvePersistencePath(configService, persistencePath);

        LoadPersistedLots();

        var initialState = _watcher.State;
        if (initialState is not null)
        {
            double initTargetLy = ReadOptimalDistanceLy();
            lock (_sync)
                ApplyShipStateLocked(initialState, isLiveOrReplay: false, initTargetLy, redactAlertLocation: false, out _, out _, out _);
        }

        _watcher.StateUpdated += OnStateUpdated;
        _eventHub.JournalEventReceived += OnJournalEventReceived;
    }

    /// <summary>
    /// Clears all persisted rare commodity lots and publishes the updated snapshot.
    /// </summary>
    public void ClearRareGoods()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        double targetLy;
        lock (ConfigService.StateSyncRoot)
            targetLy = Math.Clamp(_configService.Current.RareGoodsOptimalDistanceLy, 80, 250);

        RareGoodsSnapshot snap;
        RareGoodsPersistenceDto dto;
        string path;
        long version;
        lock (_sync)
        {
            _rareLots.Clear();
            path = _persistencePath;
            version = ++_saveVersion;
            dto = SnapshotPersistenceLocked();
            snap = BuildRareGoodsSnapshotLocked(targetLy);
            Volatile.Write(ref _currentRareGoods, snap);
        }

        SavePersistedLots(path, version, dto);
        PublishRareGoodsSnapshot(snap);
    }

    /// <summary>
    /// Isolates Rare Goods storage to a specific commander profile directory.
    /// </summary>
    public void SwitchCommanderDirectory(string? commanderDirectory, bool isInitialAdoption = false)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(commanderDirectory))
            return;

        string targetPath = Path.Combine(Path.GetFullPath(commanderDirectory.Trim()), "rare-goods.json");
        lock (_sync)
        {
            if (string.Equals(_persistencePath, targetPath, PathComparison))
                return;
        }

        double targetLy = ReadOptimalDistanceLy();
        SmugglingProtocolSnapshot? smuggleSnap = null;
        RareGoodsSnapshot snap;

        lock (_ioSync)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            bool exists = File.Exists(targetPath);
            List<RareGoodPersistedLot>? loaded = exists ? ReadLotsFromDisk(targetPath) : null;
            string? jsonToSave = null;

            lock (_sync)
            {
                if (string.Equals(_persistencePath, targetPath, PathComparison))
                    return;

                _persistencePath = targetPath;
                _saveVersion++;

                if (loaded is not null)
                {
                    _rareLots.Clear();
                    _rareLots.AddRange(loaded);
                }
                else if (isInitialAdoption && !exists)
                {
                    if (_rareLots.Count > 0)
                        jsonToSave = JsonSerializer.Serialize(SnapshotPersistenceLocked(), CoreJsonContext.Default.RareGoodsPersistenceDto);
                }
                else
                {
                    _rareLots.Clear();
                }

                if (!isInitialAdoption)
                {
                    _currentSystem = "";
                    _hasStarPos = false;
                    Array.Clear(_currentStarPos);
                    _stolenTons = 0;
                    _wantedPassengers = 0;
                    _heatsinkAmmoRemaining = 0;
                    _currentSecurity = "";
                    _destinationSystem = "";
                    _destinationSecurity = "";
                    _atStationApproach = false;
                    _stationAlertFiredForCurrentApproach = false;
                    _lastWarnedJumpSystem = "";
                    _docked = false;
                    _lastCargoRef = null;
                    _lastCargoCount = -1;
                    _lastPaxRef = null;
                    _lastPaxCount = -1;
                    _lastModulesRef = null;
                    _lastModulesCount = -1;
                    smuggleSnap = BuildSmugglingSnapshotLocked();
                    Volatile.Write(ref _currentSmuggling, smuggleSnap);
                }

                snap = BuildRareGoodsSnapshotLocked(targetLy);
                Volatile.Write(ref _currentRareGoods, snap);
            }

            if (jsonToSave is not null)
            {
                try { JournalEventHelpers.AtomicWriteUtf8File(targetPath, jsonToSave); }
                catch (Exception ex) { AppDiagnosticsLogger.Error("SmugglingAndRareGoods", "Failed to adopt rare goods.", ex); }
            }
        }

        if (smuggleSnap is not null)
            PublishSmugglingSnapshot(smuggleSnap);
        PublishRareGoodsSnapshot(snap);
    }

    /// <summary>
    /// Builds a concise smuggling status summary for COVAS zero-LLM queries.
    /// </summary>
    public string BuildSmugglingSummary()
    {
        var snap = CurrentSmugglingSnapshot;
        if (!snap.HasIllicitCargo && !snap.HasWantedPassengers)
        {
            return OpsLocFmt("smuggleVoiceClearFmt", snap.HeatsinkAmmoRemaining);
        }

        return OpsLocFmt("smuggleVoiceRiskFmt", snap.RiskLevel, snap.StolenTons, snap.WantedPassengerCount, snap.HeatsinkAmmoRemaining, snap.ProtocolAdvice);
    }

    /// <summary>
    /// Builds a concise rare goods distance status summary for COVAS zero-LLM queries.
    /// </summary>
    public string BuildRareGoodsSummary()
    {
        var snap = CurrentRareGoodsSnapshot;
        if (snap.ActiveLots == 0)
            return string.Create(CultureInfo.InvariantCulture, $"No rare goods currently tracked. Target sell distance is {snap.OptimalTargetLy:0} light years.");

        StreamerPrivacySettings privacy;
        lock (ConfigService.StateSyncRoot)
            privacy = StreamerPrivacyService.CaptureSettings(_configService.Current);
        bool hideLoc = StreamerPrivacyService.ShouldRedact(privacy, "tts") && privacy.HideLocation;

        var lead = snap.Lots.OrderByDescending(l => l.CurrentDistanceLy).First();
        string origin = hideLoc ? StreamerPrivacyService.RedactedTag : lead.OriginSystem;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"Tracking {snap.TotalTons} tons across {snap.ActiveLots} rare lots ({snap.OptimalReadyCount} near optimal {snap.OptimalTargetLy:0} light years). Furthest lot: {lead.Quantity} tons of {lead.CommodityName} from {origin} at {lead.CurrentDistanceLy:0.0} light years.");
    }

    private void OnStateUpdated(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0 || state is null || _watcher.IsReplayMode)
            return;

        SmugglingProtocolSnapshot? smuggleSnap = null;
        RareGoodsSnapshot? rareSnap = null;
        RareGoodsPersistenceDto? dtoToSave = null;
        string savePath = "";
        long saveVersion = 0;
        List<(string Title, string Message, bool Critical)>? alerts = null;

        double targetLy;
        bool redactAlertLocation;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            targetLy = Math.Clamp(cfg.RareGoodsOptimalDistanceLy, 80, 250);
            var privacy = StreamerPrivacyService.CaptureSettings(cfg);
            redactAlertLocation = StreamerPrivacyService.ShouldRedact(privacy, "alert") && privacy.HideLocation;
        }

        lock (_sync)
        {
            ApplyShipStateLocked(state, isLiveOrReplay: true, targetLy, redactAlertLocation, out smuggleSnap, out rareSnap, out alerts);
            if (rareSnap is not null && alerts is { Count: > 0 })
            {
                savePath = _persistencePath;
                saveVersion = ++_saveVersion;
                dtoToSave = SnapshotPersistenceLocked();
            }
        }

        if (dtoToSave is not null)
            SavePersistedLots(savePath, saveVersion, dtoToSave);

        if (smuggleSnap is not null)
            PublishSmugglingSnapshot(smuggleSnap);

        if (rareSnap is not null)
            PublishRareGoodsSnapshot(rareSnap);

        PublishAlerts(alerts);
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 || gameEvent.IsReplay || _watcher.IsReplayMode)
            return;

        bool isLive = !gameEvent.IsHistorical;
        bool alertsEnabled;
        double targetLy;
        bool redactAlertLocation;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            alertsEnabled = cfg.EnableSmugglingProtocolAlerts;
            targetLy = Math.Clamp(cfg.RareGoodsOptimalDistanceLy, 80, 250);
            var privacy = StreamerPrivacyService.CaptureSettings(cfg);
            redactAlertLocation = StreamerPrivacyService.ShouldRedact(privacy, "alert") && privacy.HideLocation;
        }

        SmugglingProtocolSnapshot? smuggleSnap = null;
        RareGoodsSnapshot? rareSnap = null;
        RareGoodsPersistenceDto? dtoToSave = null;
        string savePath = "";
        long saveVersion = 0;
        List<(string Title, string Message, bool Critical)>? alerts = null;

        lock (_sync)
        {
            bool smuggleChanged = false;
            bool rareChanged = false;
            bool saveNeeded = false;

            switch (gameEvent.EventType)
            {
                case "Location":
                case "FSDJump":
                case "CarrierJump":
                {
                    string sys = JsonElementExtensions.GetStr(gameEvent.Data, "StarSystem") ?? "";
                    if (!string.IsNullOrWhiteSpace(sys))
                        _currentSystem = sys;
                    if (!string.IsNullOrEmpty(_destinationSystem) || !string.IsNullOrEmpty(_destinationSecurity))
                    {
                        _destinationSystem = "";
                        _destinationSecurity = "";
                        smuggleChanged = true;
                    }

                    string sec = JsonElementExtensions.GetStr(gameEvent.Data, "SystemSecurity_Localised") ?? "";
                    if (string.IsNullOrWhiteSpace(sec))
                        sec = JsonElementExtensions.GetStr(gameEvent.Data, "SystemSecurity") ?? "";
                    if (!string.IsNullOrWhiteSpace(sec))
                    {
                        _currentSecurity = CleanSecurityLabel(sec);
                        smuggleChanged = true;
                    }

                    if (TryReadStarPos(gameEvent.Data, out double sx, out double sy, out double sz))
                    {
                        _currentStarPos[0] = sx;
                        _currentStarPos[1] = sy;
                        _currentStarPos[2] = sz;
                        _hasStarPos = true;
                        rareChanged = true;

                        if (CheckOptimalRareAlertsLocked(isLive, targetLy, redactAlertLocation, out alerts))
                            saveNeeded = true;
                    }

                    if (string.Equals(gameEvent.EventType, "FSDJump", StringComparison.Ordinal))
                    {
                        _atStationApproach = false;
                        _stationAlertFiredForCurrentApproach = false;
                        _docked = false;
                        smuggleChanged = true;
                    }
                    break;
                }

                case "FSDTarget":
                case "StartJump":
                {
                    if (string.Equals(gameEvent.EventType, "StartJump", StringComparison.OrdinalIgnoreCase))
                    {
                        string jumpType = JsonElementExtensions.GetStr(gameEvent.Data, "JumpType") ?? "";
                        if (string.Equals(jumpType, "Supercruise", StringComparison.OrdinalIgnoreCase))
                            break;
                    }

                    string targetSys = JsonElementExtensions.GetStr(gameEvent.Data, "StarSystem") ?? "";
                    if (string.IsNullOrWhiteSpace(targetSys))
                        targetSys = JsonElementExtensions.GetStr(gameEvent.Data, "Name") ?? "";
                    if (!string.IsNullOrWhiteSpace(targetSys))
                    {
                        if (!string.Equals(_destinationSystem, targetSys, StringComparison.OrdinalIgnoreCase))
                            _destinationSecurity = "";
                        _destinationSystem = targetSys;
                        smuggleChanged = true;
                    }

                    string targetSec = JsonElementExtensions.GetStr(gameEvent.Data, "SystemSecurity_Localised") ?? "";
                    if (string.IsNullOrWhiteSpace(targetSec))
                        targetSec = JsonElementExtensions.GetStr(gameEvent.Data, "SystemSecurity") ?? "";
                    if (!string.IsNullOrWhiteSpace(targetSec))
                    {
                        _destinationSecurity = CleanSecurityLabel(targetSec);
                        smuggleChanged = true;
                    }

                    if (isLive && alertsEnabled &&
                        (_stolenTons > 0 || _wantedPassengers > 0) &&
                        IsMediumOrHighSecurity(_destinationSecurity) &&
                        !string.IsNullOrWhiteSpace(_destinationSystem) &&
                        !string.Equals(_lastWarnedJumpSystem, _destinationSystem, StringComparison.OrdinalIgnoreCase))
                    {
                        _lastWarnedJumpSystem = _destinationSystem;
                        alerts ??= new();
                        string visibleDest = redactAlertLocation ? StreamerPrivacyService.RedactedTag : _destinationSystem;
                        alerts.Add((
                            OpsLoc("smuggleJumpAlertTitle"),
                            OpsLocFmt("smuggleJumpAlertBodyFmt", visibleDest, _destinationSecurity, _stolenTons, _wantedPassengers),
                            true));
                    }
                    break;
                }

                case "SupercruiseExit":
                {
                    string bodyType = JsonElementExtensions.GetStr(gameEvent.Data, "BodyType") ?? "";
                    if (string.Equals(bodyType, "Station", StringComparison.OrdinalIgnoreCase) && !_docked)
                    {
                        _atStationApproach = true;
                        smuggleChanged = true;

                        if (isLive && alertsEnabled &&
                            (_stolenTons > 0 || _wantedPassengers > 0) &&
                            !_stationAlertFiredForCurrentApproach)
                        {
                            _stationAlertFiredForCurrentApproach = true;
                            alerts ??= new();
                            alerts.Add((
                                OpsLoc("smuggleStationAlertTitle"),
                                OpsLocFmt("smuggleStationAlertBodyFmt", _stolenTons, _wantedPassengers, _heatsinkAmmoRemaining),
                                true));
                        }
                    }
                    break;
                }

                case "Docked":
                {
                    _docked = true;
                    _atStationApproach = false;
                    _stationAlertFiredForCurrentApproach = false;
                    _lastWarnedJumpSystem = "";
                    _destinationSystem = "";
                    _destinationSecurity = "";
                    smuggleChanged = true;
                    break;
                }

                case "Undocked":
                {
                    _docked = false;
                    _atStationApproach = false;
                    _stationAlertFiredForCurrentApproach = false;
                    _destinationSystem = "";
                    _destinationSecurity = "";
                    smuggleChanged = true;
                    break;
                }

                case "Died":
                case "SelfDestruct":
                {
                    if (isLive && _rareLots.Count > 0)
                    {
                        _rareLots.Clear();
                        rareChanged = true;
                        saveNeeded = true;
                    }
                    break;
                }

                case "MarketBuy":
                {
                    if (!isLive)
                        break;
                    string type = JsonElementExtensions.GetStr(gameEvent.Data, "Type") ?? "";
                    string loc = JsonElementExtensions.GetStr(gameEvent.Data, "Type_Localised") ?? "";
                    int count = JsonElementExtensions.GetInt(gameEvent.Data, "Count") ?? 0;
                    long buyPrice = Math.Max(0, JsonElementExtensions.GetLong(gameEvent.Data, "BuyPrice") ?? 0);

                    if (count > 0 && RareGoodsCatalog.TryGetDisplayName(type, loc, out string key, out string displayName))
                    {
                        EnsureOriginCoordsLocked();
                        string originSystem = string.IsNullOrWhiteSpace(_currentSystem) || _currentSystem == "---"
                            ? "Unknown"
                            : _currentSystem;
                        bool canMerge = !string.Equals(originSystem, "Unknown", StringComparison.OrdinalIgnoreCase) && _hasStarPos;
                        var existing = canMerge
                            ? _rareLots.FirstOrDefault(l =>
                                l.HasOriginCoords &&
                                string.Equals(l.CommodityKey, key, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(l.OriginSystem, originSystem, StringComparison.OrdinalIgnoreCase))
                            : null;

                        if (existing is not null)
                        {
                            long nextQty = (long)existing.Quantity + count;
                            decimal totalCost = ((decimal)existing.UnitBuyPrice * existing.Quantity) + ((decimal)buyPrice * count);
                            existing.Quantity = (int)Math.Min(int.MaxValue, nextQty);
                            existing.UnitBuyPrice = existing.Quantity > 0
                                ? (long)Math.Min(long.MaxValue, Math.Round(totalCost / existing.Quantity))
                                : buyPrice;
                            existing.AlertFired = false;
                        }
                        else if (_rareLots.Count < MaxRareLots)
                        {
                            _rareLots.Add(new RareGoodPersistedLot
                            {
                                CommodityKey = key,
                                CommodityName = displayName,
                                Quantity = count,
                                UnitBuyPrice = buyPrice,
                                OriginSystem = originSystem,
                                OriginX = _hasStarPos ? _currentStarPos[0] : 0,
                                OriginY = _hasStarPos ? _currentStarPos[1] : 0,
                                OriginZ = _hasStarPos ? _currentStarPos[2] : 0,
                                HasOriginCoords = _hasStarPos,
                                AlertFired = false
                            });
                        }

                        rareChanged = true;
                        saveNeeded = true;
                    }
                    break;
                }

                case "MarketSell":
                case "EjectCargo":
                {
                    if (!isLive)
                        break;
                    string type = JsonElementExtensions.GetStr(gameEvent.Data, "Type") ?? "";
                    string loc = JsonElementExtensions.GetStr(gameEvent.Data, "Type_Localised") ?? "";
                    int count = JsonElementExtensions.GetInt(gameEvent.Data, "Count") ?? 0;
                    if (count <= 0)
                        count = 1;

                    if (RareGoodsCatalog.TryGetDisplayName(type, loc, out string key, out _))
                    {
                        int remainingToRemove = count;
                        for (int i = 0; i < _rareLots.Count && remainingToRemove > 0; i++)
                        {
                            var lot = _rareLots[i];
                            if (!string.Equals(lot.CommodityKey, key, StringComparison.OrdinalIgnoreCase))
                                continue;

                            int take = Math.Min(lot.Quantity, remainingToRemove);
                            lot.Quantity -= take;
                            remainingToRemove -= take;
                            rareChanged = true;
                            saveNeeded = true;
                        }

                        _rareLots.RemoveAll(l => l.Quantity <= 0);
                    }
                    break;
                }
            }

            if (smuggleChanged)
            {
                smuggleSnap = BuildSmugglingSnapshotLocked();
                Volatile.Write(ref _currentSmuggling, smuggleSnap);
            }

            if (rareChanged)
            {
                rareSnap = BuildRareGoodsSnapshotLocked(targetLy);
                Volatile.Write(ref _currentRareGoods, rareSnap);
                if (saveNeeded)
                {
                    savePath = _persistencePath;
                    saveVersion = ++_saveVersion;
                    dtoToSave = SnapshotPersistenceLocked();
                }
            }
        }

        if (dtoToSave is not null)
            SavePersistedLots(savePath, saveVersion, dtoToSave);

        if (smuggleSnap is not null)
            PublishSmugglingSnapshot(smuggleSnap);

        if (rareSnap is not null)
            PublishRareGoodsSnapshot(rareSnap);

        PublishAlerts(alerts);
    }

    private void ApplyShipStateLocked(
        ShipState state,
        bool isLiveOrReplay,
        double targetLy,
        bool redactAlertLocation,
        out SmugglingProtocolSnapshot? smuggleSnap,
        out RareGoodsSnapshot? rareSnap,
        out List<(string Title, string Message, bool Critical)>? alerts)
    {
        smuggleSnap = null;
        rareSnap = null;
        alerts = null;

        int stolen = _stolenTons;
        if (!ReferenceEquals(state.CargoInventory, _lastCargoRef) ||
            (state.CargoInventory?.Count ?? -1) != _lastCargoCount)
        {
            _lastCargoRef = state.CargoInventory;
            _lastCargoCount = state.CargoInventory?.Count ?? -1;
            stolen = 0;
            if (state.CargoInventory is not null)
            {
                foreach (var item in state.CargoInventory)
                {
                    if (item is not null)
                        stolen += Math.Max(0, item.Stolen);
                }
            }
        }

        int wanted = _wantedPassengers;
        if (!ReferenceEquals(state.PassengerManifest, _lastPaxRef) ||
            (state.PassengerManifest?.Count ?? -1) != _lastPaxCount)
        {
            _lastPaxRef = state.PassengerManifest;
            _lastPaxCount = state.PassengerManifest?.Count ?? -1;
            wanted = 0;
            if (state.PassengerManifest is not null)
            {
                foreach (var pax in state.PassengerManifest)
                {
                    if (pax is not null && pax.Wanted)
                        wanted += Math.Max(1, pax.Count ?? 1);
                }
            }
        }

        int heatsinkAmmo = _heatsinkAmmoRemaining;
        if (!ReferenceEquals(state.ShipModules, _lastModulesRef) ||
            (state.ShipModules?.Count ?? -1) != _lastModulesCount)
        {
            _lastModulesRef = state.ShipModules;
            _lastModulesCount = state.ShipModules?.Count ?? -1;
            heatsinkAmmo = 0;
            if (state.ShipModules is not null)
            {
                foreach (var mod in state.ShipModules)
                {
                    if (mod is null)
                        continue;
                    if ((mod.Item ?? "").Contains("heatsink", StringComparison.OrdinalIgnoreCase) ||
                        (mod.DisplayName ?? "").Contains("heatsink", StringComparison.OrdinalIgnoreCase))
                    {
                        heatsinkAmmo += Math.Max(0, mod.AmmoInClip ?? 0) + Math.Max(0, mod.AmmoInHopper ?? 0);
                    }
                }
            }
        }

        string cleanSec = CleanSecurityLabel(state.SecurityLevel);
        bool dockedNow = state.Docked;

        bool smuggleDirty =
            stolen != _stolenTons ||
            wanted != _wantedPassengers ||
            heatsinkAmmo != _heatsinkAmmoRemaining ||
            dockedNow != _docked ||
            (!string.IsNullOrWhiteSpace(cleanSec) && !string.Equals(cleanSec, _currentSecurity, StringComparison.Ordinal));

        _stolenTons = stolen;
        _wantedPassengers = wanted;
        _heatsinkAmmoRemaining = heatsinkAmmo;
        _docked = dockedNow;
        if (!string.IsNullOrWhiteSpace(cleanSec))
            _currentSecurity = cleanSec;

        if (!string.IsNullOrWhiteSpace(state.CurrentSystem) && state.CurrentSystem != "---")
            _currentSystem = state.CurrentSystem;

        bool rareDirty = false;
        if (state.StarPos is { Length: >= 3 } pos &&
            double.IsFinite(pos[0]) && double.IsFinite(pos[1]) && double.IsFinite(pos[2]))
        {
            bool moved = !_hasStarPos ||
                Math.Abs(_currentStarPos[0] - pos[0]) > 0.001 ||
                Math.Abs(_currentStarPos[1] - pos[1]) > 0.001 ||
                Math.Abs(_currentStarPos[2] - pos[2]) > 0.001;

            _currentStarPos[0] = pos[0];
            _currentStarPos[1] = pos[1];
            _currentStarPos[2] = pos[2];
            _hasStarPos = true;

            if (moved && _rareLots.Count > 0)
            {
                rareDirty = true;
                CheckOptimalRareAlertsLocked(isLiveOrReplay, targetLy, redactAlertLocation, out alerts);
            }
        }

        if (smuggleDirty)
        {
            smuggleSnap = BuildSmugglingSnapshotLocked();
            Volatile.Write(ref _currentSmuggling, smuggleSnap);
        }

        if (rareDirty)
        {
            rareSnap = BuildRareGoodsSnapshotLocked(targetLy);
            Volatile.Write(ref _currentRareGoods, rareSnap);
        }
    }

    private void EnsureOriginCoordsLocked()
    {
        if (_hasStarPos)
            return;

        var st = _watcher.State;
        if (st is null)
            return;

        if (string.IsNullOrWhiteSpace(_currentSystem) && !string.IsNullOrWhiteSpace(st.CurrentSystem) && st.CurrentSystem != "---")
            _currentSystem = st.CurrentSystem;

        if (st.StarPos is { Length: >= 3 } pos &&
            double.IsFinite(pos[0]) && double.IsFinite(pos[1]) && double.IsFinite(pos[2]))
        {
            _currentStarPos[0] = pos[0];
            _currentStarPos[1] = pos[1];
            _currentStarPos[2] = pos[2];
            _hasStarPos = true;
        }
    }

    private bool CheckOptimalRareAlertsLocked(
        bool isLiveOrReplay,
        double targetLy,
        bool redactAlertLocation,
        out List<(string Title, string Message, bool Critical)>? alerts)
    {
        alerts = null;
        if (!isLiveOrReplay || !_hasStarPos || _rareLots.Count == 0)
            return false;

        bool updatedAnyFlag = false;

        foreach (var lot in _rareLots)
        {
            if (lot.AlertFired)
                continue;

            double dist = ComputeDistanceLyLocked(lot);
            if (dist >= targetLy)
            {
                lot.AlertFired = true;
                updatedAnyFlag = true;
                alerts ??= new();
                string visibleOrigin = redactAlertLocation ? StreamerPrivacyService.RedactedTag : lot.OriginSystem;
                alerts.Add((
                    OpsLoc("rareAlertTitle"),
                    OpsLocFmt("rareAlertBodyFmt", lot.CommodityName, lot.Quantity, visibleOrigin, dist.ToString("0.0", CultureInfo.InvariantCulture)),
                    false));
            }
        }

        return updatedAnyFlag;
    }

    private double ComputeDistanceLyLocked(RareGoodPersistedLot lot)
    {
        if (!_hasStarPos || !lot.HasOriginCoords)
            return 0;

        double dx = _currentStarPos[0] - lot.OriginX;
        double dy = _currentStarPos[1] - lot.OriginY;
        double dz = _currentStarPos[2] - lot.OriginZ;
        double dist = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
        return double.IsFinite(dist) ? Math.Round(dist, 1) : 0;
    }

    private SmugglingProtocolSnapshot BuildSmugglingSnapshotLocked()
    {
        bool hasIllicit = _stolenTons > 0;
        bool hasWanted = _wantedPassengers > 0;
        string destSys = !string.IsNullOrWhiteSpace(_destinationSystem) ? _destinationSystem : _currentSystem;
        string destSec = !string.IsNullOrWhiteSpace(_destinationSecurity) ? _destinationSecurity : _currentSecurity;

        string risk;
        string advice;
        if (!hasIllicit && !hasWanted)
        {
            risk = "CLEAR";
            advice = OpsLoc("smuggleAdviceClean");
        }
        else if (_atStationApproach || IsMediumOrHighSecurity(destSec))
        {
            risk = "HIGH";
            advice = OpsLocFmt("smuggleAdviceHighFmt", _heatsinkAmmoRemaining);
        }
        else
        {
            risk = "CAUTION";
            advice = OpsLocFmt("smuggleAdviceCautionFmt", _heatsinkAmmoRemaining);
        }

        string summary = OpsLocFmt("smuggleSummaryFmt", risk, _stolenTons, _wantedPassengers, _heatsinkAmmoRemaining);

        return new SmugglingProtocolSnapshot(
            HasIllicitCargo: hasIllicit,
            HasWantedPassengers: hasWanted,
            StolenTons: _stolenTons,
            WantedPassengerCount: _wantedPassengers,
            HeatsinkAmmoRemaining: _heatsinkAmmoRemaining,
            DestinationSystem: destSys,
            DestinationSecurity: destSec,
            RiskLevel: risk,
            ProtocolAdvice: advice,
            SummaryText: summary);
    }

    private RareGoodsSnapshot BuildRareGoodsSnapshotLocked(double targetLy)
    {
        if (_rareLots.Count == 0)
        {
            return new RareGoodsSnapshot(
                ActiveLots: 0,
                TotalTons: 0,
                OptimalReadyCount: 0,
                MaxDistanceLy: 0,
                OptimalTargetLy: targetLy,
                SummaryText: OpsLocFmt("rareNoLotsSummaryFmt", targetLy.ToString("0", CultureInfo.InvariantCulture)),
                Lots: Array.Empty<RareGoodLotItem>());
        }

        var items = new List<RareGoodLotItem>(_rareLots.Count);
        int totalTons = 0;
        int readyCount = 0;
        double maxDist = 0;

        foreach (var lot in _rareLots)
        {
            double dist = ComputeDistanceLyLocked(lot);
            double pct = Math.Min(100.0, Math.Round((dist / targetLy) * 100.0, 1));
            bool ready = dist >= (targetLy - 10.0);
            string badge = dist >= targetLy ? OpsLoc("rareBadgeOptimal") : (ready ? OpsLoc("rareBadgeNearPeak") : OpsLoc("rareBadgeInTransit"));

            totalTons += lot.Quantity;
            if (ready) readyCount++;
            if (dist > maxDist) maxDist = dist;

            items.Add(new RareGoodLotItem(
                CommodityKey: lot.CommodityKey,
                CommodityName: lot.CommodityName,
                Quantity: lot.Quantity,
                UnitBuyPrice: lot.UnitBuyPrice,
                OriginSystem: lot.OriginSystem,
                OriginX: lot.OriginX,
                OriginY: lot.OriginY,
                OriginZ: lot.OriginZ,
                CurrentDistanceLy: dist,
                OptimalPercent: pct,
                IsOptimalReady: ready,
                DistanceDisplay: string.Create(CultureInfo.InvariantCulture, $"{dist:0.0} / {targetLy:0} Ly"),
                StatusBadge: badge));
        }

        string summary = OpsLocFmt(
            "rareSummaryFmt",
            items.Count,
            totalTons,
            readyCount,
            (targetLy - 10).ToString("0", CultureInfo.InvariantCulture),
            maxDist.ToString("0.0", CultureInfo.InvariantCulture));

        return new RareGoodsSnapshot(
            ActiveLots: items.Count,
            TotalTons: totalTons,
            OptimalReadyCount: readyCount,
            MaxDistanceLy: maxDist,
            OptimalTargetLy: targetLy,
            SummaryText: summary,
            Lots: items);
    }

    private RareGoodsPersistenceDto SnapshotPersistenceLocked() => new()
    {
        Lots = _rareLots.Select(l => new RareGoodPersistedLot
        {
            CommodityKey = l.CommodityKey,
            CommodityName = l.CommodityName,
            Quantity = l.Quantity,
            UnitBuyPrice = l.UnitBuyPrice,
            OriginSystem = l.OriginSystem,
            OriginX = l.OriginX,
            OriginY = l.OriginY,
            OriginZ = l.OriginZ,
            HasOriginCoords = l.HasOriginCoords,
            AlertFired = l.AlertFired
        }).ToList()
    };

    private double ReadOptimalDistanceLy()
    {
        lock (ConfigService.StateSyncRoot)
            return Math.Clamp(_configService.Current.RareGoodsOptimalDistanceLy, 80, 250);
    }

    private void LoadPersistedLots()
    {
        string path;
        lock (_sync)
            path = _persistencePath;

        double targetLy = ReadOptimalDistanceLy();
        lock (_ioSync)
        {
            var loaded = ReadLotsFromDisk(path);
            if (loaded is null)
                return;
            lock (_sync)
            {
                _rareLots.Clear();
                _rareLots.AddRange(loaded);
                var snap = BuildRareGoodsSnapshotLocked(targetLy);
                Volatile.Write(ref _currentRareGoods, snap);
            }
        }
    }

    private static List<RareGoodPersistedLot>? ReadLotsFromDisk(string path)
    {
        try
        {
            if (!File.Exists(path) || JournalEventHelpers.HasReparsePointInPath(path))
                return null;
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > MaxFileBytes)
                return null;

            string json = File.ReadAllText(path);
            var dto = JsonSerializer.Deserialize(json, CoreJsonContext.Default.RareGoodsPersistenceDto);
            if (dto?.Lots is null)
                return null;

            var result = new List<RareGoodPersistedLot>();
            foreach (var lot in dto.Lots)
            {
                if (lot is null || lot.Quantity <= 0 || string.IsNullOrWhiteSpace(lot.CommodityKey) || result.Count >= MaxRareLots)
                    continue;
                bool finiteCoords = double.IsFinite(lot.OriginX) && double.IsFinite(lot.OriginY) && double.IsFinite(lot.OriginZ);
                result.Add(new RareGoodPersistedLot
                {
                    CommodityKey = lot.CommodityKey.Trim(),
                    CommodityName = string.IsNullOrWhiteSpace(lot.CommodityName) ? lot.CommodityKey.Trim() : lot.CommodityName.Trim(),
                    Quantity = lot.Quantity,
                    UnitBuyPrice = Math.Max(0, lot.UnitBuyPrice),
                    OriginSystem = string.IsNullOrWhiteSpace(lot.OriginSystem) ? "Unknown" : lot.OriginSystem.Trim(),
                    OriginX = finiteCoords ? lot.OriginX : 0,
                    OriginY = finiteCoords ? lot.OriginY : 0,
                    OriginZ = finiteCoords ? lot.OriginZ : 0,
                    HasOriginCoords = lot.HasOriginCoords && finiteCoords,
                    AlertFired = lot.AlertFired
                });
            }
            return result;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Error("SmugglingAndRareGoods", "Failed to load persisted rare goods.", ex);
            return null;
        }
    }

    private void SavePersistedLots(string path, long version, RareGoodsPersistenceDto dto)
    {
        try
        {
            string json = JsonSerializer.Serialize(dto, CoreJsonContext.Default.RareGoodsPersistenceDto);
            lock (_ioSync)
            {
                lock (_sync)
                {
                    if (!string.Equals(path, _persistencePath, PathComparison) || version != _saveVersion)
                        return;
                }

                JournalEventHelpers.AtomicWriteUtf8File(path, json);
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Error("SmugglingAndRareGoods", "Failed to persist rare goods.", ex);
        }
    }

    private static string ResolvePersistencePath(ConfigService configService, string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return explicitPath;

        string? configDir = Path.GetDirectoryName(configService.ConfigFilePath);
        if (!string.IsNullOrWhiteSpace(configDir))
            return Path.Combine(configDir, "rare-goods.json");

        return HttpClientHeaderDefaults.GetLocalDataPath("rare-goods.json");
    }

    private static string CleanSecurityLabel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "---")
            return "";

        string s = raw.Trim();
        if (s.Contains("high", StringComparison.OrdinalIgnoreCase)) return "High";
        if (s.Contains("medium", StringComparison.OrdinalIgnoreCase)) return "Medium";
        if (s.Contains("low", StringComparison.OrdinalIgnoreCase)) return "Low";
        if (s.Contains("anarchy", StringComparison.OrdinalIgnoreCase) || s.Contains("lawless", StringComparison.OrdinalIgnoreCase)) return "Anarchy";
        return s;
    }

    private static bool IsMediumOrHighSecurity(string security) =>
        security.Contains("High", StringComparison.OrdinalIgnoreCase) ||
        security.Contains("Medium", StringComparison.OrdinalIgnoreCase);

    private static bool TryReadStarPos(JsonElement data, out double x, out double y, out double z)
    {
        x = y = z = 0;
        if (data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("StarPos", out var arr) &&
            arr.ValueKind == JsonValueKind.Array &&
            arr.GetArrayLength() >= 3 &&
            arr[0].ValueKind == JsonValueKind.Number &&
            arr[1].ValueKind == JsonValueKind.Number &&
            arr[2].ValueKind == JsonValueKind.Number &&
            arr[0].TryGetDouble(out x) &&
            arr[1].TryGetDouble(out y) &&
            arr[2].TryGetDouble(out z) &&
            double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z))
        {
            return true;
        }
        return false;
    }

    private void PublishSmugglingSnapshot(SmugglingProtocolSnapshot snapshot)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(SmugglingSnapshotUpdated))
        {
            try { handler(snapshot); }
            catch (Exception ex) { AppDiagnosticsLogger.Error("SmugglingAndRareGoods", "Smuggling snapshot subscriber failed.", ex); }
        }
    }

    private void PublishRareGoodsSnapshot(RareGoodsSnapshot snapshot)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(RareGoodsSnapshotUpdated))
        {
            try { handler(snapshot); }
            catch (Exception ex) { AppDiagnosticsLogger.Error("SmugglingAndRareGoods", "Rare goods snapshot subscriber failed.", ex); }
        }
    }

    private void PublishAlerts(List<(string Title, string Message, bool Critical)>? alerts)
    {
        if (Volatile.Read(ref _disposed) != 0 || alerts is null || alerts.Count == 0)
            return;

        foreach (var (title, message, critical) in alerts)
        {
            foreach (var handler in Delegate.EnumerateInvocationList(TacticalAlertRequested))
            {
                try { handler(title, message, critical); }
                catch (Exception ex) { AppDiagnosticsLogger.Error("SmugglingAndRareGoods", "Tactical alert subscriber failed.", ex); }
            }
        }
    }

    /// <summary>Unsubscribes cleanly from telemetry feeds; safe against double-dispose.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _watcher.StateUpdated -= OnStateUpdated;
        _eventHub.JournalEventReceived -= OnJournalEventReceived;
    }
}
