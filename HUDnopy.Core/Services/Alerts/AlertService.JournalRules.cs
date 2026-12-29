// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Alerts/AlertService.JournalRules.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Journal event dispatch and stateful combat, scanning, mining, and mission alert evaluators.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

public sealed partial class AlertService
{
    private static readonly string[] PromotionRankKeys =
        ["Combat", "Trade", "Explore", "Exobiologist", "Soldier", "Mercenary", "CQC", "Federation", "Empire"];

    private void OnJournalEvent(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        try
        {
            RunSynchronizedEvaluation(gameEvent, static (self, ev) => self.OnJournalEventCore(ev));
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("AlertService", $"Unhandled error evaluating journal alert '{gameEvent.EventType}': {ex.Message}");
        }
    }

    private void OnJournalEventCore(GameJournalEvent gameEvent)
    {
        if (gameEvent.Data.ValueKind != JsonValueKind.Object)
            return;

        if (gameEvent.IsHistorical && !gameEvent.IsReplay)
        {
            // Keep Powerplay pledge tracking in sync during startup history replay without emitting toast/speech alerts.
            if (gameEvent.EventType is "Powerplay" or "PowerplayJoin")
                _pledgedPower = GetJournalRawText(gameEvent.Data, "Power") ?? _pledgedPower;
            else if (gameEvent.EventType == "PowerplayDefect")
                _pledgedPower = GetJournalRawText(gameEvent.Data, "ToPower") ?? _pledgedPower;
            else if (gameEvent.EventType == "PowerplayLeave")
                _pledgedPower = "";
            return;
        }

        DateTimeOffset nowUtc = gameEvent.IsReplay ? gameEvent.Timestamp.ToUniversalTime() : DateTimeOffset.UtcNow;

        if (gameEvent.EventType == "LoadGame")
        {
            ClearAllActiveAlerts();
            _missionAlertConditions.Clear();
            _initializedMissionConditions = false;
            _previousState = null;
            ResetSessionTrackingState();
            return;
        }

        if (TryCreateExplorationAlert(gameEvent, out var explorationAlert))
        {
            Notify(explorationAlert);
            return;
        }

        if (TryCreateJournalActivityAlert(gameEvent, out var activityAlert))
        {
            Notify(activityAlert);
            if (gameEvent.EventType == "FSDJump")
            {
                EvaluateRouteCompleteAlert(gameEvent);
                EvaluateHostileSystemAlert(gameEvent);
                EvaluateHgeCandidateAlert(gameEvent);
            }
            else if (gameEvent.EventType == "Docked")
            {
                EvaluateDockedSarAndMegashipAlerts(gameEvent, nowUtc);
            }
            else if (gameEvent.EventType == "Undocked")
            {
                _nearStationNormalSpace = true;
            }
            else if (gameEvent.EventType == "CommitCrime")
            {
                string? crimeType = GetJournalText(gameEvent.Data, "CrimeType");
                if (crimeType is not null && crimeType.Contains("murder", StringComparison.OrdinalIgnoreCase))
                {
                    string crimeLabel = GetJournalText(gameEvent.Data, "CrimeType_Localised", "CrimeType") ?? "Murder";
                    NotifyActivity(
                        "notoriety-increase",
                        "Aumento de notoriedad",
                        $"Notoriedad aumentada ({crimeLabel}).",
                        AlertSeverity.Warning,
                        gameEvent.Timestamp,
                        "notorietyIncreaseTitle",
                        "notorietyIncrease",
                        crimeLabel);
                }
            }
            return;
        }

        switch (gameEvent.EventType)
        {
            case "Location":
                if (gameEvent.Data.TryGetProperty("Docked", out var locDockedProp) &&
                    locDockedProp.ValueKind == JsonValueKind.True)
                {
                    EvaluateMegashipMaintenanceAlert(gameEvent, nowUtc);
                }
                break;

            case "HeatWarning":
                if (_fileWatcher.State.SupercruiseOverdriveActive)
                {
                    if ((nowUtc - _lastScoHeatWarnUtc).TotalSeconds >= 8)
                    {
                        _lastScoHeatWarnUtc = nowUtc;
                        _lastHeatWarningAlertUtc = nowUtc;
                        _wasScoWarningActive = true;
                        NotifyActivity(
                            "sco-warning",
                            "SCO heat warning — disengage now",
                            "Thermal threshold crossed with Supercruise Overdrive active. Disengage SCO immediately.",
                            AlertSeverity.Critical,
                            gameEvent.Timestamp,
                            "scoHeatWarningTitle",
                            "scoHeatWarning");
                    }
                }
                else if ((nowUtc - _lastHeatWarningAlertUtc).TotalSeconds >= 20)
                {
                    _lastHeatWarningAlertUtc = nowUtc;
                    NotifyActivity(
                        "emergency-drop",
                        "Aviso térmico / emergencia",
                        "Alerta térmica (80%+): reduce temperatura para evitar daños.",
                        AlertSeverity.Warning,
                        gameEvent.Timestamp,
                        "emergencyDropTitle",
                        "emergencyDrop",
                        "Heat Warning");
                }
                break;

            case "SupercruiseExit":
                if (string.Equals(GetJournalText(gameEvent.Data, "BodyType"), "Station", StringComparison.OrdinalIgnoreCase))
                    _nearStationNormalSpace = true;
                else if (string.Equals(GetJournalText(gameEvent.Data, "BodyType"), "Star", StringComparison.OrdinalIgnoreCase) &&
                         (nowUtc - _lastEmergencyDropAlertUtc).TotalSeconds >= 20)
                {
                    _lastEmergencyDropAlertUtc = nowUtc;
                    string body = GetJournalText(gameEvent.Data, "Body") ?? "Star";
                    NotifyActivity(
                        "emergency-drop",
                        "Caída de emergencia cerca de estrella",
                        $"Salida de supercrucero junto a {body}.",
                        AlertSeverity.Warning,
                        gameEvent.Timestamp,
                        "emergencyDropTitle",
                        "emergencyDrop",
                        body);
                }
                break;

            case "AfmuRepairs":
                {
                    bool full = gameEvent.Data.TryGetProperty("FullyRepaired", out var fp) && fp.ValueKind == JsonValueKind.True;
                    if (full || (TryGetJournalNumber(gameEvent.Data, "Health", out double h) && h >= 0.99))
                    {
                        string mod = GetJournalText(gameEvent.Data, "Module_Localised", "Module") ?? "Module";
                        NotifyActivity(
                            "afmu-repairs",
                            "Reparación AFMU completada",
                            $"{mod} reparado al 100%.",
                            AlertSeverity.Information,
                            gameEvent.Timestamp,
                            "afmuRepairsTitle",
                            "afmuRepairs",
                            mod);
                    }
                }
                break;

            case "MissionRedirected":
                {
                    string dest = GetJournalText(gameEvent.Data, "NewDestinationStation", "NewDestinationSystem") ?? "Estación";
                    string? missionId = JsonElementExtensions.GetStr(gameEvent.Data, "MissionID")
                        ?? (TryGetJournalInt64(gameEvent.Data, "MissionID", out long mIdNum)
                            ? mIdNum.ToString(CultureInfo.InvariantCulture)
                            : null);
                    bool isPassenger = !string.IsNullOrWhiteSpace(missionId) &&
                        _fileWatcher.State.PassengerManifest.Any(p => string.Equals(p.MissionId, missionId, StringComparison.OrdinalIgnoreCase));
                    NotifyActivity(
                        isPassenger ? "passenger-alert" : "mission-redirected",
                        isPassenger ? "Aviso de pasajero VIP" : "Misión redirigida / lista",
                        $"Nuevo destino de misión: {dest}.",
                        isPassenger ? AlertSeverity.Warning : AlertSeverity.Information,
                        gameEvent.Timestamp,
                        isPassenger ? "passengerAlertTitle" : "missionRedirectedTitle",
                        isPassenger ? "passengerAlert" : "missionRedirected",
                        dest);
                }
                break;

            case "Promotion":
            case "EngineerProgress":
                EvaluatePromotionOrEngineerAlert(gameEvent);
                break;

            case "SAASignalsFound":
                EvaluateMiningHotspotAlert(gameEvent);
                break;

            case "FetchRemoteModule":
            case "ShipyardTransfer":
            case "ModuleRetrieve":
                RegisterPendingTransfer(gameEvent);
                break;

            case "ShipyardSwap":
            case "ShipyardNew":
                ResetShipScopedTracking(clearCanopyAndCombat: false);
                ClearConditionIfActive("cockpit-breach");
                ClearConditionIfActive("shields-down");
                break;

            case "Died":
                _nearStationNormalSpace = false;
                ResetShipScopedTracking(clearCanopyAndCombat: true);
                ClearCombatAndHazardConditions();
                break;

            case "Powerplay":
            case "PowerplayJoin":
                _pledgedPower = GetJournalRawText(gameEvent.Data, "Power") ?? "";
                break;

            case "PowerplayDefect":
                _pledgedPower = GetJournalRawText(gameEvent.Data, "ToPower") ?? "";
                break;

            case "PowerplayLeave":
                _pledgedPower = "";
                break;

            case "Synthesis":
                {
                    string synthName = GetJournalText(gameEvent.Data, "Name") ?? "Synthesis";
                    NotifyActivity(
                        "synthesis-complete",
                        "Síntesis completada",
                        $"Síntesis completada: {synthName}.",
                        AlertSeverity.Information,
                        gameEvent.Timestamp,
                        "synthesisCompleteTitle",
                        "synthesisComplete",
                        synthName);
                    RefreshWarnedFullMaterials();
                }
                break;

            case "Music":
                {
                    string? track = GetJournalText(gameEvent.Data, "MusicTrack");
                    if (track is not null &&
                        (track.Contains("Thargoid", StringComparison.OrdinalIgnoreCase) ||
                         track.Contains("Unknown", StringComparison.OrdinalIgnoreCase)) &&
                        (nowUtc - _lastThargoidAlertUtc).TotalSeconds >= 30)
                    {
                        _lastThargoidAlertUtc = nowUtc;
                        NotifyActivity(
                            "thargoid-contact",
                            "Contacto Thargoid detectado",
                            $"Actividad Thargoid detectada ({track}).",
                            AlertSeverity.Critical,
                            gameEvent.Timestamp,
                            "thargoidContactTitle",
                            "thargoidContact",
                            track);
                    }
                }
                break;

            case "Touchdown":
            case "Liftoff":
                {
                    bool playerCtrl = !gameEvent.Data.TryGetProperty("PlayerControlled", out var pc) || pc.ValueKind != JsonValueKind.False;
                    if (playerCtrl)
                    {
                        string body = GetJournalText(gameEvent.Data, "Body") ?? _fileWatcher.State.BodyName;
                        if (string.IsNullOrWhiteSpace(body)) body = "Surface";
                        string label = gameEvent.EventType == "Touchdown" ? $"Touchdown · {body}" : $"Liftoff · {body}";
                        NotifyActivity(
                            "surface-touchdown",
                            gameEvent.EventType == "Touchdown" ? "Aterrizaje completado" : "Despegue completado",
                            label,
                            AlertSeverity.Information,
                            gameEvent.Timestamp,
                            "surfaceTouchdownTitle",
                            "surfaceTouchdown",
                            label);
                    }
                }
                break;

            case "DropshipDeploy":
                {
                    string body = GetJournalText(gameEvent.Data, "Body") ?? "Combat Zone";
                    NotifyActivity(
                        "odyssey-combat-alert",
                        "Despliegue en zona de combate",
                        $"Despliegue a pie en {body}.",
                        AlertSeverity.Warning,
                        gameEvent.Timestamp,
                        "odysseyCombatTitle",
                        "odysseyCombat",
                        body);
                }
                break;

            case "HeatDamage":
                _lastHeatDamageAlertUtc = nowUtc;
                if ((nowUtc - _lastHeatDamageNotificationUtc).TotalSeconds >= 10)
                {
                    _lastHeatDamageNotificationUtc = nowUtc;
                    SetCondition(
                        "heat-damage",
                        true,
                        "Daño por calor",
                        "La nave está sufriendo daño térmico en los módulos.",
                        AlertSeverity.Critical,
                        "heat-damage",
                        notify: true,
                        new ActivityAlertLocalization("heatDamageTitle", Array.Empty<object>(), "heatDamage"),
                        forceRenotify: true);
                }
                break;

            case "ModuleMalfunction":
            case "JetConeDamage":
                {
                    _lastHeatDamageAlertUtc = nowUtc;
                    if ((nowUtc - _lastHeatDamageNotificationUtc).TotalSeconds >= 10)
                    {
                        _lastHeatDamageNotificationUtc = nowUtc;
                        string modName = GetJournalText(gameEvent.Data, "Module_Localised", "Module") ?? "Módulo";
                        SetCondition(
                            "heat-damage",
                            true,
                            "Fallo de módulo",
                            $"Mal funcionamiento detectado en {modName}.",
                            AlertSeverity.Critical,
                            "heat-damage",
                            notify: true,
                            new ActivityAlertLocalization("moduleMalfunctionTitle", Array.Empty<object>(), "moduleMalfunction", modName),
                            forceRenotify: true);
                    }
                }
                break;

            case "FighterDestroyed":
                NotifyActivity(
                    "fighter-srv-damage",
                    "Caza SLF destruido",
                    "Tu caza lanzado desde nave (SLF) ha sido destruido.",
                    AlertSeverity.Critical,
                    gameEvent.Timestamp,
                    "fighterSrvDamageTitle",
                    "fighterSrvDamage",
                    "SLF");
                break;

            case "HullDamage":
                {
                    bool isFighter = gameEvent.Data.TryGetProperty("Fighter", out var fProp) && fProp.ValueKind == JsonValueKind.True;
                    bool playerPilot = !gameEvent.Data.TryGetProperty("PlayerPilot", out var ppProp) || ppProp.ValueKind != JsonValueKind.False;
                    bool isSrv = _fileWatcher.State.InSRV && playerPilot && !isFighter;
                    if ((isFighter || isSrv) && TryGetJournalNumber(gameEvent.Data, "Health", out double vehHealth) && vehHealth >= 0 && vehHealth <= 0.5)
                    {
                        double clampedPct = Math.Clamp(vehHealth, 0.0, 1.0) * 100.0;
                        string vehLabel = isFighter ? $"SLF ({clampedPct:0}%)" : $"SRV ({clampedPct:0}%)";
                        NotifyActivity(
                            "fighter-srv-damage",
                            "Daños críticos en vehículo",
                            $"Integridad crítica en {vehLabel}.",
                            AlertSeverity.Critical,
                            gameEvent.Timestamp,
                            "fighterSrvDamageTitle",
                            "fighterSrvDamage",
                            vehLabel);
                    }
                }
                break;

            case "DockingGranted":
                {
                    string station = GetJournalText(gameEvent.Data, "StationName") ?? "Estación";
                    string stationType = GetJournalText(gameEvent.Data, "StationType") ?? "";
                    int pad = TryGetJournalInt32(gameEvent.Data, "LandingPad", out int padNum) ? padNum : 0;
                    if (pad > 0)
                    {
                        string language;
                        lock (ConfigService.StateSyncRoot)
                            language = _configService.Current.InterfaceLanguage;
                        string guidance = LandingPadLocatorService.Resolve(pad, stationType).FormatGuidance(language);
                        NotifyActivity(
                            "docking-pad",
                            "Plataforma asignada",
                            $"{station} · {guidance}.",
                            AlertSeverity.Information,
                            gameEvent.Timestamp,
                            "dockingPadTitle",
                            "dockingPad",
                            station,
                            guidance);
                    }
                }
                break;

            case "DockingDenied":
                {
                    string station = GetJournalText(gameEvent.Data, "StationName") ?? "Estación";
                    string reason = GetJournalText(gameEvent.Data, "Reason") ?? "Denied";
                    NotifyActivity(
                        "docking-denied",
                        "Permiso de atraque denegado",
                        $"{station}: {reason}.",
                        AlertSeverity.Warning,
                        gameEvent.Timestamp,
                        "dockingDeniedTitle",
                        "dockingDenied",
                        station,
                        reason);
                }
                break;

            case "JetConeBoost":
                {
                    double boost = TryGetJournalNumber(gameEvent.Data, "BoostValue", out double bv) ? bv : 1.5;
                    NotifyActivity(
                        "jet-cone-boost",
                        "FSD sobrecargado",
                        $"Sobrecarga de cono de chorro completada ({boost:0.0}x).",
                        AlertSeverity.Information,
                        gameEvent.Timestamp,
                        "jetConeBoostTitle",
                        "jetConeBoost",
                        $"{boost:0.0}");
                }
                break;

            case "Scan":
            case "FSSBodySignals":
                EvaluateHighValueBodyAlert(gameEvent);
                if (gameEvent.EventType == "Scan")
                    EvaluateExplorationAnomalyAlert(gameEvent);
                break;

            case "CommunityGoal":
                EvaluateCommunityGoalAlert(gameEvent);
                break;

            case "ReceiveText":
                EvaluatePlayerMessageAlert(gameEvent);
                break;

            case "ShieldState":
                if (gameEvent.Data.TryGetProperty("ShieldsUp", out var shieldsUp) &&
                    shieldsUp.ValueKind is JsonValueKind.True or JsonValueKind.False)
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
                            ShieldsDownLoc);
                    }
                }
                break;

            case "CockpitBreached":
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
                break;

            case "ShipTargeted":
                EvaluateShipTargetedAlert(gameEvent);
                break;

            case "Scanned":
                EvaluateScannedAlert(gameEvent);
                break;

            case "UnderAttack":
                _lastUnderAttackUtc = nowUtc;
                if ((nowUtc - _lastUnderAttackAlertUtc).TotalSeconds >= 15)
                {
                    _lastUnderAttackAlertUtc = nowUtc;
                    SetCondition(
                        "under-attack",
                        true,
                        "Bajo ataque",
                        "Tu nave está recibiendo fuego hostil.",
                        AlertSeverity.Warning,
                        "under-attack",
                        notify: true,
                        new ActivityAlertLocalization("underAttackTitle", Array.Empty<object>(), "underAttack"),
                        forceRenotify: true);
                }
                break;

            case "ProspectedAsteroid":
                EvaluateProspectedAsteroidAlert(gameEvent);
                break;

            case "MaterialCollected":
                EvaluateMaterialCollectedAlert(gameEvent);
                break;

            case "MaterialDiscarded":
            case "MaterialTrade":
            case "EngineerCraft":
            case "TechnologyBroker":
                RefreshWarnedFullMaterials();
                break;

            case "RepairAll":
                SetCondition("cockpit-breach", false, "", "", AlertSeverity.Critical);
                break;

            case "Resurrect":
                ResetShipScopedTracking(clearCanopyAndCombat: true);
                ClearCombatAndHazardConditions();
                break;

            case "Repair":
                if (JournalEventHelpers.IsLifeSupportRepair(gameEvent.Data))
                    SetCondition("cockpit-breach", false, "", "", AlertSeverity.Critical);
                break;

            case "DockingRequested":
                {
                    _nearStationNormalSpace = true;
                    var paxSnap = PassengerAdvisorService.Evaluate(_fileWatcher.State, gameEvent.Timestamp.ToUniversalTime());
                    if (paxSnap.HasWanted || paxSnap.HasSecretive)
                    {
                        string riskLabel = paxSnap.HasWanted && paxSnap.HasSecretive
                            ? "Wanted + Secretive"
                            : (paxSnap.HasWanted ? "Wanted" : "Secretive");
                        string station = GetJournalText(gameEvent.Data, "StationName") ?? "Station";
                        NotifyActivity(
                            "passenger-alert",
                            "Scan Risk: Secretive/Wanted Passenger",
                            $"{riskLabel} passenger aboard approaching {station}. Avoid authority scans.",
                            AlertSeverity.Warning,
                            gameEvent.Timestamp,
                            "passengerSecretiveScanTitle",
                            "passengerSecretiveScanBody",
                            riskLabel,
                            station);
                    }
                }
                break;
        }
    }

    private void EvaluateDockedSarAndMegashipAlerts(GameJournalEvent gameEvent, DateTimeOffset nowUtc)
    {
        if (gameEvent.Data.ValueKind != JsonValueKind.Object)
            return;

        bool hasSarService = false;
        if (gameEvent.Data.TryGetProperty("StationServices", out var svcs) && svcs.ValueKind == JsonValueKind.Array)
        {
            foreach (var svc in svcs.EnumerateArray())
            {
                if (svc.ValueKind == JsonValueKind.String &&
                    string.Equals(svc.GetString(), "SearchAndRescue", StringComparison.OrdinalIgnoreCase))
                {
                    hasSarService = true;
                    break;
                }
            }
        }

        if (hasSarService)
        {
            var sar = SearchAndRescueService.AnalyzeCargo(_fileWatcher.State);
            int legalSarTons = Math.Max(0, sar.TotalSarTons - sar.StolenSarTons);
            if (legalSarTons > 0)
            {
                // Preserve raw StationName so StreamerPrivacyService token matching redacts names with underscores.
                string station = GetJournalRawText(gameEvent.Data, "StationName") ?? "Station";
                NotifyActivity(
                    "cargo-activity",
                    "Search & Rescue available",
                    $"{legalSarTons} T of SAR salvage aboard — {station} has a Search & Rescue contact.",
                    AlertSeverity.Information,
                    gameEvent.Timestamp,
                    "sarTurnInTitle",
                    "sarTurnInBody",
                    legalSarTons.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    station);
            }
        }

        EvaluateMegashipMaintenanceAlert(gameEvent, nowUtc);
    }

    private void EvaluateMegashipMaintenanceAlert(GameJournalEvent gameEvent, DateTimeOffset nowUtc)
    {
        string stationType = GetJournalRawText(gameEvent.Data, "StationType") ?? "";
        string stationName = GetJournalRawText(gameEvent.Data, "StationName") ?? "Megaship";
        var status = SearchAndRescueService.EvaluateMegashipMaintenance(stationType, stationName, nowUtc);
        if (!status.WithinWarningWindow)
            return;

        string dedupKey = $"{stationName}|{status.NextMaintenanceUtc:yyyy-MM-dd}";
        if (string.Equals(_lastMegashipMaintWarningKey, dedupKey, StringComparison.OrdinalIgnoreCase))
            return;
        _lastMegashipMaintWarningKey = dedupKey;

        string hoursStr = Math.Max(1, (int)Math.Ceiling(status.HoursUntilMaintenanceUtc))
            .ToString(System.Globalization.CultureInfo.InvariantCulture);
        // Use copilot-safety so routine docking preferences/banners cannot clobber or silence the maintenance warning.
        NotifyActivity(
            "copilot-safety",
            "Megaship weekly maintenance soon",
            $"Docked at {stationName} (~{hoursStr} h until Thursday 07:00 UTC maintenance). Itinerant megaships may jump to another system.",
            AlertSeverity.Warning,
            gameEvent.Timestamp,
            "megashipMaintTitle",
            "megashipMaintBody",
            stationName,
            hoursStr);
    }

    private void ResetShipScopedTracking(bool clearCanopyAndCombat)
    {
        _warnedDamagedModuleLevel.Clear();
        _lastEvaluatedShipModulesRef = null;
        _wasFsdWearActive = false;
        _wasCargoFullActive = false;
        _wasFuelScoopFullActive = false;
        _wasScoopingFuel = false;
        _wasLimpetsReminderActive = false;
        _wasShieldsDownInMainShip = false;
        _wasSilentRunningActive = false;
        _wasSilentRunningAccidental = false;
        _wasFlightAssistOffActive = false;
        _wasCombatGearActive = false;
        _lastFuelPctRounded = null;
        _lastHullPctRounded = null;
        if (clearCanopyAndCombat)
        {
            _inCombatNow = false;
            _lastUnderAttackUtc = DateTimeOffset.MinValue;
            _lastUnderAttackAlertUtc = DateTimeOffset.MinValue;
            _lastHeatDamageAlertUtc = DateTimeOffset.MinValue;
            _lastHeatDamageNotificationUtc = DateTimeOffset.MinValue;
            _lastTargetHadShields = false;
            _lastTargetKey = "";
            _lastWantedTargetKey = "";
            _lastMassacreTargetKey = "";
            _lastKnownPilotTargetKey = "";
            lock (_alertsLock)
                _canopyProtocolBannerActive = false;
        }
    }

    private void ClearCombatAndHazardConditions()
    {
        ClearConditionIfActive("cockpit-breach");
        ClearConditionIfActive("under-attack");
        ClearConditionIfActive("heat-damage");
        ClearConditionIfActive("shields-down");
        ClearConditionIfActive("interdiction");
        ClearConditionIfActive("danger");
        ClearConditionIfActive("overheating");
        ClearConditionIfActive("silent-running");
    }

    private void RefreshWarnedFullMaterials()
    {
        var inv = _fileWatcher.State.MaterialsInventory;
        _warnedFullMaterials.RemoveWhere(name =>
            !inv.Any(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase) && m.MaxCapacity > 0 && m.Count >= m.MaxCapacity));
    }

    private void EvaluateMaterialCollectedAlert(GameJournalEvent gameEvent)
    {
        string? rawName = GetJournalRawText(gameEvent.Data, "Name");
        string? displayName = GetJournalText(gameEvent.Data, "Name_Localised", "Name");
        string? category = GetJournalRawText(gameEvent.Data, "Category");
        if (string.IsNullOrWhiteSpace(rawName))
            return;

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
            NotifyActivity(
                "wishlist-material",
                "Material buscado recogido",
                $"★ {displayName ?? rawName} añadido a tu lista de seguimiento.",
                AlertSeverity.Information,
                gameEvent.Timestamp,
                "wishlistMaterialTitle",
                "wishlistMaterial",
                displayName ?? rawName);
        }

        // Check if collected material reached 100% max capacity (MaterialsInventory is synced prior to event publish)
        var inv = _fileWatcher.State.MaterialsInventory;
        var matItem = inv.FirstOrDefault(m => string.Equals(m.Name, rawName, StringComparison.OrdinalIgnoreCase));
        int deltaCount = TryGetJournalInt32(gameEvent.Data, "Count", out int c) ? Math.Max(0, c) : 0;
        if (matItem is not null && matItem.MaxCapacity > 0)
        {
            int total = Math.Max(matItem.Count, deltaCount);
            if (total >= matItem.MaxCapacity && _warnedFullMaterials.Add(rawName))
            {
                NotifyActivity(
                    "material-full",
                    "Material al máximo",
                    $"{displayName ?? rawName} ha alcanzado el 100% ({matItem.MaxCapacity}).",
                    AlertSeverity.Information,
                    gameEvent.Timestamp,
                    "materialFullTitle",
                    "materialFull",
                    displayName ?? rawName,
                    matItem.MaxCapacity);
            }
            else if (total < matItem.MaxCapacity)
            {
                _warnedFullMaterials.Remove(rawName);
            }
        }
    }

    private void EvaluateShipTargetedAlert(GameJournalEvent gameEvent)
    {
        var data = gameEvent.Data;
        if (!data.TryGetProperty("TargetLocked", out var locked) || locked.ValueKind != JsonValueKind.True)
        {
            _lastTargetHadShields = false;
            _lastTargetKey = "";
            _lastWantedTargetKey = "";
            _lastMassacreTargetKey = "";
            _lastKnownPilotTargetKey = "";
            return;
        }
        string ship = GetJournalText(data, "Ship_Localised", "Ship") ?? "Objetivo";
        string? rawPilot = GetJournalRawText(data, "PilotName") ?? GetJournalRawText(data, "PilotName_Localised");
        string pilot = GetJournalText(data, "PilotName_Localised", "PilotName") ?? "";
        string targetKey = string.IsNullOrWhiteSpace(pilot) ? ship : $"{pilot}|{ship}";
        if (!string.Equals(targetKey, _lastTargetKey, StringComparison.OrdinalIgnoreCase))
        {
            _lastTargetKey = targetKey;
            _lastTargetHadShields = false;
            _lastWantedTargetKey = "";
            _lastMassacreTargetKey = "";
            _lastKnownPilotTargetKey = "";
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
                NotifyActivity(
                    "target-shields-down",
                    "Escudos del objetivo caídos",
                    $"Escudos de {ship} desactivados.",
                    AlertSeverity.Information,
                    gameEvent.Timestamp,
                    "targetShieldsDownTitle",
                    "targetShieldsDown",
                    ship);
            }
        }

        if (!TryGetJournalNumber(data, "ScanStage", out double stage) || stage < 1)
            return;

        if (!string.IsNullOrWhiteSpace(pilot) &&
            !string.Equals(_lastKnownPilotTargetKey, targetKey, StringComparison.OrdinalIgnoreCase) &&
            TacticalEncounters?.Lookup(rawPilot ?? pilot) is { } encounter &&
            (!string.IsNullOrWhiteSpace(encounter.WatchlistTag) || encounter.InterdictionsByPilot > 0))
        {
            _lastKnownPilotTargetKey = targetKey;
            string reason = !string.IsNullOrWhiteSpace(encounter.WatchlistTag)
                ? encounter.WatchlistTag
                : $"{encounter.InterdictionsByPilot} interdictions";
            NotifyActivity(
                "target-known-pilot",
                "Piloto conocido en historial táctico",
                $"{pilot}: {reason}.",
                AlertSeverity.Warning,
                gameEvent.Timestamp,
                "targetKnownPilotTitle",
                "targetKnownPilot",
                pilot,
                reason);
        }

        if (stage < 3)
            return;

        string? targetFaction = GetJournalRawText(data, "Faction");
        if (!string.IsNullOrWhiteSpace(targetFaction) &&
            !string.Equals(_lastMassacreTargetKey, targetKey, StringComparison.OrdinalIgnoreCase))
        {
            var stack = _fileWatcher.State.MassacreStacks.FirstOrDefault(
                m => string.Equals(m.TargetFaction, targetFaction, StringComparison.OrdinalIgnoreCase));
            if (stack is not null)
            {
                _lastMassacreTargetKey = targetKey;
                NotifyActivity(
                    "target-massacre",
                    "Objetivo de misión de masacre",
                    $"{ship} ({targetFaction}) · {stack.RequiredKills} bajas pendientes.",
                    AlertSeverity.Information,
                    gameEvent.Timestamp,
                    "targetMassacreTitle",
                    "targetMassacre",
                    ship,
                    targetFaction);
            }
        }

        string? legal = GetJournalRawText(data, "LegalStatus");
        if (!string.Equals(legal, "Wanted", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(legal, "WantedEnemy", StringComparison.OrdinalIgnoreCase))
            return;
        if (!TryGetJournalNumber(data, "Bounty", out double bounty) || bounty < 200_000)
            return;
        if (string.Equals(_lastWantedTargetKey, targetKey, StringComparison.OrdinalIgnoreCase))
            return;

        _lastWantedTargetKey = targetKey;
        NotifyActivity(
            "wanted-target",
            "Objetivo buscado de alta recompensa",
            $"{ship} · Recompensa: {bounty:N0} CR.",
            AlertSeverity.Information,
            gameEvent.Timestamp,
            "wantedTargetTitle",
            "wantedTarget",
            ship,
            bounty);
    }

    private void EvaluateRouteCompleteAlert(GameJournalEvent gameEvent)
    {
        if (!_hadActiveRoute || string.IsNullOrWhiteSpace(_lastRouteFinalSystem))
            return;
        string? arrived = GetJournalRawText(gameEvent.Data, "StarSystem");
        if (!string.IsNullOrWhiteSpace(arrived) &&
            string.Equals(arrived, _lastRouteFinalSystem, StringComparison.OrdinalIgnoreCase))
        {
            _hadActiveRoute = false;
            _lastRouteFinalSystem = "";
            NotifyActivity(
                "route-complete",
                "Destino de ruta alcanzado",
                $"Has llegado al destino final de la ruta: {arrived}.",
                AlertSeverity.Information,
                gameEvent.Timestamp,
                "routeCompleteTitle",
                "routeComplete",
                arrived);
        }
    }

    private void EvaluateCommunityGoalAlert(GameJournalEvent gameEvent)
    {
        if (!gameEvent.Data.TryGetProperty("CurrentGoals", out var goals) ||
            goals.ValueKind != JsonValueKind.Array)
            return;

        foreach (var goal in goals.EnumerateArray())
        {
            int cgId = TryGetJournalInt32(goal, "CGID", out int idVal) ? idVal : 0;
            if (cgId == 0) continue;
            long contrib = TryGetJournalInt64(goal, "PlayerContribution", out long cVal) ? cVal : 0;
            if (contrib <= 0) continue;

            string title = GetJournalText(goal, "Title") ?? $"CG #{cgId}";
            int band = TryGetJournalInt32(goal, "PlayerPercentileBand", out int bVal) ? bVal : 100;
            bool complete = goal.TryGetProperty("IsComplete", out var compProp) && compProp.ValueKind == JsonValueKind.True;
            string status = complete ? "100%" : $"Top {band}%";

            if (_lastCgState.TryGetValue(cgId, out string? prev) && !string.Equals(prev, status, StringComparison.Ordinal))
            {
                NotifyActivity(
                    "community-goal-update",
                    "Actualización de Objetivo Comunitario",
                    $"{title} · {status}.",
                    AlertSeverity.Information,
                    gameEvent.Timestamp,
                    "cgUpdateTitle",
                    "cgUpdate",
                    title,
                    status);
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
            string shortMsg = message.Length > 120 ? TruncateSafely(message, 117, "...") : message;
            NotifyActivity(
                "passenger-alert",
                "Aviso de pasajero VIP",
                $"{sender}: {shortMsg}",
                AlertSeverity.Warning,
                gameEvent.Timestamp,
                "passengerAlertTitle",
                "passengerAlert",
                shortMsg);
            return;
        }

        if (channel is null ||
            (!channel.Equals("player", StringComparison.OrdinalIgnoreCase) &&
             !channel.Equals("friend", StringComparison.OrdinalIgnoreCase) &&
             !channel.Equals("wing", StringComparison.OrdinalIgnoreCase) &&
             !channel.Equals("squadron", StringComparison.OrdinalIgnoreCase)))
            return;

        if (message.Length > 120)
            message = TruncateSafely(message, 117, "...");

        NotifyActivity(
            "player-message",
            "Mensaje directo",
            $"{sender}: {message}",
            AlertSeverity.Information,
            gameEvent.Timestamp,
            "playerMessageTitle",
            "playerMessage",
            sender,
            message);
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
        string? controllingPower = GetJournalRawText(data, "ControllingPower");
        bool hasHostilePowerState = data.TryGetProperty("PowerplayState", out var pp) &&
            pp.ValueKind == JsonValueKind.String &&
            (pp.GetString()?.Contains("Hostile", StringComparison.OrdinalIgnoreCase) == true);
        bool isPledgedHostilePower = !string.IsNullOrEmpty(_pledgedPower) &&
            !string.IsNullOrEmpty(controllingPower) &&
            !string.Equals(controllingPower, _pledgedPower, StringComparison.OrdinalIgnoreCase);
        bool isHostilePower = hasHostilePowerState || isPledgedHostilePower;

        if (!isAnarchyOrLow && !isHostilePower)
            return;

        string status = isPledgedHostilePower
            ? $"Hostile Powerplay ({controllingPower})"
            : (hasHostilePowerState ? "Hostile Powerplay" : (sec ?? rawSec ?? "Anarchy"));
        NotifyActivity(
            "hostile-system",
            "Sistema de riesgo",
            $"{sys} ({status}).",
            AlertSeverity.Warning,
            gameEvent.Timestamp,
            "hostileSystemTitle",
            "hostileSystem",
            sys,
            status);
    }

    private void EvaluatePromotionOrEngineerAlert(GameJournalEvent gameEvent)
    {
        var data = gameEvent.Data;
        if (gameEvent.EventType == "Promotion")
        {
            foreach (string rankField in PromotionRankKeys)
            {
                if (TryGetJournalInt32(data, rankField, out int rankVal))
                {
                    string displayRank = rankField == "Soldier" ? "Mercenary" : rankField;
                    string label = $"{displayRank} ({rankVal})";
                    NotifyActivity(
                        "rank-promotion",
                        "¡Ascenso de rango!",
                        $"Nuevo rango alcanzado: {label}.",
                        AlertSeverity.Information,
                        gameEvent.Timestamp,
                        "rankPromotionTitle",
                        "rankPromotion",
                        label);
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
                NotifyActivity(
                    "rank-promotion",
                    "Progreso de ingeniero",
                    $"{label}.",
                    AlertSeverity.Information,
                    gameEvent.Timestamp,
                    "rankPromotionTitle",
                    "rankPromotion",
                    label);
            }
        }
    }

    private void EvaluateMiningHotspotAlert(GameJournalEvent gameEvent)
    {
        var data = gameEvent.Data;
        string? body = GetJournalRawText(data, "BodyName");
        if (string.IsNullOrWhiteSpace(body) || !body.Contains("Ring", StringComparison.OrdinalIgnoreCase))
            return;
        if (!data.TryGetProperty("Signals", out var signals) || signals.ValueKind != JsonValueKind.Array)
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
        NotifyActivity(
            "mining-hotspot",
            "Hotspots de minería detectados",
            $"{body}: {summary}.",
            AlertSeverity.Information,
            gameEvent.Timestamp,
            "miningHotspotTitle",
            "miningHotspot",
            body,
            summary);
    }

    private void RegisterPendingTransfer(GameJournalEvent gameEvent)
    {
        if (gameEvent.IsReplay)
            return;
        var data = gameEvent.Data;
        if (!TryGetJournalNumber(data, "TransferTime", out double seconds) || seconds <= 0 || seconds > 30.0 * 86400.0)
            return;

        string item = gameEvent.EventType == "ShipyardTransfer"
            ? (GetJournalText(data, "ShipType_Localised", "ShipType") ?? "Ship")
            : (GetJournalText(data, "StoredItem_Localised", "StoredItem", "RetrievedItem_Localised", "RetrievedItem") ?? "Module");
        string station = string.IsNullOrWhiteSpace(_fileWatcher.State.StationName) ? "Station" : _fileWatcher.State.StationName;
        var eventUtc = gameEvent.Timestamp.ToUniversalTime();
        var arrivalUtc = eventUtc.AddSeconds(seconds);
        var nowRef = DateTimeOffset.UtcNow;
        if (arrivalUtc <= nowRef)
            return;

        while (_pendingTransfers.Count >= 64)
            _pendingTransfers.RemoveAt(0);
        _pendingTransfers.Add((item, station, arrivalUtc));
    }

    private void EvaluateScannedAlert(GameJournalEvent gameEvent)
    {
        string scanType = GetJournalText(gameEvent.Data, "ScanType") ?? "Scan";
        if (_hasIllicitCargoOrPassengers)
        {
            NotifyActivity(
                "ship-scanned",
                "¡Escaneo con carga o pasajeros ilegales!",
                $"Escaneo detectado ({scanType}) con carga robada o pasajeros buscados a bordo.",
                AlertSeverity.Critical,
                gameEvent.Timestamp,
                "illegalScanTitle",
                "illegalScan",
                scanType);
        }
        else
        {
            var paxSnap = PassengerAdvisorService.Evaluate(_fileWatcher.State, gameEvent.Timestamp.ToUniversalTime());
            if (paxSnap.HasSecretive)
            {
                string station = string.IsNullOrWhiteSpace(_fileWatcher.State.StationName) ? scanType : _fileWatcher.State.StationName;
                NotifyActivity(
                    "passenger-alert",
                    "Scan Risk: Secretive Passenger",
                    $"Secretive passenger scanned ({scanType}) near {station}.",
                    AlertSeverity.Warning,
                    gameEvent.Timestamp,
                    "passengerSecretiveScanTitle",
                    "passengerSecretiveScanBody",
                    "Secretive",
                    station);
                return;
            }
            NotifyActivity(
                "ship-scanned",
                "Nave escaneada",
                $"Tu nave ha sido escaneada ({scanType}).",
                AlertSeverity.Warning,
                gameEvent.Timestamp,
                "shipScannedTitle",
                "shipScanned",
                scanType);
        }
    }

    private static string TruncateSafely(string text, int maxKeepChars, string suffix)
    {
        if (text.Length <= maxKeepChars + suffix.Length)
            return text;
        int keep = Math.Clamp(maxKeepChars, 0, text.Length);
        if (keep > 0 && char.IsHighSurrogate(text[keep - 1]))
            keep--;
        return string.Concat(text.AsSpan(0, keep), suffix);
    }

    private void EvaluateProspectedAsteroidAlert(GameJournalEvent gameEvent)
    {
        MiningEvaluationResult eval;
        lock (ConfigService.StateSyncRoot)
            eval = MiningProspectorEvaluator.Evaluate(gameEvent.Data, _configService.Current);
        if (eval.IsDepleted)
        {
            NotifyActivity(
                "mining-prospect",
                "Asteroide agotado",
                "Asteroide sin contenido restante.",
                AlertSeverity.Information,
                gameEvent.Timestamp,
                "miningDepletedTitle",
                "miningDepleted");
            return;
        }

        if (!string.IsNullOrWhiteSpace(eval.MatchedCore))
        {
            NotifyActivity(
                "mining-prospect",
                "Núcleo de asteroide detectado",
                $"Núcleo de {eval.MatchedCore}.",
                AlertSeverity.Information,
                gameEvent.Timestamp,
                "miningCoreTitle",
                "miningCore",
                eval.MatchedCore);
            return;
        }

        if (eval.MaterialMatches.Count > 0)
        {
            var best = eval.MaterialMatches[0];
            NotifyActivity(
                "mining-prospect",
                "Asteroide rentable detectado",
                $"{best.DisplayName} al {best.Proportion:0}%.",
                AlertSeverity.Information,
                gameEvent.Timestamp,
                "miningTargetTitle",
                "miningTarget",
                best.DisplayName,
                Math.Round(best.Proportion));
        }
    }
}
