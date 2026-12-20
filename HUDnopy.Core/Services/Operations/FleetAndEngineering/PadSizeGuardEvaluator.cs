// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Operations/FleetAndEngineering/PadSizeGuardEvaluator.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Cross-references current ship pad requirement (S/M/L) against
//              targeted stations, active missions, and cached Spansh station info.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Evaluates active ship landing pad compatibility against targeted destinations and mission destinations.
/// </summary>
public static class PadSizeGuardEvaluator
{
    public static PadSizeGuardSnapshot Evaluate(
        ShipState? state,
        string? language = null,
        SpanshSystemSnapshot? spansh = null,
        bool hideSensitiveLocation = false)
    {
        if (state is null)
            return PadSizeGuardSnapshot.Empty;

        string lang = !string.IsNullOrWhiteSpace(language) ? language : "en-GB";
        var flight = FlightTranslations.ForLanguage(lang);

        string shipType = !string.IsNullOrWhiteSpace(state.ShipType) && state.ShipType != "---"
            ? state.ShipType.Trim()
            : (!string.IsNullOrWhiteSpace(state.ShipTypeInternal) ? state.ShipTypeInternal.Trim() : "—");
        string shipPad = ShipPadSizeCatalog.ResolveShipPadSize(state.ShipTypeInternal, state.ShipType);

        var conflicts = new List<PadCompatibilityConflict>();
        if (shipPad != "?")
        {
            // 1. Check active destination / docking station type
            string assignedStation = (state.AssignedLandingStation ?? "").Trim();
            string destName = !string.IsNullOrWhiteSpace(state.DestinationName)
                ? state.DestinationName.Trim()
                : assignedStation;
            string knownDestType = string.IsNullOrWhiteSpace(state.DestinationName) ||
                                   string.Equals(destName, assignedStation, StringComparison.OrdinalIgnoreCase)
                ? (state.AssignedLandingStationType ?? "")
                : "";
            string rawSystem = HttpClientHeaderDefaults.IsValidSystemName(state.DestinationSystem)
                ? state.DestinationSystem
                : state.CurrentSystem;
            string destType = ResolveStationType(destName, knownDestType, rawSystem, spansh);

            if (!string.IsNullOrWhiteSpace(destName) && !string.IsNullOrWhiteSpace(destType))
            {
                string maxPad = ShipPadSizeCatalog.InferStationMaxPadSize(destType);
                if (!ShipPadSizeCatalog.IsCompatible(shipPad, maxPad))
                {
                    string visibleStation = hideSensitiveLocation ? StreamerPrivacyService.RedactedTag : destName;
                    string visibleSystem = hideSensitiveLocation && !string.IsNullOrWhiteSpace(rawSystem) && rawSystem != "—"
                        ? StreamerPrivacyService.RedactedTag
                        : rawSystem;
                    conflicts.Add(new PadCompatibilityConflict(
                        Context: "Destination",
                        TargetSystem: visibleSystem,
                        TargetStation: visibleStation,
                        StationType: destType,
                        StationMaxPad: maxPad,
                        ShipPadRequired: shipPad,
                        Severity: "critical",
                        Detail: $"Ship requires {shipPad} pad; {visibleStation} max pad is {maxPad}"));
                }
            }

            // 2. Check active missions pointing to known Outposts or incompatible Spansh stations
            foreach (var mission in state.ActiveMissions)
            {
                if (mission is null || string.IsNullOrWhiteSpace(mission.DestinationStation))
                    continue;
                string mStation = mission.DestinationStation.Trim();
                string mType = ResolveStationType(mStation, "", mission.DestinationSystem, spansh);
                if (string.IsNullOrWhiteSpace(mType))
                    continue;

                string maxPad = ShipPadSizeCatalog.InferStationMaxPadSize(mType);
                if (!ShipPadSizeCatalog.IsCompatible(shipPad, maxPad))
                {
                    string visibleStation = hideSensitiveLocation ? StreamerPrivacyService.RedactedTag : mStation;
                    string visibleSystem = string.IsNullOrWhiteSpace(mission.DestinationSystem)
                        ? "—"
                        : (hideSensitiveLocation ? StreamerPrivacyService.RedactedTag : mission.DestinationSystem);
                    conflicts.Add(new PadCompatibilityConflict(
                        Context: "Mission",
                        TargetSystem: visibleSystem,
                        TargetStation: visibleStation,
                        StationType: mType,
                        StationMaxPad: maxPad,
                        ShipPadRequired: shipPad,
                        Severity: "warning",
                        Detail: $"Mission '{mission.Name}' targets {visibleStation} (max pad {maxPad}, ship is {shipPad})"));
                }
            }
        }

        string badge = conflicts.Count > 0 ? $"⚠ PAD {shipPad} CONFLICT" : $"PAD {shipPad}";
        string summary;
        if (conflicts.Count > 0)
        {
            string fmt = flight.TryGetValue("padGuardConflictFmt", out var cf)
                ? cf
                : "⚠ Pad Size Alert ({0} ship): {1} incompatible target(s) — {2}";
            summary = string.Format(
                CultureInfo.InvariantCulture,
                fmt,
                shipPad,
                conflicts.Count,
                conflicts[0].TargetStation);
        }
        else
        {
            string fmt = flight.TryGetValue("padGuardOkFmt", out var okf)
                ? okf
                : "Pad Size Guard: {0} (Pad {1}) · No outpost conflicts";
            summary = string.Format(CultureInfo.InvariantCulture, fmt, shipType, shipPad);
        }

        return new PadSizeGuardSnapshot(
            ShipType: shipType,
            ShipPadSize: shipPad,
            HasConflicts: conflicts.Count > 0,
            ConflictCount: conflicts.Count,
            StatusBadge: badge,
            Summary: summary,
            Conflicts: conflicts);
    }

    private static string ResolveStationType(string stationName, string knownType, string? targetSystem, SpanshSystemSnapshot? spansh)
    {
        if (!string.IsNullOrWhiteSpace(knownType))
            return knownType.Trim();

        bool spanshMatchesSystem = spansh is not null &&
            (string.IsNullOrWhiteSpace(targetSystem) ||
             (!string.IsNullOrWhiteSpace(spansh.Name) &&
              string.Equals(spansh.Name.Trim(), targetSystem.Trim(), StringComparison.OrdinalIgnoreCase)));

        if (spanshMatchesSystem && !string.IsNullOrWhiteSpace(stationName) && spansh?.Stations is { Count: > 0 } stations)
        {
            foreach (var st in stations)
            {
                if (st is null)
                    continue;
                if (!string.IsNullOrWhiteSpace(st.Name) &&
                    string.Equals(st.Name.Trim(), stationName, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(st.Type))
                {
                    return st.Type.Trim();
                }
            }
        }

        return stationName.Contains("outpost", StringComparison.OrdinalIgnoreCase) ? "Outpost" : "";
    }
}
