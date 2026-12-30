// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/WebServer/WebServerService.Endpoints.Operations.cs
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
                    var (_, _, hideLoc, _, hideTargets, hideCredits, _) = GetWebPrivacyFlags();
                    var stats = await ExpeditionAnalyticsService.AnalyzeFolderAsync(GetConfigJournalFolderPath(), maxFiles: 100, ct: context.RequestAborted, commanderFidFilter: CommanderProfiles?.ActiveFid);
                    string cmdr = hideTargets ? StreamerPrivacyService.MaskedCmdr : _fileWatcher.State.CommanderName;
                    var safeStats = hideCredits
                        ? stats with { TotalBountiesAndSalesCredits = 0 }
                        : stats;
                    string markdown = (hideLoc || hideCredits)
                        ? StreamerPrivacyService.RedactedTag
                        : stats.ToMarkdownReport(cmdr);
                    await WriteJsonAsync(context, new
                    {
                        success = true,
                        stats = safeStats,
                        markdown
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

            app.MapGet("/api/export/{dataset}.csv", async (HttpContext context, string dataset) =>
            {
                var (_, _, hideLoc, hideCarrier, _, hideCredits, _) = GetWebPrivacyFlags();
                var (ok, fileName, csv) = UniversalCsvExportService.TryExport(dataset, _fileWatcher.State, hideLoc, hideCarrier, hideCredits);
                if (!ok)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new
                    {
                        success = false,
                        error = "Unsupported export dataset.",
                        supported = UniversalCsvExportService.SupportedDatasets
                    }, camelCase: true).ConfigureAwait(false);
                    return;
                }
                context.Response.ContentType = "text/csv; charset=utf-8";
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
                await context.Response.WriteAsync(csv, System.Text.Encoding.UTF8, context.RequestAborted).ConfigureAwait(false);
            });

            app.MapGet("/api/journal/files", async (HttpContext context) =>
            {
                string folder = GetConfigJournalFolderPath();
                var files = await Task.Run(() =>
                {
                    var list = new List<object>();
                    if (Directory.Exists(folder))
                    {
                        try
                        {
                            foreach (var entry in JournalArchiverService.EnumerateAllJournals(folder, includeArchives: true).Take(40))
                            {
                                context.RequestAborted.ThrowIfCancellationRequested();
                                string timeStr = entry.LastWriteUtc.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.InvariantCulture);
                                string label = entry.IsArchived
                                    ? $"{entry.FileName} ({timeStr}) [ZIP]"
                                    : $"{entry.FileName} ({timeStr})";
                                list.Add(new { name = entry.FileName, label, archived = entry.IsArchived });
                            }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch { }
                    }
                    return list;
                }, context.RequestAborted).ConfigureAwait(false);
                await WriteJsonAsync(context, new { success = true, files });
            });

            app.MapGet("/api/journal/events", async (HttpContext context) =>
            {
                string fileName = context.Request.Query["file"].ToString().Trim();
                string language = GetConfigInterfaceLanguage();
                var (privacySettings, privacyActive, hideLoc, hideCarrier, hideTargets, hideCredits, _) = GetWebPrivacyFlags();
                var rawState = _fileWatcher.State;
                if (string.IsNullOrWhiteSpace(fileName))
                {
                    var liveSource = privacyActive && _streamerPrivacy is not null
                        ? _streamerPrivacy.CreateSanitizedSnapshot(rawState, privacySettings, "web").RecentEvents
                        : rawState.RecentEvents;
                    var liveEvents = liveSource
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

                string folder = GetConfigJournalFolderPath();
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
                if (privacyActive && (hideLoc || hideCarrier || hideTargets || hideCredits))
                {
                    var redacted = rawEntries.Select(entry =>
                    {
                        var copy = entry.Snapshot();
                        if (hideLoc || hideCredits)
                        {
                            copy.Summary = StreamerPrivacyService.RedactedTag;
                            copy.SummaryKey = "";
                            copy.SummaryArguments = Array.Empty<object?>();
                        }
                        else
                        {
                            copy.Summary = StreamerPrivacyService.RedactFreeText(copy.Summary, rawState, privacySettings, "web");
                            if (copy.SummaryArguments is { Length: > 0 } args)
                            {
                                var argsCopy = new object?[args.Length];
                                for (int i = 0; i < args.Length; i++)
                                    argsCopy[i] = args[i] is string s ? StreamerPrivacyService.RedactFreeText(s, rawState, privacySettings, "web") : args[i];
                                copy.SummaryArguments = argsCopy;
                            }
                        }
                        return JournalTranslations.Present(copy, language);
                    }).ToList();
                    await WriteJsonAsync(context, new { success = true, events = redacted });
                    return;
                }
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

                var (ps, _, _, _, hideTargets, _, _) = GetWebPrivacyFlags();
                var snap = MaskShipIntegrity(integrity.MarkRepaired(), _fileWatcher.State, ps, hideTargets);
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
                var (isValidBody, doc) = await TryReadOptionalJsonBodyAsync(context);
                using (doc)
                {
                    if (!isValidBody)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { ok = false, success = false, message = "Invalid JSON object payload." }, camelCase: true);
                        return;
                    }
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
                var (ps, _, _, _, hideTargets, _, _) = GetWebPrivacyFlags();
                var snap = MaskShipIntegrity(integrity.SetProtectZeroPaintjob(nextProtect), _fileWatcher.State, ps, hideTargets);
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
                var (_, _, hideLocation, _, _, _, _) = GetWebPrivacyFlags();
                var snap = BuildWebAsteroidRespawnsSnapshot(_fileWatcher.State, _streamerPrivacy, hideLocation, GetConfigInterfaceLanguage());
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

                var (_, _, hideLocation, _, _, _, _) = GetWebPrivacyFlags();
                var snap = BuildWebAsteroidRespawnsSnapshot(_fileWatcher.State, _streamerPrivacy, hideLocation, GetConfigInterfaceLanguage());
                OnBroadcastRequested();
                await WriteJsonAsync(context, new { success = true, respawns = snap }, camelCase: true);
            });

            app.MapPost("/api/ui/night-mode", async (HttpContext context) =>
            {
                bool toggle = false;
                string? mode = null;
                int? startHour = null;
                int? endHour = null;
                var (isValidBody, doc) = await TryReadOptionalJsonBodyAsync(context);
                using (doc)
                {
                    if (!isValidBody)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { success = false, message = "Invalid JSON object payload." }, camelCase: true);
                        return;
                    }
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
                bool changed = false;
                lock (ConfigService.StateSyncRoot)
                {
                    var cfg = _configService.Current;
                    if (startHour is int sh)
                    {
                        int clamped = Math.Clamp(sh, 0, 23);
                        if (cfg.NightModeStartHour != clamped) { cfg.NightModeStartHour = clamped; changed = true; }
                    }
                    if (endHour is int eh)
                    {
                        int clamped = Math.Clamp(eh, 0, 23);
                        if (cfg.NightModeEndHour != clamped) { cfg.NightModeEndHour = clamped; changed = true; }
                    }
                    if (toggle)
                    {
                        bool currentlyActive = NightModeEvaluator.IsActive(cfg);
                        string nextMode = currentlyActive ? NightModeEvaluator.ModeOff : NightModeEvaluator.ModeOn;
                        if (!string.Equals(cfg.NightModeSetting, nextMode, StringComparison.Ordinal)) { cfg.NightModeSetting = nextMode; changed = true; }
                    }
                    else if (!string.IsNullOrWhiteSpace(mode))
                    {
                        string nextMode = NightModeEvaluator.NormalizeMode(mode);
                        if (!string.Equals(cfg.NightModeSetting, nextMode, StringComparison.Ordinal)) { cfg.NightModeSetting = nextMode; changed = true; }
                    }
                    snap = NightModeEvaluator.Evaluate(cfg);
                }

                if (changed)
                {
                    _configService.Save();
                    OnBroadcastRequested();
                }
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
                        string nextTargets = TruncateSafe(targets.Trim(), 256);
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
                        string nextCores = TruncateSafe(cores.Trim(), 256);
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
                        int clamped = existingItem is { MaxCapacity: > 0 } ? Math.Min(target, existingItem.MaxCapacity) : target;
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
                {
                    Interlocked.Increment(ref _deckConfigRevision);
                    _configService.Save();
                }
                var rows = EngineeringWishlistService.Evaluate(wishlistSnapshot, _fileWatcher.State);
                await WriteJsonAsync(context, new { success = true, rows }, camelCase: true);
            });

            app.MapPost("/api/wishlist/shopping-trip", async (HttpContext context) =>
            {
                bool loadRoute = false;
                var (isValidBody, doc) = await TryReadOptionalJsonBodyAsync(context);
                using (doc)
                {
                    if (!isValidBody)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { success = false, message = "Invalid JSON object payload." }, camelCase: true);
                        return;
                    }
                    if (doc is not null)
                        loadRoute = GetOptionalBool(doc.RootElement, "loadRoute") == true;
                }

                var (_, _, hideLoc, _, _, _, _) = GetWebPrivacyFlags();
                if (hideLoc)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Shopping trip hidden by Streamer Privacy mode." }, camelCase: true);
                    return;
                }

                List<string> blueprintIds;
                lock (ConfigService.StateSyncRoot)
                    blueprintIds = _configService.Current.EngineeringWishlistBlueprints?.ToList() ?? [];

                var plan = await EngineeringShoppingPlannerService.PlanShoppingTripAsync(
                    blueprintIds,
                    _fileWatcher.State,
                    _spanshSystemDataService,
                    context.RequestAborted,
                    language: GetConfigInterfaceLanguage());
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
                var (ravenPrivacy, ravenPrivacyActive, _, _, _, _, _) = GetWebPrivacyFlags();
                string safeMsg = ravenPrivacyActive ? StreamerPrivacyService.RedactFreeText(msg, _fileWatcher.State, ravenPrivacy, "web") : msg;
                string safeStatus = ravenPrivacyActive ? StreamerPrivacyService.RedactFreeText(_ravenColonial.LastStatus ?? "", _fileWatcher.State, ravenPrivacy, "web") : (_ravenColonial.LastStatus ?? "");
                await WriteJsonAsync(context, new { success = ok, message = safeMsg, status = safeStatus }, camelCase: true);
            });

            app.MapGet("/api/ship/autonomy", async (HttpContext context) =>
            {
                var snap = ShipAutonomy?.Current ?? FuelAutonomySnapshot.Empty;
                await WriteJsonAsync(context, new { success = true, autonomy = snap }, camelCase: true);
            });

            app.MapGet("/api/ship/rebuy", async (HttpContext context) =>
            {
                var (_, _, _, _, _, hideCredits, _) = GetWebPrivacyFlags();
                var snap = RebuyAudit?.GetSnapshot(hideCredits) ?? RebuyAuditSnapshot.Empty;
                await WriteJsonAsync(context, new { success = true, rebuy = snap }, camelCase: true);
            });

            app.MapGet("/api/outfitting/compare", async (HttpContext context) =>
            {
                var (_, _, hideLoc, _, _, _, _) = GetWebPrivacyFlags();
                var snap = OutfittingComparator?.GetSnapshot(hideLoc) ?? OutfittingComparatorSnapshot.Empty;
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

                var (isValidBody, doc) = await TryReadOptionalJsonBodyAsync(context);
                using (doc)
                {
                    if (!isValidBody || doc is null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { success = false, message = "Invalid JSON object payload." }, camelCase: true);
                        return;
                    }
                    bool clear = doc.RootElement.TryGetProperty("clear", out var clearProp) &&
                                 clearProp.ValueKind == JsonValueKind.True;
                    var (_, _, hideLocOut, _, _, _, _) = GetWebPrivacyFlags();
                    if (clear)
                    {
                        OutfittingComparator.ClearTargetBuild();
                        await WriteJsonAsync(context, new { success = true, compare = OutfittingComparator.GetSnapshot(hideLocOut) }, camelCase: true);
                        return;
                    }

                    string spec = JsonElementExtensions.GetStr(doc.RootElement, "spec") ?? "";
                    string name = JsonElementExtensions.GetStr(doc.RootElement, "name") ?? "";
                    bool ok = OutfittingComparator.ImportTargetBuild(spec, name, out string msg);
                    if (!ok)
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;

                    await WriteJsonAsync(context, new { success = ok, message = msg, compare = OutfittingComparator.GetSnapshot(hideLocOut) }, camelCase: true);
                }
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
                    var (_, _, hideLocTrophies, _, _, hideCreditsTrophies, _) = GetWebPrivacyFlags();
                    var snap = await ExpeditionAnalyticsService
                        .AnalyzeTrophiesAndHeatmapAsync(GetConfigJournalFolderPath(), 300, context.RequestAborted, commanderFidFilter: CommanderProfiles?.ActiveFid)
                        .ConfigureAwait(false);
                    var safeSnap = (hideLocTrophies || hideCreditsTrophies)
                        ? snap with
                        {
                            MostVisitedSystem = hideLocTrophies && !string.IsNullOrWhiteSpace(snap.MostVisitedSystem) ? StreamerPrivacyService.RedactedTag : snap.MostVisitedSystem,
                            FarthestSystemName = hideLocTrophies && !string.IsNullOrWhiteSpace(snap.FarthestSystemName) ? StreamerPrivacyService.RedactedTag : snap.FarthestSystemName,
                            MaxGravityBodyName = hideLocTrophies && !string.IsNullOrWhiteSpace(snap.MaxGravityBodyName) ? StreamerPrivacyService.RedactedTag : snap.MaxGravityBodyName,
                            LongestJumpSystem = hideLocTrophies && !string.IsNullOrWhiteSpace(snap.LongestJumpSystem) ? StreamerPrivacyService.RedactedTag : snap.LongestJumpSystem,
                            LargestSinglePayoutCredits = hideCreditsTrophies ? 0 : snap.LargestSinglePayoutCredits,
                            LargestPayoutSource = (hideCreditsTrophies || hideLocTrophies) && !string.IsNullOrWhiteSpace(snap.LargestPayoutSource) ? StreamerPrivacyService.RedactedTag : snap.LargestPayoutSource,
                            Trophies = snap.Trophies.Select(t =>
                            {
                                bool maskLoc = hideLocTrophies && !string.IsNullOrWhiteSpace(t.LocationDisplay);
                                bool maskCred = hideCreditsTrophies && (t.Key.Contains("payout", StringComparison.OrdinalIgnoreCase) || t.Key.Contains("credit", StringComparison.OrdinalIgnoreCase) || t.ValueDisplay.Contains("CR", StringComparison.OrdinalIgnoreCase));
                                return (maskLoc || maskCred)
                                    ? t with
                                    {
                                        ValueDisplay = maskCred ? StreamerPrivacyService.RedactedTag : t.ValueDisplay,
                                        LocationDisplay = maskLoc || maskCred ? StreamerPrivacyService.RedactedTag : t.LocationDisplay
                                    }
                                    : t;
                            }).ToList(),
                            HeatmapCells = hideLocTrophies ? Array.Empty<GalacticHeatmapCell>() : snap.HeatmapCells
                        }
                        : snap;
                    await WriteJsonAsync(context, new { success = true, trophies = safeSnap }, camelCase: true);
                }
                finally
                {
                    Interlocked.Exchange(ref _trophiesAnalyzeBusy, 0);
                }
            });

            app.MapGet("/api/carrier/analytics", async (HttpContext context) =>
            {
                var (_, _, hideLoc, hideCarrier, _, hideCredits, _) = GetWebPrivacyFlags();
                await WriteJsonAsync(context, new
                {
                    success = true,
                    upkeep = CarrierAnalytics?.GetUpkeepForecast(hideCredits, hideCarrier) ?? CarrierUpkeepForecastSnapshot.Empty,
                    marketMonitor = hideCarrier
                        ? CarrierMarketMonitorSnapshot.Empty
                        : (CarrierAnalytics?.GetMarketMonitor(hideLoc, hideCredits) ?? CarrierMarketMonitorSnapshot.Empty)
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
                var (privacySettings, privacyActive, hideLoc, hideCarrier, _, hideCredits, _) = GetWebPrivacyFlags();
                string safeMsg = privacyActive ? StreamerPrivacyService.RedactFreeText(msg, _fileWatcher.State, privacySettings, "web") : msg;
                await WriteJsonAsync(context, new
                {
                    ok,
                    message = safeMsg,
                    upkeep = CarrierAnalytics.GetUpkeepForecast(hideCredits, hideCarrier),
                    marketMonitor = hideCarrier
                        ? CarrierMarketMonitorSnapshot.Empty
                        : CarrierAnalytics.GetMarketMonitor(hideLoc, hideCredits)
                }, camelCase: true);
            });

            app.MapGet("/api/trade/smuggling-rares", async (HttpContext context) =>
            {
                var (_, _, hideLoc, _, _, _, _) = GetWebPrivacyFlags();
                await WriteJsonAsync(context, new
                {
                    success = true,
                    smugglingProtocol = SmugglingAndRareGoods?.GetSmugglingSnapshot(hideLoc) ?? SmugglingProtocolSnapshot.Empty,
                    rareGoods = SmugglingAndRareGoods?.GetRareGoodsSnapshot(hideLoc) ?? RareGoodsSnapshot.Empty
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
                var (_, _, hideLoc, _, _, _, _) = GetWebPrivacyFlags();
                await WriteJsonAsync(context, new
                {
                    ok = true,
                    rareGoods = SmugglingAndRareGoods.GetRareGoodsSnapshot(hideLoc)
                }, camelCase: true);
            });

            app.MapGet("/api/trade/rares/nearby", async (HttpContext context) =>
            {
                var (_, _, hideLoc, _, _, _, _) = GetWebPrivacyFlags();
                if (hideLoc)
                {
                    await WriteJsonAsync(
                        context,
                        new NearbyRareGoodsResponseDto(
                            Success: true,
                            Redacted: true,
                            UsingLivePosition: false,
                            ReferenceSystem: StreamerPrivacyService.RedactedTag,
                            TotalCatalogCount: RareGoodsFinderCatalog.Entries.Length,
                            Items: Array.Empty<NearbyRareGoodResult>()),
                        CoreJsonContext.Default.NearbyRareGoodsResponseDto);
                    return;
                }

                string q = context.Request.Query["q"].ToString().Trim();
                if (q.Length > 80)
                    q = q[..80];

                double maxLy = 150.0;
                if (double.TryParse(context.Request.Query["maxLy"].ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsedLy) &&
                    double.IsFinite(parsedLy) &&
                    parsedLy >= 0.0)
                {
                    maxLy = Math.Min(parsedLy, 50_000.0);
                }

                int maxLs = 5000;
                if (int.TryParse(context.Request.Query["maxLs"].ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsedLs) &&
                    parsedLs >= 0)
                {
                    maxLs = Math.Min(parsedLs, 10_000_000);
                }

                string largePadRaw = context.Request.Query["largePad"].ToString();
                bool requireLargePad = largePadRaw.Equals("true", StringComparison.OrdinalIgnoreCase) || largePadRaw == "1";

                string excludePermitRaw = context.Request.Query["excludePermit"].ToString();
                bool excludePermit = !(excludePermitRaw.Equals("false", StringComparison.OrdinalIgnoreCase) || excludePermitRaw == "0");

                string excludeIllegalRaw = context.Request.Query["excludeIllegal"].ToString();
                bool excludeIllegal = excludeIllegalRaw.Equals("true", StringComparison.OrdinalIgnoreCase) || excludeIllegalRaw == "1";

                int limit = 25;
                if (int.TryParse(context.Request.Query["limit"].ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsedLimit))
                    limit = Math.Clamp(parsedLimit, 1, 50);

                var st = _fileWatcher.State;
                bool hasLivePos = RareGoodsFinderCatalog.HasValidStarPos(st.StarPos);
                string refSys = hasLivePos && HttpClientHeaderDefaults.IsValidSystemName(st.CurrentSystem)
                    ? st.CurrentSystem.Trim()
                    : "Sol";

                var items = RareGoodsFinderCatalog.FindNearby(
                    st.StarPos,
                    maxDistanceLy: maxLy,
                    requireLargePad: requireLargePad,
                    maxArrivalLs: maxLs,
                    excludePermit: excludePermit,
                    excludeIllegal: excludeIllegal,
                    query: q,
                    limit: limit);

                await WriteJsonAsync(
                    context,
                    new NearbyRareGoodsResponseDto(
                        Success: true,
                        Redacted: false,
                        UsingLivePosition: hasLivePos,
                        ReferenceSystem: refSys,
                        TotalCatalogCount: RareGoodsFinderCatalog.Entries.Length,
                        Items: items),
                    CoreJsonContext.Default.NearbyRareGoodsResponseDto);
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
