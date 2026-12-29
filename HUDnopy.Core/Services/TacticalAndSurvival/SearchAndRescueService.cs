// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/TacticalAndSurvival/SearchAndRescueService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Pure Search & Rescue cargo analyzer (escape pods, black boxes,
//              salvage) and zero-maintenance Megaship Thursday 07:00 UTC
//              weekly maintenance guard.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Breakdown of Search &amp; Rescue salvage items currently carried in cargo.
/// </summary>
public sealed record SarCargoSnapshot(
    int TotalSarTons,
    int OccupiedEscapePods,
    int DamagedEscapePods,
    int BlackBoxes,
    int OtherSarTons,
    int StolenSarTons,
    bool HasSarCargo)
{
    public static SarCargoSnapshot Empty { get; } = new(0, 0, 0, 0, 0, 0, false);
}

/// <summary>
/// Weekly maintenance countdown status for an active docking at a Megaship.
/// </summary>
public sealed record MegashipMaintenanceStatus(
    bool IsMegaship,
    bool WithinWarningWindow,
    double HoursUntilMaintenanceUtc,
    DateTimeOffset NextMaintenanceUtc);

/// <summary>
/// Analyzes live ship cargo for Search &amp; Rescue turn-ins and evaluates the fixed
/// weekly Frontier maintenance schedule (Thursdays 07:00 UTC) for docked Megaships.
/// </summary>
public static class SearchAndRescueService
{
    private static readonly FrozenSet<string> OtherSarItemIds = FrozenSet.ToFrozenSet(
    [
        "wreckagecomponents",
        "hostage",
        "personaleffects",
        "politicalprisoner",
        "encrypteddatastorage",
        "technicalblueprints",
        "largeexplorationdatacash",
        "smallexplorationdatacash",
        "ancientcasket",
        "ancientorb",
        "ancientrelic",
        "ancienttablet",
        "ancienttotem",
        "ancienturn",
        "prohibitedresearchmaterials",
        "usscargotradeagreement",
        "usscargoexperimentalchemicals",
        "usscargomilitaryplans",
        "usscargoprototypetech",
        "usscargorebeltransmissions",
        "usscargotechnicalblueprints",
        "usscargotradedata",
        "usscargodiplomaticbag"
    ], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Summarizes occupied/damaged escape pods, black boxes, and related SAR salvage in cargo.
    /// </summary>
    public static SarCargoSnapshot AnalyzeCargo(ShipState? state)
    {
        if (state is null || state.CargoInventory.Count == 0)
            return SarCargoSnapshot.Empty;

        int occupied = 0;
        int damaged = 0;
        int blackBoxes = 0;
        int other = 0;
        int stolen = 0;

        foreach (var item in state.CargoInventory)
        {
            if (item is null || item.Count <= 0 || string.IsNullOrWhiteSpace(item.Name))
                continue;

            string key = item.Name.Trim();
            bool matched = false;
            if (string.Equals(key, "occupiedcryopod", StringComparison.OrdinalIgnoreCase))
            {
                occupied += item.Count;
                matched = true;
            }
            else if (string.Equals(key, "damagedescapepod", StringComparison.OrdinalIgnoreCase))
            {
                damaged += item.Count;
                matched = true;
            }
            else if (string.Equals(key, "usscargoblackbox", StringComparison.OrdinalIgnoreCase))
            {
                blackBoxes += item.Count;
                matched = true;
            }
            else if (OtherSarItemIds.Contains(key) ||
                     (key.StartsWith("thargoid", StringComparison.OrdinalIgnoreCase) &&
                      key.Contains("tissuesample", StringComparison.OrdinalIgnoreCase)) ||
                     string.Equals(key, "thargoidpod", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(key, "thargoidbiostoragecapsule", StringComparison.OrdinalIgnoreCase))
            {
                other += item.Count;
                matched = true;
            }

            if (matched && item.Stolen > 0)
                stolen += Math.Min(item.Count, item.Stolen);
        }

        int total = occupied + damaged + blackBoxes + other;
        return new SarCargoSnapshot(
            TotalSarTons: total,
            OccupiedEscapePods: occupied,
            DamagedEscapePods: damaged,
            BlackBoxes: blackBoxes,
            OtherSarTons: other,
            StolenSarTons: stolen,
            HasSarCargo: total > 0);
    }

    /// <summary>
    /// Evaluates whether <paramref name="stationType"/> is a non-carrier Megaship within 24 hours
    /// of the weekly Frontier server maintenance tick (Thursdays at 07:00 UTC).
    /// </summary>
    public static MegashipMaintenanceStatus EvaluateMegashipMaintenance(string? stationType, string? stationName, DateTimeOffset nowUtc)
    {
        _ = stationName;
        bool isMegaship = !string.IsNullOrWhiteSpace(stationType) &&
                          stationType.Contains("MegaShip", StringComparison.OrdinalIgnoreCase) &&
                          !stationType.Contains("FleetCarrier", StringComparison.OrdinalIgnoreCase);

        DateTimeOffset utc = nowUtc.ToUniversalTime();
        DateTimeOffset nextThursday = GetNextThursdayMaintenanceUtc(utc);
        double hours = Math.Max(0.0, (nextThursday - utc).TotalHours);
        bool withinWarning = isMegaship && hours > 0 && hours <= 24.0;

        return new MegashipMaintenanceStatus(
            IsMegaship: isMegaship,
            WithinWarningWindow: withinWarning,
            HoursUntilMaintenanceUtc: Math.Round(hours, 2),
            NextMaintenanceUtc: nextThursday);
    }

    /// <summary>
    /// Returns the next Thursday 07:00:00 UTC timestamp strictly after <paramref name="nowUtc"/>.
    /// </summary>
    public static DateTimeOffset GetNextThursdayMaintenanceUtc(DateTimeOffset nowUtc)
    {
        DateTimeOffset utc = nowUtc.ToUniversalTime();
        int daysUntilThursday = ((int)DayOfWeek.Thursday - (int)utc.DayOfWeek + 7) % 7;
        var baseReset = new DateTimeOffset(utc.Year, utc.Month, utc.Day, 7, 0, 0, TimeSpan.Zero);
        var candidate = (DateTimeOffset.MaxValue - baseReset) <= TimeSpan.FromDays(daysUntilThursday)
            ? DateTimeOffset.MaxValue
            : baseReset.AddDays(daysUntilThursday);
        if (candidate <= utc)
        {
            candidate = (DateTimeOffset.MaxValue - candidate) <= TimeSpan.FromDays(7)
                ? DateTimeOffset.MaxValue
                : candidate.AddDays(7);
        }
        return candidate;
    }
}
