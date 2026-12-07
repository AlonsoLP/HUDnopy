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

            MapNavigationAndSpanshEndpoints(app);
            MapOperationsAndCarrierEndpoints(app);
            MapTacticalAndSurvivalEndpoints(app);
            MapImmersionAndUtilityEndpoints(app);
    }
}
