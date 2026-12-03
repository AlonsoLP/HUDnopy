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
using HUDnopy.Models;
using HUDnopy.Localization;

namespace HUDnopy.Services;

/// <summary>
/// Real-time alert evaluation engine for ship telemetry, missions, and Journal milestones.
/// </summary>
public sealed class AlertService : IDisposable
{
    private const int MaximumHistory = 20;
    private readonly ConfigService _configService;
    private readonly GameEventHub _gameEvents;
    private readonly Action<AppConfig> _onConfigChanged;
    private int _disposed;
    private readonly Lock _alertsLock = new();
    private readonly List<AlertNotification> _alerts = new();
    private readonly Dictionary<string, AlertNotification> _activeAlerts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _dismissedConditions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _missionAlertConditions = new(StringComparer.OrdinalIgnoreCase);
    private StateSnapshot? _previousState;
    private bool _initializedMissionConditions;
    private bool _wasExoCanSampleNext;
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
    private bool _wasSilentRunningActive;
    private bool _wasFlightAssistOffActive;
    private bool _wasCarrierTritiumLowActive;
    private bool _wasShieldsDownInMainShip;
    private bool _lastTargetHadShields;
    private string _lastTargetKey = "";
    private string _lastWantedTargetKey = "";
    private string _lastRouteFinalSystem = "";
    private bool _hadActiveRoute;
    private bool _inCombatNow;
    private bool _hasIllicitCargoOrPassengers;
    private DateTimeOffset _lastHeatDamageAlertUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastUnderAttackAlertUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastEmergencyDropAlertUtc = DateTimeOffset.MinValue;
    private string _lastFirstDiscoverySystem = "";
    private DateTimeOffset? _lastCarrierDepartureNotified5m;
    private DateTimeOffset? _lastCarrierDepartureNotified1m;
    private readonly List<(string ItemName, string StationName, DateTimeOffset ArrivalUtc)> _pendingTransfers = new();
    private readonly Dictionary<string, int> _warnedDamagedModuleLevel = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _warnedFullMaterials = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, string> _lastCgState = new();
    private readonly EliteFileWatcherService _fileWatcher;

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
            AlertsChanged?.Invoke();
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
        alertId is "fuel-low" or "fuel-critical" or "overheating" or "hull-critical" or
            "shields-down" or "interdiction" or "danger" or "cockpit-breach" or "mission-expiry" or
            "high-gravity" or "silent-running" or "carrier-tritium-low" or "carrier-jump-countdown" or
            "heat-damage" or "under-attack";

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
            string? keyToRemove = _activeAlerts
                .FirstOrDefault(kvp => string.Equals(kvp.Value.Id, notificationId, StringComparison.Ordinal))
                .Key;
            if (keyToRemove is not null)
            {
                removed = _activeAlerts.Remove(keyToRemove);
                if (removed)
                    _dismissedConditions.Add(keyToRemove);
            }
        }

        if (removed)
            AlertsChanged?.Invoke();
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
            var keysToRemove = _activeAlerts
                .Where(kvp => bannerIds.Contains(kvp.Value.AlertId))
                .Select(kvp => kvp.Key)
                .ToList();
            count = keysToRemove.Count;
            if (count == 0)
                return 0;
            foreach (string key in keysToRemove)
            {
                _activeAlerts.Remove(key);
                _dismissedConditions.Add(key);
            }
        }
        AlertsChanged?.Invoke();
        return count;
    }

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
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "galnet-news",
                "Nueva noticia GalNet",
                $"GalNet: {newestUnseen.Title}",
                AlertSeverity.Information,
                DateTimeOffset.Now)
            {
                Localization = new ActivityAlertLocalization("galnetNewsTitle", Array.Empty<object>(), "galnetNews", newestUnseen.Title)
            });
        }
    }

    private void ResetSessionTrackingState()
    {
        _inCombatNow = false;
        _hasIllicitCargoOrPassengers = false;
        _wasExoCanSampleNext = false;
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
        _wasSilentRunningActive = false;
        _wasFlightAssistOffActive = false;
        _wasCarrierTritiumLowActive = false;
        _wasShieldsDownInMainShip = false;
        _lastTargetHadShields = false;
        _lastTargetKey = "";
        _lastWantedTargetKey = "";
        _lastRouteFinalSystem = "";
        _hadActiveRoute = false;
        _lastHeatDamageAlertUtc = DateTimeOffset.MinValue;
        _lastUnderAttackAlertUtc = DateTimeOffset.MinValue;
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
        Notify(new AlertNotification(
            Guid.NewGuid().ToString("N"),
            "external-service-error",
            "Error en servicio externo",
            $"{serviceName}: {reason}",
            AlertSeverity.Warning,
            DateTimeOffset.Now)
        {
            Localization = new ActivityAlertLocalization("externalServiceErrorTitle", Array.Empty<object>(), "externalServiceError", serviceName, reason)
        });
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

    private void OnStateUpdated(ShipState state)
    {
        try
        {
            OnStateUpdatedCore(state);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("AlertService", $"Unhandled error evaluating telemetry alerts: {ex.Message}");
        }
    }

    private void OnStateUpdatedCore(ShipState state)
    {
        var current = Capture(state);
        var previous = _previousState;
        _previousState = current;

        if (!current.IsGameDetected)
        {
            ClearAllActiveAlerts();
            _missionAlertConditions.Clear();
            _initializedMissionConditions = false;
            ResetSessionTrackingState();
            return;
        }

        EvaluateMissionExpiryConditions(state);

        if (!current.HasStatusTelemetry)
        {
            ClearAllActiveAlerts();
            return;
        }

        bool hasPreviousGameStatus = previous is
        {
            IsGameDetected: true,
            HasStatusTelemetry: true
        };

        var config = _configService.Current;
        int lowThreshold = Math.Clamp(config.FuelLowThresholdPercent, 2, 100);
        int criticalThreshold = Math.Clamp(config.FuelCriticalThresholdPercent, 1, lowThreshold - 1);

        if (current.InMainShip && state.HasFuelTelemetry && current.HasFuelCapacity && current.FuelMax > 0)
        {
            double fuelPercent = GetFuelPercent(current);
            bool critical = fuelPercent <= criticalThreshold;
            bool low = !critical && fuelPercent <= lowThreshold;
            SetCondition(
                "fuel-low",
                low,
                "Combustible bajo",
                $"Combustible principal: {current.FuelMain:0.0}/{current.FuelMax:0.0} T ({fuelPercent:0.0}%). Aviso: {lowThreshold}%.",
                AlertSeverity.Warning,
                new AlertLocalization("fuelLow", current.FuelMain, current.FuelMax, fuelPercent, lowThreshold));
            SetCondition(
                "fuel-critical",
                critical,
                "Combustible crítico",
                $"Combustible principal: {current.FuelMain:0.0}/{current.FuelMax:0.0} T ({fuelPercent:0.0}%). Crítico: {criticalThreshold}%.",
                AlertSeverity.Critical,
                new AlertLocalization("fuelCritical", current.FuelMain, current.FuelMax, fuelPercent, criticalThreshold));
        }
        else if (current.InMainShip || state.InSRV)
        {
            bool nativeLowFuel = current.LowFuel;
            SetCondition(
                "fuel-low",
                nativeLowFuel,
                "Combustible bajo",
                "El juego indica combustible bajo; aún no se ha leído la capacidad del depósito para calcular el porcentaje.",
                AlertSeverity.Warning,
                new AlertLocalization("fuelUnknown"));
            SetCondition("fuel-critical", false, "", "", AlertSeverity.Critical);
        }
        else
        {
            SetCondition("fuel-low", false, "", "", AlertSeverity.Warning);
            SetCondition("fuel-critical", false, "", "", AlertSeverity.Critical);
        }

        SetTransitionCondition(
            "overheating",
            hasPreviousGameStatus,
            previous?.OverHeating == true,
            current.OverHeating,
            "Sobrecalentamiento",
            "La temperatura de la nave es demasiado alta.",
            AlertSeverity.Critical,
            new AlertLocalization("overheating"));
        int hullCriticalThreshold = Math.Clamp(config.HullCriticalThresholdPercent, 1, 99);
        SetCondition(
            "hull-critical",
            current.InMainShip && current.HasHullTelemetry && current.HullHealth < hullCriticalThreshold,
            "Casco crítico",
            $"Integridad del casco: {current.HullHealth:0.0}% (crítico por debajo del {hullCriticalThreshold}%).",
            AlertSeverity.Critical,
            new AlertLocalization("hullCritical", current.HullHealth, hullCriticalThreshold));
        bool shieldsDownPrev = previous is not null &&
            !previous.ShieldsUp &&
            previous.InMainShip &&
            !previous.Docked &&
            !previous.Landed &&
            !previous.SilentRunning &&
            (!previous.HasLoadoutTelemetry || previous.HasShieldGenerator);
        bool shieldsDownNow = !current.ShieldsUp &&
            current.InMainShip &&
            !current.Docked &&
            !current.Landed &&
            !current.SilentRunning &&
            (!current.HasLoadoutTelemetry || current.HasShieldGenerator);
        SetTransitionCondition(
            "shields-down",
            hasPreviousGameStatus,
            shieldsDownPrev,
            shieldsDownNow,
            "Escudos caídos",
            "Los escudos de la nave están desactivados.",
            AlertSeverity.Warning,
            new AlertLocalization("shieldsDown"));
        SetTransitionCondition(
            "interdiction",
            hasPreviousGameStatus,
            previous?.BeingInterdicted == true,
            current.BeingInterdicted,
            "Interdicción",
            "La nave está siendo interceptada.",
            AlertSeverity.Warning,
            new AlertLocalization("interdiction"));
        SetTransitionCondition(
            "danger",
            hasPreviousGameStatus,
            previous?.IsInDanger == true,
            current.IsInDanger,
            "Situación de peligro",
            "El estado de la nave indica una situación de peligro.",
            AlertSeverity.Critical,
            new AlertLocalization("danger"));
        SetCondition(
            "cockpit-breach",
            current.CockpitBreached,
            "Cabina comprometida",
            "La cabina ha perdido integridad. Comprueba el soporte vital.",
            AlertSeverity.Critical,
            new AlertLocalization("cockpitBreach"));

        EvaluateTacticalCopilotAlerts(state);
    }

    private void EvaluateTacticalCopilotAlerts(ShipState state)
    {
        _inCombatNow = state.IsInDanger || state.BeingInterdicted;
        _hasIllicitCargoOrPassengers =
            state.CargoInventory.Any(static item => item.Stolen > 0) ||
            state.PassengerManifest.Any(static p => p.Wanted);

        bool exoReady = state.ExobiologyTracker?.CanSampleNext == true;
        if (exoReady && !_wasExoCanSampleNext && state.ExobiologyTracker is { } exo)
        {
            string species = string.IsNullOrWhiteSpace(exo.Species) ? "especie orgánica" : exo.Species;
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "exobio-sample-ready",
                "Distancia exobiológica alcanzada",
                $"Ya puedes tomar la muestra {exo.SamplesCollected + 1} de 3 de {species}.",
                AlertSeverity.Information,
                DateTimeOffset.Now)
            {
                Localization = new ActivityAlertLocalization(
                    "exoDistanceTitle",
                    Array.Empty<object>(),
                    "exoDistance",
                    species,
                    exo.SamplesCollected + 1)
            });
        }
        _wasExoCanSampleNext = exoReady;

        // Odyssey On-Foot Vitals alert (low oxygen, low health, or extreme temperature — independent latches)
        bool o2Danger = state.OnFoot && state.LowOxygen;
        bool hpDanger = state.OnFoot && state.LowHealth;
        bool tempDanger = state.OnFoot && (state.VeryCold || state.VeryHot);
        if ((o2Danger && !_wasOdysseyO2Danger) ||
            (hpDanger && !_wasOdysseyHpDanger) ||
            (tempDanger && !_wasOdysseyTempDanger))
        {
            var reasons = new List<string>();
            if (o2Danger) reasons.Add("O2");
            if (hpDanger) reasons.Add("HP");
            if (tempDanger) reasons.Add("TEMP");
            string reasonSummary = string.Join(" / ", reasons);
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "odyssey-vitals",
                "Alerta vital a pie",
                $"Peligro vital en traje Odyssey ({reasonSummary}).",
                AlertSeverity.Critical,
                DateTimeOffset.Now)
            {
                Localization = new ActivityAlertLocalization("odysseyVitalsTitle", Array.Empty<object>(), "odysseyVitals", reasonSummary)
            });
        }
        _wasOdysseyO2Danger = o2Danger;
        _wasOdysseyHpDanger = hpDanger;
        _wasOdysseyTempDanger = tempDanger;

        // Cargo Hold Full / Near-Full alert
        int cargoThreshold = Math.Clamp(_configService.Current.CargoFullThresholdPercent, 50, 100);
        double cargoPct = state.CargoCapacity > 0 ? (state.CargoUsed * 100.0 / state.CargoCapacity) : 0;
        bool cargoFull = state.CargoCapacity > 0 && cargoPct >= cargoThreshold;
        if (cargoFull && !_wasCargoFullActive)
        {
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "cargo-full",
                "Bodega de carga llena",
                $"Bodega al {cargoPct:0}% ({state.CargoUsed}/{state.CargoCapacity} t).",
                AlertSeverity.Warning,
                DateTimeOffset.Now)
            {
                Localization = new ActivityAlertLocalization("cargoFullTitle", Array.Empty<object>(), "cargoFull", Math.Round(cargoPct), state.CargoUsed, state.CargoCapacity)
            });
        }
        _wasCargoFullActive = cargoFull;

        // Fuel Scoop Tank Full (100%) alert
        if (state.HasFuelCapacity && state.FuelMax > 0)
        {
            if (state.FuelMain < state.FuelMax * 0.94)
                _wasFuelScoopFullActive = false;
            else if (state.ScoopingFuel && state.FuelMain >= state.FuelMax * 0.995 && !_wasFuelScoopFullActive)
            {
                _wasFuelScoopFullActive = true;
                Notify(new AlertNotification(
                    Guid.NewGuid().ToString("N"),
                    "fuel-scoop-full",
                    "Depósito de combustible lleno",
                    "Reposte completado al 100%.",
                    AlertSeverity.Information,
                    DateTimeOffset.Now)
                {
                    Localization = new ActivityAlertLocalization("fuelScoopFullTitle", Array.Empty<object>(), "fuelScoopFull")
                });
            }
        }

        bool needsLimpets = state.InMainShip &&
            !string.Equals(state.CargoVessel, "SRV", StringComparison.OrdinalIgnoreCase) &&
            state.HasLimpetController &&
            state.LimpetCount == 0 &&
            (state.Docked || state.Landed);
        if (needsLimpets && !_wasLimpetsReminderActive)
        {
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "limpets-reminder",
                "Recordatorio de drones",
                "Tienes controlador de drones instalado pero 0 drones en bodega.",
                AlertSeverity.Warning,
                DateTimeOffset.Now)
            {
                Localization = new ActivityAlertLocalization("limpetsReminderTitle", Array.Empty<object>(), "limpetsReminder")
            });
        }
        _wasLimpetsReminderActive = needsLimpets;

        double highGravLimit = Math.Clamp(_configService.Current.HighGravityThresholdG, 0.5, 5.0);
        bool highGravity = state.InMainShip && !state.Docked && !state.Landed && !state.InSRV && !state.OnFoot &&
            state.ApproachBodyGravityG is double gVal && gVal >= highGravLimit &&
            (state.GlideMode || !string.IsNullOrWhiteSpace(state.ApproachBodyName));
        if (highGravity && state.ApproachBodyGravityG is double gravG)
        {
            SetCondition(
                "high-gravity",
                true,
                "Aproximación de alta gravedad",
                $"Cuerpo con gravedad elevada ({gravG:0.0} G). Controla la velocidad de descenso.",
                AlertSeverity.Warning,
                "high-gravity",
                !_wasHighGravityActive,
                new ActivityAlertLocalization("highGravityTitle", Array.Empty<object>(), "highGravity", Math.Round(gravG, 1)));
        }
        else
        {
            SetCondition("high-gravity", false, "", "", AlertSeverity.Warning);
        }
        _wasHighGravityActive = highGravity;

        bool routeFuelWarning = state.InMainShip && state.HasFuelTelemetry && state.HasFuelCapacity && state.FuelMax > 0 &&
            (state.FuelMain / state.FuelMax) <= 0.35 &&
            (state.RouteHasNoFuelStar || state.JumpsToNextFuelStar > 1);
        if (routeFuelWarning && !_wasRouteFuelWarningActive)
        {
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "route-fuel",
                "Autonomía de ruta",
                "Combustible bajo y el siguiente salto en ruta no es una estrella repostable.",
                AlertSeverity.Warning,
                DateTimeOffset.Now)
            {
                Localization = new ActivityAlertLocalization("routeFuelTitle", Array.Empty<object>(), "routeFuelWarning")
            });
        }
        _wasRouteFuelWarningActive = routeFuelWarning;

        bool scoWarning = state.InMainShip && state.SupercruiseOverdriveActive &&
            (state.OverHeating || (state.HasFuelTelemetry && state.HasFuelCapacity && state.FuelMax > 0 && (state.FuelMain / state.FuelMax) <= 0.25));
        if (scoWarning && !_wasScoWarningActive)
        {
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "sco-warning",
                "Sobrecarga SCO crítica",
                "Desactiva el SCO: consumo elevado de combustible o sobrecalentamiento.",
                AlertSeverity.Warning,
                DateTimeOffset.Now)
            {
                Localization = new ActivityAlertLocalization("scoWarningTitle", Array.Empty<object>(), "scoWarning")
            });
        }
        _wasScoWarningActive = scoWarning;

        int fsdThreshold = Math.Clamp(_configService.Current.FsdHealthThresholdPercent, 20, 95);
        bool fsdWear = state.FsdHealthPercent is double fsdCheck && fsdCheck < fsdThreshold;
        if (fsdWear && !_wasFsdWearActive && state.FsdHealthPercent is double fsd)
        {
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "fsd-health-low",
                "Desgaste del motor FSD",
                $"Integridad del FSD al {fsd:0}% (< {fsdThreshold}%). Repara con UMA para evitar fallos de salto.",
                AlertSeverity.Warning,
                DateTimeOffset.Now)
            {
                Localization = new ActivityAlertLocalization("fsdWearTitle", Array.Empty<object>(), "fsdWear", Math.Round(fsd))
            });
        }
        _wasFsdWearActive = fsdWear;

        foreach (var module in state.ShipModules)
        {
            if (!module.IsVital || module.Slot.Equals("FrameShiftDrive", StringComparison.OrdinalIgnoreCase))
                continue;
            int level = module.HealthPercent < 50 ? 2 : (module.HealthPercent < 80 ? 1 : 0);
            if (level > 0)
            {
                _warnedDamagedModuleLevel.TryGetValue(module.Slot, out int prevLevel);
                if (level > prevLevel)
                {
                    _warnedDamagedModuleLevel[module.Slot] = level;
                    bool critical = level >= 2;
                    Notify(new AlertNotification(
                        Guid.NewGuid().ToString("N"),
                        "module-damage",
                        "Módulo crítico dañado",
                        $"{module.DisplayName} al {module.HealthPercent:0}%.",
                        critical ? AlertSeverity.Critical : AlertSeverity.Warning,
                        DateTimeOffset.Now)
                    {
                        Localization = new ActivityAlertLocalization(
                            "moduleDamageTitle",
                            Array.Empty<object>(),
                            "moduleDamage",
                            module.DisplayName,
                            Math.Round(module.HealthPercent))
                    });
                }
            }
            else
            {
                _warnedDamagedModuleLevel.Remove(module.Slot);
            }
        }

        // Silent Running active warning
        bool silentRunning = state.SilentRunning && state.InMainShip && !state.Docked && !state.Landed;
        if (silentRunning)
        {
            SetCondition(
                "silent-running",
                true,
                "Navegación silenciosa activa",
                "Escudos desactivados y acumulación rápida de calor.",
                AlertSeverity.Warning,
                "silent-running",
                !_wasSilentRunningActive,
                new ActivityAlertLocalization("silentRunningTitle", Array.Empty<object>(), "silentRunning"));
        }
        else
        {
            SetCondition("silent-running", false, "", "", AlertSeverity.Warning);
        }
        _wasSilentRunningActive = silentRunning;

        // Flight Assist Off alert
        bool faOff = state.FlightAssistOff && state.InMainShip && !state.Docked && !state.Landed && !state.Supercruise;
        if (faOff && !_wasFlightAssistOffActive)
        {
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "flight-assist-off",
                "Asistente de vuelo desactivado",
                "FA-Off activado en la nave principal.",
                AlertSeverity.Information,
                DateTimeOffset.Now)
            {
                Localization = new ActivityAlertLocalization("flightAssistOffTitle", Array.Empty<object>(), "flightAssistOff")
            });
        }
        _wasFlightAssistOffActive = faOff;

        // Shields restored positive confirmation
        if (state.InMainShip && !state.Docked && !state.Landed)
        {
            if (!state.ShieldsUp)
                _wasShieldsDownInMainShip = true;
            else if (_wasShieldsDownInMainShip)
            {
                _wasShieldsDownInMainShip = false;
                Notify(new AlertNotification(
                    Guid.NewGuid().ToString("N"),
                    "shields-restored",
                    "Escudos restaurados",
                    "Los escudos de la nave vuelven a estar operativos.",
                    AlertSeverity.Information,
                    DateTimeOffset.Now)
                {
                    Localization = new ActivityAlertLocalization("shieldsRestoredTitle", Array.Empty<object>(), "shieldsRestored")
                });
            }
        }
        else
        {
            _wasShieldsDownInMainShip = false;
        }

        // Fleet Carrier low Tritium fuel warning (< 200 t, including 0 t)
        bool carrierTritiumLow = state.Carrier?.Fuel is long carrierFuel and >= 0 and < 200;
        if (carrierTritiumLow && state.Carrier?.Fuel is long tritiumVal)
        {
            SetCondition(
                "carrier-tritium-low",
                true,
                "Tritio bajo en Portanaves",
                $"Reserva de tritio del portanaves baja ({tritiumVal} t).",
                AlertSeverity.Warning,
                "carrier-tritium-low",
                !_wasCarrierTritiumLowActive,
                new ActivityAlertLocalization("carrierTritiumLowTitle", Array.Empty<object>(), "carrierTritiumLow", tritiumVal));
        }
        else
        {
            SetCondition("carrier-tritium-low", false, "", "", AlertSeverity.Warning);
        }
        _wasCarrierTritiumLowActive = carrierTritiumLow;

        // Track active plotted route final destination for route-complete alert
        if (state.NavRoute is { Count: > 1 })
        {
            string? finalSys = state.NavRoute[^1].StarSystem;
            if (!string.IsNullOrWhiteSpace(finalSys) && !string.Equals(finalSys, state.CurrentSystem, StringComparison.OrdinalIgnoreCase))
            {
                _lastRouteFinalSystem = finalSys;
                _hadActiveRoute = true;
            }
        }

        // Odyssey On-Foot preventive temperature warning (Cold / Hot before VeryCold / VeryHot)
        bool odysseyTempWarn = state.OnFoot && (state.Cold || state.Hot) && !state.VeryCold && !state.VeryHot;
        if (odysseyTempWarn && !_wasOdysseyTempWarnActive)
        {
            string tempLabel = state.Hot ? "HOT" : "COLD";
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "odyssey-temp-warn",
                "Temperatura del traje Odyssey",
                $"Aviso térmico preventivo en traje ({tempLabel}).",
                AlertSeverity.Warning,
                DateTimeOffset.Now)
            {
                Localization = new ActivityAlertLocalization("odysseyTempWarnTitle", Array.Empty<object>(), "odysseyTempWarn", tempLabel)
            });
        }
        _wasOdysseyTempWarnActive = odysseyTempWarn;

        // Combat gear reminder (hardpoints deployed with landing gear or cargo scoop out)
        bool combatGear = state.InMainShip && !state.Docked && !state.Landed && state.HardpointsDeployed &&
            (state.LandingGearDown || state.CargoScoopDeployed);
        if (combatGear && !_wasCombatGearActive)
        {
            string gear = state.LandingGearDown && state.CargoScoopDeployed
                ? "Landing Gear + Cargo Scoop"
                : (state.LandingGearDown ? "Landing Gear" : "Cargo Scoop");
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "combat-gear-reminder",
                "Tren o colector desplegado en combate",
                $"Armas desplegadas con {gear} activo.",
                AlertSeverity.Warning,
                DateTimeOffset.Now)
            {
                Localization = new ActivityAlertLocalization("combatGearReminderTitle", Array.Empty<object>(), "combatGearReminder", gear)
            });
        }
        _wasCombatGearActive = combatGear;

        // Supercruise Assist disengaged
        bool scaActive = state.SupercruiseAssistActive;
        if (_wasSupercruiseAssistActive && !scaActive)
        {
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "supercruise-assist-off",
                "Asistente de supercrucero desconectado",
                "Supercruise Assist desactivado.",
                AlertSeverity.Information,
                DateTimeOffset.Now)
            {
                Localization = new ActivityAlertLocalization("supercruiseAssistOffTitle", Array.Empty<object>(), "supercruiseAssistOff")
            });
        }
        _wasSupercruiseAssistActive = scaActive;

        // Odyssey On-Foot suit shields collapsed
        if (state.OnFoot)
        {
            if (state.ShieldsUp)
                _wasOdysseySuitShieldsUp = true;
            else if (_wasOdysseySuitShieldsUp)
            {
                _wasOdysseySuitShieldsUp = false;
                Notify(new AlertNotification(
                    Guid.NewGuid().ToString("N"),
                    "odyssey-combat-alert",
                    "Escudo del traje caído",
                    "El escudo del traje Odyssey se ha desactivado.",
                    AlertSeverity.Critical,
                    DateTimeOffset.Now)
                {
                    Localization = new ActivityAlertLocalization("odysseyCombatTitle", Array.Empty<object>(), "odysseyCombat", "Suit shields down")
                });
            }
        }
        else
        {
            _wasOdysseySuitShieldsUp = false;
        }

        // Fleet Carrier jump countdown (5 min and 1 min warnings) + auto-clear on completion/cancel
        if (state.Carrier?.DepartureTime is DateTimeOffset depTime && depTime > DateTimeOffset.UtcNow)
        {
            var rem = depTime - DateTimeOffset.UtcNow;
            string dest = string.IsNullOrWhiteSpace(state.Carrier.Destination) ? "Destino" : state.Carrier.Destination;
            if (rem > TimeSpan.FromSeconds(10) && rem <= TimeSpan.FromMinutes(1) && _lastCarrierDepartureNotified1m != depTime)
            {
                _lastCarrierDepartureNotified1m = depTime;
                _lastCarrierDepartureNotified5m = depTime;
                Notify(new AlertNotification(
                    Guid.NewGuid().ToString("N"),
                    "carrier-jump-countdown",
                    "Salto de Portanaves inminente",
                    $"Salto de portanaves hacia {dest} en menos de 1 minuto.",
                    AlertSeverity.Warning,
                    DateTimeOffset.Now)
                {
                    Localization = new ActivityAlertLocalization("carrierCountdownTitle", Array.Empty<object>(), "carrierCountdown", dest, 1)
                });
            }
            else if (rem > TimeSpan.FromMinutes(1) && rem <= TimeSpan.FromMinutes(5) && _lastCarrierDepartureNotified5m != depTime)
            {
                _lastCarrierDepartureNotified5m = depTime;
                Notify(new AlertNotification(
                    Guid.NewGuid().ToString("N"),
                    "carrier-jump-countdown",
                    "Cuenta atrás de Portanaves",
                    $"Salto de portanaves hacia {dest} en menos de 5 minutos.",
                    AlertSeverity.Warning,
                    DateTimeOffset.Now)
                {
                    Localization = new ActivityAlertLocalization("carrierCountdownTitle", Array.Empty<object>(), "carrierCountdown", dest, 5)
                });
            }
        }
        else
        {
            SetCondition("carrier-jump-countdown", false, "", "", AlertSeverity.Warning);
        }

        // Auto-clear transient hazard banners once the hazard condition subsides
        var utcNow = DateTimeOffset.UtcNow;
        if (state.Docked || (!state.OverHeating && _lastHeatDamageAlertUtc != DateTimeOffset.MinValue && (utcNow - _lastHeatDamageAlertUtc).TotalSeconds >= 15))
            SetCondition("heat-damage", false, "", "", AlertSeverity.Critical);
        if (state.Docked || state.Supercruise || (!state.IsInDanger && !state.BeingInterdicted && _lastUnderAttackAlertUtc != DateTimeOffset.MinValue && (utcNow - _lastUnderAttackAlertUtc).TotalSeconds >= 20))
            SetCondition("under-attack", false, "", "", AlertSeverity.Warning);

        // Check completed ship/module transfers (snapshot matured items before invoking Notify outside lock)
        List<(string ItemName, string StationName, DateTimeOffset ArrivalUtc)>? completedTransfers = null;
        lock (_pendingTransfers)
        {
            if (_pendingTransfers.Count > 0)
            {
                for (int i = _pendingTransfers.Count - 1; i >= 0; i--)
                {
                    var tr = _pendingTransfers[i];
                    if (utcNow >= tr.ArrivalUtc)
                    {
                        _pendingTransfers.RemoveAt(i);
                        completedTransfers ??= new List<(string, string, DateTimeOffset)>();
                        completedTransfers.Add(tr);
                    }
                }
            }
        }
        if (completedTransfers is not null)
        {
            foreach (var tr in completedTransfers)
            {
                Notify(new AlertNotification(
                    Guid.NewGuid().ToString("N"),
                    "transfer-complete",
                    "Transferencia completada",
                    $"{tr.ItemName} ha llegado a {tr.StationName}.",
                    AlertSeverity.Information,
                    DateTimeOffset.Now)
                {
                    Localization = new ActivityAlertLocalization("transferCompleteTitle", Array.Empty<object>(), "transferComplete", tr.ItemName, tr.StationName)
                });
            }
        }
    }

    private void OnJournalEvent(GameJournalEvent gameEvent)
    {
        try
        {
            OnJournalEventCore(gameEvent);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("AlertService", $"Unhandled error evaluating journal alert '{gameEvent.EventType}': {ex.Message}");
        }
    }

    private void OnJournalEventCore(GameJournalEvent gameEvent)
    {
        if (gameEvent.IsHistorical)
            return;

        if (gameEvent.EventType == "LoadGame")
        {
            ClearAllActiveAlerts();
            ResetSessionTrackingState();
        }

        if (TryCreateExplorationAlert(gameEvent, out var explorationAlert))
        {
            Notify(explorationAlert);
        }
        else if (TryCreateJournalActivityAlert(gameEvent, out var activityAlert))
        {
            Notify(activityAlert);
            if (gameEvent.EventType == "FSDJump")
            {
                EvaluateRouteCompleteAlert(gameEvent);
                EvaluateHostileSystemAlert(gameEvent);
            }
            else if (gameEvent.EventType == "CommitCrime")
            {
                string? crimeType = GetJournalText(gameEvent.Data, "CrimeType");
                if (crimeType is not null && crimeType.Contains("murder", StringComparison.OrdinalIgnoreCase))
                {
                    string crimeLabel = GetJournalText(gameEvent.Data, "CrimeType_Localised", "CrimeType") ?? "Murder";
                    Notify(new AlertNotification(
                        Guid.NewGuid().ToString("N"),
                        "notoriety-increase",
                        "Aumento de notoriedad",
                        $"Notoriedad aumentada ({crimeLabel}).",
                        AlertSeverity.Warning,
                        gameEvent.Timestamp)
                    {
                        Localization = new ActivityAlertLocalization("notorietyIncreaseTitle", Array.Empty<object>(), "notorietyIncrease", crimeLabel)
                    });
                }
            }
        }
        else if (gameEvent.EventType == "HeatWarning")
        {
            if ((DateTimeOffset.UtcNow - _lastEmergencyDropAlertUtc).TotalSeconds >= 20)
            {
                _lastEmergencyDropAlertUtc = DateTimeOffset.UtcNow;
                Notify(new AlertNotification(
                    Guid.NewGuid().ToString("N"),
                    "emergency-drop",
                    "Aviso térmico / emergencia",
                    "Alerta térmica (80%+): reduce temperatura para evitar daños.",
                    AlertSeverity.Warning,
                    gameEvent.Timestamp)
                {
                    Localization = new ActivityAlertLocalization("emergencyDropTitle", Array.Empty<object>(), "emergencyDrop", "Heat Warning")
                });
            }
        }
        else if (gameEvent.EventType == "SupercruiseExit" &&
                 string.Equals(GetJournalText(gameEvent.Data, "BodyType"), "Star", StringComparison.OrdinalIgnoreCase))
        {
            if ((DateTimeOffset.UtcNow - _lastEmergencyDropAlertUtc).TotalSeconds >= 20)
            {
                _lastEmergencyDropAlertUtc = DateTimeOffset.UtcNow;
                string body = GetJournalText(gameEvent.Data, "Body") ?? "Star";
                Notify(new AlertNotification(
                    Guid.NewGuid().ToString("N"),
                    "emergency-drop",
                    "Caída de emergencia cerca de estrella",
                    $"Salida de supercrucero junto a {body}.",
                    AlertSeverity.Warning,
                    gameEvent.Timestamp)
                {
                    Localization = new ActivityAlertLocalization("emergencyDropTitle", Array.Empty<object>(), "emergencyDrop", body)
                });
            }
        }
        else if (gameEvent.EventType == "AfmuRepairs")
        {
            bool full = gameEvent.Data.TryGetProperty("FullyRepaired", out var fp) && fp.ValueKind == System.Text.Json.JsonValueKind.True;
            if (full || (TryGetJournalNumber(gameEvent.Data, "Health", out double h) && h >= 0.99))
            {
                string mod = GetJournalText(gameEvent.Data, "Module_Localised", "Module") ?? "Module";
                Notify(new AlertNotification(
                    Guid.NewGuid().ToString("N"),
                    "afmu-repairs",
                    "Reparación AFMU completada",
                    $"{mod} reparado al 100%.",
                    AlertSeverity.Information,
                    gameEvent.Timestamp)
                {
                    Localization = new ActivityAlertLocalization("afmuRepairsTitle", Array.Empty<object>(), "afmuRepairs", mod)
                });
            }
        }
        else if (gameEvent.EventType == "MissionRedirected")
        {
            string dest = GetJournalText(gameEvent.Data, "NewDestinationStation", "NewDestinationSystem") ?? "Estación";
            string? missionId = JsonElementExtensions.GetStr(gameEvent.Data, "MissionID")
                ?? (TryGetJournalNumber(gameEvent.Data, "MissionID", out double mIdNum)
                    ? ((long)mIdNum).ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : null);
            bool isPassenger = !string.IsNullOrWhiteSpace(missionId) &&
                _fileWatcher.State.PassengerManifest.Any(p => string.Equals(p.MissionId, missionId, StringComparison.OrdinalIgnoreCase));
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                isPassenger ? "passenger-alert" : "mission-redirected",
                isPassenger ? "Aviso de pasajero VIP" : "Misión redirigida / lista",
                $"Nuevo destino de misión: {dest}.",
                isPassenger ? AlertSeverity.Warning : AlertSeverity.Information,
                gameEvent.Timestamp)
            {
                Localization = isPassenger
                    ? new ActivityAlertLocalization("passengerAlertTitle", Array.Empty<object>(), "passengerAlert", dest)
                    : new ActivityAlertLocalization("missionRedirectedTitle", Array.Empty<object>(), "missionRedirected", dest)
            });
        }
        else if (gameEvent.EventType is "Promotion" or "EngineerProgress")
        {
            EvaluatePromotionOrEngineerAlert(gameEvent);
        }
        else if (gameEvent.EventType == "SAASignalsFound")
        {
            EvaluateMiningHotspotAlert(gameEvent);
        }
        else if (gameEvent.EventType is "ShipyardTransfer" or "ModuleRetrieve")
        {
            RegisterPendingTransfer(gameEvent);
        }
        else if (gameEvent.EventType == "Synthesis")
        {
            string synthName = GetJournalText(gameEvent.Data, "Name") ?? "Synthesis";
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "synthesis-complete",
                "Síntesis completada",
                $"Síntesis completada: {synthName}.",
                AlertSeverity.Information,
                gameEvent.Timestamp)
            {
                Localization = new ActivityAlertLocalization("synthesisCompleteTitle", Array.Empty<object>(), "synthesisComplete", synthName)
            });
        }
        else if (gameEvent.EventType == "Music")
        {
            string? track = GetJournalText(gameEvent.Data, "MusicTrack");
            if (track is not null &&
                (track.Contains("Thargoid", StringComparison.OrdinalIgnoreCase) ||
                 track.Contains("Unknown", StringComparison.OrdinalIgnoreCase)) &&
                (DateTimeOffset.UtcNow - _lastThargoidAlertUtc).TotalSeconds >= 30)
            {
                _lastThargoidAlertUtc = DateTimeOffset.UtcNow;
                Notify(new AlertNotification(
                    Guid.NewGuid().ToString("N"),
                    "thargoid-contact",
                    "Contacto Thargoid detectado",
                    $"Actividad Thargoid detectada ({track}).",
                    AlertSeverity.Critical,
                    gameEvent.Timestamp)
                {
                    Localization = new ActivityAlertLocalization("thargoidContactTitle", Array.Empty<object>(), "thargoidContact", track)
                });
            }
        }
        else if (gameEvent.EventType is "Touchdown" or "Liftoff")
        {
            bool playerCtrl = !gameEvent.Data.TryGetProperty("PlayerControlled", out var pc) || pc.ValueKind != System.Text.Json.JsonValueKind.False;
            if (playerCtrl)
            {
                string body = GetJournalText(gameEvent.Data, "Body") ?? _fileWatcher.State.BodyName;
                if (string.IsNullOrWhiteSpace(body)) body = "Surface";
                string label = gameEvent.EventType == "Touchdown" ? $"Touchdown · {body}" : $"Liftoff · {body}";
                Notify(new AlertNotification(
                    Guid.NewGuid().ToString("N"),
                    "surface-touchdown",
                    gameEvent.EventType == "Touchdown" ? "Aterrizaje completado" : "Despegue completado",
                    label,
                    AlertSeverity.Information,
                    gameEvent.Timestamp)
                {
                    Localization = new ActivityAlertLocalization("surfaceTouchdownTitle", Array.Empty<object>(), "surfaceTouchdown", label)
                });
            }
        }
        else if (gameEvent.EventType == "DropshipDeploy")
        {
            string body = GetJournalText(gameEvent.Data, "Body") ?? "Combat Zone";
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "odyssey-combat-alert",
                "Despliegue en zona de combate",
                $"Despliegue a pie en {body}.",
                AlertSeverity.Warning,
                gameEvent.Timestamp)
            {
                Localization = new ActivityAlertLocalization("odysseyCombatTitle", Array.Empty<object>(), "odysseyCombat", body)
            });
        }
        else if (gameEvent.EventType == "HeatDamage")
        {
            _lastHeatDamageAlertUtc = DateTimeOffset.UtcNow;
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "heat-damage",
                "Daño por calor",
                "La nave está sufriendo daño térmico en los módulos.",
                AlertSeverity.Critical,
                gameEvent.Timestamp)
            {
                Localization = new ActivityAlertLocalization("heatDamageTitle", Array.Empty<object>(), "heatDamage")
            });
        }
        else if (gameEvent.EventType == "ModuleMalfunction")
        {
            _lastHeatDamageAlertUtc = DateTimeOffset.UtcNow;
            string modName = GetJournalText(gameEvent.Data, "Module_Localised", "Module") ?? "Módulo";
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "heat-damage",
                "Fallo de módulo",
                $"Mal funcionamiento detectado en {modName}.",
                AlertSeverity.Critical,
                gameEvent.Timestamp)
            {
                Localization = new ActivityAlertLocalization("moduleMalfunctionTitle", Array.Empty<object>(), "moduleMalfunction", modName)
            });
        }
        else if (gameEvent.EventType == "FighterDestroyed")
        {
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "fighter-srv-damage",
                "Caza SLF destruido",
                "Tu caza lanzado desde nave (SLF) ha sido destruido.",
                AlertSeverity.Critical,
                gameEvent.Timestamp)
            {
                Localization = new ActivityAlertLocalization("fighterSrvDamageTitle", Array.Empty<object>(), "fighterSrvDamage", "SLF")
            });
        }
        else if (gameEvent.EventType == "HullDamage")
        {
            bool isFighter = gameEvent.Data.TryGetProperty("Fighter", out var fProp) && fProp.ValueKind == System.Text.Json.JsonValueKind.True;
            bool isSrv = _fileWatcher.State.InSRV;
            if ((isFighter || isSrv) && TryGetJournalNumber(gameEvent.Data, "Health", out double vehHealth) && vehHealth <= 0.5)
            {
                string vehLabel = isFighter ? $"SLF ({vehHealth * 100:0}%)" : $"SRV ({vehHealth * 100:0}%)";
                Notify(new AlertNotification(
                    Guid.NewGuid().ToString("N"),
                    "fighter-srv-damage",
                    "Daños críticos en vehículo",
                    $"Integridad crítica en {vehLabel}.",
                    AlertSeverity.Critical,
                    gameEvent.Timestamp)
                {
                    Localization = new ActivityAlertLocalization("fighterSrvDamageTitle", Array.Empty<object>(), "fighterSrvDamage", vehLabel)
                });
            }
        }
        else if (gameEvent.EventType == "DockingGranted")
        {
            string station = GetJournalText(gameEvent.Data, "StationName") ?? "Estación";
            string stationType = GetJournalText(gameEvent.Data, "StationType") ?? "";
            int pad = TryGetJournalNumber(gameEvent.Data, "LandingPad", out double padNum) ? (int)padNum : 0;
            if (pad > 0)
            {
                string guidance = LandingPadLocatorService.Resolve(pad, stationType).FormatGuidance(_configService.Current.InterfaceLanguage);
                Notify(new AlertNotification(
                    Guid.NewGuid().ToString("N"),
                    "docking-pad",
                    "Plataforma asignada",
                    $"{station} · {guidance}.",
                    AlertSeverity.Information,
                    gameEvent.Timestamp)
                {
                    Localization = new ActivityAlertLocalization("dockingPadTitle", Array.Empty<object>(), "dockingPad", station, guidance)
                });
            }
        }
        else if (gameEvent.EventType == "DockingDenied")
        {
            string station = GetJournalText(gameEvent.Data, "StationName") ?? "Estación";
            string reason = GetJournalText(gameEvent.Data, "Reason") ?? "Denied";
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "docking-denied",
                "Permiso de atraque denegado",
                $"{station}: {reason}.",
                AlertSeverity.Warning,
                gameEvent.Timestamp)
            {
                Localization = new ActivityAlertLocalization("dockingDeniedTitle", Array.Empty<object>(), "dockingDenied", station, reason)
            });
        }
        else if (gameEvent.EventType == "JetConeBoost")
        {
            double boost = TryGetJournalNumber(gameEvent.Data, "BoostValue", out double bv) ? bv : 1.5;
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "jet-cone-boost",
                "FSD sobrecargado",
                $"Sobrecarga de cono de chorro completada ({boost:0.0}x).",
                AlertSeverity.Information,
                gameEvent.Timestamp)
            {
                Localization = new ActivityAlertLocalization("jetConeBoostTitle", Array.Empty<object>(), "jetConeBoost", $"{boost:0.0}")
            });
        }
        else if (gameEvent.EventType is "Scan" or "FSSBodySignals")
        {
            EvaluateHighValueBodyAlert(gameEvent);
        }
        else if (gameEvent.EventType == "CommunityGoal")
        {
            EvaluateCommunityGoalAlert(gameEvent);
        }
        else if (gameEvent.EventType == "ReceiveText")
        {
            EvaluatePlayerMessageAlert(gameEvent);
        }
        else if (gameEvent.EventType == "ShieldState" &&
            gameEvent.Data.TryGetProperty("ShieldsUp", out var shieldsUp) &&
            shieldsUp.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
        {
            bool isUp = shieldsUp.GetBoolean();
            var st = _fileWatcher.State;
            if (isUp)
            {
                SetCondition("shields-down", false, "", "", AlertSeverity.Warning);
            }
            else if (st.InMainShip && !st.Docked && !st.Landed && !st.SilentRunning &&
                     (!st.HasLoadoutTelemetry || st.HasShieldGenerator))
            {
                SetCondition(
                    "shields-down",
                    true,
                    "Escudos caídos",
                    "Los escudos de la nave están desactivados.",
                    AlertSeverity.Warning,
                    new AlertLocalization("shieldsDown"));
            }
        }
        else if (gameEvent.EventType == "CockpitBreached")
        {
            SetCondition(
                "cockpit-breach",
                true,
                "Cabina comprometida",
                "La cabina ha perdido integridad. Comprueba el soporte vital.",
                AlertSeverity.Critical,
                new AlertLocalization("cockpitBreach"));
        }
        else if (gameEvent.EventType == "ShipTargeted")
        {
            EvaluateShipTargetedAlert(gameEvent);
        }
        else if (gameEvent.EventType == "Scanned")
        {
            EvaluateScannedAlert(gameEvent);
        }
        else if (gameEvent.EventType == "UnderAttack")
        {
            if ((DateTimeOffset.UtcNow - _lastUnderAttackAlertUtc).TotalSeconds >= 15)
            {
                _lastUnderAttackAlertUtc = DateTimeOffset.UtcNow;
                Notify(new AlertNotification(
                    Guid.NewGuid().ToString("N"),
                    "under-attack",
                    "Bajo ataque",
                    "Tu nave está recibiendo fuego hostil.",
                    AlertSeverity.Warning,
                    gameEvent.Timestamp)
                {
                    Localization = new ActivityAlertLocalization("underAttackTitle", Array.Empty<object>(), "underAttack")
                });
            }
        }
        else if (gameEvent.EventType == "ProspectedAsteroid")
        {
            EvaluateProspectedAsteroidAlert(gameEvent);
        }
        else if (gameEvent.EventType == "MaterialCollected")
        {
            string? rawName = GetJournalRawText(gameEvent.Data, "Name");
            string? displayName = GetJournalText(gameEvent.Data, "Name_Localised", "Name");
            string? category = GetJournalRawText(gameEvent.Data, "Category");
            if (!string.IsNullOrWhiteSpace(rawName))
            {
                string id = !string.IsNullOrWhiteSpace(category)
                    ? $"{category.Trim().ToLowerInvariant()}:{rawName.Trim().ToLowerInvariant()}"
                    : "";
                bool inWishlist;
                lock (ConfigService.StateSyncRoot)
                {
                    var wishlist = _configService.Current.MaterialWishlist;
                    inWishlist = wishlist is { Count: > 0 } &&
                        (wishlist.ContainsKey(rawName) || (id.Length > 0 && wishlist.ContainsKey(id)));
                }
                if (inWishlist)
                {
                    Notify(new AlertNotification(
                        Guid.NewGuid().ToString("N"),
                        "wishlist-material",
                        "Material buscado recogido",
                        $"★ {displayName ?? rawName} añadido a tu lista de seguimiento.",
                        AlertSeverity.Information,
                        gameEvent.Timestamp)
                    {
                        Localization = new ActivityAlertLocalization(
                            "wishlistMaterialTitle",
                            Array.Empty<object>(),
                            "wishlistMaterial",
                            displayName ?? rawName)
                    });
                }

                // Check if collected material reached 100% max capacity (MaterialsInventory is synced prior to event publish)
                var inv = _fileWatcher.State.MaterialsInventory;
                var matItem = inv.FirstOrDefault(m => string.Equals(m.Name, rawName, StringComparison.OrdinalIgnoreCase));
                int deltaCount = TryGetJournalNumber(gameEvent.Data, "Count", out double c) ? (int)c : 0;
                if (matItem is not null && matItem.MaxCapacity > 0)
                {
                    int total = Math.Max(matItem.Count, deltaCount);
                    if (total >= matItem.MaxCapacity && _warnedFullMaterials.Add(rawName))
                    {
                        Notify(new AlertNotification(
                            Guid.NewGuid().ToString("N"),
                            "material-full",
                            "Material al máximo",
                            $"{displayName ?? rawName} ha alcanzado el 100% ({matItem.MaxCapacity}).",
                            AlertSeverity.Information,
                            gameEvent.Timestamp)
                        {
                            Localization = new ActivityAlertLocalization("materialFullTitle", Array.Empty<object>(), "materialFull", displayName ?? rawName, matItem.MaxCapacity)
                        });
                    }
                    else if (total < matItem.MaxCapacity)
                    {
                        _warnedFullMaterials.Remove(rawName);
                    }
                }
            }
        }
        else if (gameEvent.EventType is "MaterialDiscarded" or "MaterialTrade" or "Synthesis" or "EngineerCraft" or "TechnologyBroker")
        {
            var inv = _fileWatcher.State.MaterialsInventory;
            _warnedFullMaterials.RemoveWhere(name =>
                !inv.Any(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase) && m.MaxCapacity > 0 && m.Count >= m.MaxCapacity));
        }
        else if (gameEvent.EventType is "RepairAll" or "Resurrect" ||
                 gameEvent.EventType == "Repair" && JournalEventHelpers.IsLifeSupportRepair(gameEvent.Data))
        {
            SetCondition("cockpit-breach", false, "", "", AlertSeverity.Critical);
        }
    }

    private void EvaluateShipTargetedAlert(GameJournalEvent gameEvent)
    {
        var data = gameEvent.Data;
        if (!data.TryGetProperty("TargetLocked", out var locked) || locked.ValueKind != System.Text.Json.JsonValueKind.True)
        {
            _lastTargetHadShields = false;
            _lastTargetKey = "";
            _lastWantedTargetKey = "";
            return;
        }
        string ship = GetJournalText(data, "Ship_Localised", "Ship") ?? "Objetivo";
        string pilot = GetJournalText(data, "PilotName_Localised", "PilotName") ?? "";
        string targetKey = string.IsNullOrWhiteSpace(pilot) ? ship : $"{pilot}|{ship}";
        if (!string.Equals(targetKey, _lastTargetKey, StringComparison.OrdinalIgnoreCase))
        {
            _lastTargetKey = targetKey;
            _lastTargetHadShields = false;
            _lastWantedTargetKey = "";
        }
        if (TryGetJournalNumber(data, "ShieldHealth", out double shieldPct))
        {
            if (shieldPct > 0.1)
            {
                _lastTargetHadShields = true;
            }
            else if (_lastTargetHadShields)
            {
                _lastTargetHadShields = false;
                Notify(new AlertNotification(
                    Guid.NewGuid().ToString("N"),
                    "target-shields-down",
                    "Escudos del objetivo caídos",
                    $"Escudos de {ship} desactivados.",
                    AlertSeverity.Information,
                    gameEvent.Timestamp)
                {
                    Localization = new ActivityAlertLocalization("targetShieldsDownTitle", Array.Empty<object>(), "targetShieldsDown", ship)
                });
            }
        }

        if (!TryGetJournalNumber(data, "ScanStage", out double stage) || stage < 3)
            return;
        string? legal = GetJournalRawText(data, "LegalStatus");
        if (!string.Equals(legal, "Wanted", StringComparison.OrdinalIgnoreCase))
            return;
        if (!TryGetJournalNumber(data, "Bounty", out double bounty) || bounty < 200_000)
            return;
        if (string.Equals(_lastWantedTargetKey, targetKey, StringComparison.OrdinalIgnoreCase))
            return;

        _lastWantedTargetKey = targetKey;
        Notify(new AlertNotification(
            Guid.NewGuid().ToString("N"),
            "wanted-target",
            "Objetivo buscado de alta recompensa",
            $"{ship} · Recompensa: {bounty:N0} CR.",
            AlertSeverity.Information,
            gameEvent.Timestamp)
        {
            Localization = new ActivityAlertLocalization("wantedTargetTitle", Array.Empty<object>(), "wantedTarget", ship, bounty)
        });
    }

    private void EvaluateRouteCompleteAlert(GameJournalEvent gameEvent)
    {
        if (!_hadActiveRoute || string.IsNullOrWhiteSpace(_lastRouteFinalSystem))
            return;
        string? arrived = GetJournalText(gameEvent.Data, "StarSystem");
        if (!string.IsNullOrWhiteSpace(arrived) &&
            string.Equals(arrived, _lastRouteFinalSystem, StringComparison.OrdinalIgnoreCase))
        {
            _hadActiveRoute = false;
            _lastRouteFinalSystem = "";
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "route-complete",
                "Destino de ruta alcanzado",
                $"Has llegado al destino final de la ruta: {arrived}.",
                AlertSeverity.Information,
                gameEvent.Timestamp)
            {
                Localization = new ActivityAlertLocalization("routeCompleteTitle", Array.Empty<object>(), "routeComplete", arrived)
            });
        }
    }

    private void EvaluateHighValueBodyAlert(GameJournalEvent gameEvent)
    {
        var data = gameEvent.Data;
        string? bodyName = GetJournalText(data, "BodyName");
        if (string.IsNullOrWhiteSpace(bodyName))
            return;

        if (gameEvent.EventType == "Scan")
        {
            // First discovery check (throttled to once per system, plus always for valuable worlds)
            bool wasDiscovered = !data.TryGetProperty("WasDiscovered", out var wdProp) || wdProp.ValueKind != System.Text.Json.JsonValueKind.False;
            string? planetClass = GetJournalText(data, "PlanetClass");
            string? terraform = GetJournalText(data, "TerraformState");
            bool isValuableClass = planetClass is not null && (
                planetClass.Contains("Earthlike", StringComparison.OrdinalIgnoreCase) ||
                planetClass.Contains("Water world", StringComparison.OrdinalIgnoreCase) ||
                planetClass.Contains("Ammonia world", StringComparison.OrdinalIgnoreCase));
            bool isTerraformable = !string.IsNullOrWhiteSpace(terraform) &&
                !terraform.Equals("None", StringComparison.OrdinalIgnoreCase);

            if (!wasDiscovered)
            {
                string sys = GetJournalText(data, "StarSystem") ?? _fileWatcher.State.CurrentSystem;
                if (isValuableClass || isTerraformable || !string.Equals(sys, _lastFirstDiscoverySystem, StringComparison.OrdinalIgnoreCase))
                {
                    _lastFirstDiscoverySystem = sys;
                    Notify(new AlertNotification(
                        Guid.NewGuid().ToString("N"),
                        "first-discovery",
                        "Primer descubrimiento",
                        $"Cuerpo sin descubrir previamente: {bodyName}.",
                        AlertSeverity.Information,
                        gameEvent.Timestamp)
                    {
                        Localization = new ActivityAlertLocalization("firstDiscoveryTitle", Array.Empty<object>(), "firstDiscovery", bodyName)
                    });
                }
            }

            // Pristine Metallic ring check
            string? reserve = GetJournalText(data, "ReserveLevel");
            if (reserve is not null && reserve.Contains("Pristine", StringComparison.OrdinalIgnoreCase) &&
                data.TryGetProperty("Rings", out var rings) && rings.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var ring in rings.EnumerateArray())
                {
                    string? ringClass = GetJournalText(ring, "RingClass");
                    if (ringClass is not null && ringClass.Contains("Metalic", StringComparison.OrdinalIgnoreCase))
                    {
                        string ringName = GetJournalText(ring, "Name") ?? bodyName;
                        Notify(new AlertNotification(
                            Guid.NewGuid().ToString("N"),
                            "mining-hotspot",
                            "Anillo metálico prístino",
                            $"{ringName} · Pristine Metallic.",
                            AlertSeverity.Information,
                            gameEvent.Timestamp)
                        {
                            Localization = new ActivityAlertLocalization("miningHotspotTitle", Array.Empty<object>(), "miningHotspot", ringName, "Pristine Metallic")
                        });
                        break;
                    }
                }
            }

            if (!isValuableClass && !isTerraformable)
                return;

            string descriptor = isTerraformable && planetClass is not null
                ? $"{planetClass} ({terraform})"
                : (planetClass ?? terraform ?? "High-value body");
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "high-value-body",
                "Cuerpo de alto valor",
                $"{bodyName} · {descriptor}.",
                AlertSeverity.Information,
                gameEvent.Timestamp)
            {
                Localization = new ActivityAlertLocalization("highValueBodyTitle", Array.Empty<object>(), "highValueBody", bodyName, descriptor)
            });
        }
        else if (gameEvent.EventType == "FSSBodySignals" &&
                 data.TryGetProperty("Signals", out var signals) &&
                 signals.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var sig in signals.EnumerateArray())
            {
                string? sigType = GetJournalText(sig, "Type");
                if (sigType is not null && sigType.Contains("Biological", StringComparison.OrdinalIgnoreCase) &&
                    TryGetJournalNumber(sig, "Count", out double bioCount) && bioCount >= 1)
                {
                    Notify(new AlertNotification(
                        Guid.NewGuid().ToString("N"),
                        "high-value-body",
                        "Señales biológicas detectadas",
                        $"{bodyName} · {(int)bioCount} bio.",
                        AlertSeverity.Information,
                        gameEvent.Timestamp)
                    {
                        Localization = new ActivityAlertLocalization("highValueBodyTitle", Array.Empty<object>(), "highValueBody", bodyName, $"Bio ×{(int)bioCount}")
                    });
                    break;
                }
            }
        }
    }

    private void EvaluateCommunityGoalAlert(GameJournalEvent gameEvent)
    {
        if (!gameEvent.Data.TryGetProperty("CurrentGoals", out var goals) ||
            goals.ValueKind != System.Text.Json.JsonValueKind.Array)
            return;

        foreach (var goal in goals.EnumerateArray())
        {
            int cgId = TryGetJournalNumber(goal, "CGID", out double idVal) ? (int)idVal : 0;
            if (cgId == 0) continue;
            long contrib = TryGetJournalNumber(goal, "PlayerContribution", out double cVal) ? (long)cVal : 0;
            if (contrib <= 0) continue;

            string title = GetJournalText(goal, "Title") ?? $"CG #{cgId}";
            int band = TryGetJournalNumber(goal, "PlayerPercentileBand", out double bVal) ? (int)bVal : 100;
            bool complete = goal.TryGetProperty("IsComplete", out var compProp) && compProp.ValueKind == System.Text.Json.JsonValueKind.True;
            string status = complete ? "100%" : $"Top {band}%";

            if (_lastCgState.TryGetValue(cgId, out string? prev) && !string.Equals(prev, status, StringComparison.Ordinal))
            {
                Notify(new AlertNotification(
                    Guid.NewGuid().ToString("N"),
                    "community-goal-update",
                    "Actualización de Objetivo Comunitario",
                    $"{title} · {status}.",
                    AlertSeverity.Information,
                    gameEvent.Timestamp)
                {
                    Localization = new ActivityAlertLocalization("cgUpdateTitle", Array.Empty<object>(), "cgUpdate", title, status)
                });
            }
            _lastCgState[cgId] = status;
        }
    }

    private void EvaluatePlayerMessageAlert(GameJournalEvent gameEvent)
    {
        string? channel = GetJournalText(gameEvent.Data, "Channel");
        string? rawSender = GetJournalRawText(gameEvent.Data, "From");
        string? rawMessage = GetJournalRawText(gameEvent.Data, "Message");
        string sender = GetJournalText(gameEvent.Data, "From_Localised", "From") ?? "CMDR";
        string message = GetJournalText(gameEvent.Data, "Message_Localised", "Message") ?? "";
        if (string.IsNullOrWhiteSpace(message))
            return;

        if (channel is not null && channel.Equals("npc", StringComparison.OrdinalIgnoreCase) &&
            _fileWatcher.State.PassengerManifest.Count > 0 &&
            ((rawSender?.Contains("Passenger", StringComparison.OrdinalIgnoreCase) == true) ||
             (rawMessage?.Contains("Passenger", StringComparison.OrdinalIgnoreCase) == true) ||
             (rawMessage?.Contains("HullDamage", StringComparison.OrdinalIgnoreCase) == true) ||
             (rawMessage?.Contains("Unhappy", StringComparison.OrdinalIgnoreCase) == true) ||
             sender.Contains("Passenger", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("passenger", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("unhappy", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("hull", StringComparison.OrdinalIgnoreCase)))
        {
            string shortMsg = message.Length > 120 ? message[..117] + "..." : message;
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "passenger-alert",
                "Aviso de pasajero VIP",
                $"{sender}: {shortMsg}",
                AlertSeverity.Warning,
                gameEvent.Timestamp)
            {
                Localization = new ActivityAlertLocalization("passengerAlertTitle", Array.Empty<object>(), "passengerAlert", shortMsg)
            });
            return;
        }

        if (channel is null ||
            (!channel.Equals("player", StringComparison.OrdinalIgnoreCase) &&
             !channel.Equals("wing", StringComparison.OrdinalIgnoreCase) &&
             !channel.Equals("squadron", StringComparison.OrdinalIgnoreCase)))
            return;

        if (message.Length > 120)
            message = message[..117] + "...";

        Notify(new AlertNotification(
            Guid.NewGuid().ToString("N"),
            "player-message",
            "Mensaje directo",
            $"{sender}: {message}",
            AlertSeverity.Information,
            gameEvent.Timestamp)
        {
            Localization = new ActivityAlertLocalization("playerMessageTitle", Array.Empty<object>(), "playerMessage", sender, message)
        });
    }

    private void EvaluateHostileSystemAlert(GameJournalEvent gameEvent)
    {
        var data = gameEvent.Data;
        string sys = GetJournalText(data, "StarSystem") ?? "System";
        string? rawSec = GetJournalRawText(data, "SystemSecurity");
        string? sec = GetJournalText(data, "SystemSecurity_Localised", "SystemSecurity");
        bool isAnarchyOrLow =
            (rawSec is not null && (
                rawSec.Contains("Anarchy", StringComparison.OrdinalIgnoreCase) ||
                rawSec.Contains("Low", StringComparison.OrdinalIgnoreCase))) ||
            (sec is not null && (
                sec.Contains("Anarchy", StringComparison.OrdinalIgnoreCase) ||
                sec.Contains("Low", StringComparison.OrdinalIgnoreCase)));
        bool isHostilePower = data.TryGetProperty("PowerplayState", out var pp) &&
            pp.ValueKind == System.Text.Json.JsonValueKind.String &&
            (pp.GetString()?.Contains("Hostile", StringComparison.OrdinalIgnoreCase) == true);

        if (!isAnarchyOrLow && !isHostilePower)
            return;

        string status = isHostilePower ? "Hostile Powerplay" : (sec ?? rawSec ?? "Anarchy");
        Notify(new AlertNotification(
            Guid.NewGuid().ToString("N"),
            "hostile-system",
            "Sistema de riesgo",
            $"{sys} ({status}).",
            AlertSeverity.Warning,
            gameEvent.Timestamp)
        {
            Localization = new ActivityAlertLocalization("hostileSystemTitle", Array.Empty<object>(), "hostileSystem", sys, status)
        });
    }

    private void EvaluatePromotionOrEngineerAlert(GameJournalEvent gameEvent)
    {
        var data = gameEvent.Data;
        if (gameEvent.EventType == "Promotion")
        {
            foreach (string rankField in new[] { "Combat", "Trade", "Explore", "Exobiologist", "Soldier", "Mercenary", "CQC", "Federation", "Empire" })
            {
                if (TryGetJournalNumber(data, rankField, out double rankVal))
                {
                    string displayRank = rankField == "Soldier" ? "Mercenary" : rankField;
                    string label = $"{displayRank} ({(int)rankVal})";
                    Notify(new AlertNotification(
                        Guid.NewGuid().ToString("N"),
                        "rank-promotion",
                        "¡Ascenso de rango!",
                        $"Nuevo rango alcanzado: {label}.",
                        AlertSeverity.Information,
                        gameEvent.Timestamp)
                    {
                        Localization = new ActivityAlertLocalization("rankPromotionTitle", Array.Empty<object>(), "rankPromotion", label)
                    });
                    return;
                }
            }
        }
        else if (gameEvent.EventType == "EngineerProgress")
        {
            string? eng = GetJournalText(data, "Engineer");
            string? prog = GetJournalText(data, "Progress");
            if (!string.IsNullOrWhiteSpace(eng) &&
                (string.Equals(prog, "Unlocked", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(prog, "Invited", StringComparison.OrdinalIgnoreCase)))
            {
                string label = $"{eng} ({prog})";
                Notify(new AlertNotification(
                    Guid.NewGuid().ToString("N"),
                    "rank-promotion",
                    "Progreso de ingeniero",
                    $"{label}.",
                    AlertSeverity.Information,
                    gameEvent.Timestamp)
                {
                    Localization = new ActivityAlertLocalization("rankPromotionTitle", Array.Empty<object>(), "rankPromotion", label)
                });
            }
        }
    }

    private void EvaluateMiningHotspotAlert(GameJournalEvent gameEvent)
    {
        var data = gameEvent.Data;
        string body = GetJournalText(data, "BodyName") ?? "Ring";
        if (!body.Contains("Ring", StringComparison.OrdinalIgnoreCase))
            return;
        if (!data.TryGetProperty("Signals", out var signals) || signals.ValueKind != System.Text.Json.JsonValueKind.Array)
            return;

        var hotspotNames = new List<string>();
        foreach (var sig in signals.EnumerateArray())
        {
            string? name = GetJournalText(sig, "Type_Localised", "Type");
            if (!string.IsNullOrWhiteSpace(name) && !hotspotNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                hotspotNames.Add(name);
        }
        if (hotspotNames.Count == 0)
            return;

        string summary = string.Join(", ", hotspotNames.Take(3));
        Notify(new AlertNotification(
            Guid.NewGuid().ToString("N"),
            "mining-hotspot",
            "Hotspots de minería detectados",
            $"{body}: {summary}.",
            AlertSeverity.Information,
            gameEvent.Timestamp)
        {
            Localization = new ActivityAlertLocalization("miningHotspotTitle", Array.Empty<object>(), "miningHotspot", body, summary)
        });
    }

    private void RegisterPendingTransfer(GameJournalEvent gameEvent)
    {
        var data = gameEvent.Data;
        if (!TryGetJournalNumber(data, "TransferTime", out double seconds) || seconds <= 0)
            return;

        string item = gameEvent.EventType == "ShipyardTransfer"
            ? (GetJournalText(data, "ShipType_Localised", "ShipType") ?? "Ship")
            : (GetJournalText(data, "RetrievedItem_Localised", "RetrievedItem") ?? "Module");
        string station = string.IsNullOrWhiteSpace(_fileWatcher.State.StationName) ? "Station" : _fileWatcher.State.StationName;
        var arrivalUtc = gameEvent.Timestamp.ToUniversalTime().AddSeconds(seconds);
        if (arrivalUtc <= DateTimeOffset.UtcNow)
            return;

        lock (_pendingTransfers)
        {
            _pendingTransfers.Add((item, station, arrivalUtc));
        }
    }

    private void EvaluateScannedAlert(GameJournalEvent gameEvent)
    {
        string scanType = GetJournalText(gameEvent.Data, "ScanType") ?? "Scan";
        if (_hasIllicitCargoOrPassengers)
        {
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "ship-scanned",
                "¡Escaneo con carga o pasajeros ilegales!",
                $"Escaneo detectado ({scanType}) con carga robada o pasajeros buscados a bordo.",
                AlertSeverity.Critical,
                gameEvent.Timestamp)
            {
                Localization = new ActivityAlertLocalization("illegalScanTitle", Array.Empty<object>(), "illegalScan", scanType)
            });
        }
        else
        {
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "ship-scanned",
                "Nave escaneada",
                $"Tu nave ha sido escaneada ({scanType}).",
                AlertSeverity.Warning,
                gameEvent.Timestamp)
            {
                Localization = new ActivityAlertLocalization("shipScannedTitle", Array.Empty<object>(), "shipScanned", scanType)
            });
        }
    }

    private void EvaluateProspectedAsteroidAlert(GameJournalEvent gameEvent)
    {
        var data = gameEvent.Data;
        string? motherlode = GetJournalText(data, "MotherlodeMaterial_Localised", "MotherlodeMaterial");
        if (!string.IsNullOrWhiteSpace(motherlode))
        {
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "mining-prospect",
                "Núcleo de asteroide detectado",
                $"Núcleo de {motherlode}.",
                AlertSeverity.Information,
                gameEvent.Timestamp)
            {
                Localization = new ActivityAlertLocalization("miningCoreTitle", Array.Empty<object>(), "miningCore", motherlode)
            });
            return;
        }

        if (!data.TryGetProperty("Materials", out var mats) || mats.ValueKind != System.Text.Json.JsonValueKind.Array)
            return;

        string[] targets = (_configService.Current.MiningTargetMinerals ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int minPct = Math.Clamp(_configService.Current.MiningMinPercent, 1, 100);

        string? bestName = null;
        double bestProp = 0;
        foreach (var mat in mats.EnumerateArray())
        {
            string rawName = GetJournalText(mat, "Name") ?? "";
            string dispName = GetJournalText(mat, "Name_Localised", "Name") ?? rawName;
            if (!TryGetJournalNumber(mat, "Proportion", out double prop) || prop < minPct)
                continue;
            bool match = targets.Length == 0 || targets.Any(t =>
                rawName.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                dispName.Contains(t, StringComparison.OrdinalIgnoreCase));
            if (match && prop > bestProp)
            {
                bestProp = prop;
                bestName = dispName;
            }
        }

        if (bestName is not null)
        {
            Notify(new AlertNotification(
                Guid.NewGuid().ToString("N"),
                "mining-prospect",
                "Asteroide rentable detectado",
                $"{bestName} al {bestProp:0}%.",
                AlertSeverity.Information,
                gameEvent.Timestamp)
            {
                Localization = new ActivityAlertLocalization("miningTargetTitle", Array.Empty<object>(), "miningTarget", bestName, Math.Round(bestProp))
            });
        }
    }

    private bool TryCreateExplorationAlert(
        GameJournalEvent gameEvent,
        out AlertNotification alert)
    {
        string title;
        string message;
        ActivityAlertLocalization localization;
        var data = gameEvent.Data;

        switch (gameEvent.EventType)
        {
            case "FSSDiscoveryScan":
                title = "Barrido FSS completado";
                int bodies = TryGetJournalNumber(data, new[] { "BodyCount", "Bodies" }, out var bodyCount)
                    ? (int)bodyCount
                    : 0;
                message = bodies > 0
                    ? $"El escáner de espectro completo ha identificado {bodies} cuerpos."
                    : "Se ha completado el barrido del escáner de espectro completo.";
                localization = bodies > 0
                    ? new("fssTitle", Array.Empty<object>(), "fssBodies", bodies)
                    : new("fssTitle", Array.Empty<object>(), "fssComplete");
                break;

            case "FSSAllBodiesFound":
                title = "Todos los cuerpos descubiertos";
                string? journalSystem = GetJournalText(data, "SystemName");
                string system = journalSystem ?? "el sistema actual";
                message = $"Se han descubierto todos los cuerpos de {system}.";
                localization = new("allBodiesTitle", Array.Empty<object>(), "fssAll",
                    journalSystem is null ? new LocalizedAlertArgument("currentSystem") : journalSystem);
                break;

            case "SAAScanComplete":
                title = "Cartografía planetaria completada";
                string? journalBodyName = GetJournalText(data, "BodyName");
                string bodyName = journalBodyName ?? "Cuerpo planetario";
                double? probesValue = GetJournalNumeric(data, "ProbesUsed");
                string? probes = probesValue?.ToString("N0");
                message = probes == null
                    ? $"{bodyName} ha sido cartografiado."
                    : $"{bodyName} ha sido cartografiado con {probes} sondas.";
                bool efficient = TryGetJournalNumber(data, "EfficiencyTarget", out var efficiencyTarget) &&
                    probesValue.HasValue && probesValue.Value <= efficiencyTarget;
                if (efficient)
                    message += " Objetivo de eficiencia alcanzado.";
                object bodyArgument = journalBodyName is null ? new LocalizedAlertArgument("planetaryBody") : journalBodyName;
                localization = probesValue.HasValue
                    ? new("mappingTitle", Array.Empty<object>(), efficient ? "mappingEfficient" : "mappingProbes", bodyArgument, probesValue.Value)
                    : new("mappingTitle", Array.Empty<object>(), "mapping", bodyArgument);
                break;

            case "ScanOrganic":
                if (!string.Equals(
                    GetJournalText(data, "ScanType"),
                    "Analyse",
                    StringComparison.OrdinalIgnoreCase))
                {
                    alert = null!;
                    return false;
                }

                title = "Exobiología analizada";
                string? journalSpecies = GetJournalText(data, "Species_Localised", "Species");
                string species = journalSpecies ?? "Especie orgánica";
                string genus = GetJournalText(data, "Genus_Localised", "Genus") ?? "";
                string body = ResolveOrganicBodyName(data);
                message = string.Join(" · ", new[] { species, genus, body }
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
                var organicParts = new List<object>
                {
                    journalSpecies is null ? new LocalizedAlertArgument("organicSpecies") : journalSpecies
                };
                if (!string.IsNullOrWhiteSpace(genus)) organicParts.Add(genus);
                if (!string.IsNullOrWhiteSpace(body)) organicParts.Add(body);
                localization = new("organicTitle", Array.Empty<object>(), JoinedKey(organicParts.Count), organicParts.ToArray());
                break;

            case "CodexEntry":
                title = "Descubrimiento registrado en el Codex";
                string? journalCodexName = GetJournalText(data, "Name_Localised", "Name");
                string codexName = journalCodexName ?? "Nuevo descubrimiento";
                string? category = GetJournalText(data, "Category_Localised", "Category");
                string? region = GetJournalText(data, "Region_Localised", "Region");
                message = string.Join(" · ", new[] { codexName, category, region }
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
                var codexParts = new List<object>
                {
                    journalCodexName is null ? new LocalizedAlertArgument("newDiscovery") : journalCodexName
                };
                if (!string.IsNullOrWhiteSpace(category)) codexParts.Add(category);
                if (!string.IsNullOrWhiteSpace(region)) codexParts.Add(region);
                localization = new("codexTitle", Array.Empty<object>(), JoinedKey(codexParts.Count), codexParts.ToArray());
                break;

            case "SellExplorationData":
            case "MultiSellExplorationData":
                title = "Datos de exploración vendidos";
                int systems = data.TryGetProperty("Systems", out var systemsElement) &&
                    systemsElement.ValueKind == System.Text.Json.JsonValueKind.Array
                    ? systemsElement.GetArrayLength()
                    : 0;
                double? earningsValue = GetJournalNumeric(data, "TotalEarnings");
                string? earnings = earningsValue?.ToString("N0");
                message = systems > 0
                    ? $"{systems} sistemas entregados"
                    : "Se ha registrado la entrega de datos exploratorios";
                if (earnings != null)
                    message += $"; ingresos: {earnings} CR";
                message += ".";
                localization = systems > 0
                    ? earningsValue.HasValue
                        ? new("soldExplorationTitle", Array.Empty<object>(), "soldSystemsEarnings", systems, earningsValue.Value)
                        : new("soldExplorationTitle", Array.Empty<object>(), "soldSystems", systems)
                    : earningsValue.HasValue
                        ? new("soldExplorationTitle", Array.Empty<object>(), "soldEarnings", earningsValue.Value)
                        : new("soldExplorationTitle", Array.Empty<object>(), "soldNone");
                break;

            default:
                alert = null!;
                return false;
        }

        alert = new AlertNotification(
            Guid.NewGuid().ToString("N"),
            "exploration-activity",
            title,
            message,
            AlertSeverity.Information,
            gameEvent.Timestamp) { Localization = localization };
        return true;
    }

    private static string JoinedKey(int count) => count switch
    {
        1 => "joinedOne",
        2 => "joinedTwo",
        3 => "joinedThree",
        _ => throw new ArgumentOutOfRangeException(nameof(count))
    };

    private static bool TryCreateJournalActivityAlert(
        GameJournalEvent gameEvent,
        out AlertNotification alert)
    {
        string eventType = gameEvent.EventType;
        string alertId;
        string title;
        string message;
        ActivityAlertLocalization? localization = null;
        AlertSeverity severity = AlertSeverity.Information;
        var data = gameEvent.Data;

        switch (eventType)
        {
            case "StartJump":
                if (!string.Equals(GetJournalText(data, "JumpType"), "Hyperspace", StringComparison.OrdinalIgnoreCase))
                {
                    alert = null!;
                    return false;
                }
                string? jumpStarClass = GetJournalText(data, "StarClass");
                string? jumpTarget = GetJournalText(data, "StarSystem");
                if (EliteFileWatcherService.IsHazardousStarClass(jumpStarClass))
                {
                    alertId = "copilot-safety";
                    title = "Estrella peligrosa en destino";
                    severity = AlertSeverity.Critical;
                    message = $"Destino {jumpTarget ?? "siguiente sistema"} (clase {jumpStarClass}). Reduce gases a cero al salir del salto.";
                    localization = new("jumpHazardTitle", Array.Empty<object>(), "jumpHazard",
                        jumpTarget is null ? new LocalizedAlertArgument("newSystem") : jumpTarget,
                        jumpStarClass ?? "");
                    break;
                }
                if (EliteFileWatcherService.IsScoopableStarClass(jumpStarClass))
                {
                    alertId = "scoopable-star";
                    title = "Estrella repostable en destino";
                    severity = AlertSeverity.Information;
                    message = $"Saltando a {jumpTarget ?? "siguiente sistema"} (clase {jumpStarClass}, repostable).";
                    localization = new("jumpScoopableTitle", Array.Empty<object>(), "jumpScoopable",
                        jumpTarget is null ? new LocalizedAlertArgument("newSystem") : jumpTarget,
                        jumpStarClass ?? "");
                    break;
                }
                alert = null!;
                return false;

            case "FSDJump":
                alertId = "jump-arrival";
                title = "Llegada a sistema";
                string? systemName = GetJournalText(data, "StarSystem");
                message = $"Has llegado a {systemName ?? "un nuevo sistema"}.";
                localization = new("arrivalTitle", Array.Empty<object>(), "arrival",
                    systemName is null ? new LocalizedAlertArgument("newSystem") : systemName);
                break;

            case "Docked":
                alertId = "docking";
                title = "Atraque";
                string? dockedStation = GetJournalText(data, "StationName");
                message = $"Acoplado en {dockedStation ?? "la estación"}.";
                localization = new("dockedTitle", Array.Empty<object>(), "docked",
                    dockedStation is null ? new LocalizedAlertArgument("station") : dockedStation);
                break;

            case "Undocked":
                alertId = "docking";
                title = "Desatraque";
                string? undockedStation = GetJournalText(data, "StationName");
                message = $"Desacoplado de {undockedStation ?? "la estación"}.";
                localization = new("undockedTitle", Array.Empty<object>(), "undocked",
                    undockedStation is null ? new LocalizedAlertArgument("station") : undockedStation);
                break;

            case "MissionAccepted":
            case "MissionCompleted":
            case "MissionAbandoned":
            case "MissionFailed":
            case "MissionExpired":
                alertId = "mission-activity";
                title = eventType switch
                {
                    "MissionAccepted" => "Misión aceptada",
                    "MissionCompleted" => "Misión completada",
                    "MissionAbandoned" => "Misión abandonada",
                    "MissionExpired" => "Misión vencida",
                    _ => "Misión fallida"
                };
                string? journalMissionName = GetJournalText(data, "Name_Localised", "LocalisedName", "Name");
                string missionName = journalMissionName ?? "Misión";
                object missionArgument = journalMissionName is null ? new LocalizedAlertArgument("mission") : journalMissionName;
                string titleKey = eventType switch
                {
                    "MissionAccepted" => "missionAcceptedTitle",
                    "MissionCompleted" => "missionCompletedTitle",
                    "MissionAbandoned" => "missionAbandonedTitle",
                    "MissionExpired" => "missionExpiredTitle",
                    _ => "missionFailedTitle"
                };
                message = $"{missionName}.";
                localization = new(titleKey, Array.Empty<object>(), "missionSimple", missionArgument);
                if (eventType == "MissionCompleted" && TryGetJournalNumber(data, "Reward", out var reward))
                {
                    message = $"{missionName}. Recompensa: {reward:N0} CR.";
                    localization = new(titleKey, Array.Empty<object>(), "missionReward", missionArgument, reward);
                }
                if (eventType is "MissionFailed" or "MissionExpired")
                    severity = AlertSeverity.Warning;
                break;

            case "RedeemVoucher":
            case "Bounty":
            case "FactionKillBond":
                alertId = "bounty-reward";
                title = eventType switch
                {
                    "RedeemVoucher" => "Vale canjeado",
                    "FactionKillBond" => "Recompensa de combate",
                    _ => "Recompensa por objetivo"
                };
                double? rewardValue = GetJournalNumeric(data, "Amount", "TotalReward", "Reward");
                string? rewardAmount = rewardValue?.ToString("N0");
                string? rewardType = GetJournalText(data, "Type", "Faction");
                message = string.Join(" · ", new[]
                {
                    rewardType,
                    rewardAmount == null ? null : $"{rewardAmount} CR"
                }.Where(value => !string.IsNullOrWhiteSpace(value)));
                if (message.Length == 0)
                    message = "Se ha registrado una recompensa en el Journal.";
                string rewardTitleKey = eventType switch
                {
                    "RedeemVoucher" => "voucherTitle",
                    "FactionKillBond" => "combatRewardTitle",
                    _ => "bountyTitle"
                };
                localization = rewardType is not null
                    ? rewardValue.HasValue
                        ? new(rewardTitleKey, Array.Empty<object>(), "rewardBoth", rewardType, rewardValue.Value)
                        : new(rewardTitleKey, Array.Empty<object>(), "rawValue", rewardType)
                    : rewardValue.HasValue
                        ? new(rewardTitleKey, Array.Empty<object>(), "rewardAmount", rewardValue.Value)
                        : new(rewardTitleKey, Array.Empty<object>(), "rewardNone");
                break;

            case "CommitCrime":
                alertId = "crime-committed";
                title = "Delito cometido";
                severity = AlertSeverity.Warning;
                string? crime = GetJournalText(data, "CrimeType_Localised", "CrimeType");
                double? fineValue = GetJournalNumeric(data, "Fine");
                string? fine = fineValue?.ToString("N0");
                message = string.Join(" · ", new[]
                {
                    crime,
                    fine == null ? null : $"Multa: {fine} CR"
                }.Where(value => !string.IsNullOrWhiteSpace(value)));
                if (message.Length == 0)
                    message = "El Journal ha registrado un delito.";
                localization = crime is not null
                    ? fineValue.HasValue
                        ? new("crimeTitle", Array.Empty<object>(), "crimeBoth", crime, fineValue.Value)
                        : new("crimeTitle", Array.Empty<object>(), "rawValue", crime)
                    : fineValue.HasValue
                        ? new("crimeTitle", Array.Empty<object>(), "fineOnly", fineValue.Value)
                        : new("crimeTitle", Array.Empty<object>(), "crimeNone");
                break;

            case "MarketBuy":
            case "MarketSell":
            case "CollectCargo":
            case "EjectCargo":
            case "MarketTransfer":
            case "CargoDepot":
                alertId = "cargo-activity";
                title = eventType switch
                {
                    "MarketBuy" => "Carga comprada",
                    "MarketSell" => "Carga vendida",
                    "CollectCargo" => "Carga recogida",
                    "EjectCargo" => "Carga expulsada",
                    "MarketTransfer" => "Transferencia de carga",
                    _ => "Actividad de carga"
                };
                string? commodity = GetJournalText(data, "Type_Localised", "Commodity_Localised", "Type", "Commodity");
                double? countValue = GetJournalNumeric(data, "Count");
                string? count = countValue?.ToString("N0");
                message = string.Join(" · ", new[]
                {
                    commodity,
                    count == null ? null : $"Cantidad: {count}"
                }.Where(value => !string.IsNullOrWhiteSpace(value)));
                if (message.Length == 0)
                    message = "Se ha registrado un cambio en la carga.";
                string cargoTitleKey = eventType switch
                {
                    "MarketBuy" => "cargoBoughtTitle",
                    "MarketSell" => "cargoSoldTitle",
                    "CollectCargo" => "cargoCollectedTitle",
                    "EjectCargo" => "cargoEjectedTitle",
                    "MarketTransfer" => "cargoTransferTitle",
                    _ => "cargoActivityTitle"
                };
                localization = commodity is not null
                    ? countValue.HasValue
                        ? new(cargoTitleKey, Array.Empty<object>(), "cargoBoth", commodity, countValue.Value)
                        : new(cargoTitleKey, Array.Empty<object>(), "rawValue", commodity)
                    : countValue.HasValue
                        ? new(cargoTitleKey, Array.Empty<object>(), "countOnly", countValue.Value)
                        : new(cargoTitleKey, Array.Empty<object>(), "cargoNone");
                break;

            case "CarrierJump":
            case "CarrierJumpRequest":
            case "CarrierJumpCancelled":
            case "CarrierBuy":
            case "CarrierDecommission":
                alertId = "carrier-activity";
                title = eventType switch
                {
                    "CarrierJump" => "Salto de portanaves",
                    "CarrierJumpRequest" => "Salto de portanaves solicitado",
                    "CarrierJumpCancelled" => "Salto de portanaves cancelado",
                    "CarrierBuy" => "Portanaves adquirido",
                    _ => "Desmantelamiento de portanaves"
                };
                string? destination = GetJournalText(data, "SystemName", "StarSystem", "CarrierName");
                message = destination == null
                    ? "Se ha registrado una operación de portanaves."
                    : $"Destino o portanaves: {destination}.";
                string carrierTitleKey = eventType switch
                {
                    "CarrierJump" => "carrierJumpTitle",
                    "CarrierJumpRequest" => "carrierRequestTitle",
                    "CarrierJumpCancelled" => "carrierCancelTitle",
                    "CarrierBuy" => "carrierBuyTitle",
                    _ => "carrierDecommissionTitle"
                };
                localization = destination is null
                    ? new(carrierTitleKey, Array.Empty<object>(), "carrierNone")
                    : new(carrierTitleKey, Array.Empty<object>(), "carrierDestination", destination);
                break;

            default:
                alert = null!;
                return false;
        }

        alert = new AlertNotification(
            Guid.NewGuid().ToString("N"),
            alertId,
            title,
            message,
            severity,
            gameEvent.Timestamp) { Localization = localization };
        return true;
    }

    private string ResolveOrganicBodyName(System.Text.Json.JsonElement data)
    {
        if (GetJournalText(data, "BodyName") is string bn)
            return bn;
        if (TryGetJournalNumber(data, "Body", out double bodyIdVal))
        {
            int bodyId = (int)bodyIdVal;
            var matched = _fileWatcher.State.ExplorationBodies.FirstOrDefault(b => b.BodyId == bodyId);
            if (matched is not null && !string.IsNullOrWhiteSpace(matched.BodyName))
                return matched.BodyName;
            if (!string.IsNullOrWhiteSpace(_fileWatcher.State.BodyName))
                return _fileWatcher.State.BodyName;
            return $"Body {bodyId}";
        }
        return GetJournalText(data, "Body") ?? "";
    }

    private static string? GetJournalRawText(System.Text.Json.JsonElement data, params string[] propertyNames)
    {
        foreach (string propertyName in propertyNames)
        {
            string? text = JsonElementExtensions.GetStr(data, propertyName);
            if (!string.IsNullOrWhiteSpace(text))
                return text;
        }

        return null;
    }

    private static string? GetJournalText(System.Text.Json.JsonElement data, params string[] propertyNames)
    {
        foreach (string propertyName in propertyNames)
        {
            string? text = JsonElementExtensions.GetStr(data, propertyName);
            if (!string.IsNullOrWhiteSpace(text))
                return text.Replace('_', ' ');
        }

        return null;
    }

    private static double? GetJournalNumeric(System.Text.Json.JsonElement data, params string[] propertyNames) =>
        TryGetJournalNumber(data, propertyNames, out var amount) ? amount : null;

    private static bool TryGetJournalNumber(
        System.Text.Json.JsonElement data,
        string propertyName,
        out double number) =>
        TryGetJournalNumber(data, new[] { propertyName }, out number);

    private static bool TryGetJournalNumber(
        System.Text.Json.JsonElement data,
        string[] propertyNames,
        out double number)
    {
        foreach (string propertyName in propertyNames)
        {
            if (JsonElementExtensions.GetDouble(data, propertyName) is double val)
            {
                number = val;
                return true;
            }
        }

        number = 0;
        return false;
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

    private void EvaluateMissionExpiryConditions(ShipState state)
    {
        bool notifyNewConditions = _initializedMissionConditions;
        var currentConditions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int warningHours = _configService.Current.MissionExpiryWarningHours;
        int criticalHours = _configService.Current.MissionExpiryCriticalHours;

        foreach (var mission in state.ActiveMissions)
        {
            if (!mission.Expiry.HasValue)
                continue;

            var remaining = mission.Expiry.Value - DateTimeOffset.Now;
            bool critical = remaining <= TimeSpan.FromHours(criticalHours);
            bool warning = !critical && remaining <= TimeSpan.FromHours(warningHours);
            string warningKey = $"mission-expiry:{mission.Id}:warning";
            string criticalKey = $"mission-expiry:{mission.Id}:critical";
            currentConditions.Add(warningKey);
            currentConditions.Add(criticalKey);

            string remainingText = remaining <= TimeSpan.Zero
                ? "La fecha límite ha pasado."
                : $"Tiempo restante: {mission.TimeRemaining}.";
            string messageKey = remaining <= TimeSpan.Zero ? "expiryPassed" : "expiryRemaining";
            object[] messageArguments = remaining <= TimeSpan.Zero
                ? Array.Empty<object>()
                : new object[] { new AlertRemainingTime(remaining) };
            SetCondition(
                "mission-expiry",
                warning,
                $"Misión próxima a vencer: {mission.Name}",
                remainingText,
                AlertSeverity.Warning,
                warningKey,
                notifyNewConditions,
                new ActivityAlertLocalization("expiryWarningTitle", new object[] { mission.NameIsFallback ? new LocalizedAlertArgument("mission") : mission.Name }, messageKey, messageArguments));
            SetCondition(
                "mission-expiry",
                critical,
                remaining <= TimeSpan.Zero
                    ? $"Misión vencida: {mission.Name}"
                    : $"Misión en tiempo crítico: {mission.Name}",
                remainingText,
                AlertSeverity.Critical,
                criticalKey,
                notifyNewConditions,
                new ActivityAlertLocalization(remaining <= TimeSpan.Zero ? "expiryExpiredTitle" : "expiryCriticalTitle",
                    new object[] { mission.NameIsFallback ? new LocalizedAlertArgument("mission") : mission.Name }, messageKey, messageArguments));
        }

        foreach (string previousCondition in _missionAlertConditions.Except(currentConditions).ToArray())
            SetCondition("mission-expiry", false, "", "", AlertSeverity.Warning, previousCondition, false);

        _missionAlertConditions.Clear();
        _missionAlertConditions.UnionWith(currentConditions);
        _initializedMissionConditions = true;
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
        AlertLocalization? localization = null)
    {
        AlertNotification? notification = null;
        bool changed = false;

        lock (_alertsLock)
        {
            bool wasActive = _activeAlerts.TryGetValue(conditionKey, out var existing);
            if (!isActive)
            {
                changed = _activeAlerts.Remove(conditionKey);
                _dismissedConditions.Remove(conditionKey);
            }
            else if (_dismissedConditions.Contains(conditionKey))
            {
                return;
            }
            else if (!wasActive || existing!.Severity != severity)
            {
                notification = new AlertNotification(
                    Guid.NewGuid().ToString("N"),
                    alertId,
                    title,
                    message,
                    severity,
                    DateTimeOffset.Now) { Localization = localization };
                _activeAlerts[conditionKey] = notification;
                changed = true;
            }
            else if (existing.Title != title || existing.Message != message)
            {
                _activeAlerts[conditionKey] = existing with { Title = title, Message = message, Localization = localization };
                changed = true;
            }
        }

        if (notification != null && notify)
            Notify(notification);
        else if (changed)
            AlertsChanged?.Invoke();
    }

    private void Notify(AlertNotification alert)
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
                    _activeAlerts[alert.AlertId] = alert;
            }

            if (!useBanner)
                AlertRaised?.Invoke(translated);
        }

        if (preference.SoundEnabled || preference.VoiceEnabled)
            AlertTriggered?.Invoke(translated, preference);

        AlertsChanged?.Invoke();
    }

    private void ClearAllActiveAlerts()
    {
        bool changed;
        lock (_alertsLock)
        {
            changed = _activeAlerts.Count > 0;
            _activeAlerts.Clear();
            _dismissedConditions.Clear();
        }

        if (changed)
            AlertsChanged?.Invoke();
    }

    private static double GetFuelPercent(StateSnapshot state) =>
        Math.Clamp(state.FuelMain / state.FuelMax * 100, 0, 100);

    private static StateSnapshot Capture(ShipState state) => new(
        state.IsGameDetected,
        state.HasStatusTelemetry,
        state.HasLoadoutTelemetry,
        state.HasShieldGenerator,
        state.InMainShip,
        state.Docked,
        state.Landed,
        state.SilentRunning,
        state.CockpitBreached,
        state.HasFuelCapacity,
        state.HasHullTelemetry,
        state.LowFuel,
        state.OverHeating,
        state.ShieldsUp,
        state.BeingInterdicted,
        state.IsInDanger,
        state.HullHealth,
        state.FuelMain,
        state.FuelMax);

    private sealed record StateSnapshot(
        bool IsGameDetected,
        bool HasStatusTelemetry,
        bool HasLoadoutTelemetry,
        bool HasShieldGenerator,
        bool InMainShip,
        bool Docked,
        bool Landed,
        bool SilentRunning,
        bool CockpitBreached,
        bool HasFuelCapacity,
        bool HasHullTelemetry,
        bool LowFuel,
        bool OverHeating,
        bool ShieldsUp,
        bool BeingInterdicted,
        bool IsInDanger,
        double HullHealth,
        double FuelMain,
        double FuelMax);
}
