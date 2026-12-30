// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Telemetry/UnifiedDataMerger.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Centralized multi-source data merger enforcing strict source
//              precedence across Desktop WPF and Web HUD tables.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Merges overlapping game and external community datasets into unified view models
/// following strict source precedence:
///   1. Real-time local game telemetry (Journal, Market.json, NavRoute.json, Backpack.json, ShipLocker.json)
///   2. Official Frontier cAPI / specialized live community APIs (EliteBGS for BGS active/pending states)
///   3. Crowd-sourced galaxy databases (Spansh > EDSM)
/// </summary>
public static class UnifiedDataMerger
{
    private static readonly IEqualityComparer<(string NormKey, string OrderType)> CarrierExtraOrderKeyComparer =
        EqualityComparer<(string NormKey, string OrderType)>.Create(
            static (a, b) => string.Equals(a.NormKey, b.NormKey, StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(a.OrderType, b.OrderType, StringComparison.OrdinalIgnoreCase),
            static x => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(x.NormKey),
                StringComparer.OrdinalIgnoreCase.GetHashCode(x.OrderType)));
    /// <summary>
    /// Merges current-system factions (Journal / EDSM) with EliteBGS watchlist presence entries.
    /// Priority: Journal > EliteBGS > EDSM for influence/state; Journal exclusively supplies commander reputation;
    /// EliteBGS enriches active/pending states and watchlist membership.
    /// </summary>
    public static List<UnifiedFactionRow> BuildUnifiedFactions(
        ShipState state,
        IReadOnlyList<EliteBgsFactionWatchItem>? bgsWatchlist,
        bool includeRemoteWatchlist = true)
    {
        var result = new List<UnifiedFactionRow>();
        string currentSystem = state.CurrentSystem ?? "";
        var watchedByKey = new Dictionary<string, EliteBgsFactionWatchItem>(StringComparer.OrdinalIgnoreCase);

        if (bgsWatchlist is not null)
        {
            foreach (var w in bgsWatchlist)
            {
                if (string.IsNullOrWhiteSpace(w.FactionName)) continue;
                string watchSys = (w.SystemName ?? "").Trim();
                string key = $"{w.FactionName.Trim()}|{watchSys}";
                watchedByKey[key] = w;
            }
        }

        var usedWatchKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenLocalFactions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var fac in state.SystemFactions ?? (IReadOnlyList<SystemFactionItem>)Array.Empty<SystemFactionItem>())
        {
            if (string.IsNullOrWhiteSpace(fac.Name)) continue;
            string normName = fac.Name.Trim();
            if (!seenLocalFactions.Add(normName)) continue;
            string matchKey = $"{normName}|{currentSystem.Trim()}";
            watchedByKey.TryGetValue(matchKey, out var bgsMatch);
            if (bgsMatch is not null)
                usedWatchKeys.Add(matchKey);

            bool isLocalJournal = !string.Equals(fac.DataSource, "EDSM", StringComparison.OrdinalIgnoreCase);
            string primarySource = isLocalJournal ? "Journal" : "EDSM";
            string dataSource = bgsMatch is null
                ? primarySource
                : $"{primarySource} + {(string.IsNullOrWhiteSpace(bgsMatch.DataSource) ? "EliteBGS" : bgsMatch.DataSource)}";

            // Priority: Journal > EliteBGS > EDSM
            double influence = isLocalJournal
                ? fac.InfluencePercent
                : (bgsMatch is not null && bgsMatch.InfluencePercent > 0 ? bgsMatch.InfluencePercent : fac.InfluencePercent);
            string facState = isLocalJournal
                ? (!string.IsNullOrWhiteSpace(fac.FactionState) ? fac.FactionState : (bgsMatch?.State ?? "None"))
                : (!string.IsNullOrWhiteSpace(bgsMatch?.State) ? bgsMatch.State : fac.FactionState);

            result.Add(new UnifiedFactionRow
            {
                Name = normName,
                SystemName = string.IsNullOrWhiteSpace(currentSystem) ? "—" : currentSystem,
                InfluencePercent = influence,
                FactionState = string.IsNullOrWhiteSpace(facState) ? "None" : facState,
                Government = string.IsNullOrWhiteSpace(fac.Government) ? "—" : fac.Government,
                Allegiance = string.IsNullOrWhiteSpace(fac.Allegiance) ? "—" : fac.Allegiance,
                MyReputation = fac.MyReputation,
                ActiveStates = !string.IsNullOrWhiteSpace(bgsMatch?.ActiveStates) ? bgsMatch.ActiveStates : "—",
                PendingStates = !string.IsNullOrWhiteSpace(bgsMatch?.PendingStates) ? bgsMatch.PendingStates : "—",
                UpdatedDisplay = isLocalJournal
                    ? "Live"
                    : (bgsMatch is not null && bgsMatch.UpdatedAtUtc != default
                        ? bgsMatch.UpdatedAtUtc.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.InvariantCulture)
                        : "EDSM"),
                IsWatched = fac.IsWatched || bgsMatch is not null,
                IsInCurrentSystem = true,
                DataSource = dataSource
            });
        }

        if (includeRemoteWatchlist && bgsWatchlist is not null)
        {
            foreach (var w in watchedByKey.Values)
            {
                string watchSys = (w.SystemName ?? "").Trim();
                string key = $"{w.FactionName.Trim()}|{watchSys}";
                if (!usedWatchKeys.Add(key)) continue;

                bool sameSystem = !string.IsNullOrWhiteSpace(currentSystem) &&
                    string.Equals(watchSys, currentSystem.Trim(), StringComparison.OrdinalIgnoreCase);

                result.Add(new UnifiedFactionRow
                {
                    Name = w.FactionName.Trim(),
                    SystemName = string.IsNullOrWhiteSpace(watchSys) ? "—" : watchSys,
                    InfluencePercent = w.InfluencePercent,
                    FactionState = string.IsNullOrWhiteSpace(w.State) ? "None" : w.State,
                    Government = "—",
                    Allegiance = "—",
                    MyReputation = null,
                    ActiveStates = string.IsNullOrWhiteSpace(w.ActiveStates) ? "—" : w.ActiveStates,
                    PendingStates = string.IsNullOrWhiteSpace(w.PendingStates) ? "—" : w.PendingStates,
                    UpdatedDisplay = w.UpdatedAtUtc != default
                        ? w.UpdatedAtUtc.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.InvariantCulture)
                        : (string.IsNullOrWhiteSpace(w.DataSource) ? "EliteBGS" : w.DataSource),
                    IsWatched = true,
                    IsInCurrentSystem = sameSystem,
                    DataSource = string.IsNullOrWhiteSpace(w.DataSource) ? "EliteBGS" : w.DataSource
                });
            }
        }

        return result
            .OrderByDescending(static f => f.IsInCurrentSystem)
            .ThenByDescending(static f => f.InfluencePercent)
            .ThenBy(static f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Merges current-system stations from local Journal docked telemetry (Priority 1)
    /// and Spansh/EDSM system snapshots (Priority 2/3).
    /// </summary>
    public static List<UnifiedStationRow> BuildUnifiedStations(
        ShipState state,
        SpanshSystemSnapshot? spanshSnapshot)
    {
        var byName = new Dictionary<string, UnifiedStationRow>(StringComparer.OrdinalIgnoreCase);

        // Priority 2/3: Spansh (and EDSM-enriched) system stations
        if (spanshSnapshot?.Stations is not null &&
            !string.IsNullOrWhiteSpace(state.CurrentSystem) &&
            string.Equals(spanshSnapshot.Name, state.CurrentSystem, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var st in spanshSnapshot.Stations)
            {
                if (st is null || string.IsNullOrWhiteSpace(st.Name)) continue;
                string name = st.Name.Trim();
                byName[name] = new UnifiedStationRow
                {
                    Name = name,
                    Type = string.IsNullOrWhiteSpace(st.Type) ? "—" : st.Type.Trim(),
                    BodyName = string.IsNullOrWhiteSpace(st.BodyName) ? "—" : st.BodyName.Trim(),
                    ArrivalDistanceLs = st.DistanceToArrival,
                    ControllingFaction = string.IsNullOrWhiteSpace(st.ControllingFaction) ? "—" : st.ControllingFaction.Trim(),
                    Economy = "—",
                    Services = "—",
                    IsDocked = false,
                    DataSource = "Spansh"
                };
            }
        }

        // Priority 1: Local Journal docked station overrides live fields and ensures visibility even when Spansh is off
        string localStation = (state.StationName ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(localStation) && localStation != "---")
        {
            var localServices = new List<string>(3);
            if (state.Market?.Available == true && string.Equals(state.Market.StationName, localStation, StringComparison.OrdinalIgnoreCase))
                localServices.Add("Market");
            if (state.Outfitting?.Available == true && string.Equals(state.Outfitting.StationName, localStation, StringComparison.OrdinalIgnoreCase))
                localServices.Add("Outfitting");
            if (state.Shipyard?.Available == true && string.Equals(state.Shipyard.StationName, localStation, StringComparison.OrdinalIgnoreCase))
                localServices.Add("Shipyard");
            string servicesText = localServices.Count > 0 ? string.Join(", ", localServices) : "—";

            if (byName.TryGetValue(localStation, out var existing))
            {
                existing.IsDocked = state.Docked;
                string stationType = !string.IsNullOrWhiteSpace(state.DockedStationType) && state.DockedStationType != "---"
                    ? state.DockedStationType
                    : state.AssignedLandingStationType;
                if (!string.IsNullOrWhiteSpace(stationType) && stationType != "---")
                    existing.Type = stationType;
                string stationEconomy = !string.IsNullOrWhiteSpace(state.DockedStationEconomy) && state.DockedStationEconomy != "---"
                    ? state.DockedStationEconomy
                    : state.Economy;
                if (!string.IsNullOrWhiteSpace(stationEconomy) && stationEconomy != "---")
                    existing.Economy = stationEconomy;
                if (servicesText != "—")
                    existing.Services = servicesText;
                if (!string.IsNullOrWhiteSpace(state.BodyName) && state.BodyName != "---" && existing.BodyName == "—")
                    existing.BodyName = state.BodyName;
                existing.DataSource = "Journal + Spansh";
            }
            else
            {
                string stationType = !string.IsNullOrWhiteSpace(state.DockedStationType) && state.DockedStationType != "---"
                    ? state.DockedStationType
                    : state.AssignedLandingStationType;
                string stationEconomy = !string.IsNullOrWhiteSpace(state.DockedStationEconomy) && state.DockedStationEconomy != "---"
                    ? state.DockedStationEconomy
                    : state.Economy;
                byName[localStation] = new UnifiedStationRow
                {
                    Name = localStation,
                    Type = !string.IsNullOrWhiteSpace(stationType) && stationType != "---"
                        ? stationType : "—",
                    BodyName = !string.IsNullOrWhiteSpace(state.BodyName) && state.BodyName != "---" ? state.BodyName : "—",
                    ArrivalDistanceLs = null,
                    ControllingFaction = "—",
                    Economy = !string.IsNullOrWhiteSpace(stationEconomy) && stationEconomy != "---" ? stationEconomy : "—",
                    Services = servicesText,
                    IsDocked = state.Docked,
                    DataSource = "Journal"
                };
            }
        }

        return byName.Values
            .OrderByDescending(static s => s.IsDocked)
            .ThenBy(static s => s.ArrivalDistanceLs is double d && double.IsFinite(d) ? d : double.MaxValue)
            .ThenBy(static s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Merges Odyssey suit Backpack.json and ShipLocker.json into a single unified on-foot inventory.
    /// </summary>
    public static List<UnifiedOnFootItem> BuildUnifiedOnFootInventory(
        IReadOnlyList<BackpackItem>? backpack,
        IReadOnlyList<BackpackItem>? shipLocker,
        string filter = "all",
        IReadOnlySet<string>? activeWishlistMaterials = null)
    {
        var byKey = new Dictionary<string, UnifiedOnFootItem>(StringComparer.OrdinalIgnoreCase);

        if (backpack is not null)
        {
            foreach (var item in backpack)
            {
                if (string.IsNullOrWhiteSpace(item.Name) && string.IsNullOrWhiteSpace(item.DisplayName)) continue;
                string normName = (!string.IsNullOrWhiteSpace(item.Name) ? item.Name : item.DisplayName).Trim();
                string normType = (item.Type ?? "").Trim();
                string key = $"{normType}|{normName}";
                if (!byKey.TryGetValue(key, out var row))
                {
                    row = new UnifiedOnFootItem
                    {
                        Name = item.Name,
                        DisplayName = !string.IsNullOrWhiteSpace(item.DisplayName) ? item.DisplayName : item.Name,
                        Type = normType
                    };
                    byKey[key] = row;
                }
                row.BackpackCount += Math.Max(0, item.Count);
            }
        }

        if (shipLocker is not null)
        {
            foreach (var item in shipLocker)
            {
                if (string.IsNullOrWhiteSpace(item.Name) && string.IsNullOrWhiteSpace(item.DisplayName)) continue;
                string normName = (!string.IsNullOrWhiteSpace(item.Name) ? item.Name : item.DisplayName).Trim();
                string normType = (item.Type ?? "").Trim();
                string key = $"{normType}|{normName}";
                if (!byKey.TryGetValue(key, out var row))
                {
                    row = new UnifiedOnFootItem
                    {
                        Name = item.Name,
                        DisplayName = !string.IsNullOrWhiteSpace(item.DisplayName) ? item.DisplayName : item.Name,
                        Type = normType
                    };
                    byKey[key] = row;
                }
                else if ((string.IsNullOrWhiteSpace(row.DisplayName) ||
                          string.Equals(row.DisplayName, row.Name, StringComparison.OrdinalIgnoreCase)) &&
                         !string.IsNullOrWhiteSpace(item.DisplayName))
                {
                    row.DisplayName = item.DisplayName;
                }
                row.ShipLockerCount += Math.Max(0, item.Count);
            }
        }

        var normalizedWishlist = OdysseyMaterialCatalog.NormalizeWishlistSet(activeWishlistMaterials);
        foreach (var row in byKey.Values)
        {
            var disposal = OdysseyMaterialCatalog.Classify(row.Name, row.DisplayName, normalizedWishlist, wishlistPreNormalized: true);
            row.BartenderCategory = disposal.Category;
            row.BartenderBadge = disposal.Badge;
            row.BartenderReason = disposal.Reason;
        }

        IEnumerable<UnifiedOnFootItem> seq = byKey.Values;
        if (string.Equals(filter, "backpack", StringComparison.OrdinalIgnoreCase))
            seq = seq.Where(static i => i.BackpackCount > 0);
        else if (string.Equals(filter, "locker", StringComparison.OrdinalIgnoreCase))
            seq = seq.Where(static i => i.ShipLockerCount > 0);
        else if (string.Equals(filter, OdysseyMaterialCatalog.CategorySafeSell, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(filter, OdysseyMaterialCatalog.CategoryUnlock, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(filter, OdysseyMaterialCatalog.CategoryWishlist, StringComparison.OrdinalIgnoreCase))
            seq = seq.Where(i => string.Equals(i.BartenderCategory, filter, StringComparison.OrdinalIgnoreCase));

        return seq
            .OrderBy(static i => i.Type, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Merges Fleet Carrier cargo hold stock with active cAPI commodity market orders by commodity name.
    /// </summary>
    public static List<UnifiedCarrierItem> BuildUnifiedCarrierInventory(
        IReadOnlyList<CarrierCargoItem>? cargo,
        IReadOnlyList<CarrierMarketOrderItem>? orders)
    {
        var byKey = new Dictionary<string, UnifiedCarrierItem>(StringComparer.OrdinalIgnoreCase);

        if (cargo is not null)
        {
            foreach (var c in cargo)
            {
                if (string.IsNullOrWhiteSpace(c.Commodity)) continue;
                string displayName = c.Commodity.Trim();
                string normKey = TelemetryStateEngine.NormalizeCommodityKey(displayName);
                if (string.IsNullOrEmpty(normKey)) normKey = displayName;
                if (!byKey.TryGetValue(normKey, out var row))
                {
                    row = new UnifiedCarrierItem { Commodity = displayName };
                    byKey[normKey] = row;
                }
                else if (displayName.Contains(' ', StringComparison.Ordinal) && !row.Commodity.Contains(' ', StringComparison.Ordinal))
                {
                    row.Commodity = displayName;
                }
                row.StockQuantity += Math.Max(0, c.Quantity);
                row.Stolen |= c.Stolen;
                if (!string.IsNullOrWhiteSpace(c.OriginSystem) && row.OriginSystem == "—")
                    row.OriginSystem = c.OriginSystem;
            }
        }

        var extraOrderRows = new List<UnifiedCarrierItem>();
        var extraOrderByKey = new Dictionary<(string NormKey, string OrderType), UnifiedCarrierItem>(CarrierExtraOrderKeyComparer);
        if (orders is not null)
        {
            foreach (var o in orders)
            {
                if (string.IsNullOrWhiteSpace(o.Commodity)) continue;
                string displayName = o.Commodity.Trim();
                string normKey = TelemetryStateEngine.NormalizeCommodityKey(displayName);
                if (string.IsNullOrEmpty(normKey)) normKey = displayName;
                if (!byKey.TryGetValue(normKey, out var row))
                {
                    row = new UnifiedCarrierItem { Commodity = displayName };
                    byKey[normKey] = row;
                }
                else if (displayName.Contains(' ', StringComparison.Ordinal) && !row.Commodity.Contains(' ', StringComparison.Ordinal))
                {
                    row.Commodity = displayName;
                }

                if (string.IsNullOrWhiteSpace(row.OrderType) ||
                    string.Equals(row.OrderType, o.OrderType, StringComparison.OrdinalIgnoreCase))
                {
                    row.OrderType = o.OrderType ?? "";
                    row.OrderQuantity = o.Quantity;
                    row.OrderPrice = o.Price;
                }
                else
                {
                    string orderType = (o.OrderType ?? "").Trim();
                    if (extraOrderByKey.TryGetValue((normKey, orderType), out var existingExtra))
                    {
                        existingExtra.OrderQuantity = o.Quantity;
                        existingExtra.OrderPrice = o.Price;
                    }
                    else
                    {
                        var extraRow = new UnifiedCarrierItem
                        {
                            Commodity = row.Commodity,
                            OrderType = o.OrderType ?? "",
                            OrderQuantity = o.Quantity,
                            OrderPrice = o.Price
                        };
                        extraOrderRows.Add(extraRow);
                        extraOrderByKey[(normKey, orderType)] = extraRow;
                    }
                }
            }
        }

        return byKey.Values
            .Concat(extraOrderRows)
            .OrderByDescending(static i => !string.IsNullOrWhiteSpace(i.OrderType))
            .ThenByDescending(static i => i.StockQuantity)
            .ThenBy(static i => i.Commodity, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static i => i.OrderType, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Collects instant (0 ms) local context for a star system along NavRoute.json:
    /// active missions, community goals, stored ships/modules, saved notes, surface bookmarks, and Spansh route notes.
    /// </summary>
    public static (List<(string Label, string Value)> Fields, List<string> Sources) BuildRouteSystemLocalFields(
        string systemName,
        ShipState state,
        AppConfig config,
        IReadOnlyList<SpanshRouteWaypoint>? spanshRoute = null,
        string? language = null)
    {
        string lang = string.IsNullOrWhiteSpace(language) ? config?.InterfaceLanguage ?? "en-GB" : language;
        var expT = ExplorationTranslations.ForLanguage(lang);
        var fields = new List<(string Label, string Value)>();
        var sources = new List<string> { "NavRoute.json" };
        string sys = (systemName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(sys))
            return (fields, sources);

        var missions = (state.ActiveMissions ?? (IReadOnlyList<MissionItem>)Array.Empty<MissionItem>())
            .Where(m => string.Equals((m.DestinationSystem ?? "").Trim(), sys, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (missions.Count > 0)
        {
            long totalReward = missions.Aggregate(0L, static (acc, m) => JournalEventHelpers.SaturatingAdd(acc, m.Reward ?? 0L, 0, 0));
            string summary = totalReward > 0
                ? $"{missions.Count} ({totalReward:N0} CR)"
                : missions.Count.ToString(CultureInfo.InvariantCulture);
            fields.Add((expT["routeFieldActiveMissions"], summary));
            if (!sources.Contains("Journal")) sources.Add("Journal");
        }

        var cgs = (state.CommunityGoals ?? (IReadOnlyList<CommunityGoalItem>)Array.Empty<CommunityGoalItem>())
            .Where(g => string.Equals((g.StarSystem ?? "").Trim(), sys, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (cgs.Count > 0)
        {
            fields.Add(("Community Goals", string.Join(" · ", cgs.Select(static g => g.Title))));
            if (!sources.Contains("Journal")) sources.Add("Journal");
        }

        var ships = (state.StoredShips ?? (IReadOnlyList<StoredShipItem>)Array.Empty<StoredShipItem>())
            .Where(s => string.Equals((s.StarSystem ?? "").Trim(), sys, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (ships.Count > 0)
        {
            fields.Add((expT["routeFieldStoredShips"], string.Join(", ", ships.Take(4).Select(static s => string.IsNullOrWhiteSpace(s.ShipName) ? s.ShipType : $"{s.ShipType} ({s.ShipName})"))));
            if (!sources.Contains("Journal/cAPI")) sources.Add("Journal/cAPI");
        }

        var mods = (state.StoredModules ?? (IReadOnlyList<StoredModuleItem>)Array.Empty<StoredModuleItem>())
            .Where(m => string.Equals((m.StarSystem ?? "").Trim(), sys, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (mods.Count > 0)
        {
            fields.Add((expT["routeFieldStoredModules"], $"{mods.Count}"));
            if (!sources.Contains("Journal/cAPI")) sources.Add("Journal/cAPI");
        }

        string? note = null;
        List<SurfaceBookmarkItem> bookmarks;
        lock (ConfigService.StateSyncRoot)
        {
            if (config?.SystemNotes is not null)
                config.SystemNotes.TryGetValue(sys, out note);
            bookmarks = (config?.SurfaceBookmarks ?? (IReadOnlyList<SurfaceBookmarkItem>)Array.Empty<SurfaceBookmarkItem>())
                .Where(b => string.Equals((b.SystemName ?? "").Trim(), sys, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (!string.IsNullOrWhiteSpace(note))
        {
            fields.Add((expT["routeFieldPersonalNote"], note.Trim()));
            string notesSrc = expT["routeSourceNotes"];
            if (!sources.Contains(notesSrc)) sources.Add(notesSrc);
        }

        if (bookmarks.Count > 0)
        {
            fields.Add((expT["routeFieldSurfaceBookmarks"], string.Join(", ", bookmarks.Take(4).Select(static b => $"{b.Label} ({b.BodyName})"))));
            string bmSrc = expT["routeSourceBookmarks"];
            if (!sources.Contains(bmSrc)) sources.Add(bmSrc);
        }

        if (spanshRoute is not null)
        {
            var wp = spanshRoute.FirstOrDefault(w => string.Equals(w.SystemName, sys, StringComparison.OrdinalIgnoreCase));
            if (wp is not null && !string.IsNullOrWhiteSpace(wp.Details))
            {
                fields.Add((expT["routeFieldSpanshRoute"], wp.Details));
                if (!sources.Contains("Spansh Route")) sources.Add("Spansh Route");
            }
        }

        return (fields, sources);
    }

    /// <summary>
    /// Merges on-demand Spansh (Priority 2) and EDSM (Priority 3) intelligence for a route jump system.
    /// </summary>
    public static (List<(string Label, string Value)> Fields, List<string> Sources) MergeRouteSystemRemoteFields(
        RouteSystemSpanshSummary? spansh,
        RouteSystemEdsmSummary? edsm,
        string? language = null)
    {
        string lang = string.IsNullOrWhiteSpace(language) ? "en-GB" : language;
        var expT = ExplorationTranslations.ForLanguage(lang);
        var cult = LanguageCatalog.GetCulture(lang);
        var fields = new List<(string Label, string Value)>();
        var sources = new List<string>();
        if (spansh is not null) sources.Add("Spansh");
        if (edsm is not null) sources.Add("EDSM");

        if (edsm is not null)
        {
            fields.Add((expT["edsmDiscoveryLabel"], edsm.IsKnown ? expT["edsmKnownValue"] : expT["edsmUndiscoveredValue"]));
        }

        string Pick(string? primary, string? fallback) =>
            !string.IsNullOrWhiteSpace(primary) ? primary.Trim() : (!string.IsNullOrWhiteSpace(fallback) ? fallback.Trim() : "");

        string allegiance = Pick(spansh?.Allegiance, edsm?.Allegiance);
        string government = Pick(spansh?.Government, edsm?.Government);
        string economy = Pick(spansh?.Economy, edsm?.Economy);
        string security = Pick(spansh?.Security, edsm?.Security);
        long population = (spansh is not null && spansh.Population > 0) ? spansh.Population : (edsm?.Population ?? 0);

        if (!string.IsNullOrWhiteSpace(allegiance)) fields.Add((expT["routeFieldAllegiance"], allegiance));
        if (!string.IsNullOrWhiteSpace(government)) fields.Add((expT["routeFieldGovernment"], government));
        if (!string.IsNullOrWhiteSpace(economy)) fields.Add((expT["routeFieldEconomy"], economy));
        if (!string.IsNullOrWhiteSpace(security)) fields.Add((expT["routeFieldSecurity"], security));
        if (population > 0) fields.Add((expT["routeFieldPopulation"], population.ToString("N0", cult)));
        if (!string.IsNullOrWhiteSpace(edsm?.ControllingFaction)) fields.Add((expT["routeFieldControllingFaction"], edsm.ControllingFaction));
        if (!string.IsNullOrWhiteSpace(spansh?.PowerInfo)) fields.Add(("Powerplay", spansh.PowerInfo));

        int bodies = Math.Max(spansh?.BodyCount ?? 0, edsm?.KnownBodiesCount ?? 0);
        if (bodies > 0) fields.Add((expT["routeFieldKnownBodies"], bodies.ToString("N0", cult)));
        if (!string.IsNullOrWhiteSpace(edsm?.NotableBodies)) fields.Add((expT["routeFieldNotableBodies"], edsm.NotableBodies));

        int stations = (spansh is not null && spansh.StationCount > 0) ? spansh.StationCount : (edsm?.StationCount ?? 0);
        string topStations = Pick(spansh?.TopStations, edsm?.TopStations);
        if (stations > 0)
        {
            fields.Add(("Estaciones", string.IsNullOrWhiteSpace(topStations) ? $"{stations}" : $"{stations} ({topStations})"));
        }

        return (fields, sources);
    }
}
