// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Platform/ImmersionAndUtilityModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Headless models, snapshots, persistence DTOs, and offline Material
//              Farming Cheatsheet catalog for Category 17 (Multi-CMDR FID switcher,
//              GalNet voice playlist, Voice-to-Pin field notes, Cockpit Soundboard).
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;

namespace HUDnopy.Models;

// ============================================================================
// Multi-Commander (Alt-CMDR FID) Switcher & Isolation
// ============================================================================

/// <summary>
/// Summary of an individual commander account discovered from Frontier <c>FID</c> tags in Journals.
/// </summary>
public sealed record CommanderProfileEntry(
    string Fid,
    string CommanderName,
    string LastShip,
    string LastSystem,
    int JournalCount,
    DateTimeOffset LastSeenUtc,
    bool IsActive)
{
    /// <summary>Human-readable label shown in ComboBoxes and Web selectors.</summary>
    public string DisplayLabel =>
        string.IsNullOrWhiteSpace(CommanderName)
            ? Fid
            : $"{CommanderName} ({Fid})";

    /// <inheritdoc/>
    public override string ToString() => DisplayLabel;
}

/// <summary>
/// Immutable snapshot of discovered commander accounts and active FID isolation state.
/// </summary>
public sealed record MultiCommanderSnapshot(
    string ActiveFid,
    string ActiveCommanderName,
    bool AutoSwitchOnJournal,
    int DiscoveredCount,
    string SummaryText,
    IReadOnlyList<CommanderProfileEntry> Profiles)
{
    /// <summary>Empty default snapshot before any Journal FID has been indexed.</summary>
    public static MultiCommanderSnapshot Empty { get; } = new(
        ActiveFid: "",
        ActiveCommanderName: "",
        AutoSwitchOnJournal: true,
        DiscoveredCount: 0,
        SummaryText: "No commander FID profiles discovered yet.",
        Profiles: Array.Empty<CommanderProfileEntry>());
}

/// <summary>
/// Mutable registry DTO stored in Commanders/registry.json via CoreJsonContext.
/// </summary>
public sealed class CommanderRegistryDto
{
    public string ActiveFid { get; set; } = "";
    public List<CommanderRegistryItemDto> Profiles { get; set; } = new();
}

/// <summary>
/// Mutable registry row representing a known commander FID.
/// </summary>
public sealed class CommanderRegistryItemDto
{
    public string Fid { get; set; } = "";
    public string CommanderName { get; set; } = "";
    public string LastShip { get; set; } = "";
    public string LastSystem { get; set; } = "";
    public int JournalCount { get; set; }
    public DateTimeOffset LastSeenUtc { get; set; }
}

/// <summary>
/// Non-secret commander-scoped configuration fields stored per FID in Commanders/&lt;FID&gt;/profile.json.
/// Secrets (API keys, webhooks, OAuth tokens) stay strictly global in DPAPI-protected AppConfig.
/// </summary>
public sealed class CommanderProfilePayloadDto
{
    public Dictionary<string, int> MaterialWishlist { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> EngineeringWishlistBlueprints { get; set; } = new();
    public List<SurfaceBookmarkItem> SurfaceBookmarks { get; set; } = new();
    public Dictionary<string, string> SystemNotes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ShipCovasProfile> ShipRoleCovasProfiles { get; set; } = ShipCovasProfile.CreateDefaultRoleProfiles();
    public Dictionary<string, ShipCovasProfile> ShipSpecificCovasProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> AiCommanderMemory { get; set; } = new();
    public string EliteBgsWatchedFactions { get; set; } = "";
    public string EdsmCommanderName { get; set; } = "";
    public string InaraCommanderName { get; set; } = "";
}

// ============================================================================
// GalNet Voice Playlist
// ============================================================================

/// <summary>
/// Immutable state of the local Piper/SAPI GalNet sequential voice reader.
/// </summary>
public sealed record GalnetPlayerSnapshot(
    bool IsPlaying,
    bool IsPaused,
    int CurrentIndex,
    int TotalArticles,
    string CurrentTitle,
    string CurrentDate,
    string SummaryText)
{
    /// <summary>Default idle player state.</summary>
    public static GalnetPlayerSnapshot Empty { get; } = new(
        IsPlaying: false,
        IsPaused: false,
        CurrentIndex: 0,
        TotalArticles: 0,
        CurrentTitle: "",
        CurrentDate: "",
        SummaryText: "GalNet voice reader idle.");
}

// ============================================================================
// Voice-to-Pin Field Notes
// ============================================================================

/// <summary>
/// Pinned exploration or tactical field note tagged with system, body, surface coordinates, and timestamp.
/// </summary>
public sealed record FieldNoteItem(
    string Id,
    DateTimeOffset CreatedUtc,
    string StarSystem,
    string BodyName,
    double? Latitude,
    double? Longitude,
    string NoteText,
    string LocationDisplay,
    string DateDisplay);

/// <summary>
/// Immutable snapshot of commander field notes for the active scope.
/// </summary>
public sealed record FieldNotesSnapshot(
    int TotalCount,
    string ActiveCommanderScope,
    string SummaryText,
    IReadOnlyList<FieldNoteItem> Notes)
{
    /// <summary>Empty default snapshot.</summary>
    public static FieldNotesSnapshot Empty { get; } = new(
        TotalCount: 0,
        ActiveCommanderScope: "default",
        SummaryText: "No field notes pinned yet.",
        Notes: Array.Empty<FieldNoteItem>());
}

/// <summary>Mutable JSON entry for persisted field notes.</summary>
public sealed class FieldNotePersistedItem
{
    public string Id { get; set; } = "";
    public DateTimeOffset CreatedUtc { get; set; }
    public string StarSystem { get; set; } = "";
    public string BodyName { get; set; } = "";
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public string NoteText { get; set; } = "";
}

/// <summary>Root JSON wrapper persisted atomically to field-notes.json.</summary>
public sealed class FieldNotesPersistenceDto
{
    public List<FieldNotePersistedItem> Notes { get; set; } = new();
}

// ============================================================================
// Cockpit Acoustic Soundboard
// ============================================================================

/// <summary>Describes a discrete non-verbal telemetry acoustic cue.</summary>
public sealed record SoundboardCueOption(
    string CueId,
    string Label,
    string TriggerDescription);

/// <summary>Immutable state snapshot of the telemetry acoustic soundboard.</summary>
public sealed record SoundboardSnapshot(
    bool Enabled,
    int GainPercent,
    string LastCuePlayed,
    IReadOnlyList<SoundboardCueOption> Cues)
{
    /// <summary>Default cue options exposed across Desktop &amp; Web UI.</summary>
    public static IReadOnlyList<SoundboardCueOption> DefaultCues { get; } =
    [
        new("fuel_scoop_full", "Fuel Full", "Fuel tank reaches >= 99% while scooping"),
        new("hull_critical_30", "Hull <= 30%", "Hull integrity drops at or below 30%"),
        new("high_value_scan", "High-Value Scan", "ELW, Water/Ammonia World, Terraformable, or Exobiology Analyse"),
        new("fsd_ready", "FSD Cooldown Ready", "FSD cooldown finishes"),
        new("docking_granted", "Docking Granted", "Station docking permission confirmed"),
        new("high_g_creak", "High-G Hull Stress", "Subtle hull stress cue when entering planetary flight >= 2.0 G"),
        new("neutron_crackle", "Neutron / Jet Cone", "Brief electromagnetic cue on Neutron/White Dwarf arrival or boost"),
        new("thermal_pulse", "Thermal / SCO Stress", "Low warning pulse on HeatWarning or thermal stress")
    ];

    /// <summary>Default snapshot.</summary>
    public static SoundboardSnapshot Empty { get; } = new(
        Enabled: true,
        GainPercent: 35,
        LastCuePlayed: "",
        Cues: DefaultCues);
}

// ============================================================================
// Interactive Material Farming Cheatsheet
// ============================================================================

/// <summary>Single material farming method entry with copyable reference system.</summary>
public sealed record MaterialFarmingEntry(
    string MaterialKey,
    string DisplayName,
    string Category,
    int Grade,
    string BestMethod,
    string ReferenceSystem,
    string BodyOrCondition,
    string ProTip);

/// <summary>
/// Offline curated cheatsheet mapping Elite Dangerous Raw, Encoded, and Manufactured
/// engineering materials to fastest verified farming locations &amp; cross-trade strategies.
/// </summary>
public static class MaterialFarmingCatalog
{
    public static IReadOnlyList<MaterialFarmingEntry> All { get; } =
    [
        // Raw Materials (Grade 4 & Selenium — trade down at Raw Material Trader)
        new("polonium", "Polonium (Raw G4)", "Raw", 4,
            "Brain Trees / Crystalline Shards (Flak + Collector Limpets)",
            "HIP 36601", "C 1 a (Shards) / Synuefe AA-P c22-7 5 c (Brain Trees)",
            "Fills Polonium rapidly; cross-trade at Raw Material Trader for lower raw grades."),
        new("ruthenium", "Ruthenium (Raw G4)", "Raw", 4,
            "Crystalline Shards / Brain Trees",
            "HIP 36601", "C 1 d (Shards) / HR 3230 3 a a",
            "Pair with HIP 36601 Yttrium & Tellurium on a single bubble-edge run."),
        new("tellurium", "Tellurium (Raw G4)", "Raw", 4,
            "Crystalline Shards / Brain Trees",
            "HIP 36601", "C 3 b",
            "Use remote release flak + collector limpets above Brain Trees or drive SRV at Shards."),
        new("technetium", "Technetium (Raw G4)", "Raw", 4,
            "Crystalline Shards / Brain Trees",
            "HIP 36601", "C 5 a",
            "High density Shard fields on C 5 a; trade down to Mercury/Vanadium."),
        new("yttrium", "Yttrium (Raw G4)", "Raw", 4,
            "Crystalline Shards / Brain Trees",
            "Outotz LS-K d8-3", "B 5 a",
            "Quick 1,500 Ly trip or closer Brain Trees at Synuefe XR-H d11-102 1 b."),
        new("antimony", "Antimony (Raw G4)", "Raw", 4,
            "Crystalline Shards / Brain Trees",
            "Outotz LS-K d8-3", "B 5 c",
            "Excellent raw feedstock for trading down into Boron/Tungsten/Cadmium."),
        new("selenium", "Selenium (Raw G4)", "Raw", 4,
            "Brain Trees (High-yield Selenium sites)",
            "HR 3230", "3 a a",
            "Right inside/near the Bubble (~190 Ly from Sol); yields Selenium faster than cross-trading."),

        // Encoded Materials (Jameson Crash Site + Wake Scanning)
        new("adaptiveencryptorscapture", "Adaptive Encryptors Capture (Encoded G5)", "Encoded", 5,
            "Jameson Crash Site (SRV scan 4 comms beacons, relog)",
            "HIP 12099", "1 B (-54.38, -50.35)",
            "Fills AEC to 100 in ~10 minutes; trade at Diaguandri (Ray Gateway)."),
        new("modifiedembeddedfirmware", "Modified Embedded Firmware (Encoded G5)", "Encoded", 5,
            "Jameson Crash Site + Encoded Trader (Diaguandri)",
            "HIP 12099", "1 B (Trade AEC 6:1 at Ray Gateway)",
            "Fastest loop: cap Adaptive Encryptors Capture at Jameson Crash Site, cross-trade in Diaguandri."),
        new("dataminedwakeexceptions", "Datamined Wake Exceptions (Encoded G5)", "Encoded", 5,
            "Wake Scanner at Famine Distribution Centre / Jameson Cross-Trade",
            "Diaguandri", "Ray Gateway (Encoded Trader) or Famine High Pop Dist. Centre",
            "Fast-Courier + A-rated Frame Shift Wake Scanner or trade AEC from HIP 12099."),
        new("abnormalcompactemissionsdata", "Abnormal Compact Emissions Data (Encoded G5)", "Encoded", 5,
            "Jameson Crash Site + Ship Combat Scans",
            "HIP 12099", "1 B -> Encoded Trader",
            "Also drops occasionally while scanning megaships or combat ships in Res/CZ."),
        new("crackedindustrialfirmware", "Cracked Industrial Firmware (Encoded G3)", "Encoded", 3,
            "Jameson Crash Site (Direct drop & Cross-Trade)",
            "HIP 12099", "1 B",
            "Drops directly from Jameson comms beacons and trades cleanly up/down."),

        // Manufactured Materials (High Grade Emissions & Robigo)
        new("imperialshielding", "Imperial Shielding (Manufactured G5)", "Manufactured", 5,
            "High Grade Emissions (HGE) in Empire None/Election/Boom",
            "Achenar", "Empire High-Pop System HGE",
            "Fastest all-purpose G5 manufactured farm: HGEs spawn frequently in Imperial space."),
        new("coredynamicscomposites", "Core Dynamics Composites (Manufactured G5)", "Manufactured", 5,
            "High Grade Emissions (HGE) in Federation None/Election",
            "Sol", "Federation High-Pop System HGE",
            "Look for Federation systems in None/Boom state with >= 100M population."),
        new("proprietarycomposites", "Proprietary Composites (Manufactured G4)", "Manufactured", 4,
            "High Grade Emissions (HGE) in Federation Election/None",
            "Sol", "Federation HGE (paired with Core Dynamics Composites)",
            "Frequently spawns alongside Core Dynamics Composites inside Federation HGE signals."),
        new("pharmaceuticalisolators", "Pharmaceutical Isolators (Manufactured G5)", "Manufactured", 5,
            "High Grade Emissions (HGE) in Outbreak / Cross-Trade Imperial Shielding",
            "Achenar", "Outbreak Independent/Alliance HGE or cross-trade 6:1",
            "Outbreak HGEs are rare; Imperial Shielding + cross-trade is often faster per hour."),
        new("protoradiolicalloys", "Proto Radiolic Alloys (Manufactured G5)", "Manufactured", 5,
            "High Grade Emissions (HGE) in Boom (Independent/Alliance)",
            "Lave", "Boom High-Pop System HGE",
            "Often shares Boom HGE pools with Proto Heat Radiators and Proto Light Alloys."),
        new("protoheatradiators", "Proto Heat Radiators (Manufactured G5)", "Manufactured", 5,
            "High Grade Emissions (HGE) in Boom",
            "Lave", "Boom High-Pop System HGE",
            "Use collector limpets inside Boom HGEs; ideal for thermal & G5 lightweight engineering."),
        new("militarygradealloys", "Military Grade Alloys (Manufactured G5)", "Manufactured", 5,
            "High Grade Emissions (HGE) in War / Civil War",
            "Shinrarta Dezhra", "Independent/Federation War or Civil War HGE",
            "Filter Galaxy Map by State = War / Civil War and drop into HGEs near star."),
        new("militarysupercapacitors", "Military Supercapacitors (Manufactured G5)", "Manufactured", 5,
            "High Grade Emissions (HGE) in War / Civil War",
            "Shinrarta Dezhra", "War / Civil War High-Pop HGE",
            "Pairs directly with Military Grade Alloys in War/Civil War HGEs."),
        new("improvisedcomponents", "Improvised Components (Manufactured G5)", "Manufactured", 5,
            "High Grade Emissions (HGE) in Civil Unrest",
            "Achenar", "Civil Unrest HGE or cross-trade Imperial Shielding",
            "If no high-pop Civil Unrest system is nearby, cross-trade Imperial Shielding."),
        new("exquisitefocuscrystals", "Exquisite Focus Crystals (Manufactured G5)", "Manufactured", 5,
            "Passenger / Courier Missions (Allied Rep)",
            "Robigo", "Robigo Mines -> Sothis (Sirius Atmospherics)",
            "Take Grade 5 Material rewards at Robigo Mines in a Python for steady credits + EFC."),
        new("biotechconductors", "Biotech Conductors (Manufactured G5)", "Manufactured", 5,
            "Passenger / Courier Missions (Allied Rep)",
            "Robigo", "Robigo Mines -> Sothis (Sirius Atmospherics)",
            "Co-rewards with Exquisite Focus Crystals; ideal feeder for Manufactured cross-trades."),
        new("chemicalmanipulators", "Chemical Manipulators (Manufactured G4)", "Manufactured", 4,
            "Dav's Hope SRV Loop / Robigo Cross-Trade",
            "Hyades Sector DR-V c2-23", "A 5 (44.81, -31.38)",
            "Collect G2-G4 manufactured mats around Dav's Hope settlement or trade down HGE G5.")
    ];

    /// <summary>
    /// Searches the offline farming cheatsheet by keyword and optional category (<c>Raw</c>, <c>Encoded</c>, <c>Manufactured</c>).
    /// </summary>
    public static IReadOnlyList<MaterialFarmingEntry> Search(string? query, string? category = null)
    {
        IEnumerable<MaterialFarmingEntry> seq = All;
        if (!string.IsNullOrWhiteSpace(category) && !string.Equals(category, "all", StringComparison.OrdinalIgnoreCase))
            seq = seq.Where(e => string.Equals(e.Category, category.Trim(), StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(query))
        {
            string q = query.Trim();
            var direct = seq.Where(e =>
                    e.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    e.MaterialKey.Contains(q.Replace(" ", "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase) ||
                    e.BestMethod.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    e.ReferenceSystem.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    e.ProTip.Contains(q, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (direct.Count > 0)
                return direct;
        }

        return seq.ToList();
    }

    /// <summary>
    /// Finds the best matching cheatsheet entry for COVAS voice queries, falling back to high-yield cross-trade hubs.
    /// </summary>
    public static MaterialFarmingEntry FindBestMatch(string? materialOrQuery)
    {
        if (string.IsNullOrWhiteSpace(materialOrQuery))
            return All[0];

        string q = materialOrQuery.Trim();
        string norm = new string(q.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

        var exact = All.FirstOrDefault(e =>
            string.Equals(e.MaterialKey, norm, StringComparison.OrdinalIgnoreCase) ||
            e.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return exact;

        var partial = All.FirstOrDefault(e =>
            e.MaterialKey.Contains(norm, StringComparison.OrdinalIgnoreCase) ||
            e.ReferenceSystem.Contains(q, StringComparison.OrdinalIgnoreCase));
        if (partial is not null)
            return partial;

        // Category fallback when user asks for an unlisted G1-G4 sub-material
        if (q.Contains("raw", StringComparison.OrdinalIgnoreCase) ||
            q.Contains("bruto", StringComparison.OrdinalIgnoreCase) ||
            q.Contains("iron", StringComparison.OrdinalIgnoreCase) ||
            q.Contains("nickel", StringComparison.OrdinalIgnoreCase) ||
            q.Contains("arsenic", StringComparison.OrdinalIgnoreCase))
            return All.First(e => e.MaterialKey == "polonium");

        if (q.Contains("encoded", StringComparison.OrdinalIgnoreCase) ||
            q.Contains("data", StringComparison.OrdinalIgnoreCase) ||
            q.Contains("wake", StringComparison.OrdinalIgnoreCase) ||
            q.Contains("scan", StringComparison.OrdinalIgnoreCase))
            return All.First(e => e.MaterialKey == "adaptiveencryptorscapture");

        return All.First(e => e.MaterialKey == "imperialshielding");
    }
}
