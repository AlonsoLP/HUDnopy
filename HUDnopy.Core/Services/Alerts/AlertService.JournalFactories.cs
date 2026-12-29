// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Alerts/AlertService.JournalFactories.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Exploration, high-value body, activity notification factories, and Journal JSON helpers.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

public sealed partial class AlertService
{
    private void EvaluateHighValueBodyAlert(GameJournalEvent gameEvent)
    {
        var data = gameEvent.Data;
        string? bodyName = GetJournalText(data, "BodyName");
        if (string.IsNullOrWhiteSpace(bodyName))
            return;

        if (gameEvent.EventType == "Scan")
        {
            // First discovery check (throttled to once per system, plus always for valuable worlds)
            bool wasDiscovered = !data.TryGetProperty("WasDiscovered", out var wdProp) || wdProp.ValueKind != JsonValueKind.False;
            string? planetClass = GetJournalText(data, "PlanetClass");
            string? terraform = GetJournalText(data, "TerraformState");
            bool isValuableClass = planetClass is not null && (
                planetClass.Contains("Earthlike", StringComparison.OrdinalIgnoreCase) ||
                planetClass.Contains("Water world", StringComparison.OrdinalIgnoreCase) ||
                planetClass.Contains("Ammonia world", StringComparison.OrdinalIgnoreCase));
            bool isTerraformable = !string.IsNullOrWhiteSpace(terraform) &&
                !terraform.Equals("None", StringComparison.OrdinalIgnoreCase) &&
                !terraform.Equals("Not terraformable", StringComparison.OrdinalIgnoreCase);

            if (!wasDiscovered)
            {
                string sys = GetJournalRawText(data, "StarSystem") ?? _fileWatcher.State.CurrentSystem;
                if (isValuableClass || isTerraformable || !string.Equals(sys, _lastFirstDiscoverySystem, StringComparison.OrdinalIgnoreCase))
                {
                    _lastFirstDiscoverySystem = sys;
                    NotifyActivity(
                        "first-discovery",
                        "Primer descubrimiento",
                        $"Cuerpo sin descubrir previamente: {bodyName}.",
                        AlertSeverity.Information,
                        gameEvent.Timestamp,
                        "firstDiscoveryTitle",
                        "firstDiscovery",
                        bodyName);
                }
            }

            // Pristine Metallic ring check
            string? reserve = GetJournalText(data, "ReserveLevel");
            if (reserve is not null && reserve.Contains("Pristine", StringComparison.OrdinalIgnoreCase) &&
                data.TryGetProperty("Rings", out var rings) && rings.ValueKind == JsonValueKind.Array)
            {
                foreach (var ring in rings.EnumerateArray())
                {
                    string? ringClass = GetJournalText(ring, "RingClass");
                    if (ringClass is not null && ringClass.Contains("Metalic", StringComparison.OrdinalIgnoreCase))
                    {
                        string ringName = GetJournalText(ring, "Name") ?? bodyName;
                        NotifyActivity(
                            "mining-hotspot",
                            "Anillo metálico prístino",
                            $"{ringName} · Pristine Metallic.",
                            AlertSeverity.Information,
                            gameEvent.Timestamp,
                            "miningHotspotTitle",
                            "miningHotspot",
                            ringName,
                            "Pristine Metallic");
                        break;
                    }
                }
            }

            if (!isValuableClass && !isTerraformable)
                return;

            string descriptor = isTerraformable && planetClass is not null
                ? $"{planetClass} ({terraform})"
                : (planetClass ?? terraform ?? "High-value body");
            NotifyActivity(
                "high-value-body",
                "Cuerpo de alto valor",
                $"{bodyName} · {descriptor}.",
                AlertSeverity.Information,
                gameEvent.Timestamp,
                "highValueBodyTitle",
                "highValueBody",
                bodyName,
                descriptor);
        }
        else if (gameEvent.EventType == "FSSBodySignals" &&
                 data.TryGetProperty("Signals", out var signals) &&
                 signals.ValueKind == JsonValueKind.Array)
        {
            foreach (var sig in signals.EnumerateArray())
            {
                string? sigType = GetJournalText(sig, "Type");
                if (sigType is not null && sigType.Contains("Biological", StringComparison.OrdinalIgnoreCase) &&
                    TryGetJournalInt32(sig, "Count", out int bioCount) && bioCount >= 1)
                {
                    NotifyActivity(
                        "high-value-body",
                        "Señales biológicas detectadas",
                        $"{bodyName} · {bioCount} bio.",
                        AlertSeverity.Information,
                        gameEvent.Timestamp,
                        "highValueBodyTitle",
                        "highValueBody",
                        bodyName,
                        $"Bio ×{bioCount}");
                    break;
                }
            }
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
                int bodies = TryGetJournalInt32(data, "BodyCount", out int bodyCount) ||
                             TryGetJournalInt32(data, "Bodies", out bodyCount)
                    ? Math.Max(0, bodyCount)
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
                message = JoinNonEmpty(species, genus, body);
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
                message = JoinNonEmpty(codexName, category, region);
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
                    systemsElement.ValueKind == JsonValueKind.Array
                    ? systemsElement.GetArrayLength()
                    : (data.TryGetProperty("Discovered", out var discoveredElement) &&
                       discoveredElement.ValueKind == JsonValueKind.Array
                        ? discoveredElement.GetArrayLength()
                        : 0);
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
                string? rawStarClass = GetJournalRawText(data, "StarClass");
                string? jumpStarClass = GetJournalText(data, "StarClass");
                string? jumpTarget = GetJournalText(data, "StarSystem");
                if (EliteFileWatcherService.IsHazardousStarClass(rawStarClass))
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
                if (EliteFileWatcherService.IsScoopableStarClass(rawStarClass))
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
                string? rewardType = GetJournalText(data, "Type", "AwardingFaction", "Target_Localised", "Target", "VictimFaction", "Faction");
                message = JoinNonEmpty(rewardType, rewardAmount == null ? null : $"{rewardAmount} CR");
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
                double? fineValue = GetJournalNumeric(data, "Fine", "Bounty");
                string? fine = fineValue?.ToString("N0");
                message = JoinNonEmpty(crime, fine == null ? null : $"Multa: {fine} CR");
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
            case "CargoTransfer":
            case "MarketTransfer":
            case "CargoDepot":
                alertId = "cargo-activity";
                title = eventType switch
                {
                    "MarketBuy" => "Carga comprada",
                    "MarketSell" => "Carga vendida",
                    "CollectCargo" => "Carga recogida",
                    "EjectCargo" => "Carga expulsada",
                    "CargoTransfer" or "MarketTransfer" => "Transferencia de carga",
                    _ => "Actividad de carga"
                };
                string? commodity = GetJournalText(data, "Type_Localised", "CargoType_Localised", "Commodity_Localised", "Type", "CargoType", "Commodity");
                double? countValue = GetJournalNumeric(data, "Count");
                if (eventType is "CargoTransfer" or "MarketTransfer" &&
                    commodity is null &&
                    data.TryGetProperty("Transfers", out var transfersElement) &&
                    transfersElement.ValueKind == JsonValueKind.Array &&
                    transfersElement.GetArrayLength() > 0)
                {
                    double totalTransferred = 0;
                    int transferEntries = 0;
                    foreach (var tr in transfersElement.EnumerateArray())
                    {
                        commodity ??= GetJournalText(tr, "Type_Localised", "Type");
                        if (TryGetJournalNumber(tr, "Count", out double trCount) && trCount > 0)
                            totalTransferred += trCount;
                        transferEntries++;
                    }
                    if (commodity is not null && transferEntries > 1)
                        commodity = $"{commodity} (+{transferEntries - 1})";
                    if (!countValue.HasValue && totalTransferred > 0)
                        countValue = totalTransferred;
                }
                string? count = countValue?.ToString("N0");
                message = JoinNonEmpty(commodity, count == null ? null : $"Cantidad: {count}");
                if (message.Length == 0)
                    message = "Se ha registrado un cambio en la carga.";
                string cargoTitleKey = eventType switch
                {
                    "MarketBuy" => "cargoBoughtTitle",
                    "MarketSell" => "cargoSoldTitle",
                    "CollectCargo" => "cargoCollectedTitle",
                    "EjectCargo" => "cargoEjectedTitle",
                    "CargoTransfer" or "MarketTransfer" => "cargoTransferTitle",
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

    private string ResolveOrganicBodyName(JsonElement data)
    {
        if (GetJournalRawText(data, "BodyName") is string bn)
            return bn;
        if (TryGetJournalInt32(data, "Body", out int bodyId))
        {
            string currentSys = _fileWatcher.State.CurrentSystem;
            var matched = _fileWatcher.State.ExplorationBodies.FirstOrDefault(b =>
                b.BodyId == bodyId &&
                (string.IsNullOrWhiteSpace(currentSys) ||
                 string.Equals(b.SystemName, currentSys, StringComparison.OrdinalIgnoreCase)));
            if (matched is not null && !string.IsNullOrWhiteSpace(matched.BodyName))
                return matched.BodyName;
            if (!string.IsNullOrWhiteSpace(_fileWatcher.State.BodyName))
                return _fileWatcher.State.BodyName;
            return $"Body {bodyId}";
        }
        return GetJournalRawText(data, "Body") ?? "";
    }

    private static string JoinNonEmpty(string? first, string? second, string? third = null)
    {
        bool has1 = !string.IsNullOrWhiteSpace(first);
        bool has2 = !string.IsNullOrWhiteSpace(second);
        bool has3 = !string.IsNullOrWhiteSpace(third);
        if (!has1 && !has2 && !has3)
            return "";
        var sb = new System.Text.StringBuilder(64);
        if (has1) sb.Append(first);
        if (has2)
        {
            if (sb.Length > 0) sb.Append(" · ");
            sb.Append(second);
        }
        if (has3)
        {
            if (sb.Length > 0) sb.Append(" · ");
            sb.Append(third);
        }
        return sb.ToString();
    }

    private static string? GetJournalRawText(JsonElement data, string propertyName)
    {
        string? text = JsonElementExtensions.GetStr(data, propertyName);
        return !string.IsNullOrWhiteSpace(text) ? text : null;
    }

    private static string? GetJournalText(JsonElement data, string propertyName)
    {
        string? text = JsonElementExtensions.GetStr(data, propertyName);
        return !string.IsNullOrWhiteSpace(text) ? text.Replace('_', ' ') : null;
    }

    private static string? GetJournalText(JsonElement data, params ReadOnlySpan<string> propertyNames)
    {
        foreach (string propertyName in propertyNames)
        {
            string? text = JsonElementExtensions.GetStr(data, propertyName);
            if (!string.IsNullOrWhiteSpace(text))
                return text.Replace('_', ' ');
        }

        return null;
    }

    private static double? GetJournalNumeric(JsonElement data, string propertyName) =>
        TryGetJournalNumber(data, propertyName, out var amount) ? amount : null;

    private static double? GetJournalNumeric(JsonElement data, params ReadOnlySpan<string> propertyNames) =>
        TryGetJournalNumber(data, propertyNames, out var amount) ? amount : null;

    private static bool TryGetJournalNumber(JsonElement data, string propertyName, out double number)
    {
        if (JsonElementExtensions.GetDouble(data, propertyName) is double val)
        {
            number = val;
            return true;
        }

        number = 0;
        return false;
    }

    private static bool TryGetJournalInt64(JsonElement data, string propertyName, out long number)
    {
        if (JsonElementExtensions.GetLong(data, propertyName) is long val)
        {
            number = val;
            return true;
        }

        number = 0;
        return false;
    }

    private static bool TryGetJournalInt32(JsonElement data, string propertyName, out int number)
    {
        if (JsonElementExtensions.GetInt(data, propertyName) is int val)
        {
            number = val;
            return true;
        }

        number = 0;
        return false;
    }

    private static bool TryGetJournalNumber(
        JsonElement data,
        ReadOnlySpan<string> propertyNames,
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

    private void EvaluateExplorationAnomalyAlert(GameJournalEvent gameEvent)
    {
        bool enabled;
        string language;
        ExplorationAnomalyEngine.AnomalyDetectionOptions anomalyOptions;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            enabled = cfg.EnableAnomalyPredictor;
            if (!enabled)
                return;
            language = cfg.InterfaceLanguage;
            anomalyOptions = ExplorationAnomalyEngine.AnomalyDetectionOptions.FromConfig(cfg);
        }

        var data = gameEvent.Data;
        string? bodyName = GetJournalRawText(data, "BodyName");
        if (string.IsNullOrWhiteSpace(bodyName))
            return;

        var st = _fileWatcher.State;
        string sysName = GetJournalRawText(data, "StarSystem") ?? st.CurrentSystem;
        IReadOnlyList<ExplorationBodyItem> sysBodies;
        if (string.Equals(sysName, st.CurrentSystem, StringComparison.OrdinalIgnoreCase))
        {
            sysBodies = st.ExplorationBodies;
        }
        else
        {
            var filtered = new List<ExplorationBodyItem>();
            for (int i = 0; i < st.ExplorationBodies.Count; i++)
            {
                var candidate = st.ExplorationBodies[i];
                if (string.Equals(candidate.SystemName, sysName, StringComparison.OrdinalIgnoreCase))
                    filtered.Add(candidate);
            }
            sysBodies = filtered;
        }

        ExplorationBodyItem? body = null;
        for (int i = 0; i < sysBodies.Count; i++)
        {
            if (string.Equals(sysBodies[i].BodyName, bodyName, StringComparison.OrdinalIgnoreCase))
            {
                body = sysBodies[i];
                break;
            }
        }
        if (body is null)
            return;

        var hits = ExplorationAnomalyEngine.EvaluateBodyAnomalies(body, sysBodies, anomalyOptions, language);
        List<BodyAnomalyHit>? notable = null;
        bool anyCritical = false;
        for (int i = 0; i < hits.Count; i++)
        {
            var h = hits[i];
            if (h.IsCritical ||
                h.Code is "giant-ring" or "rare-star" or "shepherd-moon" or "ring-grazing" or "helium-rich-boxel" or "extreme-inclination")
            {
                (notable ??= new List<BodyAnomalyHit>(hits.Count)).Add(h);
                if (h.IsCritical)
                    anyCritical = true;
            }
        }
        if (notable is null || notable.Count == 0)
            return;

        string dedupKey = $"{sysName}:{bodyName}";
        if (!TryMarkAnomalyBodyWarned(dedupKey))
            return;

        string summary = string.Join(" · ", notable.Select(static h => h.DisplayText));
        AlertSeverity sev = anyCritical ? AlertSeverity.Warning : AlertSeverity.Information;
        NotifyActivity(
            "exploration-anomaly",
            "Anomalía astronómica detectada",
            $"{bodyName} · {summary}.",
            sev,
            gameEvent.Timestamp,
            "explorationAnomalyTitle",
            "explorationAnomaly",
            bodyName,
            summary);
    }

    private void EvaluateHgeCandidateAlert(GameJournalEvent gameEvent)
    {
        string language;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            if (!cfg.EnableAnomalyPredictor || !cfg.AnomalyEnableHgePredictor)
                return;
            language = cfg.InterfaceLanguage;
        }

        var data = gameEvent.Data;
        string sys = GetJournalRawText(data, "StarSystem") ?? _fileWatcher.State.CurrentSystem;
        if (string.IsNullOrWhiteSpace(sys) || string.Equals(sys, _lastHgeNotifiedSystem, StringComparison.OrdinalIgnoreCase))
            return;

        string? allegiance = GetJournalRawText(data, "SystemAllegiance");
        string? factionState = null;
        if (data.TryGetProperty("SystemFaction", out var sf) && sf.ValueKind == JsonValueKind.Object)
            factionState = GetJournalRawText(sf, "FactionState");
        long population = 0;
        if (data.TryGetProperty("Population", out var popProp) && popProp.ValueKind == JsonValueKind.Number && popProp.TryGetInt64(out long p))
            population = p;

        var hge = ExplorationAnomalyEngine.EvaluateHgeCandidate(allegiance, factionState, population, language);
        if (hge is null)
            return;

        _lastHgeNotifiedSystem = sys;
        NotifyActivity(
            "hge-candidate",
            "Candidato a HGE (G5)",
            $"{sys} · {hge.SummaryText}.",
            AlertSeverity.Information,
            gameEvent.Timestamp,
            "hgeCandidateTitle",
            "hgeCandidate",
            sys,
            $"{hge.MaterialName} ({hge.Allegiance} / {hge.SystemState})");
    }
}
