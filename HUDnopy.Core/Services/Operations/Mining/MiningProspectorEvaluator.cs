// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Operations/Mining/MiningProspectorEvaluator.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Configurable per-mineral threshold and core filter evaluator
//              for Elite Dangerous ProspectedAsteroid telemetry.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using HUDnopy.Models;

namespace HUDnopy.Services;

public sealed record MiningThresholdRule(string Mineral, int MinPercent);

public sealed record MiningMaterialMatch(string DisplayName, double Proportion, int Threshold);

public sealed record MiningEvaluationResult(
    bool IsJackpot,
    bool IsDepleted,
    string? MatchedCore,
    IReadOnlyList<MiningMaterialMatch> MaterialMatches,
    string VerdictCode);

/// <summary>
/// Parses per-mineral prospector filter rules (e.g. <c>Platinum:25, Osmium:15</c>)
/// plus optional core allowlists, evaluating prospected asteroids deterministically.
/// </summary>
public static class MiningProspectorEvaluator
{
    private sealed record RuleCacheEntry(string Raw, int Fallback, IReadOnlyList<MiningThresholdRule> Rules);
    private sealed record CoreCacheEntry(string Raw, string[] Targets);

    private static RuleCacheEntry? _ruleCache;
    private static CoreCacheEntry? _coreCache;

    public static IReadOnlyList<MiningThresholdRule> ParseRules(string? rawTargets, int fallbackMinPercent)
    {
        int fallback = Math.Clamp(fallbackMinPercent, 1, 100);
        if (string.IsNullOrWhiteSpace(rawTargets))
            return Array.Empty<MiningThresholdRule>();

        var cached = Volatile.Read(ref _ruleCache);
        if (cached is not null &&
            cached.Fallback == fallback &&
            string.Equals(cached.Raw, rawTargets, StringComparison.Ordinal))
        {
            return cached.Rules;
        }

        var rules = new List<MiningThresholdRule>();
        foreach (string token in rawTargets.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int colonIdx = token.LastIndexOf(':');
            if (colonIdx > 0 && colonIdx < token.Length - 1)
            {
                string mineralPart = token[..colonIdx].Trim();
                string pctPart = token[(colonIdx + 1)..].Trim().TrimEnd('%');
                if (!string.IsNullOrWhiteSpace(mineralPart) &&
                    int.TryParse(pctPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pct))
                {
                    rules.Add(new MiningThresholdRule(mineralPart, Math.Clamp(pct, 1, 100)));
                    continue;
                }
            }

            if (!string.IsNullOrWhiteSpace(token))
                rules.Add(new MiningThresholdRule(token, fallback));
        }

        var result = rules.AsReadOnly();
        Volatile.Write(ref _ruleCache, new RuleCacheEntry(rawTargets, fallback, result));
        return result;
    }

    private static string[] GetCoreTargets(string? rawCores)
    {
        string raw = rawCores ?? "";
        var cached = Volatile.Read(ref _coreCache);
        if (cached is not null && string.Equals(cached.Raw, raw, StringComparison.Ordinal))
            return cached.Targets;

        string[] parsed = string.IsNullOrWhiteSpace(raw)
            ? Array.Empty<string>()
            : raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Volatile.Write(ref _coreCache, new CoreCacheEntry(raw, parsed));
        return parsed;
    }

    public static MiningEvaluationResult Evaluate(JsonElement data, AppConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        if (data.ValueKind != JsonValueKind.Object)
            return new MiningEvaluationResult(false, false, null, Array.Empty<MiningMaterialMatch>(), "SKIP");
        double remaining = data.TryGetProperty("Remaining", out var remProp) &&
                           remProp.ValueKind == JsonValueKind.Number &&
                           remProp.TryGetDouble(out double remVal) &&
                           double.IsFinite(remVal)
            ? remVal
            : 100.0;

        string? motherlodeRaw = JsonElementExtensions.GetStr(data, "MotherlodeMaterial");
        string? motherlodeLocalised = JsonElementExtensions.GetStr(data, "MotherlodeMaterial_Localised");

        var materials = new List<(string RawName, string DisplayName, double Proportion)>();
        if (data.TryGetProperty("Materials", out var mats) && mats.ValueKind == JsonValueKind.Array)
        {
            foreach (var mat in mats.EnumerateArray())
            {
                if (mat.ValueKind != JsonValueKind.Object) continue;
                string rawName = JsonElementExtensions.GetStr(mat, "Name") ?? "";
                string dispName = JsonElementExtensions.GetStr(mat, "Name_Localised") ?? rawName;
                if (mat.TryGetProperty("Proportion", out var pp) &&
                    pp.ValueKind == JsonValueKind.Number &&
                    pp.TryGetDouble(out double prop) &&
                    double.IsFinite(prop))
                {
                    materials.Add((rawName, dispName, prop));
                }
            }
        }

        return EvaluateCore(remaining, motherlodeRaw, motherlodeLocalised, materials, cfg);
    }

    public static MiningEvaluationResult Evaluate(ProspectedAsteroidState asteroid, AppConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(asteroid);
        ArgumentNullException.ThrowIfNull(cfg);

        double remaining = double.IsFinite(asteroid.Remaining) ? asteroid.Remaining : 100.0;
        var materials = new List<(string RawName, string DisplayName, double Proportion)>();
        if (asteroid.Materials is not null)
        {
            foreach (var m in asteroid.Materials)
            {
                if (m is null || !double.IsFinite(m.Proportion))
                    continue;
                string name = m.Name ?? "";
                materials.Add((name, name, m.Proportion));
            }
        }

        return EvaluateCore(remaining, asteroid.MotherlodeMaterial, asteroid.MotherlodeMaterial, materials, cfg);
    }

    private static MiningEvaluationResult EvaluateCore(
        double remaining,
        string? motherlodeRaw,
        string? motherlodeLocalised,
        IEnumerable<(string RawName, string DisplayName, double Proportion)> materials,
        AppConfig cfg)
    {
        if (!double.IsFinite(remaining) || remaining <= 0.01)
            return new MiningEvaluationResult(false, true, null, Array.Empty<MiningMaterialMatch>(), "DEPLETED");

        string? displayCore = string.IsNullOrWhiteSpace(motherlodeLocalised) ? motherlodeRaw : motherlodeLocalised;
        if (!string.IsNullOrWhiteSpace(displayCore))
        {
            string[] coreTargets = GetCoreTargets(cfg.MiningTargetCores);
            if (coreTargets.Length == 0 ||
                coreTargets.Any(t =>
                    (!string.IsNullOrWhiteSpace(motherlodeRaw) && motherlodeRaw.Contains(t, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(motherlodeLocalised) && motherlodeLocalised.Contains(t, StringComparison.OrdinalIgnoreCase))))
            {
                string core = (displayCore ?? motherlodeRaw)!.Trim();
                return new MiningEvaluationResult(true, false, core, Array.Empty<MiningMaterialMatch>(), "CORE");
            }
        }

        var rules = ParseRules(cfg.MiningTargetMinerals, cfg.MiningMinPercent);
        int fallbackMin = Math.Clamp(cfg.MiningMinPercent, 1, 100);
        var matches = new List<MiningMaterialMatch>();

        foreach (var (rawName, dispName, prop) in materials)
        {
            if (rules.Count == 0)
            {
                if (prop >= fallbackMin)
                    matches.Add(new MiningMaterialMatch(dispName, prop, fallbackMin));
                continue;
            }

            MiningThresholdRule? bestRule = null;
            foreach (var r in rules)
            {
                bool isMatch = rawName.Contains(r.Mineral, StringComparison.OrdinalIgnoreCase) ||
                               dispName.Contains(r.Mineral, StringComparison.OrdinalIgnoreCase);
                if (isMatch && (bestRule is null || r.MinPercent < bestRule.MinPercent))
                    bestRule = r;
            }

            if (bestRule is not null && prop >= bestRule.MinPercent)
                matches.Add(new MiningMaterialMatch(dispName, prop, bestRule.MinPercent));
        }

        matches.Sort(static (a, b) => b.Proportion.CompareTo(a.Proportion));
        bool jackpot = matches.Count > 0;
        return new MiningEvaluationResult(jackpot, false, null, matches, jackpot ? "JACKPOT" : "SKIP");
    }
}
