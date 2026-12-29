// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Telemetry/TelemetryStateEngine.Snapshots.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Pure in-memory JSON snapshot parsers for Status, NavRoute, Cargo, Market, Outfitting, Shipyard, ModulesInfo, Backpack, ShipLocker, and FCMaterials.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using HUDnopy.Models;

namespace HUDnopy.Services;

internal sealed partial class TelemetryStateEngine
{
    public void ApplyStatusJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return;

        uint parsedFlags = 0;
        bool hasFlagsNumber = root.TryGetProperty("Flags", out var flagsProp) &&
            flagsProp.ValueKind == JsonValueKind.Number &&
            flagsProp.TryGetUInt32(out parsedFlags);

        _state.RawFlags = hasFlagsNumber ? parsedFlags : 0;

        if (root.TryGetProperty("Flags2", out var flags2Prop) &&
            flags2Prop.ValueKind == JsonValueKind.Number &&
            flags2Prop.TryGetUInt32(out uint parsedFlags2))
            _state.RawFlags2 = parsedFlags2;
        else
            _state.RawFlags2 = 0;

        // On the main menu or loading screen (spinning ship), Elite writes Flags=0 and Flags2=0 without real telemetry
        _state.HasStatusTelemetry = hasFlagsNumber && (_state.RawFlags != 0 || _state.RawFlags2 != 0);
        if (_state.HasStatusTelemetry)
            _state.HasShieldTelemetry = true;

        _state.Oxygen = TryGetStatusDouble(root, "Oxygen");
        _state.Health = TryGetStatusDouble(root, "Health");
        _state.TemperatureKelvin = TryGetStatusDouble(root, "Temperature");
        _state.Gravity = TryGetStatusDouble(root, "Gravity");
        string weaponLoc = ReadJsonString(root, "SelectedWeapon_Localised");
        _state.SelectedWeapon = !string.IsNullOrWhiteSpace(weaponLoc)
            ? weaponLoc
            : ReadJsonString(root, "SelectedWeapon");

        if (root.TryGetProperty("Pips", out var pipsProp) &&
            pipsProp.ValueKind == JsonValueKind.Array &&
            pipsProp.GetArrayLength() >= 3 &&
            pipsProp[0].ValueKind == JsonValueKind.Number && pipsProp[0].TryGetInt32(out int p0) &&
            pipsProp[1].ValueKind == JsonValueKind.Number && pipsProp[1].TryGetInt32(out int p1) &&
            pipsProp[2].ValueKind == JsonValueKind.Number && pipsProp[2].TryGetInt32(out int p2))
        {
            _state.PipsSys = Math.Clamp(p0, 0, 8) / 2.0;
            _state.PipsEng = Math.Clamp(p1, 0, 8) / 2.0;
            _state.PipsWep = Math.Clamp(p2, 0, 8) / 2.0;
        }

        if (root.TryGetProperty("FireGroup", out var fgProp) &&
            fgProp.ValueKind == JsonValueKind.Number && fgProp.TryGetInt32(out int fg))
            _state.FireGroup = fg;

        if (root.TryGetProperty("GuiFocus", out var gfProp) &&
            gfProp.ValueKind == JsonValueKind.Number && gfProp.TryGetInt32(out int gf))
            _state.GuiFocus = gf;

        if (root.TryGetProperty("Fuel", out var fuelProp) && fuelProp.ValueKind == JsonValueKind.Object)
        {
            bool hasMain = false;
            if (fuelProp.TryGetProperty("FuelMain", out var fm) &&
                fm.ValueKind == JsonValueKind.Number && fm.TryGetDouble(out double fmVal) && double.IsFinite(fmVal))
            {
                _state.FuelMain = Math.Max(0.0, Math.Round(fmVal, 2));
                hasMain = true;
            }
            if (fuelProp.TryGetProperty("FuelReservoir", out var fr) &&
                fr.ValueKind == JsonValueKind.Number && fr.TryGetDouble(out double frVal) && double.IsFinite(frVal))
                _state.FuelReservoir = Math.Max(0.0, Math.Round(frVal, 2));
            _state.HasFuelTelemetry = hasMain;
        }
        else
        {
            _state.HasFuelTelemetry = false;
        }

        if (root.TryGetProperty("Cargo", out var cargoProp) &&
            cargoProp.ValueKind == JsonValueKind.Number && cargoProp.TryGetDouble(out double cargoVal) && double.IsFinite(cargoVal))
        {
            _state.CargoUsed = (int)Math.Clamp(Math.Round(cargoVal), 0.0, int.MaxValue);
            if (_state.CargoUsed <= 0 && !_inSrvJournal && !_state.InSRV)
                _state.CargoValueAtRiskCredits = 0;
        }

        if (root.TryGetProperty("LegalState", out var legalProp) && legalProp.ValueKind == JsonValueKind.String)
            _state.LegalState = legalProp.GetString() ?? "Clean";

        if (root.TryGetProperty("Balance", out var balProp) &&
            balProp.ValueKind == JsonValueKind.Number && balProp.TryGetInt64(out long balVal))
            _state.Credits = balVal;

        if (root.TryGetProperty("BodyName", out var bodyProp) && bodyProp.ValueKind == JsonValueKind.String)
            _state.BodyName = bodyProp.GetString() ?? "";

        if (_state.HasLatLong)
        {
            if (root.TryGetProperty("Latitude", out var latProp) &&
                latProp.ValueKind == JsonValueKind.Number && latProp.TryGetDouble(out double latVal) && double.IsFinite(latVal))
                _state.Latitude = Math.Round(latVal, 4);

            if (root.TryGetProperty("Longitude", out var lonProp) &&
                lonProp.ValueKind == JsonValueKind.Number && lonProp.TryGetDouble(out double lonVal) && double.IsFinite(lonVal))
                _state.Longitude = Math.Round(lonVal, 4);

            if (root.TryGetProperty("Altitude", out var altProp) &&
                altProp.ValueKind == JsonValueKind.Number && altProp.TryGetDouble(out double altVal) && double.IsFinite(altVal))
                _state.Altitude = Math.Round(altVal, 1);

            if (root.TryGetProperty("Heading", out var headProp) &&
                headProp.ValueKind == JsonValueKind.Number && headProp.TryGetDouble(out double headVal) && double.IsFinite(headVal))
                _state.Heading = Math.Round(headVal, 0);

            if (root.TryGetProperty("PlanetRadius", out var radiusProp) &&
                radiusProp.ValueKind == JsonValueKind.Number &&
                radiusProp.TryGetDouble(out double planetRadius) &&
                double.IsFinite(planetRadius))
                _state.PlanetRadius = planetRadius;
        }
        else
        {
            _state.Latitude = 0;
            _state.Longitude = 0;
            _state.Altitude = 0;
            _state.Heading = 0;
            _state.PlanetRadius = 0;
        }

        if (root.TryGetProperty("Destination", out var destProp) &&
            destProp.ValueKind == JsonValueKind.Object)
        {
            string destLoc = ReadJsonString(destProp, "Name_Localised");
            _state.DestinationName = !string.IsNullOrWhiteSpace(destLoc)
                ? destLoc
                : ReadJsonString(destProp, "Name");
            _state.DestinationSystem = ReadJsonIdentifier(destProp, "System");
            _state.DestinationBody = ReadJsonIdentifier(destProp, "Body");
        }
        else
        {
            _state.DestinationName = "";
            _state.DestinationSystem = "";
            _state.DestinationBody = "";
        }

        if (!_state.OnFootInStation && _state.Gravity.HasValue && _state.Gravity.Value > 0)
            _state.ApproachBodyGravityG = Math.Round(_state.Gravity.Value, 2);

        if (_state.ExobiologyTracker is { SamplesCollected: > 0 and < 3 } tracker &&
            _activeExoSampleCoords.Count > 0 &&
            _state.HasLatLong &&
            _state.PlanetRadius > 0 &&
            (_lastExoProjCount != _activeExoSampleCoords.Count ||
             _lastExoProjLat != _state.Latitude ||
             _lastExoProjLon != _state.Longitude ||
             _lastExoProjHeading != _state.Heading ||
             _lastExoProjRadius != _state.PlanetRadius))
        {
            _lastExoProjCount = _activeExoSampleCoords.Count;
            _lastExoProjLat = _state.Latitude;
            _lastExoProjLon = _state.Longitude;
            _lastExoProjHeading = _state.Heading;
            _lastExoProjRadius = _state.PlanetRadius;
            var projected = ExobiologyTrackerState.ProjectSamplePoints(
                _activeExoSampleCoords, _state.Latitude, _state.Longitude, _state.Heading, _state.PlanetRadius);
            double minDist = projected.Count > 0 ? projected[0].DistanceMeters : 0;
            for (int i = 1; i < projected.Count; i++)
            {
                if (projected[i].DistanceMeters < minDist)
                    minDist = projected[i].DistanceMeters;
            }
            _state.ExobiologyTracker = new ExobiologyTrackerState
            {
                Species = tracker.Species,
                Genus = tracker.Genus,
                BodyName = tracker.BodyName,
                SamplesCollected = tracker.SamplesCollected,
                RequiredDistanceMeters = tracker.RequiredDistanceMeters,
                CurrentDistanceMeters = Math.Round(minDist, 0),
                LastSampleLatitude = tracker.LastSampleLatitude,
                LastSampleLongitude = tracker.LastSampleLongitude,
                PlayerHeadingDegrees = _state.Heading,
                SamplePoints = projected
            };
        }

        _stateDirty = true;
    }

    public bool ApplyNavRouteJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("Route", out var routeProp) ||
            routeProp.ValueKind != JsonValueKind.Array)
            return false;

        var list = new List<RouteWaypoint>();
        bool hasFirstValidCoords = false;
        double startX = 0, startY = 0, startZ = 0;
        double prevX = 0, prevY = 0, prevZ = 0;
        int idx = 1;

        foreach (var item in routeProp.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            string sys = ReadJsonString(item, "StarSystem");
            string starClass = ReadJsonString(item, "StarClass");
            bool hasCoords = false;
            double x = 0, y = 0, z = 0;
            if (item.TryGetProperty("StarPos", out var pos) &&
                pos.ValueKind == JsonValueKind.Array &&
                pos.GetArrayLength() >= 3 &&
                pos[0].ValueKind == JsonValueKind.Number && pos[0].TryGetDouble(out double px) && double.IsFinite(px) &&
                pos[1].ValueKind == JsonValueKind.Number && pos[1].TryGetDouble(out double py) && double.IsFinite(py) &&
                pos[2].ValueKind == JsonValueKind.Number && pos[2].TryGetDouble(out double pz) && double.IsFinite(pz))
            {
                hasCoords = true;
                x = px;
                y = py;
                z = pz;
            }

            double distTotal = 0;
            double distStep = 0;
            if (hasCoords)
            {
                if (!hasFirstValidCoords)
                {
                    hasFirstValidCoords = true;
                    startX = prevX = x;
                    startY = prevY = y;
                    startZ = prevZ = z;
                }
                else
                {
                    double dxTotal = x - startX, dyTotal = y - startY, dzTotal = z - startZ;
                    double dxStep = x - prevX, dyStep = y - prevY, dzStep = z - prevZ;
                    distTotal = Math.Sqrt(dxTotal * dxTotal + dyTotal * dyTotal + dzTotal * dzTotal);
                    distStep = Math.Sqrt(dxStep * dxStep + dyStep * dyStep + dzStep * dzStep);
                    prevX = x; prevY = y; prevZ = z;
                }
            }

            list.Add(new RouteWaypoint
            {
                Index = idx++,
                StarSystem = sys,
                StarClass = starClass,
                X = hasCoords ? x : null,
                Y = hasCoords ? y : null,
                Z = hasCoords ? z : null,
                DistanceFromStartLy = Math.Round(distTotal, 1),
                StepDistanceLy = Math.Round(distStep, 1),
                IsCurrentSystem = string.Equals(sys, _state.CurrentSystem, StringComparison.OrdinalIgnoreCase)
            });
        }

        _state.NavRoute = list;
        UpdateRouteFuelAnalysis();
        _stateDirty = true;
        return true;
    }

    public bool ApplyCargoJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("Inventory", out var invProp) ||
            invProp.ValueKind != JsonValueKind.Array)
            return false;

        var list = new List<CargoItem>();
        string vessel = ReadJsonString(root, "Vessel");
        foreach (var item in invProp.EnumerateArray())
        {
            string name = ReadJsonString(item, "Name");
            string loc = ReadJsonString(item, "Name_Localised", name);
            int count = item.TryGetProperty("Count", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out int ci) ? Math.Max(0, ci) : 0;
            int stolen = item.TryGetProperty("Stolen", out var st) && st.ValueKind == JsonValueKind.Number && st.TryGetInt32(out int si) ? Math.Max(0, si) : 0;

            list.Add(new CargoItem
            {
                Name = name,
                DisplayName = loc,
                Count = count,
                Stolen = stolen,
                Vessel = vessel,
                MissionId = ReadJsonIdentifier(item, "MissionID")
            });
        }

        _state.CargoInventory = list;
        if (list.Count == 0 && !string.Equals(vessel, "SRV", StringComparison.OrdinalIgnoreCase) && !_inSrvJournal)
            _state.CargoValueAtRiskCredits = 0;
        long limpetSum = 0;
        foreach (var item in list)
        {
            if (item.Name.Equals("drones", StringComparison.OrdinalIgnoreCase))
                limpetSum = Math.Min(int.MaxValue, limpetSum + Math.Max(0, item.Count));
        }
        _state.LimpetCount = (int)limpetSum;
        _state.CargoVessel = vessel;
        SyncMarketColonisationNeeds(force: true);
        _stateDirty = true;
        return true;
    }

    public void ApplyMarketJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return;

        var snapshot = new MarketSnapshot
        {
            Timestamp = ReadJsonTimestamp(root, "timestamp") ?? _timeProvider.GetUtcNow(),
            MarketId = ReadJsonInt64(root, "MarketID") ?? ReadJsonInt64(root, "marketId"),
            StationName = ReadJsonString(root, "StationName", ReadJsonString(root, "stationName")),
            StarSystem = ReadJsonString(root, "StarSystem")
        };

        if (root.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                snapshot.Items.Add(new MarketCommodityItem
                {
                    Name = ReadJsonString(item, "Name"),
                    DisplayName = ReadJsonString(item, "Name_Localised", ReadJsonString(item, "Name")),
                    Category = ReadJsonString(item, "Category"),
                    DisplayCategory = ReadJsonString(item, "Category_Localised", ReadJsonString(item, "Category")),
                    BuyPrice = ReadJsonInt64(item, "BuyPrice") ?? 0,
                    SellPrice = ReadJsonInt64(item, "SellPrice") ?? 0,
                    MeanPrice = ReadJsonInt64(item, "MeanPrice") ?? 0,
                    Stock = ReadJsonInt64(item, "Stock") ?? 0,
                    Demand = ReadJsonInt64(item, "Demand") ?? 0,
                    StockBracket = (int)(ReadJsonInt64(item, "StockBracket") ?? 0),
                    DemandBracket = (int)(ReadJsonInt64(item, "DemandBracket") ?? 0),
                    Consumer = ReadJsonBool(item, "Consumer"),
                    Producer = ReadJsonBool(item, "Producer"),
                    Rare = ReadJsonBool(item, "Rare")
                });
            }
        }

        _state.Market = snapshot;
        SyncMarketColonisationNeeds(force: true);
        _stateDirty = true;
    }

    public void ApplyOutfittingJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return;

        var snapshot = new OutfittingSnapshot
        {
            Timestamp = ReadJsonTimestamp(root, "timestamp") ?? _timeProvider.GetUtcNow(),
            MarketId = ReadJsonInt64(root, "MarketID") ?? ReadJsonInt64(root, "marketId"),
            StationName = ReadJsonString(root, "StationName", ReadJsonString(root, "stationName")),
            StarSystem = ReadJsonString(root, "StarSystem"),
            Horizons = ReadJsonNullableBool(root, "Horizons")
        };

        if (root.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            string interfaceLang = ReadInterfaceLanguage();
            foreach (var item in items.EnumerateArray())
            {
                string name = ReadJsonString(item, "Name");
                string localised = ReadJsonString(item, "Name_Localised");
                bool hasLocalised = !string.IsNullOrWhiteSpace(localised);
                snapshot.Items.Add(new OutfittingItem
                {
                    Id = ReadJsonIdentifier(item, "id"),
                    Name = name,
                    HasLocalisedName = hasLocalised,
                    DisplayName = hasLocalised
                        ? localised
                        : ModuleDisplayCatalog.Format(name, interfaceLang),
                    BuyPrice = ReadJsonInt64(item, "BuyPrice") ?? 0
                });
            }
        }

        _state.Outfitting = snapshot;
        _stateDirty = true;
    }

    public void RelocalizeModuleNames()
    {
        string lang = ReadInterfaceLanguage();
        if (string.Equals(_lastModuleLocalizationLang, lang, StringComparison.OrdinalIgnoreCase))
            return;
        _lastModuleLocalizationLang = lang;

        if (_state.Outfitting.Items.Count > 0)
        {
            var copy = _state.Outfitting.Snapshot();
            foreach (var item in copy.Items)
            {
                if (!string.IsNullOrWhiteSpace(item.Name) && !item.HasLocalisedName)
                    item.DisplayName = ModuleDisplayCatalog.Format(item.Name, lang);
            }
            _state.Outfitting = copy;
            _stateDirty = true;
        }

        if (_shipModulesBySlot.Count > 0)
        {
            foreach (var mod in _shipModulesBySlot.Values)
            {
                if (!string.IsNullOrWhiteSpace(mod.Item))
                    mod.DisplayName = ModuleDisplayCatalog.Format(mod.Item, lang);
            }
            SyncShipModulesToState();
        }
    }

    public void ApplyShipyardJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return;

        var snapshot = new ShipyardSnapshot
        {
            Timestamp = ReadJsonTimestamp(root, "timestamp") ?? _timeProvider.GetUtcNow(),
            MarketId = ReadJsonInt64(root, "MarketID") ?? ReadJsonInt64(root, "marketId"),
            StationName = ReadJsonString(root, "StationName", ReadJsonString(root, "stationName")),
            StarSystem = ReadJsonString(root, "StarSystem"),
            Horizons = ReadJsonNullableBool(root, "Horizons"),
            AllowCobraMkIv = ReadJsonNullableBool(root, "allowCobraMkIV")
        };

        if (root.TryGetProperty("PriceList", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                string shipType = ReadJsonString(item, "ShipType");
                snapshot.Items.Add(new ShipyardItem
                {
                    ShipType = shipType,
                    DisplayName = ReadJsonString(item, "ShipType_Localised", shipType),
                    ShipPrice = ReadJsonInt64(item, "ShipPrice") ?? 0
                });
            }
        }

        // Preserve an existing multi-ship catalog (e.g. from EDSM fallback) if Odyssey writes a 1-ship Shipyard.json for the same station
        bool keepExisting = snapshot.Items.Count <= 1 &&
            _state.Shipyard.Available &&
            _state.Shipyard.Items.Count > 1 &&
            !string.IsNullOrWhiteSpace(snapshot.StationName) &&
            string.Equals(_state.Shipyard.StationName, snapshot.StationName, StringComparison.OrdinalIgnoreCase);

        if (!keepExisting)
            _state.Shipyard = snapshot;
        _stateDirty = true;
    }

    public bool ApplyModulesInfoJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("Modules", out var modulesProp) ||
            modulesProp.ValueKind != JsonValueKind.Array)
            return false;

        string interfaceLang = ReadInterfaceLanguage();
        foreach (var module in modulesProp.EnumerateArray())
        {
            string slot = ReadJsonString(module, "Slot");
            string item = ReadJsonString(module, "Item");
            if (string.IsNullOrWhiteSpace(slot) || string.IsNullOrWhiteSpace(item))
                continue;

            if (!_shipModulesBySlot.TryGetValue(slot, out var existing) ||
                !string.Equals(existing.Item, item, StringComparison.OrdinalIgnoreCase))
            {
                existing = new ShipModuleItem
                {
                    Slot = slot,
                    Item = item,
                    DisplayName = ModuleDisplayCatalog.Format(item, interfaceLang)
                };
                _shipModulesBySlot[slot] = existing;
            }

            if (TryGetJournalDouble(module, "Power", out double power))
                existing.PowerDrawMw = Math.Round(power, 2);
            if (TryGetJournalInt(module, "Priority", out int prio))
                existing.Priority = prio + 1;
        }

        // Note: ModulesInfo.json only reports powered/panel modules (omitting bulkheads, cargo racks, fuel tanks, HRPs),
        // so do not purge passive Loadout slots missing from ModulesInfo.json.
        SyncShipModulesToState();
        _stateDirty = true;
        return true;
    }

    public void ApplyBackpackJson(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
            return;

        var items = new List<BackpackItem>();
        AppendBackpackItems(items, data, "Items");
        AppendBackpackItems(items, data, "Components");
        AppendBackpackItems(items, data, "Consumables");
        AppendBackpackItems(items, data, "Data");
        if (items.Count > 0 ||
            data.TryGetProperty("Items", out _) ||
            data.TryGetProperty("Components", out _) ||
            data.TryGetProperty("Consumables", out _) ||
            data.TryGetProperty("Data", out _))
        {
            _state.BackpackInventory = items
                .Where(static i => i.Count > 0)
                .OrderBy(static i => i.Type, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(static i => i.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        _stateDirty = true;
    }

    public void ApplyShipLockerJson(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
            return;

        var items = new List<BackpackItem>();
        AppendBackpackItems(items, data, "Items");
        AppendBackpackItems(items, data, "Components");
        AppendBackpackItems(items, data, "Consumables");
        AppendBackpackItems(items, data, "Data");
        if (items.Count > 0 ||
            data.TryGetProperty("Items", out _) ||
            data.TryGetProperty("Components", out _) ||
            data.TryGetProperty("Consumables", out _) ||
            data.TryGetProperty("Data", out _))
        {
            _state.ShipLockerInventory = items
                .Where(static i => i.Count > 0)
                .OrderBy(static i => i.Type, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(static i => i.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        _stateDirty = true;
    }

    public void ApplyCarrierMaterialsJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return;

        string station = ReadJsonString(root, "CarrierName");
        if (string.IsNullOrWhiteSpace(station))
            station = ReadJsonIdentifier(root, "CarrierID");

        var items = new List<CarrierMaterialItem>();
        if (root.TryGetProperty("Items", out var itemsProp) && itemsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in itemsProp.EnumerateArray())
            {
                string raw = ReadJsonString(entry, "Name");
                string display = GetJournalText(entry, "Name_Localised", "Name") ?? raw;
                if (string.IsNullOrWhiteSpace(display))
                    continue;
                long price = TryGetJournalLong(entry, "Price", out long p) ? p : 0;
                int stock = TryGetJournalInt(entry, "Stock", out int st) ? st : 0;
                int demand = TryGetJournalInt(entry, "Demand", out int dm) ? dm : 0;
                items.Add(new CarrierMaterialItem
                {
                    Name = raw,
                    DisplayName = display,
                    Price = price,
                    Stock = stock,
                    Demand = demand
                });
            }
        }

        _state.CarrierMaterialsStation = station;
        _state.CarrierMaterials = items
            .OrderByDescending(static i => i.Stock > 0 || i.Demand > 0)
            .ThenBy(static i => i.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        _stateDirty = true;
    }

    public void ApplyExternalColonisationSnapshot(ColonisationSnapshot incoming)
    {
        if (incoming is null)
            return;
        _state.Colonisation = incoming.Snapshot();
        SyncMarketColonisationNeeds(force: true);
        _stateDirty = true;
    }

    public void SyncMarketColonisationNeeds(bool force = false)
    {
        if (!force &&
            ReferenceEquals(_lastSyncedMarketRef, _state.Market) &&
            ReferenceEquals(_lastSyncedColonisationRef, _state.Colonisation) &&
            ReferenceEquals(_lastSyncedCarrierCargoRef, _state.CarrierCargo))
        {
            return;
        }
        _lastSyncedMarketRef = _state.Market;
        _lastSyncedColonisationRef = _state.Colonisation;
        _lastSyncedCarrierCargoRef = _state.CarrierCargo;

        if (_state.Colonisation.Resources.Count == 0)
        {
            if (_state.Market.Items.Count == 0)
                return;

            bool hadStaleNeed = false;
            foreach (var item in _state.Market.Items)
            {
                if (item.ColonisationNeeded != 0)
                {
                    hadStaleNeed = true;
                    break;
                }
            }
            if (!hadStaleNeed)
                return;

            var cleanMarket = _state.Market.Snapshot();
            for (int i = 0; i < cleanMarket.Items.Count; i++)
                cleanMarket.Items[i].ColonisationNeeded = 0;
            _state.Market = cleanMarket;
            _lastSyncedMarketRef = cleanMarket;
            _stateDirty = true;
            return;
        }

        var shipCargoByKey = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in _state.CargoInventory)
        {
            if (c.Count <= 0) continue;
            string k1 = !string.IsNullOrWhiteSpace(c.Name) ? NormalizeCommodityKey(c.Name) : "";
            string k2 = !string.IsNullOrWhiteSpace(c.DisplayName) ? NormalizeCommodityKey(c.DisplayName) : "";
            if (!string.IsNullOrEmpty(k1))
                shipCargoByKey[k1] = shipCargoByKey.GetValueOrDefault(k1) + c.Count;
            if (!string.IsNullOrEmpty(k2) && !string.Equals(k2, k1, StringComparison.OrdinalIgnoreCase))
                shipCargoByKey[k2] = shipCargoByKey.GetValueOrDefault(k2) + c.Count;
        }

        var carrierCargoByKey = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var fc in _state.CarrierCargo)
        {
            if (fc.Quantity <= 0 || string.IsNullOrWhiteSpace(fc.Commodity)) continue;
            string fcKey = NormalizeCommodityKey(fc.Commodity);
            if (!string.IsNullOrEmpty(fcKey))
                carrierCargoByKey[fcKey] = carrierCargoByKey.GetValueOrDefault(fcKey) + fc.Quantity;
        }

        var resources = _state.Colonisation.Resources;
        long[] shipAmounts = new long[resources.Count];
        long[] carrierAmounts = new long[resources.Count];
        bool colChanged = false;
        var neededByKey = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < resources.Count; i++)
        {
            var res = resources[i];
            string k1 = NormalizeCommodityKey(res.Name);
            string k2 = NormalizeCommodityKey(res.DisplayName);
            long shipAmt = (!string.IsNullOrEmpty(k1) && shipCargoByKey.TryGetValue(k1, out long s1)) ? s1
                : ((!string.IsNullOrEmpty(k2) && shipCargoByKey.TryGetValue(k2, out long s2)) ? s2 : 0);
            long fcAmt = (!string.IsNullOrEmpty(k1) && carrierCargoByKey.TryGetValue(k1, out long c1)) ? c1
                : ((!string.IsNullOrEmpty(k2) && carrierCargoByKey.TryGetValue(k2, out long c2)) ? c2 : 0);
            shipAmounts[i] = shipAmt;
            carrierAmounts[i] = fcAmt;
            if (res.ShipCargoAmount != shipAmt || res.CarrierCargoAmount != fcAmt)
                colChanged = true;

            long netRemaining = Math.Max(0, res.RemainingAmount - shipAmt - fcAmt);
            if (netRemaining <= 0)
                continue;
            if (!string.IsNullOrEmpty(k1))
                neededByKey[k1] = netRemaining;
            if (!string.IsNullOrEmpty(k2))
                neededByKey[k2] = netRemaining;
        }
        if (colChanged)
        {
            var colCopy = _state.Colonisation.Snapshot();
            for (int i = 0; i < colCopy.Resources.Count; i++)
            {
                colCopy.Resources[i].ShipCargoAmount = shipAmounts[i];
                colCopy.Resources[i].CarrierCargoAmount = carrierAmounts[i];
            }
            _state.Colonisation = colCopy;
            _lastSyncedColonisationRef = colCopy;
            _stateDirty = true;
        }

        if (_state.Market.Items.Count == 0)
            return;

        var items = _state.Market.Items;
        long[] neededValues = new long[items.Count];
        bool anyChanged = false;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            long needed = 0;
            if (neededByKey.Count > 0)
            {
                if (!string.IsNullOrWhiteSpace(item.Name) && neededByKey.TryGetValue(NormalizeCommodityKey(item.Name), out long n1))
                    needed = n1;
                else if (!string.IsNullOrWhiteSpace(item.DisplayName) && neededByKey.TryGetValue(NormalizeCommodityKey(item.DisplayName), out long n2))
                    needed = n2;
            }
            neededValues[i] = needed;
            if (item.ColonisationNeeded != needed)
                anyChanged = true;
        }
        if (!anyChanged)
            return;

        var marketCopy = _state.Market.Snapshot();
        for (int i = 0; i < marketCopy.Items.Count; i++)
            marketCopy.Items[i].ColonisationNeeded = neededValues[i];
        _state.Market = marketCopy;
        _lastSyncedMarketRef = marketCopy;
        _stateDirty = true;
    }

    public static string NormalizeCommodityKey(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";

        ReadOnlySpan<char> span = raw.AsSpan().Trim();
        int nameIdx = span.IndexOf("_name;", StringComparison.OrdinalIgnoreCase);
        if (nameIdx < 0 && span.IndexOf('$') < 0 && span.IndexOf('_') < 0 && span.IndexOf(' ') < 0)
        {
            return span.Length == raw.Length ? raw.ToLowerInvariant() : span.ToString().ToLowerInvariant();
        }

        Span<char> buffer = span.Length <= 128 ? stackalloc char[span.Length] : new char[span.Length];
        int written = 0;
        for (int i = 0; i < span.Length; i++)
        {
            if (i + 6 <= span.Length && span.Slice(i, 6).Equals("_name;", StringComparison.OrdinalIgnoreCase))
            {
                i += 5;
                continue;
            }
            char ch = span[i];
            if (ch is '$' or '_' or ' ')
                continue;
            buffer[written++] = char.ToLowerInvariant(ch);
        }
        return written == 0 ? "" : new string(buffer[..written]);
    }

    public static bool CommodityMatches(string? a1, string? a2, string? b1, string? b2 = null)
    {
        string ka1 = NormalizeCommodityKey(a1 ?? "");
        string ka2 = NormalizeCommodityKey(a2 ?? "");
        string kb1 = NormalizeCommodityKey(b1 ?? "");
        string kb2 = NormalizeCommodityKey(b2 ?? "");

        return (!string.IsNullOrEmpty(ka1) && (ka1 == kb1 || ka1 == kb2)) ||
               (!string.IsNullOrEmpty(ka2) && (ka2 == kb1 || ka2 == kb2));
    }

    internal static string ReadJsonString(JsonElement data, string propertyName, string fallback = "") =>
        data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback
            : fallback;

    internal static string ReadJsonIdentifier(JsonElement data, string propertyName) =>
        data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty(propertyName, out var value) &&
        value.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? value.ToString()
            : "";

    internal static long? ReadJsonInt64(JsonElement data, string propertyName) =>
        data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out long number)
            ? number
            : null;

    internal static bool ReadJsonBool(JsonElement data, string propertyName) =>
        ReadJsonNullableBool(data, propertyName) ?? false;

    internal static bool? ReadJsonNullableBool(JsonElement data, string propertyName) =>
        data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty(propertyName, out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    internal static DateTimeOffset? ReadJsonTimestamp(JsonElement data, string propertyName) =>
        data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.String &&
        DateTimeOffset.TryParse(
            value.GetString(),
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind,
            out var timestamp)
            ? timestamp
            : null;

    internal static double? TryGetStatusDouble(JsonElement data, string propertyName) =>
        data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out double number) &&
        double.IsFinite(number)
            ? number
            : null;
}
