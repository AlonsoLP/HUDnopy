// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Operations/FleetAndGoalsModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Domain models for stored ships, Community Goals, carrier cargo, BGS, and session stats.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace HUDnopy.Models;

/// <summary>
/// Domain models for stored ships, Community Goals, carrier cargo, BGS, and session stats.
/// </summary>
public sealed class CarrierMaterialItem
{
    public string Name { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public long Price { get; set; }
    public int Stock { get; set; }
    public int Demand { get; set; }
    public string PriceDisplay => $"{Price:N0} CR";

    internal CarrierMaterialItem Snapshot() => (CarrierMaterialItem)MemberwiseClone();
}

public sealed class SystemFactionItem
{
    public string Name { get; set; } = "";
    public double InfluencePercent { get; set; }
    public string InfluenceDisplay => double.IsFinite(InfluencePercent) ? $"{InfluencePercent:0.0}%" : "—";
    public string FactionState { get; set; } = "";
    public string Government { get; set; } = "";
    public string Allegiance { get; set; } = "";
    public double? MyReputation { get; set; }
    public string ReputationDisplay => MyReputation.HasValue && double.IsFinite(MyReputation.Value) ? $"{MyReputation.Value:0}%" : "—";
    public string DataSource { get; set; } = "Local";
    public bool IsWatched { get; set; }
    public string DisplayName => IsWatched ? $"★ {Name}" : Name;

    internal SystemFactionItem Snapshot() => (SystemFactionItem)MemberwiseClone();
}

public sealed class SessionStatsState
{
    public DateTimeOffset? StartedAtUtc { get; set; }
    public long? StartCredits { get; set; }
    public long NetCredits { get; set; }
    public long CreditsPerHour { get; set; }
    public int SystemsVisited { get; set; }
    public double TotalDistanceLy { get; set; }
    public int BodiesScanned { get; set; }
    public int OrganicsAnalysed { get; set; }
    public int MissionsCompleted { get; set; }

    internal SessionStatsState Snapshot() => (SessionStatsState)MemberwiseClone();
}

public sealed class StoredShipItem
{
    public long Id { get; set; }
    public string ShipType { get; set; } = "";
    public string ShipName { get; set; } = "";
    public string StarSystem { get; set; } = "";
    public string StationName { get; set; } = "";
    public long Value { get; set; }
    public string ValueDisplay => $"{Value:N0} CR";

    internal StoredShipItem Snapshot() => (StoredShipItem)MemberwiseClone();
}

public sealed class CommunityGoalItem
{
    public long Id { get; set; }
    public string Title { get; set; } = "";
    public string StarSystem { get; set; } = "";
    public string StationName { get; set; } = "";
    public string ExpiryDisplay { get; set; } = "";
    public long CurrentTotal { get; set; }
    public long PlayerContribution { get; set; }
    public string TierReached { get; set; } = "";
    public string TopTierName { get; set; } = "";
    public string TopTierBonus { get; set; } = "";
    public int NumContributors { get; set; }
    public int PlayerPercentileBand { get; set; }
    public bool PlayerInTopRank { get; set; }
    public bool IsComplete { get; set; }
    public DateTimeOffset? ExpiryUtc { get; set; }
    public int ShipCargoCapacityHint { get; set; }

    public string ProgressDisplay => PlayerContribution > 0
        ? $"{CurrentTotal:N0} (CMDR: {PlayerContribution:N0})"
        : $"{CurrentTotal:N0}";

    public string BandAndTierDisplay
    {
        get
        {
            string band = PlayerInTopRank
                ? "Top 10 CMDRs"
                : (PlayerPercentileBand > 0 ? $"Top {PlayerPercentileBand}%" : "—");
            string tier = string.IsNullOrWhiteSpace(TierReached)
                ? ""
                : (!string.IsNullOrWhiteSpace(TopTierName) ? $"{TierReached}/{TopTierName}" : TierReached);
            return string.IsNullOrWhiteSpace(tier) ? band : $"{band} · {tier}";
        }
    }

    public string RemainingDisplay
    {
        get
        {
            if (IsComplete)
                return "Completed";
            if (!ExpiryUtc.HasValue)
                return string.IsNullOrWhiteSpace(ExpiryDisplay) ? "—" : ExpiryDisplay;

            TimeSpan rem = ExpiryUtc.Value - DateTimeOffset.UtcNow;
            if (rem <= TimeSpan.Zero)
                return "Expired";
            if (rem.TotalDays >= 1)
                return $"{(int)rem.TotalDays}d {rem.Hours}h";
            if (rem.TotalHours >= 1)
                return $"{(int)rem.TotalHours}h {rem.Minutes}m";
            return $"{Math.Max(1, (int)Math.Ceiling(rem.TotalMinutes))}m";
        }
    }

    public string HaulEstimateDisplay
    {
        get
        {
            if (ShipCargoCapacityHint > 0)
            {
                int tripsPer1k = Math.Max(1, (int)Math.Ceiling(1000.0 / ShipCargoCapacityHint));
                string tripsPart = $"1,000t = {tripsPer1k} trip(s) @ {ShipCargoCapacityHint}t";
                return NumContributors > 0 ? $"{tripsPart} · {NumContributors:N0} CMDRs" : tripsPart;
            }
            return NumContributors > 0 ? $"{NumContributors:N0} CMDRs" : "—";
        }
    }

    internal CommunityGoalItem Snapshot() => (CommunityGoalItem)MemberwiseClone();
}

public sealed class CarrierCargoItem
{
    public string Commodity { get; set; } = "";
    public int Quantity { get; set; }
    public bool Stolen { get; set; }
    public string OriginSystem { get; set; } = "";

    internal CarrierCargoItem Snapshot() => (CarrierCargoItem)MemberwiseClone();
}

public sealed class SessionLedgerActivityRow
{
    public string ActivityKey { get; set; } = "";
    public string ActivityLabel { get; set; } = "";
    public long NetCredits { get; set; }
    public long CreditsPerHour { get; set; }
    public int EventCount { get; set; }
    public string NetCreditsDisplay => $"{NetCredits:N0} CR";
    public string CreditsPerHourDisplay => $"{CreditsPerHour:N0} CR/h";

    internal SessionLedgerActivityRow Snapshot() => (SessionLedgerActivityRow)MemberwiseClone();
}

public sealed class SessionLedgerHistoryEntry
{
    public DateTimeOffset StartedAtUtc { get; set; }
    public DateTimeOffset EndedAtUtc { get; set; }
    public double DurationMinutes { get; set; }
    public long TotalNetCredits { get; set; }
    public long CreditsPerHour { get; set; }
    public int RareMaterialsCollected { get; set; }
    public string TopActivity { get; set; } = "";

    internal SessionLedgerHistoryEntry Snapshot() => (SessionLedgerHistoryEntry)MemberwiseClone();
}

public sealed class SessionLedgerSnapshot
{
    public DateTimeOffset? StartedAtUtc { get; set; }
    public double ElapsedMinutes { get; set; }
    public long TotalNetCredits { get; set; }
    public long TotalCreditsPerHour { get; set; }
    public long HistoricalAvgCreditsPerHour { get; set; }
    public double? DeltaVsAveragePercent { get; set; }
    public int RareMaterialsCollected { get; set; }
    public List<string> TopRareMaterials { get; set; } = new();
    public List<SessionLedgerActivityRow> Activities { get; set; } = new();
    public List<SessionLedgerHistoryEntry> RecentSessions { get; set; } = new();
}
