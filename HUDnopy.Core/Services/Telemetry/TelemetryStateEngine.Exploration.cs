// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Telemetry/TelemetryStateEngine.Exploration.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: In-memory exploration body tracker, Spansh/EDSM body merger, and history replay helpers.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using HUDnopy.Models;

namespace HUDnopy.Services;

internal sealed partial class TelemetryStateEngine
{
    private const int MaxPendingStationKeys = 64;

    private void UpdateExplorationBodyState(string eventType, JsonElement data, bool isHistoryRestore = false)
    {
        if (!isHistoryRestore && eventType is "Location" or "FSDJump" or "CarrierJump")
        {
            string? destination = GetJournalRawText(data, "StarSystem");
            string? eventSystemAddress = GetJournalIdentifier(data, "SystemAddress");
            bool systemChanged =
                !string.IsNullOrWhiteSpace(destination) &&
                !string.Equals(destination, _state.CurrentSystem, StringComparison.OrdinalIgnoreCase) ||
                !string.IsNullOrWhiteSpace(eventSystemAddress) &&
                !string.Equals(eventSystemAddress, _currentSystemAddress, StringComparison.Ordinal);
            if (systemChanged)
            {
                _explorationBodiesChanged = true;
                _pendingStationsByBodyKey.Clear();
                _state.SystemTotalBodies = null;
                _state.SystemScannedBodies = 0;
                _state.SystemAllBodiesFound = false;
                _state.ApproachBodyName = "";
                _state.ApproachBodyGravityG = null;
                _activeExoSampleCoords.Clear();
                ResetExoProjectionCache();
                _state.ExobiologyTracker = null;
            }

            if (!string.IsNullOrWhiteSpace(eventSystemAddress))
            {
                _currentSystemAddress = eventSystemAddress;
                _state.SystemAddress = eventSystemAddress;
            }
        }

        if (eventType is "Location" or "Docked" or "SupercruiseExit")
        {
            TryRecordLocalBodyStationOrSettlement(eventType, data);
        }

        if (eventType is not ("Scan" or "FSSBodySignals" or "SAASignalsFound" or "SAAScanComplete" or "ScanOrganic"))
            return;

        string systemName = GetJournalRawText(data, "StarSystem") ?? _state.CurrentSystem;
        string systemAddress = GetJournalIdentifier(data, "SystemAddress") ?? systemName;
        string? bodyName = GetJournalRawText(data, "BodyName");
        string? bodyId = GetJournalIdentifier(data, eventType == "ScanOrganic" ? "Body" : "BodyID");
        if (eventType == "ScanOrganic" &&
            bodyId != null &&
            _explorationBodies.TryGetValue($"{systemAddress}:{bodyId}", out var knownBody))
            bodyName ??= knownBody.BodyName;
        if (eventType == "ScanOrganic" &&
            string.IsNullOrWhiteSpace(bodyName) &&
            string.Equals(_currentSystemAddress, systemAddress, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(_state.BodyName))
        {
            bodyName = _state.BodyName;
        }

        bodyName ??= bodyId == null ? null : $"Body {bodyId}";
        if (string.IsNullOrWhiteSpace(bodyName))
            return;

        // DSS probes on planetary rings emit SAASignalsFound / SAAScanComplete with BodyType="Ring" or "... Ring";
        // never create phantom celestial body rows for rings.
        string? rawBodyType = GetJournalRawText(data, "BodyType");
        if (IsNonCelestialBody(bodyName, rawBodyType))
            return;

        bodyId ??= bodyName;
        string id = $"{systemAddress}:{bodyId}";
        if (!_explorationBodies.TryGetValue(id, out var body))
        {
            if (TryFindExplorationBodyByName(systemName, bodyName, out var matchedKey, out var matchedBody) && matchedBody is not null)
            {
                body = matchedBody;
                if (!string.Equals(matchedKey, id, StringComparison.OrdinalIgnoreCase))
                {
                    RenameExplorationBodyKey(matchedKey!, id, body);
                }
                if (body.IsExternalOnly)
                    body.DataSource = body.IsSpanshOnly ? "Local+Spansh" : "Local";
            }
            else
            {
                body = new ExplorationBodyItem
                {
                    Id = id,
                    DataSource = "Local",
                    SystemName = systemName,
                    BodyName = bodyName
                };
                AddOrReplaceExplorationBody(id, body);
            }
        }
        else if (body.IsExternalOnly)
        {
            body.DataSource = body.IsSpanshOnly ? "Local+Spansh" : "Local";
        }

        UpdateExplorationBodyIdentity(body, systemName, bodyName);
        if (TryGetJournalInt(data, eventType == "ScanOrganic" ? "Body" : "BodyID", out int parsedBodyId))
            body.BodyId = parsedBodyId;
        AttachPendingLocalStations(body, systemAddress);

        if (eventType == "Scan")
        {
            if (!isHistoryRestore)
            {
                _sessionBodiesScanned++;
                _sessionStatsChanged = true;
            }
            if (data.TryGetProperty("Parents", out var parentsProp) && parentsProp.ValueKind == JsonValueKind.Array)
            {
                var parsedParents = new List<ExplorationParentRef>();
                foreach (var pObj in parentsProp.EnumerateArray())
                {
                    if (pObj.ValueKind != JsonValueKind.Object)
                        continue;
                    foreach (var prop in pObj.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out int pId))
                        {
                            parsedParents.Add(new ExplorationParentRef(prop.Name, pId));
                            break;
                        }
                    }
                }
                ApplyParentsHierarchy(body, parsedParents);
            }
            body.PlanetClass = GetJournalRawText(data, "PlanetClass") ?? body.PlanetClass;
            body.StarType = GetJournalRawText(data, "StarType") ?? body.StarType;
            body.TerraformState = GetJournalRawText(data, "TerraformState") ?? body.TerraformState;
            body.Atmosphere = GetJournalRawText(data, "Atmosphere") ?? body.Atmosphere;
            body.AtmosphereType = GetJournalRawText(data, "AtmosphereType") ?? body.AtmosphereType;
            body.Volcanism = GetJournalRawText(data, "Volcanism") ?? body.Volcanism;
            if (TryGetJournalDouble(data, "MassEM", out double massEarth) && massEarth > 0)
                body.MassEarth = massEarth;
            if (TryGetJournalDouble(data, "StellarMass", out double stellarMass) && stellarMass > 0)
                body.StellarMass = stellarMass;
            body.RadiusMeters = TryGetStatusDouble(data, "Radius") ?? body.RadiusMeters;
            body.SurfaceGravity = TryGetStatusDouble(data, "SurfaceGravity") ?? body.SurfaceGravity;
            body.SurfaceTemperatureKelvin = TryGetStatusDouble(data, "SurfaceTemperature") ?? body.SurfaceTemperatureKelvin;
            body.SurfacePressure = TryGetStatusDouble(data, "SurfacePressure") ?? body.SurfacePressure;
            body.AgeMillionsOfYears = TryGetStatusDouble(data, "Age_MY") ?? body.AgeMillionsOfYears;
            body.DistanceFromArrivalLs = TryGetStatusDouble(data, "DistanceFromArrivalLS") ?? body.DistanceFromArrivalLs;
            body.RotationPeriodSeconds = TryGetStatusDouble(data, "RotationPeriod") ?? body.RotationPeriodSeconds;
            body.OrbitalPeriodSeconds = TryGetStatusDouble(data, "OrbitalPeriod") ?? body.OrbitalPeriodSeconds;
            body.SemiMajorAxisMeters = TryGetStatusDouble(data, "SemiMajorAxis") ?? body.SemiMajorAxisMeters;
            body.Eccentricity = TryGetStatusDouble(data, "Eccentricity") ?? body.Eccentricity;
            body.OrbitalInclination = TryGetStatusDouble(data, "OrbitalInclination") ?? body.OrbitalInclination;
            body.Periapsis = TryGetStatusDouble(data, "Periapsis") ?? body.Periapsis;
            body.MeanAnomalyDegrees = TryGetStatusDouble(data, "MeanAnomaly") ?? body.MeanAnomalyDegrees;
            if (data.TryGetProperty("timestamp", out var scanTsProp) &&
                scanTsProp.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(scanTsProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var scanTsUtc))
            {
                body.ScanTimestampUtc = scanTsUtc;
            }
            else if (!body.ScanTimestampUtc.HasValue)
            {
                body.ScanTimestampUtc = _timeProvider.GetUtcNow().ToUniversalTime();
            }
            body.AxialTilt = TryGetStatusDouble(data, "AxialTilt") ?? body.AxialTilt;
            body.TidalLock = ReadJsonNullableBool(data, "TidalLock") ?? body.TidalLock;
            if (data.TryGetProperty("Materials", out _))
                body.Materials = ReadExplorationMaterials(data, "Materials", "Name", "Name_Localised");
            if (data.TryGetProperty("AtmosphereComposition", out _))
                body.AtmosphereComposition = ReadExplorationMaterials(data, "AtmosphereComposition", "Name", "Name_Localised");
            if (data.TryGetProperty("Composition", out var composition) &&
                composition.ValueKind == JsonValueKind.Object)
            {
                body.Composition = new ExplorationComposition
                {
                    Ice = TryGetStatusDouble(composition, "Ice"),
                    Rock = TryGetStatusDouble(composition, "Rock"),
                    Metal = TryGetStatusDouble(composition, "Metal")
                };
            }
            if (data.TryGetProperty("Rings", out var rings) && rings.ValueKind == JsonValueKind.Array)
            {
                body.Rings = rings.EnumerateArray().Select(ring => new ExplorationRingItem
                {
                    Name = GetJournalText(ring, "Name_Localised", "Name") ?? "",
                    RingClass = GetJournalText(ring, "RingClass") ?? "",
                    MassMegatons = TryGetStatusDouble(ring, "MassMT"),
                    InnerRadiusMeters = TryGetStatusDouble(ring, "InnerRad"),
                    OuterRadiusMeters = TryGetStatusDouble(ring, "OuterRad")
                }).ToList();
            }
            body.ReserveLevel = GetJournalRawText(data, "ReserveLevel") ?? body.ReserveLevel;
            body.Landable = ReadJsonNullableBool(data, "Landable") ?? body.Landable;
            body.WasDiscovered = ReadJsonNullableBool(data, "WasDiscovered") ?? body.WasDiscovered;
            body.WasMapped = ReadJsonNullableBool(data, "WasMapped") ?? body.WasMapped;
            body.WasFootfalled = ReadJsonNullableBool(data, "WasFootfalled") ?? body.WasFootfalled;
        }
        else if (eventType == "SAAScanComplete")
        {
            body.HasCompletedMapping = true;
            body.MappingWasEfficient =
                TryGetJournalInt(data, "ProbesUsed", out int probesUsed) &&
                TryGetJournalInt(data, "EfficiencyTarget", out int efficiencyTarget) &&
                efficiencyTarget > 0 &&
                probesUsed <= efficiencyTarget;
        }
        else if (eventType is "FSSBodySignals" or "SAASignalsFound")
        {
            if (data.TryGetProperty("Signals", out var signals) &&
                signals.ValueKind == JsonValueKind.Array)
            {
                body.BiologicalSignalCount = 0;
                body.GeologicalSignalCount = 0;
                foreach (var signal in signals.EnumerateArray())
                {
                    if (!TryGetJournalInt(signal, "Count", out int count) || count < 0)
                        continue;

                    string? rawType = GetJournalRawText(signal, "Type");
                    string? locType = GetJournalRawText(signal, "Type_Localised");
                    string combinedType = $"{rawType} {locType}";
                    if (combinedType.Contains("Biological", StringComparison.OrdinalIgnoreCase) ||
                        combinedType.Contains("Biológ", StringComparison.OrdinalIgnoreCase) ||
                        combinedType.Contains("Biolog", StringComparison.OrdinalIgnoreCase) ||
                        combinedType.Contains("Биолог", StringComparison.OrdinalIgnoreCase))
                        body.BiologicalSignalCount += count;
                    else if (combinedType.Contains("Geological", StringComparison.OrdinalIgnoreCase) ||
                             combinedType.Contains("Geológ", StringComparison.OrdinalIgnoreCase) ||
                             combinedType.Contains("Geolog", StringComparison.OrdinalIgnoreCase) ||
                             combinedType.Contains("Геолог", StringComparison.OrdinalIgnoreCase))
                        body.GeologicalSignalCount += count;
                    else if (count > 0 &&
                             (combinedType.Contains("Station", StringComparison.OrdinalIgnoreCase) ||
                              combinedType.Contains("Installation", StringComparison.OrdinalIgnoreCase) ||
                              combinedType.Contains("Outpost", StringComparison.OrdinalIgnoreCase) ||
                              combinedType.Contains("Megaship", StringComparison.OrdinalIgnoreCase) ||
                              combinedType.Contains("Instalación", StringComparison.OrdinalIgnoreCase) ||
                              combinedType.Contains("Estación", StringComparison.OrdinalIgnoreCase)))
                    {
                        string sigLabel = !string.IsNullOrWhiteSpace(locType) ? locType : (rawType ?? "Orbital Installation");
                        if (!body.Stations.Contains(sigLabel, StringComparer.OrdinalIgnoreCase))
                            body.Stations.Add(sigLabel);
                    }
                }
            }

            if (data.TryGetProperty("Genuses", out var genuses) &&
                genuses.ValueKind == JsonValueKind.Array)
            {
                foreach (var genus in genuses.EnumerateArray())
                {
                    string? name = GetJournalText(genus, "Genus_Localised", "Genus");
                    if (!string.IsNullOrWhiteSpace(name) &&
                        !body.Genuses.Contains(name, StringComparer.OrdinalIgnoreCase))
                        body.Genuses.Add(name);
                }
            }
        }
        else if (eventType == "ScanOrganic")
        {
            string scanType = GetJournalRawText(data, "ScanType") ?? "";
            string? species = GetJournalText(data, "Species_Localised", "Species");
            string? genusName = GetJournalText(data, "Genus_Localised", "Genus");
            string? rawSpecies = GetJournalRawText(data, "Species");
            string? rawGenus = GetJournalRawText(data, "Genus");
            string lookupKey = $"{rawSpecies} {rawGenus} {species} {genusName}".Trim();
            if (!isHistoryRestore &&
                (scanType.Equals("Log", StringComparison.OrdinalIgnoreCase) ||
                 scanType.Equals("Sample", StringComparison.OrdinalIgnoreCase)))
            {
                bool isFirst = scanType.Equals("Log", StringComparison.OrdinalIgnoreCase);
                string speciesDisplay = species ?? genusName ?? "";
                if (isFirst || _state.ExobiologyTracker is null ||
                    !string.Equals(_state.ExobiologyTracker.Species, speciesDisplay, StringComparison.OrdinalIgnoreCase))
                {
                    _activeExoSampleCoords.Clear();
                    ResetExoProjectionCache();
                }

                if (_state.HasLatLong)
                    _activeExoSampleCoords.Add((_state.Latitude, _state.Longitude));
                ResetExoProjectionCache();

                int sampleNumber = isFirst ? 1 : Math.Min(2, (_state.ExobiologyTracker?.SamplesCollected ?? 1) + 1);
                _state.ExobiologyTracker = new ExobiologyTrackerState
                {
                    Species = speciesDisplay,
                    Genus = genusName ?? "",
                    BodyName = body.BodyName,
                    SamplesCollected = sampleNumber,
                    RequiredDistanceMeters = ExobiologyPredictor.GetRequiredDistanceMeters(lookupKey),
                    CurrentDistanceMeters = 0,
                    LastSampleLatitude = _state.HasLatLong ? _state.Latitude : null,
                    LastSampleLongitude = _state.HasLatLong ? _state.Longitude : null,
                    PlayerHeadingDegrees = _state.Heading,
                    SamplePoints = _state.HasLatLong && _state.PlanetRadius > 0
                        ? ExobiologyTrackerState.ProjectSamplePoints(_activeExoSampleCoords, _state.Latitude, _state.Longitude, _state.Heading, _state.PlanetRadius)
                        : new List<ExoSamplePoint>()
                };
            }
            else if (scanType.Equals("Analyse", StringComparison.OrdinalIgnoreCase))
            {
                if (!isHistoryRestore)
                {
                    _sessionOrganicsAnalysed++;
                    _sessionStatsChanged = true;
                }
                if (!string.IsNullOrWhiteSpace(species) &&
                    !body.AnalysedSpecies.Contains(species, StringComparer.OrdinalIgnoreCase))
                    body.AnalysedSpecies.Add(species);
                if (!string.IsNullOrWhiteSpace(genusName) &&
                    !body.Genuses.Contains(genusName, StringComparer.OrdinalIgnoreCase))
                    body.Genuses.Add(genusName);
                body.BiologicalSignalCount = Math.Max(1, body.BiologicalSignalCount);

                if (!isHistoryRestore)
                {
                    _activeExoSampleCoords.Clear();
                    ResetExoProjectionCache();
                    _state.ExobiologyTracker = null;

                    string rawSp = rawSpecies ?? species ?? rawGenus ?? genusName ?? "organic";
                    string exoKey = $"{id}:{rawSp}";
                    if (!_unsoldExobiologyByKey.ContainsKey(exoKey))
                    {
                        bool firstFootfall = body.WasFootfalled.HasValue
                            ? !body.WasFootfalled.Value
                            : (body.WasDiscovered == false || body.WasMapped == false);
                        long credits = ExobiologyPredictor.EstimateSpeciesCredits(lookupKey, firstFootfall);
                        _unsoldExobiologyByKey[exoKey] = (systemName, rawSp, credits);
                        _state.UnsoldExobiologyCredits = JournalEventHelpers.SaturatingAdd(_state.UnsoldExobiologyCredits, credits, 0, 0);
                    }
                }
            }
        }

        ExplorationValueEstimator.UpdateEstimate(body, updateInsights: false);
        if (!isHistoryRestore)
            _pendingInsightBodyKeys.Add(id);
        bool isNavBeaconScan = eventType == "Scan" &&
            string.Equals(GetJournalRawText(data, "ScanType"), "NavBeaconDetail", StringComparison.OrdinalIgnoreCase);
        if (!isHistoryRestore &&
            eventType is "Scan" or "SAAScanComplete" &&
            !isNavBeaconScan &&
            body.EstimatedCredits is long estCredits &&
            estCredits > 0)
        {
            bool hadPrev = _unsoldCartographyByBody.TryGetValue(id, out var prev);
            _unsoldCartographyByBody[id] = (systemName, estCredits);
            if (!hadPrev)
            {
                _state.UnsoldCartographyCredits = JournalEventHelpers.SaturatingAdd(_state.UnsoldCartographyCredits, estCredits, 0, 0);
            }
            else if (_state.UnsoldCartographyCredits < long.MaxValue)
            {
                if (estCredits >= prev.Credits)
                    _state.UnsoldCartographyCredits = JournalEventHelpers.SaturatingAdd(_state.UnsoldCartographyCredits, estCredits - prev.Credits, 0, 0);
                else
                    _state.UnsoldCartographyCredits = Math.Max(0L, _state.UnsoldCartographyCredits - (prev.Credits - estCredits));
            }
            else if (estCredits < prev.Credits)
            {
                _state.UnsoldCartographyCredits = _unsoldCartographyByBody.Values.Aggregate(0L, static (acc, v) => JournalEventHelpers.SaturatingAdd(acc, v.Credits, 0, 0));
            }
        }
        _explorationBodiesChanged = true;
    }

    private bool FlushPendingBodyInsights()
    {
        if (_pendingInsightBodyKeys.Count == 0)
            return false;

        string? singleSystem = null;
        List<ExplorationBodyItem>? singleList = null;
        Dictionary<string, List<ExplorationBodyItem>>? multiGroups = null;

        foreach (string key in _pendingInsightBodyKeys)
        {
            if (!_explorationBodies.TryGetValue(key, out var body))
                continue;
            string sysName = body.SystemName ?? "";
            if (multiGroups is not null)
            {
                if (!multiGroups.TryGetValue(sysName, out var list))
                {
                    list = new List<ExplorationBodyItem>();
                    multiGroups[sysName] = list;
                }
                list.Add(body);
            }
            else if (singleList is null)
            {
                singleSystem = sysName;
                singleList = new List<ExplorationBodyItem> { body };
            }
            else if (string.Equals(singleSystem, sysName, StringComparison.OrdinalIgnoreCase))
            {
                singleList.Add(body);
            }
            else
            {
                multiGroups = new Dictionary<string, List<ExplorationBodyItem>>(StringComparer.OrdinalIgnoreCase)
                {
                    [singleSystem!] = singleList,
                    [sysName] = [body]
                };
                singleSystem = null;
                singleList = null;
            }
        }
        _pendingInsightBodyKeys.Clear();

        if (singleList is null && multiGroups is null)
            return false;

        var (anomalyCfg, anomalyLang) = ReadAnomalyConfigSnapshot();

        void ProcessGroup(string sysName, List<ExplorationBodyItem> bodies)
        {
            var sysBodies = GetSystemBodies(sysName);
            bool matchesCurrentBoxel =
                string.Equals(sysName, _state.CurrentSystem, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(_currentBoxelPrefix) &&
                 BoxelSurveyService.TryParseProceduralSystem(sysName, out var sbInfo) &&
                 sbInfo is not null &&
                 string.Equals(sbInfo.BoxelPrefix, _currentBoxelPrefix, StringComparison.OrdinalIgnoreCase));

            foreach (var b in bodies)
            {
                var hits = ExobiologyPredictor.UpdateBodyInsights(b, sysBodies, anomalyCfg, anomalyLang);
                if (matchesCurrentBoxel && hits.Any(static h => h.IsHeliumRichBoxel))
                    _state.CurrentBoxelHeliumRich = true;
            }
        }

        if (singleList is not null)
        {
            ProcessGroup(singleSystem!, singleList);
        }
        else
        {
            foreach (var kv in multiGroups!)
                ProcessGroup(kv.Key, kv.Value);
        }

        _explorationBodiesChanged = true;
        return true;
    }

    public void RebuildExplorationBodiesSnapshot()
    {
        var currentSystemBodies = GetSystemBodies(_state.CurrentSystem, celestialOnly: true);
        _state.SystemScannedBodies = currentSystemBodies.Count(static item => !item.IsExternalOnly);
        _state.ExplorationBodies = currentSystemBodies
            .OrderBy(static item => item.BodyId ?? int.MaxValue)
            .ThenBy(static item => item.BodyName, StringComparer.CurrentCultureIgnoreCase)
            .Select(static item => item.Snapshot())
            .ToList();
        _explorationBodiesChanged = false;
    }

    private List<ExplorationBodyItem> GetSystemBodies(string? systemName, bool celestialOnly = false)
    {
        var result = new List<ExplorationBodyItem>();
        if (string.IsNullOrWhiteSpace(systemName) ||
            !_bodyKeysBySystem.TryGetValue(systemName, out var keys) ||
            keys.Count == 0)
        {
            return result;
        }

        foreach (string key in keys)
        {
            if (_explorationBodies.TryGetValue(key, out var item) &&
                (!celestialOnly || !IsNonCelestialBody(item.BodyName, item.BodyType)))
            {
                result.Add(item);
            }
        }
        return result;
    }

    private void ClearExplorationBodyTracking()
    {
        _explorationBodies.Clear();
        _explorationBodiesByNormName.Clear();
        _bodyKeysBySystem.Clear();
        _explorationBodyOrder.Clear();
        _explorationHistoryResolvedSystems.Clear();
        _pendingInsightBodyKeys.Clear();
        _pendingStationsByBodyKey.Clear();
    }

    private static bool IsNonCelestialBody(string? bodyName, string? bodyType)
    {
        string name = bodyName ?? "";
        string type = bodyType ?? "";
        if (type.Contains("Barycentre", StringComparison.OrdinalIgnoreCase) ||
            type.Contains("Belt", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("Ring", StringComparison.OrdinalIgnoreCase))
            return true;

        if (name.Contains("Belt Cluster", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(" Belt", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(" Ring", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static void ApplyParentsHierarchy(ExplorationBodyItem body, List<ExplorationParentRef> parents)
    {
        body.Parents = new List<ExplorationParentRef>(parents);
        body.HierarchyDepth = parents.Count;
        body.DirectParentBodyId = null;
        body.DirectParentType = "";
        body.BarycentreId = null;
        body.HostStarBodyId = null;
        body.ParentPlanetBodyId = null;

        for (int pIdx = 0; pIdx < parents.Count; pIdx++)
        {
            var p = parents[pIdx];
            if (pIdx == 0)
            {
                body.DirectParentType = p.Type;
                body.DirectParentBodyId = p.BodyId;
                if (p.Type.Equals("Null", StringComparison.OrdinalIgnoreCase))
                    body.BarycentreId = p.BodyId;
            }
            if (body.ParentPlanetBodyId is null && p.Type.Equals("Planet", StringComparison.OrdinalIgnoreCase))
                body.ParentPlanetBodyId = p.BodyId;
            if (body.HostStarBodyId is null && p.Type.Equals("Star", StringComparison.OrdinalIgnoreCase))
                body.HostStarBodyId = p.BodyId;
        }
    }

    private void TryRecordLocalBodyStationOrSettlement(string eventType, JsonElement data)
    {
        if (eventType == "SupercruiseExit")
        {
            string? bodyType = GetJournalRawText(data, "BodyType");
            if (!string.Equals(bodyType, "Station", StringComparison.OrdinalIgnoreCase))
                return;
        }

        string? stationType = GetJournalRawText(data, "StationType");
        if (!string.IsNullOrWhiteSpace(stationType) &&
            (stationType.Contains("FleetCarrier", StringComparison.OrdinalIgnoreCase) ||
             stationType.Contains("SquadronCarrier", StringComparison.OrdinalIgnoreCase) ||
             stationType.Equals("OnFootSettlement", StringComparison.OrdinalIgnoreCase) ||
             stationType.Contains("Crater", StringComparison.OrdinalIgnoreCase) ||
             stationType.Contains("Surface", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        string? stationName = eventType == "SupercruiseExit"
            ? GetJournalText(data, "Body_Localised", "Body")
            : GetJournalText(data, "StationName_Localised", "StationName");
        if (string.IsNullOrWhiteSpace(stationName))
            return;

        string? bodyName = eventType == "SupercruiseExit"
            ? null
            : (GetJournalRawText(data, "BodyName") ?? GetJournalRawText(data, "Body"));
        int? bodyId = TryGetJournalInt(data, "BodyID", out int parsedId) ? parsedId : null;
        if (string.IsNullOrWhiteSpace(bodyName) && !bodyId.HasValue)
            return;

        string systemName = GetJournalRawText(data, "StarSystem") ?? _state.CurrentSystem;
        string systemAddress = GetJournalIdentifier(data, "SystemAddress") ?? _currentSystemAddress ?? systemName;

        void QueuePending(string pKey)
        {
            if (!_pendingStationsByBodyKey.TryGetValue(pKey, out var pList))
            {
                if (_pendingStationsByBodyKey.Count >= MaxPendingStationKeys)
                {
                    string? oldestKey = _pendingStationsByBodyKey.Keys.FirstOrDefault();
                    if (!string.IsNullOrEmpty(oldestKey))
                        _pendingStationsByBodyKey.Remove(oldestKey);
                }
                pList = new List<string>();
                _pendingStationsByBodyKey[pKey] = pList;
            }
            if (!pList.Contains(stationName, StringComparer.OrdinalIgnoreCase))
                pList.Add(stationName);
        }
        if (bodyId.HasValue)
            QueuePending($"{systemAddress}:{bodyId.Value}");
        if (!string.IsNullOrWhiteSpace(bodyName))
            QueuePending($"{systemName}::{bodyName}");

        ExplorationBodyItem? target = null;
        if (bodyId.HasValue && _explorationBodies.TryGetValue($"{systemAddress}:{bodyId.Value}", out var byId))
            target = byId;
        if (target is null && !string.IsNullOrWhiteSpace(bodyName))
            TryFindExplorationBodyByName(systemName, bodyName, out _, out target);

        if (target is not null && !target.Stations.Contains(stationName, StringComparer.OrdinalIgnoreCase))
        {
            target.Stations.Add(stationName);
            _explorationBodiesChanged = true;
        }
    }

    private static bool IsDisplayableStationEntry(string? stationEntry)
    {
        if (string.IsNullOrWhiteSpace(stationEntry))
            return false;
        int openIdx = stationEntry.LastIndexOf('(');
        int closeIdx = stationEntry.LastIndexOf(')');
        if (openIdx < 0 || closeIdx <= openIdx)
            return false;
        string typePart = stationEntry[(openIdx + 1)..closeIdx].Trim();
        return SpanshSystemDataService.IsSystemMapDisplayableStationType(typePart);
    }

    private void AttachPendingLocalStations(ExplorationBodyItem body, string systemAddress)
    {
        void MergeFromKey(string pKey)
        {
            if (_pendingStationsByBodyKey.TryGetValue(pKey, out var list))
            {
                foreach (string st in list)
                {
                    if (!body.Stations.Contains(st, StringComparer.OrdinalIgnoreCase))
                        body.Stations.Add(st);
                }
            }
        }
        if (body.BodyId.HasValue)
            MergeFromKey($"{systemAddress}:{body.BodyId.Value}");
        if (!string.IsNullOrWhiteSpace(body.BodyName))
        {
            MergeFromKey($"{body.SystemName}::{body.BodyName}");
            if (string.Equals(body.BodyName, $"{body.SystemName} A", StringComparison.OrdinalIgnoreCase))
                MergeFromKey($"{body.SystemName}::{body.SystemName}");
        }
    }

    private static string? ExtractStarCodeFromExternalType(string? externalType)
    {
        if (string.IsNullOrWhiteSpace(externalType))
            return null;

        string t = externalType.Trim();
        if (t.Contains("Black Hole", StringComparison.OrdinalIgnoreCase)) return "H";
        if (t.Contains("Neutron", StringComparison.OrdinalIgnoreCase)) return "N";
        if (t.Contains("White Dwarf", StringComparison.OrdinalIgnoreCase)) return "D";
        if (t.Contains("Wolf-Rayet", StringComparison.OrdinalIgnoreCase)) return "W";
        if (t.Contains("T Tauri", StringComparison.OrdinalIgnoreCase)) return "TTS";
        if (t.Contains("Herbig", StringComparison.OrdinalIgnoreCase)) return "AeBe";
        if (t.Contains("Carbon", StringComparison.OrdinalIgnoreCase) || t.StartsWith("C-", StringComparison.OrdinalIgnoreCase)) return "C";

        if ((t.Contains("Star", StringComparison.OrdinalIgnoreCase) ||
             t.Contains("dwarf", StringComparison.OrdinalIgnoreCase) ||
             t.Contains("giant", StringComparison.OrdinalIgnoreCase)) &&
            !t.Contains("Gas giant", StringComparison.OrdinalIgnoreCase) &&
            !t.Contains("Water giant", StringComparison.OrdinalIgnoreCase))
        {
            int spaceIdx = t.IndexOf(' ');
            string firstToken = (spaceIdx > 0 ? t[..spaceIdx] : t).Trim().ToUpperInvariant();
            if (firstToken.EndsWith("-TYPE", StringComparison.Ordinal))
                firstToken = firstToken[..^5];
            if (firstToken is "O" or "B" or "A" or "F" or "G" or "K" or "M" or "L" or "T" or "Y" or "S" or "MS" or "CN" or "CJ")
                return firstToken;
            if (firstToken.Length == 2 && firstToken[0] is 'D' or 'W' or 'C')
                return firstToken;
            return "G";
        }

        return null;
    }

    private static string NormalizeExplorationBodyName(string systemName, string bodyName)
    {
        if (string.IsNullOrWhiteSpace(systemName) ||
            bodyName.Length != systemName.Length + 2 ||
            !bodyName.StartsWith(systemName, StringComparison.OrdinalIgnoreCase))
        {
            return bodyName;
        }
        return (bodyName[^2] == ' ' && (bodyName[^1] == 'A' || bodyName[^1] == 'a'))
            ? systemName
            : bodyName;
    }

    private bool TryFindExplorationBodyByName(
        string systemName,
        string bodyName,
        out string? key,
        out ExplorationBodyItem? body)
    {
        var nameKey = new ExplorationBodyNameKey(systemName, NormalizeExplorationBodyName(systemName, bodyName));
        if (_explorationBodiesByNormName.TryGetValue(nameKey, out string? existingKey) &&
            _explorationBodies.TryGetValue(existingKey, out var existingBody))
        {
            key = existingKey;
            body = existingBody;
            return true;
        }
        key = null;
        body = null;
        return false;
    }

    private void IndexExplorationBody(string key, ExplorationBodyItem body)
    {
        if (string.IsNullOrWhiteSpace(body.SystemName))
            return;

        if (!_bodyKeysBySystem.TryGetValue(body.SystemName, out var sysKeys))
        {
            sysKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _bodyKeysBySystem[body.SystemName] = sysKeys;
        }
        sysKeys.Add(key);

        if (!string.IsNullOrWhiteSpace(body.BodyName))
            _explorationBodiesByNormName[new ExplorationBodyNameKey(body.SystemName, NormalizeExplorationBodyName(body.SystemName, body.BodyName))] = key;
    }

    private void UnindexExplorationBody(string key, ExplorationBodyItem body)
    {
        if (string.IsNullOrWhiteSpace(body.SystemName))
            return;

        if (_bodyKeysBySystem.TryGetValue(body.SystemName, out var sysKeys))
        {
            sysKeys.Remove(key);
            if (sysKeys.Count == 0)
                _bodyKeysBySystem.Remove(body.SystemName);
        }

        if (string.IsNullOrWhiteSpace(body.BodyName))
            return;
        var nk = new ExplorationBodyNameKey(body.SystemName, NormalizeExplorationBodyName(body.SystemName, body.BodyName));
        if (_explorationBodiesByNormName.TryGetValue(nk, out string? mapped) &&
            string.Equals(mapped, key, StringComparison.OrdinalIgnoreCase))
            _explorationBodiesByNormName.Remove(nk);
    }

    private void UpdateExplorationBodyIdentity(ExplorationBodyItem body, string systemName, string bodyName)
    {
        if (string.Equals(body.SystemName, systemName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(body.BodyName, bodyName, StringComparison.OrdinalIgnoreCase))
            return;

        UnindexExplorationBody(body.Id, body);
        body.SystemName = systemName;
        body.BodyName = bodyName;
        IndexExplorationBody(body.Id, body);
    }

    private void RenameExplorationBodyKey(string oldKey, string newKey, ExplorationBodyItem body)
    {
        if (_explorationBodies.TryGetValue(oldKey, out var cur))
            UnindexExplorationBody(oldKey, cur);
        _explorationBodies.Remove(oldKey);
        if (_pendingInsightBodyKeys.Remove(oldKey))
            _pendingInsightBodyKeys.Add(newKey);
        body.Id = newKey;
        _explorationBodies[newKey] = body;
        _explorationBodyOrder.Enqueue(newKey);
        IndexExplorationBody(newKey, body);
        TrimExplorationBodyCache();
    }

    private void AddOrReplaceExplorationBody(string key, ExplorationBodyItem body)
    {
        if (_explorationBodies.TryGetValue(key, out var prev))
            UnindexExplorationBody(key, prev);
        _explorationBodies[key] = body;
        _explorationBodyOrder.Enqueue(key);
        IndexExplorationBody(key, body);
        TrimExplorationBodyCache();
    }

    private void RemoveExplorationBody(string key)
    {
        _pendingInsightBodyKeys.Remove(key);
        if (_explorationBodies.Remove(key, out var removed))
            UnindexExplorationBody(key, removed);
    }

    private bool PruneExplorationBodies(Func<ExplorationBodyItem, bool> predicate)
    {
        var matchingKeys = new List<string>();
        foreach (var kv in _explorationBodies)
        {
            if (predicate(kv.Value))
                matchingKeys.Add(kv.Key);
        }
        if (matchingKeys.Count == 0)
            return false;

        foreach (string key in matchingKeys)
            RemoveExplorationBody(key);

        if (_explorationBodyOrder.Count > 0)
        {
            var removedSet = new HashSet<string>(matchingKeys, StringComparer.OrdinalIgnoreCase);
            int remaining = _explorationBodyOrder.Count;
            for (int i = 0; i < remaining; i++)
            {
                string queued = _explorationBodyOrder.Dequeue();
                if (!removedSet.Contains(queued))
                    _explorationBodyOrder.Enqueue(queued);
            }
        }
        return true;
    }

    private void TrimExplorationBodyCache()
    {
        if (_explorationBodies.Count <= 2000 && _explorationBodyOrder.Count <= 2500)
            return;

        int maxDrain = _explorationBodyOrder.Count;
        while ((_explorationBodies.Count > 2000 || _explorationBodyOrder.Count > 2500) && maxDrain-- > 0 && _explorationBodyOrder.Count > 0)
        {
            string candidateKey = _explorationBodyOrder.Dequeue();
            if (!_explorationBodies.TryGetValue(candidateKey, out var item))
                continue;
            if (!string.Equals(item.Id, candidateKey, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.IsNullOrWhiteSpace(_state.CurrentSystem) &&
                string.Equals(item.SystemName, _state.CurrentSystem, StringComparison.OrdinalIgnoreCase))
            {
                _explorationBodyOrder.Enqueue(candidateKey);
                continue;
            }
            RemoveExplorationBody(candidateKey);
        }
    }

    public bool SyncEdsmSystemBodies(string systemName, string? systemAddress, IReadOnlyList<SpanshBodySummary> bodies)
    {
        if (string.IsNullOrWhiteSpace(systemName) || bodies.Count == 0)
            return false;

        if (!string.Equals(_state.CurrentSystem, systemName, StringComparison.OrdinalIgnoreCase))
            return false;

        string sysAddr = !string.IsNullOrWhiteSpace(systemAddress)
            ? systemAddress
            : (!string.IsNullOrWhiteSpace(_state.SystemAddress) ? _state.SystemAddress : systemName);
        bool addedAny = false;
        foreach (var eb in bodies)
        {
            if (string.IsNullOrWhiteSpace(eb.Name) || IsNonCelestialBody(eb.Name, eb.Type))
                continue;

            bool alreadyExists =
                (eb.BodyId.HasValue && _explorationBodies.ContainsKey($"{sysAddr}:{eb.BodyId.Value}")) ||
                TryFindExplorationBodyByName(systemName, eb.Name, out _, out _);
            if (alreadyExists)
                continue;

            string? starCode = ExtractStarCodeFromExternalType(eb.Type);
            string key = eb.BodyId.HasValue ? $"{sysAddr}:{eb.BodyId.Value}" : $"{sysAddr}:edsm:{eb.Name}";
            var item = new ExplorationBodyItem
            {
                Id = key,
                BodyId = eb.BodyId,
                DataSource = "EDSM",
                SystemName = systemName,
                BodyName = eb.Name,
                StarType = starCode ?? "",
                PlanetClass = starCode is null ? eb.Type : "",
                DistanceFromArrivalLs = eb.DistanceToArrival,
                Landable = eb.IsLandable,
                SurfaceGravity = eb.SurfaceGravity,
                SurfaceTemperatureKelvin = eb.SurfaceTemperature,
                AtmosphereType = eb.AtmosphereType ?? "",
                Rings = eb.HasRings ? new List<ExplorationRingItem> { new() { Name = "Ring" } } : new List<ExplorationRingItem>()
            };
            AddOrReplaceExplorationBody(key, item);
            addedAny = true;
        }

        if (addedAny)
        {
            RebuildExplorationBodiesSnapshot();
            _state.LastUpdated = _timeProvider.GetUtcNow().UtcDateTime;
        }
        return addedAny;
    }

    public bool SyncSpanshSystemBodies(SpanshSystemSnapshot? snapshot)
    {
        if (snapshot is not null)
        {
            string checkSysAddr = snapshot.Id64 > 0 ? snapshot.Id64.ToString(CultureInfo.InvariantCulture) : "";
            bool addrMatches = !string.IsNullOrWhiteSpace(_state.SystemAddress) &&
                !string.IsNullOrWhiteSpace(checkSysAddr) &&
                string.Equals(_state.SystemAddress, checkSysAddr, StringComparison.Ordinal);
            bool nameMatches = !string.IsNullOrWhiteSpace(snapshot.Name) &&
                string.Equals(_state.CurrentSystem, snapshot.Name, StringComparison.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(_state.SystemAddress))
            {
                if (!addrMatches && !nameMatches)
                    return false;
            }
            else if (!string.IsNullOrWhiteSpace(_state.CurrentSystem) &&
                     !string.Equals(_state.CurrentSystem, "---", StringComparison.Ordinal) &&
                     !string.IsNullOrWhiteSpace(snapshot.Name) &&
                     !nameMatches)
            {
                return false;
            }
        }

        PruneExplorationBodies(static body => body.IsSpanshOnly);

        if (snapshot is null)
        {
            foreach (var body in _explorationBodies.Values)
            {
                if (string.Equals(body.DataSource, "Local+Spansh", StringComparison.OrdinalIgnoreCase))
                    body.DataSource = "Local";
            }
            RebuildExplorationBodiesSnapshot();
            _state.LastUpdated = _timeProvider.GetUtcNow().UtcDateTime;
            return true;
        }

        string sysName = !string.IsNullOrWhiteSpace(snapshot.Name) ? snapshot.Name : _state.CurrentSystem;
        string sysAddr = snapshot.Id64 > 0
            ? snapshot.Id64.ToString(CultureInfo.InvariantCulture)
            : (!string.IsNullOrWhiteSpace(_state.SystemAddress) ? _state.SystemAddress : sysName);

        Dictionary<string, List<string>>? stationsByNormBody = null;
        if (snapshot.Stations is { Count: > 0 })
        {
            stationsByNormBody = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var st in snapshot.Stations)
            {
                if (string.IsNullOrWhiteSpace(st.Name) ||
                    string.IsNullOrWhiteSpace(st.BodyName) ||
                    !SpanshSystemDataService.IsSystemMapDisplayableStationType(st.Type))
                {
                    continue;
                }
                string normBody = NormalizeExplorationBodyName(sysName, st.BodyName);
                if (!stationsByNormBody.TryGetValue(normBody, out var list))
                {
                    list = new List<string>();
                    stationsByNormBody[normBody] = list;
                }
                string formatted = string.IsNullOrWhiteSpace(st.Type) ? st.Name : $"{st.Name} ({st.Type})";
                if (!list.Contains(formatted, StringComparer.OrdinalIgnoreCase))
                    list.Add(formatted);
            }
        }

        foreach (var sb in snapshot.Bodies)
        {
            if (string.IsNullOrWhiteSpace(sb.Name) || IsNonCelestialBody(sb.Name, sb.Type))
                continue;

            var bodyStations = new List<string>();
            if (sb.StationNames is { Count: > 0 })
            {
                foreach (string rawSt in sb.StationNames)
                {
                    if (IsDisplayableStationEntry(rawSt))
                        bodyStations.Add(rawSt);
                }
            }
            if (bodyStations.Count == 0 &&
                stationsByNormBody is not null &&
                stationsByNormBody.TryGetValue(NormalizeExplorationBodyName(sysName, sb.Name), out var pregrouped))
            {
                bodyStations.AddRange(pregrouped);
            }

            ExplorationBodyItem? existing = null;
            if (sb.BodyId.HasValue && _explorationBodies.TryGetValue($"{sysAddr}:{sb.BodyId.Value}", out var byId))
                existing = byId;
            else
                TryFindExplorationBodyByName(sysName, sb.Name, out _, out existing);

            string? starCode = ExtractStarCodeFromExternalType(sb.Type);
            if (existing is not null)
            {
                if (!existing.IsExternalOnly)
                    existing.DataSource = "Local+Spansh";
                else if (string.Equals(existing.DataSource, "EDSM", StringComparison.OrdinalIgnoreCase))
                    existing.DataSource = "Spansh";

                existing.BodyId ??= sb.BodyId;
                if (string.IsNullOrWhiteSpace(existing.PlanetClass) && string.IsNullOrWhiteSpace(existing.StarType))
                {
                    if (starCode is not null) existing.StarType = starCode;
                    else existing.PlanetClass = sb.Type;
                }
                existing.DistanceFromArrivalLs ??= sb.DistanceToArrival;
                existing.Landable ??= sb.IsLandable;
                existing.SurfaceGravity ??= sb.SurfaceGravity;
                existing.SurfaceTemperatureKelvin ??= sb.SurfaceTemperature;
                if (string.IsNullOrWhiteSpace(existing.AtmosphereType) && !string.IsNullOrWhiteSpace(sb.AtmosphereType))
                    existing.AtmosphereType = sb.AtmosphereType;
                if (existing.Parents.Count == 0 && sb.Parents is { Count: > 0 })
                    ApplyParentsHierarchy(existing, sb.Parents);
                if (sb.BeltNames is { Count: > 0 })
                {
                    foreach (string beltName in sb.BeltNames)
                    {
                        if (!existing.Rings.Any(r => string.Equals(r.Name, beltName, StringComparison.OrdinalIgnoreCase)))
                            existing.Rings.Add(new ExplorationRingItem { Name = beltName, RingClass = "Belt" });
                    }
                }
                if (sb.HasRings && !existing.Rings.Any(static r => !r.Name.Contains("Belt", StringComparison.OrdinalIgnoreCase)))
                    existing.Rings.Add(new ExplorationRingItem { Name = "Ring" });
                if (bodyStations.Count > 0)
                {
                    foreach (string stName in bodyStations)
                    {
                        if (!existing.Stations.Contains(stName, StringComparer.OrdinalIgnoreCase))
                            existing.Stations.Add(stName);
                    }
                }
            }
            else
            {
                string key = sb.BodyId.HasValue ? $"{sysAddr}:{sb.BodyId.Value}" : $"{sysAddr}:spansh:{sb.Name}";
                var ringsList = new List<ExplorationRingItem>();
                if (sb.BeltNames is { Count: > 0 })
                {
                    foreach (string beltName in sb.BeltNames)
                        ringsList.Add(new ExplorationRingItem { Name = beltName, RingClass = "Belt" });
                }
                if (sb.HasRings)
                    ringsList.Add(new ExplorationRingItem { Name = "Ring" });

                var item = new ExplorationBodyItem
                {
                    Id = key,
                    BodyId = sb.BodyId,
                    DataSource = "Spansh",
                    SystemName = sysName,
                    BodyName = sb.Name,
                    StarType = starCode ?? "",
                    PlanetClass = starCode is null ? sb.Type : "",
                    DistanceFromArrivalLs = sb.DistanceToArrival,
                    Landable = sb.IsLandable,
                    SurfaceGravity = sb.SurfaceGravity,
                    SurfaceTemperatureKelvin = sb.SurfaceTemperature,
                    AtmosphereType = sb.AtmosphereType ?? "",
                    Rings = ringsList,
                    Stations = bodyStations
                };
                if (sb.Parents is { Count: > 0 })
                    ApplyParentsHierarchy(item, sb.Parents);
                AttachPendingLocalStations(item, sysAddr);
                AddOrReplaceExplorationBody(key, item);
            }
        }

        RebuildExplorationBodiesSnapshot();
        _state.LastUpdated = _timeProvider.GetUtcNow().UtcDateTime;
        return true;
    }

    public bool TryMarkExplorationHistoryRequested(string systemAddress) =>
        _explorationHistoryResolvedSystems.Add(systemAddress);

    public void ClearExplorationHistoryRequested(string systemAddress) =>
        _explorationHistoryResolvedSystems.Remove(systemAddress);

    public bool CompleteExplorationHistoryRestore(
        string systemAddress,
        IReadOnlyList<(string EventType, JsonElement Data)> restoredEvents)
    {
        if (!string.Equals(_currentSystemAddress, systemAddress, StringComparison.Ordinal))
        {
            _explorationHistoryResolvedSystems.Remove(systemAddress);
            return false;
        }

        foreach (var (eventType, data) in restoredEvents)
            UpdateExplorationBodyState(eventType, data, isHistoryRestore: true);

        var restoredSysBodies = GetSystemBodies(_state.CurrentSystem);
        if (restoredSysBodies.Count > 0)
        {
            var (anomalyCfg, anomalyLang) = ReadAnomalyConfigSnapshot();
            foreach (var restoredBody in restoredSysBodies)
            {
                var hits = ExobiologyPredictor.UpdateBodyInsights(restoredBody, restoredSysBodies, anomalyCfg, anomalyLang);
                if (hits.Any(static h => h.IsHeliumRichBoxel))
                    _state.CurrentBoxelHeliumRich = true;
            }
        }

        RebuildExplorationBodiesSnapshot();
        _state.LastUpdated = _timeProvider.GetUtcNow().UtcDateTime;
        return true;
    }

    private (AppConfig Config, string Language) ReadAnomalyConfigSnapshot()
    {
        var (enable, highG, ecc, shepherd, grazing, helium, lang) = ReadConfig(static c => (
            c.EnableAnomalyPredictor,
            c.AnomalyHighGravityThresholdG,
            c.AnomalyEccentricityThreshold,
            c.AnomalyEnableShepherdMoons,
            c.AnomalyEnableRingGrazing,
            c.AnomalyEnableHeliumRichBoxel,
            c.InterfaceLanguage));

        var key = (
            enable,
            BitConverter.DoubleToInt64Bits(highG),
            BitConverter.DoubleToInt64Bits(ecc),
            shepherd,
            grazing,
            helium);

        if (_cachedAnomalyConfig is null || _cachedAnomalyKey != key)
        {
            _cachedAnomalyKey = key;
            _cachedAnomalyConfig = new AppConfig
            {
                EnableAnomalyPredictor = enable,
                AnomalyHighGravityThresholdG = highG,
                AnomalyEccentricityThreshold = ecc,
                AnomalyEnableShepherdMoons = shepherd,
                AnomalyEnableRingGrazing = grazing,
                AnomalyEnableHeliumRichBoxel = helium
            };
        }

        return (_cachedAnomalyConfig, lang);
    }

    internal static (string Key, object?[] Arguments) BuildExplorationJournalSummary(string eventType, JsonElement root)
    {
        return eventType switch
        {
            "FSSDiscoveryScan" => (ReadJsonInt64(root, "BodyCount") ?? ReadJsonInt64(root, "Bodies")) is long bodies
                ? ("fssCount", new object?[] { bodies }) : ("fssComplete", Array.Empty<object?>()),
            "FSSAllBodiesFound" => ("allBodies", new object?[] { GetJournalRawText(root, "SystemName") }),
            "SAAScanComplete" => ReadJsonInt64(root, "ProbesUsed") is long probes
                ? ("mappingProbes", new object?[] { GetJournalRawText(root, "BodyName"), probes })
                : ("mapping", new object?[] { GetJournalRawText(root, "BodyName") }),
            "ScanOrganic" => (GetJournalRawText(root, "BodyName", "Body") ?? ReadJsonInt64(root, "Body")?.ToString(CultureInfo.InvariantCulture)) is string body
                ? ("organicBody", new object?[] { GetJournalRawText(root, "Species_Localised", "Species"), body })
                : ("organic", new object?[] { GetJournalRawText(root, "Species_Localised", "Species") }),
            "CodexEntry" => GetJournalRawText(root, "Region_Localised", "Region") is string region
                ? ("codexRegion", new object?[] { GetJournalRawText(root, "Name_Localised", "Name"), region })
                : ("codex", new object?[] { GetJournalRawText(root, "Name_Localised", "Name") }),
            "SellExplorationData" or "MultiSellExplorationData" => ReadJsonInt64(root, "TotalEarnings") is long earnings
                ? ("soldEarnings", new object?[] { earnings }) : ("sold", Array.Empty<object?>()),
            _ => ("explorationEvent", new object?[] { eventType })
        };
    }
}
