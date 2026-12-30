// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Alerts/AlertService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Real-time alert evaluation engine for ship telemetry, missions, and Journal milestones.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Real-time alert evaluation engine for ship telemetry, missions, and Journal milestones.
/// </summary>
public sealed partial class AlertService : IDisposable
{
    private const int MaximumHistory = 20;
    private const int MaxTrackedAnomalies = 512;
    private const int MaxSeenGalnetIds = 512;
    private const int MaxReportedServiceErrors = 64;
    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Action<AppConfig> _onConfigChanged;
    private int _disposed;
    private readonly Lock _alertsLock = new();
    private readonly Lock _evalLock = new();
    private List<Action>? _activeEvalDispatches;
    private bool _pendingAlertsChanged;
    private int _evalDepth;
    private int _activeOrDismissedCount;
    private int _alertsVersion;
    private int _cachedAlertsVersion = -1;
    private string _cachedAlertsLang = "";
    private bool _cachedAlertsPrivacy;
    private AlertNotification[] _cachedAlertsSnapshot = Array.Empty<AlertNotification>();
    private readonly List<AlertNotification> _alerts = new();
    private readonly Dictionary<string, AlertNotification> _activeAlerts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _dismissedConditions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _missionAlertConditions = new(StringComparer.OrdinalIgnoreCase);
    private StateSnapshot? _previousState;
    private bool _initializedMissionConditions;
    private bool _wasExoCanSampleNext;
    private bool _exoClearedHysteresis;
    private int _lastExoSamplesCount;
    private string _lastExoSpecies = "";
    private double? _lastFuelPctRounded;
    private int? _lastFuelLowThresholdUsed;
    private int? _lastFuelCritThresholdUsed;
    private double? _lastHullPctRounded;
    private int? _lastHullThresholdUsed;
    private double? _lastHighGravRounded;
    private bool _canopyProtocolBannerActive;
    private bool _wasLimpetsReminderActive;
    private bool _wasHighGravityActive;
    private bool _wasRouteFuelWarningActive;
    private bool _wasScoWarningActive;
    private DateTimeOffset _lastScoReserveWarnUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastScoHeatWarnUtc = DateTimeOffset.MinValue;
    private readonly FlightSafetyCopilotService _flightSafetyCopilot = new();
    internal FlightSafetyCopilotService FlightSafetyCopilot => _flightSafetyCopilot;
    private int _srvDistStage;
    private bool _wasSrvLowFuelActive;
    private bool _srvCargoReminderArmed;
    private int _lastSrvCargoTons;
    private bool _wasFsdWearActive;
    private bool _wasOdysseyO2Danger;
    private bool _wasOdysseyHpDanger;
    private bool _wasOdysseyTempDanger;
    private bool _wasOdysseyTempWarnActive;
    private bool _wasCombatGearActive;
    private bool _wasSupercruiseAssistActive;
    private bool _wasOdysseySuitShieldsUp;
    private DateTimeOffset _lastThargoidAlertUtc = DateTimeOffset.MinValue;
    private readonly Lock _reportedServiceErrorsLock = new();
    private readonly Dictionary<string, string> _reportedServiceErrors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _reportedServiceOrder = new();
    private readonly HashSet<string> _seenGalnetArticleIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _seenGalnetArticleOrder = new();
    private bool _galnetSeeded;
    private bool _wasCargoFullActive;
    private bool _wasFuelScoopFullActive;
    private bool _wasScoopingFuel;
    private DateTimeOffset _lastScoopingFuelUtc = DateTimeOffset.MinValue;
    private bool _wasSilentRunningActive;
    private bool _wasSilentRunningAccidental;
    private bool _wasFlightAssistOffActive;
    private bool _wasCarrierTritiumLowActive;
    private bool _wasShieldsDownInMainShip;
    private bool _lastTargetHadShields;
    private string _lastTargetKey = "";
    private string _lastWantedTargetKey = "";
    private string _lastMassacreTargetKey = "";
    private string _lastKnownPilotTargetKey = "";
    private DateTimeOffset _lastUnderAttackUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastPipAdvisorUtc = DateTimeOffset.MinValue;
    private string _lastPipAdviceCode = "";
    private int _lastPipAdviceUrgency;

    public TacticalEncounterService? TacticalEncounters { get; set; }
    public StreamerPrivacyService? StreamerPrivacy { get; set; }
    public ShipIntegrityService? ShipIntegrity { get; set; }

    /// <summary>Latest thread-safe Supercruise Overdrive (SCO) fuel-burn monitor snapshot.</summary>
    public ScoMonitorSnapshot CurrentSco => _flightSafetyCopilot.CurrentSco;

    /// <summary>Latest thread-safe SRV auto-dismiss / fuel / cargo copilot snapshot.</summary>
    public SrvCopilotSnapshot CurrentSrv => _flightSafetyCopilot.CurrentSrv;
    private string _lastBulkTaxSignature = "";
    private bool _lastBulkTaxDocked;
    private string _lastBulkTaxStation = "";
    private MarketSnapshot? _lastBulkTaxMarketRef;
    private IReadOnlyList<CargoItem>? _lastBulkTaxCargoRef;
    private IReadOnlyList<ShipModuleItem>? _lastEvaluatedShipModulesRef;
    private string? _lastIllicitLegalState;
    private IReadOnlyList<CargoItem>? _lastIllicitCargoRef;
    private IReadOnlyList<PassengerItem>? _lastIllicitPassengersRef;
    private string _lastShipIntegrityAlertKey = "";
    private string _lastRouteFinalSystem = "";
    private bool _hadActiveRoute;
    private volatile bool _inCombatNow;
    private bool _hasIllicitCargoOrPassengers;
    private bool _hasStealthReason;
    private volatile bool _nearStationNormalSpace;
    private string _pledgedPower = "";
    private DateTimeOffset _lastHeatWarningAlertUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastHeatDamageAlertUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastHeatDamageNotificationUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastUnderAttackAlertUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastEmergencyDropAlertUtc = DateTimeOffset.MinValue;
    private string _lastFirstDiscoverySystem = "";
    private string _lastMegashipMaintWarningKey = "";
    private DateTimeOffset? _lastCarrierDepartureNotified5m;
    private DateTimeOffset? _lastCarrierDepartureNotified1m;
    private DateTimeOffset _lastMissionExpiryEvalUtc = DateTimeOffset.MinValue;
    private IReadOnlyList<MissionItem>? _lastMissionsRef;
    private int _lastMissionsCount = -1;
    private readonly HashSet<string> _scratchMissionConditions = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _scratchRemovedConditions = new();
    private readonly List<(string ItemName, string StationName, DateTimeOffset ArrivalUtc)> _pendingTransfers = new();
    private readonly Dictionary<string, int> _warnedDamagedModuleLevel = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _warnedFullMaterials = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, string> _lastCgState = new();
    private readonly HashSet<string> _warnedAnomalyBodies = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _warnedAnomalyBodiesOrder = new();
    private string _lastHgeNotifiedSystem = "";

    public IReadOnlyList<AlertNotification> Alerts
    {
        get
        {
            string language;
            lock (ConfigService.StateSyncRoot)
                language = _configService.Current.InterfaceLanguage;

            StreamerPrivacySettings? privacySettings = StreamerPrivacy?.GetSettingsSnapshot();
            bool privacyActive = privacySettings is { } ps && StreamerPrivacyService.ShouldRedact(ps, "alert");
            ShipState? rawState = privacyActive ? _fileWatcher.State : null;
            lock (_alertsLock)
            {
                if (_cachedAlertsVersion == _alertsVersion &&
                    string.Equals(_cachedAlertsLang, language, StringComparison.Ordinal) &&
                    _cachedAlertsPrivacy == privacyActive &&
                    !privacyActive)
                {
                    return _cachedAlertsSnapshot;
                }

                if (_alerts.Count == 0)
                {
                    _cachedAlertsSnapshot = Array.Empty<AlertNotification>();
                }
                else
                {
                    var arr = new AlertNotification[_alerts.Count];
                    for (int i = 0; i < _alerts.Count; i++)
                    {
                        var translated = CoreAlertTranslations.Translate(_alerts[i], language);
                        if (privacyActive && privacySettings is { } activeSettings)
                        {
                            translated = translated with
                            {
                                Title = StreamerPrivacyService.RedactFreeText(translated.Title, rawState, activeSettings, "alert"),
                                Message = StreamerPrivacyService.RedactFreeText(translated.Message, rawState, activeSettings, "alert")
                            };
                        }
                        arr[i] = translated;
                    }
                    _cachedAlertsSnapshot = arr;
                }
                _cachedAlertsVersion = _alertsVersion;
                _cachedAlertsLang = language;
                _cachedAlertsPrivacy = privacyActive;
                return _cachedAlertsSnapshot;
            }
        }
    }

    /// <summary>
    /// Returns live active banner alert counts grouped by severity with zero translation,
    /// privacy redaction, or list allocations (for Prometheus /metrics and Hardware API).
    /// </summary>
    public (int Total, int Info, int Warning, int Critical) GetActiveBannerSeverityCounts()
    {
        List<(string AlertId, AlertSeverity Severity)> snapshot;
        lock (_alertsLock)
        {
            if (_activeAlerts.Count == 0)
                return (0, 0, 0, 0);
            snapshot = new List<(string, AlertSeverity)>(_activeAlerts.Count);
            foreach (var alert in _activeAlerts.Values)
                snapshot.Add((alert.AlertId, alert.Severity));
        }

        int info = 0;
        int warning = 0;
        int critical = 0;
        lock (ConfigService.StateSyncRoot)
        {
            var prefs = _configService.Current.AlertPreferences;
            if (prefs is null)
                return (0, 0, 0, 0);
            foreach (var (alertId, severity) in snapshot)
            {
                if (!prefs.TryGetValue(alertId, out var pref) ||
                    pref is null ||
                    !pref.VisualEnabled ||
                    !string.Equals(AlertChannelPreferences.NormalizeVisualStyle(pref.VisualStyle), "banner", StringComparison.Ordinal))
                {
                    continue;
                }
                switch (severity)
                {
                    case AlertSeverity.Critical: critical++; break;
                    case AlertSeverity.Warning: warning++; break;
                    default: info++; break;
                }
            }
        }
        return (info + warning + critical, info, warning, critical);
    }

    public IReadOnlyList<AlertNotification> ActiveAlerts
    {
        get
        {
            StreamerPrivacySettings? privacySettings = StreamerPrivacy?.GetSettingsSnapshot();
            bool privacyActive = privacySettings is { } ps && StreamerPrivacyService.ShouldRedact(ps, "alert");
            ShipState? rawState = privacyActive ? _fileWatcher.State : null;

            List<AlertNotification> rawActive;
            lock (_alertsLock)
            {
                if (_activeAlerts.Count == 0)
                    return Array.Empty<AlertNotification>();
                rawActive = new List<AlertNotification>(_activeAlerts.Values);
            }

            List<AlertNotification>? bannerMatches = null;
            lock (ConfigService.StateSyncRoot)
            {
                string language = _configService.Current.InterfaceLanguage;
                var prefs = _configService.Current.AlertPreferences;
                if (prefs is null)
                    return Array.Empty<AlertNotification>();

                foreach (var alert in rawActive)
                {
                    if (prefs.TryGetValue(alert.AlertId, out var pref) &&
                        pref is not null &&
                        pref.VisualEnabled &&
                        string.Equals(AlertChannelPreferences.NormalizeVisualStyle(pref.VisualStyle), "banner", StringComparison.Ordinal))
                    {
                        (bannerMatches ??= new List<AlertNotification>(rawActive.Count))
                            .Add(CoreAlertTranslations.Translate(alert, language));
                    }
                }
            }

            if (bannerMatches is null || bannerMatches.Count == 0)
                return Array.Empty<AlertNotification>();

            if (privacyActive && privacySettings is { } activeSettings)
            {
                for (int i = 0; i < bannerMatches.Count; i++)
                {
                    var item = bannerMatches[i];
                    bannerMatches[i] = item with
                    {
                        Title = StreamerPrivacyService.RedactFreeText(item.Title, rawState, activeSettings, "alert"),
                        Message = StreamerPrivacyService.RedactFreeText(item.Message, rawState, activeSettings, "alert")
                    };
                }
            }

            bannerMatches.Sort(static (a, b) =>
            {
                int sev = b.Severity.CompareTo(a.Severity);
                return sev != 0 ? sev : b.Timestamp.CompareTo(a.Timestamp);
            });
            return bannerMatches;
        }
    }

    public event Action<AlertNotification>? AlertRaised;
    public event Action<AlertNotification, AlertChannelPreferences>? AlertTriggered;
    public event Action? AlertsChanged;

    public AlertService(ConfigService configService, EliteFileWatcherService fileWatcher, GameEventHub gameEvents)
    {
        _configService = configService;
        _fileWatcher = fileWatcher;
        _gameEvents = gameEvents;
        NormalizePreferences();
        _previousState = Capture(fileWatcher.State);
        _onConfigChanged = _ =>
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            NormalizePreferences();
            DispatchOrQueue(RaiseAlertsChanged);
        };
        fileWatcher.StateUpdated += OnStateUpdated;
        gameEvents.JournalEventReceived += OnJournalEvent;
        _configService.ConfigChanged += _onConfigChanged;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _fileWatcher.StateUpdated -= OnStateUpdated;
        _gameEvents.JournalEventReceived -= OnJournalEvent;
        _configService.ConfigChanged -= _onConfigChanged;
    }

    private void DispatchOrQueue(Action callback)
    {
        if (_evalLock.IsHeldByCurrentThread)
        {
            (_activeEvalDispatches ??= new List<Action>()).Add(callback);
            return;
        }
        callback();
    }

    private void QueueAlertsChanged()
    {
        if (_evalLock.IsHeldByCurrentThread)
        {
            _pendingAlertsChanged = true;
            return;
        }
        RaiseAlertsChanged();
    }

    private void RaiseAlertsChanged()
    {
        foreach (var handler in Delegate.EnumerateInvocationList(AlertsChanged))
        {
            try { handler(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("AlertService", $"AlertsChanged subscriber error: {ex.Message}"); }
        }
    }

    private void RaiseAlertRaised(AlertNotification notification)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(AlertRaised))
        {
            try { handler(notification); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("AlertService", $"AlertRaised subscriber error: {ex.Message}"); }
        }
    }

    private void RaiseAlertTriggered(AlertNotification notification, AlertChannelPreferences preferences)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(AlertTriggered))
        {
            try { handler(notification, preferences); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("AlertService", $"AlertTriggered subscriber error: {ex.Message}"); }
        }
    }

    private void RunSynchronizedEvaluation<TState>(TState state, Action<AlertService, TState> evaluate)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        List<Action>? pending = null;
        bool pendingAlertsChanged = false;
        lock (_evalLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            _evalDepth++;
            try
            {
                evaluate(this, state);
            }
            finally
            {
                _evalDepth--;
                if (_evalDepth == 0)
                {
                    pending = _activeEvalDispatches;
                    _activeEvalDispatches = null;
                    pendingAlertsChanged = _pendingAlertsChanged;
                    _pendingAlertsChanged = false;
                }
            }
        }

        if (pending is not null)
        {
            foreach (var dispatch in pending)
                dispatch();
        }

        if (pendingAlertsChanged)
            RaiseAlertsChanged();
    }

    private void NormalizePreferences()
    {
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            cfg.FuelLowThresholdPercent = Math.Clamp(cfg.FuelLowThresholdPercent, 2, 100);
            cfg.FuelCriticalThresholdPercent = Math.Clamp(cfg.FuelCriticalThresholdPercent, 1, cfg.FuelLowThresholdPercent - 1);
            cfg.HullCriticalThresholdPercent = Math.Clamp(cfg.HullCriticalThresholdPercent, 1, 99);
            cfg.MissionExpiryWarningHours = Math.Clamp(cfg.MissionExpiryWarningHours, 2, 720);
            cfg.MissionExpiryCriticalHours = Math.Clamp(cfg.MissionExpiryCriticalHours, 1, cfg.MissionExpiryWarningHours - 1);
            cfg.CargoFullThresholdPercent = Math.Clamp(cfg.CargoFullThresholdPercent, 50, 100);
            cfg.FsdHealthThresholdPercent = Math.Clamp(cfg.FsdHealthThresholdPercent, 20, 95);
            cfg.HighGravityThresholdG = double.IsFinite(cfg.HighGravityThresholdG)
                ? Math.Clamp(cfg.HighGravityThresholdG, 0.5, 5.0)
                : 1.5;
            cfg.AlertToastDurationSeconds = Math.Clamp(cfg.AlertToastDurationSeconds, 3, 15);

            var configured = cfg.AlertPreferences;
            if (configured == null)
                cfg.AlertPreferences = configured = AlertDefinitions.CreateDefaultPreferences();
            configured.Remove("material-low");

            Dictionary<string, AlertChannelPreferences>? defaults = null;
            foreach (var definition in AlertDefinitions.All)
            {
                if (!configured.TryGetValue(definition.Id, out var pref) || pref is null)
                {
                    defaults ??= AlertDefinitions.CreateDefaultPreferences();
                    configured[definition.Id] = defaults[definition.Id];
                }
                else
                {
                    pref.VisualStyle = AlertChannelPreferences.NormalizeVisualStyle(pref.VisualStyle);
                }
            }
        }
    }

    private HashSet<string> SnapshotBannerAlertIds()
    {
        lock (ConfigService.StateSyncRoot)
        {
            var prefs = _configService.Current.AlertPreferences;
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (prefs is null)
                return ids;
            foreach (var kv in prefs)
            {
                if (kv.Value is not null &&
                    kv.Value.VisualEnabled &&
                    string.Equals(AlertChannelPreferences.NormalizeVisualStyle(kv.Value.VisualStyle), "banner", StringComparison.Ordinal))
                {
                    ids.Add(kv.Key);
                }
            }
            return ids;
        }
    }

    public static bool IsConditionAlert(string? alertId) =>
        AlertDefinitions.IsConditionAlert(alertId);

    public bool IsAlertStillRelevant(string? alertId, string? notificationId)
    {
        if (string.IsNullOrEmpty(alertId) || !IsConditionAlert(alertId))
            return true;

        lock (_alertsLock)
        {
            if (!string.IsNullOrWhiteSpace(notificationId))
            {
                foreach (var active in _activeAlerts.Values)
                {
                    if (string.Equals(active.Id, notificationId, StringComparison.Ordinal))
                        return true;
                }
                return false;
            }

            foreach (var active in _activeAlerts.Values)
            {
                if (string.Equals(active.AlertId, alertId, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Dismisses a single active condition alert by notification ID (e.g. from the top alert banner).
    /// </summary>
    public bool DismissActiveAlert(string? notificationId)
    {
        if (string.IsNullOrWhiteSpace(notificationId))
            return false;

        bool removed = false;
        lock (_alertsLock)
        {
            var match = _activeAlerts
                .FirstOrDefault(kvp => string.Equals(kvp.Value.Id, notificationId, StringComparison.Ordinal));
            if (match.Key is not null)
            {
                removed = _activeAlerts.Remove(match.Key);
                if (removed)
                {
                    if (string.Equals(match.Key, "cockpit-breach", StringComparison.OrdinalIgnoreCase))
                        _canopyProtocolBannerActive = false;
                    if (ShouldSuppressDismissedCondition(match.Key, match.Value.AlertId))
                        _dismissedConditions.Add(match.Key);
                    _alertsVersion++;
                }
                Volatile.Write(ref _activeOrDismissedCount, _activeAlerts.Count + _dismissedConditions.Count);
            }
        }

        if (removed)
            QueueAlertsChanged();
        return removed;
    }

    /// <summary>
    /// Dismisses all currently active visible banner alerts (e.g. via COVAS voice command).
    /// </summary>
    public int DismissAllActiveAlerts()
    {
        var bannerIds = SnapshotBannerAlertIds();
        int count = 0;
        lock (_alertsLock)
        {
            var entriesToRemove = _activeAlerts
                .Where(kvp => bannerIds.Contains(kvp.Value.AlertId))
                .ToList();
            count = entriesToRemove.Count;
            if (count == 0)
                return 0;
            foreach (var entry in entriesToRemove)
            {
                _activeAlerts.Remove(entry.Key);
                if (string.Equals(entry.Key, "cockpit-breach", StringComparison.OrdinalIgnoreCase))
                    _canopyProtocolBannerActive = false;
                if (ShouldSuppressDismissedCondition(entry.Key, entry.Value.AlertId))
                    _dismissedConditions.Add(entry.Key);
            }
            _alertsVersion++;
            Volatile.Write(ref _activeOrDismissedCount, _activeAlerts.Count + _dismissedConditions.Count);
        }
        QueueAlertsChanged();
        return count;
    }

    private static bool ShouldSuppressDismissedCondition(string key, string alertId) =>
        AlertDefinitions.IsConditionAlert(alertId) ||
        key.StartsWith("mission-expiry:", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Tracks new GalNet feed articles and raises a galnet-news notification when fresh articles arrive.
    /// </summary>
    public void NotifyGalnetArticles(IReadOnlyList<GalnetArticle> articles)
    {
        if (Volatile.Read(ref _disposed) != 0 || articles is null || articles.Count == 0)
            return;

        GalnetArticle? newestUnseen = null;
        lock (_alertsLock)
        {
            if (!_galnetSeeded)
            {
                foreach (var a in articles)
                {
                    string key = !string.IsNullOrWhiteSpace(a.Id) ? a.Id : a.Title;
                    if (!string.IsNullOrWhiteSpace(key))
                        TrackSeenGalnetIdLocked(key);
                }
                _galnetSeeded = true;
                return;
            }

            foreach (var a in articles)
            {
                string key = !string.IsNullOrWhiteSpace(a.Id) ? a.Id : a.Title;
                if (string.IsNullOrWhiteSpace(key))
                    continue;
                if (TrackSeenGalnetIdLocked(key))
                    newestUnseen ??= a;
            }
        }

        if (newestUnseen is not null)
        {
            NotifyActivity(
                "galnet-news",
                "Nueva noticia GalNet",
                $"GalNet: {newestUnseen.Title}",
                AlertSeverity.Information,
                DateTimeOffset.Now,
                "galnetNewsTitle",
                "galnetNews",
                newestUnseen.Title);
        }
    }

    private bool TrackSeenGalnetIdLocked(string key)
    {
        if (!_seenGalnetArticleIds.Add(key))
            return false;

        _seenGalnetArticleOrder.Enqueue(key);
        while (_seenGalnetArticleOrder.Count > MaxSeenGalnetIds &&
               _seenGalnetArticleOrder.TryDequeue(out string? evicted))
        {
            _seenGalnetArticleIds.Remove(evicted);
        }
        return true;
    }

    private bool TryMarkAnomalyBodyWarned(string dedupKey)
    {
        if (!_warnedAnomalyBodies.Add(dedupKey))
            return false;

        _warnedAnomalyBodiesOrder.Enqueue(dedupKey);
        while (_warnedAnomalyBodiesOrder.Count > MaxTrackedAnomalies &&
               _warnedAnomalyBodiesOrder.TryDequeue(out string? evicted))
        {
            _warnedAnomalyBodies.Remove(evicted);
        }
        return true;
    }

    private void ResetSessionTrackingState()
    {
        _inCombatNow = false;
        _hasIllicitCargoOrPassengers = false;
        _hasStealthReason = false;
        _nearStationNormalSpace = false;
        _wasExoCanSampleNext = false;
        _exoClearedHysteresis = false;
        _lastExoSamplesCount = 0;
        _lastExoSpecies = "";
        _lastFuelPctRounded = null;
        _lastFuelLowThresholdUsed = null;
        _lastFuelCritThresholdUsed = null;
        _lastHullPctRounded = null;
        _lastHullThresholdUsed = null;
        _lastHighGravRounded = null;
        lock (_alertsLock)
            _canopyProtocolBannerActive = false;
        _wasLimpetsReminderActive = false;
        _wasHighGravityActive = false;
        _wasRouteFuelWarningActive = false;
        _wasScoWarningActive = false;
        _lastScoReserveWarnUtc = DateTimeOffset.MinValue;
        _lastScoHeatWarnUtc = DateTimeOffset.MinValue;
        _srvDistStage = 0;
        _wasSrvLowFuelActive = false;
        _srvCargoReminderArmed = false;
        _lastSrvCargoTons = 0;
        _flightSafetyCopilot.Reset();
        _wasFsdWearActive = false;
        _wasOdysseyO2Danger = false;
        _wasOdysseyHpDanger = false;
        _wasOdysseyTempDanger = false;
        _wasOdysseyTempWarnActive = false;
        _wasCombatGearActive = false;
        _wasSupercruiseAssistActive = false;
        _wasOdysseySuitShieldsUp = false;
        _wasCargoFullActive = false;
        _lastBulkTaxSignature = "";
        _lastBulkTaxDocked = false;
        _lastBulkTaxStation = "";
        _lastBulkTaxMarketRef = null;
        _lastBulkTaxCargoRef = null;
        _lastEvaluatedShipModulesRef = null;
        _lastIllicitLegalState = null;
        _lastIllicitCargoRef = null;
        _lastIllicitPassengersRef = null;
        _lastShipIntegrityAlertKey = "";
        _wasFuelScoopFullActive = false;
        _wasScoopingFuel = false;
        _lastScoopingFuelUtc = DateTimeOffset.MinValue;
        _wasSilentRunningActive = false;
        _wasSilentRunningAccidental = false;
        _wasFlightAssistOffActive = false;
        _wasCarrierTritiumLowActive = false;
        _wasShieldsDownInMainShip = false;
        _lastTargetHadShields = false;
        _lastTargetKey = "";
        _lastWantedTargetKey = "";
        _lastMassacreTargetKey = "";
        _lastKnownPilotTargetKey = "";
        _lastUnderAttackUtc = DateTimeOffset.MinValue;
        _lastPipAdvisorUtc = DateTimeOffset.MinValue;
        _lastPipAdviceCode = "";
        _lastPipAdviceUrgency = 0;
        _lastRouteFinalSystem = "";
        _hadActiveRoute = false;
        _pledgedPower = "";
        _lastHeatWarningAlertUtc = DateTimeOffset.MinValue;
        _lastHeatDamageAlertUtc = DateTimeOffset.MinValue;
        _lastHeatDamageNotificationUtc = DateTimeOffset.MinValue;
        _lastUnderAttackAlertUtc = DateTimeOffset.MinValue;
        _lastEmergencyDropAlertUtc = DateTimeOffset.MinValue;
        _lastThargoidAlertUtc = DateTimeOffset.MinValue;
        _lastFirstDiscoverySystem = "";
        _lastMegashipMaintWarningKey = "";
        _lastCarrierDepartureNotified5m = null;
        _lastCarrierDepartureNotified1m = null;
        _lastMissionExpiryEvalUtc = DateTimeOffset.MinValue;
        _lastMissionsRef = null;
        _lastMissionsCount = -1;
        _pendingTransfers.Clear();
        _lastCgState.Clear();
        _warnedAnomalyBodies.Clear();
        _warnedAnomalyBodiesOrder.Clear();
        _lastHgeNotifiedSystem = "";
        _warnedDamagedModuleLevel.Clear();
        _warnedFullMaterials.Clear();
    }

    /// <summary>
    /// Reports an external integration error (e.g. Frontier cAPI token expiry or EDDN/EDSM/Inara failure) once per failure state.
    /// </summary>
    public void ReportExternalServiceError(string serviceName, string reason)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(serviceName))
            return;

        lock (_reportedServiceErrorsLock)
        {
            if (_reportedServiceErrors.TryGetValue(serviceName, out string? existingReason) &&
                string.Equals(existingReason, reason, StringComparison.Ordinal))
            {
                return;
            }

            if (!_reportedServiceErrors.ContainsKey(serviceName))
            {
                _reportedServiceOrder.Enqueue(serviceName);
                while (_reportedServiceOrder.Count > MaxReportedServiceErrors &&
                       _reportedServiceOrder.TryDequeue(out string? evicted))
                {
                    _reportedServiceErrors.Remove(evicted);
                }
            }
            _reportedServiceErrors[serviceName] = reason;
        }
        NotifyActivity(
            "external-service-error",
            "Error en servicio externo",
            $"{serviceName}: {reason}",
            AlertSeverity.Warning,
            DateTimeOffset.Now,
            "externalServiceErrorTitle",
            "externalServiceError",
            serviceName,
            reason);
    }

    public void NotifyPluginAlert(string title, string message)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(message))
            return;
        string cleanTitle = string.IsNullOrWhiteSpace(title) ? "Plugin" : title.Trim();
        NotifyActivity(
            "plugin-alert",
            cleanTitle,
            $"{cleanTitle}: {message.Trim()}",
            AlertSeverity.Information,
            DateTimeOffset.Now,
            "pluginAlertTitle",
            "pluginAlertBody",
            cleanTitle,
            message.Trim());
    }

    /// <summary>
    /// Emits a localized HUD/voice notification for a watched BGS faction post-tick delta or state shift.
    /// </summary>
    public void NotifyBgsWatchlistChange(BgsWatchChangeEvent change)
    {
        if (Volatile.Read(ref _disposed) != 0 || change is null || string.IsNullOrWhiteSpace(change.FactionName))
            return;

        string infStr = double.IsFinite(change.CurrentInfluencePercent)
            ? $"{change.CurrentInfluencePercent.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}%"
            : "—";
        string deltaStr = double.IsFinite(change.DeltaPercent)
            ? (change.DeltaPercent > 0
                ? $"+{change.DeltaPercent.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}%"
                : $"{change.DeltaPercent.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}%")
            : "—";
        string stateDisplay = string.Equals(change.PreviousState, change.CurrentState, StringComparison.OrdinalIgnoreCase) ||
                              string.IsNullOrWhiteSpace(change.PreviousState)
            ? (string.IsNullOrWhiteSpace(change.CurrentState) ? "None" : change.CurrentState)
            : $"{change.PreviousState} -> {change.CurrentState}";
        var severity = string.Equals(change.ChangeKind, "conflict", StringComparison.OrdinalIgnoreCase)
            ? AlertSeverity.Warning
            : AlertSeverity.Information;

        NotifyActivity(
            "bgs-watchlist-change",
            $"BGS: {change.FactionName}",
            $"{change.FactionName} ({change.SystemName}): {infStr} ({deltaStr}) · {stateDisplay}",
            severity,
            DateTimeOffset.Now,
            "bgsWatchlistChangeTitle",
            "bgsWatchlistChangeBody",
            change.FactionName,
            change.SystemName,
            infStr,
            deltaStr,
            stateDisplay);
    }

    /// <summary>
    /// Emits a localized notification when the docked station sells wanted build or stock upgrade modules.
    /// </summary>
    public void NotifyOutfittingMatch(OutfittingComparatorSnapshot snap)
    {
        if (Volatile.Read(ref _disposed) != 0 || snap is null || snap.StationMatches.Count == 0)
            return;

        string station = string.IsNullOrWhiteSpace(snap.StationName) ? "Station" : snap.StationName;
        string top = snap.StationMatches[0].DisplayName;
        NotifyActivity(
            "outfitting-match",
            $"Outfitting Match ({station})",
            $"{station}: {snap.StationMatches.Count} build/upgrade match(es) including {top}.",
            AlertSeverity.Information,
            DateTimeOffset.Now,
            "outfittingMatchTitle",
            "outfittingMatchBody",
            station,
            snap.StationMatches.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            top);
    }

    /// <summary>
    /// Emits a discreet rebuy/insurance coverage risk alert when liquid credits fall below the safety threshold.
    /// </summary>
    public void NotifyRebuyRisk(RebuyAuditSnapshot snap)
    {
        if (Volatile.Read(ref _disposed) != 0 || snap is null || snap.RebuyCost <= 0)
            return;

        string creditsStr = $"{snap.Credits:N0} CR";
        string rebuyStr = $"{snap.RebuyCost:N0} CR";
        string ratioStr = double.IsFinite(snap.CoverageRatio)
            ? $"{snap.CoverageRatio.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}x"
            : "—";

        if (string.Equals(snap.RiskLevel, "critical", StringComparison.OrdinalIgnoreCase))
        {
            NotifyActivity(
                "rebuy-risk",
                "Rebuy Insurance Risk",
                $"CRITICAL: Liquid credits ({creditsStr}) are below ship rebuy cost ({rebuyStr}, {ratioStr}).",
                AlertSeverity.Critical,
                DateTimeOffset.Now,
                "rebuyRiskTitle",
                "rebuyRiskCriticalBody",
                creditsStr,
                rebuyStr,
                ratioStr);
        }
        else if (string.Equals(snap.RiskLevel, "warning", StringComparison.OrdinalIgnoreCase))
        {
            NotifyActivity(
                "rebuy-risk",
                "Rebuy Insurance Risk",
                $"Low rebuy margin: {creditsStr} vs {rebuyStr} rebuy ({ratioStr}, safety target {snap.MinimumSafeMultiplier}x).",
                AlertSeverity.Warning,
                DateTimeOffset.Now,
                "rebuyRiskTitle",
                "rebuyRiskWarningBody",
                creditsStr,
                rebuyStr,
                ratioStr,
                snap.MinimumSafeMultiplier.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// Emits a critical canopy-breach emergency notification with calibrated O2 time, synthesis charges, and repair dock info.
    /// </summary>
    public void NotifyCanopyBreachProtocol(CanopyBreachSnapshot snap)
    {
        if (Volatile.Read(ref _disposed) != 0 || snap is null || !snap.Active)
            return;

        lock (_alertsLock)
            _canopyProtocolBannerActive = true;

        string repairLabel = string.IsNullOrWhiteSpace(snap.NearestRepairStation)
            ? "—"
            : $"{snap.NearestRepairSystem} · {snap.NearestRepairStation}";

        NotifyActivity(
            "cockpit-breach",
            "Canopy Breach Protocol",
            $"CANOPY BREACH! O2 {snap.RemainingDisplay} (Grade {snap.LifeSupportGrade}) · Synth x{snap.SynthesisChargesAvailable} · Repair: {repairLabel}.",
            AlertSeverity.Critical,
            DateTimeOffset.Now,
            "canopyProtocolTitle",
            "canopyProtocolBody",
            snap.RemainingDisplay,
            snap.SynthesisChargesAvailable.ToString(System.Globalization.CultureInfo.InvariantCulture),
            repairLabel);
    }

    /// <summary>
    /// Clears a previously reported external service error once the service recovers.
    /// </summary>
    public void ClearExternalServiceError(string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
            return;
        lock (_reportedServiceErrorsLock)
        {
            if (_reportedServiceErrors.Remove(serviceName) && _reportedServiceOrder.Count > 0)
            {
                int remaining = _reportedServiceOrder.Count;
                for (int i = 0; i < remaining; i++)
                {
                    if (_reportedServiceOrder.TryDequeue(out string? entry) &&
                        !string.Equals(entry, serviceName, StringComparison.OrdinalIgnoreCase))
                    {
                        _reportedServiceOrder.Enqueue(entry);
                    }
                }
            }
        }
    }

    private void NotifyActivity(
        string alertId,
        string fallbackTitle,
        string fallbackMessage,
        AlertSeverity severity,
        DateTimeOffset timestamp,
        string titleKey,
        string messageKey,
        params object[] messageArgs)
    {
        Notify(new AlertNotification(
            Guid.NewGuid().ToString("N"),
            alertId,
            fallbackTitle,
            fallbackMessage,
            severity,
            timestamp)
        {
            Localization = new ActivityAlertLocalization(titleKey, Array.Empty<object>(), messageKey, messageArgs)
        });
    }

    private void SetTransitionCondition(
        string alertId,
        bool canDetectTransition,
        bool wasActive,
        bool isActive,
        string title,
        string message,
        AlertSeverity severity,
        AlertLocalization localization)
    {
        if (!isActive)
            SetCondition(alertId, false, "", "", severity);
        else if (canDetectTransition && !wasActive)
            SetCondition(alertId, true, title, message, severity, localization);
    }

    private void ClearConditionIfActive(string conditionKey)
    {
        if (Volatile.Read(ref _activeOrDismissedCount) == 0)
            return;

        bool changed;
        lock (_alertsLock)
        {
            changed = _activeAlerts.Remove(conditionKey);
            _dismissedConditions.Remove(conditionKey);
            if (string.Equals(conditionKey, "cockpit-breach", StringComparison.OrdinalIgnoreCase))
                _canopyProtocolBannerActive = false;
            if (changed)
                _alertsVersion++;
            Volatile.Write(ref _activeOrDismissedCount, _activeAlerts.Count + _dismissedConditions.Count);
        }

        if (changed)
            QueueAlertsChanged();
    }

    private bool IsCanopyProtocolBannerActive()
    {
        lock (_alertsLock)
            return _canopyProtocolBannerActive;
    }

    private void SetCondition(string alertId, bool isActive, string title, string message, AlertSeverity severity, AlertLocalization? localization = null)
        => SetCondition(alertId, isActive, title, message, severity, alertId, true, localization);

    private void SetCondition(
        string alertId,
        bool isActive,
        string title,
        string message,
        AlertSeverity severity,
        string conditionKey,
        bool notify,
        AlertLocalization? localization = null,
        bool forceRenotify = false)
    {
        if (!isActive)
        {
            ClearConditionIfActive(conditionKey);
            return;
        }

        AlertNotification? notification = null;
        bool changed = false;

        lock (_alertsLock)
        {
            if (_dismissedConditions.Contains(conditionKey))
                return;

            bool wasActive = _activeAlerts.TryGetValue(conditionKey, out var existing);
            if (!wasActive || existing!.Severity != severity || forceRenotify)
            {
                notification = new AlertNotification(
                    Guid.NewGuid().ToString("N"),
                    alertId,
                    title,
                    message,
                    severity,
                    DateTimeOffset.Now) { Localization = localization };
                _activeAlerts[conditionKey] = notification;
                _alertsVersion++;
                Volatile.Write(ref _activeOrDismissedCount, _activeAlerts.Count + _dismissedConditions.Count);
                changed = true;
            }
            else if (existing.Title != title || existing.Message != message)
            {
                _activeAlerts[conditionKey] = existing with { Title = title, Message = message, Severity = severity, Localization = localization };
                _alertsVersion++;
                changed = true;
            }
        }

        if (notification != null && notify)
            Notify(notification, forceAlertsChanged: changed);
        else if (changed)
            QueueAlertsChanged();
    }

    private void Notify(AlertNotification alert, bool forceAlertsChanged = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        AlertChannelPreferences preference;
        string language;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            if (cfg.SuppressInfoAlertsInCombat &&
                _inCombatNow &&
                alert.Severity == AlertSeverity.Information)
                return;

            language = cfg.InterfaceLanguage;
            cfg.AlertPreferences.TryGetValue(alert.AlertId, out var rawPref);
            preference = rawPref is null
                ? new AlertChannelPreferences()
                : new AlertChannelPreferences
                {
                    VisualEnabled = rawPref.VisualEnabled,
                    VisualStyle = AlertChannelPreferences.NormalizeVisualStyle(rawPref.VisualStyle),
                    SoundEnabled = rawPref.SoundEnabled,
                    SoundProfile = rawPref.SoundProfile,
                    VoiceEnabled = rawPref.VoiceEnabled
                };
        }
        var translated = CoreAlertTranslations.Translate(alert, language);
        if (StreamerPrivacy?.GetSettingsSnapshot() is { } privacySettings &&
            StreamerPrivacyService.ShouldRedact(privacySettings, "alert"))
        {
            var rawState = _fileWatcher.State;
            translated = translated with
            {
                Title = StreamerPrivacyService.RedactFreeText(translated.Title, rawState, privacySettings, "alert"),
                Message = StreamerPrivacyService.RedactFreeText(translated.Message, rawState, privacySettings, "alert")
            };
        }

        bool alertsStateChanged = forceAlertsChanged;
        if (preference.VisualEnabled)
        {
            bool useBanner = string.Equals(
                AlertChannelPreferences.NormalizeVisualStyle(preference.VisualStyle),
                "banner",
                StringComparison.Ordinal);

            lock (_alertsLock)
            {
                _alerts.Insert(0, alert);
                if (_alerts.Count > MaximumHistory)
                    _alerts.RemoveRange(MaximumHistory, _alerts.Count - MaximumHistory);
                _alertsVersion++;

                if (useBanner &&
                    !_dismissedConditions.Contains(alert.AlertId) &&
                    !_activeAlerts.Values.Any(a => string.Equals(a.Id, alert.Id, StringComparison.Ordinal)))
                {
                    _activeAlerts[alert.AlertId] = alert;
                    Volatile.Write(ref _activeOrDismissedCount, _activeAlerts.Count + _dismissedConditions.Count);
                }
            }

            alertsStateChanged = true;
            if (!useBanner)
                DispatchOrQueue(() => RaiseAlertRaised(translated));
        }

        if (preference.SoundEnabled || preference.VoiceEnabled)
            DispatchOrQueue(() => RaiseAlertTriggered(translated, preference));

        if (alertsStateChanged)
            QueueAlertsChanged();
    }

    private void ClearAllActiveAlerts()
    {
        bool changed;
        lock (_alertsLock)
        {
            changed = _activeAlerts.Count > 0;
            _activeAlerts.Clear();
            _dismissedConditions.Clear();
            _canopyProtocolBannerActive = false;
            if (changed)
                _alertsVersion++;
            Volatile.Write(ref _activeOrDismissedCount, 0);
        }

        if (changed)
            QueueAlertsChanged();
    }
}
