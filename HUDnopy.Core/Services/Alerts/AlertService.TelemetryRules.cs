// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Alerts/AlertService.TelemetryRules.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Live telemetry, mission-expiry, Odyssey vitals, carrier, and tactical alert rules.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

public sealed partial class AlertService
{
    private static readonly AlertLocalization FuelUnknownLoc = new("fuelUnknown");
    private static readonly AlertLocalization OverheatingLoc = new("overheating");
    private static readonly AlertLocalization ShieldsDownLoc = new("shieldsDown");
    private static readonly AlertLocalization InterdictionLoc = new("interdiction");
    private static readonly AlertLocalization DangerLoc = new("danger");
    private static readonly AlertLocalization CockpitBreachLoc = new("cockpitBreach");
    private static readonly ActivityAlertLocalization SilentRunningLoc =
        new("silentRunningTitle", Array.Empty<object>(), "silentRunning");
    private static readonly ActivityAlertLocalization SilentRunningAccidentalLoc =
        new("silentRunningAccidentalTitle", Array.Empty<object>(), "silentRunningAccidental");

    private void OnStateUpdated(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        try
        {
            RunSynchronizedEvaluation(state, static (self, s) => self.OnStateUpdatedCore(s));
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

        if (!current.HasStatusTelemetry)
        {
            _inCombatNow = false;
            _lastUnderAttackUtc = DateTimeOffset.MinValue;
            _flightSafetyCopilot.Reset();
            ClearAllActiveAlerts();
            _missionAlertConditions.Clear();
            _initializedMissionConditions = false;
            _lastMissionExpiryEvalUtc = DateTimeOffset.MinValue;
            _lastMissionsRef = null;
            _lastMissionsCount = -1;
            _lastFuelPctRounded = null;
            _lastHullPctRounded = null;
            _lastHighGravRounded = null;
            return;
        }

        var thresholds = CaptureAlertThresholds();
        EvaluateMissionExpiryConditions(state, thresholds);

        bool hasPreviousGameStatus = previous is
        {
            IsGameDetected: true,
            HasStatusTelemetry: true
        };

        int lowThreshold = thresholds.FuelLowPercent;
        int criticalThreshold = thresholds.FuelCriticalPercent;

        if (current.InMainShip && state.HasFuelTelemetry && current.HasFuelCapacity && current.FuelMax > 0)
        {
            double fuelPercent = GetFuelPercent(current);
            double fuelRounded = Math.Round(fuelPercent, 1);
            bool critical = fuelPercent <= criticalThreshold;
            bool low = !critical && fuelPercent <= lowThreshold;
            bool sameFuelReadout = _lastFuelPctRounded == fuelRounded &&
                _lastFuelLowThresholdUsed == lowThreshold &&
                _lastFuelCritThresholdUsed == criticalThreshold;
            if (low)
            {
                if (!sameFuelReadout || !IsConditionPresent("fuel-low"))
                {
                    SetCondition(
                        "fuel-low",
                        true,
                        "Combustible bajo",
                        $"Combustible principal: {current.FuelMain:0.0}/{current.FuelMax:0.0} T ({fuelPercent:0.0}%). Aviso: {lowThreshold}%.",
                        AlertSeverity.Warning,
                        new AlertLocalization("fuelLow", current.FuelMain, current.FuelMax, fuelPercent, lowThreshold));
                }
            }
            else
            {
                ClearConditionIfActive("fuel-low");
            }

            if (critical)
            {
                if (!sameFuelReadout || !IsConditionPresent("fuel-critical"))
                {
                    SetCondition(
                        "fuel-critical",
                        true,
                        "Combustible crítico",
                        $"Combustible principal: {current.FuelMain:0.0}/{current.FuelMax:0.0} T ({fuelPercent:0.0}%). Crítico: {criticalThreshold}%.",
                        AlertSeverity.Critical,
                        new AlertLocalization("fuelCritical", current.FuelMain, current.FuelMax, fuelPercent, criticalThreshold));
                }
            }
            else
            {
                ClearConditionIfActive("fuel-critical");
            }

            if (low || critical)
            {
                _lastFuelPctRounded = fuelRounded;
                _lastFuelLowThresholdUsed = lowThreshold;
                _lastFuelCritThresholdUsed = criticalThreshold;
            }
            else
            {
                _lastFuelPctRounded = null;
            }
        }
        else if (current.InMainShip)
        {
            _lastFuelPctRounded = null;
            if (current.LowFuel)
            {
                SetCondition(
                    "fuel-low",
                    true,
                    "Combustible bajo",
                    "El juego indica combustible bajo; aún no se ha leído la capacidad del depósito para calcular el porcentaje.",
                    AlertSeverity.Warning,
                    FuelUnknownLoc);
            }
            else
            {
                ClearConditionIfActive("fuel-low");
            }
            ClearConditionIfActive("fuel-critical");
        }
        else
        {
            _lastFuelPctRounded = null;
            ClearConditionIfActive("fuel-low");
            ClearConditionIfActive("fuel-critical");
        }

        SetTransitionCondition(
            "overheating",
            hasPreviousGameStatus,
            previous?.OverHeating == true,
            current.OverHeating,
            "Sobrecalentamiento",
            "La temperatura de la nave es demasiado alta.",
            AlertSeverity.Critical,
            OverheatingLoc);
        int hullCriticalThreshold = thresholds.HullCriticalPercent;
        if (current.InMainShip && current.HasHullTelemetry && double.IsFinite(current.HullHealth) && current.HullHealth < hullCriticalThreshold)
        {
            double hullRounded = Math.Round(current.HullHealth, 1);
            if (_lastHullPctRounded != hullRounded || _lastHullThresholdUsed != hullCriticalThreshold || !IsConditionPresent("hull-critical"))
            {
                _lastHullPctRounded = hullRounded;
                _lastHullThresholdUsed = hullCriticalThreshold;
                SetCondition(
                    "hull-critical",
                    true,
                    "Casco crítico",
                    $"Integridad del casco: {current.HullHealth:0.0}% (crítico por debajo del {hullCriticalThreshold}%).",
                    AlertSeverity.Critical,
                    new AlertLocalization("hullCritical", current.HullHealth, hullCriticalThreshold));
            }
        }
        else
        {
            _lastHullPctRounded = null;
            ClearConditionIfActive("hull-critical");
        }
        bool shieldsDownPrev = previous is { } prev &&
            !prev.ShieldsUp &&
            prev.InMainShip &&
            !prev.Docked &&
            !prev.Landed &&
            !prev.SilentRunning &&
            (!prev.HasLoadoutTelemetry || prev.HasShieldGenerator);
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
            ShieldsDownLoc);
        SetTransitionCondition(
            "interdiction",
            hasPreviousGameStatus,
            previous?.BeingInterdicted == true,
            current.BeingInterdicted,
            "Interdicción",
            "La nave está siendo interceptada.",
            AlertSeverity.Warning,
            InterdictionLoc);
        SetTransitionCondition(
            "danger",
            hasPreviousGameStatus,
            previous?.IsInDanger == true,
            current.IsInDanger,
            "Situación de peligro",
            "El estado de la nave indica una situación de peligro.",
            AlertSeverity.Critical,
            DangerLoc);
        if (current.CockpitBreached)
        {
            if (!IsCanopyProtocolBannerActive())
            {
                SetCondition(
                    "cockpit-breach",
                    true,
                    "Cabina comprometida",
                    "La cabina ha perdido integridad. Comprueba el soporte vital.",
                    AlertSeverity.Critical,
                    CockpitBreachLoc);
            }
        }
        else
        {
            if (hasPreviousGameStatus && previous?.CockpitBreached == true)
            {
                lock (_alertsLock)
                    _canopyProtocolBannerActive = false;
            }
            if (!IsCanopyProtocolBannerActive())
                ClearConditionIfActive("cockpit-breach");
        }

        EvaluateTacticalCopilotAlerts(state, thresholds);
    }

    private void EvaluateTacticalCopilotAlerts(ShipState state, AlertThresholdSnapshot thresholds)
    {
        _inCombatNow = state.IsInDanger || state.BeingInterdicted;
        if (!string.Equals(_lastIllicitLegalState, state.LegalState, StringComparison.Ordinal) ||
            !ReferenceEquals(_lastIllicitCargoRef, state.CargoInventory) ||
            !ReferenceEquals(_lastIllicitPassengersRef, state.PassengerManifest))
        {
            _lastIllicitLegalState = state.LegalState;
            _lastIllicitCargoRef = state.CargoInventory;
            _lastIllicitPassengersRef = state.PassengerManifest;

            bool hasIllicit = string.Equals(state.LegalState, "IllegalCargo", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(state.LegalState, "PassengerWanted", StringComparison.OrdinalIgnoreCase);
            bool hasStealth = hasIllicit ||
                              string.Equals(state.LegalState, "Wanted", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(state.LegalState, "Warrant", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(state.LegalState, "Hostile", StringComparison.OrdinalIgnoreCase);
            if (!hasIllicit)
            {
                for (int i = 0; i < state.CargoInventory.Count; i++)
                {
                    if (state.CargoInventory[i].Stolen > 0)
                    {
                        hasIllicit = true;
                        hasStealth = true;
                        break;
                    }
                }
            }
            if (!hasIllicit || !hasStealth)
            {
                for (int i = 0; i < state.PassengerManifest.Count; i++)
                {
                    var p = state.PassengerManifest[i];
                    if (p.Wanted)
                    {
                        hasIllicit = true;
                        hasStealth = true;
                        break;
                    }
                    if (p.IsSecretive)
                        hasStealth = true;
                }
            }
            _hasIllicitCargoOrPassengers = hasIllicit;
            _hasStealthReason = hasStealth;
        }

        if (state.Supercruise || state.Docked || state.Landed || !state.InMainShip)
            _nearStationNormalSpace = false;

        EvaluateExobiologyAndOdysseyAlerts(state);
        EvaluateCargoAndFuelTacticalAlerts(state, thresholds);
        EvaluateShipSystemsAndModulesAlerts(state, thresholds);
        EvaluateCarrierRouteAndHazardAlerts(state);
        EvaluatePipAdvisorAlert(state);
    }

    private void EvaluatePipAdvisorAlert(ShipState state)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool underAttackRecent = (now - _lastUnderAttackUtc).TotalSeconds <= 15.0;
        var advice = PipAdvisorEngine.Evaluate(state, underAttackRecent);
        if (advice is null)
            return;

        double elapsed = (now - _lastPipAdvisorUtc).TotalSeconds;
        bool escalated = advice.Urgency > _lastPipAdviceUrgency && elapsed >= 8.0;
        if (!escalated && string.Equals(_lastPipAdviceCode, advice.AdviceCode, StringComparison.Ordinal) && elapsed < 25.0)
            return;
        if (!escalated && elapsed < 12.0)
            return;

        _lastPipAdvisorUtc = now;
        _lastPipAdviceCode = advice.AdviceCode;
        _lastPipAdviceUrgency = advice.Urgency;
        NotifyActivity(
            "pip-advisor",
            "Asesor de PIPs",
            $"Recomendación PIP ({advice.RecommendedPreset}).",
            advice.Urgency >= 3 ? AlertSeverity.Warning : AlertSeverity.Information,
            now,
            "pipAdvisorTitle",
            advice.MessageKey);
    }

    private void EvaluateExobiologyAndOdysseyAlerts(ShipState state)
    {
        var exoState = state.ExobiologyTracker;
        string exoSpecies = exoState?.Species ?? "";
        if (!string.Equals(exoSpecies, _lastExoSpecies, StringComparison.OrdinalIgnoreCase))
        {
            _lastExoSpecies = exoSpecies;
            _wasExoCanSampleNext = false;
            _exoClearedHysteresis = false;
            _lastExoSamplesCount = exoState?.SamplesCollected ?? 0;
        }
        if (exoState is { SamplesCollected: > 0 and < 3 })
        {
            if (exoState.SamplesCollected != _lastExoSamplesCount)
            {
                _lastExoSamplesCount = exoState.SamplesCollected;
                _exoClearedHysteresis = false;
            }
            if (exoState.CurrentDistanceMeters >= exoState.RequiredDistanceMeters + 15.0)
                _exoClearedHysteresis = true;
        }
        else
        {
            _lastExoSamplesCount = exoState?.SamplesCollected ?? 0;
            _exoClearedHysteresis = false;
        }

        bool exoReady = state.ExobiologyTracker?.CanSampleNext == true;
        if (exoReady && !_wasExoCanSampleNext && state.ExobiologyTracker is { } exo)
        {
            string species = string.IsNullOrWhiteSpace(exo.Species) ? "especie orgánica" : exo.Species;
            NotifyActivity(
                "exobio-sample-ready",
                "Distancia exobiológica alcanzada",
                $"Ya puedes tomar la muestra {exo.SamplesCollected + 1} de 3 de {species}.",
                AlertSeverity.Information,
                DateTimeOffset.Now,
                "exoDistanceTitle",
                "exoDistance",
                species,
                exo.SamplesCollected + 1);
        }
        else if (!exoReady && _exoClearedHysteresis && state.ExobiologyTracker is { SamplesCollected: > 0 and < 3 } exoIn)
        {
            _exoClearedHysteresis = false;
            string species = string.IsNullOrWhiteSpace(exoIn.Species) ? "especie orgánica" : exoIn.Species;
            NotifyActivity(
                "exobio-radius-reentry",
                "Dentro de radio exobiológico",
                $"Has vuelto a entrar en el radio de una muestra previa de {species} ({exoIn.RequiredDistanceMeters} m).",
                AlertSeverity.Warning,
                DateTimeOffset.Now,
                "exoReentryTitle",
                "exoReentry",
                species,
                exoIn.RequiredDistanceMeters);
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
            NotifyActivity(
                "odyssey-vitals",
                "Alerta vital a pie",
                $"Peligro vital en traje Odyssey ({reasonSummary}).",
                AlertSeverity.Critical,
                DateTimeOffset.Now,
                "odysseyVitalsTitle",
                "odysseyVitals",
                reasonSummary);
        }
        _wasOdysseyO2Danger = o2Danger;
        _wasOdysseyHpDanger = hpDanger;
        _wasOdysseyTempDanger = tempDanger;

        // Odyssey On-Foot preventive temperature warning (Cold / Hot before VeryCold / VeryHot)
        bool odysseyTempWarn = state.OnFoot && (state.Cold || state.Hot) && !state.VeryCold && !state.VeryHot;
        if (odysseyTempWarn && !_wasOdysseyTempWarnActive)
        {
            string tempLabel = state.Hot ? "HOT" : "COLD";
            NotifyActivity(
                "odyssey-temp-warn",
                "Temperatura del traje Odyssey",
                $"Aviso térmico preventivo en traje ({tempLabel}).",
                AlertSeverity.Warning,
                DateTimeOffset.Now,
                "odysseyTempWarnTitle",
                "odysseyTempWarn",
                tempLabel);
        }
        _wasOdysseyTempWarnActive = odysseyTempWarn;

        // Odyssey On-Foot suit shields collapsed
        if (state.OnFoot)
        {
            if (state.ShieldsUp)
                _wasOdysseySuitShieldsUp = true;
            else if (_wasOdysseySuitShieldsUp)
            {
                _wasOdysseySuitShieldsUp = false;
                NotifyActivity(
                    "odyssey-combat-alert",
                    "Escudo del traje caído",
                    "El escudo del traje Odyssey se ha desactivado.",
                    AlertSeverity.Critical,
                    DateTimeOffset.Now,
                    "odysseyCombatTitle",
                    "odysseyCombat",
                    "Suit shields down");
            }
        }
        else
        {
            _wasOdysseySuitShieldsUp = false;
        }
    }

    private void EvaluateCargoAndFuelTacticalAlerts(ShipState state, AlertThresholdSnapshot thresholds)
    {
        int cargoThreshold = thresholds.CargoFullPercent;
        bool inMainShipCargo = state.InMainShip && !string.Equals(state.CargoVessel, "SRV", StringComparison.OrdinalIgnoreCase);
        double cargoPct = inMainShipCargo && state.CargoCapacity > 0 ? (state.CargoUsed * 100.0 / state.CargoCapacity) : 0;
        bool cargoFull = inMainShipCargo && state.CargoCapacity > 0 && cargoPct >= cargoThreshold;
        if (cargoFull && !_wasCargoFullActive)
        {
            NotifyActivity(
                "cargo-full",
                "Bodega de carga llena",
                $"Bodega al {cargoPct:0}% ({state.CargoUsed}/{state.CargoCapacity} t).",
                AlertSeverity.Warning,
                DateTimeOffset.Now,
                "cargoFullTitle",
                "cargoFull",
                Math.Round(cargoPct),
                state.CargoUsed,
                state.CargoCapacity);
        }
        _wasCargoFullActive = cargoFull;

        if (state.InMainShip && state.ScoopingFuel)
        {
            _wasScoopingFuel = true;
            _lastScoopingFuelUtc = DateTimeOffset.UtcNow;
        }
        else if (!state.InMainShip || (DateTimeOffset.UtcNow - _lastScoopingFuelUtc).TotalSeconds > 2.5)
        {
            _wasScoopingFuel = false;
        }

        if (state.HasFuelCapacity && state.FuelMax > 0)
        {
            if (state.FuelMain < state.FuelMax * 0.94)
            {
                _wasFuelScoopFullActive = false;
            }
            else if (state.InMainShip && state.HasFuelTelemetry && (state.ScoopingFuel || _wasScoopingFuel) &&
                     state.FuelMain >= state.FuelMax * 0.995 && !_wasFuelScoopFullActive)
            {
                _wasFuelScoopFullActive = true;
                NotifyActivity(
                    "fuel-scoop-full",
                    "Depósito de combustible lleno",
                    "Reposte completado al 100%.",
                    AlertSeverity.Information,
                    DateTimeOffset.Now,
                    "fuelScoopFullTitle",
                    "fuelScoopFull");
            }
        }

        bool needsLimpets = state.InMainShip &&
            !string.Equals(state.CargoVessel, "SRV", StringComparison.OrdinalIgnoreCase) &&
            state.HasLimpetController &&
            state.LimpetCount == 0 &&
            (state.Docked || state.Landed);
        if (needsLimpets && !_wasLimpetsReminderActive)
        {
            NotifyActivity(
                "limpets-reminder",
                "Recordatorio de drones",
                "Tienes controlador de drones instalado pero 0 drones en bodega.",
                AlertSeverity.Warning,
                DateTimeOffset.Now,
                "limpetsReminderTitle",
                "limpetsReminder");
        }
        _wasLimpetsReminderActive = needsLimpets;

        bool routeFuelWarning = state.InMainShip && state.HasFuelTelemetry && state.HasFuelCapacity && state.FuelMax > 0 &&
            (state.FuelMain / state.FuelMax) <= 0.35 &&
            (state.RouteHasNoFuelStar || state.JumpsToNextFuelStar > 1);
        if (routeFuelWarning && !_wasRouteFuelWarningActive)
        {
            NotifyActivity(
                "route-fuel",
                "Autonomía de ruta",
                "Combustible bajo y el siguiente salto en ruta no es una estrella repostable.",
                AlertSeverity.Warning,
                DateTimeOffset.Now,
                "routeFuelTitle",
                "routeFuelWarning");
        }
        _wasRouteFuelWarningActive = routeFuelWarning;

        var nowUtc = DateTimeOffset.UtcNow;
        var (scoSnap, srvSnap) = _flightSafetyCopilot.Evaluate(state, nowUtc);
        bool scoLegacyWarning = state.InMainShip && state.SupercruiseOverdriveActive &&
            (state.OverHeating || (state.HasFuelTelemetry && state.HasFuelCapacity && state.FuelMax > 0 && (state.FuelMain / state.FuelMax) <= 0.25));
        if (scoSnap.Active && scoSnap.ReserveWarningActive)
        {
            if ((nowUtc - _lastScoReserveWarnUtc).TotalSeconds >= 15)
            {
                _lastScoReserveWarnUtc = nowUtc;
                string secLabel = scoSnap.SecondsToJumpReserve.HasValue
                    ? Math.Max(0, Math.Round(scoSnap.SecondsToJumpReserve.Value)).ToString("0", System.Globalization.CultureInfo.InvariantCulture)
                    : "0";
                string rateLabel = scoSnap.BurnRateTonsPerSec.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
                NotifyActivity(
                    "sco-warning",
                    "SCO jump reserve warning",
                    $"Disengage SCO: ~{secLabel} s to jump reserve ({rateLabel} T/s).",
                    AlertSeverity.Critical,
                    DateTimeOffset.Now,
                    "scoReserveWarningTitle",
                    "scoReserveWarning",
                    secLabel,
                    rateLabel);
            }
        }
        else if (scoLegacyWarning && !_wasScoWarningActive)
        {
            NotifyActivity(
                "sco-warning",
                "Sobrecarga SCO crítica",
                "Desactiva el SCO: consumo elevado de combustible o sobrecalentamiento.",
                AlertSeverity.Warning,
                DateTimeOffset.Now,
                "scoWarningTitle",
                "scoWarning");
        }
        // Apply hysteresis when clearing so 0.01 T fuel rounding jitter near 15 s cannot re-trigger Critical TTS spam.
        if (scoLegacyWarning || scoSnap.ReserveWarningActive)
            _wasScoWarningActive = true;
        else if (!scoSnap.Active || !scoSnap.SecondsToJumpReserve.HasValue || scoSnap.SecondsToJumpReserve.Value >= 18.0)
            _wasScoWarningActive = false;

        EvaluateSrvCopilotAlerts(srvSnap);
        EvaluateBulkSalesTaxAlert(state);
        EvaluateShipIntegrityAlert(state);
    }

    private void EvaluateSrvCopilotAlerts(SrvCopilotSnapshot srv)
    {
        if (!srv.Active)
        {
            _srvDistStage = 0;
            _wasSrvLowFuelActive = false;
            _srvCargoReminderArmed = false;
            _lastSrvCargoTons = 0;
            return;
        }

        if (srv.ShipDismissedInOrbit || !srv.DistanceToShipMeters.HasValue)
        {
            _srvDistStage = 0;
        }
        else
        {
            double dist = srv.DistanceToShipMeters.Value;
            if (dist >= FlightSafetyCopilotService.SrvCriticalDistanceMeters)
            {
                if (_srvDistStage < 2)
                {
                    _srvDistStage = 2;
                    string distText = $"{dist:0} m";
                    NotifyActivity(
                        "srv-copilot",
                        "SRV ship auto-dismiss imminent",
                        $"Ship auto-dismisses at 2000 m ({distText} away).",
                        AlertSeverity.Critical,
                        DateTimeOffset.Now,
                        "srvDistanceCritTitle",
                        "srvDistanceCrit",
                        distText);
                }
            }
            else if (dist >= FlightSafetyCopilotService.SrvWarningDistanceMeters)
            {
                if (_srvDistStage < 1)
                {
                    _srvDistStage = 1;
                    string distText = $"{dist:0} m";
                    NotifyActivity(
                        "srv-copilot",
                        "SRV nearing auto-dismiss range",
                        $"Approaching 2 km ship departure limit ({distText} away).",
                        AlertSeverity.Warning,
                        DateTimeOffset.Now,
                        "srvDistanceWarnTitle",
                        "srvDistanceWarn",
                        distText);
                }
            }
            else if (dist < 1500.0)
            {
                _srvDistStage = 0;
            }

            if (dist > 120.0 || srv.SrvCargoTons > _lastSrvCargoTons)
                _srvCargoReminderArmed = true;

            if (srv.CargoTransferReminder && _srvCargoReminderArmed)
            {
                _srvCargoReminderArmed = false;
                NotifyActivity(
                    "srv-copilot",
                    "Transfer SRV cargo",
                    $"Transfer {srv.SrvCargoTons} T of SRV cargo before boarding.",
                    AlertSeverity.Information,
                    DateTimeOffset.Now,
                    "srvCargoReminderTitle",
                    "srvCargoReminder",
                    srv.SrvCargoTons.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        _lastSrvCargoTons = srv.SrvCargoTons;

        if (srv.LowFuelWarning)
        {
            if (!_wasSrvLowFuelActive)
            {
                _wasSrvLowFuelActive = true;
                string pctText = srv.SrvFuelPercent >= 0
                    ? $"{srv.SrvFuelPercent:0}%"
                    : "LOW";
                NotifyActivity(
                    "srv-copilot",
                    "SRV fuel low",
                    $"SRV fuel low ({pctText}). Synthesize fuel or return to ship.",
                    AlertSeverity.Warning,
                    DateTimeOffset.Now,
                    "srvLowFuelTitle",
                    "srvLowFuel",
                    pctText);
            }
        }
        else if (srv.SrvFuelPercent > 35.0 || srv.SrvFuelPercent < 0)
        {
            _wasSrvLowFuelActive = false;
        }
    }

    private void EvaluateShipIntegrityAlert(ShipState state)
    {
        var integrity = ShipIntegrity;
        if (integrity is null)
            return;

        var snap = integrity.Current;
        if (!state.Docked || !snap.DockedReminderActive)
        {
            _lastShipIntegrityAlertKey = "";
            return;
        }

        string key = $"{snap.ShipKey}|{state.StationName}|{(int)Math.Floor(snap.EstimatedIntegrityPercent)}";
        if (string.Equals(key, _lastShipIntegrityAlertKey, StringComparison.Ordinal))
            return;

        _lastShipIntegrityAlertKey = key;
        NotifyActivity(
            "ship-integrity-wear",
            $"Ship Integrity Wear ({snap.EstimatedIntegrityPercent:0}%)",
            $"{snap.ShipLabel}: integrity ~{snap.EstimatedIntegrityPercent:0}% (hull resistance {snap.EffectiveHullResistancePercent:0}%). Repair in Advanced Maintenance.",
            AlertSeverity.Warning,
            DateTimeOffset.Now,
            "shipIntegrityWearTitle",
            "shipIntegrityWearBody",
            snap.ShipLabel,
            snap.EstimatedIntegrityPercent.ToString("0", System.Globalization.CultureInfo.InvariantCulture),
            snap.EffectiveHullResistancePercent.ToString("0", System.Globalization.CultureInfo.InvariantCulture));
    }

    private void EvaluateBulkSalesTaxAlert(ShipState state)
    {
        if (!state.Docked)
        {
            _lastBulkTaxDocked = false;
            _lastBulkTaxStation = "";
            _lastBulkTaxMarketRef = null;
            _lastBulkTaxCargoRef = null;
            _lastBulkTaxSignature = "";
            return;
        }

        if (_lastBulkTaxDocked &&
            ReferenceEquals(_lastBulkTaxMarketRef, state.Market) &&
            ReferenceEquals(_lastBulkTaxCargoRef, state.CargoInventory) &&
            string.Equals(_lastBulkTaxStation, state.StationName, StringComparison.Ordinal))
        {
            return;
        }

        _lastBulkTaxDocked = true;
        _lastBulkTaxStation = state.StationName;
        _lastBulkTaxMarketRef = state.Market;
        _lastBulkTaxCargoRef = state.CargoInventory;

        var snap = BulkSalesTaxEvaluator.Evaluate(state);
        if (!snap.HasWarnings || snap.Items.Count == 0)
        {
            _lastBulkTaxSignature = "";
            return;
        }

        var top = snap.Items[0];
        string sig = $"{snap.StationName}|{snap.AffectedCount}|{top.CommodityKey}|{top.Severity}";
        if (string.Equals(sig, _lastBulkTaxSignature, StringComparison.Ordinal))
            return;

        _lastBulkTaxSignature = sig;
        NotifyActivity(
            "bulk-sales-tax",
            $"Bulk Sales Tax Warning ({snap.StationName})",
            $"{top.DisplayName}: {top.CargoCount}t vs {top.StationDemand:N0} demand ({top.DemandPercentDisplay}). Target >= {top.RecommendedMinDemand:N0}t demand.",
            snap.HasCritical ? AlertSeverity.Warning : AlertSeverity.Information,
            DateTimeOffset.Now,
            "bulkSalesTaxTitle",
            "bulkSalesTaxBody",
            top.DisplayName,
            top.DemandPercentDisplay,
            top.StationDemand.ToString(System.Globalization.CultureInfo.InvariantCulture),
            top.RecommendedMinDemand.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private void EvaluateShipSystemsAndModulesAlerts(ShipState state, AlertThresholdSnapshot thresholds)
    {
        double highGravLimit = thresholds.HighGravityG;
        bool highGravity = state.InMainShip && !state.Docked && !state.Landed && !state.InSRV && !state.OnFoot &&
            state.ApproachBodyGravityG is double gVal && double.IsFinite(gVal) && gVal >= highGravLimit &&
            (state.GlideMode || !string.IsNullOrWhiteSpace(state.ApproachBodyName));
        if (highGravity && state.ApproachBodyGravityG is double gravG)
        {
            double gravRounded = Math.Round(gravG, 1);
            if (_lastHighGravRounded != gravRounded || !IsConditionPresent("high-gravity"))
            {
                _lastHighGravRounded = gravRounded;
                SetCondition(
                    "high-gravity",
                    true,
                    "Aproximación de alta gravedad",
                    $"Cuerpo con gravedad elevada ({gravG:0.0} G). Controla la velocidad de descenso.",
                    AlertSeverity.Warning,
                    "high-gravity",
                    !_wasHighGravityActive,
                    new ActivityAlertLocalization("highGravityTitle", Array.Empty<object>(), "highGravity", gravRounded));
            }
        }
        else
        {
            _lastHighGravRounded = null;
            ClearConditionIfActive("high-gravity");
        }
        _wasHighGravityActive = highGravity;

        int fsdThreshold = thresholds.FsdHealthPercent;
        bool fsdWear = state.FsdHealthPercent is double fsdCheck && double.IsFinite(fsdCheck) && fsdCheck < fsdThreshold;
        if (fsdWear && !_wasFsdWearActive && state.FsdHealthPercent is double fsd)
        {
            NotifyActivity(
                "fsd-health-low",
                "Desgaste del motor FSD",
                $"Integridad del FSD al {fsd:0}% (< {fsdThreshold}%). Repara con UMA para evitar fallos de salto.",
                AlertSeverity.Warning,
                DateTimeOffset.Now,
                "fsdWearTitle",
                "fsdWear",
                Math.Round(fsd));
        }
        _wasFsdWearActive = fsdWear;

        if (!ReferenceEquals(_lastEvaluatedShipModulesRef, state.ShipModules))
        {
            _lastEvaluatedShipModulesRef = state.ShipModules;
            foreach (var module in state.ShipModules)
            {
                if (!module.IsVital ||
                    module.Slot.Equals("FrameShiftDrive", StringComparison.OrdinalIgnoreCase) ||
                    !double.IsFinite(module.HealthPercent))
                    continue;
                int level = module.HealthPercent < 50 ? 2 : (module.HealthPercent < 80 ? 1 : 0);
                if (level > 0)
                {
                    _warnedDamagedModuleLevel.TryGetValue(module.Slot, out int prevLevel);
                    if (level > prevLevel)
                    {
                        _warnedDamagedModuleLevel[module.Slot] = level;
                        bool critical = level >= 2;
                        NotifyActivity(
                            "module-damage",
                            "Módulo crítico dañado",
                            $"{module.DisplayName} al {module.HealthPercent:0}%.",
                            critical ? AlertSeverity.Critical : AlertSeverity.Warning,
                            DateTimeOffset.Now,
                            "moduleDamageTitle",
                            "moduleDamage",
                            module.DisplayName,
                            Math.Round(module.HealthPercent));
                    }
                    else if (level < prevLevel)
                    {
                        _warnedDamagedModuleLevel[module.Slot] = level;
                    }
                }
                else
                {
                    _warnedDamagedModuleLevel.Remove(module.Slot);
                }
            }
        }

        bool silentRunning = state.SilentRunning && state.InMainShip && !state.Docked && !state.Landed;
        bool stationApproach = _nearStationNormalSpace ||
                               !string.IsNullOrWhiteSpace(state.StationName) ||
                               state.AssignedLandingPad is not null ||
                               !string.IsNullOrWhiteSpace(state.AssignedLandingStation);
        bool accidentalSilentRunning = silentRunning &&
            !_inCombatNow &&
            !_hasStealthReason &&
            !state.HardpointsDeployed &&
            !state.Supercruise &&
            !stationApproach;
        if (silentRunning)
        {
            bool upgradedToAccidental = accidentalSilentRunning && !_wasSilentRunningAccidental;
            SetCondition(
                "silent-running",
                true,
                accidentalSilentRunning ? "Accidental Silent Running!" : "Navegación silenciosa activa",
                accidentalSilentRunning
                    ? "Silent Running engaged outside combat/station — shields offline and rapid heat build-up."
                    : "Escudos desactivados y acumulación rápida de calor.",
                accidentalSilentRunning ? AlertSeverity.Critical : AlertSeverity.Warning,
                "silent-running",
                !_wasSilentRunningActive || upgradedToAccidental,
                accidentalSilentRunning ? SilentRunningAccidentalLoc : SilentRunningLoc,
                forceRenotify: upgradedToAccidental);
        }
        else
        {
            ClearConditionIfActive("silent-running");
        }
        _wasSilentRunningActive = silentRunning;
        _wasSilentRunningAccidental = accidentalSilentRunning;

        bool faOff = state.FlightAssistOff && state.InMainShip && !state.Docked && !state.Landed && !state.Supercruise;
        if (faOff && !_wasFlightAssistOffActive)
        {
            NotifyActivity(
                "flight-assist-off",
                "Asistente de vuelo desactivado",
                "FA-Off activado en la nave principal.",
                AlertSeverity.Information,
                DateTimeOffset.Now,
                "flightAssistOffTitle",
                "flightAssistOff");
        }
        _wasFlightAssistOffActive = faOff;

        if (state.InMainShip && !state.Docked && !state.Landed)
        {
            if (!state.ShieldsUp)
                _wasShieldsDownInMainShip = true;
            else if (_wasShieldsDownInMainShip)
            {
                _wasShieldsDownInMainShip = false;
                NotifyActivity(
                    "shields-restored",
                    "Escudos restaurados",
                    "Los escudos de la nave vuelven a estar operativos.",
                    AlertSeverity.Information,
                    DateTimeOffset.Now,
                    "shieldsRestoredTitle",
                    "shieldsRestored");
            }
        }
        else
        {
            _wasShieldsDownInMainShip = false;
        }

        bool combatGear = state.InMainShip && !state.Docked && !state.Landed && state.HardpointsDeployed &&
            (state.LandingGearDown || state.CargoScoopDeployed);
        if (combatGear && !_wasCombatGearActive)
        {
            string gear = state.LandingGearDown && state.CargoScoopDeployed
                ? "Landing Gear + Cargo Scoop"
                : (state.LandingGearDown ? "Landing Gear" : "Cargo Scoop");
            NotifyActivity(
                "combat-gear-reminder",
                "Tren o colector desplegado en combate",
                $"Armas desplegadas con {gear} activo.",
                AlertSeverity.Warning,
                DateTimeOffset.Now,
                "combatGearReminderTitle",
                "combatGearReminder",
                gear);
        }
        _wasCombatGearActive = combatGear;

        bool scaActive = state.SupercruiseAssistActive;
        if (_wasSupercruiseAssistActive && !scaActive)
        {
            NotifyActivity(
                "supercruise-assist-off",
                "Asistente de supercrucero desconectado",
                "Supercruise Assist desactivado.",
                AlertSeverity.Information,
                DateTimeOffset.Now,
                "supercruiseAssistOffTitle",
                "supercruiseAssistOff");
        }
        _wasSupercruiseAssistActive = scaActive;
    }

    private void EvaluateCarrierRouteAndHazardAlerts(ShipState state)
    {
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
            ClearConditionIfActive("carrier-tritium-low");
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

        // Fleet Carrier jump countdown (5 min and 1 min warnings) + auto-clear on completion/cancel
        var utcNow = DateTimeOffset.UtcNow;
        if (!_fileWatcher.IsReplayMode && state.Carrier?.DepartureTime is DateTimeOffset depTime && depTime > utcNow)
        {
            var rem = depTime - utcNow;
            string dest = string.IsNullOrWhiteSpace(state.Carrier.Destination) ? "Destino" : state.Carrier.Destination;
            if (rem > TimeSpan.FromSeconds(10) && rem <= TimeSpan.FromMinutes(1) && _lastCarrierDepartureNotified1m != depTime)
            {
                _lastCarrierDepartureNotified1m = depTime;
                _lastCarrierDepartureNotified5m = depTime;
                // Re-surface the urgent 1-minute countdown even if the commander dismissed the 5-minute banner
                lock (_alertsLock)
                {
                    if (_dismissedConditions.Remove("carrier-jump-countdown"))
                        Volatile.Write(ref _activeOrDismissedCount, _activeAlerts.Count + _dismissedConditions.Count);
                }
                SetCondition(
                    "carrier-jump-countdown",
                    true,
                    "Salto de Portanaves inminente",
                    $"Salto de portanaves hacia {dest} en menos de 1 minuto.",
                    AlertSeverity.Warning,
                    "carrier-jump-countdown",
                    notify: true,
                    new ActivityAlertLocalization("carrierCountdownTitle", Array.Empty<object>(), "carrierCountdown", dest, 1),
                    forceRenotify: true);
            }
            else if (rem > TimeSpan.FromMinutes(1) && rem <= TimeSpan.FromMinutes(5) && _lastCarrierDepartureNotified5m != depTime)
            {
                _lastCarrierDepartureNotified5m = depTime;
                SetCondition(
                    "carrier-jump-countdown",
                    true,
                    "Cuenta atrás de Portanaves",
                    $"Salto de portanaves hacia {dest} en menos de 5 minutos.",
                    AlertSeverity.Warning,
                    "carrier-jump-countdown",
                    notify: true,
                    new ActivityAlertLocalization("carrierCountdownTitle", Array.Empty<object>(), "carrierCountdown", dest, 5),
                    forceRenotify: true);
            }
        }
        else
        {
            ClearConditionIfActive("carrier-jump-countdown");
        }

        // Auto-clear transient hazard banners once the hazard condition subsides (reset tracker to avoid repeated polling clears)
        if (_lastHeatDamageAlertUtc != DateTimeOffset.MinValue &&
            (state.Docked || (!state.OverHeating && (utcNow - _lastHeatDamageAlertUtc).TotalSeconds >= 15)))
        {
            _lastHeatDamageAlertUtc = DateTimeOffset.MinValue;
            _lastHeatDamageNotificationUtc = DateTimeOffset.MinValue;
            ClearConditionIfActive("heat-damage");
        }
        else if (state.Docked)
        {
            ClearConditionIfActive("heat-damage");
        }

        if (_lastUnderAttackUtc != DateTimeOffset.MinValue &&
            (state.Docked || state.Supercruise || (!state.IsInDanger && !state.BeingInterdicted && (utcNow - _lastUnderAttackUtc).TotalSeconds >= 20)))
        {
            _lastUnderAttackUtc = DateTimeOffset.MinValue;
            _lastUnderAttackAlertUtc = DateTimeOffset.MinValue;
            ClearConditionIfActive("under-attack");
        }
        else if (state.Docked || state.Supercruise)
        {
            ClearConditionIfActive("under-attack");
        }

        // Check completed ship/module transfers (snapshot matured items before invoking Notify outside _evalLock)
        if (_pendingTransfers.Count > 0)
        {
            List<(string ItemName, string StationName, DateTimeOffset ArrivalUtc)>? completedTransfers = null;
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
            if (completedTransfers is not null)
            {
                foreach (var tr in completedTransfers)
                {
                    NotifyActivity(
                        "transfer-complete",
                        "Transferencia completada",
                        $"{tr.ItemName} ha llegado a {tr.StationName}.",
                        AlertSeverity.Information,
                        DateTimeOffset.Now,
                        "transferCompleteTitle",
                        "transferComplete",
                        tr.ItemName,
                        tr.StationName);
                }
            }
        }
    }

    private void EvaluateMissionExpiryConditions(ShipState state, AlertThresholdSnapshot thresholds)
    {
        if (_fileWatcher.IsReplayMode)
            return;

        var missions = state.ActiveMissions;
        var utcNow = DateTimeOffset.UtcNow;
        if (_initializedMissionConditions &&
            ReferenceEquals(_lastMissionsRef, missions) &&
            _lastMissionsCount == missions.Count &&
            (utcNow - _lastMissionExpiryEvalUtc).TotalSeconds < 1.0)
        {
            return;
        }

        _lastMissionExpiryEvalUtc = utcNow;
        _lastMissionsRef = missions;
        _lastMissionsCount = missions.Count;

        if (missions.Count == 0 && _missionAlertConditions.Count == 0)
        {
            _initializedMissionConditions = true;
            return;
        }

        bool notifyNewConditions = _initializedMissionConditions;
        _scratchMissionConditions.Clear();
        int warningHours = thresholds.MissionExpiryWarningHours;
        int criticalHours = thresholds.MissionExpiryCriticalHours;
        var nowLocal = DateTimeOffset.Now;

        foreach (var mission in missions)
        {
            if (!mission.Expiry.HasValue)
                continue;

            var remaining = mission.Expiry.Value - nowLocal;
            bool critical = remaining <= TimeSpan.FromHours(criticalHours);
            bool warning = !critical && remaining <= TimeSpan.FromHours(warningHours);

            if (!warning && !critical)
                continue;

            string warningKey = $"mission-expiry:{mission.Id}:warning";
            string criticalKey = $"mission-expiry:{mission.Id}:critical";
            _scratchMissionConditions.Add(warning ? warningKey : criticalKey);

            string remainingText = remaining <= TimeSpan.Zero
                ? "La fecha límite ha pasado."
                : $"Tiempo restante: {FormatMissionRemainingText(remaining)}.";
            string messageKey = remaining <= TimeSpan.Zero ? "expiryPassed" : "expiryRemaining";
            object[] messageArguments = remaining <= TimeSpan.Zero
                ? Array.Empty<object>()
                : new object[] { new AlertRemainingTime(remaining) };
            object nameArg = mission.NameIsFallback ? new LocalizedAlertArgument("mission") : mission.Name;

            if (warning)
            {
                ClearConditionIfActive(criticalKey);
                SetCondition(
                    "mission-expiry",
                    true,
                    $"Misión próxima a vencer: {mission.Name}",
                    remainingText,
                    AlertSeverity.Warning,
                    warningKey,
                    notifyNewConditions,
                    new ActivityAlertLocalization("expiryWarningTitle", new object[] { nameArg }, messageKey, messageArguments));
            }
            else
            {
                ClearConditionIfActive(warningKey);
                SetCondition(
                    "mission-expiry",
                    true,
                    remaining <= TimeSpan.Zero
                        ? $"Misión vencida: {mission.Name}"
                        : $"Misión en tiempo crítico: {mission.Name}",
                    remainingText,
                    AlertSeverity.Critical,
                    criticalKey,
                    notifyNewConditions,
                    new ActivityAlertLocalization(remaining <= TimeSpan.Zero ? "expiryExpiredTitle" : "expiryCriticalTitle",
                        new object[] { nameArg }, messageKey, messageArguments));
            }
        }

        if (_missionAlertConditions.Count > 0)
        {
            _scratchRemovedConditions.Clear();
            foreach (string prev in _missionAlertConditions)
            {
                if (!_scratchMissionConditions.Contains(prev))
                    _scratchRemovedConditions.Add(prev);
            }
            foreach (string previousCondition in _scratchRemovedConditions)
                ClearConditionIfActive(previousCondition);
        }

        _missionAlertConditions.Clear();
        _missionAlertConditions.UnionWith(_scratchMissionConditions);
        _initializedMissionConditions = true;
    }

    private bool IsConditionPresent(string conditionKey)
    {
        lock (_alertsLock)
            return _activeAlerts.ContainsKey(conditionKey);
    }

    private static string FormatMissionRemainingText(TimeSpan remaining)
    {
        if (remaining >= TimeSpan.FromDays(1))
            return $"{(int)remaining.TotalDays}d {remaining.Hours}h";
        if (remaining >= TimeSpan.FromHours(1))
            return $"{(int)remaining.TotalHours}h {remaining.Minutes:D2}m";
        return $"{Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes))}m";
    }

    private static double GetFuelPercent(StateSnapshot state)
    {
        if (!double.IsFinite(state.FuelMain) || !double.IsFinite(state.FuelMax) || state.FuelMax <= 0)
            return 0;
        return Math.Clamp(state.FuelMain / state.FuelMax * 100, 0, 100);
    }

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

    private AlertThresholdSnapshot CaptureAlertThresholds()
    {
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            int fuelLow = Math.Clamp(cfg.FuelLowThresholdPercent, 2, 100);
            int fuelCrit = Math.Clamp(cfg.FuelCriticalThresholdPercent, 1, fuelLow - 1);
            int hullCrit = Math.Clamp(cfg.HullCriticalThresholdPercent, 1, 99);
            int cargoFull = Math.Clamp(cfg.CargoFullThresholdPercent, 50, 100);
            double highGrav = double.IsFinite(cfg.HighGravityThresholdG)
                ? Math.Clamp(cfg.HighGravityThresholdG, 0.5, 5.0)
                : 1.5;
            int fsdHealth = Math.Clamp(cfg.FsdHealthThresholdPercent, 20, 95);
            int missionWarn = Math.Clamp(cfg.MissionExpiryWarningHours, 2, 720);
            int missionCrit = Math.Clamp(cfg.MissionExpiryCriticalHours, 1, missionWarn - 1);
            return new AlertThresholdSnapshot(fuelLow, fuelCrit, hullCrit, cargoFull, highGrav, fsdHealth, missionWarn, missionCrit);
        }
    }

    private readonly record struct AlertThresholdSnapshot(
        int FuelLowPercent,
        int FuelCriticalPercent,
        int HullCriticalPercent,
        int CargoFullPercent,
        double HighGravityG,
        int FsdHealthPercent,
        int MissionExpiryWarningHours,
        int MissionExpiryCriticalHours);

    private readonly record struct StateSnapshot(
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
