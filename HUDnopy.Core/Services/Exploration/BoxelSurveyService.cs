// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Exploration/BoxelSurveyService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Procedural Elite Dangerous boxel decoder (mass codes a-h, cube size,
//              expected stellar profile), local Journal history check, and opt-in Spansh probe.
// -----------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Parsed procedural boxel descriptor for a procedural Elite Dangerous star system name.
/// </summary>
public sealed record BoxelInfo(
    string SectorName,
    string BoxelPrefix,
    char MassCode,
    int CubeSizeLy,
    int BoxelId,
    int CurrentIndex,
    string ExpectedProfileKey,
    string OriginalSystemName);

/// <summary>
/// Candidate system inside the current procedural boxel ordered from the current survey index.
/// </summary>
public sealed record BoxelCandidateItem(
    string SystemName,
    int Index,
    bool IsCurrent,
    bool VisitedLocally,
    bool? KnownExternally)
{
    public string StatusBadge => IsCurrent ? "★" : VisitedLocally ? "✓" : KnownExternally == true ? "Spansh" : "○";
}

/// <summary>
/// Decodes procedural system names into boxel coordinates/mass-code metadata and helps explorers
/// step systematically through unvisited boxel indices using local Journals (and opt-in Spansh).
/// </summary>
public static partial class BoxelSurveyService
{
    [GeneratedRegex(@"^(?<sector>.+?)\s+(?<c1>[A-Za-z]{2}-[A-Za-z])\s+(?<mass>[a-hA-H])(?<boxel>\d+)?-(?<num>\d+)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ProceduralSystemRegex();

    private static readonly SearchValues<string> JumpMarkers =
        SearchValues.Create(["\"FSDJump\"", "\"Location\"", "\"CarrierJump\""], StringComparison.Ordinal);

    /// <summary>
    /// Parses a procedural Stellar Forge system name such as <c>Dryau Ausms KG-Y e3390</c> or
    /// <c>Prua Phoe AA-A h12</c> / <c>Blaa Hypue AB-C d1-42</c>.
    /// </summary>
    public static bool TryParseProceduralSystem(string? systemName, out BoxelInfo? info)
    {
        info = null;
        string clean = (systemName ?? "").Trim();
        if (string.IsNullOrEmpty(clean))
            return false;

        var m = ProceduralSystemRegex().Match(clean);
        if (m.Success)
        {
            string sector = m.Groups["sector"].Value.Trim();
            string code3 = m.Groups["c1"].Value.ToUpperInvariant();
            char mass = char.ToLowerInvariant(m.Groups["mass"].Value[0]);
            int boxelId = 0;
            if (m.Groups["boxel"].Success &&
                !int.TryParse(m.Groups["boxel"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out boxelId))
            {
                return false;
            }
            if (!int.TryParse(m.Groups["num"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int idx))
                return false;
            string boxelPrefix = m.Groups["boxel"].Success
                ? $"{sector} {code3} {mass}{m.Groups["boxel"].Value}-"
                : $"{sector} {code3} {mass}0-";

            info = new BoxelInfo(
                SectorName: sector,
                BoxelPrefix: boxelPrefix,
                MassCode: mass,
                CubeSizeLy: GetCubeSizeLy(mass),
                BoxelId: boxelId,
                CurrentIndex: idx,
                ExpectedProfileKey: GetExpectedProfileKey(mass),
                OriginalSystemName: clean);
            return true;
        }

        // Also handle top-index systems written without '-0', e.g. "<Sector> XX-X e123"
        int lastSpace = clean.LastIndexOf(' ');
        if (lastSpace > 4)
        {
            string head = clean[..lastSpace].Trim();
            string tail = clean[(lastSpace + 1)..].Trim();
            if (tail.Length >= 2 &&
                char.ToLowerInvariant(tail[0]) is >= 'a' and <= 'h' &&
                int.TryParse(tail[1..], NumberStyles.None, CultureInfo.InvariantCulture, out int soloNum))
            {
                int secSplit = head.LastIndexOf(' ');
                if (secSplit > 0)
                {
                    string sector = head[..secSplit].Trim();
                    string code3 = head[(secSplit + 1)..].Trim();
                    if (code3.Length == 4 &&
                        char.IsAsciiLetter(code3[0]) &&
                        char.IsAsciiLetter(code3[1]) &&
                        code3[2] == '-' &&
                        char.IsAsciiLetter(code3[3]))
                    {
                        char mass = char.ToLowerInvariant(tail[0]);
                        string prefix = $"{sector} {code3.ToUpperInvariant()} {mass}";
                        info = new BoxelInfo(
                            SectorName: sector,
                            BoxelPrefix: prefix,
                            MassCode: mass,
                            CubeSizeLy: GetCubeSizeLy(mass),
                            BoxelId: 0,
                            CurrentIndex: soloNum,
                            ExpectedProfileKey: GetExpectedProfileKey(mass),
                            OriginalSystemName: clean);
                        return true;
                    }
                }
            }
        }

        return false;
    }

    public static int GetCubeSizeLy(char massCode) => massCode switch
    {
        'a' => 10,
        'b' => 20,
        'c' => 40,
        'd' => 80,
        'e' => 160,
        'f' => 320,
        'g' => 640,
        'h' => 1280,
        _ => 10
    };

    private static string GetExpectedProfileKey(char massCode) => massCode switch
    {
        'a' or 'b' => "boxelProfileLowMass",
        'c' or 'd' => "boxelProfileBioElw",
        'e' or 'f' => "boxelProfileHighMass",
        'g' or 'h' => "boxelProfileGiantRare",
        _ => "boxelProfileLowMass"
    };

    /// <summary>
    /// Scans recent local Journal files (zero allocations for unrelated lines) and live state
    /// to collect systems already visited within <paramref name="boxelPrefix"/>.
    /// </summary>
    public static HashSet<string> CollectVisitedSystemsInBoxel(
        string? journalFolder,
        string boxelPrefix,
        ShipState? state = null,
        int maxFiles = 60)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(boxelPrefix))
            return visited;

        static bool MatchesBoxelPrefix(string? candidate, string prefix)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;
            // For hyphenless prefixes (e.g. "Dryau Ausms KG-Y e"), accept only exact trailing digits (not sub-boxels like "e1-0").
            if (!prefix.EndsWith('-'))
            {
                ReadOnlySpan<char> suffix = candidate.AsSpan(prefix.Length).TrimEnd();
                if (suffix.IsEmpty)
                    return false;
                for (int i = 0; i < suffix.Length; i++)
                {
                    if (!char.IsAsciiDigit(suffix[i]))
                        return false;
                }
            }
            return true;
        }

        if (state is not null)
        {
            if (MatchesBoxelPrefix(state.CurrentSystem, boxelPrefix))
                visited.Add(state.CurrentSystem);
            if (state.RecentVisitedSystems is not null)
            {
                foreach (var p in state.RecentVisitedSystems)
                {
                    if (p is not null && MatchesBoxelPrefix(p.SystemName, boxelPrefix))
                        visited.Add(p.SystemName);
                }
            }
        }

        if (string.IsNullOrWhiteSpace(journalFolder) || !Directory.Exists(journalFolder))
            return visited;

        try
        {
            int limit = Math.Clamp(maxFiles, 1, 150);
            string targetFid = state is not null ? CommanderProfileService.SanitizeFid(state.CommanderFid) : "";
            var ordered = JournalArchiverService.EnumerateAllJournals(journalFolder, includeArchives: true);

            int matchedCount = 0;
            var sessionFidCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in ordered)
            {
                if (matchedCount >= limit)
                    break;
                if (!string.IsNullOrEmpty(targetFid))
                {
                    int partIdx = entry.FileName.LastIndexOf('.');
                    int secondDot = partIdx > 0 ? entry.FileName.LastIndexOf('.', partIdx - 1) : -1;
                    string sessionStem = secondDot > 0 ? entry.FileName[..secondDot] : entry.FileName;
                    string fileFid = JournalArchiverService.ResolveSessionCommanderFid(
                        sessionStem,
                        sessionFidCache,
                        () => EliteFileWatcherService.TryResolveJournalSessionFid(journalFolder, entry, ordered, out string rf) ? rf : null);
                    if (!string.IsNullOrEmpty(fileFid) &&
                        !string.Equals(fileFid, targetFid, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    // Fail closed on orphan continuation parts (.02+, etc.) whose session FID cannot be resolved.
                    if (string.IsNullOrEmpty(fileFid) &&
                        !entry.FileName.EndsWith(".01.log", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }
                matchedCount++;

                try
                {
                    foreach (string line in JournalArchiverService.ReadJournalLines(entry))
                    {
                        if (line.AsSpan().IndexOfAny(JumpMarkers) < 0)
                            continue;
                        if (!line.Contains(boxelPrefix, StringComparison.OrdinalIgnoreCase))
                            continue;

                        try
                        {
                            using var doc = JsonDocument.Parse(line);
                            var root = doc.RootElement;
                            if (root.ValueKind != JsonValueKind.Object)
                                continue;
                            string? ev = JsonElementExtensions.GetStr(root, "event");
                            if (ev is not ("FSDJump" or "Location" or "CarrierJump"))
                                continue;
                            string? sysName = JsonElementExtensions.GetStr(root, "StarSystem");
                            if (MatchesBoxelPrefix(sysName, boxelPrefix))
                            {
                                visited.Add(sysName!);
                            }
                        }
                        catch (JsonException)
                        {
                            // Ignore malformed line
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    AppDiagnosticsLogger.Warn("BoxelSurvey", $"Skipping unreadable journal '{entry.FileName}': {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppDiagnosticsLogger.Warn("BoxelSurvey", $"Failed scanning Journals for boxel '{boxelPrefix}': {ex.Message}");
        }

        return visited;
    }

    /// <summary>
    /// Generates an ordered candidate list starting around <see cref="BoxelInfo.CurrentIndex"/>.
    /// </summary>
    public static (List<BoxelCandidateItem> Candidates, string? NextCandidate) BuildCandidates(
        BoxelInfo info,
        IReadOnlySet<string> visitedSystems,
        int count = 12,
        IReadOnlyDictionary<string, bool>? externalKnown = null)
    {
        if (info is null)
            return (new List<BoxelCandidateItem>(), null);
        int clamped = Math.Clamp(count, 4, 30);
        int start = Math.Max(0, info.CurrentIndex - 1);
        var list = new List<BoxelCandidateItem>(clamped);
        string? nextUnvisited = null;

        for (int offset = 0; offset < clamped; offset++)
        {
            if (offset > int.MaxValue - start)
                break;
            int idx = start + offset;
            string name = $"{info.BoxelPrefix}{idx}";
            bool isCur = string.Equals(name, info.OriginalSystemName, StringComparison.OrdinalIgnoreCase) || idx == info.CurrentIndex;
            bool isVisited = visitedSystems is not null && visitedSystems.Contains(name);
            bool? ext = externalKnown is not null && externalKnown.TryGetValue(name, out bool known) ? known : null;
            list.Add(new BoxelCandidateItem(name, idx, isCur, isVisited, ext));

            if (nextUnvisited is null && !isCur && !isVisited && ext != true && idx >= info.CurrentIndex)
                nextUnvisited = name;
        }

        if (nextUnvisited is null && info.CurrentIndex < int.MaxValue)
            nextUnvisited = $"{info.BoxelPrefix}{info.CurrentIndex + 1}";
        return (list, nextUnvisited);
    }

    /// <summary>
    /// Strictly opt-in Spansh existence check for up to 5 unvisited candidates in the current boxel.
    /// </summary>
    public static async Task<Dictionary<string, bool>> CheckKnownSystemsSpanshAsync(
        IEnumerable<string> candidateNames,
        SpanshSystemDataService spansh,
        CancellationToken ct = default)
    {
        var results = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (spansh is null || !spansh.IsEnabled || candidateNames is null)
            return results;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int checkedCount = 0;
        foreach (string rawName in candidateNames)
        {
            if (checkedCount >= 5)
                break;
            string name = (rawName ?? "").Trim();
            if (string.IsNullOrEmpty(name) || !seen.Add(name))
                continue;

            ct.ThrowIfCancellationRequested();
            var summary = await spansh.LookupRouteSystemSpanshAsync(name, ct).ConfigureAwait(false);
            results[name] = summary is not null;
            checkedCount++;
        }
        return results;
    }
}
