// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/HardwareAndInput/PrometheusMetricsBuilder.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Zero-dependency Prometheus / OpenMetrics text exposition (0.0.4)
//              builder exposing live ship telemetry with Streamer Privacy masking
//              and strictly bounded low-cardinality labels (zero PII).
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Text;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Builds a Prometheus text exposition format (<c>0.0.4</c>) snapshot of live HUDnopy telemetry
/// for Grafana and Home Assistant without external dependencies or high-cardinality/PII labels.
/// </summary>
public static class PrometheusMetricsBuilder
{
    public const string ContentType = "text/plain; version=0.0.4; charset=utf-8";

    /// <summary>
    /// Renders Prometheus gauges and counters using LF line endings and invariant number formatting.
    /// When <paramref name="privacyActive"/> and <see cref="StreamerPrivacySettings.HideCredits"/> are enabled,
    /// all credit gauges are masked to <c>0</c>.
    /// </summary>
    public static string Build(
        ShipState state,
        AlertService alerts,
        StreamerPrivacySettings privacySettings,
        bool privacyActive)
    {
        bool hideCredits = privacyActive && privacySettings.HideCredits;
        var activeAlerts = alerts.Alerts;
        int infoCount = 0;
        int warningCount = 0;
        int criticalCount = 0;
        foreach (var alert in activeAlerts)
        {
            switch (alert.Severity)
            {
                case AlertSeverity.Critical: criticalCount++; break;
                case AlertSeverity.Warning: warningCount++; break;
                default: infoCount++; break;
            }
        }

        double hullPct = state.HasHullTelemetry && double.IsFinite(state.HullHealth)
            ? Math.Clamp(state.HullHealth, 0, 100)
            : 0;
        // In SRV mode Status.json switches FuelMain to the ~0.45 T SRV tank while FuelMax stays ship capacity;
        // emit -1 for ship fuel gauges so dashboards never misread SRV fuel as an empty main ship tank.
        bool hasShipFuelView = !state.InSRV;
        double fuelMain = hasShipFuelView && state.HasFuelTelemetry && double.IsFinite(state.FuelMain) && state.FuelMain >= 0
            ? state.FuelMain
            : -1;
        double fuelMax = state.HasFuelCapacity && double.IsFinite(state.FuelMax) && state.FuelMax >= 0
            ? state.FuelMax
            : 0;
        double fuelPct = hasShipFuelView && fuelMax > 0 && fuelMain >= 0
            ? Math.Clamp(fuelMain / fuelMax * 100.0, 0, 100)
            : -1;

        var sco = alerts.CurrentSco;
        var srv = alerts.CurrentSrv;
        var session = state.SessionStats;

        var sb = new StringBuilder(2048);

        WriteGauge(sb, "hudnopy_game_detected", "1 when Elite Dangerous telemetry is active, 0 otherwise.", state.IsGameDetected ? 1 : 0);
        WriteGauge(sb, "hudnopy_ship_credits", "Commander credits (masked to 0 under Streamer Privacy HideCredits).", hideCredits ? 0 : Math.Max(0, state.Credits));
        WriteGauge(sb, "hudnopy_unsold_cartography_credits", "Estimated unsold Universal Cartographics value (masked when HideCredits is active).", hideCredits ? 0 : Math.Max(0, state.UnsoldCartographyCredits));
        WriteGauge(sb, "hudnopy_unsold_exobiology_credits", "Estimated unsold Vista Genomics value (masked when HideCredits is active).", hideCredits ? 0 : Math.Max(0, state.UnsoldExobiologyCredits));

        WriteGauge(sb, "hudnopy_ship_hull_percent", "Main ship hull integrity percentage (0-100).", hullPct);
        WriteGauge(sb, "hudnopy_ship_shields_up", "1 when ship shields are online, 0 otherwise.", state.ShieldsUp ? 1 : 0);
        WriteGauge(sb, "hudnopy_ship_fuel_main_tons", "Main fuel tank level in tons.", fuelMain);
        WriteGauge(sb, "hudnopy_ship_fuel_max_tons", "Main fuel tank capacity in tons.", fuelMax);
        WriteGauge(sb, "hudnopy_ship_fuel_percent", "Main fuel tank percentage (0-100).", fuelPct);
        WriteGauge(sb, "hudnopy_ship_cargo_used_tons", "Cargo tons currently loaded.", Math.Max(0, state.CargoUsed));
        WriteGauge(sb, "hudnopy_ship_cargo_capacity_tons", "Ship cargo capacity in tons.", Math.Max(0, state.CargoCapacity));

        WriteGauge(sb, "hudnopy_ship_pips_sys", "Power distributor SYS pips (0-4).", FiniteOrZero(state.PipsSys));
        WriteGauge(sb, "hudnopy_ship_pips_eng", "Power distributor ENG pips (0-4).", FiniteOrZero(state.PipsEng));
        WriteGauge(sb, "hudnopy_ship_pips_wep", "Power distributor WEP pips (0-4).", FiniteOrZero(state.PipsWep));

        WriteGauge(sb, "hudnopy_ship_docked", "1 when docked at a station or carrier.", state.Docked ? 1 : 0);
        WriteGauge(sb, "hudnopy_ship_landed", "1 when landed on a planetary surface.", state.Landed ? 1 : 0);
        WriteGauge(sb, "hudnopy_ship_supercruise", "1 when in supercruise.", state.Supercruise ? 1 : 0);
        WriteGauge(sb, "hudnopy_ship_sco_active", "1 when Supercruise Overdrive (SCO) is active.", state.SupercruiseOverdriveActive ? 1 : 0);
        WriteGauge(sb, "hudnopy_ship_overheating", "1 when ship overheating flag is raised.", state.OverHeating ? 1 : 0);
        WriteGauge(sb, "hudnopy_ship_silent_running", "1 when Silent Running is active.", state.SilentRunning ? 1 : 0);
        WriteGauge(sb, "hudnopy_ship_hardpoints_deployed", "1 when hardpoints are deployed.", state.HardpointsDeployed ? 1 : 0);
        WriteGauge(sb, "hudnopy_ship_low_fuel", "1 when low-fuel flag is raised.", state.LowFuel ? 1 : 0);
        WriteGauge(sb, "hudnopy_in_srv", "1 when piloting an SRV.", state.InSRV ? 1 : 0);
        WriteGauge(sb, "hudnopy_on_foot", "1 when on foot.", state.OnFoot ? 1 : 0);

        WriteGauge(sb, "hudnopy_altitude_meters", "Current surface altitude in meters.", FiniteOrZero(state.Altitude));
        WriteGauge(sb, "hudnopy_approach_body_gravity_g", "Surface gravity of the approached body in G.", FiniteOrZero(state.ApproachBodyGravityG ?? 0));

        WriteGauge(sb, "hudnopy_sco_burn_rate_tons_per_sec", "Estimated live SCO fuel burn rate in tons per second.", sco.Active ? FiniteOrZero(sco.BurnRateTonsPerSec) : 0);
        WriteGauge(sb, "hudnopy_sco_seconds_to_jump_reserve", "Estimated seconds before SCO consumes fuel down to the next-jump reserve (-1 when inactive/unknown).", sco.Active && sco.SecondsToJumpReserve.HasValue ? sco.SecondsToJumpReserve.Value : -1);

        WriteGauge(sb, "hudnopy_srv_distance_to_ship_meters", "Great-circle distance in meters from SRV to landed ship (-1 when inactive/in orbit).", srv.Active && srv.DistanceToShipMeters.HasValue ? srv.DistanceToShipMeters.Value : -1);
        WriteGauge(sb, "hudnopy_srv_fuel_percent", "Estimated SRV fuel percentage (-1 when inactive/unknown).", srv.Active ? srv.SrvFuelPercent : -1);

        WriteCounter(sb, "hudnopy_session_jumps_total", "Systems visited in the current session.", Math.Max(0, session.SystemsVisited));
        WriteCounter(sb, "hudnopy_session_distance_ly_total", "Distance traveled in light-years during the current session.", Math.Max(0, FiniteOrZero(session.TotalDistanceLy)));

        WriteGauge(sb, "hudnopy_active_alerts_total", "Total active HUDnopy alerts.", activeAlerts.Count);
        sb.Append("# HELP hudnopy_active_alerts_by_severity Active HUDnopy alerts grouped by severity.\n");
        sb.Append("# TYPE hudnopy_active_alerts_by_severity gauge\n");
        sb.Append("hudnopy_active_alerts_by_severity{severity=\"info\"} ").Append(infoCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("hudnopy_active_alerts_by_severity{severity=\"warning\"} ").Append(warningCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("hudnopy_active_alerts_by_severity{severity=\"critical\"} ").Append(criticalCount.ToString(CultureInfo.InvariantCulture)).Append('\n');

        return sb.ToString();
    }

    private static double FiniteOrZero(double value) => double.IsFinite(value) ? value : 0.0;

    private static void WriteGauge(StringBuilder sb, string name, string help, double value)
    {
        sb.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n');
        sb.Append("# TYPE ").Append(name).Append(" gauge\n");
        sb.Append(name).Append(' ').Append(FiniteOrZero(value).ToString("0.####", CultureInfo.InvariantCulture)).Append('\n');
    }

    private static void WriteGauge(StringBuilder sb, string name, string help, long value)
    {
        sb.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n');
        sb.Append("# TYPE ").Append(name).Append(" gauge\n");
        sb.Append(name).Append(' ').Append(value.ToString(CultureInfo.InvariantCulture)).Append('\n');
    }

    private static void WriteCounter(StringBuilder sb, string name, string help, double value)
    {
        sb.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n');
        sb.Append("# TYPE ").Append(name).Append(" counter\n");
        sb.Append(name).Append(' ').Append(FiniteOrZero(value).ToString("0.####", CultureInfo.InvariantCulture)).Append('\n');
    }

    private static void WriteCounter(StringBuilder sb, string name, string help, long value)
    {
        sb.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n');
        sb.Append("# TYPE ").Append(name).Append(" counter\n");
        sb.Append(name).Append(' ').Append(value.ToString(CultureInfo.InvariantCulture)).Append('\n');
    }
}
