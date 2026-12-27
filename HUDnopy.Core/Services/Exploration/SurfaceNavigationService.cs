// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Exploration/SurfaceNavigationService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Spherical bearing, turn-delta, visual compass tape, and surface
//              distance calculations for planetary navigation and exobiology.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;

namespace HUDnopy.Services;

/// <summary>
/// Computed planetary navigation guidance from the commander's live coordinates to a target point.
/// </summary>
public sealed record SurfaceNavigationSolution(
    double BearingDegrees,
    double TurnDeltaDegrees,
    double DistanceMeters,
    string SteeringArrow,
    string CompassTape);

/// <summary>
/// Calculates spherical bearing, geodesic distance, and visual compass cues on planetary surfaces.
/// </summary>
public static class SurfaceNavigationService
{
    internal const double DefaultPlanetRadiusMeters = 1_500_000.0;

    internal static int WrapHeadingDegrees(double degrees) =>
        double.IsFinite(degrees) ? (((int)Math.Round(degrees) % 360) + 360) % 360 : 0;

    /// <summary>
    /// Calculates the great-circle surface distance in meters between two planetary coordinates.
    /// </summary>
    public static double CalculateDistanceMeters(
        double lat1Deg,
        double lon1Deg,
        double lat2Deg,
        double lon2Deg,
        double planetRadiusMeters)
    {
        if (planetRadiusMeters <= 0 || !double.IsFinite(planetRadiusMeters) ||
            !double.IsFinite(lat1Deg) || !double.IsFinite(lon1Deg) ||
            !double.IsFinite(lat2Deg) || !double.IsFinite(lon2Deg))
            return 0;

        double lat1 = DegreesToRadians(lat1Deg);
        double lat2 = DegreesToRadians(lat2Deg);
        double dLat = DegreesToRadians(lat2Deg - lat1Deg);
        double dLon = DegreesToRadians(lon2Deg - lon1Deg);

        double sinDLat = Math.Sin(dLat / 2.0);
        double sinDLon = Math.Sin(dLon / 2.0);
        double a = Math.Clamp(sinDLat * sinDLat + Math.Cos(lat1) * Math.Cos(lat2) * sinDLon * sinDLon, 0.0, 1.0);
        double c = 2.0 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1.0 - a));
        double result = planetRadiusMeters * c;
        return double.IsFinite(result) ? result : 0;
    }

    /// <summary>
    /// Calculates the initial forward azimuth (0-359 degrees) between two planetary coordinates.
    /// </summary>
    public static double CalculateBearingDegrees(
        double lat1Deg,
        double lon1Deg,
        double lat2Deg,
        double lon2Deg)
    {
        if (!double.IsFinite(lat1Deg) || !double.IsFinite(lon1Deg) ||
            !double.IsFinite(lat2Deg) || !double.IsFinite(lon2Deg))
            return 0;

        // Guard polar singularity where azimuth becomes undefined.
        if (lat1Deg >= 89.9999)
            return 180.0;
        if (lat1Deg <= -89.9999)
            return 0.0;

        double lat1 = DegreesToRadians(lat1Deg);
        double lat2 = DegreesToRadians(lat2Deg);
        double dLon = DegreesToRadians(lon2Deg - lon1Deg);

        double y = Math.Sin(dLon) * Math.Cos(lat2);
        double x = Math.Cos(lat1) * Math.Sin(lat2) - Math.Sin(lat1) * Math.Cos(lat2) * Math.Cos(dLon);
        double bearing = (RadiansToDegrees(Math.Atan2(y, x)) + 360.0) % 360.0;
        return double.IsFinite(bearing) ? bearing : 0;
    }

    /// <summary>
    /// Computes bearing, signed turn delta, geodesic distance, and compass tape to a surface target.
    /// </summary>
    public static SurfaceNavigationSolution Compute(
        double currentLatDeg,
        double currentLonDeg,
        double currentHeadingDeg,
        double targetLatDeg,
        double targetLonDeg,
        double planetRadiusMeters)
    {
        double radius = double.IsFinite(planetRadiusMeters) && planetRadiusMeters > 1000 ? planetRadiusMeters : DefaultPlanetRadiusMeters;
        double safeHeading = double.IsFinite(currentHeadingDeg) ? ((currentHeadingDeg % 360.0) + 360.0) % 360.0 : 0;
        double distanceMeters = CalculateDistanceMeters(currentLatDeg, currentLonDeg, targetLatDeg, targetLonDeg, radius);
        double bearing = CalculateBearingDegrees(currentLatDeg, currentLonDeg, targetLatDeg, targetLonDeg);

        // Signed turn angle (-180..+180)
        double delta = (((bearing - safeHeading + 540.0) % 360.0) + 360.0) % 360.0 - 180.0;

        string arrow = delta switch
        {
            < -25 => "◀◀",
            < -4 => "◀",
            <= 4 => "▲",
            <= 25 => "▶",
            _ => "▶▶"
        };

        string tape = BuildCompassTape(safeHeading, bearing, delta);
        return new SurfaceNavigationSolution(bearing, delta, distanceMeters, arrow, tape);
    }

    /// <summary>
    /// Formats a surface distance in meters or kilometers.
    /// </summary>
    public static string FormatDistance(double meters)
    {
        if (!double.IsFinite(meters) || meters < 0)
            meters = 0;
        return meters >= 1000.0
            ? string.Create(CultureInfo.InvariantCulture, $"{meters / 1000.0:0.00} km")
            : string.Create(CultureInfo.InvariantCulture, $"{meters:0} m");
    }

    private static string BuildCompassTape(double headingDeg, double targetBearingDeg, double delta)
    {
        const int slots = 21;
        Span<char> chars = stackalloc char[slots];
        chars.Fill('·');

        int center = slots / 2;
        chars[center] = '│';

        int offset = (int)Math.Round(Math.Clamp(delta / 9.0, -center, center));
        chars[center + offset] = '◆';

        int hdgRounded = WrapHeadingDegrees(headingDeg);
        int brgRounded = WrapHeadingDegrees(targetBearingDeg);
        return string.Create(CultureInfo.InvariantCulture, $"[{chars}]  HDG {hdgRounded:000}°  ▸  BRG {brgRounded:000}°");
    }

    private static double DegreesToRadians(double deg) => deg * (Math.PI / 180.0);
    private static double RadiansToDegrees(double rad) => rad * (180.0 / Math.PI);
}
