// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/WebServer/WebServerService.Endpoints.Navigation.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: HTTP routes for Spansh, Ardent, DSSA, EDSM, BGS, planetary navigation, boxel, and route feeder.
//              
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using HUDnopy.Models;
using HUDnopy.Services.Integrations;

namespace HUDnopy.Services;

public partial class WebServerService
{
    private void MapNavigationAndSpanshEndpoints(WebApplication app)
    {
            app.MapGet("/api/spansh/nearest", async (HttpContext context) =>
            {
                var (_, _, hideLoc, _, _, _, _) = GetWebPrivacyFlags();
                if (hideLoc)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Hidden by Streamer Privacy mode.", results = Array.Empty<object>() }, camelCase: true);
                    return;
                }
                string serviceKey = context.Request.Query["service"].ToString();
                var st = _fileWatcher.State;
                var (ok, results, msg) = await _spanshSystemDataService.SearchNearestServicesAsync(serviceKey, st.CurrentSystem, st.StarPos, context.RequestAborted);
                await WriteJsonAsync(context, new { success = ok, message = msg, results }, camelCase: true);
            });

            app.MapGet("/api/spansh/bodies", async (HttpContext context) =>
            {
                var (_, _, hideLoc, _, _, _, _) = GetWebPrivacyFlags();
                if (hideLoc)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Hidden by Streamer Privacy mode.", results = Array.Empty<object>() }, camelCase: true);
                    return;
                }
                string query = context.Request.Query["query"].ToString();
                var st = _fileWatcher.State;
                var (ok, results, msg) = await _spanshSystemDataService.SearchBodiesAsync(query, st.CurrentSystem, st.StarPos, ct: context.RequestAborted);
                await WriteJsonAsync(context, new { success = ok, message = msg, results }, camelCase: true);
            });

            app.MapGet("/api/spansh/carriers", async (HttpContext context) =>
            {
                var (_, _, hideLoc, _, _, _, _) = GetWebPrivacyFlags();
                if (hideLoc)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Hidden by Streamer Privacy mode.", results = Array.Empty<object>() }, camelCase: true);
                    return;
                }
                string service = context.Request.Query["service"].ToString();
                var st = _fileWatcher.State;
                var (ok, results, msg) = await _spanshSystemDataService.SearchFleetCarriersAsync(service, st.CurrentSystem, st.StarPos, ct: context.RequestAborted);
                await WriteJsonAsync(context, new { success = ok, message = msg, results }, camelCase: true);
            });

            app.MapGet("/api/spansh/factions", async (HttpContext context) =>
            {
                if (SpanshFactionsDump is null || !ReadConfigLocked(static c => c.EnableSpanshFactionsDump))
                {
                    await WriteJsonAsync(context, new
                    {
                        success = false,
                        message = "Spansh factions dump is disabled in Settings.",
                        status = SpanshFactionsDump?.GetStatus(),
                        results = Array.Empty<object>()
                    }, camelCase: true);
                    return;
                }
                string query = context.Request.Query["q"].ToString();
                var rawResults = SpanshFactionsDump.SearchFactions(query, 25);
                var results = rawResults.Select(static r => new
                {
                    r.Name,
                    r.Allegiance,
                    r.Government,
                    r.SystemCount,
                    r.ControlledCount,
                    r.TopSystemsDisplay
                }).ToArray();
                var status = SpanshFactionsDump.GetStatus();
                await WriteJsonAsync(context, new
                {
                    success = true,
                    message = $"Found {results.Length}",
                    status,
                    results
                }, camelCase: true);
            });

            app.MapGet("/api/ardent/market", async (HttpContext context) =>
            {
                if (_ardentMarket is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { success = false, message = "Ardent Market service unavailable.", offers = Array.Empty<object>() }, camelCase: true);
                    return;
                }
                var (_, _, hideLocArdent, _, _, _, _) = GetWebPrivacyFlags();
                if (hideLocArdent)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Hidden by Streamer Privacy mode.", offers = Array.Empty<object>() }, camelCase: true);
                    return;
                }
                string commodity = context.Request.Query["commodity"].ToString();
                string mode = context.Request.Query["mode"].ToString();
                int minDemand = int.TryParse(context.Request.Query["minDemand"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedMin)
                    ? Math.Clamp(parsedMin, 0, 100000)
                    : 0;
                var (ok, offers, msg) = await _ardentMarket.SearchCommodityAsync(
                    commodity,
                    string.IsNullOrWhiteSpace(mode) ? "sell" : mode,
                    ct: context.RequestAborted,
                    minDemand: minDemand);
                await WriteJsonAsync(context, new { success = ok, message = msg, offers }, camelCase: true);
            });

            app.MapGet("/api/dssa/nearest", async (HttpContext context) =>
            {
                if (_edastroCanonn is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { success = false, message = "EDAstro DSSA service unavailable.", carriers = Array.Empty<object>() }, camelCase: true);
                    return;
                }
                var (_, _, hideLocDssa, _, _, _, _) = GetWebPrivacyFlags();
                if (hideLocDssa)
                {
                    await WriteJsonAsync(context, new { success = true, message = "Hidden by Streamer Privacy mode.", carriers = Array.Empty<object>() }, camelCase: true);
                    return;
                }
                var (ok, carriers, msg) = await _edastroCanonn.GetNearestDssaCarriersAsync(ct: context.RequestAborted);
                await WriteJsonAsync(context, new { success = ok, message = msg, carriers }, camelCase: true);
            });

            app.MapPost("/api/bgs/refresh", async (HttpContext context) =>
            {
                if (_eliteBgsWatchlist is null)
                {
                    await WriteJsonAsync(context, new { success = false, message = "EliteBGS Watchlist unavailable." });
                    return;
                }
                var (ok, items, msg) = await _eliteBgsWatchlist.RefreshAsync(context.RequestAborted);
                await WriteJsonAsync(context, new { success = ok, message = msg, count = items.Count });
            });

            app.MapPost("/api/services/refresh", async (HttpContext context) =>
            {
                if (Interlocked.CompareExchange(ref _servicesRefreshBusy, 1, 0) != 0)
                {
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    await WriteJsonAsync(context, new { success = false, busy = true, message = "External services sync already in progress." });
                    return;
                }
                try
                {
                    bool enableCapi, enableBgs, enableEdsm, enableInara, enableDssa, enableDiscord;
                    string inaraKey, lang;
                    lock (ConfigService.StateSyncRoot)
                    {
                        var cfg = _configService.Current;
                        enableCapi = cfg.EnableFrontierCapi;
                        enableBgs = cfg.EnableEliteBgsWatchlist;
                        enableEdsm = cfg.EnableEdsmSync;
                        enableInara = cfg.EnableInaraSync;
                        enableDssa = cfg.EnableEdastroDssa;
                        enableDiscord = cfg.EnableDiscord;
                        inaraKey = cfg.InaraApiKey ?? "";
                        lang = cfg.InterfaceLanguage;
                    }
                    var s = _fileWatcher.State;
                    var ct = context.RequestAborted;
                    var tasks = new List<Task>();

                    if (enableCapi && _frontierCapi is not null && _frontierCapi.IsConnected)
                        tasks.Add(_frontierCapi.SyncAllAsync(includeDockedEndpoints: s.Docked, ct: ct));

                    if (enableBgs && _eliteBgsWatchlist is not null)
                        tasks.Add(_eliteBgsWatchlist.RefreshAsync(ct));

                    var (hideLocRef, hideCarrierRef, hideCmdrRef, hideCreditsRef) = CommunitySyncHelpers.CaptureGlobalPrivacyFlags(_configService);
                    bool pauseEdsmRef = hideLocRef || hideCarrierRef || hideCmdrRef;
                    bool pauseInaraRef = hideLocRef || hideCarrierRef || hideCmdrRef || hideCreditsRef;

                    if (enableEdsm && !pauseEdsmRef && _communitySync is not null && !string.IsNullOrWhiteSpace(s.CurrentSystem) && s.CurrentSystem != "---")
                    {
                        tasks.Add(_communitySync.FetchEdsmDiscoveryAndFactionsAsync(s.CurrentSystem, ct));
                        tasks.Add(_communitySync.FetchEdsmSystemIntelAsync(s.CurrentSystem, ct));
                    }

                    if (enableInara && !pauseInaraRef && _communitySync is not null)
                    {
                        tasks.Add(_communitySync.FetchInaraCommanderProfileAsync(ct: ct));
                        if (s.CommunityGoals.Count == 0)
                            tasks.Add(_communitySync.FetchInaraCommunityGoalsAsync(ct));
                        if (!string.IsNullOrWhiteSpace(inaraKey))
                            tasks.Add(_communitySync.SyncCommanderAsync(ct));
                    }

                    if (enableDssa && !hideLocRef && _edastroCanonn is not null)
                        tasks.Add(_edastroCanonn.GetNearestDssaCarriersAsync(s.StarPos, ct: ct));

                    if (enableDiscord && _discord is not null)
                        tasks.Add(_discord.RefreshPresenceAsync(ct));

                    tasks.Add(_galnetService.RefreshAsync(lang, ct));

                    if (tasks.Count > 0)
                    {
                        try { await Task.WhenAll(tasks); } catch { }
                    }
                    if (context.RequestAborted.IsCancellationRequested)
                        return;

                    int failedCount = 0;
                    foreach (var t in tasks)
                    {
                        if (t.IsFaulted)
                        {
                            failedCount++;
                            AppDiagnosticsLogger.Warn("WebServer", $"External service refresh task failed: {t.Exception?.GetBaseException().Message}");
                        }
                        else if (t.IsCanceled)
                        {
                            failedCount++;
                        }
                    }
                    SetStatusBarMessage(
                        failedCount == 0 ? "✓ External services synced." : $"⚠ External services synced ({failedCount} failed).",
                        notifyDesktop: true);
                    OnBroadcastRequested();
                    await WriteJsonAsync(context, new { success = failedCount == 0, failedCount });
                }
                finally
                {
                    Interlocked.Exchange(ref _servicesRefreshBusy, 0);
                }
            });

            app.MapGet("/api/edsm/intel", async (HttpContext context) =>
            {
                if (_communitySync is null || !ReadConfigLocked(static c => c.EnableEdsmSync))
                {
                    await WriteJsonAsync(context, new { success = false, message = "EDSM integration is disabled." });
                    return;
                }
                var (_, _, hideLocEdsm, _, _, _, _) = GetWebPrivacyFlags();
                if (hideLocEdsm)
                {
                    await WriteJsonAsync(context, new { success = true, intel = (object?)null }, camelCase: true);
                    return;
                }
                string sys = _fileWatcher.State.CurrentSystem;
                var intel = await _communitySync.FetchEdsmSystemIntelAsync(sys, context.RequestAborted);
                await WriteJsonAsync(context, new { success = intel is not null, intel }, camelCase: true);
            });

            app.MapGet("/api/route/system-intel", async (HttpContext context) =>
            {
                var (psIntel, privacyActiveIntel, hideLocIntel, _, _, _, _) = GetWebPrivacyFlags();
                if (hideLocIntel)
                {
                    await WriteJsonAsync(context, new { success = true, system = StreamerPrivacyService.RedactedTag, fields = Array.Empty<object>(), sources = Array.Empty<string>() });
                    return;
                }
                string systemName = context.Request.Query["system"].ToString().Trim();
                if (string.IsNullOrWhiteSpace(systemName))
                {
                    await WriteJsonAsync(context, new { success = false, fields = Array.Empty<object>(), sources = new[] { "NavRoute.json" } });
                    return;
                }

                var safeStateIntel = privacyActiveIntel && _streamerPrivacy is not null
                    ? _streamerPrivacy.CreateSanitizedSnapshot(_fileWatcher.State, psIntel, "web")
                    : _fileWatcher.State;
                var (localFields, allSources) = UnifiedDataMerger.BuildRouteSystemLocalFields(
                    systemName,
                    safeStateIntel,
                    _configService.Current,
                    spanshRoute: Volatile.Read(ref _activeSpanshRoute),
                    language: GetConfigInterfaceLanguage());

                var spanshTask = _spanshSystemDataService.LookupRouteSystemSpanshAsync(systemName, context.RequestAborted);
                var edsmTask = _communitySync is not null
                    ? _communitySync.LookupRouteSystemEdsmAsync(systemName, context.RequestAborted)
                    : Task.FromResult<RouteSystemEdsmSummary?>(null);

                await Task.WhenAll(spanshTask, edsmTask);
                var (remoteFields, remoteSources) = UnifiedDataMerger.MergeRouteSystemRemoteFields(spanshTask.Result, edsmTask.Result, GetConfigInterfaceLanguage());

                foreach (var src in remoteSources)
                {
                    if (!allSources.Contains(src, StringComparer.OrdinalIgnoreCase))
                        allSources.Add(src);
                }

                var combined = localFields.Concat(remoteFields)
                    .Select(static f => new { label = f.Label, value = f.Value })
                    .ToArray();

                await WriteJsonAsync(context, new
                {
                    success = true,
                    system = systemName,
                    fields = combined,
                    sources = allSources
                });
            });

            app.MapPost("/api/system-note", async (HttpContext context) =>
            {
                string note;
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { success = false, message = "Invalid JSON object payload." });
                        return;
                    }
                    note = JsonElementExtensions.GetStr(doc.RootElement, "note") ?? "";
                }

                string sys = _fileWatcher.State.CurrentSystem;
                if (string.IsNullOrWhiteSpace(sys) || sys == "---")
                {
                    await WriteJsonAsync(context, new { success = false, message = "No active star system." });
                    return;
                }
                string trimmedNote = TruncateSafe(note.Trim(), 1000);
                bool edsmEnabled;
                lock (ConfigService.StateSyncRoot)
                {
                    edsmEnabled = _configService.Current.EnableEdsmSync;
                    _configService.Current.SystemNotes ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (string.IsNullOrWhiteSpace(trimmedNote))
                        _configService.Current.SystemNotes.Remove(sys);
                    else
                        _configService.Current.SystemNotes[sys] = trimmedNote;
                }
                _configService.Save();
                _fileWatcher.SyncCurrentSystemNote();
                if (_communitySync is not null && edsmEnabled && !CommunitySyncHelpers.IsGlobalEddnOrEdsmPaused(_configService))
                {
                    string syncSys = sys;
                    string syncNote = trimmedNote;
                    _ = Task.Run(async () =>
                    {
                        try { await _communitySync.SetEdsmSystemCommentAsync(syncSys, syncNote).ConfigureAwait(false); }
                        catch (Exception ex) { AppDiagnosticsLogger.Warn("WebServer", $"EDSM system comment sync failed: {ex.Message}"); }
                    });
                }
                var (_, _, hideLocNote, _, _, _, _) = GetWebPrivacyFlags();
                await WriteJsonAsync(context, new { success = true, system = hideLocNote ? StreamerPrivacyService.RedactedTag : sys });
            });

            app.MapGet("/api/spansh/route", async (HttpContext context) =>
            {
                var (_, _, hideLocRoute, _, _, _, _) = GetWebPrivacyFlags();
                if (hideLocRoute)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Hidden by Streamer Privacy mode.", waypoints = Array.Empty<object>() }, camelCase: true);
                    return;
                }
                string mode = context.Request.Query["mode"].ToString();
                string toSys = context.Request.Query["to"].ToString();
                double range = double.TryParse(context.Request.Query["range"].ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double r) && double.IsFinite(r) ? r : 50;
                var st = _fileWatcher.State;
                long usedMass = st.Carrier is { Capacity: > 0, FreeSpace: >= 0 } fc ? Math.Max(0, fc.Capacity.Value - fc.FreeSpace.Value) : 0;
                var (ok, waypoints, msg) = await _spanshSystemDataService.PlotSpanshRouteAsync(string.IsNullOrWhiteSpace(mode) ? "neutron" : mode, st.CurrentSystem, toSys, range, usedMass, context.RequestAborted);
                if (ok && waypoints.Count > 0)
                    SetActiveSpanshRoute(waypoints);
                await WriteJsonAsync(context, new { success = ok, message = msg, waypoints }, camelCase: true);
            });

            app.MapGet("/api/spansh/item", async (HttpContext context) =>
            {
                var (_, _, hideLocItem, _, _, _, _) = GetWebPrivacyFlags();
                if (hideLocItem)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Hidden by Streamer Privacy mode.", results = Array.Empty<object>() }, camelCase: true);
                    return;
                }
                string query = context.Request.Query["query"].ToString();
                bool isShip = string.Equals(context.Request.Query["isShip"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
                bool lyr = string.Equals(context.Request.Query["lyr"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
                var st = _fileWatcher.State;
                var (ok, results, msg) = await _spanshSystemDataService.SearchShipOrModuleAsync(query, isShip, lyr, st.CurrentSystem, st.StarPos, context.RequestAborted);
                await WriteJsonAsync(context, new { success = ok, message = msg, results }, camelCase: true);
            });

            app.MapGet("/api/spansh/trade", async (HttpContext context) =>
            {
                var (_, _, hideLocTrade, _, _, _, _) = GetWebPrivacyFlags();
                if (hideLocTrade)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Hidden by Streamer Privacy mode.", hops = Array.Empty<object>() }, camelCase: true);
                    return;
                }
                var st = _fileWatcher.State;
                var (ok, hops, msg) = await _spanshSystemDataService.PlotTradeRouteAsync(st.CurrentSystem, st.StationName, st.CargoCapacity, st.Credits, 30, st.CargoCapacity >= 200, context.RequestAborted);
                await WriteJsonAsync(context, new { success = ok, message = msg, hops }, camelCase: true);
            });

            app.MapGet("/api/spansh/mining", async (HttpContext context) =>
            {
                var (_, _, hideLocMine, _, _, _, _) = GetWebPrivacyFlags();
                if (hideLocMine)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Hidden by Streamer Privacy mode.", results = Array.Empty<object>() }, camelCase: true);
                    return;
                }
                string mineral = context.Request.Query["mineral"].ToString();
                var st = _fileWatcher.State;
                var (ok, results, msg) = await _spanshSystemDataService.SearchMiningRingsAsync(string.IsNullOrWhiteSpace(mineral) ? "Platinum" : mineral, st.CurrentSystem, st.StarPos, context.RequestAborted);
                await WriteJsonAsync(context, new { success = ok, message = msg, results }, camelCase: true);
            });

            app.MapGet("/api/spansh/colonisation", async (HttpContext context) =>
            {
                var (_, _, hideLocCol, _, _, _, _) = GetWebPrivacyFlags();
                if (hideLocCol)
                {
                    await WriteJsonAsync(context, new { success = false, commodity = "", message = "Hidden by Streamer Privacy mode.", results = Array.Empty<object>() }, camelCase: true);
                    return;
                }
                string commodity = context.Request.Query["commodity"].ToString();
                var st = _fileWatcher.State;
                long minSupply = 100;
                if (string.IsNullOrWhiteSpace(commodity))
                {
                    var nextRes = st.Colonisation.Resources.FirstOrDefault(static x => x.RequiredAmount > x.ProvidedAmount);
                    if (nextRes is not null)
                    {
                        commodity = nextRes.DisplayName;
                        minSupply = Math.Min(Math.Max(1, nextRes.RequiredAmount - nextRes.ProvidedAmount), 500);
                    }
                }
                var (ok, results, msg) = await _spanshSystemDataService.SearchCommoditySupplierAsync(commodity, minSupply, true, st.CurrentSystem, st.StarPos, context.RequestAborted);
                await WriteJsonAsync(context, new { success = ok, commodity, message = msg, results }, camelCase: true);
            });

            app.MapPost("/api/surface/bookmarks", async (HttpContext context) =>
            {
                string action;
                string label;
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { success = false, message = "Invalid JSON object payload." });
                        return;
                    }
                    action = JsonElementExtensions.GetStr(doc.RootElement, "action") ?? "add";
                    label = (JsonElementExtensions.GetStr(doc.RootElement, "label") ?? "").Trim();
                }

                label = TruncateSafe(label, 120);

                var st = _fileWatcher.State;
                List<SurfaceBookmarkItem> bookmarksSnapshot;
                if (action.Equals("delete", StringComparison.OrdinalIgnoreCase))
                {
                    int removedCount;
                    lock (ConfigService.StateSyncRoot)
                    {
                        _configService.Current.SurfaceBookmarks ??= new List<SurfaceBookmarkItem>();
                        removedCount = _configService.Current.SurfaceBookmarks.RemoveAll(b => string.Equals(b.Label, label, StringComparison.OrdinalIgnoreCase));
                        bookmarksSnapshot = _configService.Current.SurfaceBookmarks.ToList();
                    }
                    if (removedCount > 0)
                    {
                        Interlocked.Increment(ref _deckConfigRevision);
                        _configService.Save();
                    }
                    var (_, _, hideLocDel, _, _, _, _) = GetWebPrivacyFlags();
                    await WriteJsonAsync(context, new { success = true, bookmarks = hideLocDel ? new List<SurfaceBookmarkItem>() : bookmarksSnapshot }, camelCase: true);
                    return;
                }

                if (!st.HasLatLong || !double.IsFinite(st.Latitude) || !double.IsFinite(st.Longitude))
                {
                    await WriteJsonAsync(context, new { success = false, message = "No active planetary coordinates." });
                    return;
                }
                string fallbackLabel = string.IsNullOrWhiteSpace(st.BodyName) ? st.CurrentSystem : st.BodyName;
                lock (ConfigService.StateSyncRoot)
                {
                    _configService.Current.SurfaceBookmarks ??= new List<SurfaceBookmarkItem>();
                    if (_configService.Current.SurfaceBookmarks.Count >= 200)
                        _configService.Current.SurfaceBookmarks.RemoveRange(199, _configService.Current.SurfaceBookmarks.Count - 199);
                    _configService.Current.SurfaceBookmarks.Insert(0, new SurfaceBookmarkItem
                    {
                        SystemName = st.CurrentSystem,
                        BodyName = st.BodyName,
                        Label = string.IsNullOrWhiteSpace(label) ? fallbackLabel : label,
                        Latitude = Math.Round(st.Latitude, 4),
                        Longitude = Math.Round(st.Longitude, 4),
                        CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                    });
                    bookmarksSnapshot = _configService.Current.SurfaceBookmarks.ToList();
                }
                Interlocked.Increment(ref _deckConfigRevision);
                _configService.Save();
                var (_, _, hideLocAdd, _, _, _, _) = GetWebPrivacyFlags();
                await WriteJsonAsync(context, new { success = true, bookmarks = hideLocAdd ? new List<SurfaceBookmarkItem>() : bookmarksSnapshot }, camelCase: true);
            });

            app.MapGet("/api/exploration/boxel", async (HttpContext context) =>
            {
                var (_, _, hideLocBoxel, _, _, _, _) = GetWebPrivacyFlags();
                if (hideLocBoxel)
                {
                    await WriteJsonAsync(context, new { success = false, boxel = (object?)null }, camelCase: true);
                    return;
                }
                var st = _fileWatcher.State;
                var view = BuildBoxelWebView(st);
                await WriteJsonAsync(context, new { success = view is not null, boxel = view }, camelCase: true);
            });

            app.MapPost("/api/exploration/boxel-check", async (HttpContext context) =>
            {
                var (_, _, hideLocBoxelChk, _, _, _, _) = GetWebPrivacyFlags();
                if (hideLocBoxelChk)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Hidden by Streamer Privacy mode.", candidates = Array.Empty<object>() }, camelCase: true);
                    return;
                }
                var st = _fileWatcher.State;
                if (!_spanshSystemDataService.IsEnabled)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Spansh is disabled.", candidates = Array.Empty<object>() }, camelCase: true);
                    return;
                }
                if (!BoxelSurveyService.TryParseProceduralSystem(st.CurrentSystem, out var info) || info is null)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Current system is not procedural.", candidates = Array.Empty<object>() }, camelCase: true);
                    return;
                }
                if (Interlocked.CompareExchange(ref _boxelCheckBusy, 1, 0) != 0)
                {
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    await WriteJsonAsync(context, new { success = false, message = "Boxel check already in progress.", candidates = Array.Empty<object>() }, camelCase: true);
                    return;
                }
                try
                {
                    string journalFolder = GetConfigJournalFolderPath();
                    var visited = await Task.Run(
                        () => BoxelSurveyService.CollectVisitedSystemsInBoxel(journalFolder, info.BoxelPrefix, st),
                        context.RequestAborted).ConfigureAwait(false);
                    var (pre, _) = BoxelSurveyService.BuildCandidates(info, visited, count: 12);
                    var toCheck = pre.Where(static c => !c.IsCurrent && !c.VisitedLocally).Select(static c => c.SystemName).Take(5).ToArray();
                    var extKnown = await BoxelSurveyService.CheckKnownSystemsSpanshAsync(toCheck, _spanshSystemDataService, context.RequestAborted);
                    var (candidates, next) = BoxelSurveyService.BuildCandidates(info, visited, count: 12, extKnown);
                    await WriteJsonAsync(context, new
                    {
                        success = true,
                        nextCandidate = next,
                        candidates = candidates.Select(static c => new
                        {
                            systemName = c.SystemName,
                            index = c.Index,
                            isCurrent = c.IsCurrent,
                            visitedLocally = c.VisitedLocally,
                            knownExternally = c.KnownExternally,
                            statusBadge = c.StatusBadge
                        }).ToArray()
                    }, camelCase: true);
                }
                finally
                {
                    Interlocked.Exchange(ref _boxelCheckBusy, 0);
                }
            });

            app.MapGet("/api/surface/tactical-sites", async (HttpContext context) =>
            {
                await WriteJsonAsync(context, new
                {
                    success = true,
                    recommendedId = SurfaceSiteTacticalCatalog.RecommendSiteId(_fileWatcher.State),
                    sites = SurfaceSiteTacticalCatalog.All
                }, camelCase: true);
            });

            app.MapPost("/api/surface/target", async (HttpContext context) =>
            {
                if (PlanetaryNav is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false }, camelCase: true);
                    return;
                }

                using var doc = await TryReadJsonBodyAsync(context);
                if (doc is null)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { ok = false, message = "Invalid JSON payload." }, camelCase: true);
                    return;
                }

                var (_, _, hideLocTarget, _, _, _, _) = GetWebPrivacyFlags();
                bool clear = doc.RootElement.TryGetProperty("clear", out var clearProp) && clearProp.ValueKind == JsonValueKind.True;
                if (clear)
                {
                    PlanetaryNav.ClearTarget();
                    await WriteJsonAsync(context, new { ok = true, planetaryNav = hideLocTarget ? PlanetaryNavigationSnapshot.Empty : PlanetaryNav.Current }, camelCase: true);
                    return;
                }

                double? lat = JsonElementExtensions.GetDouble(doc.RootElement, "latitude");
                double? lon = JsonElementExtensions.GetDouble(doc.RootElement, "longitude");
                string label = JsonElementExtensions.GetStr(doc.RootElement, "label") ?? "";
                if (lat is null || lon is null)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { ok = false, message = "Missing numeric latitude/longitude." }, camelCase: true);
                    return;
                }

                var (ok, msg) = PlanetaryNav.SetTarget(lat.Value, lon.Value, label);
                if (!ok)
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(context, new { ok, message = ok && hideLocTarget ? "Target updated." : msg, planetaryNav = hideLocTarget ? PlanetaryNavigationSnapshot.Empty : PlanetaryNav.Current }, camelCase: true);
            });

            app.MapPost("/api/surface/options", async (HttpContext context) =>
            {
                if (PlanetaryNav is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false }, camelCase: true);
                    return;
                }

                var (isValidBody, doc) = await TryReadOptionalJsonBodyAsync(context);
                using (doc)
                {
                    if (!isValidBody)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { ok = false, message = "Invalid JSON payload." }, camelCase: true);
                        return;
                    }
                    if (doc is not null)
                    {
                        lock (ConfigService.StateSyncRoot)
                        {
                            if (doc.RootElement.TryGetProperty("voiceGuidance", out var vg) && vg.ValueKind is JsonValueKind.True or JsonValueKind.False)
                                _configService.Current.EnableSurfaceVoiceGuidance = vg.ValueKind == JsonValueKind.True;
                            if (doc.RootElement.TryGetProperty("glideAudio", out var ga) && ga.ValueKind is JsonValueKind.True or JsonValueKind.False)
                                _configService.Current.EnableGlideHelperAudio = ga.ValueKind == JsonValueKind.True;
                        }
                        _configService.Save();
                        PlanetaryNav.RefreshConfig();
                    }
                }

                var (_, _, hideLocOpt, _, _, _, _) = GetWebPrivacyFlags();
                await WriteJsonAsync(context, new { ok = true, planetaryNav = hideLocOpt ? PlanetaryNavigationSnapshot.Empty : PlanetaryNav.Current }, camelCase: true);
            });

            app.MapGet("/api/route-feeder/state", async (HttpContext context) =>
            {
                var (_, _, hideLocRf, _, _, _, _) = GetWebPrivacyFlags();
                var snap = hideLocRf ? RouteFeederSnapshot.Empty : (RouteFeeder?.Current ?? RouteFeederSnapshot.Empty);
                await WriteJsonAsync(context, new { success = true, routeFeeder = snap }, camelCase: true);
            });

            app.MapPost("/api/route-feeder/import", async (HttpContext context) =>
            {
                if (RouteFeeder is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false }, camelCase: true);
                    return;
                }

                var bodyFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (bodyFeature is { IsReadOnly: false })
                    bodyFeature.MaxRequestBodySize = 2 * 1024 * 1024;

                var (isValidBody, doc) = await TryReadOptionalJsonBodyAsync(context);
                string text;
                string source;
                using (doc)
                {
                    if (!isValidBody || doc is null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { ok = false, message = "Invalid JSON payload." }, camelCase: true);
                        return;
                    }
                    text = JsonElementExtensions.GetStr(doc.RootElement, "text") ?? "";
                    if (text.Length > 1_500_000)
                        text = text[..1_500_000];
                    source = JsonElementExtensions.GetStr(doc.RootElement, "sourceName") ?? "Web Clipboard";
                }
                var (ok, msg, snap) = RouteFeeder.ImportRouteText(text, source);
                var (_, _, hideLocImp, _, _, _, _) = GetWebPrivacyFlags();
                await WriteJsonAsync(context, new { ok, message = ok && hideLocImp ? "Route imported." : msg, routeFeeder = hideLocImp ? RouteFeederSnapshot.Empty : snap }, camelCase: true);
            });

            app.MapPost("/api/route-feeder/action", async (HttpContext context) =>
            {
                if (RouteFeeder is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false }, camelCase: true);
                    return;
                }

                var (isValidBody, doc) = await TryReadOptionalJsonBodyAsync(context);
                string action;
                bool? optEnabled = null;
                using (doc)
                {
                    if (!isValidBody)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { ok = false, message = "Invalid JSON payload." }, camelCase: true);
                        return;
                    }
                    action = doc is not null ? (JsonElementExtensions.GetStr(doc.RootElement, "action") ?? "") : "";
                    if (doc is not null && doc.RootElement.TryGetProperty("enabled", out var en) && en.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        optEnabled = en.ValueKind == JsonValueKind.True;
                }
                string? copiedSys = null;
                switch (action.Trim().ToLowerInvariant())
                {
                    case "prev":
                        RouteFeeder.StepPrevious();
                        copiedSys = RouteFeeder.Current.NextSystemName;
                        break;
                    case "next":
                        RouteFeeder.StepNext();
                        copiedSys = RouteFeeder.Current.NextSystemName;
                        break;
                    case "copy":
                        (_, copiedSys) = RouteFeeder.RequestCopyCurrent();
                        break;
                    case "clear":
                        RouteFeeder.ClearRoute();
                        break;
                    case "toggle-auto-copy":
                        lock (ConfigService.StateSyncRoot)
                            _configService.Current.RouteFeederAutoCopy = optEnabled ?? !_configService.Current.RouteFeederAutoCopy;
                        _configService.Save();
                        RouteFeeder.RefreshConfig();
                        break;
                    case "toggle-voice":
                        lock (ConfigService.StateSyncRoot)
                            _configService.Current.RouteFeederVoiceAnnounce = optEnabled ?? !_configService.Current.RouteFeederVoiceAnnounce;
                        _configService.Save();
                        RouteFeeder.RefreshConfig();
                        break;
                }

                var (_, _, hideLocAct, _, _, _, _) = GetWebPrivacyFlags();
                await WriteJsonAsync(context, new
                {
                    ok = true,
                    copiedSystem = hideLocAct && !string.IsNullOrEmpty(copiedSys) ? StreamerPrivacyService.RedactedTag : (copiedSys ?? ""),
                    routeFeeder = hideLocAct ? RouteFeederSnapshot.Empty : RouteFeeder.Current
                }, camelCase: true);
            });


            app.MapPost("/api/buckyball/control", async (HttpContext context) =>
            {
                if (BuckyballTimer is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { success = false, ok = false }, camelCase: true);
                    return;
                }

                string? action = null;
                var (isValidBody, doc) = await TryReadOptionalJsonBodyAsync(context);
                using (doc)
                {
                    if (!isValidBody)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { success = false, ok = false, message = "Invalid JSON payload." }, camelCase: true);
                        return;
                    }
                    if (doc is not null && doc.RootElement.ValueKind == JsonValueKind.Object)
                        action = JsonElementExtensions.GetStr(doc.RootElement, "action");
                }

                if (string.Equals(action, "reset", StringComparison.OrdinalIgnoreCase))
                    _ = BuckyballTimer.ResetRun();
                else
                    _ = BuckyballTimer.StartManualRun();

                var (_, _, hideLocation, _, _, _, _) = GetWebPrivacyFlags();
                var snap = BuckyballTimer.GetSnapshot(hideSensitiveLocation: hideLocation, language: GetConfigInterfaceLanguage());

                await WriteJsonAsync(context, new { success = true, ok = true, buckyballTimer = snap }, camelCase: true);
            });

            app.MapGet("/api/buckyball/export-csv", async (HttpContext context) =>
            {
                if (BuckyballTimer is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { success = false, ok = false }, camelCase: true);
                    return;
                }

                var (_, _, hideLocation, _, _, _, _) = GetWebPrivacyFlags();
                string csv = BuckyballTimer.ExportSplitsCsv(hideSensitiveLocation: hideLocation);
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = "text/csv; charset=utf-8";
                context.Response.Headers["Content-Disposition"] = "attachment; filename=\"buckyball-splits.csv\"";
                await context.Response.WriteAsync(csv, System.Text.Encoding.UTF8, context.RequestAborted);
            });

            app.MapPost("/api/exploration/codex-scan", async (HttpContext context) =>
            {
                if (CodexTracker is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { success = false, ok = false }, camelCase: true);
                    return;
                }

                if (Interlocked.CompareExchange(ref _codexScanBusy, 1, 0) != 0)
                {
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    await WriteJsonAsync(context, new { success = false, ok = false, message = "Codex scan already in progress." }, camelCase: true);
                    return;
                }
                try
                {
                    string lang = GetConfigInterfaceLanguage();
                    var (_, _, hideLoc, _, _, _, _) = GetWebPrivacyFlags();
                    string? activeFid = !string.IsNullOrWhiteSpace(CommanderProfiles?.ActiveFid)
                        ? CommanderProfiles.ActiveFid
                        : _fileWatcher.State.CommanderFid;
                    await CodexTracker.ScanHistoricalCodexAsync(
                        GetConfigJournalFolderPath(),
                        activeFid,
                        context.RequestAborted).ConfigureAwait(false);
                    var snap = CodexTracker.GetSnapshot(hideLoc, lang);
                    await WriteJsonAsync(context, new { success = true, ok = true, codexTracker = snap }, camelCase: true);
                }
                finally
                {
                    Interlocked.Exchange(ref _codexScanBusy, 0);
                }
            });

            app.MapPost("/api/exploration/lore-visited", async (HttpContext context) =>
            {
                if (LoreRadar is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { success = false, ok = false }, camelCase: true);
                    return;
                }

                using var doc = await TryReadJsonBodyAsync(context);
                if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { success = false, ok = false }, camelCase: true);
                    return;
                }

                var root = doc.RootElement;
                string? id = JsonElementExtensions.GetStr(root, "id");
                bool? visitedOpt = root.TryGetProperty("visited", out var vEl) &&
                                   vEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? vEl.GetBoolean()
                    : null;

                if (string.IsNullOrWhiteSpace(id))
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { success = false, ok = false }, camelCase: true);
                    return;
                }

                string lang = GetConfigInterfaceLanguage();
                var (_, _, hideLoc, _, _, _, _) = GetWebPrivacyFlags();
                if (visitedOpt is bool explicitVisited)
                    LoreRadar.MarkVisited(id, explicitVisited);
                else
                    LoreRadar.ToggleVisited(id);
                var snap = LoreRadar.GetSnapshot(hideLoc, lang);
                await WriteJsonAsync(context, new { success = true, ok = true, loreRadar = snap }, camelCase: true);
            });
    }
}
