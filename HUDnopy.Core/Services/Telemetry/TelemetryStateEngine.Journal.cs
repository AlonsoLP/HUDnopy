// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Telemetry/TelemetryStateEngine.Journal.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Pure in-memory Journal line parser and gameplay domain accumulators.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

internal sealed partial class TelemetryStateEngine
{
    private static readonly IEqualityComparer<(string Issuing, string Target)> MassacreStackKeyComparer =
        EqualityComparer<(string Issuing, string Target)>.Create(
            static (a, b) => string.Equals(a.Issuing, b.Issuing, StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(a.Target, b.Target, StringComparison.OrdinalIgnoreCase),
            static x => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(x.Issuing),
                StringComparer.OrdinalIgnoreCase.GetHashCode(x.Target)));

    private void SyncPassengerManifest()
    {
        _state.PassengerManifest = _state.ActiveMissions
            .Where(mission => mission.PassengerMission == true)
            .Select(mission => new PassengerItem
            {
                MissionId = mission.Id,
                Type = mission.Name,
                TypeIsFallback = mission.NameIsFallback,
                Vip = mission.PassengerVips,
                Wanted = mission.PassengerWanted,
                IsSecretive = mission.IsSecretivePassenger,
                PassengerType = mission.PassengerType,
                Count = mission.PassengerCount ?? mission.Count,
                DestinationSystem = mission.DestinationSystem,
                DestinationStation = mission.DestinationStation,
                Expiry = mission.Expiry
            })
            .ToList();

        _state.MassacreStacks = _state.ActiveMissions
            .Where(static m =>
                (m.KillCount.HasValue && m.KillCount.Value > 0) ||
                m.Name.Contains("Massacre", StringComparison.OrdinalIgnoreCase) ||
                m.Name.Contains("Masacre", StringComparison.OrdinalIgnoreCase) ||
                m.Name.Contains("Massaker", StringComparison.OrdinalIgnoreCase) ||
                m.Name.Contains("Резня", StringComparison.OrdinalIgnoreCase) ||
                m.Name.Contains("Уничтож", StringComparison.OrdinalIgnoreCase))
            .GroupBy(
                static m => (
                    Issuing: string.IsNullOrWhiteSpace(m.Faction) ? "—" : m.Faction.Trim(),
                    Target: string.IsNullOrWhiteSpace(m.TargetFaction) ? "—" : m.TargetFaction.Trim()),
                MassacreStackKeyComparer)
            .Select(g => new MassacreStackItem
            {
                IssuingFaction = g.Key.Issuing,
                TargetFaction = g.Key.Target,
                MissionCount = g.Count(),
                RequiredKills = (int)g.Aggregate(0L, static (acc, m) => Math.Min(int.MaxValue, acc + Math.Max(0, m.KillCount ?? m.Count ?? 0))),
                TotalReward = g.Aggregate(0L, static (acc, m) => JournalEventHelpers.SaturatingAdd(acc, m.Reward ?? 0L, 0, 0))
            })
            .OrderByDescending(static s => s.RequiredKills)
            .ThenByDescending(static s => s.TotalReward)
            .ToList();
    }

    private void UpdateMissionState(string eventType, JsonElement data)
    {
        if (eventType == "Missions")
        {
            if (!data.TryGetProperty("Active", out var active) || active.ValueKind != JsonValueKind.Array)
                return;

            var updated = new Dictionary<string, MissionItem>(StringComparer.OrdinalIgnoreCase);
            DateTimeOffset snapshotTime = data.TryGetProperty("timestamp", out var timestamp) &&
                timestamp.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(timestamp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedTimestamp)
                    ? parsedTimestamp
                    : _timeProvider.GetUtcNow();
            foreach (var missionData in active.EnumerateArray())
            {
                string? activeMissionId = GetJournalIdentifier(missionData, "MissionID", "MissionId");
                if (string.IsNullOrWhiteSpace(activeMissionId))
                    continue;

                _activeMissions.TryGetValue(activeMissionId, out var existing);
                var mission = existing?.Snapshot() ?? new MissionItem { Id = activeMissionId, NameIsFallback = true };
                if (GetJournalText(missionData, "Name_Localised", "LocalisedName", "Name") is string activeName &&
                    !string.IsNullOrWhiteSpace(activeName))
                {
                    mission.Name = activeName;
                    mission.NameIsFallback = false;
                }
                if (GetJournalText(missionData, "Faction") is string activeFaction && !string.IsNullOrWhiteSpace(activeFaction))
                    mission.Faction = activeFaction;
                if (GetJournalText(missionData, "TargetFaction") is string activeTarget && !string.IsNullOrWhiteSpace(activeTarget))
                    mission.TargetFaction = activeTarget;
                if (TryGetJournalInt(missionData, "KillCount", out int kc))
                    mission.KillCount = kc;
                if (GetJournalText(missionData, "DestinationSystem") is string activeDestSys && !string.IsNullOrWhiteSpace(activeDestSys))
                    mission.DestinationSystem = activeDestSys;
                if (GetJournalText(missionData, "DestinationStation") is string activeDestSt && !string.IsNullOrWhiteSpace(activeDestSt))
                    mission.DestinationStation = activeDestSt;
                if (GetJournalText(missionData, "Commodity_Localised", "Commodity") is string activeComm && !string.IsNullOrWhiteSpace(activeComm))
                    mission.Commodity = activeComm;
                if (ReadJsonNullableBool(missionData, "PassengerMission") is bool pMission)
                    mission.PassengerMission = pMission;
                if (ReadJsonNullableBool(missionData, "PassengerWanted") is bool mWanted)
                    mission.PassengerWanted = mWanted;
                if (ReadJsonNullableBool(missionData, "PassengerVIPs") is bool mVips)
                    mission.PassengerVips = mVips;
                if (GetJournalText(missionData, "PassengerType") is string mPaxType && !string.IsNullOrWhiteSpace(mPaxType))
                    mission.PassengerType = mPaxType;
                if (TryGetJournalInt(missionData, "Count", out int count))
                    mission.Count = count;
                if (TryGetJournalInt(missionData, "PassengerCount", out int passengers))
                    mission.PassengerCount = passengers;
                if (TryGetJournalLong(missionData, "Reward", out long reward))
                    mission.Reward = reward;
                if (TryGetJournalLong(missionData, "Expires", out long expires))
                    mission.Expiry = snapshotTime.AddSeconds(Math.Clamp(expires, 0, 315_360_000L));
                updated[activeMissionId] = mission;
            }

            _activeMissions.Clear();
            foreach (var item in updated)
                _activeMissions[item.Key] = item.Value;
            _missionsChanged = true;
            return;
        }

        if (eventType is not ("MissionAccepted" or "MissionRedirected" or "MissionCompleted" or
            "MissionFailed" or "MissionAbandoned" or "MissionExpired"))
            return;

        string? missionId = GetJournalIdentifier(data, "MissionID", "MissionId");
        if (string.IsNullOrWhiteSpace(missionId))
            return;

        if (eventType is "MissionCompleted" or "MissionFailed" or "MissionAbandoned" or "MissionExpired")
        {
            _activeMissions.Remove(missionId);
        }
        else
        {
            _activeMissions.TryGetValue(missionId, out var existing);
            var mission = existing ?? new MissionItem { Id = missionId, NameIsFallback = true };
            if (GetJournalText(data, "Name_Localised", "LocalisedName", "Name", "MissionName") is string name)
            {
                mission.Name = name;
                mission.NameIsFallback = false;
            }
            mission.Faction = GetJournalText(data, "Faction") ?? mission.Faction;
            mission.TargetFaction = GetJournalText(data, "TargetFaction") ?? mission.TargetFaction;
            if (TryGetJournalInt(data, "KillCount", out int acceptedKc))
                mission.KillCount = acceptedKc;
            mission.DestinationSystem = GetJournalText(data, "NewDestinationSystem", "DestinationSystem") ?? mission.DestinationSystem;
            mission.DestinationStation = GetJournalText(data, "NewDestinationStation", "DestinationStation") ?? mission.DestinationStation;
            mission.Commodity = GetJournalText(data, "Commodity_Localised", "Commodity") ?? mission.Commodity;
            mission.PassengerMission = ReadJsonNullableBool(data, "PassengerMission") ?? mission.PassengerMission;
            if (ReadJsonNullableBool(data, "PassengerWanted") is bool pWanted)
                mission.PassengerWanted = pWanted;
            if (ReadJsonNullableBool(data, "PassengerVIPs") is bool pVips)
                mission.PassengerVips = pVips;
            if (GetJournalText(data, "PassengerType") is string paxType && !string.IsNullOrWhiteSpace(paxType))
                mission.PassengerType = paxType;

            if (TryGetJournalInt(data, "Count", out int count))
                mission.Count = count;
            if (TryGetJournalInt(data, "PassengerCount", out int passengerCount))
                mission.PassengerCount = passengerCount;
            if (TryGetJournalLong(data, "Reward", out long reward))
                mission.Reward = reward;
            if (data.TryGetProperty("Expiry", out var expiryProperty) &&
                expiryProperty.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(expiryProperty.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiry))
                mission.Expiry = expiry;

            _activeMissions[missionId] = mission;
        }
        _missionsChanged = true;
    }

    private void UpdateMaterialState(string eventType, JsonElement data)
    {
        switch (eventType)
        {
            case "Materials":
                ReplaceMaterialInventory(data);
                break;
            case "MaterialCollected":
                ApplyMaterialDelta(data, "Category", "Name", "Name_Localised", "Count", 1);
                break;
            case "MaterialDiscarded":
                ApplyMaterialDelta(data, "Category", "Name", "Name_Localised", "Count", -1);
                break;
            case "MaterialTrade":
                if (data.TryGetProperty("Paid", out var paid))
                    ApplyMaterialDelta(paid, "Category", "Material", "Material_Localised", "Quantity", -1);
                if (data.TryGetProperty("Received", out var received))
                    ApplyMaterialDelta(received, "Category", "Material", "Material_Localised", "Quantity", 1);
                break;
            case "Synthesis":
            case "EngineerCraft":
            case "TechnologyBroker":
                ApplyMaterialCosts(data);
                break;
            case "EngineerContribution":
                ApplyEngineerContribution(data);
                break;
            case "MissionCompleted":
                ApplyMissionMaterialRewards(data);
                break;
            default:
                return;
        }

        _materialsChanged = true;
    }

    private static readonly string[] MaterialCategories = ["Raw", "Manufactured", "Encoded"];

    private void ReplaceMaterialInventory(JsonElement data)
    {
        var updated = new Dictionary<string, MaterialItem>(StringComparer.OrdinalIgnoreCase);
        bool hasAnyCategory = false;
        foreach (string category in MaterialCategories)
        {
            if (!data.TryGetProperty(category, out var entries) ||
                entries.ValueKind != JsonValueKind.Array)
                continue;

            hasAnyCategory = true;
            foreach (var entry in entries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    continue;

                string? name = GetJournalRawText(entry, "Name");
                if (string.IsNullOrWhiteSpace(name) ||
                    !TryGetJournalInt(entry, "Count", out int count) ||
                    count < 0)
                    continue;

                string categoryName = GetMaterialCategory(category);
                string id = GetMaterialId(category, name);
                updated[id] = new MaterialItem
                {
                    Id = id,
                    Name = name,
                    DisplayName = GetJournalRawText(entry, "Name_Localised", "Name_Localized") ?? name,
                    Category = categoryName,
                    Grade = MaterialMetadataCatalog.TryGetGrade(category, name, out int grade) ? grade : null,
                    Count = Math.Max(0, count)
                };
            }
        }

        if (!hasAnyCategory)
            return;

        _materialsInventory.Clear();
        foreach (var material in updated)
            _materialsInventory.Add(material.Key, material.Value);
        _hasMaterialSnapshot = true;
        _state.HasMaterialsTelemetry = true;
    }

    private void ApplyMaterialDelta(
        JsonElement data,
        string categoryProperty,
        string nameProperty,
        string localizedNameProperty,
        string amountProperty,
        int direction)
    {
        if (data.ValueKind != JsonValueKind.Object ||
            !TryGetJournalInt(data, amountProperty, out int amount) ||
            amount < 0)
            return;

        string? name = GetJournalRawText(data, nameProperty);
        string? category = GetJournalRawText(data, categoryProperty);
        if (string.IsNullOrWhiteSpace(name))
            return;

        ApplyMaterialAmount(category, name, GetJournalRawText(data, localizedNameProperty), amount, direction);
    }

    private void ApplyMaterialCosts(JsonElement data)
    {
        if (!data.TryGetProperty("Materials", out var materials) &&
            !data.TryGetProperty("Ingredients", out materials))
            return;

        if (materials.ValueKind == JsonValueKind.Array)
        {
            foreach (var material in materials.EnumerateArray())
                ApplyMaterialDelta(material, "Category", "Name", "Name_Localised", "Count", -1);
        }
        else if (materials.ValueKind == JsonValueKind.Object)
        {
            foreach (var material in materials.EnumerateObject())
            {
                if (material.Value.ValueKind == JsonValueKind.Number &&
                    material.Value.TryGetInt32(out int amount) &&
                    amount >= 0)
                    ApplyMaterialAmount(null, material.Name, null, amount, -1);
            }
        }
    }

    private void ApplyEngineerContribution(JsonElement data)
    {
        string? name = GetJournalRawText(data, "Material");
        if (name == null ||
            !TryGetJournalInt(data, "Quantity", out int amount) ||
            amount < 0)
            return;

        ApplyMaterialAmount(null, name, GetJournalRawText(data, "Material_Localised"), amount, -1);
    }

    private void ApplyMissionMaterialRewards(JsonElement data)
    {
        if (!data.TryGetProperty("MaterialsReward", out var rewards) ||
            rewards.ValueKind != JsonValueKind.Array)
            return;

        foreach (var reward in rewards.EnumerateArray())
            ApplyMaterialDelta(reward, "Category", "Name", "Name_Localised", "Count", 1);
    }

    private void ApplyMaterialAmount(
        string? rawCategory,
        string name,
        string? displayName,
        int amount,
        int direction)
    {
        string? category = null;
        string? canonicalCategory = null;
        if (rawCategory != null && !TryGetMaterialCategory(rawCategory, out category, out canonicalCategory))
            return;

        MaterialItem? material;
        if (canonicalCategory != null)
        {
            _materialsInventory.TryGetValue(GetMaterialId(canonicalCategory, name), out material);
        }
        else
        {
            material = _materialsInventory.Values.FirstOrDefault(item =>
                string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        if (material == null)
        {
            if (direction < 0 || category == null || canonicalCategory == null)
                return;

            string id = GetMaterialId(canonicalCategory, name);
            material = new MaterialItem
            {
                Id = id,
                Name = name,
                DisplayName = displayName ?? name.Replace('_', ' '),
                Category = category,
                Grade = MaterialMetadataCatalog.TryGetGrade(canonicalCategory, name, out int grade) ? grade : null
            };
            _materialsInventory[id] = material;
        }

        material.Count = (int)Math.Clamp((long)material.Count + (long)direction * amount, 0L, int.MaxValue);
    }

    private void SyncMaterialsToState()
    {
        Dictionary<string, int> wishlist;
        lock (ConfigService.StateSyncRoot)
        {
            wishlist = _configService.Current.MaterialWishlist is { Count: > 0 } current
                ? new Dictionary<string, int>(current, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        }
        _state.MaterialsInventory = _materialsInventory.Values
            .Select(material =>
            {
                int target = 0;
                if (wishlist.TryGetValue(material.Id, out int idTarget))
                    target = idTarget;
                else if (wishlist.TryGetValue(material.Name, out int nameTarget))
                    target = nameTarget;
                return new MaterialItem
                {
                    Id = material.Id,
                    Name = material.Name,
                    DisplayName = material.DisplayName,
                    Category = material.Category,
                    Grade = material.Grade,
                    Count = material.Count,
                    WishlistTarget = Math.Max(0, target)
                };
            })
            .OrderBy(material => material.Category, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(material => material.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        _state.HasMaterialsTelemetry = _hasMaterialSnapshot;
    }

    private static bool TryGetJournalDouble(JsonElement data, string propertyName, out double number)
    {
        number = 0;
        return data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty(propertyName, out var value) &&
            value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out number) &&
            double.IsFinite(number);
    }

    private static List<ExplorationMaterialItem> ReadExplorationMaterials(
        JsonElement data,
        string arrayProperty,
        params string[] nameProperties)
    {
        var result = new List<ExplorationMaterialItem>();
        if (!data.TryGetProperty(arrayProperty, out var array) || array.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var item in array.EnumerateArray())
        {
            string? name = GetJournalText(item, nameProperties);
            if (string.IsNullOrWhiteSpace(name))
                continue;
            result.Add(new ExplorationMaterialItem
            {
                Name = name,
                Percent = TryGetStatusDouble(item, "Percent") ?? 0
            });
        }

        return result;
    }

    private static string GetMaterialCategory(string category) =>
        TryGetMaterialCategory(category, out var displayCategory, out _) ? displayCategory : category;

    private static bool TryGetMaterialCategory(string category, out string displayCategory, out string canonicalCategory)
    {
        string normalizedCategory = category
            .Replace("$MICRORESOURCE_CATEGORY_", "", StringComparison.OrdinalIgnoreCase)
            .TrimEnd(';');
        switch (normalizedCategory.ToLowerInvariant())
        {
            case "raw":
            case "elements":
                displayCategory = "En bruto";
                canonicalCategory = "raw";
                return true;
            case "manufactured":
                displayCategory = "Manufacturados";
                canonicalCategory = "manufactured";
                return true;
            case "encoded":
                displayCategory = "Datos codificados";
                canonicalCategory = "encoded";
                return true;
            default:
                displayCategory = "";
                canonicalCategory = "";
                return false;
        }
    }

    private static string GetMaterialId(string category, string name) =>
        $"{category.ToLowerInvariant()}:{name.ToLowerInvariant()}";

    private List<MissionItem> GetActiveMissions() =>
        _activeMissions.Values
            .OrderBy(mission => mission.Expiry ?? DateTimeOffset.MaxValue)
            .ThenBy(mission => mission.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(static mission => mission.Snapshot())
            .ToList();

    private static string? GetJournalText(JsonElement data, params ReadOnlySpan<string> propertyNames)
    {
        if (data.ValueKind != JsonValueKind.Object)
            return null;

        foreach (string propertyName in propertyNames)
        {
            if (data.TryGetProperty(propertyName, out var value) &&
                value.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(value.GetString()))
                return value.GetString()!.Replace('_', ' ');
        }

        return null;
    }

    private static string? GetJournalRawText(JsonElement data, params ReadOnlySpan<string> propertyNames)
    {
        if (data.ValueKind != JsonValueKind.Object)
            return null;

        foreach (string propertyName in propertyNames)
        {
            if (data.TryGetProperty(propertyName, out var value) &&
                value.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(value.GetString()))
                return value.GetString();
        }

        return null;
    }

    private static string? GetJournalIdentifier(JsonElement data, params ReadOnlySpan<string> propertyNames)
    {
        if (data.ValueKind != JsonValueKind.Object)
            return null;

        foreach (string propertyName in propertyNames)
        {
            if (!data.TryGetProperty(propertyName, out var value))
                continue;
            if (value.ValueKind == JsonValueKind.String)
                return value.GetString();
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long id))
                return id.ToString(CultureInfo.InvariantCulture);
        }

        return null;
    }

    private static bool TryGetJournalInt(JsonElement data, string propertyName, out int number)
    {
        number = 0;
        return data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty(propertyName, out var value) &&
            value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out number);
    }

    private static bool TryGetJournalLong(JsonElement data, string propertyName, out long number)
    {
        number = 0;
        return data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty(propertyName, out var value) &&
            value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out number);
    }

    public void ApplyJournalLine(
        string line,
        string? occurrenceKey = null,
        bool isHistorical = false,
        bool flushBatch = false,
        bool isReplay = false,
        bool deferLiveFlush = false)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (!root.TryGetProperty("event", out var evtProp) || evtProp.ValueKind != JsonValueKind.String) return;

            string evt = evtProp.GetString() ?? "";
            UpdateMissionState(evt, root);
            UpdateMaterialState(evt, root);
            UpdateExplorationBodyState(evt, root, isHistoryRestore: false);
            UpdateCommanderProfile(evt, root);
            UpdateBackpackState(evt, root);
            UpdateColonisationState(evt, root);

            DateTimeOffset eventTimestamp;
            bool hasParsedTimestamp = false;
            if (root.TryGetProperty("timestamp", out var tsProp) &&
                tsProp.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(tsProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedTimestamp))
            {
                eventTimestamp = parsedTimestamp;
                hasParsedTimestamp = true;
            }
            else
            {
                eventTimestamp = _timeProvider.GetLocalNow();
            }
            string? cachedTs = null;
            string GetTs() => cachedTs ??= (hasParsedTimestamp ? eventTimestamp.ToLocalTime() : eventTimestamp).ToString("HH:mm:ss");

            switch (evt)
            {
                case "Commander":
                    if (root.TryGetProperty("Name", out var cmdrName) && cmdrName.ValueKind == JsonValueKind.String)
                        _state.CommanderName = "CMDR " + cmdrName.GetString();
                    if (root.TryGetProperty("FID", out var cmdrFid) && cmdrFid.ValueKind == JsonValueKind.String)
                    {
                        string parsedFid = (cmdrFid.GetString() ?? "").Trim();
                        if (!string.IsNullOrEmpty(parsedFid))
                            _state.CommanderFid = parsedFid;
                    }
                    break;

                case "Fileheader":
                    {
                        string ver = ReadJsonString(root, "gameversion");
                        if (string.IsNullOrWhiteSpace(ver))
                            ver = ReadJsonString(root, "version");
                        if (!string.IsNullOrWhiteSpace(ver))
                        {
                            _state.GameVersion = ver;
                            _state.IsLegacyGalaxy = ver.StartsWith("3.", StringComparison.Ordinal) ||
                                ver.StartsWith("2.", StringComparison.Ordinal);
                        }
                        string build = ReadJsonString(root, "build");
                        if (!string.IsNullOrWhiteSpace(build))
                            _state.GameBuild = build;
                        if (ReadJsonNullableBool(root, "Odyssey") is bool fhOdy)
                            _state.IsOdyssey = fhOdy;
                    }
                    break;

                case "LoadGame":
                {
                    string incomingFid = ReadJsonString(root, "FID").Trim();
                    string prevFid = _state.CommanderFid;
                    bool sameCommander = string.IsNullOrEmpty(prevFid) ||
                        string.IsNullOrEmpty(incomingFid) ||
                        string.Equals(prevFid, incomingFid, StringComparison.OrdinalIgnoreCase);

                    if (!sameCommander && !isReplay)
                        CarrierJournal.Reset();

                    if (_journalSessionActive != true || !sameCommander)
                    {
                        string prevVer = _state.GameVersion;
                        string prevBuild = _state.GameBuild;
                        bool prevOdy = _state.IsOdyssey;
                        bool prevLegacy = _state.IsLegacyGalaxy;
                        var prevCarrier = sameCommander ? (_state.Carrier ?? CarrierJournal.GetMostRecent()) : null;
                        var prevCarrierUtc = sameCommander ? _state.LastCarrierJournalUtc : (DateTimeOffset?)null;
                        var prevCarrierCargo = sameCommander ? _state.CarrierCargo : new();
                        var prevCarrierOrders = sameCommander ? _state.CarrierMarketOrders : new();
                        var prevCarrierServices = sameCommander ? _state.CarrierServices : new();
                        var prevCarrierMaterials = sameCommander ? _state.CarrierMaterials : new();
                        string prevCarrierMaterialsStation = sameCommander ? _state.CarrierMaterialsStation : "";
                        var prevStoredShips = sameCommander ? _state.StoredShips : new();
                        var prevStoredShipsUtc = sameCommander ? _state.LastStoredShipsJournalUtc : (DateTimeOffset?)null;
                        var prevStoredModules = sameCommander ? _state.StoredModules : new();
                        var prevStoredModulesUtc = sameCommander ? _state.LastStoredModulesJournalUtc : (DateTimeOffset?)null;
                        var prevCommunityGoals = sameCommander ? _state.CommunityGoals : new();
                        var prevInaraProfile = sameCommander ? _state.InaraProfile : null;
                        var prevWatchedBgs = sameCommander ? _state.WatchedBgsFactions : new();
                        var prevEngineers = sameCommander ? _state.Engineers : new();
                        var prevCommanderProfile = sameCommander ? _state.CommanderProfile : new();
                        if (!sameCommander)
                        {
                            _engineersByName.Clear();
                            _materialsInventory.Clear();
                            _hasMaterialSnapshot = false;
                        }
                        _currentSystemAddress = null;
                        ClearExplorationBodyTracking();
                        _unsoldCartographyByBody.Clear();
                        _unsoldExobiologyByKey.Clear();
                        _activeMissions.Clear();
                        _shipModulesBySlot.Clear();
                        _activeExoSampleCoords.Clear();
                        ResetExoProjectionCache();
                        _combatByFaction.Clear();
                        _combatSessionStartedUtc = null;
                        _miningRefinedByMineral.Clear();
                        _miningSessionStartedUtc = null;
                        _asteroidsProspected = 0;
                        _sessionStartedUtc = null;
                        _sessionStartCredits = null;
                        _sessionVisitedSystems.Clear();
                        _sessionDistanceLy = 0;
                        _sessionBodiesScanned = 0;
                        _sessionOrganicsAnalysed = 0;
                        _sessionMissionsCompleted = 0;
                        _inSrvJournal = false;
                        _miningChanged = false;
                        _combatChanged = false;
                        _sessionStatsChanged = false;
                        _systemNoteDirty = true;
                        _lastSyncedNoteSystem = "";
                        _lastSyncedMarketRef = null;
                        _lastSyncedColonisationRef = null;
                        _lastSyncedCarrierCargoRef = null;
                        _lastSessionStatsTickUtc = default;
                        _deferredStartupLoadGame = null;
                        _deferredStartupSystemEvent = null;
                        _state = new ShipState
                        {
                            ThemeAccentHex = _state.ThemeAccentHex,
                            ThemeSecondaryHex = _state.ThemeSecondaryHex,
                            GameVersion = prevVer,
                            GameBuild = prevBuild,
                            IsOdyssey = prevOdy,
                            IsLegacyGalaxy = prevLegacy,
                            Carrier = prevCarrier,
                            LastCarrierJournalUtc = prevCarrierUtc,
                            CarrierCargo = prevCarrierCargo,
                            CarrierMarketOrders = prevCarrierOrders,
                            CarrierServices = prevCarrierServices,
                            CarrierMaterials = prevCarrierMaterials,
                            CarrierMaterialsStation = prevCarrierMaterialsStation,
                            StoredShips = prevStoredShips,
                            LastStoredShipsJournalUtc = prevStoredShipsUtc,
                            StoredModules = prevStoredModules,
                            LastStoredModulesJournalUtc = prevStoredModulesUtc,
                            CommunityGoals = prevCommunityGoals,
                            InaraProfile = prevInaraProfile,
                            WatchedBgsFactions = prevWatchedBgs,
                            Engineers = prevEngineers,
                            CommanderProfile = prevCommanderProfile
                        };
                        _callbacks.ClearSnapshotFileStamps();
                        _materialsChanged = true;
                    }
                    _journalSessionActive = true;
                    _state.IsGameDetected = true;
                    if (ReadJsonNullableBool(root, "Horizons") is bool lgHorizons)
                        _state.IsHorizons = lgHorizons;
                    if (ReadJsonNullableBool(root, "Odyssey") is bool lgOdyssey)
                        _state.IsOdyssey = lgOdyssey;
                    if (TryGetJournalLong(root, "ShipID", out long lgShipId))
                        _state.ShipId = lgShipId;
                    if (root.TryGetProperty("Ship", out var lgShipRaw) && lgShipRaw.ValueKind == JsonValueKind.String)
                        _state.ShipTypeInternal = lgShipRaw.GetString() ?? _state.ShipTypeInternal;
                    if (root.TryGetProperty("Commander", out var lgCmdr) && lgCmdr.ValueKind == JsonValueKind.String)
                        _state.CommanderName = "CMDR " + lgCmdr.GetString();
                    if (root.TryGetProperty("FID", out var lgFid) && lgFid.ValueKind == JsonValueKind.String)
                    {
                        string parsedFid = (lgFid.GetString() ?? "").Trim();
                        if (!string.IsNullOrEmpty(parsedFid))
                            _state.CommanderFid = parsedFid;
                    }
                    if (root.TryGetProperty("Ship_Localised", out var sLoc) && sLoc.ValueKind == JsonValueKind.String)
                        _state.ShipType = sLoc.GetString() ?? "";
                    else if (root.TryGetProperty("Ship", out var sRaw) && sRaw.ValueKind == JsonValueKind.String)
                        _state.ShipType = sRaw.GetString() ?? "";
                    if (root.TryGetProperty("ShipName", out var sName) && sName.ValueKind == JsonValueKind.String)
                        _state.ShipName = sName.GetString() ?? "";
                    if (root.TryGetProperty("ShipIdent", out var sIdent) && sIdent.ValueKind == JsonValueKind.String)
                        _state.ShipIdent = sIdent.GetString() ?? "";
                    if (root.TryGetProperty("FuelCapacity", out var fCap) &&
                        fCap.ValueKind == JsonValueKind.Number &&
                        fCap.TryGetDouble(out double fCapVal) &&
                        double.IsFinite(fCapVal) &&
                        fCapVal > 0)
                    {
                        _state.FuelMax = fCapVal;
                        _state.HasFuelCapacity = true;
                    }
                    if (root.TryGetProperty("Credits", out var creds) &&
                        creds.ValueKind == JsonValueKind.Number &&
                        creds.TryGetInt64(out long lgCredits))
                    {
                        _state.Credits = lgCredits;
                        _sessionStartCredits ??= _state.Credits;
                        _sessionStartedUtc ??= eventTimestamp.ToUniversalTime();
                        _sessionStatsChanged = true;
                    }
                    AddLocalizedJournalEntry(evt, "session", GetTs(), _state.CommanderName, _state.ShipType);
                    break;
                }

                case "Shutdown":
                    _journalSessionActive = false;
                    break;

                case "Music":
                    if (root.TryGetProperty("MusicTrack", out var musicTrack) &&
                        musicTrack.ValueKind == JsonValueKind.String &&
                        string.Equals(musicTrack.GetString(), "MainMenu", StringComparison.OrdinalIgnoreCase))
                    {
                        _journalSessionActive = false;
                    }
                    break;

                case "Loadout":
                    _state.LastLoadoutJson = line;
                    long? prevLoadoutShipId = _state.ShipId;
                    bool hasLoShipId = TryGetJournalLong(root, "ShipID", out long loShipId);
                    bool shipSwappedInLoadout = hasLoShipId && prevLoadoutShipId.HasValue && prevLoadoutShipId.Value != loShipId;
                    if (shipSwappedInLoadout)
                    {
                        _state.CockpitBreached = false;
                        _state.IsFsdSupercharged = false;
                    }
                    if (hasLoShipId)
                        _state.ShipId = loShipId;
                    if (root.TryGetProperty("Ship", out var loShipRaw) && loShipRaw.ValueKind == JsonValueKind.String)
                    {
                        string rawShip = loShipRaw.GetString() ?? "";
                        if (!string.IsNullOrWhiteSpace(rawShip))
                        {
                            bool typeChanged = !string.Equals(_state.ShipTypeInternal, rawShip, StringComparison.OrdinalIgnoreCase);
                            _state.ShipTypeInternal = rawShip;
                            if (shipSwappedInLoadout || typeChanged || string.IsNullOrWhiteSpace(_state.ShipType))
                                _state.ShipType = GetJournalText(root, "Ship_Localised", "Ship") ?? _state.ShipType;
                        }
                    }

                    if (TryGetJournalLong(root, "Rebuy", out long rebuyVal) && rebuyVal >= 0)
                        _state.ShipRebuyCost = rebuyVal;
                    if (TryGetJournalDouble(root, "UnladenMass", out double unladenMass) && unladenMass > 0)
                        _state.UnladenMassTons = Math.Round(unladenMass, 2);
                    if (TryGetJournalDouble(root, "MaxJumpRange", out double maxJump) && maxJump > 0)
                        _state.MaxJumpRangeLy = Math.Round(maxJump, 2);

                    if (root.TryGetProperty("Modules", out var modulesProp) &&
                        modulesProp.ValueKind == JsonValueKind.Array)
                    {
                        _state.HasLoadoutTelemetry = true;
                        _state.FsdBoosterRangeBonusLy = 0;
                        bool hasShield = false;
                        bool hasLimpet = false;
                        var prevPowerDraw = !shipSwappedInLoadout
                            ? _shipModulesBySlot.ToDictionary(
                                static kv => kv.Key,
                                static kv => (kv.Value.Item, kv.Value.PowerDrawMw),
                                StringComparer.OrdinalIgnoreCase)
                            : null;
                        _shipModulesBySlot.Clear();
                        string interfaceLang = ReadInterfaceLanguage();
                        foreach (var module in modulesProp.EnumerateArray())
                        {
                            string item = ReadJsonString(module, "Item");
                            string slot = ReadJsonString(module, "Slot");
                            if (string.IsNullOrWhiteSpace(slot) || slot.StartsWith("PaintJob", StringComparison.OrdinalIgnoreCase) ||
                                slot.StartsWith("Decal", StringComparison.OrdinalIgnoreCase) ||
                                slot.StartsWith("ShipName", StringComparison.OrdinalIgnoreCase) ||
                                slot.StartsWith("ShipID", StringComparison.OrdinalIgnoreCase) ||
                                slot.StartsWith("ShipCockpit", StringComparison.OrdinalIgnoreCase) ||
                                slot.StartsWith("WeaponColour", StringComparison.OrdinalIgnoreCase) ||
                                slot.StartsWith("EngineColour", StringComparison.OrdinalIgnoreCase) ||
                                slot.StartsWith("VesselVoice", StringComparison.OrdinalIgnoreCase) ||
                                slot.StartsWith("Bobble", StringComparison.OrdinalIgnoreCase) ||
                                slot.StartsWith("StringLights", StringComparison.OrdinalIgnoreCase))
                                continue;

                            if (item.Contains("shieldgenerator", StringComparison.OrdinalIgnoreCase))
                                hasShield = true;
                            if (item.Contains("dronecontrol", StringComparison.OrdinalIgnoreCase))
                                hasLimpet = true;

                            double healthPct = TryGetJournalDouble(module, "Health", out double h) ? Math.Round(h * 100.0, 1) : 100;
                            if (item.Contains("guardianfsdbooster", StringComparison.OrdinalIgnoreCase))
                                _state.FsdBoosterRangeBonusLy = ResolveGuardianFsdBoosterBonus(item);
                            if (slot.Equals("FrameShiftDrive", StringComparison.OrdinalIgnoreCase) ||
                                item.Contains("hyperdrive", StringComparison.OrdinalIgnoreCase))
                            {
                                _state.FsdHealthPercent = healthPct;
                                double? engMaxFuel = ReadFsdMaxFuelModifier(module);
                                _state.FsdMaxFuelPerJumpTons = ShipAutonomyService.EstimateFsdMaxFuelPerJump(item, engMaxFuel);
                            }

                            string engineering = "";
                            if (module.TryGetProperty("Engineering", out var engProp) && engProp.ValueKind == JsonValueKind.Object)
                            {
                                string bp = GetJournalText(engProp, "BlueprintName") ?? "";
                                int? level = TryGetJournalInt(engProp, "Level", out int lvl) ? lvl : null;
                                string exp = GetJournalText(engProp, "ExperimentalEffect_Localised", "ExperimentalEffect") ?? "";
                                engineering = string.Join(" · ", new[]
                                {
                                    level.HasValue ? $"G{level.Value} {bp}".Trim() : bp,
                                    exp
                                }.Where(static s => !string.IsNullOrWhiteSpace(s)));
                            }

                            double preservedPower = 0;
                            if (prevPowerDraw is not null &&
                                prevPowerDraw.TryGetValue(slot, out var prevSlot) &&
                                string.Equals(prevSlot.Item, item, StringComparison.OrdinalIgnoreCase))
                            {
                                preservedPower = prevSlot.PowerDrawMw;
                            }

                            _shipModulesBySlot[slot] = new ShipModuleItem
                            {
                                Slot = slot,
                                Item = item,
                                DisplayName = ModuleDisplayCatalog.Format(item, interfaceLang),
                                On = ReadJsonNullableBool(module, "On") ?? true,
                                Priority = (TryGetJournalInt(module, "Priority", out int prio) ? prio : 0) + 1,
                                PowerDrawMw = preservedPower,
                                HealthPercent = healthPct,
                                AmmoInClip = TryGetJournalInt(module, "AmmoInClip", out int clip) ? clip : null,
                                AmmoInHopper = TryGetJournalInt(module, "AmmoInHopper", out int hopper) ? hopper : null,
                                Engineering = engineering
                            };
                        }
                        _state.HasShieldGenerator = hasShield;
                        _state.HasLimpetController = hasLimpet;
                        SyncShipModulesToState();
                    }

                    if (root.TryGetProperty("ShipName", out var loName) && loName.ValueKind == JsonValueKind.String)
                        _state.ShipName = loName.GetString() ?? _state.ShipName;
                    if (root.TryGetProperty("ShipIdent", out var loIdent) && loIdent.ValueKind == JsonValueKind.String)
                        _state.ShipIdent = loIdent.GetString() ?? _state.ShipIdent;
                    if (TryGetJournalInt(root, "CargoCapacity", out int cargoCap))
                        _state.CargoCapacity = cargoCap;
                    if (TryGetJournalDouble(root, "HullHealth", out double hhVal))
                    {
                        _state.HullHealth = Math.Round(hhVal * 100.0, 1);
                        _state.HasHullTelemetry = true;
                    }
                    if (root.TryGetProperty("FuelCapacity", out var fcObj) &&
                        fcObj.ValueKind == JsonValueKind.Object)
                    {
                        if (fcObj.TryGetProperty("Main", out var fcMain) &&
                            fcMain.ValueKind == JsonValueKind.Number &&
                            fcMain.TryGetDouble(out double fcMainVal) &&
                            double.IsFinite(fcMainVal) &&
                            fcMainVal > 0)
                        {
                            _state.FuelMax = fcMainVal;
                            _state.HasFuelCapacity = true;
                        }
                    }
                    break;

                case "ShipyardSwap":
                case "ShipyardNew":
                    {
                        string? newRawShip = GetJournalRawText(root, "ShipType");
                        string? newDispShip = GetJournalText(root, "ShipType_Localised", "ShipType");
                        if (!string.IsNullOrWhiteSpace(newRawShip))
                            _state.ShipTypeInternal = newRawShip;
                        if (!string.IsNullOrWhiteSpace(newDispShip))
                            _state.ShipType = newDispShip;
                        if (TryGetJournalLong(root, "NewShipID", out long newShipId) ||
                            TryGetJournalLong(root, "ShipID", out newShipId))
                            _state.ShipId = newShipId;
                        _inSrvJournal = false;
                        _state.CockpitBreached = false;
                        _state.IsFsdSupercharged = false;
                        _state.LastLoadoutJson = "";
                        _shipModulesBySlot.Clear();
                        _state.ShipModules = new();
                        _state.HasLoadoutTelemetry = false;
                        _state.FsdHealthPercent = null;
                        _state.FsdMaxFuelPerJumpTons = 0;
                        _state.FsdBoosterRangeBonusLy = 0;
                        _state.UnladenMassTons = 0;
                        _state.MaxJumpRangeLy = 0;
                        _state.ShipRebuyCost = 0;
                        _state.CargoCapacity = 0;
                        _state.FuelMax = 0;
                        _state.HasFuelCapacity = false;
                        _state.HasShieldGenerator = false;
                        _state.HasLimpetController = false;
                    }
                    break;

                case "LaunchSRV":
                    _inSrvJournal = true;
                    _state.ShipDismissedInOrbit = false;
                    bool anchorMissingOrWrongBody =
                        !_state.LandedShipLatitude.HasValue ||
                        !_state.LandedShipLongitude.HasValue ||
                        (!string.IsNullOrWhiteSpace(_state.BodyName) &&
                         !string.IsNullOrWhiteSpace(_state.LandedShipBodyName) &&
                         !string.Equals(_state.LandedShipBodyName, _state.BodyName, StringComparison.OrdinalIgnoreCase));
                    if (anchorMissingOrWrongBody && _state.HasLatLong)
                    {
                        _state.LandedShipLatitude = _state.Latitude;
                        _state.LandedShipLongitude = _state.Longitude;
                        _state.LandedShipBodyName = _state.BodyName;
                    }
                    break;

                case "DockSRV":
                    _inSrvJournal = false;
                    break;

                case "SRVDestroyed":
                    _inSrvJournal = false;
                    _state.LandedShipLatitude = null;
                    _state.LandedShipLongitude = null;
                    _state.LandedShipBodyName = "";
                    _state.ShipDismissedInOrbit = false;
                    break;

                case "DismissShip":
                    _state.LandedShipLatitude = null;
                    _state.LandedShipLongitude = null;
                    _state.ShipDismissedInOrbit = true;
                    break;

                case "SupercruiseEntry":
                    _inSrvJournal = false;
                    _state.LandedShipLatitude = null;
                    _state.LandedShipLongitude = null;
                    _state.LandedShipBodyName = "";
                    _state.ShipDismissedInOrbit = false;
                    break;

                case "SuitLoadout":
                case "SwitchSuitLoadout":
                    _state.ActiveSuit = GetJournalText(root, "SuitName_Localised", "SuitName", "Suit_Localised", "Suit") ?? _state.ActiveSuit;
                    _state.ActiveSuitLoadout = GetJournalText(root, "LoadoutName_Localised", "LoadoutName", "Name_Localised", "Name") ?? _state.ActiveSuitLoadout;
                    break;

                case "Location":
                case "FSDJump":
                case "CarrierJump":
                    string prevSysName = _state.CurrentSystem;
                    _state.AssignedLandingPad = null;
                    _state.AssignedLandingStation = "";
                    _state.AssignedLandingStationType = "";
                    _state.CurrentTarget = null;
                    if (root.TryGetProperty("StarSystem", out var sysProp) && sysProp.ValueKind == JsonValueKind.String)
                        _state.CurrentSystem = sysProp.GetString() ?? _state.CurrentSystem;
                    bool systemChanged = !string.Equals(prevSysName, _state.CurrentSystem, StringComparison.OrdinalIgnoreCase);
                    if (systemChanged)
                    {
                        _state.EdsmDiscoveryIntel = null;
                        _state.SecurityLevel = "";
                        _state.Economy = "";
                        _state.Allegiance = "";
                        _state.AllegianceIsFallback = false;
                        _state.LastProspectedAsteroid = null;
                        _state.DockedStationType = "";
                        _state.DockedStationEconomy = "";
                        _systemNoteDirty = true;
                    }
                    if (root.TryGetProperty("StarPos", out var spProp) &&
                        spProp.ValueKind == JsonValueKind.Array &&
                        spProp.GetArrayLength() >= 3 &&
                        spProp[0].ValueKind == JsonValueKind.Number && spProp[0].TryGetDouble(out double spX) &&
                        spProp[1].ValueKind == JsonValueKind.Number && spProp[1].TryGetDouble(out double spY) &&
                        spProp[2].ValueKind == JsonValueKind.Number && spProp[2].TryGetDouble(out double spZ) &&
                        double.IsFinite(spX) && double.IsFinite(spY) && double.IsFinite(spZ))
                    {
                        _state.StarPos = [spX, spY, spZ];
                        if (!string.IsNullOrWhiteSpace(_state.CurrentSystem))
                        {
                            string sc = GetJournalRawText(root, "StarClass") ?? "";
                            var nextVisited = new List<VisitedSystemPoint>(_state.RecentVisitedSystems);
                            if (nextVisited.Count == 0 ||
                                !string.Equals(nextVisited[^1].SystemName, _state.CurrentSystem, StringComparison.OrdinalIgnoreCase))
                            {
                                nextVisited.Add(new VisitedSystemPoint(_state.CurrentSystem, sc, spX, spY, spZ));
                                if (nextVisited.Count > 30)
                                    nextVisited.RemoveAt(0);
                                _state.RecentVisitedSystems = nextVisited;
                            }
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(_state.CurrentSystem))
                    {
                        string newPrefix = BoxelSurveyService.TryParseProceduralSystem(_state.CurrentSystem, out var bInfo) && bInfo is not null
                            ? bInfo.BoxelPrefix
                            : "";
                        if (!string.Equals(_currentBoxelPrefix, newPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            _currentBoxelPrefix = newPrefix;
                            _state.CurrentBoxelHeliumRich = false;
                        }
                    }
                    if (GetJournalText(root, "SystemSecurity_Localised", "SystemSecurity") is string secLevel)
                        _state.SecurityLevel = secLevel;
                    if (GetJournalText(root, "SystemEconomy_Localised", "SystemEconomy") is string ecoLevel)
                        _state.Economy = ecoLevel;
                    if (root.TryGetProperty("SystemAllegiance", out var allProp) && allProp.ValueKind == JsonValueKind.String)
                    {
                        string? allegiance = allProp.GetString();
                        bool isEmpty = string.IsNullOrWhiteSpace(allegiance);
                        _state.AllegianceIsFallback = isEmpty;
                        _state.Allegiance = isEmpty ? "Independent" : allegiance!;
                    }
                    else if (systemChanged)
                    {
                        _state.Allegiance = "";
                        _state.AllegianceIsFallback = false;
                    }
                    if (root.TryGetProperty("Body", out var bProp) && bProp.ValueKind == JsonValueKind.String)
                        _state.BodyName = bProp.GetString() ?? "";
                    if (evt == "FSDJump")
                    {
                        _state.StationName = "";
                        _state.DockedStationType = "";
                        _state.DockedStationEconomy = "";
                    }
                    else if (root.TryGetProperty("StationName", out var locStProp) && locStProp.ValueKind == JsonValueKind.String)
                    {
                        _state.StationName = locStProp.GetString() ?? "";
                        if (ReadJsonNullableBool(root, "Docked") == true)
                        {
                            _state.DockedStationType = ReadJsonString(root, "StationType");
                            _state.DockedStationEconomy = GetJournalText(root, "StationEconomy_Localised", "StationEconomy") ?? "";
                        }
                        else if (ReadJsonNullableBool(root, "Docked") == false)
                        {
                            _state.DockedStationType = "";
                            _state.DockedStationEconomy = "";
                        }
                    }
                    else if (ReadJsonNullableBool(root, "Docked") == false || evt == "CarrierJump")
                    {
                        _state.StationName = "";
                        _state.DockedStationType = "";
                        _state.DockedStationEconomy = "";
                    }
                    ParseSystemFactionsAndPowerplay(root);
                    if (!isHistorical)
                        SyncCurrentSystemNote();
                    if (!string.IsNullOrWhiteSpace(_state.CurrentSystem))
                        _sessionVisitedSystems.Add(_state.CurrentSystem);
                    if (evt is "FSDJump" or "CarrierJump")
                    {
                        _inSrvJournal = false;
                        _state.LandedShipLatitude = null;
                        _state.LandedShipLongitude = null;
                        _state.LandedShipBodyName = "";
                        _state.ShipDismissedInOrbit = false;
                        if (TryGetJournalDouble(root, "JumpDist", out double jumpDist) && jumpDist > 0)
                            _sessionDistanceLy += jumpDist;
                        _state.JumpTargetSystem = "";
                        _state.JumpTargetStarClass = "";
                        _state.JumpTargetIsScoopable = false;
                        _state.JumpTargetIsHazardous = false;
                        _state.IsFsdSupercharged = false;
                        AddLocalizedJournalEntry(evt, "arrival", GetTs(), _state.CurrentSystem);
                    }
                    else if (evt == "Location" &&
                             ReadJsonNullableBool(root, "Landed") == true &&
                             TryGetJournalDouble(root, "Latitude", out double locLat) &&
                             TryGetJournalDouble(root, "Longitude", out double locLon))
                    {
                        _state.LandedShipLatitude = locLat;
                        _state.LandedShipLongitude = locLon;
                        _state.LandedShipBodyName = _state.BodyName;
                        _state.ShipDismissedInOrbit = false;
                    }
                    else if (evt == "Location" &&
                             ReadJsonNullableBool(root, "InSRV") != true &&
                             ReadJsonNullableBool(root, "Landed") != true)
                    {
                        _state.LandedShipLatitude = null;
                        _state.LandedShipLongitude = null;
                        _state.LandedShipBodyName = "";
                        _state.ShipDismissedInOrbit = false;
                    }
                    UpdateRouteFuelAnalysis();
                    _sessionStatsChanged = true;
                    break;

                case "DockingGranted":
                    if (TryGetJournalInt(root, "LandingPad", out int padNum) && padNum > 0)
                    {
                        _state.AssignedLandingPad = padNum;
                        _state.AssignedLandingStation = ReadJsonString(root, "StationName");
                        _state.AssignedLandingStationType = ReadJsonString(root, "StationType");
                    }
                    break;

                case "DockingCancelled":
                case "DockingTimeout":
                case "DockingDenied":
                    _state.AssignedLandingPad = null;
                    _state.AssignedLandingStation = "";
                    _state.AssignedLandingStationType = "";
                    break;

                case "Docked":
                    if (root.TryGetProperty("StationName", out var stProp) && stProp.ValueKind == JsonValueKind.String)
                        _state.StationName = stProp.GetString() ?? "";
                    _state.DockedStationType = ReadJsonString(root, "StationType");
                    _state.DockedStationEconomy = GetJournalText(root, "StationEconomy_Localised", "StationEconomy") ?? "";
                    _state.CurrentTarget = null;
                    _state.AssignedLandingPad = null;
                    _state.AssignedLandingStation = "";
                    _state.AssignedLandingStationType = "";
                    _state.LandedShipLatitude = null;
                    _state.LandedShipLongitude = null;
                    _state.LandedShipBodyName = "";
                    _state.ShipDismissedInOrbit = false;
                    AddLocalizedJournalEntry(evt, "docked", GetTs(), _state.StationName, _state.CurrentSystem);
                    break;

                case "MissionAccepted":
                case "MissionRedirected":
                case "MissionCompleted":
                case "MissionFailed":
                case "MissionAbandoned":
                case "MissionExpired":
                    if (evt == "MissionCompleted")
                    {
                        _sessionMissionsCompleted++;
                        _sessionStatsChanged = true;
                    }
                    string? missionName = GetJournalText(root, "Name_Localised", "LocalisedName", "Name", "MissionName");
                    AddLocalizedJournalEntry(evt, char.ToLowerInvariant(evt[0]) + evt[1..], GetTs(), missionName);
                    break;

                case "Undocked":
                    AddLocalizedJournalEntry(evt, "undocked", GetTs(), _state.StationName);
                    _state.StationName = "";
                    _state.DockedStationType = "";
                    _state.DockedStationEconomy = "";
                    _state.AssignedLandingPad = null;
                    _state.AssignedLandingStation = "";
                    _state.AssignedLandingStationType = "";
                    break;

                case "StartJump":
                    if (root.TryGetProperty("JumpType", out var jtProp) &&
                        jtProp.ValueKind == JsonValueKind.String &&
                        string.Equals(jtProp.GetString(), "Hyperspace", StringComparison.OrdinalIgnoreCase))
                    {
                        string targetSystem = ReadJsonString(root, "StarSystem");
                        string starClass = ReadJsonString(root, "StarClass");
                        _state.JumpTargetSystem = targetSystem;
                        _state.JumpTargetStarClass = starClass;
                        _state.JumpTargetIsScoopable = IsScoopableStarClass(starClass);
                        _state.JumpTargetIsHazardous = IsHazardousStarClass(starClass);
                        if (!string.IsNullOrWhiteSpace(targetSystem))
                            AddLocalizedJournalEntry(evt, "jump", GetTs(), targetSystem);
                    }
                    break;

                case "FSSDiscoveryScan":
                case "FSSAllBodiesFound":
                case "SAAScanComplete":
                case "ScanOrganic":
                case "CodexEntry":
                case "SellExplorationData":
                case "MultiSellExplorationData":
                    if (evt == "FSSDiscoveryScan" && TryGetJournalInt(root, "BodyCount", out int totalBodies))
                        _state.SystemTotalBodies = totalBodies;
                    else if (evt == "FSSAllBodiesFound")
                        _state.SystemAllBodiesFound = true;
                    else if (evt is "SellExplorationData" or "MultiSellExplorationData")
                        ApplyPartialCartographySale(evt, root);

                    if (evt != "ScanOrganic" ||
                        root.TryGetProperty("ScanType", out var scanType) &&
                        scanType.ValueKind == JsonValueKind.String &&
                        string.Equals(scanType.GetString(), "Analyse", StringComparison.OrdinalIgnoreCase))
                    {
                        var (summaryKey, summaryArguments) = BuildExplorationJournalSummary(evt, root);
                        AddLocalizedJournalEntry(evt, summaryKey, GetTs(), summaryArguments);
                    }
                    break;

                case "SellOrganicData":
                    ApplyPartialOrganicSale(root);
                    break;

                case "Died":
                    _unsoldCartographyByBody.Clear();
                    _state.UnsoldCartographyCredits = 0;
                    _unsoldExobiologyByKey.Clear();
                    _state.UnsoldExobiologyCredits = 0;
                    _activeExoSampleCoords.Clear();
                    ResetExoProjectionCache();
                    _state.ExobiologyTracker = null;
                    _state.CurrentTarget = null;
                    _state.CargoValueAtRiskCredits = 0;
                    _state.CockpitBreached = false;
                    _state.IsFsdSupercharged = false;
                    _state.LastProspectedAsteroid = null;
                    _state.ApproachBodyName = "";
                    _state.ApproachBodyGravityG = null;
                    _state.BodyName = "";
                    _state.StationName = "";
                    _state.DockedStationType = "";
                    _state.DockedStationEconomy = "";
                    _state.LandedShipLatitude = null;
                    _state.LandedShipLongitude = null;
                    _state.LandedShipBodyName = "";
                    _state.ShipDismissedInOrbit = false;
                    _inSrvJournal = false;
                    foreach (var key in _combatByFaction.Keys.ToList())
                        _combatByFaction[key] = (_combatByFaction[key].Kills, 0);
                    _combatChanged = true;
                    break;

                case "ApproachBody":
                    {
                        string approachBody = ReadJsonString(root, "Body");
                        string approachSys = ReadJsonString(root, "StarSystem");
                        if (string.IsNullOrWhiteSpace(approachSys))
                            approachSys = _state.CurrentSystem;

                        _state.ApproachBodyName = approachBody;
                        _state.ApproachBodyGravityG = null;
                        ExplorationBodyItem? matched = null;
                        if (TryFindExplorationBodyByName(approachSys, approachBody, out _, out var normMatched))
                        {
                            if (normMatched?.SurfaceGravity is not null)
                                matched = normMatched;
                        }
                        else if (!string.IsNullOrWhiteSpace(approachSys) &&
                                 _bodyKeysBySystem.TryGetValue(approachSys, out var sysKeys))
                        {
                            foreach (string key in sysKeys)
                            {
                                if (_explorationBodies.TryGetValue(key, out var item) &&
                                    string.Equals(item.BodyName, approachBody, StringComparison.OrdinalIgnoreCase) &&
                                    item.SurfaceGravity.HasValue)
                                {
                                    matched = item;
                                    break;
                                }
                            }
                        }
                        if (matched?.SurfaceGravity is double gravMs2)
                            _state.ApproachBodyGravityG = Math.Round(gravMs2 / 9.80665, 2);
                    }
                    break;

                case "LeaveBody":
                    _state.ApproachBodyName = "";
                    _state.ApproachBodyGravityG = null;
                    _state.BodyName = "";
                    _state.LandedShipLatitude = null;
                    _state.LandedShipLongitude = null;
                    _state.LandedShipBodyName = "";
                    _state.ShipDismissedInOrbit = false;
                    _activeExoSampleCoords.Clear();
                    ResetExoProjectionCache();
                    _state.ExobiologyTracker = null;
                    break;

                case "JetConeBoost":
                    _state.IsFsdSupercharged = true;
                    break;

                case "JetConeDamage":
                    {
                        string dmgModule = ReadJsonString(root, "Module");
                        if (dmgModule.Contains("hyperdrive", StringComparison.OrdinalIgnoreCase) &&
                            _state.FsdHealthPercent.HasValue)
                        {
                            _state.FsdHealthPercent = Math.Round(Math.Max(0, _state.FsdHealthPercent.Value - 1.5), 1);
                        }
                        if (UpdateModuleHealthBySlotOrItem(dmgModule, deltaPercent: -1.5))
                            SyncShipModulesToState();
                    }
                    break;

                case "AfmuRepairs":
                    {
                        string afmuModule = ReadJsonString(root, "Module");
                        if (TryGetJournalDouble(root, "Health", out double repairedHealth))
                        {
                            double pct = Math.Round(repairedHealth * 100.0, 1);
                            if (afmuModule.Contains("hyperdrive", StringComparison.OrdinalIgnoreCase))
                                _state.FsdHealthPercent = pct;
                            if (UpdateModuleHealthBySlotOrItem(afmuModule, exactHealthPercent: pct))
                                SyncShipModulesToState();
                        }
                    }
                    break;

                case "ShipLocker":
                    ApplyShipLockerJson(root);
                    break;

                case "EngineerProgress":
                    ParseEngineerProgress(root);
                    break;

                case "StoredModules":
                    ParseStoredModules(root, eventTimestamp);
                    break;

                case "StoredShips":
                    ParseStoredShips(root, eventTimestamp);
                    break;

                case "ProspectedAsteroid":
                    ParseProspectedAsteroid(root, GetTs(), eventTimestamp);
                    break;

                case "MiningRefined":
                    ParseMiningRefined(root, eventTimestamp);
                    break;

                case "ApproachSettlement":
                    RecordSurfaceEvent(evt, root, GetTs());
                    break;

                case "Touchdown":
                    {
                        bool playerControlled = ReadJsonNullableBool(root, "PlayerControlled") != false;
                        double? tdLat = TryGetJournalDouble(root, "Latitude", out double tla) && double.IsFinite(tla)
                            ? tla
                            : (playerControlled && _state.HasLatLong ? _state.Latitude : null);
                        double? tdLon = TryGetJournalDouble(root, "Longitude", out double tlo) && double.IsFinite(tlo)
                            ? tlo
                            : (playerControlled && _state.HasLatLong ? _state.Longitude : null);
                        if (tdLat.HasValue && tdLon.HasValue)
                        {
                            _state.LandedShipLatitude = tdLat;
                            _state.LandedShipLongitude = tdLon;
                        }
                        else if (!playerControlled)
                        {
                            _state.LandedShipLatitude = null;
                            _state.LandedShipLongitude = null;
                        }
                        _state.LandedShipBodyName = GetJournalRawText(root, "BodyName", "Body") ?? _state.BodyName;
                        _state.ShipDismissedInOrbit = false;
                    }
                    RecordSurfaceEvent(evt, root, GetTs());
                    break;

                case "Liftoff":
                    if (ReadJsonNullableBool(root, "PlayerControlled") == false)
                    {
                        _state.LandedShipLatitude = null;
                        _state.LandedShipLongitude = null;
                        _state.ShipDismissedInOrbit = true;
                    }
                    else
                    {
                        _state.LandedShipLatitude = null;
                        _state.LandedShipLongitude = null;
                        _state.LandedShipBodyName = "";
                        _state.ShipDismissedInOrbit = false;
                    }
                    RecordSurfaceEvent(evt, root, GetTs());
                    break;

                case "ShipTargeted":
                    ParseShipTargeted(root);
                    break;

                case "Bounty":
                case "FactionKillBond":
                case "CapShipBond":
                case "PVPKill":
                    RecordCombatKill(evt, root, eventTimestamp);
                    break;

                case "RedeemVoucher":
                    if (ReadJsonString(root, "Type") is var voucherType &&
                        (voucherType.Equals("bounty", StringComparison.OrdinalIgnoreCase) ||
                         voucherType.Equals("CombatBond", StringComparison.OrdinalIgnoreCase)))
                    {
                        bool usedBroker = TryGetJournalDouble(root, "BrokerPercentage", out double brokerPct) && brokerPct > 0;
                        if (root.TryGetProperty("Factions", out var factionsProp) &&
                            factionsProp.ValueKind == JsonValueKind.Array &&
                            factionsProp.GetArrayLength() > 0)
                        {
                            foreach (var fEntry in factionsProp.EnumerateArray())
                            {
                                string? factionName = GetJournalText(fEntry, "Faction");
                                if (string.IsNullOrWhiteSpace(factionName))
                                    continue;
                                if (_combatByFaction.TryGetValue(factionName, out var cur))
                                {
                                    long redeemed = !usedBroker && TryGetJournalLong(fEntry, "Amount", out long amt) && amt > 0
                                        ? Math.Max(0L, cur.Credits - amt)
                                        : 0L;
                                    _combatByFaction[factionName] = (cur.Kills, redeemed);
                                }
                            }
                        }
                        else if (GetJournalText(root, "Faction") is string singleFaction &&
                                 !string.IsNullOrWhiteSpace(singleFaction))
                        {
                            if (_combatByFaction.TryGetValue(singleFaction, out var cur))
                            {
                                long redeemed = !usedBroker && TryGetJournalLong(root, "Amount", out long amt) && amt > 0
                                    ? Math.Max(0L, cur.Credits - amt)
                                    : 0L;
                                _combatByFaction[singleFaction] = (cur.Kills, redeemed);
                            }
                        }
                        else
                        {
                            foreach (var key in _combatByFaction.Keys.ToList())
                                _combatByFaction[key] = (_combatByFaction[key].Kills, 0);
                        }
                        _combatChanged = true;
                    }
                    break;

                case "HullDamage":
                    // Ignore damage reported for fighters, SRVs, or NPC pilots; only the commander's own ship hull is tracked.
                    bool hullFromOtherCraft =
                        _inSrvJournal ||
                        _state.InSRV ||
                        (root.TryGetProperty("Fighter", out var fighterProp) && fighterProp.ValueKind == JsonValueKind.True) ||
                        (root.TryGetProperty("PlayerPilot", out var pilotProp) && pilotProp.ValueKind == JsonValueKind.False);
                    if (!hullFromOtherCraft && root.TryGetProperty("Health", out var hDmg) &&
                        hDmg.ValueKind == JsonValueKind.Number &&
                        hDmg.TryGetDouble(out double hDmgVal) &&
                        double.IsFinite(hDmgVal))
                    {
                        _state.HullHealth = Math.Round(hDmgVal * 100.0, 1);
                        _state.HasHullTelemetry = true;
                        AddLocalizedJournalEntry(evt, "hull", GetTs(), _state.HullHealth);
                    }
                    break;

                case "RepairAll":
                case "Resurrect":
                    _state.HullHealth = 100;
                    _state.HasHullTelemetry = true;
                    _state.CockpitBreached = false;
                    _state.FsdHealthPercent = 100;
                    if (evt == "Resurrect")
                    {
                        _inSrvJournal = false;
                        _state.CargoValueAtRiskCredits = 0;
                        _state.IsFsdSupercharged = false;
                        _state.LastProspectedAsteroid = null;
                        _state.ApproachBodyName = "";
                        _state.ApproachBodyGravityG = null;
                        _state.DockedStationType = "";
                        _state.DockedStationEconomy = "";
                        _state.LandedShipLatitude = null;
                        _state.LandedShipLongitude = null;
                        _state.LandedShipBodyName = "";
                        _state.ShipDismissedInOrbit = false;
                    }
                    if (_shipModulesBySlot.Count > 0)
                    {
                        foreach (var mod in _shipModulesBySlot.Values)
                            mod.HealthPercent = 100;
                        SyncShipModulesToState();
                    }
                    break;

                case "Repair":
                    {
                        if (JournalEventHelpers.IsLifeSupportRepair(root))
                            _state.CockpitBreached = false;

                        bool anyModuleChanged = false;
                        void ApplyRepairTarget(string target)
                        {
                            if (string.IsNullOrWhiteSpace(target))
                                return;
                            if (string.Equals(target, "All", StringComparison.OrdinalIgnoreCase))
                            {
                                _state.HullHealth = 100;
                                _state.HasHullTelemetry = true;
                                _state.CockpitBreached = false;
                                _state.FsdHealthPercent = 100;
                                if (_shipModulesBySlot.Count > 0)
                                {
                                    foreach (var mod in _shipModulesBySlot.Values)
                                        mod.HealthPercent = 100;
                                    anyModuleChanged = true;
                                }
                                return;
                            }
                            if (string.Equals(target, "Hull", StringComparison.OrdinalIgnoreCase))
                            {
                                _state.HullHealth = 100;
                                _state.HasHullTelemetry = true;
                                return;
                            }
                            if (target.Contains("hyperdrive", StringComparison.OrdinalIgnoreCase))
                                _state.FsdHealthPercent = 100;
                            if (UpdateModuleHealthBySlotOrItem(target, exactHealthPercent: 100))
                                anyModuleChanged = true;
                        }

                        if (root.TryGetProperty("Items", out var itemsProp) && itemsProp.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var entry in itemsProp.EnumerateArray())
                            {
                                if (entry.ValueKind == JsonValueKind.String)
                                    ApplyRepairTarget(entry.GetString() ?? "");
                            }
                        }

                        string repItem = ReadJsonString(root, "Item");
                        string repMod = ReadJsonString(root, "Module");
                        if (!string.IsNullOrWhiteSpace(repMod))
                            ApplyRepairTarget(repMod);
                        else if (!string.IsNullOrWhiteSpace(repItem))
                            ApplyRepairTarget(repItem);

                        if (anyModuleChanged)
                            SyncShipModulesToState();
                    }
                    break;

                case "CockpitBreached":
                    _state.CockpitBreached = true;
                    break;

                case "CommunityGoal":
                    ApplyCommunityGoalJournalEvent(root);
                    break;

                case "MarketBuy":
                    {
                        long totalCost = TryGetJournalLong(root, "TotalCost", out long tc) && tc > 0
                            ? tc
                            : (TryGetJournalLong(root, "BuyPrice", out long bp) && TryGetJournalInt(root, "Count", out int buyCount)
                                ? JournalEventHelpers.SaturatingMultiply(bp, buyCount)
                                : 0);
                        if (totalCost > 0)
                            _state.CargoValueAtRiskCredits = JournalEventHelpers.SaturatingAdd(_state.CargoValueAtRiskCredits, totalCost, 0, 0);
                    }
                    break;

                case "MarketSell":
                    {
                        long totalSale = TryGetJournalLong(root, "TotalSale", out long tsVal) && tsVal > 0
                            ? tsVal
                            : (TryGetJournalLong(root, "SellPrice", out long sp) && TryGetJournalInt(root, "Count", out int sellCount)
                                ? JournalEventHelpers.SaturatingMultiply(sp, sellCount)
                                : 0);
                        if (totalSale > 0)
                            _state.CargoValueAtRiskCredits = Math.Max(0L, _state.CargoValueAtRiskCredits - totalSale);
                    }
                    break;

                case "ShieldState":
                    if (root.TryGetProperty("ShieldsUp", out var shUp) &&
                        shUp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        bool up = shUp.GetBoolean();
                        _state.RawFlags = up
                            ? _state.RawFlags | (uint)EliteStatusFlags.ShieldsUp
                            : _state.RawFlags & ~(uint)EliteStatusFlags.ShieldsUp;
                        _state.HasShieldTelemetry = true;
                        AddLocalizedJournalEntry(evt, up ? "shieldsUp" : "shieldsDown", GetTs());
                    }
                    break;
            }

            if (CarrierJournal.Apply(_state, evt, root, updateCache: !isReplay) && !isReplay)
            {
                DateTimeOffset eventUtc = eventTimestamp.ToUniversalTime();
                if (!_state.LastCarrierJournalUtc.HasValue || eventUtc >= _state.LastCarrierJournalUtc.Value)
                    _state.LastCarrierJournalUtc = eventUtc;
            }
            if (!isReplay && !IsJournalEventHandled(evt, root) && ReadConfig(static c => c.CaptureUnhandledEvents))
                _callbacks.RecordUnhandledMessage("Journal", evt, GetTs(), line, occurrenceKey);

            _stateDirty = true;
            if (isHistorical)
            {
                if (evt == "LoadGame")
                    _deferredStartupLoadGame = new GameJournalEvent(evt, eventTimestamp, root.Clone(), IsHistorical: true);
                else if (evt is "Location" or "FSDJump" or "CarrierJump")
                    _deferredStartupSystemEvent = new GameJournalEvent(evt, eventTimestamp, root.Clone(), IsHistorical: true);

                if (flushBatch)
                {
                    FlushPendingJournalBatch();
                    _callbacks.SyncPublishedSnapshot(_state.Snapshot());
                    var (lg, sysEvt) = ConsumeDeferredStartupEvents();
                    if (lg is not null) _callbacks.PublishJournalEvent(lg);
                    if (sysEvt is not null) _callbacks.PublishJournalEvent(sysEvt);
                }
            }
            else
            {
                if (!deferLiveFlush)
                {
                    FlushPendingJournalBatch();
                    _callbacks.SyncPublishedSnapshot(_state.Snapshot());
                }
                _callbacks.PublishJournalEvent(new GameJournalEvent(evt, eventTimestamp, root.Clone(), IsHistorical: false, IsReplay: isReplay));
            }
        }
        catch
        {
            // Ignore malformed line
        }
    }

    private void UpdateCommanderProfile(string eventType, JsonElement data)
    {
        if (eventType is not ("Rank" or "Progress" or "Reputation" or "Statistics"))
            return;

        string categoryDisplay = eventType switch
        {
            "Rank" => "Rango",
            "Progress" => "Progreso",
            "Reputation" => "Reputación",
            _ => "Estadísticas"
        };
        var values = _state.CommanderProfile
            .Where(item => !string.Equals(item.Category, categoryDisplay, StringComparison.Ordinal))
            .ToList();
        if (eventType == "Statistics")
        {
            int statsAdded = 0;
            foreach (var category in data.EnumerateObject())
            {
                if (category.Name is not ("event" or "timestamp"))
                {
                    AddProfileValues(values, categoryDisplay, category.Name, category.Value, ref statsAdded, maxStatistics: 250);
                    if (statsAdded >= 250)
                        break;
                }
            }
        }
        else
        {
            foreach (var property in data.EnumerateObject())
            {
                if (property.Name is "event" or "timestamp")
                    continue;
                values.Add(new ProfileValueItem
                {
                    Category = categoryDisplay,
                    CategoryKey = eventType,
                    Name = property.Name,
                    Value = JsonValueToDisplayString(property.Value),
                    IsNumber = property.Value.ValueKind == JsonValueKind.Number,
                    BooleanValue = property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False ? property.Value.GetBoolean() : null
                });
            }
        }

        _state.CommanderProfile = values;
    }

    private static void AddProfileValues(
        List<ProfileValueItem> values,
        string category,
        string path,
        JsonElement value,
        ref int statsAdded,
        int maxStatistics)
    {
        if (statsAdded >= maxStatistics)
            return;

        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                AddProfileValues(values, category, $"{path} / {property.Name}", property.Value, ref statsAdded, maxStatistics);
                if (statsAdded >= maxStatistics)
                    return;
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (var item in value.EnumerateArray())
            {
                AddProfileValues(values, category, $"{path} [{index++}]", item, ref statsAdded, maxStatistics);
                if (statsAdded >= maxStatistics)
                    return;
            }
        }
        else
        {
            values.Add(new ProfileValueItem
            {
                Category = category,
                CategoryKey = "Statistics",
                Name = path,
                Value = JsonValueToDisplayString(value),
                IsNumber = value.ValueKind == JsonValueKind.Number,
                BooleanValue = value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null
            });
            statsAdded++;
        }
    }

    private static string JsonValueToDisplayString(JsonElement value) =>
        value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.ToString(),
            JsonValueKind.True => "Sí",
            JsonValueKind.False => "No",
            JsonValueKind.Null => "",
            _ => ""
        };

    private void UpdateBackpackState(string eventType, JsonElement data)
    {
        if (eventType == "Backpack")
        {
            ApplyBackpackJson(data);
            return;
        }

        if (eventType != "BackpackChange")
            return;

        var changed = new Dictionary<string, BackpackItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _state.BackpackInventory)
        {
            string key = $"{item.Type}:{item.Name}";
            if (changed.TryGetValue(key, out var existing))
                existing.Count = (int)Math.Clamp((long)existing.Count + Math.Max(0, item.Count), 0L, int.MaxValue);
            else
                changed[key] = item.Snapshot();
        }
        ApplyBackpackChange(changed, data, "Added", 1);
        ApplyBackpackChange(changed, data, "Removed", -1);
        _state.BackpackInventory = changed.Values
            .Where(item => item.Count > 0)
            .OrderBy(item => item.Type, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static void AppendBackpackItems(List<BackpackItem> items, JsonElement data, string category)
    {
        if (!data.TryGetProperty(category, out var entries) || entries.ValueKind != JsonValueKind.Array)
            return;

        foreach (var entry in entries.EnumerateArray())
        {
            string name = GetJournalRawText(entry, "Name") ?? "";
            if (string.IsNullOrWhiteSpace(name))
                continue;
            items.Add(new BackpackItem
            {
                Name = name,
                DisplayName = GetJournalText(entry, "Name_Localised", "Name") ?? name,
                Type = category,
                Count = TryGetJournalInt(entry, "Count", out int count) ? count : 0
            });
        }
    }

    private static void ApplyBackpackChange(
        Dictionary<string, BackpackItem> items,
        JsonElement data,
        string propertyName,
        int direction)
    {
        if (!data.TryGetProperty(propertyName, out var entries) || entries.ValueKind != JsonValueKind.Array)
            return;

        string fallbackType = NormalizeBackpackCategory(GetJournalRawText(data, "Type") ?? "");
        foreach (var entry in entries.EnumerateArray())
        {
            string name = GetJournalRawText(entry, "Name") ?? "";
            if (string.IsNullOrWhiteSpace(name))
                continue;

            string rawEntryType = GetJournalRawText(entry, "Type") ?? "";
            string type = string.IsNullOrWhiteSpace(rawEntryType) ? fallbackType : NormalizeBackpackCategory(rawEntryType);
            string key = $"{type}:{name}";
            int count = 1;
            if (TryGetJournalInt(entry, "Count", out int parsedCount))
            {
                if (parsedCount <= 0)
                    continue;
                count = parsedCount;
            }
            if (!items.TryGetValue(key, out var existing))
            {
                existing = new BackpackItem
                {
                    Name = name,
                    DisplayName = GetJournalText(entry, "Name_Localised", "Name") ?? name,
                    Type = type
                };
                items[key] = existing;
            }
            existing.Count = (int)Math.Clamp((long)existing.Count + (long)direction * count, 0L, int.MaxValue);
        }
    }

    private static string NormalizeBackpackCategory(string rawType) =>
        rawType.Trim().ToLowerInvariant() switch
        {
            "item" or "items" => "Items",
            "component" or "components" => "Components",
            "consumable" or "consumables" => "Consumables",
            "data" => "Data",
            _ => rawType.Trim()
        };

    private void UpdateColonisationState(string eventType, JsonElement data)
    {
        if (eventType == "ColonisationConstructionDepot")
        {
            var next = _state.Colonisation.Snapshot();
            next.MarketId = TryGetJournalLong(data, "MarketID", out long marketId)
                ? marketId : next.MarketId;
            next.ConstructionProgress = TryGetStatusDouble(data, "ConstructionProgress")
                ?? next.ConstructionProgress;
            next.ConstructionComplete = ReadJsonNullableBool(data, "ConstructionComplete")
                ?? next.ConstructionComplete;
            next.ConstructionFailed = ReadJsonNullableBool(data, "ConstructionFailed")
                ?? next.ConstructionFailed;
            if (next.ConstructionComplete == true || next.ConstructionFailed == true)
            {
                next.Resources = new List<ColonisationResourceItem>();
            }
            else if (data.TryGetProperty("ResourcesRequired", out var resources) && resources.ValueKind == JsonValueKind.Array)
            {
                next.Resources = resources.EnumerateArray().Select(resource => new ColonisationResourceItem
                {
                    Name = GetJournalRawText(resource, "Name") ?? "",
                    DisplayName = GetJournalText(resource, "Name_Localised", "Name") ?? "",
                    RequiredAmount = TryGetJournalLong(resource, "RequiredAmount", out long required) ? required : 0,
                    ProvidedAmount = TryGetJournalLong(resource, "ProvidedAmount", out long provided) ? provided : 0,
                    Payment = TryGetJournalLong(resource, "Payment", out long payment) ? payment : 0
                }).ToList();
            }
            next.Timestamp = _timeProvider.GetUtcNow();
            _state.Colonisation = next;
            SyncMarketColonisationNeeds();
        }
        else if (eventType == "ColonisationContribution")
        {
            if (TryGetJournalLong(data, "MarketID", out long contribMarketId) &&
                _state.Colonisation.MarketId.HasValue &&
                contribMarketId != _state.Colonisation.MarketId.Value)
                return;

            if (!data.TryGetProperty("Contributions", out var contributions) ||
                contributions.ValueKind != JsonValueKind.Array)
                return;

            var next = _state.Colonisation.Snapshot();
            foreach (var contribution in contributions.EnumerateArray())
            {
                string? name = GetJournalRawText(contribution, "Name");
                if (name == null || !TryGetJournalLong(contribution, "Amount", out long amount))
                    continue;
                string localised = GetJournalText(contribution, "Name_Localised", "Name") ?? name;
                var resource = next.Resources.FirstOrDefault(item =>
                    CommodityMatches(item.Name, item.DisplayName, name, localised));
                if (resource != null)
                    resource.ProvidedAmount = Math.Min(
                        resource.RequiredAmount,
                        JournalEventHelpers.SaturatingAdd(resource.ProvidedAmount, amount, 0, 0));
            }
            next.Timestamp = _timeProvider.GetUtcNow();
            _state.Colonisation = next;
            SyncMarketColonisationNeeds();
        }
    }

    private void AddLocalizedJournalEntry(string eventType, string key, string? timestamp, params object?[] arguments)
    {
        var entry = new JournalEntryItem
        {
            Timestamp = timestamp ?? _timeProvider.GetLocalNow().ToString("HH:mm:ss"),
            EventType = eventType,
            SummaryKey = key,
            SummaryArguments = arguments
        };
        entry.Summary = JournalTranslations.Summary(entry, ReadInterfaceLanguage());
        var current = _state.RecentEvents;
        int keep = Math.Min(current.Count, 49);
        var next = new List<JournalEntryItem>(keep + 1) { entry };
        for (int i = 0; i < keep; i++)
            next.Add(current[i]);
        _state.RecentEvents = next;
    }

    private void ApplyPartialCartographySale(string eventType, JsonElement root)
    {
        HashSet<string>? soldSystems = null;
        if (eventType is "SellExplorationData" or "MultiSellExplorationData")
        {
            if (root.TryGetProperty("Systems", out var systemsProp) &&
                systemsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in systemsProp.EnumerateArray())
                {
                    if (s.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(s.GetString()))
                        (soldSystems ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(s.GetString()!.Trim());
                }
            }
            if (eventType == "MultiSellExplorationData" &&
                root.TryGetProperty("Discovered", out var discProp) &&
                discProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in discProp.EnumerateArray())
                {
                    string? sys = d.ValueKind == JsonValueKind.Object
                        ? GetJournalRawText(d, "SystemName", "StarSystem")
                        : (d.ValueKind == JsonValueKind.String ? d.GetString() : null);
                    if (!string.IsNullOrWhiteSpace(sys))
                        (soldSystems ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(sys.Trim());
                }
            }
        }

        if (soldSystems is null || soldSystems.Count == 0)
        {
            _unsoldCartographyByBody.Clear();
            _state.UnsoldCartographyCredits = 0;
            return;
        }

        List<string>? toRemove = null;
        foreach (var kv in _unsoldCartographyByBody)
        {
            if (soldSystems.Contains(kv.Value.SystemName))
                (toRemove ??= new List<string>()).Add(kv.Key);
        }
        if (toRemove is not null)
        {
            foreach (string key in toRemove)
                _unsoldCartographyByBody.Remove(key);
        }
        _state.UnsoldCartographyCredits = _unsoldCartographyByBody.Values.Aggregate(0L, static (acc, v) => JournalEventHelpers.SaturatingAdd(acc, v.Credits, 0, 0));
    }

    private void ApplyPartialOrganicSale(JsonElement root)
    {
        if (!root.TryGetProperty("BioData", out var bioProp) ||
            bioProp.ValueKind != JsonValueKind.Array ||
            bioProp.GetArrayLength() == 0)
        {
            _unsoldExobiologyByKey.Clear();
            _state.UnsoldExobiologyCredits = 0;
            return;
        }

        foreach (var bio in bioProp.EnumerateArray())
        {
            string? soldSpecies = GetJournalRawText(bio, "Species", "Genus");
            if (string.IsNullOrWhiteSpace(soldSpecies))
                continue;
            string? matchKey = _unsoldExobiologyByKey
                .FirstOrDefault(kv => string.Equals(kv.Value.RawSpecies, soldSpecies, StringComparison.OrdinalIgnoreCase))
                .Key;
            if (matchKey is not null)
                _unsoldExobiologyByKey.Remove(matchKey);
        }
        _state.UnsoldExobiologyCredits = _unsoldExobiologyByKey.Values.Aggregate(0L, static (acc, v) => JournalEventHelpers.SaturatingAdd(acc, v.Credits, 0, 0));
    }

    private bool UpdateModuleHealthBySlotOrItem(
        string moduleRaw,
        double? deltaPercent = null,
        double? exactHealthPercent = null)
    {
        if (string.IsNullOrWhiteSpace(moduleRaw) || _shipModulesBySlot.Count == 0)
            return false;

        string clean = moduleRaw.Trim();
        if (clean.StartsWith('$'))
            clean = clean[1..];
        if (clean.EndsWith("_name;", StringComparison.OrdinalIgnoreCase))
            clean = clean[..^6];
        if (string.IsNullOrWhiteSpace(clean))
            return false;

        bool updated = false;
        foreach (var mod in _shipModulesBySlot.Values)
        {
            if (string.Equals(mod.Slot, clean, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mod.Item, clean, StringComparison.OrdinalIgnoreCase) ||
                mod.Item.Contains(clean, StringComparison.OrdinalIgnoreCase))
            {
                double nextHealth = exactHealthPercent ?? (mod.HealthPercent + (deltaPercent ?? 0));
                mod.HealthPercent = Math.Clamp(Math.Round(nextHealth, 1), 0, 100);
                updated = true;
            }
        }
        return updated;
    }

    private void UpdateRouteFuelAnalysis()
    {
        var route = _state.NavRoute;
        if (route.Count == 0)
        {
            _state.JumpsToNextFuelStar = null;
            _state.RouteHasNoFuelStar = false;
            return;
        }

        int currentIdx = -1;
        if (!string.IsNullOrWhiteSpace(_state.CurrentSystem))
        {
            for (int i = 0; i < route.Count; i++)
            {
                if (string.Equals(route[i].StarSystem, _state.CurrentSystem, StringComparison.OrdinalIgnoreCase))
                {
                    currentIdx = i;
                    break;
                }
            }
        }
        else
        {
            for (int i = 0; i < route.Count; i++)
            {
                if (route[i].IsCurrentSystem)
                {
                    currentIdx = i;
                    break;
                }
            }
        }

        bool flagsNeedSync = false;
        for (int i = 0; i < route.Count; i++)
        {
            if (route[i].IsCurrentSystem != (i == currentIdx))
            {
                flagsNeedSync = true;
                break;
            }
        }

        if (flagsNeedSync)
        {
            var nextRoute = new List<RouteWaypoint>(route.Count);
            for (int i = 0; i < route.Count; i++)
            {
                var wp = route[i].Snapshot();
                wp.IsCurrentSystem = (i == currentIdx);
                nextRoute.Add(wp);
            }
            route = nextRoute;
            _state.NavRoute = route;
        }

        int startIdx = currentIdx >= 0 ? currentIdx + 1 : 0;
        if (startIdx >= route.Count)
        {
            _state.JumpsToNextFuelStar = null;
            _state.RouteHasNoFuelStar = false;
            return;
        }

        int jumps = 1;
        for (int i = startIdx; i < route.Count; i++, jumps++)
        {
            if (route[i].IsFuelStar)
            {
                _state.JumpsToNextFuelStar = jumps;
                _state.RouteHasNoFuelStar = false;
                return;
            }
        }

        _state.JumpsToNextFuelStar = null;
        _state.RouteHasNoFuelStar = true;
    }

    public static bool IsScoopableStarClass(string? starClass)
    {
        if (string.IsNullOrWhiteSpace(starClass))
            return false;
        string s = starClass.Trim();
        int underscore = s.IndexOf('_');
        if (underscore > 0)
            s = s[..underscore];
        return s.Length == 1 && char.ToUpperInvariant(s[0]) is 'O' or 'B' or 'A' or 'F' or 'G' or 'K' or 'M';
    }

    public static bool IsHazardousStarClass(string? starClass)
    {
        if (string.IsNullOrWhiteSpace(starClass))
            return false;
        string s = starClass.Trim();
        return s.Equals("N", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("H", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("D", StringComparison.OrdinalIgnoreCase);
    }

    private void ParseEngineerProgress(JsonElement data)
    {
        void UpsertEngineer(JsonElement entry)
        {
            string name = GetJournalText(entry, "Engineer") ?? "";
            if (string.IsNullOrWhiteSpace(name))
                return;

            _engineersByName.TryGetValue(name, out var existing);
            string progress = GetJournalText(entry, "Progress") ?? existing?.Progress ?? "";
            int? rank = TryGetJournalInt(entry, "Rank", out int r) ? r : existing?.Rank;
            int? rankProgress = TryGetJournalInt(entry, "RankProgress", out int rp) ? rp : (rank.HasValue && rank != existing?.Rank ? null : existing?.RankProgress);
            _engineersByName[name] = new EngineerProgressItem
            {
                Name = name,
                Progress = progress,
                Rank = rank,
                RankProgress = rankProgress
            };
        }

        if (data.TryGetProperty("Engineers", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in list.EnumerateArray())
                UpsertEngineer(entry);
        }
        else
        {
            UpsertEngineer(data);
        }

        _state.Engineers = _engineersByName.Values
            .OrderByDescending(static e => e.Rank ?? -1)
            .ThenBy(static e => e.Progress, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(static e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(static e => e.Snapshot())
            .ToList();
    }

    private void ParseStoredModules(JsonElement root, DateTimeOffset eventTimestamp)
    {
        if (!root.TryGetProperty("Items", out var itemsProp) || itemsProp.ValueKind != JsonValueKind.Array)
            return;

        string rootSystem = GetJournalRawText(root, "StarSystem") ?? "";
        string rootStation = GetJournalRawText(root, "StationName") ?? "";
        string lang = ReadInterfaceLanguage();
        var parsed = new List<StoredModuleItem>();

        foreach (var entry in itemsProp.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                continue;

            string rawName = GetJournalRawText(entry, "Name") ?? "";
            if (string.IsNullOrWhiteSpace(rawName))
                continue;

            string? display = GetJournalText(entry, "Name_Localised");
            if (string.IsNullOrWhiteSpace(display))
                display = ModuleDisplayCatalog.Format(rawName, lang);

            string sys = GetJournalRawText(entry, "StarSystem") ?? "";
            string sta = GetJournalRawText(entry, "StationName") ?? "";
            if (string.IsNullOrWhiteSpace(sta) &&
                !string.IsNullOrWhiteSpace(rootStation) &&
                string.Equals(sys, rootSystem, StringComparison.OrdinalIgnoreCase))
            {
                sta = rootStation;
            }

            string modBp = GetJournalText(entry, "EngineerModifications") ?? "";
            int modLevel = TryGetJournalInt(entry, "Level", out int lvl) ? lvl : 0;
            string engSummary = !string.IsNullOrWhiteSpace(modBp)
                ? (modLevel > 0 ? $"{modBp} G{modLevel}" : modBp)
                : "";

            long buyPrice = TryGetJournalLong(entry, "BuyPrice", out long bp) ? Math.Max(0, bp) : 0;
            long transferCost = TryGetJournalLong(entry, "TransferCost", out long tc) ? Math.Max(0, tc) : 0;
            int transferTime = TryGetJournalInt(entry, "TransferTime", out int tt) ? Math.Max(0, tt) : 0;
            int storageSlot = TryGetJournalInt(entry, "StorageSlot", out int slotNum) ? Math.Max(0, slotNum) : 0;
            bool inTransit = ReadJsonNullableBool(entry, "InTransit") == true;
            bool hot = ReadJsonNullableBool(entry, "Hot") == true;

            parsed.Add(new StoredModuleItem
            {
                Name = rawName,
                DisplayName = display,
                StarSystem = string.IsNullOrWhiteSpace(sys) ? (inTransit ? "In Transit" : "---") : sys,
                StationName = string.IsNullOrWhiteSpace(sta) ? "—" : sta,
                BuyPrice = buyPrice,
                Engineering = engSummary,
                StorageSlot = storageSlot,
                TransferCost = transferCost,
                TransferTimeSeconds = transferTime,
                InTransit = inTransit,
                Hot = hot,
                EngineerBlueprint = modBp,
                EngineerLevel = modLevel
            });
        }

        _state.StoredModules = parsed
            .OrderBy(static m => m.StarSystem, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(static m => m.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        _state.LastStoredModulesJournalUtc = eventTimestamp.ToUniversalTime();
    }

    private void ParseStoredShips(JsonElement root, DateTimeOffset eventTimestamp)
    {
        bool hasShipsHere = root.TryGetProperty("ShipsHere", out var shipsHereProp) &&
            shipsHereProp.ValueKind == JsonValueKind.Array;
        bool hasShipsRemote = root.TryGetProperty("ShipsRemote", out var shipsRemoteProp) &&
            shipsRemoteProp.ValueKind == JsonValueKind.Array;
        if (!hasShipsHere && !hasShipsRemote)
            return;

        string rootSystem = GetJournalRawText(root, "StarSystem") ?? _state.CurrentSystem ?? "";
        string rootStation = GetJournalRawText(root, "StationName") ?? _state.StationName ?? "";
        var parsed = new List<StoredShipItem>();

        if (hasShipsHere)
        {
            foreach (var entry in shipsHereProp.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    continue;

                string shipType = GetJournalText(entry, "ShipType_Localised", "ShipType") ?? "";
                if (string.IsNullOrWhiteSpace(shipType))
                    continue;

                parsed.Add(new StoredShipItem
                {
                    Id = TryGetJournalLong(entry, "ShipID", out long sid) ? sid : 0,
                    ShipType = shipType,
                    ShipName = GetJournalRawText(entry, "Name") ?? "",
                    StarSystem = string.IsNullOrWhiteSpace(rootSystem) ? "---" : rootSystem,
                    StationName = string.IsNullOrWhiteSpace(rootStation) ? "—" : rootStation,
                    Value = TryGetJournalLong(entry, "Value", out long val) ? Math.Max(0, val) : 0
                });
            }
        }

        if (hasShipsRemote)
        {
            foreach (var entry in shipsRemoteProp.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    continue;

                string shipType = GetJournalText(entry, "ShipType_Localised", "ShipType") ?? "";
                if (string.IsNullOrWhiteSpace(shipType))
                    continue;

                bool inTransit = ReadJsonNullableBool(entry, "InTransit") == true;
                string sys = GetJournalRawText(entry, "StarSystem") ?? "";
                string sta = GetJournalRawText(entry, "StationName") ?? "";

                parsed.Add(new StoredShipItem
                {
                    Id = TryGetJournalLong(entry, "ShipID", out long sid) ? sid : 0,
                    ShipType = shipType,
                    ShipName = GetJournalRawText(entry, "Name") ?? "",
                    StarSystem = string.IsNullOrWhiteSpace(sys) ? (inTransit ? "In Transit" : "---") : sys,
                    StationName = string.IsNullOrWhiteSpace(sta) ? (inTransit ? "In Transit" : "—") : sta,
                    Value = TryGetJournalLong(entry, "Value", out long val) ? Math.Max(0, val) : 0
                });
            }
        }

        _state.StoredShips = parsed
            .OrderBy(static s => s.StarSystem, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(static s => s.ShipType, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(static s => s.ShipName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        _state.LastStoredShipsJournalUtc = eventTimestamp.ToUniversalTime();
    }

    private void SyncShipModulesToState()
    {
        _state.ShipModules = _shipModulesBySlot.Values
            .OrderBy(static m => m.Priority)
            .ThenBy(static m => m.Slot, StringComparer.OrdinalIgnoreCase)
            .Select(static m => m.Snapshot())
            .ToList();
    }

    private static double ResolveGuardianFsdBoosterBonus(string rawItem)
    {
        if (rawItem.Contains("size5", StringComparison.OrdinalIgnoreCase)) return 10.5;
        if (rawItem.Contains("size4", StringComparison.OrdinalIgnoreCase)) return 9.25;
        if (rawItem.Contains("size3", StringComparison.OrdinalIgnoreCase)) return 7.75;
        if (rawItem.Contains("size2", StringComparison.OrdinalIgnoreCase)) return 6.0;
        if (rawItem.Contains("size1", StringComparison.OrdinalIgnoreCase)) return 4.0;
        return 0.0;
    }

    private static double? ReadFsdMaxFuelModifier(JsonElement module)
    {
        if (!module.TryGetProperty("Engineering", out var eng) || eng.ValueKind != JsonValueKind.Object)
            return null;
        if (!eng.TryGetProperty("Modifiers", out var mods) || mods.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var mod in mods.EnumerateArray())
        {
            string label = ReadJsonString(mod, "Label");
            if (string.Equals(label, "MaxFuelPerJump", StringComparison.OrdinalIgnoreCase) &&
                TryGetJournalDouble(mod, "Value", out double val) && val > 0)
            {
                return val;
            }
        }
        return null;
    }

    private void ParseProspectedAsteroid(JsonElement data, string ts, DateTimeOffset eventTimestamp)
    {
        var materials = new List<ProspectedMaterialItem>();
        if (data.TryGetProperty("Materials", out var mats) && mats.ValueKind == JsonValueKind.Array)
        {
            foreach (var mat in mats.EnumerateArray())
            {
                string name = GetJournalText(mat, "Name_Localised", "Name") ?? "";
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                double prop = TryGetJournalDouble(mat, "Proportion", out double p) ? Math.Round(p, 1) : 0;
                materials.Add(new ProspectedMaterialItem { Name = name, Proportion = prop });
            }
        }

        _asteroidsProspected++;
        _miningSessionStartedUtc ??= eventTimestamp.ToUniversalTime();
        _state.LastProspectedAsteroid = new ProspectedAsteroidState
        {
            Timestamp = ts,
            Content = GetJournalText(data, "Content_Localised", "Content") ?? "",
            MotherlodeMaterial = GetJournalText(data, "MotherlodeMaterial_Localised", "MotherlodeMaterial") ?? "",
            Remaining = TryGetJournalDouble(data, "Remaining", out double rem) ? Math.Round(rem, 1) : 100,
            Materials = materials.OrderByDescending(static m => m.Proportion).ToList()
        };
        _miningChanged = true;
    }

    private void ParseMiningRefined(JsonElement data, DateTimeOffset eventTimestamp)
    {
        string mineral = GetJournalText(data, "Type_Localised", "Type") ?? "";
        if (string.IsNullOrWhiteSpace(mineral))
            return;

        _miningSessionStartedUtc ??= eventTimestamp.ToUniversalTime();
        _miningRefinedByMineral[mineral] = _miningRefinedByMineral.TryGetValue(mineral, out int current) ? current + 1 : 1;
        _miningChanged = true;
    }

    private void SyncMiningSessionToState()
    {
        int totalTons = _miningRefinedByMineral.Values.Sum();
        double tonsPerHour = 0;
        if (_miningSessionStartedUtc.HasValue && totalTons > 0)
        {
            double elapsedHours = Math.Max(1.0 / 60.0, (_timeProvider.GetUtcNow() - _miningSessionStartedUtc.Value).TotalHours);
            tonsPerHour = Math.Round(totalTons / elapsedHours, 1);
        }

        _state.MiningSession = new MiningSessionState
        {
            StartedAtUtc = _miningSessionStartedUtc,
            TotalRefinedTons = totalTons,
            AsteroidsProspected = _asteroidsProspected,
            TonsPerHour = tonsPerHour,
            RefinedByMineral = _miningRefinedByMineral
                .OrderByDescending(static kv => kv.Value)
                .ThenBy(static kv => kv.Key, StringComparer.CurrentCultureIgnoreCase)
                .Select(static kv => new MiningRefinedItem { Mineral = kv.Key, Tons = kv.Value })
                .ToList()
        };
    }

    public void ResetMiningSession()
    {
        _miningRefinedByMineral.Clear();
        _miningSessionStartedUtc = null;
        _asteroidsProspected = 0;
        _state.LastProspectedAsteroid = null;
        _state.MiningSession = new MiningSessionState();
    }

    private void RecordSurfaceEvent(string eventType, JsonElement data, string ts)
    {
        string bodyName = GetJournalText(data, "BodyName") ?? _state.BodyName;
        string details = eventType switch
        {
            "ApproachSettlement" => GetJournalText(data, "Name_Localised", "Name") ?? "",
            "Touchdown" or "Liftoff" => GetJournalText(data, "NearestDestination_Localised", "NearestDestination") ?? bodyName,
            _ => ""
        };
        double? lat = TryGetJournalDouble(data, "Latitude", out double la) ? Math.Round(la, 4) : (_state.HasLatLong ? _state.Latitude : null);
        double? lon = TryGetJournalDouble(data, "Longitude", out double lo) ? Math.Round(lo, 4) : (_state.HasLatLong ? _state.Longitude : null);

        var entry = new SurfaceEventItem
        {
            Timestamp = ts,
            EventType = eventType,
            BodyName = bodyName,
            Details = details,
            Latitude = lat,
            Longitude = lon
        };
        var current = _state.RecentSurfaceEvents;
        int keep = Math.Min(current.Count, 29);
        var next = new List<SurfaceEventItem>(keep + 1) { entry };
        for (int i = 0; i < keep; i++)
            next.Add(current[i]);
        _state.RecentSurfaceEvents = next;
    }

    private void ParseShipTargeted(JsonElement data)
    {
        bool targetLocked = ReadJsonNullableBool(data, "TargetLocked") ?? false;
        if (!targetLocked)
        {
            _state.CurrentTarget = null;
            return;
        }

        int scanStage = TryGetJournalInt(data, "ScanStage", out int stage) ? stage : 0;
        var prev = _state.CurrentTarget;
        string? incomingShip = GetJournalText(data, "Ship_Localised", "Ship");
        string? incomingPilot = GetJournalText(data, "PilotName_Localised", "PilotName");
        bool sameTarget = prev is not null
            && (string.IsNullOrEmpty(incomingShip) || string.Equals(incomingShip, prev.Ship, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrEmpty(incomingPilot) || string.Equals(incomingPilot, prev.PilotName, StringComparison.OrdinalIgnoreCase));
        string ship = incomingShip ?? (sameTarget ? prev!.Ship : "");
        string pilotName = incomingPilot ?? (sameTarget && scanStage >= 1 ? prev!.PilotName : "");
        string pilotRank = GetJournalText(data, "PilotRank") ?? (sameTarget && scanStage >= 1 ? prev!.PilotRank : "");
        string faction = GetJournalText(data, "Faction") ?? (sameTarget && scanStage >= 3 ? prev!.Faction : "");
        string legalStatus = GetJournalText(data, "LegalStatus") ?? (sameTarget && scanStage >= 3 ? prev!.LegalStatus : "");
        long bounty = TryGetJournalLong(data, "Bounty", out long b)
            ? b
            : (sameTarget && scanStage >= 3 && !string.Equals(legalStatus, "Clean", StringComparison.OrdinalIgnoreCase) && !string.Equals(legalStatus, "Lawless", StringComparison.OrdinalIgnoreCase)
                ? prev!.Bounty
                : 0);
        double? shield = TryGetJournalDouble(data, "ShieldHealth", out double sh) ? Math.Round(sh, 1) : (sameTarget && scanStage >= 2 ? prev!.ShieldHealth : null);
        double? hull = TryGetJournalDouble(data, "HullHealth", out double hu) ? Math.Round(hu, 1) : (sameTarget && scanStage >= 2 ? prev!.HullHealth : null);
        string subsystem = GetJournalText(data, "Subsystem_Localised", "Subsystem") ?? "";
        double? subsystemHealth = TryGetJournalDouble(data, "SubsystemHealth", out double subH) ? Math.Round(subH, 1) : null;

        if (_missionsChanged)
        {
            _state.ActiveMissions = GetActiveMissions();
            SyncPassengerManifest();
            _missionsChanged = false;
        }

        bool isMassacreTarget = !string.IsNullOrWhiteSpace(faction) &&
            _state.MassacreStacks.Any(m => string.Equals(m.TargetFaction, faction, StringComparison.OrdinalIgnoreCase));

        _state.CurrentTarget = new TargetShipState
        {
            Ship = ship,
            PilotName = pilotName,
            PilotRank = pilotRank,
            Faction = faction,
            LegalStatus = legalStatus,
            Bounty = bounty,
            ShieldHealth = shield,
            HullHealth = hull,
            Subsystem = subsystem,
            SubsystemHealth = subsystemHealth,
            ScanStage = scanStage,
            IsMassacreTarget = isMassacreTarget
        };
    }

    private void RecordCombatKill(string eventType, JsonElement data, DateTimeOffset eventTimestamp)
    {
        _combatSessionStartedUtc ??= eventTimestamp.ToUniversalTime();

        if (eventType == "Bounty" &&
            data.TryGetProperty("Rewards", out var rewardsProp) &&
            rewardsProp.ValueKind == JsonValueKind.Array &&
            rewardsProp.GetArrayLength() > 0)
        {
            bool countedKill = false;
            foreach (var reward in rewardsProp.EnumerateArray())
            {
                string faction = GetJournalText(reward, "Faction") ?? "Desconocida";
                long amount = TryGetJournalLong(reward, "Reward", out long r) ? r : 0;
                var cur = _combatByFaction.TryGetValue(faction, out var existing) ? existing : (Kills: 0, Credits: 0L);
                _combatByFaction[faction] = (cur.Kills + (countedKill ? 0 : 1), JournalEventHelpers.SaturatingAdd(cur.Credits, amount, 0, 0));
                countedKill = true;
            }
        }
        else
        {
            string faction = GetJournalText(data, "AwardingFaction", "VictimFaction", "Faction") ?? "Combate";
            long amount = 0;
            if (TryGetJournalLong(data, "TotalReward", out long tr))
                amount = tr;
            else if (TryGetJournalLong(data, "Reward", out long rw))
                amount = rw;

            var cur = _combatByFaction.TryGetValue(faction, out var existing) ? existing : (Kills: 0, Credits: 0L);
            _combatByFaction[faction] = (cur.Kills + 1, JournalEventHelpers.SaturatingAdd(cur.Credits, amount, 0, 0));
        }

        _combatChanged = true;
    }

    private void SyncCombatSessionToState()
    {
        int totalKills = _combatByFaction.Values.Sum(static v => v.Kills);
        long pendingCredits = _combatByFaction.Values.Aggregate(0L, static (acc, v) => JournalEventHelpers.SaturatingAdd(acc, v.Credits, 0, 0));
        long crPerHour = 0;
        if (_combatSessionStartedUtc.HasValue && pendingCredits > 0)
        {
            double elapsedHours = Math.Max(1.0 / 60.0, (_timeProvider.GetUtcNow() - _combatSessionStartedUtc.Value).TotalHours);
            crPerHour = JournalEventHelpers.ClampDoubleToInt64(pendingCredits / elapsedHours);
        }

        _state.CombatSession = new CombatSessionState
        {
            StartedAtUtc = _combatSessionStartedUtc,
            TotalKills = totalKills,
            PendingCredits = pendingCredits,
            CreditsPerHour = crPerHour,
            ByFaction = _combatByFaction
                .OrderByDescending(static kv => kv.Value.Credits)
                .ThenByDescending(static kv => kv.Value.Kills)
                .ThenBy(static kv => kv.Key, StringComparer.CurrentCultureIgnoreCase)
                .Select(static kv => new CombatFactionItem
                {
                    Faction = kv.Key,
                    Kills = kv.Value.Kills,
                    PendingCredits = kv.Value.Credits
                })
                .ToList()
        };
    }

    public void ResetCombatSession()
    {
        _combatByFaction.Clear();
        _combatSessionStartedUtc = null;
        _state.CombatSession = new CombatSessionState();
    }

    private void ParseSystemFactionsAndPowerplay(JsonElement data)
    {
        if (data.TryGetProperty("Factions", out var factionsProp) && factionsProp.ValueKind == JsonValueKind.Array)
        {
            var list = new List<SystemFactionItem>();
            foreach (var f in factionsProp.EnumerateArray())
            {
                string name = ReadJsonString(f, "Name");
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                double inf = TryGetJournalDouble(f, "Influence", out double i) ? Math.Round(i * 100.0, 1) : 0;
                string state = GetJournalText(f, "FactionState") ?? "";
                string gov = GetJournalText(f, "Government_Localised", "Government") ?? "";
                string allegiance = GetJournalText(f, "Allegiance") ?? "";
                double? rep = TryGetJournalDouble(f, "MyReputation", out double r) ? Math.Round(r, 0) : null;
                list.Add(new SystemFactionItem
                {
                    Name = name,
                    InfluencePercent = inf,
                    FactionState = state,
                    Government = gov,
                    Allegiance = allegiance,
                    MyReputation = rep
                });
            }

            _state.SystemFactions = list
                .OrderByDescending(static x => x.InfluencePercent)
                .ThenBy(static x => x.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            SyncWatchedFactionMarkers();
        }
        else
        {
            _state.SystemFactions = new List<SystemFactionItem>();
        }

        var ppParts = new List<string>();
        string controllingPower = ReadJsonString(data, "ControllingPower");
        string ppState = ReadJsonString(data, "PowerplayState");
        if (!string.IsNullOrWhiteSpace(controllingPower))
            ppParts.Add(controllingPower);
        if (!string.IsNullOrWhiteSpace(ppState))
            ppParts.Add(ppState);
        if (ppParts.Count == 0 && data.TryGetProperty("Powers", out var powersProp) && powersProp.ValueKind == JsonValueKind.Array)
        {
            var powers = powersProp.EnumerateArray()
                .Where(static p => p.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.GetString()))
                .Select(static p => p.GetString()!)
                .ToList();
            if (powers.Count > 0)
                ppParts.Add(string.Join(", ", powers));
        }

        _state.PowerplaySummary = string.Join(" · ", ppParts);
    }

    public static bool IsJournalEventHandled(string evt, JsonElement root)
    {
        switch (evt)
        {
            case "Commander":
            case "Fileheader":
            case "LoadGame":
            case "Shutdown":
            case "Loadout":
            case "ShipyardSwap":
            case "ShipyardNew":
            case "LaunchSRV":
            case "DockSRV":
            case "DismissShip":
            case "SRVDestroyed":
            case "SuitLoadout":
            case "SwitchSuitLoadout":
            case "Location":
            case "FSDJump":
            case "SupercruiseExit":
            case "Docked":
            case "Undocked":
            case "Missions":
            case "MissionAccepted":
            case "MissionRedirected":
            case "MissionCompleted":
            case "MissionFailed":
            case "MissionAbandoned":
            case "MissionExpired":
            case "DockingGranted":
            case "DockingCancelled":
            case "DockingTimeout":
            case "DockingDenied":
            case "Materials":
            case "MaterialCollected":
            case "MaterialDiscarded":
            case "MaterialTrade":
            case "Synthesis":
            case "EngineerCraft":
            case "TechnologyBroker":
            case "EngineerContribution":
            case "Scan":
            case "FSSBodySignals":
            case "SAASignalsFound":
            case "SAAScanComplete":
            case "FSSDiscoveryScan":
            case "FSSAllBodiesFound":
            case "CodexEntry":
            case "SellExplorationData":
            case "MultiSellExplorationData":
            case "SellOrganicData":
            case "Died":
            case "ApproachBody":
            case "LeaveBody":
            case "JetConeBoost":
            case "JetConeDamage":
            case "AfmuRepairs":
            case "ScanOrganic":
            case "Rank":
            case "Progress":
            case "Reputation":
            case "Statistics":
            case "Backpack":
            case "BackpackChange":
            case "ShipLocker":
            case "EngineerProgress":
            case "ProspectedAsteroid":
            case "MiningRefined":
            case "ApproachSettlement":
            case "Touchdown":
            case "Liftoff":
            case "ColonisationConstructionDepot":
            case "ColonisationContribution":
            case "HullDamage":
            case "RepairAll":
            case "Resurrect":
            case "CockpitBreached":
            case "ShieldState":
            case "CarrierBuy":
            case "CarrierStats":
            case "CarrierLocation":
            case "CarrierJumpRequest":
            case "CarrierJumpCancelled":
            case "CarrierJump":
            case "CarrierFinance":
            case "CarrierBankTransfer":
            case "CarrierDepositFuel":
            case "CarrierDockingPermission":
            case "CarrierNameChange":
            case "CarrierNameChanged":
            case "CarrierDecommission":
            case "CarrierCancelDecommission":
            case "CarrierCrewServices":
            case "CarrierTradeOrder":
            case "AsteroidCracked":
            case "CrewAssign":
            case "CrewFire":
            case "CrewHire":
            case "LaunchFighter":
            case "FighterDestroyed":
            case "Interdicted":
            case "HeatWarning":
            case "HeatDamage":
            case "DockingRequested":
            case "SupercruiseEntry":
            case "FuelScoop":
            case "StoredShips":
            case "RedeemVoucher":
            case "Bounty":
            case "FactionKillBond":
            case "CapShipBond":
            case "PVPKill":
            case "ShipTargeted":
            case "Scanned":
            case "UnderAttack":
            case "CommitCrime":
            case "Outfitting":
            case "StoredModules":
            case "ModuleBuy":
            case "ShipyardBuy":
            case "MarketBuy":
            case "MarketSell":
            case "CollectCargo":
            case "EjectCargo":
            case "MarketTransfer":
            case "CargoDepot":
            case "Powerplay":
            case "PowerplayMerits":
            case "PowerplayRank":
            case "PowerplayJoin":
            case "PowerplayLeave":
            case "PowerplayDefect":
            case "PowerplayDeliver":
            case "PowerplayCollect":
            case "PowerplaySalary":
            case "WingJoin":
            case "WingAdd":
            case "WingLeave":
            case "CommunityGoal":
            case "FSDTarget":
            case "ReceiveText":
                return true;

            case "Music":
                return root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("MusicTrack", out var musicTrack) &&
                    musicTrack.ValueKind == JsonValueKind.String &&
                    musicTrack.GetString() is string mt &&
                    (string.Equals(mt, "MainMenu", StringComparison.OrdinalIgnoreCase) ||
                     mt.Contains("Thargoid", StringComparison.OrdinalIgnoreCase));

            case "StartJump":
                return root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("JumpType", out var jtProp) &&
                    jtProp.ValueKind == JsonValueKind.String &&
                    string.Equals(jtProp.GetString(), "Hyperspace", StringComparison.OrdinalIgnoreCase);

            case "Repair":
                {
                    if (root.ValueKind != JsonValueKind.Object)
                        return false;
                    if (JournalEventHelpers.IsLifeSupportRepair(root))
                        return true;
                    if (root.TryGetProperty("Items", out var rItems) && rItems.ValueKind == JsonValueKind.Array && rItems.GetArrayLength() > 0)
                        return true;
                    string rTarget = ReadJsonString(root, "Module");
                    if (string.IsNullOrWhiteSpace(rTarget))
                        rTarget = ReadJsonString(root, "Item");
                    return !string.IsNullOrWhiteSpace(rTarget);
                }

            default:
                return false;
        }
    }

    private void ApplyCommunityGoalJournalEvent(JsonElement root)
    {
        if (!root.TryGetProperty("CurrentGoals", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return;

        var goals = new List<CommunityGoalItem>();
        foreach (var g in arr.EnumerateArray())
        {
            if (g.ValueKind != JsonValueKind.Object) continue;
            string title = ReadJsonString(g, "Title");
            if (string.IsNullOrWhiteSpace(title)) continue;

            string expiryRaw = ReadJsonString(g, "Expiry");
            DateTimeOffset? expiryUtc = DateTimeOffset.TryParse(
                expiryRaw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var dt)
                ? dt.ToUniversalTime()
                : null;
            string expiryDisp = expiryUtc.HasValue
                ? expiryUtc.Value.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.CurrentCulture)
                : expiryRaw;

            string topTierName = "";
            string topTierBonus = "";
            if (g.TryGetProperty("TopTier", out var tt) && tt.ValueKind == JsonValueKind.Object)
            {
                topTierName = ReadJsonString(tt, "Name");
                topTierBonus = ReadJsonString(tt, "Bonus");
            }

            goals.Add(new CommunityGoalItem
            {
                Id = TryGetJournalLong(g, "CGID", out long id) ? id : 0,
                Title = title,
                StarSystem = ReadJsonString(g, "SystemName"),
                StationName = ReadJsonString(g, "MarketName"),
                ExpiryDisplay = expiryDisp,
                ExpiryUtc = expiryUtc,
                IsComplete = g.TryGetProperty("IsComplete", out var comp) && comp.ValueKind == JsonValueKind.True,
                CurrentTotal = TryGetJournalLong(g, "CurrentTotal", out long tot) ? tot : 0,
                PlayerContribution = TryGetJournalLong(g, "PlayerContribution", out long plr) ? plr : 0,
                NumContributors = TryGetJournalInt(g, "NumContributors", out int nc) ? nc : 0,
                PlayerPercentileBand = TryGetJournalInt(g, "PlayerPercentileBand", out int band) ? band : 0,
                PlayerInTopRank = g.TryGetProperty("PlayerInTopRank", out var topR) && topR.ValueKind == JsonValueKind.True,
                TierReached = ReadJsonString(g, "TierReached"),
                TopTierName = topTierName,
                TopTierBonus = topTierBonus,
                ShipCargoCapacityHint = _state.CargoCapacity
            });
        }

        MergeCommunityGoals(goals, isAuthoritative: true);
    }
}
