// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Exploration/SystemMapLayoutBuilder.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Computes Elite Dangerous-style 2D orbital tree layout using Journal
//              Parents hierarchy (left-side barycentre tree bus, circumbinary X
//              barycentres positioned immediately after the inner binary star pair
//              A+B, stellar asteroid belts, planets & orbiting brown dwarfs on main
//              horizontal axis, exclusive binary pair brackets, vertical moons,
//              left-side moon binary brackets, right-branched sub-moons, and station
//              structural icons) shared between Desktop WPF and Web HUD.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Positioned 2D node representing a celestial body, circumbinary barycentre (×),
/// or stellar asteroid belt in the interactive System Map.
/// </summary>
public sealed record SystemMapNode(
    ExplorationBodyItem Body,
    double X,
    double Y,
    double RadiusPx,
    string FillHex,
    string StrokeHex,
    string? AtmosphereHaloHex,
    bool IsEarthLike,
    bool IsStar,
    bool IsRootStar,
    bool HasRings,
    bool HasBioHalo,
    bool IsHighGravity,
    bool IsLandable,
    bool IsSpanshOnly,
    string ShortLabel,
    int ParentIndex,
    int StarBandIndex,
    int IndentLevel,
    bool IsBarycentre = false,
    bool IsAsteroidBelt = false,
    int StationCount = 0,
    string? StationsSummary = null,
    bool IsTerraformable = false,
    bool HasGeoSignals = false,
    bool IsPristineRing = false,
    bool IsFirstDiscoveryCandidate = false,
    double? SemiMajorAxisMeters = null,
    double? Eccentricity = null,
    double? OrbitalPeriodSeconds = null,
    double? PeriapsisDeg = null);

/// <summary>
/// Top orbital bracket connecting an exclusive binary pair of horizontal bodies sharing a Null barycentre.
/// </summary>
public sealed record SystemMapBinaryBracket(
    double X1,
    double X2,
    double TopY,
    double AnchorY1,
    double AnchorY2);

/// <summary>
/// Left-side vertical bracket connecting an exclusive binary pair of moons sharing a Null barycentre.
/// </summary>
public sealed record SystemMapMoonBracket(
    double LeftX,
    double AnchorX1,
    double Y1,
    double AnchorX2,
    double Y2);

/// <summary>
/// Orthogonal line segment in the left-hand stellar barycentre tree bus.
/// </summary>
public sealed record SystemMapSpineLine(
    double X1,
    double Y1,
    double X2,
    double Y2);

/// <summary>
/// Complete 2D schematic layout for the interactive System Map.
/// </summary>
public sealed record SystemMapLayoutResult(
    List<SystemMapNode> Nodes,
    List<SystemMapBinaryBracket> Brackets,
    double CanvasWidth,
    double CanvasHeight,
    List<SystemMapSpineLine>? SpineLines = null,
    List<SystemMapMoonBracket>? MoonBrackets = null)
{
    public IReadOnlyList<SystemMapSpineLine> SafeSpineLines =>
        (IReadOnlyList<SystemMapSpineLine>?)SpineLines ?? Array.Empty<SystemMapSpineLine>();

    public IReadOnlyList<SystemMapMoonBracket> SafeMoonBrackets =>
        (IReadOnlyList<SystemMapMoonBracket>?)MoonBrackets ?? Array.Empty<SystemMapMoonBracket>();
}

/// <summary>
/// Transforms unified ShipState.ExplorationBodies into an Elite Dangerous-style 2D orbital diagram:
/// root stars grouped with their inner binary partners at the top-left, circumbinary barycentres (×)
/// placed immediately below the inner binary pair (before outer companion stars like C/D), stellar
/// asteroid belts, planets &amp; orbiting stars horizontally to their right (with top brackets only
/// for exclusive 2-body binary pairs), moons hanging vertically below their direct parent (with
/// left-side brackets for binary moon pairs), sub-moons branched to the right of their parent moon,
/// and orbital/surface station structural badges.
/// </summary>
public static partial class SystemMapLayoutBuilder
{
    private const double StarColumnX = 52;
    private const double FirstPlanetX = 122;
    private const double PlanetStepX = 52;
    private const double BinaryPairStepX = 44;
    private const double MoonStepY = 38;
    private const double SubMoonStepX = 28;
    private const double MinBandHeight = 86;
    private const double CompactStarOnlyBandHeight = 68;

    [GeneratedRegex(@"^([A-Z]+)(?:\s+|$)", RegexOptions.CultureInvariant)]
    private static partial Regex StarLetterPrefixRegex();

    [GeneratedRegex(@"^[A-Z]+$", RegexOptions.CultureInvariant)]
    private static partial Regex PureStarLettersRegex();

    [GeneratedRegex(@"^(?:[A-Z]+\s+)?\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex OrbitingStarNameRegex();

    private sealed class TreeEntry
    {
        public ExplorationBodyItem Body { get; init; } = null!;
        public string RelativeName { get; init; } = "";
        public bool IsStar { get; init; }
        public bool IsRootStar { get; set; }
        public List<TreeEntry> Children { get; } = new();
    }

    private sealed class LeftSpineBand
    {
        public string Key { get; init; } = "";
        public TreeEntry? RootStar { get; init; }
        public bool IsBarycentre { get; init; }
        public int? BarycentreId { get; set; }
        public List<TreeEntry> Horizontals { get; } = new();
        public int LeftNodeIndex { get; set; } = -1;
        public double CenterY { get; set; }
        public double AnchorLeftX { get; set; }
    }

    public static SystemMapLayoutResult Build(
        IReadOnlyList<ExplorationBodyItem> bodies,
        string? systemName = null)
    {
        var nodes = new List<SystemMapNode>();
        var brackets = new List<SystemMapBinaryBracket>();
        var spineLines = new List<SystemMapSpineLine>();
        var moonBrackets = new List<SystemMapMoonBracket>();
        if (bodies is null || bodies.Count == 0)
            return new SystemMapLayoutResult(nodes, brackets, 420, 150, spineLines, moonBrackets);

        string sysPrefix = "";
        var validBodies = new List<ExplorationBodyItem>(bodies.Count);
        for (int i = 0; i < bodies.Count; i++)
        {
            var b = bodies[i];
            if (b is not null)
            {
                validBodies.Add(b);
                if (sysPrefix.Length == 0 && !string.IsNullOrWhiteSpace(b.SystemName))
                    sysPrefix = b.SystemName;
            }
        }
        if (validBodies.Count == 0)
            return new SystemMapLayoutResult(nodes, brackets, 420, 150, spineLines, moonBrackets);
        if (!string.IsNullOrWhiteSpace(systemName))
            sysPrefix = systemName;

        validBodies.Sort(static (a, b) =>
        {
            int idCmp = (a.BodyId ?? int.MaxValue).CompareTo(b.BodyId ?? int.MaxValue);
            if (idCmp != 0) return idCmp;
            int starCmp = (!IsStarBody(a)).CompareTo(!IsStarBody(b));
            if (starCmp != 0) return starCmp;
            return string.Compare(a.BodyName ?? "", b.BodyName ?? "", StringComparison.OrdinalIgnoreCase);
        });

        int takeCount = Math.Min(80, validBodies.Count);
        var entries = new List<TreeEntry>(takeCount);
        for (int i = 0; i < takeCount; i++)
        {
            var b = validBodies[i];
            entries.Add(new TreeEntry
            {
                Body = b,
                RelativeName = StripSystemPrefix(b.BodyName ?? "", sysPrefix),
                IsStar = IsStarBody(b)
            });
        }

        var byBodyId = new Dictionary<int, TreeEntry>();
        var byRelName = new Dictionary<string, TreeEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            if (e.Body.BodyId.HasValue && !byBodyId.ContainsKey(e.Body.BodyId.Value))
                byBodyId[e.Body.BodyId.Value] = e;
            if (!string.IsNullOrEmpty(e.RelativeName) && !byRelName.ContainsKey(e.RelativeName))
                byRelName[e.RelativeName] = e;
        }

        // Step 1: Identify Root Stars (left vertical column).
        // Numbered orbiting stars/brown dwarfs (e.g., "Exphiay 7" or "69 Upsilon Tauri ABC 1") are NOT root stars;
        // they sit on their host star's / barycentre's main horizontal axis just like in Elite Dangerous!
        var rootStars = new List<TreeEntry>();
        foreach (var e in entries)
        {
            if (!e.IsStar)
                continue;

            bool isPureCompanionLetterStar =
                !string.IsNullOrEmpty(e.RelativeName) &&
                PureStarLettersRegex().IsMatch(e.RelativeName) &&
                !e.Body.ParentPlanetBodyId.HasValue;

            bool hasParentStarOrPlanet =
                !isPureCompanionLetterStar &&
                (e.Body.ParentPlanetBodyId.HasValue ||
                 (e.Body.HostStarBodyId.HasValue && e.Body.HostStarBodyId != e.Body.BodyId));

            bool looksLikeNumberedOrbitingStar =
                !string.IsNullOrEmpty(e.RelativeName) &&
                OrbitingStarNameRegex().IsMatch(e.RelativeName);

            if (!hasParentStarOrPlanet && !looksLikeNumberedOrbitingStar)
            {
                e.IsRootStar = true;
                rootStars.Add(e);
            }
        }

        // Fallback: if no root star matched (e.g. only planets scanned), use first star or create a virtual band
        if (rootStars.Count == 0 && entries.Any(static e => e.IsStar))
        {
            var firstStar = entries.First(static e => e.IsStar);
            firstStar.IsRootStar = true;
            rootStars.Add(firstStar);
        }

        var bands = new List<LeftSpineBand>();
        var rootStarBandByKey = new Dictionary<string, LeftSpineBand>(StringComparer.OrdinalIgnoreCase);
        var rootStarBandById = new Dictionary<int, LeftSpineBand>();

        if (rootStars.Count == 0)
        {
            bands.Add(new LeftSpineBand { Key = "A" });
        }
        else
        {
            for (int i = 0; i < rootStars.Count; i++)
            {
                var rs = rootStars[i];
                string key = ExtractStarKey(rs.RelativeName);
                if (string.IsNullOrEmpty(key))
                    key = ((char)('A' + Math.Min(i, 25))).ToString();

                var band = new LeftSpineBand
                {
                    Key = key,
                    RootStar = rs,
                    IsBarycentre = false,
                    BarycentreId = GetFirstNullBarycentreId(rs.Body)
                };
                bands.Add(band);
                if (!rootStarBandByKey.ContainsKey(key))
                    rootStarBandByKey[key] = band;
                if (rs.Body.BodyId.HasValue)
                    rootStarBandById[rs.Body.BodyId.Value] = band;
            }
        }

        // Map shared Null Barycentre IDs across multiple root stars (e.g., Null:1 shared by Star A and Star B -> "AB",
        // Null:0 shared by A, B, C -> "ABC")
        var nullIdToStarKeys = new Dictionary<int, List<string>>();
        foreach (var b in bands)
        {
            if (b.RootStar is null)
                continue;
            foreach (int nullId in GetNullBarycentreIds(b.RootStar.Body))
            {
                if (!nullIdToStarKeys.TryGetValue(nullId, out var keys))
                {
                    keys = new List<string>();
                    nullIdToStarKeys[nullId] = keys;
                }
                if (!keys.Contains(b.Key, StringComparer.OrdinalIgnoreCase))
                    keys.Add(b.Key);
            }
        }

        var barycentreBandByKey = new Dictionary<string, LeftSpineBand>(StringComparer.OrdinalIgnoreCase);

        LeftSpineBand GetOrCreateBarycentreBand(string baryKey, int? baryId)
        {
            if (barycentreBandByKey.TryGetValue(baryKey, out var existingBand))
            {
                existingBand.BarycentreId ??= baryId;
                return existingBand;
            }

            var newBand = new LeftSpineBand
            {
                Key = baryKey,
                IsBarycentre = true,
                BarycentreId = baryId
            };
            barycentreBandByKey[baryKey] = newBand;

            // Placement rule matching Elite Dangerous (e.g., Carener and 69 Upsilon Tauri):
            // Map root star letters to their current band index once to avoid repeated linear scans.
            var starIndexByLetter = new Dictionary<char, int>(bands.Count);
            for (int bi = 0; bi < bands.Count; bi++)
            {
                var band = bands[bi];
                if (!band.IsBarycentre && band.Key.Length == 1)
                    starIndexByLetter.TryAdd(char.ToUpperInvariant(band.Key[0]), bi);
            }

            int anchorIdx = -1;
            for (int k = 0; k < baryKey.Length - 1; k++)
            {
                if (starIndexByLetter.TryGetValue(char.ToUpperInvariant(baryKey[k]), out int idx1) &&
                    starIndexByLetter.TryGetValue(char.ToUpperInvariant(baryKey[k + 1]), out int idx2) &&
                    idx2 > idx1)
                {
                    var b1 = bands[idx1];
                    var b2 = bands[idx2];
                    if (b1.BarycentreId.HasValue && b1.BarycentreId == b2.BarycentreId)
                        anchorIdx = idx2;
                }
            }

            if (anchorIdx < 0)
            {
                for (int k = baryKey.Length - 1; k >= 0; k--)
                {
                    if (starIndexByLetter.TryGetValue(char.ToUpperInvariant(baryKey[k]), out int idx) && idx > anchorIdx)
                        anchorIdx = idx;
                }
            }

            if (anchorIdx >= 0)
            {
                int pos = anchorIdx + 1;
                while (pos < bands.Count && bands[pos].IsBarycentre)
                    pos++;
                bands.Insert(pos, newBand);
            }
            else
            {
                bands.Add(newBand);
            }

            return newBand;
        }

        var byNonRootBarycentreId = new Dictionary<int, List<TreeEntry>>();
        foreach (var e in entries)
        {
            if (!e.IsRootStar && e.Body.BarycentreId.HasValue && !string.IsNullOrEmpty(e.RelativeName))
            {
                int bid = e.Body.BarycentreId.Value;
                if (!byNonRootBarycentreId.TryGetValue(bid, out var list))
                {
                    list = new List<TreeEntry>();
                    byNonRootBarycentreId[bid] = list;
                }
                list.Add(e);
            }
        }

        // Step 2: Attach every non-root body to either a direct parent body (moon/sub-moon)
        // or a LeftSpineBand (Root Star band or circumbinary × Barycentre band).
        var parentOf = new Dictionary<TreeEntry, TreeEntry>(ReferenceEqualityComparer.Instance);
        foreach (var e in entries)
        {
            if (e.IsRootStar)
                continue;

            TreeEntry? directParent = ResolveDirectNonRootParent(e, byNonRootBarycentreId, byBodyId, byRelName);
            if (directParent is not null && !directParent.IsRootStar && !ReferenceEquals(directParent, e))
            {
                bool createsCycle = false;
                var cursor = directParent;
                while (cursor is not null)
                {
                    if (ReferenceEquals(cursor, e))
                    {
                        createsCycle = true;
                        break;
                    }
                    parentOf.TryGetValue(cursor, out cursor);
                }

                if (!createsCycle)
                {
                    parentOf[e] = directParent;
                    directParent.Children.Add(e);
                    continue;
                }
            }

            // Top-level horizontal body: check if it orbits a multi-star barycentre (e.g. "69 Upsilon Tauri ABC 1")
            LeftSpineBand targetBand = ResolveTargetLeftSpineBand(
                e,
                bands,
                rootStarBandById,
                rootStarBandByKey,
                nullIdToStarKeys,
                GetOrCreateBarycentreBand);

            targetBand.Horizontals.Add(e);
        }

        // Step 3: Lay out each left-column band (Root Stars and circumbinary × Barycentres)
        double currentBandY = 54;
        double maxX = 420;
        double maxY = 150;

        for (int bIdx = 0; bIdx < bands.Count; bIdx++)
        {
            var band = bands[bIdx];
            band.CenterY = currentBandY;
            int leftNodeIdx = -1;

            if (band.IsBarycentre)
            {
                leftNodeIdx = nodes.Count;
                band.LeftNodeIndex = leftNodeIdx;
                band.AnchorLeftX = StarColumnX - 7;
                var syntheticBaryBody = new ExplorationBodyItem
                {
                    Id = $"bary:{band.Key}",
                    SystemName = sysPrefix,
                    BodyName = $"{sysPrefix} {band.Key} Barycentre".Trim(),
                    PlanetClass = "Barycentre",
                    DataSource = "Local"
                };
                nodes.Add(new SystemMapNode(
                    Body: syntheticBaryBody,
                    X: StarColumnX,
                    Y: currentBandY,
                    RadiusPx: 7,
                    FillHex: "#0F172A",
                    StrokeHex: "#E2E8F0",
                    AtmosphereHaloHex: null,
                    IsEarthLike: false,
                    IsStar: false,
                    IsRootStar: false,
                    HasRings: false,
                    HasBioHalo: false,
                    IsHighGravity: false,
                    IsLandable: false,
                    IsSpanshOnly: false,
                    ShortLabel: band.Key,
                    ParentIndex: -1,
                    StarBandIndex: bIdx,
                    IndentLevel: 0,
                    IsBarycentre: true,
                    IsAsteroidBelt: false));
            }
            else if (band.RootStar is not null)
            {
                var rs = band.RootStar;
                leftNodeIdx = nodes.Count;
                band.LeftNodeIndex = leftNodeIdx;
                var starNode = CreateNode(rs.Body, StarColumnX, currentBandY, isStar: true, isRootStar: true, isMoon: false,
                    sysPrefix, parentIdx: -1, starBandIdx: bIdx, indentLevel: 0);
                band.AnchorLeftX = StarColumnX - starNode.RadiusPx - 3;
                nodes.Add(starNode);
            }

            double colX = FirstPlanetX;
            double bandMaxBottom = currentBandY + (band.RootStar is not null
                ? Math.Max(38.0, (StarColumnX - band.AnchorLeftX - 3.0) + 22.0)
                : 38.0);
            bool hasBeltOrHorizontals = false;

            // Step 3a: If this root star has one or more Stellar Asteroid Belts (in body.Rings with "Belt"),
            // render an Asteroid Belt node immediately to the right of the star before its first planet!
            if (band.RootStar is not null)
            {
                var beltRing = GetFirstAsteroidBeltRing(band.RootStar.Body);
                if (beltRing is not null)
                {
                    hasBeltOrHorizontals = true;
                    string beltName = !string.IsNullOrWhiteSpace(beltRing.Name)
                        ? beltRing.Name
                        : $"{band.RootStar.Body.BodyName} Belt".Trim();
                    string shortBeltLabel = StripSystemPrefix(beltName, sysPrefix);
                    if (string.IsNullOrWhiteSpace(shortBeltLabel))
                        shortBeltLabel = "Belt";
                    shortBeltLabel = TruncateLabelSafe(shortBeltLabel, 10);

                    var syntheticBeltBody = new ExplorationBodyItem
                    {
                        Id = $"belt:{band.RootStar.Body.Id}:{beltName}",
                        SystemName = sysPrefix,
                        BodyName = beltName,
                        PlanetClass = string.IsNullOrWhiteSpace(beltRing.RingClass) ? "Asteroid Belt" : beltRing.RingClass,
                        DataSource = band.RootStar.Body.DataSource
                    };

                    nodes.Add(new SystemMapNode(
                        Body: syntheticBeltBody,
                        X: colX,
                        Y: currentBandY,
                        RadiusPx: 11,
                        FillHex: "#94A3B8",
                        StrokeHex: "#CBD5E1",
                        AtmosphereHaloHex: null,
                        IsEarthLike: false,
                        IsStar: false,
                        IsRootStar: false,
                        HasRings: false,
                        HasBioHalo: false,
                        IsHighGravity: false,
                        IsLandable: false,
                        IsSpanshOnly: band.RootStar.Body.IsExternalOnly,
                        ShortLabel: shortBeltLabel,
                        ParentIndex: leftNodeIdx,
                        StarBandIndex: bIdx,
                        IndentLevel: 0,
                        IsBarycentre: false,
                        IsAsteroidBelt: true));

                    colX += PlanetStepX;
                }
            }

            var horiz = band.Horizontals;
            if (horiz.Count > 0)
                hasBeltOrHorizontals = true;

            // Precompute how many horizontal bodies in this band share each direct Null BarycentreId.
            // A top binary bracket (┌───┐) is drawn ONLY when two adjacent bodies share an EXCLUSIVE
            // local binary Null barycentre (count == 2 and NOT the band's own stellar barycentre!).
            var horizNullCounts = horiz.Count >= 2 ? new Dictionary<int, int>() : null;
            if (horizNullCounts is not null)
            {
                foreach (var h in horiz)
                {
                    if (h.Body.BarycentreId.HasValue)
                    {
                        int bid = h.Body.BarycentreId.Value;
                        horizNullCounts[bid] = horizNullCounts.GetValueOrDefault(bid) + 1;
                    }
                }
            }

            bool IsExclusiveHorizontalBinaryPair(int idxA, int idxB)
            {
                if (idxA < 0 || idxB >= horiz.Count)
                    return false;
                var a = horiz[idxA].Body;
                var b = horiz[idxB].Body;
                if (!a.BarycentreId.HasValue || a.BarycentreId != b.BarycentreId)
                    return false;
                int sharedNull = a.BarycentreId.Value;
                if (band.BarycentreId.HasValue && sharedNull == band.BarycentreId.Value)
                    return false;
                if (nullIdToStarKeys.ContainsKey(sharedNull))
                    return false;
                return horizNullCounts is not null && horizNullCounts.GetValueOrDefault(sharedNull) == 2;
            }

            int prevPlanetNodeIdx = -1;
            for (int hIdx = 0; hIdx < horiz.Count; hIdx++)
            {
                var p = horiz[hIdx];
                bool isBinaryPartnerOfPrev = hIdx > 0 && IsExclusiveHorizontalBinaryPair(hIdx - 1, hIdx);

                int planetNodeIdx = nodes.Count;
                var curNode = CreateNode(p.Body, colX, currentBandY, isStar: p.IsStar, isRootStar: false, isMoon: false,
                    sysPrefix, parentIdx: leftNodeIdx, starBandIdx: bIdx, indentLevel: 0);
                nodes.Add(curNode);

                if (isBinaryPartnerOfPrev && prevPlanetNodeIdx >= 0)
                {
                    var prevNode = nodes[prevPlanetNodeIdx];
                    double curR = curNode.RadiusPx;
                    double topY = Math.Max(4.0, currentBandY - Math.Max(prevNode.RadiusPx, curR) - 13.0);
                    brackets.Add(new SystemMapBinaryBracket(
                        X1: prevNode.X,
                        X2: colX,
                        TopY: topY,
                        AnchorY1: prevNode.Y - prevNode.RadiusPx - 2,
                        AnchorY2: currentBandY - curR - 2));
                }
                prevPlanetNodeIdx = planetNodeIdx;

                // Lay out moons (indent 1) vertically and sub-moons (indent 2+) branched to the right underneath this body
                double subY = currentBandY;
                double maxSubRightX = colX;
                LayoutChildrenRecursive(p, planetNodeIdx, colX, ref subY, ref maxSubRightX, bIdx, indentLevel: 1, sysPrefix, nodes, moonBrackets);

                if (subY + 42 > bandMaxBottom)
                    bandMaxBottom = subY + 42;

                double rightmostX = Math.Max(colX, maxSubRightX);
                if (rightmostX + 70 > maxX)
                    maxX = rightmostX + 70;

                // Advance X: binary pairs sit slightly closer unless either member is ringed/large or has wide sub-columns.
                bool nextIsBinaryPartner = hIdx + 1 < horiz.Count && IsExclusiveHorizontalBinaryPair(hIdx, hIdx + 1);
                bool compactBinaryAllowed = false;
                if (nextIsBinaryPartner && maxSubRightX <= colX && !curNode.HasRings && curNode.RadiusPx <= 12.0)
                {
                    var nextEntry = horiz[hIdx + 1];
                    compactBinaryAllowed = !HasRealRings(nextEntry.Body) &&
                                           ResolveBodyRadiusPx(nextEntry.Body, nextEntry.IsStar, isRootStar: false, isMoon: false) <= 12.0;
                }

                double step = compactBinaryAllowed ? BinaryPairStepX : PlanetStepX;
                colX = rightmostX + step;
            }

            if (bandMaxBottom > maxY)
                maxY = bandMaxBottom;

            double minH = hasBeltOrHorizontals ? MinBandHeight : CompactStarOnlyBandHeight;
            double bandHeight = Math.Max(minH, (bandMaxBottom - currentBandY) + 42);
            currentBandY += bandHeight;
        }

        // Step 4: Build the left-hand orthogonal barycentre tree bus (connecting root stars & circumbinary barycentres)
        BuildLeftBarycentreSpineLines(bands, spineLines);

        return new SystemMapLayoutResult(nodes, brackets, Math.Max(420, maxX), Math.Max(150, maxY), spineLines, moonBrackets);
    }

    private static void BuildLeftBarycentreSpineLines(
        List<LeftSpineBand> bands,
        List<SystemMapSpineLine> spineLines)
    {
        var activeBands = bands.Where(static b => b.LeftNodeIndex >= 0).ToList();
        if (activeBands.Count < 2)
            return;

        const double innerBusX = 18.0;
        const double outerBusX = 6.0;

        var starBands = activeBands.Where(static b => !b.IsBarycentre).ToList();
        var innerPairBands = new List<(LeftSpineBand A, LeftSpineBand B, LeftSpineBand? Bary)>();
        var pairedStars = new HashSet<LeftSpineBand>();

        // 1. Identify any adjacent root star binary pairs (e.g., (A+B), (B+C), (C+D)) sharing a Null barycentre
        for (int i = 0; i < starBands.Count - 1; i++)
        {
            var sA = starBands[i];
            var sB = starBands[i + 1];
            if (pairedStars.Contains(sA) || !sA.BarycentreId.HasValue || sA.BarycentreId != sB.BarycentreId)
                continue;

            pairedStars.Add(sA);
            pairedStars.Add(sB);

            var matchingBary = activeBands.FirstOrDefault(b =>
                b.IsBarycentre &&
                b.Key.Length == 2 &&
                b.Key.Contains(sA.Key, StringComparison.OrdinalIgnoreCase) &&
                b.Key.Contains(sB.Key, StringComparison.OrdinalIgnoreCase));

            spineLines.Add(new SystemMapSpineLine(innerBusX, sA.CenterY, sA.AnchorLeftX, sA.CenterY));
            spineLines.Add(new SystemMapSpineLine(innerBusX, sB.CenterY, sB.AnchorLeftX, sB.CenterY));
            double innerBotY = sB.CenterY;
            if (matchingBary is not null)
            {
                innerBotY = Math.Max(sB.CenterY, matchingBary.CenterY);
                double innerTopY = Math.Min(sA.CenterY, matchingBary.CenterY);
                spineLines.Add(new SystemMapSpineLine(innerBusX, innerTopY, innerBusX, innerBotY));
                spineLines.Add(new SystemMapSpineLine(innerBusX, matchingBary.CenterY, matchingBary.AnchorLeftX, matchingBary.CenterY));
            }
            else
            {
                spineLines.Add(new SystemMapSpineLine(innerBusX, sA.CenterY, innerBusX, innerBotY));
            }

            innerPairBands.Add((sA, sB, matchingBary));
        }

        // 2. Wire inner-pair midpoints and remaining stars / outer circumbinary bands to the spine bus
        var outerUnits = new List<(double TapX, double TapY)>();
        foreach (var pair in innerPairBands)
        {
            double innerMidY = (pair.A.CenterY + pair.B.CenterY) / 2.0;
            outerUnits.Add((innerBusX, innerMidY));
        }

        foreach (var b in activeBands)
        {
            if (pairedStars.Contains(b) || innerPairBands.Any(p => ReferenceEquals(p.Bary, b)))
                continue;

            outerUnits.Add((b.AnchorLeftX, b.CenterY));
        }

        if (outerUnits.Count >= 2)
        {
            double busX = innerPairBands.Count > 0 ? outerBusX : innerBusX;
            double minY = double.MaxValue;
            double maxY = double.MinValue;
            foreach (var u in outerUnits)
            {
                if (u.TapY < minY) minY = u.TapY;
                if (u.TapY > maxY) maxY = u.TapY;
            }
            spineLines.Add(new SystemMapSpineLine(busX, minY, busX, maxY));
            foreach (var u in outerUnits)
                spineLines.Add(new SystemMapSpineLine(busX, u.TapY, u.TapX, u.TapY));
        }
    }

    private static LeftSpineBand ResolveTargetLeftSpineBand(
        TreeEntry entry,
        List<LeftSpineBand> bands,
        Dictionary<int, LeftSpineBand> rootStarBandById,
        Dictionary<string, LeftSpineBand> rootStarBandByKey,
        Dictionary<int, List<string>> nullIdToStarKeys,
        Func<string, int?, LeftSpineBand> getOrCreateBarycentreBand)
    {
        string starKey = ExtractStarKey(entry.RelativeName);

        // 1. Circumbinary / multi-star prefix in body name (e.g., "69 Upsilon Tauri ABC 1" -> starKey = "ABC")
        if (starKey.Length > 1 && !rootStarBandByKey.ContainsKey(starKey))
        {
            int? sharedBaryId = null;
            foreach (var kv in nullIdToStarKeys)
            {
                if (string.Equals(string.Concat(kv.Value), starKey, StringComparison.OrdinalIgnoreCase))
                {
                    sharedBaryId = kv.Key;
                    break;
                }
            }
            return getOrCreateBarycentreBand(starKey, sharedBaryId ?? GetOutermostNullBarycentreId(entry.Body));
        }

        static int? GetOutermostNullBarycentreId(ExplorationBodyItem body)
        {
            int? lastNull = null;
            if (body.Parents is not { Count: > 0 })
                return null;
            foreach (var p in body.Parents)
            {
                if (p is not null && string.Equals(p.Type, "Null", StringComparison.OrdinalIgnoreCase))
                    lastNull = p.BodyId;
            }
            return lastNull;
        }

        // 2. Circumbinary body identified via Journal Parents: no HostStarBodyId, and either its direct
        //    Null BarycentreId or an ancestor Null in Parents is shared by 2+ root stars!
        if (!entry.Body.HostStarBodyId.HasValue)
        {
            foreach (int nullId in GetNullBarycentreIds(entry.Body))
            {
                if (nullIdToStarKeys.TryGetValue(nullId, out var sharedStarKeys) && sharedStarKeys.Count >= 2)
                {
                    string combinedKey = string.Concat(sharedStarKeys);
                    return getOrCreateBarycentreBand(combinedKey, nullId);
                }
            }
        }

        // 3. Direct HostStarBodyId match
        if (entry.Body.HostStarBodyId.HasValue &&
            rootStarBandById.TryGetValue(entry.Body.HostStarBodyId.Value, out var byIdBand))
            return byIdBand;

        // 4. Single-star key match ("A", "B", "C", "D")
        if (!string.IsNullOrEmpty(starKey) &&
            rootStarBandByKey.TryGetValue(starKey, out var exactBand))
            return exactBand;

        return bands[0];
    }

    private static void LayoutChildrenRecursive(
        TreeEntry parent,
        int parentNodeIdx,
        double baseColX,
        ref double currentY,
        ref double maxRightX,
        int starBandIdx,
        int indentLevel,
        string sysPrefix,
        List<SystemMapNode> nodes,
        List<SystemMapMoonBracket> moonBrackets)
    {
        // Sort direct children strictly by Stellar Forge BodyId then RelativeName (strict total order)
        // so sibling moons and binary moon pairs stay adjacent in orbital order regardless of Spansh/local mixing.
        if (parent.Children.Count > 1)
        {
            parent.Children.Sort(static (a, b) =>
            {
                int idA = a.Body.BodyId ?? int.MaxValue;
                int idB = b.Body.BodyId ?? int.MaxValue;
                int idCmp = idA.CompareTo(idB);
                return idCmp != 0 ? idCmp : string.Compare(a.RelativeName, b.RelativeName, StringComparison.OrdinalIgnoreCase);
            });
        }

        // Count shared Null BarycentreIds among direct sibling moons of this parent
        // so binary moon pairs (e.g., 69 Upsilon Tauri ABC 3 c & 3 d, or ABC 5 a & 5 b, ABC 5 f & 5 g)
        // stay aligned at the same X and get a left-side vertical bracket!
        var siblingNullCounts = parent.Children.Count >= 2 ? new Dictionary<int, int>() : null;
        if (siblingNullCounts is not null)
        {
            foreach (var c in parent.Children)
            {
                if (string.Equals(c.Body.DirectParentType, "Null", StringComparison.OrdinalIgnoreCase) &&
                    c.Body.BarycentreId.HasValue)
                {
                    int bid = c.Body.BarycentreId.Value;
                    siblingNullCounts[bid] = siblingNullCounts.GetValueOrDefault(bid) + 1;
                }
            }
        }

        int prevChildNodeIdx = -1;
        for (int cIdx = 0; cIdx < parent.Children.Count; cIdx++)
        {
            var child = parent.Children[cIdx];

            // Primary moons (indentLevel == 1, including binary moon pairs sharing a Null barycentre)
            // step downward by MoonStepY and align vertically at baseColX.
            // Sub-moons (indentLevel >= 2, whose direct parent is another moon, like ABC 5 i a -> ABC 5 i)
            // branch HORIZONTALLY to the RIGHT of their parent moon (same Y for the first sub-moon, X + SubMoonStepX),
            // matching Elite Dangerous's System Map!
            if (indentLevel <= 1 || cIdx > 0)
            {
                currentY += MoonStepY;
            }

            double childX = indentLevel <= 1
                ? baseColX
                : baseColX + (indentLevel - 1) * SubMoonStepX;
            if (childX > maxRightX)
                maxRightX = childX;

            int childNodeIdx = nodes.Count;
            var childNode = CreateNode(child.Body, childX, currentY, isStar: child.IsStar, isRootStar: false, isMoon: true,
                sysPrefix, parentIdx: parentNodeIdx, starBandIdx: starBandIdx, indentLevel: indentLevel);
            nodes.Add(childNode);

            // Check if this moon forms an exclusive binary moon pair with the previous sibling moon
            if (indentLevel == 1 &&
                cIdx > 0 &&
                prevChildNodeIdx >= 0 &&
                string.Equals(child.Body.DirectParentType, "Null", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(parent.Children[cIdx - 1].Body.DirectParentType, "Null", StringComparison.OrdinalIgnoreCase) &&
                child.Body.BarycentreId.HasValue &&
                parent.Children[cIdx - 1].Body.BarycentreId == child.Body.BarycentreId &&
                siblingNullCounts is not null && siblingNullCounts.GetValueOrDefault(child.Body.BarycentreId.Value) == 2)
            {
                var prevMoonNode = nodes[prevChildNodeIdx];
                double leftBracketX = Math.Min(prevMoonNode.X, childX) - Math.Max(prevMoonNode.RadiusPx, childNode.RadiusPx) - 7;
                moonBrackets.Add(new SystemMapMoonBracket(
                    LeftX: leftBracketX,
                    AnchorX1: prevMoonNode.X - prevMoonNode.RadiusPx - 2,
                    Y1: prevMoonNode.Y,
                    AnchorX2: childX - childNode.RadiusPx - 2,
                    Y2: currentY));
            }
            prevChildNodeIdx = childNodeIdx;

            if (child.Children.Count > 0)
            {
                LayoutChildrenRecursive(child, childNodeIdx, baseColX, ref currentY, ref maxRightX,
                    starBandIdx, indentLevel + 1, sysPrefix, nodes, moonBrackets);
            }
        }
    }

    private static TreeEntry? ResolveDirectNonRootParent(
        TreeEntry entry,
        Dictionary<int, List<TreeEntry>> byNonRootBarycentreId,
        Dictionary<int, TreeEntry> byBodyId,
        Dictionary<string, TreeEntry> byRelName)
    {
        var b = entry.Body;

        // 0. Check hierarchical relative name first for moons and sub-moons (e.g., "AB 1 a a" -> "AB 1 a",
        //    "ABC 5 i a" -> "ABC 5 i"):
        //    In Stellar Forge, when a moon and its sub-moon orbit a local barycentre outside the moon's radius,
        //    or when a moon orbits a brown dwarf ("Star" in Parents) whose moons have sub-moons,
        //    checking the parent token first guarantees the sub-moon attaches to its parent moon
        //    (IndentLevel 2+) instead of flattening onto the host planet/brown dwarf (IndentLevel 1)!
        TreeEntry? namedMoonParent = TryResolveMoonParentByRelativeName(entry.RelativeName, byRelName);
        if (namedMoonParent is not null)
            return namedMoonParent;

        // 1. Authoritative Journal Parents array:
        if (!string.IsNullOrEmpty(b.DirectParentType))
        {
            if ((b.DirectParentType.Equals("Planet", StringComparison.OrdinalIgnoreCase) ||
                 b.DirectParentType.Equals("Star", StringComparison.OrdinalIgnoreCase)) &&
                b.DirectParentBodyId.HasValue &&
                byBodyId.TryGetValue(b.DirectParentBodyId.Value, out var direct))
            {
                return direct.IsRootStar ? null : direct;
            }

            if (b.DirectParentType.Equals("Null", StringComparison.OrdinalIgnoreCase))
            {
                // If another non-root body shares the exact same Null BarycentreId and has a shorter hierarchical
                // name prefix, attach the deeper sub-moon to the primary moon.
                if (b.BarycentreId.HasValue &&
                    byNonRootBarycentreId.TryGetValue(b.BarycentreId.Value, out var sameBaryPeers))
                {
                    foreach (var other in sameBaryPeers)
                    {
                        if (!ReferenceEquals(other, entry) &&
                            entry.RelativeName.Length > other.RelativeName.Length &&
                            entry.RelativeName.StartsWith(other.RelativeName, StringComparison.OrdinalIgnoreCase) &&
                            entry.RelativeName[other.RelativeName.Length] == ' ')
                        {
                            return other;
                        }
                    }
                }

                // Otherwise, walk the full Parents array after the leading Null entry(ies) to find the first
                // non-root Planet or orbiting non-root Star (e.g. a brown dwarf like "69 Upsilon Tauri ABC 3" or "ABC 5"
                // whose binary moons have Parents: [{"Null": X}, {"Star": 31}, {"Null": 0}]!).
                if (b.Parents is { Count: > 1 })
                {
                    for (int i = 1; i < b.Parents.Count; i++)
                    {
                        var pRef = b.Parents[i];
                        if (pRef is not null &&
                            (string.Equals(pRef.Type, "Planet", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(pRef.Type, "Star", StringComparison.OrdinalIgnoreCase)) &&
                            byBodyId.TryGetValue(pRef.BodyId, out var ancestorBody) &&
                            !ancestorBody.IsRootStar)
                        {
                            return ancestorBody;
                        }
                    }
                }

                if (b.ParentPlanetBodyId.HasValue && byBodyId.TryGetValue(b.ParentPlanetBodyId.Value, out var hostPlanet))
                    return hostPlanet;

                if (b.HostStarBodyId.HasValue &&
                    byBodyId.TryGetValue(b.HostStarBodyId.Value, out var hostOrbitingStar) &&
                    !hostOrbitingStar.IsRootStar)
                {
                    return hostOrbitingStar;
                }

                // Circumbinary planets/brown dwarfs around a stellar Null barycentre stay on the horizontal axis!
                return null;
            }
        }
        else if (b.ParentPlanetBodyId.HasValue && byBodyId.TryGetValue(b.ParentPlanetBodyId.Value, out var fallbackPlanet) &&
                 !fallbackPlanet.IsRootStar)
        {
            return fallbackPlanet;
        }

        return null;
    }

    private static TreeEntry? TryResolveMoonParentByRelativeName(
        string rel,
        Dictionary<string, TreeEntry> byRelName)
    {
        if (string.IsNullOrEmpty(rel))
            return null;

        ReadOnlySpan<char> trimmed = rel.AsSpan().TrimEnd();
        int lastSpace = trimmed.LastIndexOf(' ');
        if (lastSpace > 0 && trimmed.Length - lastSpace - 1 == 1 && char.IsLetter(trimmed[lastSpace + 1]))
        {
            string parentRel = trimmed[..lastSpace].TrimEnd().ToString();
            if (byRelName.TryGetValue(parentRel, out var namedParent) && !namedParent.IsRootStar)
                return namedParent;
        }

        return null;
    }

    private static int? GetFirstNullBarycentreId(ExplorationBodyItem body)
    {
        if (body.BarycentreId.HasValue)
            return body.BarycentreId.Value;
        var firstNull = body.Parents?.FirstOrDefault(static p => p is not null && string.Equals(p.Type, "Null", StringComparison.OrdinalIgnoreCase));
        return firstNull is not null ? firstNull.BodyId : null;
    }

    private static IEnumerable<int> GetNullBarycentreIds(ExplorationBodyItem body)
    {
        if (body.Parents is { Count: > 0 })
        {
            foreach (var p in body.Parents)
            {
                if (p is not null && string.Equals(p.Type, "Null", StringComparison.OrdinalIgnoreCase))
                    yield return p.BodyId;
            }
            yield break;
        }

        if (body.BarycentreId.HasValue)
            yield return body.BarycentreId.Value;
    }

    private static ExplorationRingItem? GetFirstAsteroidBeltRing(ExplorationBodyItem starBody)
    {
        if (starBody.Rings is null || starBody.Rings.Count == 0)
            return null;
        return starBody.Rings.FirstOrDefault(static r =>
            r is not null &&
            ((r.Name?.Contains("Belt", StringComparison.OrdinalIgnoreCase) ?? false) ||
             (r.RingClass?.Contains("Belt", StringComparison.OrdinalIgnoreCase) ?? false)));
    }

    private static SystemMapNode CreateNode(
        ExplorationBodyItem body,
        double x,
        double y,
        bool isStar,
        bool isRootStar,
        bool isMoon,
        string sysPrefix,
        int parentIdx,
        int starBandIdx,
        int indentLevel)
    {
        double radius = ResolveBodyRadiusPx(body, isStar, isRootStar, isMoon);
        double gravityG = body.SurfaceGravity is double sg && double.IsFinite(sg) ? sg / JournalEventHelpers.StandardGravityMs2 : 0;
        bool isHighG = !isStar && body.Landable == true && gravityG >= 1.5;
        bool hasBio = !isStar && body.BiologicalSignalCount > 0;
        bool isTerraformable = !isStar &&
                               !string.IsNullOrWhiteSpace(body.TerraformState) &&
                               !body.TerraformState.Equals("Not terraformable", StringComparison.OrdinalIgnoreCase);
        bool hasGeo = !isStar && body.GeologicalSignalCount > 0;
        bool hasRings = HasRealRings(body);
        bool isPristine = !isStar && hasRings && body.HasPristineRing;
        bool isFirstDisc = body.WasDiscovered == false;

        string bodyType = body.BodyType ?? "";
        bool isEarthLike = !isStar &&
                           (bodyType.Contains("Earth-like", StringComparison.OrdinalIgnoreCase) ||
                            bodyType.Contains("Earthlike", StringComparison.OrdinalIgnoreCase));
        string? atmosphereHalo = isStar ? null : ResolveAtmosphereHaloHex(body.AtmosphereType, body.Atmosphere);

        string fill = ResolveBodyFillHex(body, isStar, isTerraformable);
        string stroke = isStar
            ? ResolveStarStrokeHex(body.StarType)
            : isHighG ? "#FF2E4C"
            : hasBio ? "#00E676"
            : body.WasMapped == true ? "#38BDF8"
            : body.IsExternalOnly ? "#64748B"
            : "#94A3B8";

        string shortLabel = StripSystemPrefix(body.BodyName ?? "", sysPrefix);
        if (string.IsNullOrWhiteSpace(shortLabel))
            shortLabel = isStar ? (string.IsNullOrWhiteSpace(body.StarType) ? "★" : body.StarType) : (body.BodyName ?? "");
        shortLabel = TruncateLabelSafe(shortLabel, 10);

        int stationCount = 0;
        string? stationsSummary = null;
        if (body.Stations is { Count: > 0 })
        {
            System.Text.StringBuilder? sbSt = null;
            foreach (string st in body.Stations)
            {
                if (string.IsNullOrWhiteSpace(st))
                    continue;
                stationCount++;
                if (stationCount <= 4)
                {
                    sbSt ??= new System.Text.StringBuilder();
                    if (sbSt.Length > 0) sbSt.Append(", ");
                    sbSt.Append(st.Trim());
                }
            }
            if (sbSt is not null)
                stationsSummary = sbSt.ToString();
        }

        return new SystemMapNode(
            Body: body,
            X: x,
            Y: y,
            RadiusPx: radius,
            FillHex: fill,
            StrokeHex: stroke,
            AtmosphereHaloHex: atmosphereHalo,
            IsEarthLike: isEarthLike,
            IsStar: isStar,
            IsRootStar: isRootStar,
            HasRings: hasRings,
            HasBioHalo: hasBio,
            IsHighGravity: isHighG,
            IsLandable: !isStar && body.Landable == true,
            IsSpanshOnly: body.IsExternalOnly,
            ShortLabel: shortLabel,
            ParentIndex: parentIdx,
            StarBandIndex: starBandIdx,
            IndentLevel: indentLevel,
            IsBarycentre: false,
            IsAsteroidBelt: false,
            StationCount: stationCount,
            StationsSummary: stationsSummary,
            IsTerraformable: isTerraformable,
            HasGeoSignals: hasGeo,
            IsPristineRing: isPristine,
            IsFirstDiscoveryCandidate: isFirstDisc,
            SemiMajorAxisMeters: FiniteOrNull(body.SemiMajorAxisMeters),
            Eccentricity: FiniteOrNull(body.Eccentricity),
            OrbitalPeriodSeconds: FiniteOrNull(body.OrbitalPeriodSeconds),
            PeriapsisDeg: FiniteOrNull(body.Periapsis));
    }

    private static double? FiniteOrNull(double? value) =>
        value is double d && double.IsFinite(d) ? d : null;

    private static string TruncateLabelSafe(string text, int maxLen)
    {
        if (text.Length <= maxLen)
            return text;
        int len = maxLen;
        if (len > 0 && char.IsHighSurrogate(text[len - 1]))
            len--;
        return text[..len];
    }

    /// <summary>
    /// Returns true when the body has real planetary/brown-dwarf rings (excluding stellar asteroid belts).
    /// </summary>
    internal static bool HasRealRings(ExplorationBodyItem body)
    {
        if (body.Rings is null || body.Rings.Count == 0)
            return false;
        return body.Rings.Any(static r =>
            r is not null &&
            !(r.Name?.Contains("Belt", StringComparison.OrdinalIgnoreCase) ?? false) &&
            !(r.RingClass?.Contains("Belt", StringComparison.OrdinalIgnoreCase) ?? false));
    }

    internal static bool IsStarBody(ExplorationBodyItem body)
    {
        string bodyType = body.BodyType ?? "";
        return !string.IsNullOrWhiteSpace(body.StarType) ||
               bodyType.Contains("Star", StringComparison.OrdinalIgnoreCase) ||
               bodyType.Contains("Black Hole", StringComparison.OrdinalIgnoreCase) ||
               bodyType.Contains("White Dwarf", StringComparison.OrdinalIgnoreCase);
    }

    private static string StripSystemPrefix(string bodyName, string sysPrefix)
    {
        if (string.IsNullOrWhiteSpace(bodyName))
            return "";
        string trimmedBody = bodyName.Trim();
        string trimmedSys = (sysPrefix ?? "").Trim();
        if (trimmedSys.Length > 0)
        {
            if (string.Equals(trimmedBody, trimmedSys, StringComparison.OrdinalIgnoreCase))
                return "";
            if (trimmedBody.Length > trimmedSys.Length &&
                trimmedBody.StartsWith(trimmedSys, StringComparison.OrdinalIgnoreCase) &&
                char.IsWhiteSpace(trimmedBody[trimmedSys.Length]))
            {
                return trimmedBody[trimmedSys.Length..].Trim();
            }
        }
        return trimmedBody;
    }

    private static string ExtractStarKey(string relativeName)
    {
        if (string.IsNullOrWhiteSpace(relativeName))
            return "";
        var match = StarLetterPrefixRegex().Match(relativeName);
        return match.Success ? match.Groups[1].Value : "";
    }

    internal static double ResolveBodyRadiusPx(ExplorationBodyItem b, bool isStar, bool isRootStar, bool isMoon)
    {
        if (isStar)
        {
            string st = (b.StarType ?? "").Trim().ToUpperInvariant();
            if (!isRootStar)
                return 17.5; // Orbiting brown dwarfs / secondary stars on planet axis
            if (st is "N" || st.StartsWith("D", StringComparison.Ordinal))
                return 19;
            if (st is "H" or "SUPERMASSIVEBLACKHOLE" or "L" or "T" or "Y")
                return 22;
            if (st is "M" or "TTS" or "AEBE")
                return 25;
            if (st is "O" or "B" || st.StartsWith("W", StringComparison.Ordinal) || st.Contains("SUPERGIANT", StringComparison.Ordinal))
                return 31;
            return 28;
        }

        if (isMoon)
            return 7.5;

        if ((b.BodyType ?? "").Contains("Gas giant", StringComparison.OrdinalIgnoreCase))
            return 16;

        return 11.5;
    }

    internal static string ResolveBodyFillHex(ExplorationBodyItem b, bool isStar, bool isTerraformable)
    {
        if (isStar)
            return ResolveStarFillHex(b.StarType);

        string cls = b.BodyType ?? "";
        string atmoType = b.AtmosphereType ?? "";
        bool hasAtmosphere = !string.IsNullOrWhiteSpace(atmoType) &&
                             !atmoType.Equals("None", StringComparison.OrdinalIgnoreCase) &&
                             !atmoType.Equals("No atmosphere", StringComparison.OrdinalIgnoreCase);

        // High-value terrestrial worlds
        if (cls.Contains("Earth-like", StringComparison.OrdinalIgnoreCase) || cls.Contains("Earthlike", StringComparison.OrdinalIgnoreCase))
            return "#1E6BD6";
        if (cls.Contains("Water world", StringComparison.OrdinalIgnoreCase))
            return atmoType.Contains("CarbonDioxide", StringComparison.OrdinalIgnoreCase) ? "#4B86A8" : "#0E6BA8";
        if (cls.Contains("Ammonia world", StringComparison.OrdinalIgnoreCase))
            return "#7D6B3A";

        // Gas & Water giants (specific Sudarsky classes first)
        if (cls.Contains("Water giant", StringComparison.OrdinalIgnoreCase) ||
            cls.Contains("water-based life", StringComparison.OrdinalIgnoreCase) ||
            cls.Contains("water based life", StringComparison.OrdinalIgnoreCase))
            return "#4FA3C7";
        if (cls.Contains("ammonia-based life", StringComparison.OrdinalIgnoreCase) ||
            cls.Contains("ammonia based life", StringComparison.OrdinalIgnoreCase))
            return "#8F8C5E";
        if (cls.Contains("class V", StringComparison.OrdinalIgnoreCase))
            return "#B84A27";
        if (cls.Contains("class IV", StringComparison.OrdinalIgnoreCase))
            return "#6E352C";
        if (cls.Contains("class III", StringComparison.OrdinalIgnoreCase))
            return "#3B4D61";
        if (cls.Contains("class II", StringComparison.OrdinalIgnoreCase))
            return "#E6D8B5";
        if (cls.Contains("class I", StringComparison.OrdinalIgnoreCase))
            return "#D9C5A0";
        if (cls.Contains("Helium", StringComparison.OrdinalIgnoreCase) && cls.Contains("gas giant", StringComparison.OrdinalIgnoreCase))
            return "#A9B4C2";
        if (cls.Contains("Gas giant", StringComparison.OrdinalIgnoreCase))
            return "#C4A882";

        // Rocky, Metal & Icy bodies
        if (cls.Contains("Metal rich", StringComparison.OrdinalIgnoreCase) || cls.Contains("Metal-rich", StringComparison.OrdinalIgnoreCase))
            return "#6E655F";
        if (cls.Contains("High metal", StringComparison.OrdinalIgnoreCase))
            return hasAtmosphere ? "#8C7A6B" : "#C2B280";
        if (cls.Contains("Rocky ice", StringComparison.OrdinalIgnoreCase))
            return "#9BB0B8";
        if (cls.Contains("Rocky", StringComparison.OrdinalIgnoreCase))
            return "#8A8279";
        if (cls.Contains("Icy", StringComparison.OrdinalIgnoreCase))
            return "#CBE3EE";

        return isTerraformable ? "#C2A65A" : "#7A746C";
    }

    internal static string? ResolveAtmosphereHaloHex(string? atmosphereType, string? atmosphere)
    {
        string atm = !string.IsNullOrWhiteSpace(atmosphereType) ? atmosphereType : (atmosphere ?? "");
        if (string.IsNullOrWhiteSpace(atm) ||
            atm.Equals("None", StringComparison.OrdinalIgnoreCase) ||
            atm.Equals("No atmosphere", StringComparison.OrdinalIgnoreCase))
            return null;

        if (atm.Contains("Water", StringComparison.OrdinalIgnoreCase) ||
            atm.Contains("Oxygen", StringComparison.OrdinalIgnoreCase) ||
            atm.Contains("Nitrogen", StringComparison.OrdinalIgnoreCase) ||
            atm.Contains("Argon", StringComparison.OrdinalIgnoreCase))
            return "#7DD3FC";
        if (atm.Contains("CarbonDioxide", StringComparison.OrdinalIgnoreCase) ||
            atm.Contains("Carbon dioxide", StringComparison.OrdinalIgnoreCase))
            return "#CBD5E1";
        if (atm.Contains("Methane", StringComparison.OrdinalIgnoreCase) ||
            atm.Contains("Helium", StringComparison.OrdinalIgnoreCase))
            return "#5EEAD4";
        if (atm.Contains("Ammonia", StringComparison.OrdinalIgnoreCase) ||
            atm.Contains("Sulphur", StringComparison.OrdinalIgnoreCase) ||
            atm.Contains("Sulfur", StringComparison.OrdinalIgnoreCase) ||
            atm.Contains("Silicate", StringComparison.OrdinalIgnoreCase))
            return "#FBBF24";
        return "#94A3B8";
    }

    internal static string ResolveStarFillHex(string? starType)
    {
        string st = (starType ?? "").Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(st)) return "#F5D042";
        if (st == "O") return "#7EB8FF";
        if (st == "B" || st.StartsWith("B_", StringComparison.Ordinal)) return "#B3D4FF";
        if (st == "A" || st.StartsWith("A_", StringComparison.Ordinal)) return "#E8F0FF";
        if (st == "F" || st.StartsWith("F_", StringComparison.Ordinal)) return "#FFF6D6";
        if (st == "G" || st.StartsWith("G_", StringComparison.Ordinal)) return "#F5D042";
        if (st == "K" || st.StartsWith("K_", StringComparison.Ordinal)) return "#FF9E3D";
        if (st == "M" || st.StartsWith("M_", StringComparison.Ordinal)) return "#FF5733";
        if (st == "L") return "#A8324A";
        if (st == "T") return "#9E2A5E";
        if (st == "Y") return "#7E1D5C";
        if (st == "N") return "#66F0FF";
        if (st == "H" || st.Contains("BLACKHOLE", StringComparison.Ordinal)) return "#0B0E17";
        if (st.StartsWith("D", StringComparison.Ordinal)) return "#D8F8FF";
        if (st.StartsWith("W", StringComparison.Ordinal)) return "#A78BFA";
        if (st is "C" or "S" or "MS" or "CN" or "CJ" || st.StartsWith("C_", StringComparison.Ordinal)) return "#DC3545";
        if (st is "TTS" or "AEBE") return "#FFB74D";
        return "#F5D042";
    }

    private static string ResolveStarStrokeHex(string? starType)
    {
        string st = (starType ?? "").Trim().ToUpperInvariant();
        if (st == "H" || st.Contains("BLACKHOLE", StringComparison.Ordinal)) return "#A87CFF";
        if (st == "N" || st.StartsWith("D", StringComparison.Ordinal)) return "#66F0FF";
        if (st is "L" or "T" or "Y") return "#D9468F";
        return "#FFF3C4";
    }
}
