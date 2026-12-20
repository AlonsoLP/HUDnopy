// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Tactical/SurvivalAndOdysseyModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Telemetry snapshots and classifications for Fuel Rats / Hull Seals
//              emergency rescue, Canopy Breach protocol, Odyssey Bartender junk
//              filtering, and Frontline Solutions Ground Conflict Zones.
// -----------------------------------------------------------------------------

namespace HUDnopy.Models;

/// <summary>
/// Live emergency distress snapshot with pre-formatted Fuel Rats and Hull Seals report templates.
/// </summary>
public sealed record EmergencyRescueSnapshot(
    bool IsDistress,
    string DistressReason,
    bool IsCodeRed,
    string CommanderName,
    string StarSystem,
    string NearestBody,
    string GameMode,
    double HullPercent,
    double FuelPercent,
    bool CanopyBreached,
    string OxygenRemainingDisplay,
    string FuelRatsText,
    string HullSealsText)
{
    public static readonly EmergencyRescueSnapshot Empty =
        new(false, "", false, "", "", "", "PC Live", 100, 100, false, "—", "", "");
}

/// <summary>
/// Canopy breach countdown, Life Support synthesis inventory, and nearest repair station snapshot.
/// </summary>
public sealed record CanopyBreachSnapshot(
    bool Active,
    string LifeSupportGrade,
    int MaxOxygenSeconds,
    int RemainingSeconds,
    string RemainingDisplay,
    int SynthesisChargesAvailable,
    int IronCount,
    int NickelCount,
    bool RepairSearchAttempted,
    string NearestRepairSystem,
    string NearestRepairStation,
    double? NearestRepairDistanceLy,
    bool WithinSingleJump,
    string GuidanceText)
{
    public static readonly CanopyBreachSnapshot Empty =
        new(false, "D", 450, 450, "07:30", 0, 0, 0, false, "", "", null, false, "");
}

/// <summary>
/// Odyssey Bartender / Engineer material disposal classification result.
/// </summary>
public sealed record OdysseyItemDisposalInfo(
    string Category,
    string Badge,
    string Reason);

/// <summary>
/// Live Frontline Solutions Ground Conflict Zone (GCZ) session and active round snapshot.
/// </summary>
public sealed record GroundConflictZoneSnapshot(
    bool Active,
    string StarSystem,
    string SettlementName,
    int RoundKills,
    long RoundBondCredits,
    int SessionRounds,
    int Wins,
    int Losses,
    int SessionKills,
    long SessionBondCredits,
    long CreditsPerHour,
    bool RelogReminderActive,
    string StatusText)
{
    public static readonly GroundConflictZoneSnapshot Empty =
        new(false, "", "", 0, 0, 0, 0, 0, 0, 0, 0, false, "Standby");
}
