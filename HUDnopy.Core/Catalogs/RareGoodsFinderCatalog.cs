// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Catalogs/RareGoodsFinderCatalog.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Offline 3D catalog of 95 Spansh-verified Elite Dangerous rare
//              commodities with Sol-centered coordinates, arrival LS, pad size,
//              typical allocation, permit/restriction flags, and proximity search.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace HUDnopy.Services;

/// <summary>
/// Static catalog definition for an Elite Dangerous rare commodity and its source station.
/// </summary>
public sealed record RareGoodCatalogEntry(
    string CommodityName,
    string Category,
    string SystemName,
    string StationName,
    double X,
    double Y,
    double Z,
    int DistanceToArrivalLs,
    string PadSize,
    int TypicalAllocationTons,
    bool PermitRequired,
    bool RestrictedOrIllegal);

/// <summary>
/// Proximity-ranked rare commodity search result computed relative to a reference 3D position.
/// </summary>
public sealed record NearbyRareGoodResult(
    string CommodityName,
    string Category,
    string SystemName,
    string StationName,
    double DistanceLy,
    string DistanceLyDisplay,
    int DistanceToArrivalLs,
    string ArrivalLsDisplay,
    string PadSize,
    int TypicalAllocationTons,
    string AllocationDisplay,
    bool PermitRequired,
    bool RestrictedOrIllegal,
    string FlagsDisplay);

/// <summary>
/// JSON response payload returned by <c>GET /api/trade/rares/nearby</c>.
/// </summary>
internal sealed record NearbyRareGoodsResponseDto(
    bool Success,
    bool Redacted,
    bool UsingLivePosition,
    string ReferenceSystem,
    int TotalCatalogCount,
    IReadOnlyList<NearbyRareGoodResult> Items);

/// <summary>
/// Curated offline catalog and 3D distance finder for 95 Elite Dangerous rare commodities
/// with zero external network calls (coordinates verified against Spansh).
/// </summary>
public static class RareGoodsFinderCatalog
{
    /// <summary>
    /// All curated rare commodity source stations with Sol-centered galactic coordinates (LY).
    /// </summary>
    public static readonly RareGoodCatalogEntry[] Entries =
    [
        // 67 live-verified Spansh rare commodity sources
        new("Aepyornis Egg", "Foods", "47 Ceti", "Glushko Station", -14.125, -116.96875, -32.53125, 592313, "L", 7, false, false),
        new("Alacarakmo Skin Art", "Consumer Items", "Alacarakmo", "Weyl Gateway", -32.40625, 169.53125, -49.4375, 15, "L", 45, false, false),
        new("Altairian Skin", "Consumer Items", "Altair", "Solo Orbiter", -12.3125, -2.75, 11.0, 667, "L", 42, false, false),
        new("Anduliga Fire Works", "Consumer Items", "Anduliga", "Celsius Estate", 124.625, 2.5, 61.25, 626424, "M", 5, false, false),
        new("Any Na Coffee", "Foods", "Any Na", "Libby Orbital", 125.65625, -1.71875, 14.09375, 580, "L", 17, false, false),
        new("Azure Milk", "Foods", "Leesti", "George Lucas", 72.75, 48.75, 68.25, 260, "L", 21, false, false),
        new("Baltah'sine Vacuum Krill", "Foods", "Baltah'Sine", "Baltha'Sine Station", 85.15625, -56.3125, 40.34375, 359, "L", 18, false, false),
        new("CD-75 Kitten Brand Coffee", "Foods", "CD-75 661", "Kirk Dock", 67.875, -21.5, 51.15625, 339, "L", 18, false, false),
        new("Centauri Mega Gin", "Legal Drugs", "Alpha Centauri", "Hutton Orbital", 3.03125, -0.09375, 3.15625, 6395198, "M", 14, false, false),
        new("Ceremonial Heike Tea", "Foods", "Heike", "Brunel City", -76.96875, 71.90625, 69.1875, 409, "L", 12, false, false),
        new("Chateau De Aegaeon", "Legal Drugs", "Aegaeon", "Schweickart Station", 46.90625, 23.625, -59.75, 8770, "L", 14, false, false),
        new("Cherbones Blood Crystals", "Metals", "Cherbones", "Chalker Landing", 5.1875, 84.53125, -16.75, 577772, "M", 8, false, false),
        new("Coquim Spongiform Victuals", "Foods", "Coquim", "Hirayama Installation", 20.75, -82.25, 33.59375, 605, "L", 20, false, false),
        new("Crom Silver Fesh", "Legal Drugs", "Crom", "Chorel Survey", 53.0625, -17.34375, 8.46875, 1277, "M", 9, true, false),
        new("Damna Carapaces", "Textiles", "Damna", "Nemere Market", -40.53125, 4.375, -124.25, 2975, "L", 15, false, false),
        new("Delta Phoenicis Palms", "Chemicals", "Delta Phoenicis", "Trading Post", 53.90625, -130.6875, 14.65625, 3710, "L", 17, false, false),
        new("Deuringas Truffles", "Foods", "Deuringas", "Shukor Hub", 137.3125, 3.84375, -35.90625, 802, "L", 7, false, false),
        new("Diso Ma Corn", "Foods", "Diso", "Shifnalport", 72.15625, 48.75, 70.75, 284, "L", 45, false, false),
        new("Eleu Thermals", "Consumer Items", "Eleu", "Finney Dock", -29.65625, 32.6875, 104.84375, 333, "L", 13, false, false),
        new("Eshu Umbrellas", "Consumer Items", "Eshu", "Shajn Terminal", 120.78125, -247.1875, -16.4375, 1743, "L", 9, false, false),
        new("Fujin Tea", "Foods", "Fujin", "Futen Spaceport", -6.03125, -30.375, -59.03125, 550, "L", 21, false, false),
        new("Gerasian Gueuze Beer", "Legal Drugs", "Geras", "Yurchikhin Port", -7.03125, -12.875, -56.375, 1052840, "L", 60, false, false),
        new("Gilya Signature Weapons", "Weapons", "Gilya", "Bell Orbital", -76.78125, 51.03125, 21.75, 460, "L", 18, false, true),
        new("Goman Yaupon Coffee", "Foods", "Goman", "Gustav Sporer Port", 151.875, -173.78125, 25.28125, 271, "L", 16, false, false),
        new("Haiden Black Brew", "Foods", "Haiden", "Searfoss Enterprise", -142.03125, -13.34375, -43.90625, 563339, "L", 21, false, false),
        new("Helvetitj Pearls", "Metals", "Helvetitj", "Friend Orbital", -23.1875, 80.03125, 61.84375, 445, "L", 6, false, false),
        new("HR 7221 Wheat", "Foods", "HR 7221", "Veron City", 58.53125, -55.8125, 91.25, 1896, "L", 16, false, false),
        new("Indi Bourbon", "Legal Drugs", "Epsilon Indi", "Mansfield Orbiter", 3.125, -8.875, 7.125, 143, "L", 16, false, false),
        new("Jaques Quinentian Still", "Consumer Items", "Colonia", "Jaques Station", -9530.5, -910.28125, 19808.125, 1579, "L", 81, false, false),
        new("Jaradharre Puzzle Box", "Consumer Items", "Jaradharre", "Gohar Station", 39.53125, 21.28125, 56.625, 525562, "L", 16, false, false),
        new("Jaroua Rice", "Foods", "Jaroua", "McCool City", 157.53125, -110.53125, 28.25, 143, "L", 27, false, false),
        new("Jotun Mookah", "Textiles", "Jotun", "Icelock", -11.03125, -79.21875, -92.3125, 80, "L", 31, true, false),
        new("Kachirigin Filter Leeches", "Medicines", "Kachirigin", "Nowak Orbital", -105.375, -73.34375, 27.75, 340, "L", 15, false, false),
        new("Kamitra Cigars", "Legal Drugs", "Kamitra", "Hammel Terminal", 5.53125, -183.40625, 63.84375, 82, "L", 45, false, false),
        new("Kamorin Historic Weapons", "Weapons", "Kamorin", "Godwin Vision", -123.875, -81.59375, 45.1875, 449, "L", 12, false, true),
        new("Karetii Couture", "Consumer Items", "Karetii", "Sinclair Platform", -125.59375, 44.03125, 78.40625, 988, "M", 8, false, false),
        new("Kongga Ale", "Legal Drugs", "Kongga", "Laplace Ring", -104.15625, 82.71875, -32.375, 254, "L", 16, false, false),
        new("Koro Kung Pellets", "Chemicals", "Korro Kung", "Lonchakov Orbital", 81.03125, 52.84375, 31.5, 622638, "L", 20, false, false),
        new("Lavian Brandy", "Legal Drugs", "Lave", "Lave Station", 75.75, 48.75, 70.75, 300, "L", 24, false, false),
        new("Leathery Eggs", "Consumer Items", "Zaonce", "Ridley Scott", 80.75, 48.75, 69.25, 384, "L", 2, false, false),
        new("Leestian Evil Juice", "Legal Drugs", "Leesti", "George Lucas", 72.75, 48.75, 68.25, 260, "L", 42, false, false),
        new("Medb Starlube", "Chemicals", "Medb", "Vela Dock", 12.78125, 4.8125, 39.34375, 1686853, "L", 51, false, false),
        new("Meta-Alloys", "Industrial Materials", "Maia", "Darnielle's Progress", -81.78125, -149.4375, -343.375, 632, "L", 2, false, false),
        new("Momus Bog Spaniel", "Consumer Items", "Momus Reach", "Tartarus Point", -34.9375, -44.15625, -77.34375, 414, "L", 7, false, false),
        new("Mukusubii Chitin-os", "Foods", "Mukusubii", "Ledyard Dock", -147.46875, -64.125, 46.09375, 505150, "L", 15, false, false),
        new("Neritus Berries", "Foods", "Neritus", "Toll Ring", 75.4375, 2.625, -30.875, 524, "M", 1, false, false),
        new("Njangari Saddles", "Consumer Items", "Njangari", "Lee Hub", 8.875, -205.4375, 64.375, 21312, "L", 20, false, false),
        new("Ochoeng Chillies", "Foods", "Ochoeng", "Roddenberry Gateway", -139.0625, -2.3125, -6.65625, 484, "L", 21, false, false),
        new("Orrerian Vicious Brew", "Foods", "Orrere", "Sharon Lee Free Market", 68.84375, 48.75, 76.75, 962, "L", 32, false, false),
        new("Rajukru Multi-Stoves", "Consumer Items", "Rajukru", "Snyder Terminal", -96.9375, 143.4375, 4.625, 117, "L", 48, false, false),
        new("Rusani Old Smokey", "Legal Drugs", "Rusani", "Fernandes Market", -64.75, 57.21875, -82.625, 73, "L", 10, false, false),
        new("Sanuma Decorative Meat", "Foods", "Sanuma", "Dunyach Gateway", 153.4375, 61.4375, 79.03125, 7694, "L", 34, false, false),
        new("Saxon Wine", "Legal Drugs", "9 Aurigae", "Hunt Enterprise", -32.75, 10.5, -78.5625, 67891, "L", 13, false, false),
        new("Tarach Spice", "Legal Drugs", "Tarach Tor", "Tranquillity", -13.125, -81.0, -20.28125, 359, "L", 16, false, true),
        new("The Hutton Mug", "Consumer Items", "Alpha Centauri", "Hutton Orbital", 3.03125, -0.09375, 3.15625, 6395198, "M", 45, false, false),
        new("Thrutis Cream", "Legal Drugs", "Thrutis", "Kingsbury Dock", -90.6875, 8.125, -79.53125, 291, "L", 11, false, false),
        new("Tiolce Waste2Paste Units", "Consumer Items", "Tiolce", "Gordon Terminal", 10.5, -34.78125, 25.0625, 158, "L", 13, false, false),
        new("Uszaian Tree Grub", "Foods", "Uszaa", "Guest Installation", 68.84375, 48.75, 74.75, 4350, "L", 14, false, false),
        new("Utgaroar Millennial Eggs", "Foods", "Utgaroar", "Fort Klarix", -0.15625, -102.75, -5.5625, 167, "L", 8, false, false),
        new("Uzumoku Low-G Wings", "Consumer Items", "Uzumoku", "Sverdrup Ring", -95.21875, 9.875, -74.125, 505366, "L", 14, false, false),
        new("V Herculis Body Rub", "Medicines", "V1090 Herculis", "Kaku Plant", -44.9375, 36.9375, 13.46875, 1238962, "M", 20, false, false),
        new("Vega Slimweed", "Medicines", "Vega", "Taylor City", -21.90625, 8.125, 9.0, 1083, "L", 28, true, false),
        new("Vidavantian Lace", "Consumer Items", "Vidavanta", "Lee Mines", -50.9375, 90.21875, 65.8125, 516865, "M", 8, false, false),
        new("Wulpa Hyperbore Systems", "Machinery", "Wulpa", "Williams Gateway", -126.09375, -83.09375, -85.5625, 28, "L", 10, false, false),
        new("Wuthielo Ku Froth", "Legal Drugs", "Wuthielo Ku", "Tarter Dock", 68.3125, -190.03125, 12.375, 174, "L", 17, false, false),
        new("Xihe Biomorphic Companions", "Technology", "Xihe", "Zhen Dock", -19.8125, -35.375, 34.0, 1961, "L", 40, false, false),
        new("Yaso Kondi Leaf", "Legal Drugs", "Yaso Kondi", "Wheeler Market", 4.9375, -175.90625, -0.90625, 113, "L", 9, false, false),

        // 28 additional classic rare commodity sources (Spansh-verified coordinates & stations)
        new("Aganippe Rush", "Medicines", "Aganippe", "Julian Market", -11.5625, 43.8125, 11.625, 135, "L", 12, false, true),
        new("Arouca Conventual Sweets", "Foods", "Arouca", "Shipton Orbital", 104.96875, -6.53125, -4.40625, 384, "L", 12, false, false),
        new("Bast Snake Gin", "Legal Drugs", "Bast", "Hart Station", -36.46875, 16.15625, -34.9375, 204, "L", 10, false, false),
        new("Belalans Ray Leather", "Textiles", "Belalans", "Boscovich Ring", 81.625, -94.875, -58.5625, 78, "L", 10, false, false),
        new("Chi Eridani Marine Paste", "Foods", "Chi Eridani", "Steve Masters", 26.28125, -51.75, 4.625, 2250, "L", 18, false, false),
        new("Eranin Pearl Whisky", "Legal Drugs", "Eranin", "Azeban City", -22.84375, 36.53125, -1.1875, 295, "L", 8, false, true),
        new("Esuseku Caviar", "Foods", "Esuseku", "Savinykh Orbital", -107.875, 29.5625, -20.9375, 275, "L", 10, false, false),
        new("Ethgreze Tea Buds", "Foods", "Ethgreze", "Bloch Station", -30.03125, 72.34375, -23.8125, 351, "L", 10, false, false),
        new("HIP 80364 Organophosphate", "Chemicals", "HIP 80364", "Stasheff Colony", -101.59375, 93.78125, 9.90625, 2637, "L", 19, false, false),
        new("Karsuki Locusts", "Foods", "Karsuki Ti", "West Market", 134.03125, -163.59375, 71.0625, 27, "L", 18, false, false),
        new("Live Hecate Sea Worms", "Foods", "Hecate", "RJH1972", -56.0, -25.125, -44.28125, 523, "L", 13, false, false),
        new("LTT Hypersweet", "Foods", "LTT 9360", "Smeaton Orbital", -16.59375, -62.6875, 21.40625, 1872721, "L", 19, false, false),
        new("Lucan Onionhead", "Legal Drugs", "Tanmark", "Cassie-L-Peia", 1.6875, -77.875, -30.09375, 414, "L", 8, false, true),
        new("Master Chefs", "Slavery", "Noti", "Weber Gateway", 72.15625, 42.8125, -31.4375, 74, "L", 10, false, true),
        new("Mechucos High Tea", "Foods", "Mechucos", "Brandenstein Port", 67.03125, 39.59375, -70.09375, 534542, "M", 8, false, false),
        new("Motrona Experience Jelly", "Legal Drugs", "Dea Motrona", "Pinzon Dock", -12.15625, 62.625, 29.71875, 1758529, "M", 13, false, true),
        new("Mulachi Giant Fungus", "Foods", "Mulachi", "Clark Terminal", 6.25, -5.78125, 35.9375, 594266, "L", 19, false, false),
        new("Nguna Modern Antiques", "Consumer Items", "Nguna", "Biggle Hub", -122.78125, -102.53125, -22.5625, 1873, "L", 18, false, false),
        new("Onionhead", "Legal Drugs", "Kappa Fornacis", "Harvestport", 12.46875, -66.71875, -22.90625, 918, "L", 8, false, true),
        new("Pantaa Prayer Sticks", "Medicines", "George Pantazis", "Zamka Platform", -12.09375, -16.0, -14.21875, 46, "L", 18, false, false),
        new("Soontill Relics", "Consumer Items", "Ngurii", "Cheranovsky City", 169.5, -42.34375, 87.0625, 1265, "L", 80, false, false),
        new("Sothis Crystalline Gold", "Metals", "Sothis", "Newholm Station", -352.78125, 10.5, -346.34375, 1844, "L", 20, false, false),
        new("Tanmark Tranquil Tea", "Foods", "Tanmark", "Cassie-L-Peia", 1.6875, -77.875, -30.09375, 414, "L", 9, false, false),
        new("Tauri Chimes", "Medicines", "39 Tauri", "Porta", -7.3125, -20.28125, -50.90625, 994, "L", 17, false, false),
        new("Toxandji Virocide", "Chemicals", "Toxandji", "Tsunenaga Orbital", 155.09375, -12.40625, 61.0625, 6793, "L", 18, false, false),
        new("The Waters of Shintara", "Medicines", "Shinrarta Dezhra", "Jameson Memorial", 55.71875, 17.59375, 27.15625, 326, "L", 6, true, false),
        new("Witchhaul Kobe Beef", "Foods", "Witchhaul", "Hornby Terminal", -13.25, -52.0625, -65.875, 221, "L", 18, false, false),
        new("Zeessze Ant Grub Glue", "Consumer Items", "Zeessze", "Nicollier Hangar", -19.8125, -3.25, -14.28125, 489, "L", 18, false, false)
    ];

    /// <summary>Returns <see langword="true"/> when <paramref name="starPos"/> holds finite 3D coordinates.</summary>
    public static bool HasValidStarPos(double[]? starPos) =>
        starPos is { Length: >= 3 } &&
        double.IsFinite(starPos[0]) &&
        double.IsFinite(starPos[1]) &&
        double.IsFinite(starPos[2]);

    /// <summary>
    /// Searches the curated rare commodities catalog sorted by 3D distance from
    /// <paramref name="referenceStarPos"/> (falling back to Sol <c>(0, 0, 0)</c> when unavailable).
    /// </summary>
    public static IReadOnlyList<NearbyRareGoodResult> FindNearby(
        double[]? referenceStarPos,
        double maxDistanceLy = 150.0,
        bool requireLargePad = false,
        int maxArrivalLs = 5000,
        bool excludePermit = true,
        bool excludeIllegal = false,
        string? query = null,
        int limit = 25)
    {
        bool hasLivePos = HasValidStarPos(referenceStarPos);
        double refX = hasLivePos ? referenceStarPos![0] : 0.0;
        double refY = hasLivePos ? referenceStarPos![1] : 0.0;
        double refZ = hasLivePos ? referenceStarPos![2] : 0.0;

        int clampedLimit = Math.Clamp(limit, 1, 100);
        double effectiveMaxLy = double.IsFinite(maxDistanceLy) && maxDistanceLy > 0.0 ? maxDistanceLy : double.PositiveInfinity;
        int effectiveMaxLs = maxArrivalLs > 0 ? maxArrivalLs : int.MaxValue;
        string trimmedQuery = (query ?? "").Trim();

        var matches = new List<NearbyRareGoodResult>();
        foreach (var entry in Entries)
        {
            if (requireLargePad && !string.Equals(entry.PadSize, "L", StringComparison.OrdinalIgnoreCase))
                continue;
            if (entry.DistanceToArrivalLs > effectiveMaxLs)
                continue;
            if (excludePermit && entry.PermitRequired)
                continue;
            if (excludeIllegal && entry.RestrictedOrIllegal)
                continue;
            if (trimmedQuery.Length > 0 &&
                !entry.CommodityName.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase) &&
                !entry.SystemName.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase) &&
                !entry.StationName.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase) &&
                !entry.Category.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            double dx = entry.X - refX;
            double dy = entry.Y - refY;
            double dz = entry.Z - refZ;
            double dist = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
            if (!double.IsFinite(dist) || dist > effectiveMaxLy)
                continue;

            double roundedDist = Math.Round(dist, 1);
            matches.Add(new NearbyRareGoodResult(
                entry.CommodityName,
                entry.Category,
                entry.SystemName,
                entry.StationName,
                roundedDist,
                string.Create(CultureInfo.InvariantCulture, $"{roundedDist:0.0} LY"),
                entry.DistanceToArrivalLs,
                string.Create(CultureInfo.InvariantCulture, $"{entry.DistanceToArrivalLs:N0} LS"),
                entry.PadSize,
                entry.TypicalAllocationTons,
                string.Create(CultureInfo.InvariantCulture, $"{entry.TypicalAllocationTons} t"),
                entry.PermitRequired,
                entry.RestrictedOrIllegal,
                FormatFlags(entry.PermitRequired, entry.RestrictedOrIllegal)));
        }

        matches.Sort(static (a, b) =>
        {
            int cmp = a.DistanceLy.CompareTo(b.DistanceLy);
            if (cmp != 0) return cmp;
            cmp = a.DistanceToArrivalLs.CompareTo(b.DistanceToArrivalLs);
            if (cmp != 0) return cmp;
            cmp = b.TypicalAllocationTons.CompareTo(a.TypicalAllocationTons);
            if (cmp != 0) return cmp;
            return string.Compare(a.CommodityName, b.CommodityName, StringComparison.OrdinalIgnoreCase);
        });

        if (matches.Count > clampedLimit)
            matches.RemoveRange(clampedLimit, matches.Count - clampedLimit);

        return matches;
    }

    /// <summary>
    /// Builds a concise zero-LLM spoken/chat summary of the closest rare goods for COVAS.
    /// </summary>
    public static string BuildNearbySummary(
        double[]? starPos,
        string? currentSystem,
        bool requireLargePad = false,
        int maxArrivalLs = 5000,
        int topCount = 5)
    {
        bool hasLivePos = HasValidStarPos(starPos);
        string refLabel = hasLivePos && HttpClientHeaderDefaults.IsValidSystemName(currentSystem)
            ? currentSystem!.Trim()
            : "Sol";

        var items = FindNearby(
            starPos,
            maxDistanceLy: 150.0,
            requireLargePad: requireLargePad,
            maxArrivalLs: maxArrivalLs,
            excludePermit: true,
            excludeIllegal: false,
            query: null,
            limit: Math.Clamp(topCount, 1, 10));

        if (items.Count == 0)
        {
            return maxArrivalLs > 0
                ? $"No non-permit rare goods found within 150 light years of {refLabel} under {maxArrivalLs} light seconds."
                : $"No non-permit rare goods found within 150 light years of {refLabel}.";
        }

        string list = string.Join(
            "; ",
            items.Select(static i => string.Create(
                CultureInfo.InvariantCulture,
                $"{i.CommodityName} at {i.StationName} in {i.SystemName} ({i.DistanceLy:0.0} LY, {i.DistanceToArrivalLs} LS, Pad {i.PadSize})")));

        return hasLivePos
            ? $"Nearest rare goods from {refLabel}: {list}."
            : $"Nearest rare goods from Sol (no live position yet): {list}.";
    }

    private static string FormatFlags(bool permitRequired, bool restrictedOrIllegal)
    {
        if (permitRequired && restrictedOrIllegal) return "🔒 Permit · ⚠ Restricted";
        if (permitRequired) return "🔒 Permit";
        if (restrictedOrIllegal) return "⚠ Restricted";
        return "✓ Legal";
    }
}
