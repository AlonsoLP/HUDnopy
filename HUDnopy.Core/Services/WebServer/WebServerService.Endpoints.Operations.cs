// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/WebServer/WebServerService.Endpoints.Operations.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: HTTP routes for journal history, expedition, wishlist, carrier analytics, outfitting, and rare goods.
//              
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using HUDnopy.Models;
using HUDnopy.Localization;

namespace HUDnopy.Services;

public partial class WebServerService
{
    private void MapOperationsAndCarrierEndpoints(WebApplication app)
    {
            app.MapPost("/api/expedition/analyze", async (HttpContext context) =>
            {
                if (Interlocked.CompareExchange(ref _expeditionAnalyzeBusy, 1, 0) != 0)
                {
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    await WriteJsonAsync(context, new { success = false, busy = true, message = "Expedition analysis already in progress." });
                    return;
                }
                try
                {
                    var stats = await ExpeditionAnalyticsService.AnalyzeFolderAsync(_configService.Current.JournalFolderPath, maxFiles: 100, ct: context.RequestAborted, commanderFidFilter: CommanderProfiles?.ActiveFid);
                    await WriteJsonAsync(context, new
                    {
                        success = true,
                        stats,
                        markdown = stats.ToMarkdownReport(_fileWatcher.State.CommanderName)
                    }, camelCase: true);
                }
                finally
                {
                    Interlocked.Exchange(ref _expeditionAnalyzeBusy, 0);
                }
            });

            app.MapPost("/api/session/reset", async (HttpContext context) =>
            {
                _fileWatcher.ResetSessionStats();
                await WriteJsonAsync(context, new { success = true });
            });

            app.MapGet("/api/journal/files", async (HttpContext context) =>
            {
                string folder = _configService.Current.JournalFolderPath;
                var files = new List<object>();
                if (Directory.Exists(folder))
                {
                    try
                    {
                        foreach (var entry in JournalArchiverService.EnumerateAllJournals(folder, includeArchives: true).Take(40))
                        {
                            string timeStr = entry.LastWriteUtc.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.InvariantCulture);
                            string label = entry.IsArchived
                                ? $"{entry.FileName} ({timeStr}) [ZIP]"
                                : $"{entry.FileName} ({timeStr})";
                            files.Add(new { name = entry.FileName, label, archived = entry.IsArchived });
                        }
                    }
                    catch
                    {
                    }
                }
                await WriteJsonAsync(context, new { success = true, files });
            });

            app.MapGet("/api/journal/events", async (HttpContext context) =>
            {
                string fileName = context.Request.Query["file"].ToString().Trim();
                string language = _configService.Current.InterfaceLanguage;
                if (string.IsNullOrWhiteSpace(fileName))
                {
                    var liveEvents = _fileWatcher.State.RecentEvents
                        .Select(entry => JournalTranslations.Present(entry, language))
                        .ToList();
                    await WriteJsonAsync(context, new { success = true, events = liveEvents });
                    return;
                }

                if (!JournalArchiverService.IsSafeFlatJournalFileName(fileName))
                {
                    context.Response.StatusCode = 400;
                    await WriteJsonAsync(context, new { success = false, message = "Invalid journal filename." });
                    return;
                }

                string folder = _configService.Current.JournalFolderPath;
                if (string.IsNullOrWhiteSpace(folder))
                {
                    context.Response.StatusCode = 404;
                    await WriteJsonAsync(context, new { success = false, message = "Journal folder unavailable." });
                    return;
                }

                var entrySource = JournalArchiverService.TryFindJournalByName(folder, fileName, includeArchives: true);
                if (entrySource is null)
                {
                    context.Response.StatusCode = 404;
                    await WriteJsonAsync(context, new { success = false, message = "Journal file not found." });
                    return;
                }

                var rawEntries = await Task.Run(() => EliteFileWatcherService.LoadHistoricalJournal(entrySource), context.RequestAborted);
                var entries = rawEntries
                    .Select(entry => JournalTranslations.Present(entry, language))
                    .ToList();
                await WriteJsonAsync(context, new { success = true, events = entries });
            });

            app.MapPost("/api/ship/integrity/reset", async (HttpContext context) =>
            {
                var integrity = ShipIntegrity;
                if (integrity is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false });
                    return;
                }

                var snap = integrity.MarkRepaired();
                await WriteJsonAsync(context, new { ok = true, shipIntegrity = snap }, camelCase: true);
            });

            app.MapPost("/api/ship/integrity/paint-guard", async (HttpContext context) =>
            {
                var integrity = ShipIntegrity;
                if (integrity is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false, success = false }, camelCase: true);
                    return;
                }

                bool? enabled = null;
                bool toggle = false;
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is not null && doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        if (doc.RootElement.TryGetProperty("toggle", out var tg) && tg.ValueKind == JsonValueKind.True)
                            toggle = true;
                        if (doc.RootElement.TryGetProperty("enabled", out var en) &&
                            (en.ValueKind == JsonValueKind.True || en.ValueKind == JsonValueKind.False))
                            enabled = en.GetBoolean();
                    }
                }

                bool nextProtect = toggle ? !integrity.Current.ProtectZeroPaintjob : (enabled ?? !integrity.Current.ProtectZeroPaintjob);
                var snap = integrity.SetProtectZeroPaintjob(nextProtect);
                OnBroadcastRequested();
                await WriteJsonAsync(context, new { ok = true, success = true, shipIntegrity = snap }, camelCase: true);
            });

            app.MapPost("/api/mining/reset", async (HttpContext context) =>
            {
                _fileWatcher.ResetMiningSession();
                await WriteJsonAsync(context, new { success = true });
            });

            app.MapGet("/api/mining/respawns", async (HttpContext context) =>
            {
                var privacy = _streamerPrivacy;
                bool hideLocation = privacy?.IsActiveForSurface("web") == true &&
                                    privacy.GetSettings().HideLocation;
                var snap = BuildWebAsteroidRespawnsSnapshot(_fileWatcher.State, privacy, hideLocation, _configService.Current.InterfaceLanguage);
                await WriteJsonAsync(context, new { success = true, respawns = snap }, camelCase: true);
            });

            app.MapPost("/api/mining/respawns", async (HttpContext context) =>
            {
                var svc = AsteroidRespawns;
                if (svc is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { success = false, message = "Asteroid respawn service unavailable." });
                    return;
                }

                string? action;
                string? id;
                string? ring;
                string? mineral;
                string? notes;
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { success = false, message = "Invalid JSON object payload." });
                        return;
                    }
                    action = JsonElementExtensions.GetStr(doc.RootElement, "action")?.Trim().ToLowerInvariant();
                    id = JsonElementExtensions.GetStr(doc.RootElement, "id");
                    ring = JsonElementExtensions.GetStr(doc.RootElement, "ring");
                    mineral = JsonElementExtensions.GetStr(doc.RootElement, "mineral");
                    notes = JsonElementExtensions.GetStr(doc.RootElement, "notes");
                }

                switch (action)
                {
                    case "mark-laser":
                        svc.MarkRingMined("laser", ring, mineral, notes);
                        break;
                    case "mark-core":
                        svc.MarkRingMined("core", ring, mineral, notes);
                        break;
                    case "delete":
                        svc.RemoveEntry(id);
                        break;
                    case "clear-ready":
                        svc.ClearReady();
                        break;
                    default:
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { success = false, message = "Unknown action. Expected mark-laser, mark-core, delete, or clear-ready." });
                        return;
                }

                var privacy = _streamerPrivacy;
                bool hideLocation = privacy?.IsActiveForSurface("web") == true &&
                                    privacy.GetSettings().HideLocation;
                var snap = BuildWebAsteroidRespawnsSnapshot(_fileWatcher.State, privacy, hideLocation, _configService.Current.InterfaceLanguage);
                OnBroadcastRequested();
                await WriteJsonAsync(context, new { success = true, respawns = snap }, camelCase: true);
            });

            app.MapPost("/api/ui/night-mode", async (HttpContext context) =>
            {
                bool toggle = false;
                string? mode = null;
                int? startHour = null;
                int? endHour = null;
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is not null)
                    {
                        var root = doc.RootElement;
                        if (root.TryGetProperty("toggle", out var tProp) && tProp.ValueKind == JsonValueKind.True)
                            toggle = true;
                        mode = JsonElementExtensions.GetStr(root, "mode");
                        startHour = JsonElementExtensions.GetInt(root, "startHour");
                        endHour = JsonElementExtensions.GetInt(root, "endHour");
                    }
                }

                NightModeSnapshot snap;
                lock (ConfigService.StateSyncRoot)
                {
                    var cfg = _configService.Current;
                    if (startHour is int sh)
                        cfg.NightModeStartHour = sh;
                    if (endHour is int eh)
                        cfg.NightModeEndHour = eh;
                    if (toggle)
                    {
                        bool currentlyActive = NightModeEvaluator.IsActive(cfg);
                        cfg.NightModeSetting = currentlyActive ? NightModeEvaluator.ModeOff : NightModeEvaluator.ModeOn;
                    }
                    else if (!string.IsNullOrWhiteSpace(mode))
                    {
                        cfg.NightModeSetting = NightModeEvaluator.NormalizeMode(mode);
                    }
                    snap = NightModeEvaluator.Evaluate(cfg);
                }

                _configService.Save();
                OnBroadcastRequested();
                await WriteJsonAsync(context, new { success = true, nightMode = snap }, camelCase: true);
            });

            app.MapPost("/api/mining/filter", async (HttpContext context) =>
            {
                string? targets;
                int? minPct;
                string? cores;
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { success = false, message = "Invalid JSON object payload." });
                        return;
                    }
                    targets = JsonElementExtensions.GetStr(doc.RootElement, "targets");
                    minPct = JsonElementExtensions.GetInt(doc.RootElement, "minPercent");
                    cores = JsonElementExtensions.GetStr(doc.RootElement, "cores");
                }

                string savedTargets;
                int savedMinPct;
                string savedCores;
                bool changed = false;
                lock (ConfigService.StateSyncRoot)
                {
                    var cfg = _configService.Current;
                    if (targets is not null)
                    {
                        string trimmedTargets = targets.Trim();
                        string nextTargets = trimmedTargets.Length > 256 ? trimmedTargets[..256] : trimmedTargets;
                        if (!string.Equals(cfg.MiningTargetMinerals, nextTargets, StringComparison.Ordinal))
                        {
                            cfg.MiningTargetMinerals = nextTargets;
                            changed = true;
                        }
                    }
                    if (minPct is int pctVal)
                    {
                        int clamped = Math.Clamp(pctVal, 1, 100);
                        if (cfg.MiningMinPercent != clamped)
                        {
                            cfg.MiningMinPercent = clamped;
                            changed = true;
                        }
                    }
                    if (cores is not null)
                    {
                        string trimmedCores = cores.Trim();
                        string nextCores = trimmedCores.Length > 256 ? trimmedCores[..256] : trimmedCores;
                        if (!string.Equals(cfg.MiningTargetCores, nextCores, StringComparison.Ordinal))
                        {
                            cfg.MiningTargetCores = nextCores;
                            changed = true;
                        }
                    }
                    savedTargets = cfg.MiningTargetMinerals;
                    savedMinPct = cfg.MiningMinPercent;
                    savedCores = cfg.MiningTargetCores;
                }

                if (changed)
                    _configService.Save();
                await WriteJsonAsync(context, new
                {
                    success = true,
                    targets = savedTargets,
                    minPercent = savedMinPct,
                    cores = savedCores
                });
            });

            app.MapPost("/api/materials/wishlist/toggle", async (HttpContext context) =>
            {
                string materialId;
                int target = 50;
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { success = false, message = "Invalid JSON object payload." });
                        return;
                    }
                    materialId = (JsonElementExtensions.GetStr(doc.RootElement, "materialId") ?? "").Trim();
                    if (JsonElementExtensions.GetInt(doc.RootElement, "target") is int parsed && parsed > 0)
                        target = parsed;
                }
                if (string.IsNullOrWhiteSpace(materialId) || materialId.Length > 80)
                {
                    context.Response.StatusCode = 400;
                    await WriteJsonAsync(context, new { success = false });
                    return;
                }

                target = Math.Clamp(target, 1, 300);
                var existingItem = _fileWatcher.State.MaterialsInventory.FirstOrDefault(m =>
                    string.Equals(m.Id, materialId, StringComparison.OrdinalIgnoreCase));
                lock (ConfigService.StateSyncRoot)
                {
                    var wishlist = _configService.Current.MaterialWishlist ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    if (wishlist.ContainsKey(materialId))
                    {
                        wishlist.Remove(materialId);
                    }
                    else if (wishlist.Count < 256)
                    {
                        int clamped = existingItem is not null ? Math.Min(target, existingItem.MaxCapacity) : target;
                        wishlist[materialId] = clamped;
                    }
                }
                _configService.Save();
                _fileWatcher.SyncMaterialsWishlist();
                await WriteJsonAsync(context, new { success = true });
            });

            app.MapPost("/api/deck/auto-context", async (HttpContext context) =>
            {
                bool? enabledOpt;
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is null || GetOptionalBool(doc.RootElement, "enabled") is not bool parsed)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { success = false, message = "Invalid JSON object payload." });
                        return;
                    }
                    enabledOpt = parsed;
                }
                bool enabled = enabledOpt.Value;
                bool changed;
                lock (ConfigService.StateSyncRoot)
                {
                    changed = _configService.Current.AutoContextDeck != enabled;
                    if (changed)
                        _configService.Current.AutoContextDeck = enabled;
                }
                if (changed)
                    _configService.Save();
                await WriteJsonAsync(context, new { success = true, enabled });
            });

            app.MapPost("/api/wishlist/update", async (HttpContext context) =>
            {
                string action;
                string blueprintId;
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { success = false, message = "Invalid JSON object payload." });
                        return;
                    }
                    action = (JsonElementExtensions.GetStr(doc.RootElement, "action") ?? "").Trim().ToLowerInvariant();
                    blueprintId = (JsonElementExtensions.GetStr(doc.RootElement, "blueprintId") ?? "").Trim();
                }

                bool wishlistChanged = false;
                List<string> wishlistSnapshot;
                lock (ConfigService.StateSyncRoot)
                {
                    _configService.Current.EngineeringWishlistBlueprints ??= new List<string>();
                    if (action == "clear")
                    {
                        _configService.Current.EngineeringWishlistBlueprints.Clear();
                        wishlistChanged = true;
                    }
                    else if (action == "add" && !string.IsNullOrWhiteSpace(blueprintId))
                    {
                        var match = EngineeringWishlistService.Catalog.FirstOrDefault(b =>
                            string.Equals(b.Id, blueprintId, StringComparison.OrdinalIgnoreCase));
                        if (match is not null)
                        {
                            if (!_configService.Current.EngineeringWishlistBlueprints.Contains(match.Id, StringComparer.OrdinalIgnoreCase))
                                _configService.Current.EngineeringWishlistBlueprints.Add(match.Id);
                            wishlistChanged = true;
                        }
                    }
                    wishlistSnapshot = _configService.Current.EngineeringWishlistBlueprints.ToList();
                }
                if (wishlistChanged)
                    _configService.Save();
                var rows = EngineeringWishlistService.Evaluate(wishlistSnapshot, _fileWatcher.State);
                await WriteJsonAsync(context, new { success = true, rows }, camelCase: true);
            });

            app.MapPost("/api/wishlist/shopping-trip", async (HttpContext context) =>
            {
                bool loadRoute = false;
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is not null)
                        loadRoute = GetOptionalBool(doc.RootElement, "loadRoute") == true;
                }

                List<string> blueprintIds;
                lock (ConfigService.StateSyncRoot)
                    blueprintIds = _configService.Current.EngineeringWishlistBlueprints?.ToList() ?? [];

                var plan = await EngineeringShoppingPlannerService.PlanShoppingTripAsync(
                    blueprintIds,
                    _fileWatcher.State,
                    _spanshSystemDataService,
                    context.RequestAborted);
                if (plan.Success && loadRoute && plan.Waypoints.Count > 0)
                    SetActiveSpanshRoute(plan.Waypoints);

                await WriteJsonAsync(context, plan, camelCase: true);
            });

            app.MapPost("/api/colonisation/raven-sync", async (HttpContext context) =>
            {
                if (_ravenColonial is null)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Raven Colonial service unavailable." }, camelCase: true);
                    return;
                }
                var (ok, msg) = await _ravenColonial.SyncProjectAsync(force: true, context.RequestAborted);
                await WriteJsonAsync(context, new { success = ok, message = msg, status = _ravenColonial.LastStatus }, camelCase: true);
            });

            app.MapGet("/api/ship/autonomy", async (HttpContext context) =>
            {
                var snap = ShipAutonomy?.Current ?? FuelAutonomySnapshot.Empty;
                await WriteJsonAsync(context, new { success = true, autonomy = snap }, camelCase: true);
            });

            app.MapGet("/api/ship/rebuy", async (HttpContext context) =>
            {
                var snap = RebuyAudit?.Current ?? RebuyAuditSnapshot.Empty;
                await WriteJsonAsync(context, new { success = true, rebuy = snap }, camelCase: true);
            });

            app.MapGet("/api/outfitting/compare", async (HttpContext context) =>
            {
                var snap = OutfittingComparator?.Current ?? OutfittingComparatorSnapshot.Empty;
                await WriteJsonAsync(context, new { success = true, compare = snap }, camelCase: true);
            });

            app.MapPost("/api/outfitting/target", async (HttpContext context) =>
            {
                if (OutfittingComparator is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { success = false, message = "Outfitting comparator unavailable." });
                    return;
                }

                if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } maxBody)
                    maxBody.MaxRequestBodySize = 36 * 1024;

                using var doc = await TryReadJsonBodyAsync(context);
                bool clear = doc is not null &&
                             doc.RootElement.TryGetProperty("clear", out var clearProp) &&
                             clearProp.ValueKind == JsonValueKind.True;
                if (clear)
                {
                    OutfittingComparator.ClearTargetBuild();
                    _ = BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = true, compare = OutfittingComparator.Current }, camelCase: true);
                    return;
                }

                string spec = doc is not null ? (JsonElementExtensions.GetStr(doc.RootElement, "spec") ?? "") : "";
                string name = doc is not null ? (JsonElementExtensions.GetStr(doc.RootElement, "name") ?? "") : "";
                bool ok = OutfittingComparator.ImportTargetBuild(spec, name, out string msg);
                if (!ok)
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                else
                    _ = BroadcastStateAsync();

                await WriteJsonAsync(context, new { success = ok, message = msg, compare = OutfittingComparator.Current }, camelCase: true);
            });

            app.MapGet("/api/community-goals", async (HttpContext context) =>
            {
                var s = _fileWatcher.State;
                var goals = s.CommunityGoals.Select(g =>
                {
                    var clone = g.Snapshot();
                    clone.ShipCargoCapacityHint = s.CargoCapacity;
                    return clone;
                }).ToArray();
                await WriteJsonAsync(context, new { success = true, cargoCapacity = s.CargoCapacity, goals }, camelCase: true);
            });

            app.MapGet("/api/career/trophies", async (HttpContext context) =>
            {
                if (Interlocked.CompareExchange(ref _trophiesAnalyzeBusy, 1, 0) != 0)
                {
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    await WriteJsonAsync(context, new { success = false, message = "Career trophies analysis already in progress." }, camelCase: true);
                    return;
                }
                try
                {
                    var snap = await ExpeditionAnalyticsService
                        .AnalyzeTrophiesAndHeatmapAsync(_configService.Current.JournalFolderPath, 300, context.RequestAborted, commanderFidFilter: CommanderProfiles?.ActiveFid)
                        .ConfigureAwait(false);
                    await WriteJsonAsync(context, new { success = true, trophies = snap }, camelCase: true);
                }
                finally
                {
                    Interlocked.Exchange(ref _trophiesAnalyzeBusy, 0);
                }
            });

            app.MapGet("/api/carrier/analytics", async (HttpContext context) =>
            {
                await WriteJsonAsync(context, new
                {
                    success = true,
                    upkeep = CarrierAnalytics?.UpkeepForecast ?? CarrierUpkeepForecastSnapshot.Empty,
                    marketMonitor = CarrierAnalytics?.MarketMonitor ?? CarrierMarketMonitorSnapshot.Empty
                }, camelCase: true);
            });

            app.MapPost("/api/carrier/arbitrage", async (HttpContext context) =>
            {
                if (CarrierAnalytics is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false }, camelCase: true);
                    return;
                }

                var (ok, msg) = await CarrierAnalytics.RefreshArbitrageAsync(context.RequestAborted).ConfigureAwait(false);
                await WriteJsonAsync(context, new
                {
                    ok,
                    message = msg,
                    upkeep = CarrierAnalytics.UpkeepForecast,
                    marketMonitor = CarrierAnalytics.MarketMonitor
                }, camelCase: true);
            });

            app.MapGet("/api/trade/smuggling-rares", async (HttpContext context) =>
            {
                await WriteJsonAsync(context, new
                {
                    success = true,
                    smugglingProtocol = SmugglingAndRareGoods?.CurrentSmugglingSnapshot ?? SmugglingProtocolSnapshot.Empty,
                    rareGoods = SmugglingAndRareGoods?.CurrentRareGoodsSnapshot ?? RareGoodsSnapshot.Empty
                }, camelCase: true);
            });

            app.MapPost("/api/trade/rares/clear", async (HttpContext context) =>
            {
                if (SmugglingAndRareGoods is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false }, camelCase: true);
                    return;
                }

                SmugglingAndRareGoods.ClearRareGoods();
                await WriteJsonAsync(context, new
                {
                    ok = true,
                    rareGoods = SmugglingAndRareGoods.CurrentRareGoodsSnapshot
                }, camelCase: true);
            });

            app.MapGet("/api/materials/cheatsheet", async (HttpContext context) =>
            {
                string q = context.Request.Query["q"].ToString();
                string category = context.Request.Query["category"].ToString();
                var items = MaterialFarmingCatalog.Search(q, category);
                await WriteJsonAsync(context, new
                {
                    success = true,
                    items
                }, camelCase: true);
            });

    }
}
