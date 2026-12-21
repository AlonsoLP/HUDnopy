// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Catalogs/OdysseyMaterialCatalog.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Offline Odyssey on-foot item classifier separating engineer unlock
//              requirements, upgrade/mod recipes, wishlist items, and verified
//              100% safe-to-sell Bartender barter items.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Classifies Odyssey Backpack and ShipLocker items against engineer unlock rules,
/// suit/weapon engineering blueprints, and verified safe-to-sell Bartender junk.
/// </summary>
public static class OdysseyMaterialCatalog
{
    public const string CategoryWishlist = "wishlist";
    public const string CategoryUnlock = "unlock";
    public const string CategorySafeSell = "safe-sell";
    public const string CategoryEngineering = "engineering";

    private static readonly FrozenDictionary<string, string> EngineerUnlockMap =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["opinionpolls"] = "Engineer unlock: Kit Fowler (x10)",
            ["smearcampaignplans"] = "Engineer unlock: Yarden Bond (x8)",
            ["settlementdefenceplans"] = "Engineer unlock: Wellington / Uma (x15)",
            ["financialprojections"] = "Engineer unlock: Terra Velasquez (x15)",
            ["push"] = "Engineer unlock: Domino Green (x5)",
            ["catmedia"] = "Engineer unlock: Wellington Beck (x25)",
            ["classicentertainment"] = "Engineer unlock: Wellington Beck (x25)",
            ["multimediaentertainment"] = "Engineer unlock: Wellington Beck (x25)",
            ["culinaryrecipes"] = "Engineer unlock: Baltanos / Rosa Dayette (x10)",
            ["cocktailrecipes"] = "Engineer unlock: Baltanos / Rosa Dayette (x10)",
            ["geneticrepairmeds"] = "Engineer unlock: Oden Geiger (x20)",
            ["factionassociates"] = "Engineer unlock: Baltanos (x10)",
            ["biologicalsample"] = "Engineer unlock: Eleanor Bresa / Oden Geiger",
            ["employeegeneticdata"] = "Engineer unlock: Oden Geiger / Engineering",
            ["manufacturinginstructions"] = "Key suit/weapon engineering data (keep)",
            ["digitaldesigns"] = "Suit/weapon engineering data (keep)"
        }.ToFrozenDictionary(StringComparer.Ordinal);

    // Verified Odyssey barter/loot items with ZERO suit/weapon upgrade recipes, mod recipes, or engineer unlocks.
    private static readonly FrozenSet<string> SafeSellSet = FrozenSet.ToFrozenSet(
        [
            "agriculturalprocesssample",
            "biochemicalagent",
            "blacklistdata",
            "bloodtestresults",
            "californium",
            "campaignplans",
            "castfossil",
            "chemicalinventory",
            "chemicalprocesssample",
            "chemicalsample",
            "compactlibrary",
            "cropyieldanalysis",
            "deepmantlesample",
            "degradedpowerregulator",
            "espionagematerial",
            "explorationjournals",
            "genealogicalrecords",
            "geneticsample",
            "hydroponicdata",
            "influenceprojections",
            "inorganiccontaminant",
            "insight",
            "insightdatabank",
            "insightentertainmentsuite",
            "interviewrecordings",
            "jobapplications",
            "literaryfiction",
            "medicaltrialrecords",
            "microbialinhibitor",
            "mininganalytics",
            "mutageniccatalyst",
            "nextofkinrecords",
            "nutritionalconcentrate",
            "nutritionplans",
            "personalcomputer",
            "personaldocuments",
            "petrifiedfossil",
            "photoalbums",
            "plantgrowthcharts",
            "productionschedule",
            "propaganda",
            "purchaserequests",
            "pyrolyticcatalyst",
            "recyclinglogs",
            "refinementprocesssample",
            "residentialdirectory",
            "salesrecords",
            "seedgenealogy",
            "shareholderinformation",
            "shipschematic",
            "slushfundlogs",
            "spyingware",
            "stellaractivitylogs",
            "trueformfossil",
            "unionmembership",
            "universaltranslator",
            "vaccineresearch",
            "visitorregister"
        ],
        StringComparer.Ordinal);

    public static string NormalizeKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";

        Span<char> buf = raw.Length <= 128 ? stackalloc char[raw.Length] : new char[raw.Length];
        int len = 0;
        foreach (char c in raw)
        {
            if (char.IsLetterOrDigit(c))
                buf[len++] = char.ToLowerInvariant(c);
        }
        return len == 0 ? "" : new string(buf[..len]);
    }

    public static HashSet<string>? NormalizeWishlistSet(IReadOnlySet<string>? activeWishlistMaterials)
    {
        if (activeWishlistMaterials is not { Count: > 0 })
            return null;

        var normalized = new HashSet<string>(activeWishlistMaterials.Count, StringComparer.OrdinalIgnoreCase);
        foreach (string wish in activeWishlistMaterials)
        {
            string norm = NormalizeKey(wish);
            if (norm.Length > 0)
                normalized.Add(norm);
        }
        return normalized.Count > 0 ? normalized : null;
    }

    public static OdysseyItemDisposalInfo Classify(
        string? internalName,
        string? displayName,
        IReadOnlySet<string>? activeWishlistMaterials = null,
        bool wishlistPreNormalized = false)
    {
        string normInternal = NormalizeKey(internalName);
        string normDisplay = NormalizeKey(displayName);

        if (activeWishlistMaterials is { Count: > 0 })
        {
            if ((normInternal.Length > 0 && activeWishlistMaterials.Contains(normInternal)) ||
                (normDisplay.Length > 0 && activeWishlistMaterials.Contains(normDisplay)))
            {
                return new OdysseyItemDisposalInfo(
                    CategoryWishlist,
                    "★ WISHLIST",
                    "Needed by active Engineering Wishlist");
            }

            if (!wishlistPreNormalized)
            {
                foreach (string wish in activeWishlistMaterials)
                {
                    string normWish = NormalizeKey(wish);
                    if (normWish.Length > 0 && (normWish == normInternal || normWish == normDisplay))
                    {
                        return new OdysseyItemDisposalInfo(
                            CategoryWishlist,
                            "★ WISHLIST",
                            "Needed by active Engineering Wishlist");
                    }
                }
            }
        }

        if (EngineerUnlockMap.TryGetValue(normInternal, out string? unlockNote) ||
            EngineerUnlockMap.TryGetValue(normDisplay, out unlockNote))
        {
            return new OdysseyItemDisposalInfo(
                CategoryUnlock,
                "🔑 UNLOCK",
                unlockNote);
        }

        if (SafeSellSet.Contains(normInternal) || SafeSellSet.Contains(normDisplay))
        {
            return new OdysseyItemDisposalInfo(
                CategorySafeSell,
                "💰 SAFE SELL",
                "Safe Bartender sell: no Odyssey recipe or engineer unlock use");
        }

        return new OdysseyItemDisposalInfo(
            CategoryEngineering,
            "⚙ ENG",
            "Keep for Odyssey suit/weapon upgrades, mods, or specialty trade");
    }
}
