// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Exploration/ExplorationModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Domain models for celestial bodies, exobiology tracking, and surface bookmarks.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace HUDnopy.Models;

/// <summary>
/// Represents a single entry in the Elite Dangerous Journal Parents array (e.g., {"Null": 1}, {"Star": 0}, {"Planet": 4}).
/// </summary>
public sealed record ExplorationParentRef(string Type, int BodyId);

/// <summary>
/// Domain models for celestial bodies, exobiology tracking, and surface bookmarks.
/// </summary>
public class ExplorationBodyItem
{
    internal ExplorationBodyItem Snapshot()
    {
        var copy = (ExplorationBodyItem)MemberwiseClone();
        copy.Genuses = Genuses.Count == 0 ? new() : new List<string>(Genuses);
        copy.AnalysedSpecies = AnalysedSpecies.Count == 0 ? new() : new List<string>(AnalysedSpecies);
        copy.Materials = SnapshotList(Materials, static item => item.Snapshot());
        copy.AtmosphereComposition = SnapshotList(AtmosphereComposition, static item => item.Snapshot());
        copy.Composition = Composition.Snapshot();
        copy.Rings = SnapshotList(Rings, static item => item.Snapshot());
        copy.Anomalies = Anomalies.Count == 0 ? new() : new List<string>(Anomalies);
        copy.Parents = Parents.Count == 0 ? new() : new List<ExplorationParentRef>(Parents);
        copy.Stations = Stations.Count == 0 ? new() : new List<string>(Stations);
        return copy;
    }

    private static List<T> SnapshotList<T>(List<T> source, Func<T, T> cloneItem)
    {
        if (source.Count == 0)
            return new List<T>();
        var list = new List<T>(source.Count);
        foreach (var item in source)
            list.Add(cloneItem(item));
        return list;
    }
    public string Id { get; set; } = "";
    public int? BodyId { get; set; }
    public int HierarchyDepth { get; set; }
    public int? DirectParentBodyId { get; set; }
    public string DirectParentType { get; set; } = "";
    public int? BarycentreId { get; set; }
    public int? HostStarBodyId { get; set; }
    public int? ParentPlanetBodyId { get; set; }
    public List<ExplorationParentRef> Parents { get; set; } = new();
    public List<string> Stations { get; set; } = new();
    public string DataSource { get; set; } = "Local";
    [JsonIgnore]
    public bool IsSpanshOnly => string.Equals(DataSource, "Spansh", StringComparison.OrdinalIgnoreCase);
    [JsonIgnore]
    public bool IsExternalOnly => IsSpanshOnly || string.Equals(DataSource, "EDSM", StringComparison.OrdinalIgnoreCase);
    public string SystemName { get; set; } = "";
    public string BodyName { get; set; } = "";
    public string HierarchyName => HierarchyDepth <= 0 ? BodyName : $"{new string(' ', Math.Min(HierarchyDepth, 4) * 2)}└─ {BodyName}";
    public string PlanetClass { get; set; } = "";
    public string StarType { get; set; } = "";
    public double? MassEarth { get; set; }
    public double? StellarMass { get; set; }
    public double? RadiusMeters { get; set; }
    public double? SurfaceGravity { get; set; }
    public double? SurfaceTemperatureKelvin { get; set; }
    public double? SurfacePressure { get; set; }
    public double? AgeMillionsOfYears { get; set; }
    public double? DistanceFromArrivalLs { get; set; }
    public double? RotationPeriodSeconds { get; set; }
    public double? OrbitalPeriodSeconds { get; set; }
    public double? SemiMajorAxisMeters { get; set; }
    public double? Eccentricity { get; set; }
    public double? OrbitalInclination { get; set; }
    public double? Periapsis { get; set; }
    public double? MeanAnomalyDegrees { get; set; }
    public DateTimeOffset? ScanTimestampUtc { get; set; }
    public double? AxialTilt { get; set; }
    public bool? TidalLock { get; set; }
    public string BodyType => !string.IsNullOrWhiteSpace(PlanetClass) ? PlanetClass : StarType;
    public string TerraformState { get; set; } = "";
    public string Atmosphere { get; set; } = "";
    public string AtmosphereType { get; set; } = "";
    public string Volcanism { get; set; } = "";
    public bool? Landable { get; set; }
    public bool? WasDiscovered { get; set; }
    public bool? WasMapped { get; set; }
    public bool? WasFootfalled { get; set; }
    public bool HasCompletedMapping { get; set; }
    public bool? MappingWasEfficient { get; set; }
    public long? EstimatedCredits { get; set; }
    public string RewardEstimateBasis { get; set; } = "";
    public int BiologicalSignalCount { get; set; }
    public int GeologicalSignalCount { get; set; }
    public List<string> Genuses { get; set; } = new();
    public List<string> AnalysedSpecies { get; set; } = new();
    public string PredictedExobiology { get; set; } = "";
    public long? EstimatedExobiologyCredits { get; set; }
    public List<string> Anomalies { get; set; } = new();
    public bool IsVirginBioLandable => Landable == true && WasDiscovered == false && BiologicalSignalCount > 0;
    public List<ExplorationMaterialItem> Materials { get; set; } = new();
    public List<ExplorationMaterialItem> AtmosphereComposition { get; set; } = new();
    public ExplorationComposition Composition { get; set; } = new();
    public string ReserveLevel { get; set; } = "";
    public List<ExplorationRingItem> Rings { get; set; } = new();
    [JsonIgnore]
    public bool HasPristineRing =>
        !string.IsNullOrWhiteSpace(ReserveLevel) &&
        ReserveLevel.Contains("Pristine", StringComparison.OrdinalIgnoreCase) &&
        Rings is { Count: > 0 };
    [JsonIgnore]
    public string RadiusDisplay => RadiusMeters.HasValue && double.IsFinite(RadiusMeters.Value)
        ? $"{(RadiusMeters.Value / 1000).ToString("N0", ShipState.EsCulture)} km"
        : "---";
    [JsonIgnore]
    public string SurfaceGravityDisplay => SurfaceGravity.HasValue && double.IsFinite(SurfaceGravity.Value)
        ? $"{SurfaceGravity.Value.ToString("0.##", ShipState.EsCulture)} m/s²"
        : "---";
    [JsonIgnore]
    public string SurfaceTemperatureDisplay => SurfaceTemperatureKelvin.HasValue && double.IsFinite(SurfaceTemperatureKelvin.Value)
        ? $"{SurfaceTemperatureKelvin.Value.ToString("N0", ShipState.EsCulture)} K"
        : "---";
    public string AtmosphereDisplay => !string.IsNullOrWhiteSpace(AtmosphereType) ? AtmosphereType
        : !string.IsNullOrWhiteSpace(Atmosphere) ? Atmosphere
        : "---";
    [JsonIgnore]
    public string MaterialsDisplay => Materials.Count == 0
        ? "---"
        : string.Join(", ", Materials.Select(material =>
            double.IsFinite(material.Percent)
                ? $"{material.Name} {material.Percent.ToString("0.##", ShipState.EsCulture)}%"
                : material.Name));
    public string RingsDisplay => Rings.Count == 0
        ? "---"
        : string.Join(", ", Rings.Select(ring => string.IsNullOrWhiteSpace(ring.Name) ? ring.RingClass : ring.Name));
    [JsonIgnore]
    public string CompositionDisplay
    {
        get
        {
            if (!Composition.Ice.HasValue && !Composition.Rock.HasValue && !Composition.Metal.HasValue)
                return "—";
            var sb = new System.Text.StringBuilder(48);
            AppendPart(sb, FormatComposition("Hielo", Composition.Ice));
            AppendPart(sb, FormatComposition("Roca", Composition.Rock));
            AppendPart(sb, FormatComposition("Metal", Composition.Metal));
            return sb.Length == 0 ? "—" : sb.ToString();
        }
    }
    [JsonIgnore]
    public string AtmosphereCompositionDisplay => AtmosphereComposition.Count == 0
        ? "---"
        : string.Join(", ", AtmosphereComposition.Select(item =>
            double.IsFinite(item.Percent)
                ? $"{item.Name} {item.Percent.ToString("0.##", ShipState.EsCulture)}%"
                : item.Name));
    [JsonIgnore]
    public string OrbitalDetailsDisplay
    {
        get
        {
            var sb = new System.Text.StringBuilder(160);
            if (AgeMillionsOfYears.HasValue && double.IsFinite(AgeMillionsOfYears.Value)) AppendPart(sb, $"Edad: {FormatExplorationNumber(AgeMillionsOfYears)} Ma");
            if (RotationPeriodSeconds.HasValue && double.IsFinite(RotationPeriodSeconds.Value)) AppendPart(sb, $"Rotación: {FormatExplorationNumber(RotationPeriodSeconds)} s");
            if (OrbitalPeriodSeconds.HasValue && double.IsFinite(OrbitalPeriodSeconds.Value)) AppendPart(sb, $"Órbita: {FormatExplorationNumber(OrbitalPeriodSeconds)} s");
            if (DistanceFromArrivalLs.HasValue && double.IsFinite(DistanceFromArrivalLs.Value)) AppendPart(sb, $"Distancia de llegada: {FormatExplorationNumber(DistanceFromArrivalLs)} LS");
            if (SemiMajorAxisMeters.HasValue && double.IsFinite(SemiMajorAxisMeters.Value)) AppendPart(sb, $"Semieje mayor: {FormatExplorationNumber(SemiMajorAxisMeters)} m");
            if (Eccentricity.HasValue && double.IsFinite(Eccentricity.Value)) AppendPart(sb, $"Excentricidad: {Eccentricity.Value.ToString("0.###", ShipState.EsCulture)}");
            if (OrbitalInclination.HasValue && double.IsFinite(OrbitalInclination.Value)) AppendPart(sb, $"Inclinación: {OrbitalInclination.Value.ToString("0.##", ShipState.EsCulture)}°");
            if (AxialTilt.HasValue && double.IsFinite(AxialTilt.Value)) AppendPart(sb, $"Inclinación axial: {(AxialTilt.Value * (180.0 / Math.PI)).ToString("0.#", ShipState.EsCulture)}°");
            if (SurfacePressure.HasValue && double.IsFinite(SurfacePressure.Value)) AppendPart(sb, $"Presión superficial: {(SurfacePressure.Value < 10 ? SurfacePressure.Value.ToString("0.##", ShipState.EsCulture) : SurfacePressure.Value.ToString("N0", ShipState.EsCulture))} Pa");
            if (!string.IsNullOrWhiteSpace(Volcanism)) AppendPart(sb, $"Volcanismo: {Volcanism}");
            if (TidalLock.HasValue) AppendPart(sb, $"Bloqueo de marea: {(TidalLock.Value ? "Sí" : "No")}");
            return sb.Length == 0 ? "—" : sb.ToString();
        }
    }
    public string GenusesDisplay => string.Join(", ", Genuses);
    public string AnalysedSpeciesDisplay => string.Join(", ", AnalysedSpecies);
    public string DiscoveryIndicator => WasDiscovered switch
    {
        false => "✗",
        true => "✓",
        _ => "—"
    };
    public string MappingIndicator => WasMapped switch
    {
        false => "✗",
        true => "✓",
        _ => "—"
    };
    [JsonIgnore]
    public string InterestReasons => string.Join(" · ", GetInterestReasons());

    private static string FormatComposition(string name, double? value) =>
        value.HasValue && double.IsFinite(value.Value)
            ? $"{name}: {(value.Value * 100).ToString("0.#", ShipState.EsCulture)}%"
            : "";

    private static string FormatExplorationNumber(double? value) =>
        value.HasValue && double.IsFinite(value.Value)
            ? value.Value.ToString("N0", ShipState.EsCulture)
            : "";

    private static void AppendPart(System.Text.StringBuilder sb, string value)
    {
        if (string.IsNullOrEmpty(value))
            return;
        if (sb.Length > 0)
            sb.Append(" · ");
        sb.Append(value);
    }

    private IEnumerable<string> GetInterestReasons()
    {
        if (StarType.Equals("N", StringComparison.OrdinalIgnoreCase))
            yield return "Estrella de neutrones";
        else if (StarType.Equals("H", StringComparison.OrdinalIgnoreCase) ||
                 StarType.Equals("SupermassiveBlackHole", StringComparison.OrdinalIgnoreCase))
            yield return "Agujero negro";
        else if (StarType.StartsWith("D", StringComparison.OrdinalIgnoreCase))
            yield return "Enana blanca";
        else if (StarType.Equals("W", StringComparison.OrdinalIgnoreCase) ||
                 StarType.Equals("WN", StringComparison.OrdinalIgnoreCase) ||
                 StarType.Equals("WNC", StringComparison.OrdinalIgnoreCase) ||
                 StarType.Equals("WC", StringComparison.OrdinalIgnoreCase) ||
                 StarType.Equals("WO", StringComparison.OrdinalIgnoreCase))
            yield return "Estrella Wolf-Rayet";

        if (PlanetClass.Contains("Earth-like", StringComparison.OrdinalIgnoreCase) ||
            PlanetClass.Contains("Earthlike", StringComparison.OrdinalIgnoreCase))
            yield return "Mundo tipo Tierra";
        else if (PlanetClass.Contains("Water world", StringComparison.OrdinalIgnoreCase))
            yield return "Mundo acuático";
        else if (PlanetClass.Contains("Ammonia world", StringComparison.OrdinalIgnoreCase))
            yield return "Mundo de amoníaco";

        if (!string.IsNullOrWhiteSpace(TerraformState) &&
            !TerraformState.Equals("Not terraformable", StringComparison.OrdinalIgnoreCase))
            yield return TerraformState;
        if (HasCompletedMapping)
            yield return "Cartografía DSS completada";
        if (BiologicalSignalCount > 0)
            yield return $"{BiologicalSignalCount} señales biológicas";
        if (IsVirginBioLandable)
            yield return "Primera pisada potencial (×5)";
        if (!string.IsNullOrWhiteSpace(PredictedExobiology))
            yield return PredictedExobiology;
        if (GeologicalSignalCount > 0)
            yield return $"{GeologicalSignalCount} señales geológicas";
        foreach (string anomaly in Anomalies)
            yield return anomaly;
    }

    [JsonIgnore]
    public bool IsInteresting =>
        HasCompletedMapping ||
        BiologicalSignalCount > 0 ||
        GeologicalSignalCount > 0 ||
        IsVirginBioLandable ||
        Anomalies.Count > 0 ||
        !string.IsNullOrWhiteSpace(PredictedExobiology) ||
        (!string.IsNullOrWhiteSpace(TerraformState) &&
         !TerraformState.Equals("Not terraformable", StringComparison.OrdinalIgnoreCase)) ||
        StarType.Equals("N", StringComparison.OrdinalIgnoreCase) ||
        StarType.Equals("H", StringComparison.OrdinalIgnoreCase) ||
        StarType.Equals("SupermassiveBlackHole", StringComparison.OrdinalIgnoreCase) ||
        StarType.StartsWith("D", StringComparison.OrdinalIgnoreCase) ||
        StarType.Equals("W", StringComparison.OrdinalIgnoreCase) ||
        StarType.Equals("WN", StringComparison.OrdinalIgnoreCase) ||
        StarType.Equals("WNC", StringComparison.OrdinalIgnoreCase) ||
        StarType.Equals("WC", StringComparison.OrdinalIgnoreCase) ||
        StarType.Equals("WO", StringComparison.OrdinalIgnoreCase) ||
        PlanetClass.Contains("Earth-like", StringComparison.OrdinalIgnoreCase) ||
        PlanetClass.Contains("Earthlike", StringComparison.OrdinalIgnoreCase) ||
        PlanetClass.Contains("Water world", StringComparison.OrdinalIgnoreCase) ||
        PlanetClass.Contains("Ammonia world", StringComparison.OrdinalIgnoreCase);
}

public class ExplorationMaterialItem
{
    internal ExplorationMaterialItem Snapshot() => (ExplorationMaterialItem)MemberwiseClone();
    public string Name { get; set; } = "";
    public double Percent { get; set; }
}

public class ExplorationComposition
{
    internal ExplorationComposition Snapshot() => (ExplorationComposition)MemberwiseClone();
    public double? Ice { get; set; }
    public double? Rock { get; set; }
    public double? Metal { get; set; }
}

public class ExplorationRingItem
{
    internal ExplorationRingItem Snapshot() => (ExplorationRingItem)MemberwiseClone();
    public string Name { get; set; } = "";
    public string RingClass { get; set; } = "";
    public double? MassMegatons { get; set; }
    public double? InnerRadiusMeters { get; set; }
    public double? OuterRadiusMeters { get; set; }
}

public sealed record ExoSamplePoint(
    int Index,
    double Latitude,
    double Longitude,
    double RelativeX,
    double RelativeY,
    double DistanceMeters);

public sealed class ExobiologyTrackerState
{
    public string Species { get; set; } = "";
    public string Genus { get; set; } = "";
    public string BodyName { get; set; } = "";
    public int SamplesCollected { get; set; }
    public int RequiredDistanceMeters { get; set; } = 500;
    public double CurrentDistanceMeters { get; set; }
    public double? LastSampleLatitude { get; set; }
    public double? LastSampleLongitude { get; set; }
    public double PlayerHeadingDegrees { get; set; }
    public List<ExoSamplePoint> SamplePoints { get; set; } = new();
    public bool CanSampleNext => SamplesCollected is > 0 and < 3 && CurrentDistanceMeters >= RequiredDistanceMeters;

    internal ExobiologyTrackerState Snapshot()
    {
        var copy = (ExobiologyTrackerState)MemberwiseClone();
        copy.SamplePoints = new List<ExoSamplePoint>(SamplePoints);
        return copy;
    }

    /// <summary>
    /// Projects collected sample coordinates into heading-up 2D radar meters relative to the player.
    /// Positive RelativeX = right, positive RelativeY = forward (top of radar).
    /// </summary>
    public static List<ExoSamplePoint> ProjectSamplePoints(
        IReadOnlyList<(double Lat, double Lon)> samples,
        double playerLat,
        double playerLon,
        double headingDeg,
        double planetRadiusMeters)
    {
        var result = new List<ExoSamplePoint>(samples.Count);
        if (samples.Count == 0 ||
            !double.IsFinite(playerLat) ||
            !double.IsFinite(playerLon) ||
            !double.IsFinite(headingDeg) ||
            !double.IsFinite(planetRadiusMeters) ||
            planetRadiusMeters <= 0)
            return result;

        for (int i = 0; i < samples.Count; i++)
        {
            var (sLat, sLon) = samples[i];
            if (!double.IsFinite(sLat) || !double.IsFinite(sLon))
                continue;

            // Exact spherical distance and forward azimuth (consistent everywhere including poles and antimeridian)
            double dist = HUDnopy.Services.SurfaceNavigationService.CalculateDistanceMeters(
                playerLat, playerLon, sLat, sLon, planetRadiusMeters);
            double bearingDeg = dist > 0.001
                ? HUDnopy.Services.SurfaceNavigationService.CalculateBearingDegrees(playerLat, playerLon, sLat, sLon)
                : 0.0;
            double relAngleRad = (bearingDeg - headingDeg) * Math.PI / 180.0;
            double relX = dist * Math.Sin(relAngleRad);
            double relY = dist * Math.Cos(relAngleRad);

            result.Add(new ExoSamplePoint(i + 1, sLat, sLon, Math.Round(relX, 1), Math.Round(relY, 1), Math.Round(dist, 0)));
        }

        return result;
    }
}

public sealed class SurfaceBookmarkItem
{
    public string SystemName { get; set; } = "";
    public string BodyName { get; set; } = "";
    public string Label { get; set; } = "";
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public string CreatedAt { get; set; } = "";
    [JsonIgnore]
    public string CoordinatesDisplay => double.IsFinite(Latitude) && double.IsFinite(Longitude)
        ? $"{Latitude:0.0000}°, {Longitude:0.0000}°"
        : "—";
}

public sealed class SurfaceEventItem
{
    public string Timestamp { get; set; } = "";
    public string EventType { get; set; } = "";
    public string BodyName { get; set; } = "";
    public string Details { get; set; } = "";
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public string CoordinatesDisplay =>
        Latitude.HasValue && Longitude.HasValue && double.IsFinite(Latitude.Value) && double.IsFinite(Longitude.Value)
            ? $"{Latitude.Value:0.0000}°, {Longitude.Value:0.0000}°"
            : "—";

    internal SurfaceEventItem Snapshot() => (SurfaceEventItem)MemberwiseClone();
}
