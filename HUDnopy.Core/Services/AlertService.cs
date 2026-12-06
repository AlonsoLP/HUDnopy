// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/AlertService.cs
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
    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Action<AppConfig> _onConfigChanged;
    private int _disposed;
    private readonly Lock _alertsLock = new();
    private readonly Lock _evalLock = new();
    private List<Action>? _activeEvalDispatches;
    private bool _pendingAlertsChanged;
    private int _activeOrDismissedCount;
    private readonly List<AlertNotification> _alerts = new();
    private readonly Dictionary<string, AlertNotification> _activeAlerts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _dismissedConditions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _missionAlertConditions = new(StringComparer.OrdinalIgnoreCase);
    private StateSnapshot? _previousState;
    private bool _initializedMissionConditions;
    private bool _wasExoCanSampleNext;
    private bool _exoClearedHysteresis;
    private int _lastExoSamplesCount;
    private bool _wasLimpetsReminderActive;
    private bool _wasHighGravityActive;
    private bool _wasRouteFuelWarningActive;
    private bool _wasScoWarningActive;
    private bool _wasFsdWearActive;
    private bool _wasOdysseyO2Danger;
    private bool _wasOdysseyHpDanger;
    private bool _wasOdysseyTempDanger;
    private bool _wasOdysseyTempWarnActive;
    private bool _wasCombatGearActive;
    private bool _wasSupercruiseAssistActive;
    private bool _wasOdysseySuitShieldsUp;
    private DateTimeOffset _lastThargoidAlertUtc = DateTimeOffset.MinValue;
    private readonly HashSet<string> _reportedServiceErrors = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _seenGalnetArticleIds = new(StringComparer.OrdinalIgnoreCase);
    private bool _galnetSeeded;
    private bool _wasCargoFullActive;
    private bool _wasFuelScoopFullActive;
    private bool _wasScoopingFuel;
    private DateTimeOffset _lastScoopingFuelUtc = DateTimeOffset.MinValue;
    private bool _wasSilentRunningActive;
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
    private string _lastRouteFinalSystem = "";
    private bool _hadActiveRoute;
    private volatile bool _inCombatNow;
    private bool _hasIllicitCargoOrPassengers;
    private string _pledgedPower = "";
    private DateTimeOffset _lastHeatWarningAlertUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastHeatDamageAlertUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastUnderAttackAlertUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastEmergencyDropAlertUtc = DateTimeOffset.MinValue;
    private string _lastFirstDiscoverySystem = "";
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
    private string _lastHgeNotifiedSystem = "";

    public IReadOnlyList<AlertNotification> Alerts
    {
        get
        {
            string language = _configService.Current.InterfaceLanguage;
            lock (_alertsLock)
            {
                return _alerts.Select(alert => CoreAlertTranslations.Translate(alert, language)).ToArray();
            }
        }
    }

    public IReadOnlyList<AlertNotification> ActiveAlerts
    {
        get
        {
            string language = _configService.Current.InterfaceLanguage;
            var bannerIds = SnapshotBannerAlertIds();
            lock (_alertsLock)
            {
                return _activeAlerts.Values
                    .Where(alert => bannerIds.Contains(alert.AlertId))
                    .OrderByDescending(alert => alert.Severity)
                    .ThenByDescending(alert => alert.Timestamp)
                    .Select(alert => CoreAlertTranslations.Translate(alert, language))
                    .ToArray();
            }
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
            DispatchOrQueue(() => AlertsChanged?.Invoke());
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
        AlertsChanged?.Invoke();
    }

    private void RunSynchronizedEvaluation<TState>(TState state, Action<TState> evaluate)
    {
        List<Action>? pending = null;
        bool pendingAlertsChanged = false;
        lock (_evalLock)
        {
            _activeEvalDispatches = null;
            _pendingAlertsChanged = false;
            try
            {
                evaluate(state);
            }
            finally
            {
                pending = _activeEvalDispatches;
                _activeEvalDispatches = null;
                pendingAlertsChanged = _pendingAlertsChanged;
                _pendingAlertsChanged = false;
            }
        }

        if (pending is not null)
        {
            foreach (var dispatch in pending)
                dispatch();
        }

        if (pendingAlertsChanged)
            AlertsChanged?.Invoke();
    }

    private void NormalizePreferences()
    {
        _configService.Current.FuelLowThresholdPercent =
            Math.Clamp(_configService.Current.FuelLowThresholdPercent, 2, 100);
        _configService.Current.FuelCriticalThresholdPercent =
            Math.Clamp(_configService.Current.FuelCriticalThresholdPercent, 1, _configService.Current.FuelLowThresholdPercent - 1);
        _configService.Current.HullCriticalThresholdPercent =
            Math.Clamp(_configService.Current.HullCriticalThresholdPercent, 1, 99);
        _configService.Current.MissionExpiryWarningHours =
            Math.Clamp(_configService.Current.MissionExpiryWarningHours, 2, 720);
        _configService.Current.MissionExpiryCriticalHours =
            Math.Clamp(_configService.Current.MissionExpiryCriticalHours, 1, _configService.Current.MissionExpiryWarningHours - 1);
        _configService.Current.CargoFullThresholdPercent =
            Math.Clamp(_configService.Current.CargoFullThresholdPercent, 50, 100);
        _configService.Current.FsdHealthThresholdPercent =
            Math.Clamp(_configService.Current.FsdHealthThresholdPercent, 20, 95);
        _configService.Current.HighGravityThresholdG =
            Math.Clamp(_configService.Current.HighGravityThresholdG, 0.5, 5.0);
        _configService.Current.AlertToastDurationSeconds =
            Math.Clamp(_configService.Current.AlertToastDurationSeconds, 3, 15);
        lock (ConfigService.StateSyncRoot)
        {
            var configured = _configService.Current.AlertPreferences;
            if (configured == null)
                _configService.Current.AlertPreferences = configured = AlertDefinitions.CreateDefaultPreferences();
            configured.Remove("material-low");

            var defaults = AlertDefinitions.CreateDefaultPreferences();
            foreach (var definition in AlertDefinitions.All)
            {
                if (!configured.TryGetValue(definition.Id, out var pref) || pref is null)
                {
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
            return _activeAlerts.Values.Any(active =>
                (!string.IsNullOrEmpty(notificationId) && string.Equals(active.Id, notificationId, StringComparison.Ordinal)) ||
                string.Equals(active.AlertId, alertId, StringComparison.OrdinalIgnoreCase));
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
                if (removed && ShouldSuppressDismissedCondition(match.Key, match.Value.AlertId))
                    _dismissedConditions.Add(match.Key);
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
                if (ShouldSuppressDismissedCondition(entry.Key, entry.Value.AlertId))
                    _dismissedConditions.Add(entry.Key);
            }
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
        if (articles is null || articles.Count == 0)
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
                        _seenGalnetArticleIds.Add(key);
                }
                _galnetSeeded = true;
                return;
            }

            foreach (var a in articles)
            {
                string key = !string.IsNullOrWhiteSpace(a.Id) ? a.Id : a.Title;
                if (string.IsNullOrWhiteSpace(key))
                    continue;
                if (_seenGalnetArticleIds.Add(key))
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

    private void ResetSessionTrackingState()
    {
        _inCombatNow = false;
        _hasIllicitCargoOrPassengers = false;
        _wasExoCanSampleNext = false;
        _exoClearedHysteresis = false;
        _lastExoSamplesCount = 0;
        _wasLimpetsReminderActive = false;
        _wasHighGravityActive = false;
        _wasRouteFuelWarningActive = false;
        _wasScoWarningActive = false;
        _wasFsdWearActive = false;
        _wasOdysseyO2Danger = false;
        _wasOdysseyHpDanger = false;
        _wasOdysseyTempDanger = false;
        _wasOdysseyTempWarnActive = false;
        _wasCombatGearActive = false;
        _wasSupercruiseAssistActive = false;
        _wasOdysseySuitShieldsUp = false;
        _wasCargoFullActive = false;
        _wasFuelScoopFullActive = false;
        _wasScoopingFuel = false;
        _lastScoopingFuelUtc = DateTimeOffset.MinValue;
        _wasSilentRunningActive = false;
        _wasFlightAssistOffActive = false;
        _wasCarrierTritiumLowActive = false;
        _wasShieldsDownInMainShip = false;
        _lastTargetHadShields = false;
        _lastTargetKey = "";
        _lastWantedTargetKey = "";
        _lastRouteFinalSystem = "";
        _hadActiveRoute = false;
        _pledgedPower = "";
        _lastHeatWarningAlertUtc = DateTimeOffset.MinValue;
        _lastHeatDamageAlertUtc = DateTimeOffset.MinValue;
        _lastUnderAttackAlertUtc = DateTimeOffset.MinValue;
        _lastEmergencyDropAlertUtc = DateTimeOffset.MinValue;
        _lastThargoidAlertUtc = DateTimeOffset.MinValue;
        _lastFirstDiscoverySystem = "";
        _lastCarrierDepartureNotified5m = null;
        _lastCarrierDepartureNotified1m = null;
        _lastMissionExpiryEvalUtc = DateTimeOffset.MinValue;
        _lastMissionsRef = null;
        _lastMissionsCount = -1;
        _lastCgState.Clear();
        _warnedAnomalyBodies.Clear();
        _lastHgeNotifiedSystem = "";
        _warnedDamagedModuleLevel.Clear();
        _warnedFullMaterials.Clear();
    }

    /// <summary>
    /// Reports an external integration error (e.g. Frontier cAPI token expiry or EDDN/EDSM/Inara failure) once per failure state.
    /// </summary>
    public void ReportExternalServiceError(string serviceName, string reason)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
            return;
        string key = $"{serviceName}:{reason}";
        lock (_reportedServiceErrors)
        {
            if (!_reportedServiceErrors.Add(key))
                return;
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

        string deltaStr = change.DeltaPercent > 0
            ? $"+{change.DeltaPercent.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}%"
            : $"{change.DeltaPercent.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}%";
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
            $"{change.FactionName} ({change.SystemName}): {change.CurrentInfluencePercent.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}% ({deltaStr}) · {stateDisplay}",
            severity,
            DateTimeOffset.Now,
            "bgsWatchlistChangeTitle",
            "bgsWatchlistChangeBody",
            change.FactionName,
            change.SystemName,
            $"{change.CurrentInfluencePercent.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}%",
            deltaStr,
            stateDisplay);
    }

    /// <summary>
    /// Clears a previously reported external service error once the service recovers.
    /// </summary>
    public void ClearExternalServiceError(string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
            return;
        lock (_reportedServiceErrors)
        {
            _reportedServiceErrors.RemoveWhere(k => k.StartsWith(serviceName + ":", StringComparison.OrdinalIgnoreCase));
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
            Volatile.Write(ref _activeOrDismissedCount, _activeAlerts.Count + _dismissedConditions.Count);
        }

        if (changed)
            QueueAlertsChanged();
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
                Volatile.Write(ref _activeOrDismissedCount, _activeAlerts.Count + _dismissedConditions.Count);
                changed = true;
            }
            else if (existing.Title != title || existing.Message != message)
            {
                _activeAlerts[conditionKey] = existing with { Title = title, Message = message, Localization = localization };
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
        if (_configService.Current.SuppressInfoAlertsInCombat &&
            _inCombatNow &&
            alert.Severity == AlertSeverity.Information)
            return;

        AlertChannelPreferences preference;
        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.AlertPreferences.TryGetValue(alert.AlertId, out var rawPref);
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
        var translated = CoreAlertTranslations.Translate(alert, _configService.Current.InterfaceLanguage);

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
                DispatchOrQueue(() => AlertRaised?.Invoke(translated));
        }

        if (preference.SoundEnabled || preference.VoiceEnabled)
            DispatchOrQueue(() => AlertTriggered?.Invoke(translated, preference));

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
            Volatile.Write(ref _activeOrDismissedCount, 0);
        }

        if (changed)
            QueueAlertsChanged();
    }
}
