// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/Alerts/AlertService.TelemetryRules.cs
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
    private void OnStateUpdated(ShipState state)
    {
        try
        {
            RunSynchronizedEvaluation(() => OnStateUpdatedCore(state));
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
            SetCondition(
                "fuel-low",
                current.LowFuel,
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

        EvaluateExobiologyAndOdysseyAlerts(state);
        EvaluateCargoAndFuelTacticalAlerts(state);
        EvaluateShipSystemsAndModulesAlerts(state);
        EvaluateCarrierRouteAndHazardAlerts(state);
    }

    private void EvaluateExobiologyAndOdysseyAlerts(ShipState state)
    {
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

    private void EvaluateCargoAndFuelTacticalAlerts(ShipState state)
    {
        int cargoThreshold = Math.Clamp(_configService.Current.CargoFullThresholdPercent, 50, 100);
        double cargoPct = state.CargoCapacity > 0 ? (state.CargoUsed * 100.0 / state.CargoCapacity) : 0;
        bool cargoFull = state.CargoCapacity > 0 && cargoPct >= cargoThreshold;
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

        if (state.HasFuelCapacity && state.FuelMax > 0)
        {
            if (state.FuelMain < state.FuelMax * 0.94)
                _wasFuelScoopFullActive = false;
            else if (state.ScoopingFuel && state.FuelMain >= state.FuelMax * 0.995 && !_wasFuelScoopFullActive)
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

        bool scoWarning = state.InMainShip && state.SupercruiseOverdriveActive &&
            (state.OverHeating || (state.HasFuelTelemetry && state.HasFuelCapacity && state.FuelMax > 0 && (state.FuelMain / state.FuelMax) <= 0.25));
        if (scoWarning && !_wasScoWarningActive)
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
        _wasScoWarningActive = scoWarning;
    }

    private void EvaluateShipSystemsAndModulesAlerts(ShipState state)
    {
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

        int fsdThreshold = Math.Clamp(_configService.Current.FsdHealthThresholdPercent, 20, 95);
        bool fsdWear = state.FsdHealthPercent is double fsdCheck && fsdCheck < fsdThreshold;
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
            }
            else
            {
                _warnedDamagedModuleLevel.Remove(module.Slot);
            }
        }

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

        // Fleet Carrier jump countdown (5 min and 1 min warnings) + auto-clear on completion/cancel
        var utcNow = DateTimeOffset.UtcNow;
        if (state.Carrier?.DepartureTime is DateTimeOffset depTime && depTime > utcNow)
        {
            var rem = depTime - utcNow;
            string dest = string.IsNullOrWhiteSpace(state.Carrier.Destination) ? "Destino" : state.Carrier.Destination;
            if (rem > TimeSpan.FromSeconds(10) && rem <= TimeSpan.FromMinutes(1) && _lastCarrierDepartureNotified1m != depTime)
            {
                _lastCarrierDepartureNotified1m = depTime;
                _lastCarrierDepartureNotified5m = depTime;
                // Re-surface the urgent 1-minute countdown even if the commander dismissed the 5-minute banner
                lock (_alertsLock)
                    _dismissedConditions.Remove("carrier-jump-countdown");
                NotifyActivity(
                    "carrier-jump-countdown",
                    "Salto de Portanaves inminente",
                    $"Salto de portanaves hacia {dest} en menos de 1 minuto.",
                    AlertSeverity.Warning,
                    DateTimeOffset.Now,
                    "carrierCountdownTitle",
                    "carrierCountdown",
                    dest,
                    1);
            }
            else if (rem > TimeSpan.FromMinutes(1) && rem <= TimeSpan.FromMinutes(5) && _lastCarrierDepartureNotified5m != depTime)
            {
                _lastCarrierDepartureNotified5m = depTime;
                NotifyActivity(
                    "carrier-jump-countdown",
                    "Cuenta atrás de Portanaves",
                    $"Salto de portanaves hacia {dest} en menos de 5 minutos.",
                    AlertSeverity.Warning,
                    DateTimeOffset.Now,
                    "carrierCountdownTitle",
                    "carrierCountdown",
                    dest,
                    5);
            }
        }
        else
        {
            SetCondition("carrier-jump-countdown", false, "", "", AlertSeverity.Warning);
        }

        // Auto-clear transient hazard banners once the hazard condition subsides (reset tracker to avoid repeated polling clears)
        if (_lastHeatDamageAlertUtc != DateTimeOffset.MinValue &&
            (state.Docked || (!state.OverHeating && (utcNow - _lastHeatDamageAlertUtc).TotalSeconds >= 15)))
        {
            _lastHeatDamageAlertUtc = DateTimeOffset.MinValue;
            SetCondition("heat-damage", false, "", "", AlertSeverity.Critical);
        }
        else if (state.Docked)
        {
            SetCondition("heat-damage", false, "", "", AlertSeverity.Critical);
        }

        if (_lastUnderAttackAlertUtc != DateTimeOffset.MinValue &&
            (state.Docked || state.Supercruise || (!state.IsInDanger && !state.BeingInterdicted && (utcNow - _lastUnderAttackAlertUtc).TotalSeconds >= 20)))
        {
            _lastUnderAttackAlertUtc = DateTimeOffset.MinValue;
            SetCondition("under-attack", false, "", "", AlertSeverity.Warning);
        }
        else if (state.Docked || state.Supercruise)
        {
            SetCondition("under-attack", false, "", "", AlertSeverity.Warning);
        }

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
