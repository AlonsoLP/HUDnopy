// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/WebServer/WebServerService.Endpoints.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: HTTP GET/POST route registrations for Web HUD assets, telemetry,
//              external integrations, cockpit radio, audio mixer, and COVAS AI.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using HUDnopy.Models;
using HUDnopy.Localization;
using HUDnopy.Services.Integrations;

namespace HUDnopy.Services;

public partial class WebServerService
{
    private void MapWebEndpoints(
        WebApplication app,
        WebAccessControl? access,
        PrecompressedAsset webUiHtml,
        PrecompressedAsset webUiCss,
        PrecompressedAsset webUiJs,
        FrozenDictionary<string, PrecompressedAsset> webUiJsModules,
        PrecompressedAsset? webUiSwJs,
        PrecompressedAsset? webUiIconSvg,
        PrecompressedAsset? obsHtmlAsset = null,
        PrecompressedAsset? obsJsAsset = null)
    {
            app.MapGet("/login", async context =>
            {
                if (access is null)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                await WriteLoginPageAsync(context, null);
            });
            app.MapPost("/login", async context =>
            {
                if (access is null)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                if (!context.Request.HasFormContentType)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }
                var form = await context.Request.ReadFormAsync(context.RequestAborted);
                string loginIp = NormalizeRemoteIp(context.Connection.RemoteIpAddress);
                if (!access.TryLogin(form["code"].ToString(), loginIp, out string? token, out bool blocked))
                {
                    context.Response.StatusCode = blocked ? StatusCodes.Status429TooManyRequests : StatusCodes.Status401Unauthorized;
                    await WriteLoginPageAsync(context, blocked ? "accessBlocked" : "accessInvalid");
                    return;
                }
                context.Response.Cookies.Append("hudnopy-session", token!, new CookieOptions
                {
                    HttpOnly = true,
                    Secure = true,
                    SameSite = SameSiteMode.Strict,
                    IsEssential = true,
                    Path = "/",
                    MaxAge = TimeSpan.FromHours(12)
                });
                context.Response.Redirect("/");
            });

            byte[]? faviconBytes = LoadFaviconBytes();
            app.MapGet("/favicon.ico", async context =>
            {
                if (faviconBytes is null)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                context.Response.ContentType = "image/x-icon";
                await context.Response.Body.WriteAsync(faviconBytes, context.RequestAborted);
            });

            app.MapGet("/", context => webUiHtml.WriteAsync(context));

            app.MapGet("/obs-overlay", context =>
            {
                if (!_configService.Current.EnableObsOverlay || obsHtmlAsset is null)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return Task.CompletedTask;
                }
                return obsHtmlAsset.WriteAsync(context);
            });

            app.MapGet("/obs-overlay.js", context =>
            {
                if (!_configService.Current.EnableObsOverlay || obsJsAsset is null)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return Task.CompletedTask;
                }
                return obsJsAsset.WriteAsync(context);
            });

            app.MapGet("/api/obs-state", async context =>
            {
                if (!_configService.Current.EnableObsOverlay)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                var cfg = _configService.Current;
                var st = _fileWatcher.State;
                var radio = CockpitRadio?.GetStatus();
                var (prompt, reply, replyUtc) = _aiCopilot.LastCovasExchange;
                int hullPct = st.HasHullTelemetry ? (int)Math.Round(Math.Clamp(st.HullHealth, 0, 100)) : -1;
                int fuelPct = st.FuelMax > 0 ? (int)Math.Round(Math.Clamp(st.FuelMain / st.FuelMax * 100.0, 0, 100)) : -1;

                await WriteJsonAsync(context, new
                {
                    accentHex = cfg.ThemeAccentHex,
                    secondaryHex = cfg.ThemeSecondaryHex,
                    isGameDetected = st.IsGameDetected,
                    shipName = st.ShipName,
                    shipType = st.ShipType,
                    currentSystem = st.CurrentSystem,
                    bodyName = st.BodyName,
                    stationName = st.StationName,
                    hullPercent = hullPct,
                    fuelPercent = fuelPct,
                    shieldsUp = st.ShieldsUp,
                    unsoldExobiologyCredits = st.UnsoldExobiologyCredits,
                    unsoldCartographyCredits = st.UnsoldCartographyCredits,
                    sessionNetCredits = st.SessionStats.NetCredits,
                    sessionSystemsVisited = st.SessionStats.SystemsVisited,
                    radioStation = radio?.IsPlaying == true ? radio.StationName : "Standby",
                    radioNowPlaying = radio?.NowPlaying ?? "",
                    lastCovasPrompt = prompt,
                    lastCovasReply = reply,
                    lastCovasTimeUtc = replyUtc > DateTimeOffset.MinValue ? replyUtc.ToString("O") : ""
                }, camelCase: true);
            });

            app.MapGet("/styles.css", context => webUiCss.WriteAsync(context));

            app.MapGet("/app.js", context => webUiJs.WriteAsync(context));

            app.MapGet("/js/{file}", (HttpContext context, string file) =>
            {
                if (!webUiJsModules.TryGetValue(file, out var moduleAsset))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return Task.CompletedTask;
                }
                return moduleAsset.WriteAsync(context);
            });

            string webDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Web");
            app.MapGet("/manifest.json", async context =>
            {
                string? template = Volatile.Read(ref _cachedManifestTemplate);
                if (template is null)
                {
                    string path = Path.Combine(webDir, "manifest.json");
                    if (!File.Exists(path)) { context.Response.StatusCode = 404; return; }
                    template = await File.ReadAllTextAsync(path, context.RequestAborted);
                    Volatile.Write(ref _cachedManifestTemplate, template);
                }
                context.Response.ContentType = "application/manifest+json; charset=utf-8";
                string text = template.Replace("#FF7100", _configService.Current.ThemeAccentHex ?? "#FF7100", StringComparison.OrdinalIgnoreCase);
                await context.Response.WriteAsync(text, context.RequestAborted);
            });
            app.MapGet("/sw.js", context =>
            {
                if (webUiSwJs is null)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return Task.CompletedTask;
                }
                context.Response.Headers["Service-Worker-Allowed"] = "/";
                return webUiSwJs.WriteAsync(context);
            });
            app.MapGet("/icon.svg", context =>
            {
                if (webUiIconSvg is null)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return Task.CompletedTask;
                }
                return webUiIconSvg.WriteAsync(context);
            });

            app.MapPost("/api/radio", async (HttpContext context) =>
            {
                string action;
                string stationId;
                int? volume;
                string dspMode;
                int? sleepMinutes;
                bool? optAutoDuck, optSquelch, optCombatDuck, optWitchspace;
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { success = false, message = "Invalid JSON object payload." });
                        return;
                    }
                    action = (JsonElementExtensions.GetStr(doc.RootElement, "action") ?? "stop").Trim().ToLowerInvariant();
                    stationId = (JsonElementExtensions.GetStr(doc.RootElement, "stationId") ?? "").Trim();
                    volume = JsonElementExtensions.GetInt(doc.RootElement, "volume");
                    dspMode = (JsonElementExtensions.GetStr(doc.RootElement, "dspMode") ?? "").Trim();
                    sleepMinutes = JsonElementExtensions.GetInt(doc.RootElement, "sleepMinutes");
                    optAutoDuck = GetOptionalBool(doc.RootElement, "autoDuck");
                    optSquelch = GetOptionalBool(doc.RootElement, "squelch");
                    optCombatDuck = GetOptionalBool(doc.RootElement, "combatDuck");
                    optWitchspace = GetOptionalBool(doc.RootElement, "witchspaceStatic");
                }
                var radio = CockpitRadio;
                if (radio is null)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Cockpit Radio unavailable." });
                    return;
                }
                if (action == "play")
                {
                    var (ok, msg) = await radio.PlayAsync(stationId);
                    _ = BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = ok, message = msg, status = radio.GetStatus() }, camelCase: true);
                }
                else if (action == "next")
                {
                    var (ok, msg) = await radio.PlayNextAsync();
                    _ = BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = ok, message = msg, status = radio.GetStatus() }, camelCase: true);
                }
                else if (action == "prev")
                {
                    var (ok, msg) = await radio.PlayPreviousAsync();
                    _ = BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = ok, message = msg, status = radio.GetStatus() }, camelCase: true);
                }
                else if (action == "favorite")
                {
                    bool isFav = radio.ToggleFavorite(stationId);
                    _ = BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = true, isFavorite = isFav, status = radio.GetStatus(), presets = radio.GetPresetStations() }, camelCase: true);
                }
                else if (action == "dsp" && !string.IsNullOrWhiteSpace(dspMode))
                {
                    radio.SetDspMode(dspMode);
                    _ = BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = true, status = radio.GetStatus() }, camelCase: true);
                }
                else if (action == "sleep" && sleepMinutes.HasValue)
                {
                    radio.SetSleepTimerMinutes(sleepMinutes.Value);
                    _ = BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = true, status = radio.GetStatus() }, camelCase: true);
                }
                else if (action == "options")
                {
                    if (optAutoDuck.HasValue) _configService.Current.RadioAutoDuckEnabled = optAutoDuck.Value;
                    if (optSquelch.HasValue) _configService.Current.RadioSquelchEnabled = optSquelch.Value;
                    if (optCombatDuck.HasValue) _configService.Current.RadioCombatDuckEnabled = optCombatDuck.Value;
                    if (optWitchspace.HasValue) _configService.Current.RadioWitchspaceStaticEnabled = optWitchspace.Value;
                    _configService.Save();
                    radio.RefreshDuckingState();
                    _ = BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = true, status = radio.GetStatus() }, camelCase: true);
                }
                else if (action == "volume" && volume.HasValue)
                {
                    radio.SetVolumePercent(volume.Value);
                    _configService.Save();
                    _ = BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = true, status = radio.GetStatus() }, camelCase: true);
                }
                else
                {
                    radio.Stop();
                    _ = BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = true, status = radio.GetStatus() }, camelCase: true);
                }
            });

            app.MapPost("/api/audio/mixer", async (HttpContext context) =>
            {
                using var doc = await TryReadJsonBodyAsync(context);
                if (doc is null)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { success = false, message = "Invalid JSON object payload." });
                    return;
                }
                var root = doc.RootElement;
                var cfg = _configService.Current;
                if (JsonElementExtensions.GetInt(root, "masterVolume") is int mv) cfg.AudioMasterVolumePercent = Math.Clamp(mv, 0, 100);
                if (JsonElementExtensions.GetInt(root, "voiceVolume") is int vv) cfg.AudioVoiceVolumePercent = Math.Clamp(vv, 0, 100);
                if (JsonElementExtensions.GetInt(root, "alertsVolume") is int av) cfg.AlertSoundVolumePercent = Math.Clamp(av, 0, 100);
                if (JsonElementExtensions.GetInt(root, "radioVolume") is int rv) cfg.RadioVolumePercent = Math.Clamp(rv, 0, 100);
                if (GetOptionalBool(root, "masterMuted") is bool mm) cfg.AudioMasterMuted = mm;
                if (GetOptionalBool(root, "voiceMuted") is bool vm) cfg.AudioVoiceMuted = vm;
                if (GetOptionalBool(root, "alertsMuted") is bool am) cfg.AudioAlertsMuted = am;
                if (GetOptionalBool(root, "radioMuted") is bool rm) cfg.AudioRadioMuted = rm;
                if (JsonElementExtensions.GetStr(root, "voiceDspMode") is string vd && !string.IsNullOrWhiteSpace(vd)) cfg.AudioVoiceDspMode = AudioPlaybackHelper.NormalizeVoiceDspMode(vd);
                if (GetOptionalBool(root, "rogerBeep") is bool rb) cfg.AudioRogerBeepEnabled = rb;
                if (GetOptionalBool(root, "deckClick") is bool dc) cfg.AudioDeckClickEnabled = dc;
                _configService.Save();
                CockpitRadio?.RefreshMixerGain();
                _ = BroadcastStateAsync();
                await WriteJsonAsync(context, new { success = true }, camelCase: true);
            });

            app.MapGet("/api/state", async context =>
            {
                var payload = BuildFullPayload();
                await WriteJsonAsync(context, payload);
            });

            app.MapPost("/api/command/{actionId}", async (HttpContext context, string actionId) =>
            {
                if (CockpitRadio is not null)
                {
                    var radioRes = await CockpitRadio.TryHandleDeckActionAsync(actionId);
                    if (radioRes.Handled)
                    {
                        _ = BroadcastStateAsync();
                        await WriteJsonAsync(context, new { success = radioRes.Success, message = radioRes.Message });
                        return;
                    }
                }
                var (success, message) = await _inputSimulator.ExecuteActionAsync(actionId, context.RequestAborted);
                if (!string.IsNullOrWhiteSpace(message))
                    SetStatusBarMessage(success ? $"✓ {message}" : $"⚠ {message}", notifyDesktop: true);
                var state = _fileWatcher.State;
                string language = _configService.Current.InterfaceLanguage;
                await WriteJsonAsync(context, new
                {
                    success,
                    message,
                    state,
                    sectionLanguage = language,
                    onFootStatus = FlightTranslations.OnFootStatus(state, language),
                    operationsView = BuildOperationsView(state, language),
                    carrierView = GetCarrierView(state.Carrier, language)
                });
            });

            app.MapGet("/api/spansh/nearest", async (HttpContext context) =>
            {
                string serviceKey = context.Request.Query["service"].ToString();
                var st = _fileWatcher.State;
                var (ok, results, msg) = await _spanshSystemDataService.SearchNearestServicesAsync(serviceKey, st.CurrentSystem, st.StarPos, context.RequestAborted);
                await WriteJsonAsync(context, new { success = ok, message = msg, results }, camelCase: true);
            });

            app.MapGet("/api/spansh/bodies", async (HttpContext context) =>
            {
                string query = context.Request.Query["query"].ToString();
                var st = _fileWatcher.State;
                var (ok, results, msg) = await _spanshSystemDataService.SearchBodiesAsync(query, st.CurrentSystem, st.StarPos, ct: context.RequestAborted);
                await WriteJsonAsync(context, new { success = ok, message = msg, results }, camelCase: true);
            });

            app.MapGet("/api/spansh/carriers", async (HttpContext context) =>
            {
                string service = context.Request.Query["service"].ToString();
                var st = _fileWatcher.State;
                var (ok, results, msg) = await _spanshSystemDataService.SearchFleetCarriersAsync(service, st.CurrentSystem, st.StarPos, ct: context.RequestAborted);
                await WriteJsonAsync(context, new { success = ok, message = msg, results }, camelCase: true);
            });

            app.MapGet("/api/spansh/factions", async (HttpContext context) =>
            {
                if (SpanshFactionsDump is null || !_configService.Current.EnableSpanshFactionsDump)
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
                var results = SpanshFactionsDump.SearchFactions(query, 25);
                var status = SpanshFactionsDump.GetStatus();
                await WriteJsonAsync(context, new
                {
                    success = true,
                    message = $"Found {results.Count}",
                    status,
                    results
                }, camelCase: true);
            });

            app.MapGet("/api/ardent/market", async (HttpContext context) =>
            {
                if (_ardentMarket is null)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Ardent Market service unavailable.", offers = Array.Empty<object>() });
                    return;
                }
                string commodity = context.Request.Query["commodity"].ToString();
                string mode = context.Request.Query["mode"].ToString();
                var (ok, offers, msg) = await _ardentMarket.SearchCommodityAsync(commodity, string.IsNullOrWhiteSpace(mode) ? "sell" : mode, ct: context.RequestAborted);
                await WriteJsonAsync(context, new { success = ok, message = msg, offers }, camelCase: true);
            });

            app.MapGet("/api/dssa/nearest", async (HttpContext context) =>
            {
                if (_edastroCanonn is null)
                {
                    await WriteJsonAsync(context, new { success = false, message = "EDAstro DSSA service unavailable.", carriers = Array.Empty<object>() });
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
                    var cfg = _configService.Current;
                    var s = _fileWatcher.State;
                    var ct = context.RequestAborted;
                    var tasks = new List<Task>();

                    if (cfg.EnableFrontierCapi && _frontierCapi is not null && _frontierCapi.IsConnected)
                        tasks.Add(_frontierCapi.SyncAllAsync(includeDockedEndpoints: s.Docked, ct: ct));

                    if (cfg.EnableEliteBgsWatchlist && _eliteBgsWatchlist is not null)
                        tasks.Add(_eliteBgsWatchlist.RefreshAsync(ct));

                    if (cfg.EnableEdsmSync && _communitySync is not null && !string.IsNullOrWhiteSpace(s.CurrentSystem) && s.CurrentSystem != "---")
                    {
                        tasks.Add(_communitySync.FetchEdsmDiscoveryAndFactionsAsync(s.CurrentSystem, ct));
                        tasks.Add(_communitySync.FetchEdsmSystemIntelAsync(s.CurrentSystem, ct));
                    }

                    if (cfg.EnableInaraSync && _communitySync is not null)
                    {
                        tasks.Add(_communitySync.FetchInaraCommanderProfileAsync(ct: ct));
                        if (s.CommunityGoals.Count == 0)
                            tasks.Add(_communitySync.FetchInaraCommunityGoalsAsync(ct));
                        if (!string.IsNullOrWhiteSpace(cfg.InaraApiKey))
                            tasks.Add(_communitySync.SyncCommanderAsync(ct));
                    }

                    if (cfg.EnableEdastroDssa && _edastroCanonn is not null)
                        tasks.Add(_edastroCanonn.GetNearestDssaCarriersAsync(s.StarPos, ct: ct));

                    if (cfg.EnableDiscord && _discord is not null)
                        tasks.Add(_discord.RefreshPresenceAsync(ct));

                    tasks.Add(_galnetService.RefreshAsync(cfg.InterfaceLanguage, ct));

                    if (tasks.Count > 0)
                    {
                        try { await Task.WhenAll(tasks); } catch { }
                    }

                    int failedCount = tasks.Count(static t => t.IsFaulted);
                    SetStatusBarMessage(
                        failedCount == 0 ? "✓ External services synced." : $"⚠ External services synced ({failedCount} failed).",
                        notifyDesktop: true);
                    _ = BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = failedCount == 0, failedCount });
                }
                finally
                {
                    Interlocked.Exchange(ref _servicesRefreshBusy, 0);
                }
            });

            app.MapGet("/api/edsm/intel", async (HttpContext context) =>
            {
                if (_communitySync is null || !_configService.Current.EnableEdsmSync)
                {
                    await WriteJsonAsync(context, new { success = false, message = "EDSM integration is disabled." });
                    return;
                }
                string sys = _fileWatcher.State.CurrentSystem;
                var intel = await _communitySync.FetchEdsmSystemIntelAsync(sys, context.RequestAborted);
                await WriteJsonAsync(context, new { success = intel is not null, intel }, camelCase: true);
            });

            app.MapGet("/api/route/system-intel", async (HttpContext context) =>
            {
                string systemName = context.Request.Query["system"].ToString().Trim();
                if (string.IsNullOrWhiteSpace(systemName))
                {
                    await WriteJsonAsync(context, new { success = false, fields = Array.Empty<object>(), sources = new[] { "NavRoute.json" } });
                    return;
                }

                var (localFields, allSources) = UnifiedDataMerger.BuildRouteSystemLocalFields(
                    systemName,
                    _fileWatcher.State,
                    _configService.Current);

                var spanshTask = _spanshSystemDataService.LookupRouteSystemSpanshAsync(systemName, context.RequestAborted);
                var edsmTask = _communitySync is not null
                    ? _communitySync.LookupRouteSystemEdsmAsync(systemName, context.RequestAborted)
                    : Task.FromResult<RouteSystemEdsmSummary?>(null);

                await Task.WhenAll(spanshTask, edsmTask);
                var (remoteFields, remoteSources) = UnifiedDataMerger.MergeRouteSystemRemoteFields(await spanshTask, await edsmTask);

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
                lock (ConfigService.StateSyncRoot)
                {
                    _configService.Current.SystemNotes ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (string.IsNullOrWhiteSpace(note))
                        _configService.Current.SystemNotes.Remove(sys);
                    else
                        _configService.Current.SystemNotes[sys] = note.Trim();
                }
                _configService.Save();
                _fileWatcher.SyncCurrentSystemNote();
                if (_communitySync is not null && _configService.Current.EnableEdsmSync)
                    _ = _communitySync.SetEdsmSystemCommentAsync(sys, note.Trim());
                await WriteJsonAsync(context, new { success = true, system = sys });
            });

            app.MapGet("/api/spansh/route", async (HttpContext context) =>
            {
                string mode = context.Request.Query["mode"].ToString();
                string toSys = context.Request.Query["to"].ToString();
                double range = double.TryParse(context.Request.Query["range"].ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double r) ? r : 50;
                var st = _fileWatcher.State;
                long usedMass = st.Carrier is { Capacity: > 0, FreeSpace: >= 0 } fc ? Math.Max(0, fc.Capacity.Value - fc.FreeSpace.Value) : 0;
                var (ok, waypoints, msg) = await _spanshSystemDataService.PlotSpanshRouteAsync(string.IsNullOrWhiteSpace(mode) ? "neutron" : mode, st.CurrentSystem, toSys, range, usedMass, context.RequestAborted);
                if (ok && waypoints.Count > 0)
                    SetActiveSpanshRoute(waypoints);
                await WriteJsonAsync(context, new { success = ok, message = msg, waypoints }, camelCase: true);
            });

            app.MapGet("/api/spansh/item", async (HttpContext context) =>
            {
                string query = context.Request.Query["query"].ToString();
                bool isShip = string.Equals(context.Request.Query["isShip"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
                bool lyr = string.Equals(context.Request.Query["lyr"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
                var st = _fileWatcher.State;
                var (ok, results, msg) = await _spanshSystemDataService.SearchShipOrModuleAsync(query, isShip, lyr, st.CurrentSystem, st.StarPos, context.RequestAborted);
                await WriteJsonAsync(context, new { success = ok, message = msg, results }, camelCase: true);
            });

            app.MapGet("/api/spansh/trade", async (HttpContext context) =>
            {
                var st = _fileWatcher.State;
                var (ok, hops, msg) = await _spanshSystemDataService.PlotTradeRouteAsync(st.CurrentSystem, st.StationName, st.CargoCapacity, st.Credits, 30, st.CargoCapacity >= 200, context.RequestAborted);
                await WriteJsonAsync(context, new { success = ok, message = msg, hops }, camelCase: true);
            });

            app.MapGet("/api/spansh/mining", async (HttpContext context) =>
            {
                string mineral = context.Request.Query["mineral"].ToString();
                var st = _fileWatcher.State;
                var (ok, results, msg) = await _spanshSystemDataService.SearchMiningRingsAsync(string.IsNullOrWhiteSpace(mineral) ? "Platinum" : mineral, st.CurrentSystem, st.StarPos, context.RequestAborted);
                await WriteJsonAsync(context, new { success = ok, message = msg, results }, camelCase: true);
            });

            app.MapGet("/api/spansh/colonisation", async (HttpContext context) =>
            {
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

                if (label.Length > 120)
                    label = label[..120];

                var st = _fileWatcher.State;
                List<SurfaceBookmarkItem> bookmarksSnapshot;
                if (action.Equals("delete", StringComparison.OrdinalIgnoreCase))
                {
                    lock (ConfigService.StateSyncRoot)
                    {
                        _configService.Current.SurfaceBookmarks ??= new List<SurfaceBookmarkItem>();
                        _configService.Current.SurfaceBookmarks.RemoveAll(b => string.Equals(b.Label, label, StringComparison.OrdinalIgnoreCase));
                        bookmarksSnapshot = _configService.Current.SurfaceBookmarks.ToList();
                    }
                    _configService.Save();
                    await WriteJsonAsync(context, new { success = true, bookmarks = bookmarksSnapshot }, camelCase: true);
                    return;
                }

                if (!st.HasLatLong)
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
                        CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm")
                    });
                    bookmarksSnapshot = _configService.Current.SurfaceBookmarks.ToList();
                }
                _configService.Save();
                await WriteJsonAsync(context, new { success = true, bookmarks = bookmarksSnapshot }, camelCase: true);
            });

            app.MapPost("/api/ai/quick", async (HttpContext context) =>
            {
                string action;
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { success = false, reply = "Invalid JSON object payload." });
                        return;
                    }
                    action = (JsonElementExtensions.GetStr(doc.RootElement, "action") ?? "").Trim().ToLowerInvariant();
                }

                if (action == "clear")
                {
                    _aiCopilot.ClearHistory();
                    await WriteJsonAsync(context, new { success = true, reply = "" });
                    return;
                }

                var (ok, reply) = action switch
                {
                    "preflight" => await _aiCopilot.RunPreFlightCheckAsync(streamToUi: false),
                    "galnet" => await _aiCopilot.SummarizeGalnetAsync(streamToUi: false),
                    "session" => await _aiCopilot.SummarizeSessionAsync(streamToUi: false),
                    _ => await _aiCopilot.AskAsync(
                        OperationsTranslations.ForLanguage(_configService.Current.InterfaceLanguage)["aiQuickStatusPrompt"],
                        streamToUi: false)
                };
                await WriteJsonAsync(context, new { success = ok, reply });
            });

            app.MapPost("/api/galnet/speak", async (HttpContext context) =>
            {
                bool stop;
                int index;
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { success = false, message = "Invalid JSON object payload." });
                        return;
                    }
                    stop = GetOptionalBool(doc.RootElement, "stop") == true;
                    index = JsonElementExtensions.GetInt(doc.RootElement, "index") ?? 0;
                }

                if (_alertSpeech is null)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Speech service unavailable." });
                    return;
                }

                if (stop)
                {
                    _alertSpeech.StopSpeaking();
                    await WriteJsonAsync(context, new { success = true });
                    return;
                }

                var articles = _galnetService.Articles;
                if (index >= 0 && index < articles.Count)
                {
                    var a = articles[index];
                    _alertSpeech.SpeakCustomText($"{a.Title}. {a.Body}");
                    await WriteJsonAsync(context, new { success = true });
                    return;
                }
                await WriteJsonAsync(context, new { success = false, message = "Article not found." });
            });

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
                    var stats = await ExpeditionAnalyticsService.AnalyzeFolderAsync(_configService.Current.JournalFolderPath, maxFiles: 100, ct: context.RequestAborted);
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
                        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("Journal.*.log")
                            .OrderByDescending(static f => f.LastWriteTimeUtc)
                            .Take(30))
                        {
                            files.Add(new { name = file.Name, label = $"{file.Name} ({file.LastWriteTime:dd/MM HH:mm})" });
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

                if (!string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal)
                    || !fileName.StartsWith("Journal.", StringComparison.OrdinalIgnoreCase)
                    || !fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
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

                string folderFull = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string fullPath = Path.GetFullPath(Path.Combine(folderFull, fileName));
                if (!fullPath.StartsWith(folderFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    !File.Exists(fullPath))
                {
                    context.Response.StatusCode = 404;
                    await WriteJsonAsync(context, new { success = false, message = "Journal file not found." });
                    return;
                }

                var rawEntries = await Task.Run(() => EliteFileWatcherService.LoadHistoricalJournal(fullPath), context.RequestAborted);
                var entries = rawEntries
                    .Select(entry => JournalTranslations.Present(entry, language))
                    .ToList();
                await WriteJsonAsync(context, new { success = true, events = entries });
            });

            app.MapPost("/api/combat/reset", async (HttpContext context) =>
            {
                _fileWatcher.ResetCombatSession();
                await WriteJsonAsync(context, new { success = true });
            });

            app.MapPost("/api/mining/reset", async (HttpContext context) =>
            {
                _fileWatcher.ResetMiningSession();
                await WriteJsonAsync(context, new { success = true });
            });

            app.MapPost("/api/mining/filter", async (HttpContext context) =>
            {
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { success = false, message = "Invalid JSON object payload." });
                        return;
                    }
                    string? targets = JsonElementExtensions.GetStr(doc.RootElement, "targets");
                    if (targets is not null)
                    {
                        string trimmedTargets = targets.Trim();
                        _configService.Current.MiningTargetMinerals = trimmedTargets.Length > 256 ? trimmedTargets[..256] : trimmedTargets;
                    }
                    int? minPct = JsonElementExtensions.GetInt(doc.RootElement, "minPercent");
                    if (minPct is not null)
                        _configService.Current.MiningMinPercent = Math.Clamp(minPct.Value, 1, 100);
                    string? cores = JsonElementExtensions.GetStr(doc.RootElement, "cores");
                    if (cores is not null)
                    {
                        string trimmedCores = cores.Trim();
                        _configService.Current.MiningTargetCores = trimmedCores.Length > 256 ? trimmedCores[..256] : trimmedCores;
                    }
                    _configService.Save();
                }
                _ = BroadcastStateAsync();
                await WriteJsonAsync(context, new
                {
                    success = true,
                    targets = _configService.Current.MiningTargetMinerals,
                    minPercent = _configService.Current.MiningMinPercent,
                    cores = _configService.Current.MiningTargetCores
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
                _ = BroadcastStateAsync();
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
                _configService.Current.AutoContextDeck = enabled;
                _configService.Save();
                _ = BroadcastStateAsync();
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
                _ = BroadcastStateAsync();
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

            app.MapGet("/api/exploration/boxel", async (HttpContext context) =>
            {
                var st = _fileWatcher.State;
                var view = BuildBoxelWebView(st);
                await WriteJsonAsync(context, new { success = view is not null, boxel = view }, camelCase: true);
            });

            app.MapPost("/api/exploration/boxel-check", async (HttpContext context) =>
            {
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
                var visited = BoxelSurveyService.CollectVisitedSystemsInBoxel(_configService.Current.JournalFolderPath, info.BoxelPrefix, st);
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

            app.MapPost("/api/pips/preset", async (HttpContext context) =>
            {
                string preset = "balanced";
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is not null)
                        preset = JsonElementExtensions.GetStr(doc.RootElement, "preset") ?? "balanced";
                }

                string[] seq = PipAdvisorEngine.GetPresetSequence(preset);
                bool ok = true;
                string lastMsg = "";
                foreach (string step in seq)
                {
                    var (stepOk, msg) = await _inputSimulator.ExecuteActionAsync(step, context.RequestAborted);
                    lastMsg = msg;
                    if (!stepOk)
                    {
                        ok = false;
                        break;
                    }
                    await Task.Delay(55, context.RequestAborted);
                }
                await WriteJsonAsync(context, new { success = ok, preset, message = ok ? preset : lastMsg }, camelCase: true);
            });

            app.MapGet("/api/tactical/encounters", async (HttpContext context) =>
            {
                if (_tacticalEncounters is null)
                {
                    await WriteJsonAsync(context, new { success = false, count = 0, items = Array.Empty<object>() }, camelCase: true);
                    return;
                }
                await WriteJsonAsync(context, new
                {
                    success = true,
                    count = _tacticalEncounters.Count,
                    items = _tacticalEncounters.GetRecent(50)
                }, camelCase: true);
            });

            app.MapPost("/api/tactical/watchlist", async (HttpContext context) =>
            {
                if (_tacticalEncounters is null)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Tactical encounter service unavailable." }, camelCase: true);
                    return;
                }
                using var doc = await TryReadJsonBodyAsync(context);
                if (doc is null)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { success = false, message = "Invalid JSON payload." }, camelCase: true);
                    return;
                }
                string? pilot = JsonElementExtensions.GetStr(doc.RootElement, "pilotName");
                string? tag = JsonElementExtensions.GetStr(doc.RootElement, "tag");
                string? notes = JsonElementExtensions.GetStr(doc.RootElement, "notes");
                bool ok = _tacticalEncounters.SetWatchlistTag(pilot, tag, notes);
                _ = BroadcastStateAsync();
                await WriteJsonAsync(context, new
                {
                    success = ok,
                    record = _tacticalEncounters.Lookup(pilot)
                }, camelCase: true);
            });

            app.MapGet("/api/tactical/encounters/export", async (HttpContext context) =>
            {
                string csv = _tacticalEncounters?.ExportCsv() ?? "Pilot,Role,Ship,Faction,System,TimesSeen,Interdictions,Kills,WatchlistTag,Notes,LastSeenUtc\n";
                context.Response.ContentType = "text/csv; charset=utf-8";
                context.Response.Headers.ContentDisposition = "attachment; filename=\"hudnopy-tactical-encounters.csv\"";
                await context.Response.WriteAsync(csv, Encoding.UTF8, context.RequestAborted);
            });

            app.MapGet("/api/session/ledger", async (HttpContext context) =>
            {
                await WriteJsonAsync(context, new
                {
                    success = _sessionLedger is not null,
                    ledger = _sessionLedger?.GetSnapshot()
                }, camelCase: true);
            });

            app.MapPost("/api/session/ledger/archive", async (HttpContext context) =>
            {
                if (_sessionLedger is null)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Session ledger unavailable." }, camelCase: true);
                    return;
                }
                bool archived = _sessionLedger.ArchiveAndResetSession();
                _ = BroadcastStateAsync();
                await WriteJsonAsync(context, new
                {
                    success = true,
                    archived,
                    ledger = _sessionLedger.GetSnapshot()
                }, camelCase: true);
            });

            app.MapGet("/api/session/ledger/export", async (HttpContext context) =>
            {
                string format = context.Request.Query["format"].ToString().Trim().ToLowerInvariant();
                if (format == "md" || format == "markdown")
                {
                    string md = _sessionLedger?.ExportMarkdown() ?? "# HUDnopy Session Profitability Ledger\n";
                    context.Response.ContentType = "text/markdown; charset=utf-8";
                    context.Response.Headers.ContentDisposition = "attachment; filename=\"hudnopy-session-ledger.md\"";
                    await context.Response.WriteAsync(md, Encoding.UTF8, context.RequestAborted);
                    return;
                }
                string csv = _sessionLedger?.ExportCsv() ?? "Scope,ActivityOrSession,NetCredits,CreditsPerHour,EventCount,RareMaterials,DurationMinutes\n";
                context.Response.ContentType = "text/csv; charset=utf-8";
                context.Response.Headers.ContentDisposition = "attachment; filename=\"hudnopy-session-ledger.csv\"";
                await context.Response.WriteAsync(csv, Encoding.UTF8, context.RequestAborted);
            });

            app.MapGet("/api/recorder/status", async (HttpContext context) =>
            {
                await WriteJsonAsync(context, new
                {
                    success = _flightRecorder is not null,
                    status = _flightRecorder?.GetStatus()
                }, camelCase: true);
            });

            app.MapPost("/api/recorder/record/toggle", async (HttpContext context) =>
            {
                if (_flightRecorder is null)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Flight recorder unavailable." }, camelCase: true);
                    return;
                }
                var cur = _flightRecorder.GetStatus();
                bool ok;
                string msg;
                if (cur.IsRecording)
                {
                    var (stopped, path, frames) = _flightRecorder.StopRecording();
                    ok = stopped;
                    msg = stopped ? $"Saved {Path.GetFileName(path)} ({frames} frames)." : "Not recording.";
                }
                else
                {
                    var (started, startMsg, _) = _flightRecorder.StartRecording();
                    ok = started;
                    msg = startMsg;
                }
                _ = BroadcastStateAsync();
                await WriteJsonAsync(context, new
                {
                    success = ok,
                    message = msg,
                    status = _flightRecorder.GetStatus()
                }, camelCase: true);
            });

            app.MapPost("/api/recorder/replay/control", async (HttpContext context) =>
            {
                if (_flightRecorder is null)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Flight recorder unavailable." }, camelCase: true);
                    return;
                }
                using var doc = await TryReadJsonBodyAsync(context);
                if (doc is null)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { success = false, message = "Invalid JSON payload." }, camelCase: true);
                    return;
                }
                string action = (JsonElementExtensions.GetStr(doc.RootElement, "action") ?? "").Trim().ToLowerInvariant();
                if (action == "pause")
                    _flightRecorder.PauseReplay();
                else if (action == "resume")
                    _flightRecorder.ResumeReplay();
                else if (action == "stop")
                    _flightRecorder.StopReplay();
                else if (action == "speed")
                {
                    double speed = JsonElementExtensions.GetDouble(doc.RootElement, "speed") ?? 1.0;
                    _flightRecorder.SetReplaySpeed(speed);
                }
                _ = BroadcastStateAsync();
                await WriteJsonAsync(context, new { success = true, status = _flightRecorder.GetStatus() }, camelCase: true);
            });

            app.MapGet("/api/plugins", async (HttpContext context) =>
            {
                if (_declarativePlugins is null)
                {
                    await WriteJsonAsync(context, new { success = false, plugins = Array.Empty<object>(), widgets = Array.Empty<object>() }, camelCase: true);
                    return;
                }
                await WriteJsonAsync(context, new
                {
                    success = true,
                    plugins = _declarativePlugins.GetPluginSummaries(),
                    widgets = _declarativePlugins.GetRenderedWidgets(_fileWatcher.State)
                }, camelCase: true);
            });

            app.MapPost("/api/plugins/toggle", async (HttpContext context) =>
            {
                if (_declarativePlugins is null)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Plugin engine unavailable." }, camelCase: true);
                    return;
                }
                using var doc = await TryReadJsonBodyAsync(context);
                if (doc is null)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { success = false, message = "Invalid JSON payload." }, camelCase: true);
                    return;
                }
                string? id = JsonElementExtensions.GetStr(doc.RootElement, "id");
                bool enabled = doc.RootElement.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.True;
                bool ok = _declarativePlugins.SetPluginEnabled(id, enabled);
                _ = BroadcastStateAsync();
                await WriteJsonAsync(context, new
                {
                    success = ok,
                    plugins = _declarativePlugins.GetPluginSummaries()
                }, camelCase: true);
            });

            app.MapPost("/api/plugins/reload", async (HttpContext context) =>
            {
                _declarativePlugins?.ReloadPlugins();
                _ = BroadcastStateAsync();
                await WriteJsonAsync(context, new
                {
                    success = _declarativePlugins is not null,
                    plugins = _declarativePlugins?.GetPluginSummaries() ?? Array.Empty<PluginSummaryItem>()
                }, camelCase: true);
            });

            app.MapGet("/api/hardware/state", async context =>
            {
                if (!_configService.Current.EnableHardwareApi)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                var dto = HardwareTelemetrySnapshotBuilder.Build(_fileWatcher.State, _configService.Current);
                await WriteJsonAsync(context, dto, camelCase: true);
            });

            app.MapGet("/api/hardware/icon/{key}", async (HttpContext context, string key) =>
            {
                if (!_configService.Current.EnableHardwareApi)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                var dto = HardwareTelemetrySnapshotBuilder.Build(_fileWatcher.State, _configService.Current);
                string svg = HardwareTelemetrySnapshotBuilder.BuildSvgIcon(key, dto);
                context.Response.ContentType = "image/svg+xml; charset=utf-8";
                context.Response.Headers.CacheControl = "no-store";
                await context.Response.WriteAsync(svg, Encoding.UTF8, context.RequestAborted);
            });

            app.MapPost("/api/ai/vision", async (HttpContext context) =>
            {
                string prompt = "";
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is not null)
                        prompt = JsonElementExtensions.GetStr(doc.RootElement, "prompt") ?? "";
                }

                var (success, reply) = await _aiCopilot.AskWithScreenVisionAsync(
                    prompt,
                    streamToUi: false,
                    externalCt: context.RequestAborted);
                await WriteJsonAsync(context, new
                {
                    success,
                    reply,
                    provider = _aiCopilot.GetActiveProviderSummary()
                });
            });

            app.MapPost("/api/ai/ask", async (HttpContext context) =>
            {
                string prompt;
                bool isHandsFree;
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { success = false, reply = "Invalid JSON object payload." });
                        return;
                    }
                    prompt = JsonElementExtensions.GetStr(doc.RootElement, "prompt") ?? "";
                    isHandsFree = GetOptionalBool(doc.RootElement, "isHandsFree") == true;
                }

                var (success, reply) = await _aiCopilot.AskAsync(
                    prompt,
                    speakOverride: true,
                    streamToUi: false,
                    cancelPrevious: !isHandsFree,
                    isHandsFree: isHandsFree);
                var proposals = _aiCopilot.GetPendingConfigProposals();
                if (proposals.Count > 0)
                    _ = BroadcastStateAsync();
                await WriteJsonAsync(context, new
                {
                    success,
                    reply,
                    proposals,
                    provider = _aiCopilot.GetActiveProviderSummary()
                });
            });

            app.MapPost("/api/ai/config-proposal/apply", async (HttpContext context) =>
            {
                using var doc = await TryReadJsonBodyAsync(context);
                if (doc is null)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { success = false, message = "Invalid JSON object payload." });
                    return;
                }
                string id = JsonElementExtensions.GetStr(doc.RootElement, "id") ?? "";
                var (ok, msg) = _aiCopilot.ApplyConfigProposal(id);
                _ = BroadcastStateAsync();
                await WriteJsonAsync(context, new
                {
                    success = ok,
                    message = msg,
                    pendingAiProposals = _aiCopilot.GetPendingConfigProposals()
                });
            });

            app.MapPost("/api/ai/config-proposal/apply-all", async (HttpContext context) =>
            {
                var (count, msg) = _aiCopilot.ApplyAllConfigProposals();
                _ = BroadcastStateAsync();
                await WriteJsonAsync(context, new
                {
                    success = count > 0,
                    count,
                    message = msg,
                    pendingAiProposals = _aiCopilot.GetPendingConfigProposals()
                });
            });

            app.MapPost("/api/ai/config-proposal/dismiss", async (HttpContext context) =>
            {
                using var doc = await TryReadJsonBodyAsync(context);
                if (doc is null)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { success = false, message = "Invalid JSON object payload." });
                    return;
                }
                string id = JsonElementExtensions.GetStr(doc.RootElement, "id") ?? "";
                bool ok = _aiCopilot.DismissConfigProposal(id);
                _ = BroadcastStateAsync();
                await WriteJsonAsync(context, new
                {
                    success = ok,
                    pendingAiProposals = _aiCopilot.GetPendingConfigProposals()
                });
            });

            app.MapPost("/api/galnet/refresh", async (HttpContext context) =>
            {
                var (ok, message) = await _galnetService.RefreshAsync(_configService.Current.InterfaceLanguage, context.RequestAborted);
                await WriteJsonAsync(context, new { ok, message, count = _galnetService.Articles.Count });
            });

            app.MapPost("/api/galpedia/lookup", async (HttpContext context) =>
            {
                if (Galpedia is null || !_configService.Current.EnableGalpedia)
                {
                    await WriteJsonAsync(context, new { ok = false, message = "Galpedia is disabled in Settings" });
                    return;
                }
                using var doc = await TryReadJsonBodyAsync(context);
                string station = doc is not null ? (JsonElementExtensions.GetStr(doc.RootElement, "station")?.Trim() ?? "") : "";
                if (string.IsNullOrWhiteSpace(station))
                    station = _fileWatcher.State.StationName;
                var entry = await Galpedia.LookupStationAsync(station, _configService.Current.InterfaceLanguage, context.RequestAborted);
                await WriteJsonAsync(context, new { ok = true, entry });
            });

            app.MapPost("/api/galpedia/speak", async (HttpContext context) =>
            {
                if (_alertSpeech is null)
                {
                    await WriteJsonAsync(context, new { ok = false, speaking = false });
                    return;
                }
                using var doc = await TryReadJsonBodyAsync(context);
                bool stop = doc is not null && GetOptionalBool(doc.RootElement, "stop") == true;
                if (stop)
                {
                    _alertSpeech.StopSpeaking();
                    await WriteJsonAsync(context, new { ok = true, speaking = false });
                    return;
                }
                var entry = Galpedia?.CurrentEntry;
                if (entry is null || !entry.Found || string.IsNullOrWhiteSpace(entry.Summary))
                {
                    await WriteJsonAsync(context, new { ok = false, speaking = false });
                    return;
                }
                string spoken = string.IsNullOrWhiteSpace(entry.Subtitle)
                    ? $"{entry.Title}. {entry.Summary}"
                    : $"{entry.Title}, {entry.Subtitle}. {entry.Summary}";
                _alertSpeech.SpeakCustomText(spoken);
                await WriteJsonAsync(context, new { ok = true, speaking = true });
            });

            app.MapPost("/api/galaxy-status/refresh", async (HttpContext context) =>
            {
                var snap = await _galaxyStatus.RefreshAsync(context.RequestAborted);
                await WriteJsonAsync(context, new { ok = true, serverMessage = snap.ServerMessage });
            });

            app.MapPost("/api/theme", async (HttpContext context) =>
            {
                using var doc = await TryReadJsonBodyAsync(context);
                if (doc is null)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { ok = false, message = "Invalid JSON payload." });
                    return;
                }

                string? hex = JsonElementExtensions.GetStr(doc.RootElement, "accentHex")?.Trim();
                if (!IsValidHexColor(hex))
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { ok = false, message = "Invalid hex color." });
                    return;
                }

                _configService.Current.ThemeAccentHex = hex!;
                _configService.Current.ThemeSecondaryHex = hex!;
                _configService.Save();
                _fileWatcher.RefreshState();
                await WriteJsonAsync(context, new { ok = true });
            });

            app.MapPost("/api/alerts/dismiss", async (HttpContext context) =>
            {
                using var doc = await TryReadJsonBodyAsync(context);
                string? id = doc is not null ? JsonElementExtensions.GetStr(doc.RootElement, "id")?.Trim() : null;
                bool dismissed = !string.IsNullOrWhiteSpace(id)
                    ? _alertService.DismissActiveAlert(id)
                    : _alertService.DismissAllActiveAlerts() > 0;
                await WriteJsonAsync(context, new { ok = true, dismissed });
            });

            app.MapPost("/api/client-error", async (HttpContext context) =>
            {
                long currentMinute = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
                if (Interlocked.Exchange(ref _clientErrorWindowMinute, currentMinute) != currentMinute)
                    Interlocked.Exchange(ref _clientErrorWindowCount, 0);

                if (Interlocked.Increment(ref _clientErrorWindowCount) > 20)
                {
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    return;
                }

                using var doc = await TryReadJsonBodyAsync(context);
                if (doc is null)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                string msg = (JsonElementExtensions.GetStr(doc.RootElement, "message") ?? "Unknown Web HUD error").Replace('\r', ' ').Replace('\n', ' ').Trim();
                string source = (JsonElementExtensions.GetStr(doc.RootElement, "source") ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
                string stack = (JsonElementExtensions.GetStr(doc.RootElement, "stack") ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
                if (msg.Length > 300) msg = msg[..300];
                if (source.Length > 160) source = source[..160];
                if (stack.Length > 800) stack = stack[..800];

                AppDiagnosticsLogger.Warn(
                    "WebHUD",
                    string.IsNullOrEmpty(stack)
                        ? $"{msg} ({source})"
                        : $"{msg} ({source})\n  {stack.Replace("\n", "\n  ")}");
                await WriteJsonAsync(context, new { ok = true });
            });

            app.MapPost("/api/macro/cancel", async (HttpContext context) =>
            {
                bool cancelled = _inputSimulator.CancelActiveMacro();
                _ = BroadcastStateAsync();
                await WriteJsonAsync(context, new { success = true, cancelled });
            });

            app.MapPost("/api/voice-macros", async (HttpContext context) =>
            {
                using var doc = await TryReadJsonBodyAsync(context);
                if (doc is null)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { success = false, message = "Invalid JSON payload." });
                    return;
                }

                var root = doc.RootElement;
                string action = (JsonElementExtensions.GetStr(root, "action") ?? "add").Trim().ToLowerInvariant();
                int index = root.TryGetProperty("index", out var idxProp) && idxProp.ValueKind == JsonValueKind.Number && idxProp.TryGetInt32(out int idxVal)
                    ? idxVal
                    : -1;
                string trigger = (JsonElementExtensions.GetStr(root, "triggerPhrase") ?? "").Trim();
                string rawSteps = (JsonElementExtensions.GetStr(root, "steps") ?? "").Trim();
                string confirm = (JsonElementExtensions.GetStr(root, "spokenConfirmation") ?? "").Trim();

                if (action == "reset")
                {
                    lock (ConfigService.StateSyncRoot)
                        _configService.Current.AiVoiceMacros = VoiceMacroDefinition.CreateDefaults();
                    _configService.Save();
                    VoiceMacrosUpdated?.Invoke();
                    _ = BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = true, message = "Voice macros reset." });
                    return;
                }

                if (action == "delete")
                {
                    bool removed = false;
                    lock (ConfigService.StateSyncRoot)
                    {
                        var list = _configService.Current.AiVoiceMacros;
                        if (list is not null && index >= 0 && index < list.Count)
                        {
                            list.RemoveAt(index);
                            removed = true;
                        }
                    }
                    if (!removed)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { success = false, message = "Macro index not found." });
                        return;
                    }
                    _configService.Save();
                    VoiceMacrosUpdated?.Invoke();
                    _ = BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = true, message = "Macro removed." });
                    return;
                }

                if (string.IsNullOrWhiteSpace(trigger) || trigger.Length > 200)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { success = false, message = "Trigger phrase must be 1..200 characters." });
                    return;
                }

                var (validSteps, normalizedSteps, stepsError) = InputSimulatorService.ValidateAndNormalizeMacroSteps(rawSteps);
                if (!validSteps)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { success = false, message = stepsError });
                    return;
                }

                bool limitReached = false;
                lock (ConfigService.StateSyncRoot)
                {
                    var list = _configService.Current.AiVoiceMacros ??= new List<VoiceMacroDefinition>();
                    var entry = new VoiceMacroDefinition
                    {
                        TriggerPhrase = trigger,
                        Steps = normalizedSteps,
                        SpokenConfirmation = confirm.Length > 200 ? confirm[..200] : confirm
                    };
                    if (action == "update" && index >= 0 && index < list.Count)
                        list[index] = entry;
                    else if (list.Count >= 24)
                        limitReached = true;
                    else
                        list.Add(entry);
                }
                if (limitReached)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { success = false, message = "Maximum of 24 voice macros reached." });
                    return;
                }
                _configService.Save();
                VoiceMacrosUpdated?.Invoke();
                _ = BroadcastStateAsync();
                await WriteJsonAsync(context, new { success = true, message = "Macro saved." });
            });

            app.MapGet("/api/logbook/entries", async (HttpContext context) =>
            {
                var entries = CommanderLogbook?.GetEntries() ?? Array.Empty<CommanderLogbookEntry>();
                await WriteJsonAsync(context, new { success = true, entries }, camelCase: true);
            });

            app.MapPost("/api/logbook/generate", async (HttpContext context) =>
            {
                if (CommanderLogbook is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { success = false, message = "Logbook service unavailable." });
                    return;
                }

                using var doc = await TryReadJsonBodyAsync(context);
                string scope = doc is not null ? (JsonElementExtensions.GetStr(doc.RootElement, "scope") ?? "session") : "session";
                bool useAi = doc is not null &&
                             doc.RootElement.TryGetProperty("useAi", out var aiProp) &&
                             aiProp.ValueKind == JsonValueKind.True;

                var (ok, entry, msg) = await CommanderLogbook.GenerateEntryAsync(scope, useAi, context.RequestAborted);
                _ = BroadcastStateAsync();
                await WriteJsonAsync(context, new { success = ok, entry, message = msg }, camelCase: true);
            });

            app.MapPost("/api/logbook/delete", async (HttpContext context) =>
            {
                if (CommanderLogbook is null)
                {
                    await WriteJsonAsync(context, new { success = false });
                    return;
                }

                using var doc = await TryReadJsonBodyAsync(context);
                string? id = doc is not null ? JsonElementExtensions.GetStr(doc.RootElement, "id") : null;
                bool deleted = CommanderLogbook.DeleteEntry(id);
                if (deleted)
                    _ = BroadcastStateAsync();
                await WriteJsonAsync(context, new { success = deleted });
            });

            app.MapGet("/api/screenshots/recent", async (HttpContext context) =>
            {
                var recent = ScreenshotManager?.GetRecentScreenshots() ?? Array.Empty<ProcessedScreenshotItem>();
                await WriteJsonAsync(context, new { success = true, recent }, camelCase: true);
            });

            app.MapGet("/api/powerplay/tactical", async (HttpContext context) =>
            {
                var pp = PowerplayTactical?.Current ?? PowerplayTacticalSnapshot.Empty;
                await WriteJsonAsync(context, new { success = true, powerplay = pp }, camelCase: true);
            });

            app.MapGet("/api/bgs/watchlist", async (HttpContext context) =>
            {
                await WriteJsonAsync(context, new
                {
                    success = true,
                    items = _fileWatcher.State.WatchedBgsFactions,
                    recentChanges = _eliteBgsWatchlist?.RecentChanges ?? Array.Empty<BgsWatchChangeEvent>(),
                    lastTickUtc = _galaxyStatus.Current.LastBgsTickUtc
                }, camelCase: true);
            });

            app.MapGet("/api/wing/status", async (HttpContext context) =>
            {
                var wing = WingSync?.Current ?? WingSyncSnapshot.Empty;
                await WriteJsonAsync(context, new { success = true, wing }, camelCase: true);
            });

            app.Map("/ws/wing", async (HttpContext context) =>
            {
                var cfg = _configService.Current;
                if (!cfg.EnableWingSync ||
                    !string.Equals(cfg.WingSyncMode, "host", StringComparison.OrdinalIgnoreCase) ||
                    WingSync is null)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                if (!context.WebSockets.IsWebSocketRequest)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                using var ws = await context.WebSockets.AcceptWebSocketAsync();
                await WingSync.HandleHostSocketAsync(ws, context.RequestAborted).ConfigureAwait(false);
            });
    }
}
