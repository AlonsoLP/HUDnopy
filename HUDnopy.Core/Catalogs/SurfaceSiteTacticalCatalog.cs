// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/SurfaceSiteTacticalCatalog.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Offline tactical schematic layouts for Guardian Structures, Ancient Ruins
//              (including Ram Tah relic combos), and Odyssey Settlement infiltration guides.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Normalized 2D node (0..100 coordinates) representing a pylon, obelisk, terminal, or settlement building.
/// </summary>
public sealed record SurfaceSiteNode(
    string Id,
    string Label,
    string Kind, // "pylon" | "obelisk" | "relic" | "terminal" | "building-pwr" | "building-cmd" | "building-sec" | "building-loot"
    double X,
    double Y,
    string Details);

/// <summary>
/// Complete offline schematic profile for a Guardian site or Odyssey settlement type.
/// </summary>
public sealed record SurfaceSiteProfile(
    string Id,
    string Category, // "GuardianStructure" | "GuardianRuins" | "OdysseySettlement"
    string Name,
    string Summary,
    IReadOnlyList<SurfaceSiteNode> Nodes,
    IReadOnlyList<string> ChecklistSteps);

/// <summary>
/// Offline catalog of Guardian Structure/Ruin schematic maps, Ram Tah relic pairings,
/// and Odyssey Settlement economy infiltration layouts.
/// </summary>
public static class SurfaceSiteTacticalCatalog
{
    public static IReadOnlyList<SurfaceSiteProfile> All { get; } = new[]
    {
        // --- GUARDIAN STRUCTURES (BLUEPRINTS) ---
        new SurfaceSiteProfile(
            "struct-module", "GuardianStructure",
            "Guardian Structure — Module Blueprint (Turtle / Fistbump)",
            "6 Energy Pylons · Charge all 6 within timer → drop Ancient Relic on X → scan Orb Data Terminal.",
            new SurfaceSiteNode[]
            {
                new("data", "ORB", "terminal", 50, 14, "Data Terminal (Module Blueprint)"),
                new("relic_pad", "X", "relic", 50, 26, "Eject 1× Ancient Relic onto activation pad"),
                new("p1", "P1", "pylon", 38, 22, "North-West Inner Pylon (rises when approaching)"),
                new("p2", "P2", "pylon", 62, 22, "North-East Inner Pylon"),
                new("p3", "P3", "pylon", 22, 48, "West Wing Pylon"),
                new("p4", "P4", "pylon", 78, 48, "East Wing Pylon"),
                new("p5", "P5", "pylon", 30, 78, "South-West Courtyard Pylon"),
                new("p6", "P6", "pylon", 70, 78, "South-East Courtyard Pylon"),
                new("ob1", "OB1", "obelisk", 50, 56, "Active Obelisk Cluster (requires Orb/Casket/Tablet)")
            },
            new[]
            {
                "1. Clear Sentinels (park ship with Point Defense near perimeter).",
                "2. Trigger all 6 Energy Pylons (P1–P6) to expose crystals.",
                "3. Charge P1–P6 (each adds timer seconds).",
                "4. Eject Ancient Relic on pad X, then Data-Link scan the Orb Terminal."
            }),
        new SurfaceSiteProfile(
            "struct-weapon", "GuardianStructure",
            "Guardian Structure — Weapon Blueprint (Bear / Hammerbot)",
            "6 Energy Pylons spread along flanking ridges · Relic pad unlocks Weapon Blueprint Terminal.",
            new SurfaceSiteNode[]
            {
                new("data", "ORB", "terminal", 50, 13, "Data Terminal (Weapon Blueprint)"),
                new("relic_pad", "X", "relic", 50, 25, "Eject 1× Ancient Relic onto pad"),
                new("p1", "P1", "pylon", 28, 28, "Upper West Pylon"),
                new("p2", "P2", "pylon", 72, 28, "Upper East Pylon"),
                new("p3", "P3", "pylon", 16, 55, "Outer West Ridge Pylon"),
                new("p4", "P4", "pylon", 84, 55, "Outer East Ridge Pylon"),
                new("p5", "P5", "pylon", 36, 82, "South-West Plaza Pylon"),
                new("p6", "P6", "pylon", 64, 82, "South-East Plaza Pylon"),
                new("rel1", "REL", "relic", 18, 82, "Relic Pillar Spire (shoot crystal top)")
            },
            new[]
            {
                "1. Shoot top of a Relic Pillar Spire to collect an Ancient Relic.",
                "2. Expose & charge all 6 Pylons (P1–P6).",
                "3. Drop Ancient Relic at X and scan Orb Terminal for Weapon Blueprint."
            }),
        new SurfaceSiteProfile(
            "struct-vessel", "GuardianStructure",
            "Guardian Structure — Vessel/SLF Blueprint (Robolobster / Crossroads)",
            "Requires Ancient Key (from orbiting Guardian Beacon!) instead of Ancient Relic on pad X.",
            new SurfaceSiteNode[]
            {
                new("data", "ORB", "terminal", 50, 13, "Data Terminal (Vessel / SLF Blueprint)"),
                new("relic_pad", "KEY", "relic", 50, 25, "Drop Ancient Key (from Guardian Beacon in orbit!)"),
                new("p1", "P1", "pylon", 34, 24, "Inner West Pylon"),
                new("p2", "P2", "pylon", 66, 24, "Inner East Pylon"),
                new("p3", "P3", "pylon", 20, 50, "Mid-West Pylon"),
                new("p4", "P4", "pylon", 80, 50, "Mid-East Pylon"),
                new("p5", "P5", "pylon", 25, 80, "South-West Pylon"),
                new("p6", "P6", "pylon", 75, 80, "South-East Pylon")
            },
            new[]
            {
                "1. Scan & energize Guardian Beacon in orbit first to get Ancient Key.",
                "2. Expose & charge all 6 Pylons (P1–P6) on surface.",
                "3. Drop Ancient Key on KEY pad and scan Orb Terminal for Vessel Blueprint."
            }),

        // --- ANCIENT RUINS (RAM TAH DECODING THE ANCIENT RUINS) ---
        new SurfaceSiteProfile(
            "ruins-alpha", "GuardianRuins",
            "Ancient Ruins — Alpha Layout (Ram Tah Mission)",
            "4 circular plazas + Central Obelisk Bank · Pair SRV cargo items and Data-Link scan active obelisks.",
            new SurfaceSiteNode[]
            {
                new("bio", "BIO", "obelisk", 25, 25, "Biology: Urn+Orb, Orb+Casket, Casket+Relic, Relic+Totem"),
                new("cult", "CULT", "obelisk", 75, 25, "Culture: Casket+Urn, Totem+Orb, Tablet+Relic"),
                new("hist", "HIST", "obelisk", 50, 50, "History Center: Orb+Urn, Relic+Casket, Tablet+Totem"),
                new("lang", "LANG", "obelisk", 25, 76, "Language: Urn+Tablet, Casket+Casket, Totem+Urn"),
                new("tech", "TECH", "obelisk", 75, 76, "Technology: Urn+Relic, Tablet+Casket, Orb+Orb"),
                new("relic_s", "ART", "relic", 50, 18, "Ancient Artefacts scattered along sunken walls")
            },
            new[]
            {
                "1. Keep 1 of each artefact onboard ship/SRV: Casket, Orb, Relic, Tablet, Totem, Urn.",
                "2. Biology = Urn+Orb / Casket+Relic | Culture = Casket+Urn / Totem+Orb.",
                "3. History = Orb+Urn / Tablet+Totem | Language = Urn+Tablet | Tech = Urn+Relic."
            }),
        new SurfaceSiteProfile(
            "ruins-beta", "GuardianRuins",
            "Ancient Ruins — Beta / Gamma Obelisk Bank",
            "Double-perimeter ruin layout · Active obelisks glow cyan and respond to matching relic cargo.",
            new SurfaceSiteNode[]
            {
                new("north", "N-BANK", "obelisk", 50, 20, "North Bank (History & Language pairs)"),
                new("west", "W-BANK", "obelisk", 20, 50, "West Wing (Culture: Totem+Casket / Urn+Totem)"),
                new("east", "E-BANK", "obelisk", 80, 50, "East Wing (Technology: Relic+Tablet / Orb+Tablet)"),
                new("south", "S-BANK", "obelisk", 50, 80, "South Bank (Biology: Orb+Relic / Casket+Urn)"),
                new("art", "RELIC", "relic", 50, 50, "Central Pillar Relic Spawn")
            },
            new[]
            {
                "1. Only glowing obelisks with 2 etched glyph bands can be scanned.",
                "2. Wait ~5s between scans for Ram Tah inbox confirmation message."
            }),

        // --- ODYSSEY HUMAN SETTLEMENTS (INFILTRATION & TACTICAL ZONES) ---
        new SurfaceSiteProfile(
            "odyssey-ind", "OdysseySettlement",
            "Odyssey Settlement — Industrial / Extraction",
            "Priority infiltration schematic · Disable Alarms inside CMD or PWR before harvesting Regulator & Data.",
            new SurfaceSiteNode[]
            {
                new("pwr", "PWR", "building-pwr", 26, 30, "Power Center (Power Regulator + Security/Alarms panel often Level 1-2)"),
                new("cmd", "CMD", "building-cmd", 52, 26, "Command Building (Alarms, Turret/Scan Controls, High Data)"),
                new("sec", "SEC", "building-sec", 76, 34, "Security / Guard Post (Level 2-3 Clearance + Locker Weapons)"),
                new("sto", "STO", "building-loot", 30, 74, "Storage / Processing (Manufacturing & Tech Goods Containers)"),
                new("hab", "HAB", "building-loot", 68, 74, "Habitation (Suit Schematics, Locker Assets & Personal Data)")
            },
            new[]
            {
                "1. Terminal Lookup: tag 'Settlement Alarms' & closest Level-2/3 NPC for e-breach/clone.",
                "2. Disable Alarms & Authorization Scans at CMD/SEC before cutting panels.",
                "3. Loot STO/IND data ports first; pull Power Regulator from PWR last before exfil."
            }),
        new SurfaceSiteProfile(
            "odyssey-hightech", "OdysseySettlement",
            "Odyssey Settlement — Research / High Tech",
            "High density of Data Ports (LAB/CMD) · Watch for restricted clean-room Level 2-3 doors.",
            new SurfaceSiteNode[]
            {
                new("pwr", "PWR", "building-pwr", 22, 36, "Power Reactor (Alarms & Power Regulator)"),
                new("cmd", "CMD", "building-cmd", 50, 22, "Command / Ops Center (Settlement Alarms, Defence Grid)"),
                new("lab", "LAB", "building-loot", 76, 36, "Research Lab (Top Data Ports: Suit/Weapon/Research Schematics)"),
                new("med", "MED", "building-loot", 34, 76, "Medbay / Bio Dome (Health Monitor, Chemical/Biological Data)"),
                new("hab", "HAB", "building-loot", 66, 76, "Staff Quarters (Additional Personal Lockers & Charge Port)")
            },
            new[]
            {
                "1. Clone Level 2-3 researcher profile via Profile Analyser before entering LAB.",
                "2. Shut down Alarms at CMD first if planning e-breach or hostile takedown.",
                "3. Download from LAB Data Ports, then optionally pull Power Regulator."
            }),
        new SurfaceSiteProfile(
            "odyssey-mil", "OdysseySettlement",
            "Odyssey Settlement — Military / Command Base",
            "Heavy patrol & Skimmer security · Anti-ship defences active if hostile.",
            new SurfaceSiteNode[]
            {
                new("cmd", "CMD", "building-cmd", 50, 26, "Command / Defence Core (Turrets, Skimmers, Settlement Alarms)"),
                new("pwr", "PWR", "building-pwr", 24, 34, "Hardened Power Plant (Level 3 Security + Power Regulator)"),
                new("sec", "SEC", "building-sec", 76, 34, "Armoury / Barracks (Weapon Modules & Heavy Lockers)"),
                new("pad", "PAD", "building-loot", 50, 76, "Landing Pad Perimeter & Comms Relays (Watch Anti-Ship Turrets)")
            },
            new[]
            {
                "1. Land > 1.2 km outside turret perimeter or approach at low altitude.",
                "2. Disable Alarms + Anti-Ship + Anti-Personnel turrets inside CMD.",
                "3. Recall ship only after Command turret grid is offline."
            })
    };

    public static SurfaceSiteProfile? GetById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return All[0];
        foreach (var p in All)
        {
            if (string.Equals(p.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
                return p;
        }
        return All[0];
    }

    /// <summary>
    /// Suggests the best matching schematic profile from the commander's current telemetry.
    /// </summary>
    public static string RecommendSiteId(ShipState state)
    {
        string body = state.BodyName ?? "";
        string station = state.StationName ?? "";
        string eco = state.Economy ?? "";

        if (station.Contains("Guardian", StringComparison.OrdinalIgnoreCase) ||
            body.Contains("Guardian", StringComparison.OrdinalIgnoreCase))
            return "struct-module";
        if (station.Contains("Ancient Ruins", StringComparison.OrdinalIgnoreCase))
            return "ruins-alpha";
        if (eco.Contains("Military", StringComparison.OrdinalIgnoreCase) ||
            station.Contains("Fortress", StringComparison.OrdinalIgnoreCase) ||
            station.Contains("Barracks", StringComparison.OrdinalIgnoreCase))
            return "odyssey-mil";
        if (eco.Contains("High Tech", StringComparison.OrdinalIgnoreCase) ||
            station.Contains("Research", StringComparison.OrdinalIgnoreCase) ||
            station.Contains("Bio", StringComparison.OrdinalIgnoreCase))
            return "odyssey-hightech";
        if (state.OnFootOnPlanet || state.OnFoot || state.Landed)
            return "odyssey-ind";
        return "struct-module";
    }
}
