// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/WebServer/WebServerService.Endpoints.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: HTTP GET/POST route registrations for Web HUD assets, telemetry,
//              external integrations, cockpit radio, audio mixer, and COVAS AI.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using HUDnopy.Localization;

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
        PrecompressedAsset? obsJsAsset = null,
        FrozenDictionary<string, byte[]>? pngIcons = null)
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
                bool obsEnabled;
                lock (ConfigService.StateSyncRoot)
                    obsEnabled = _configService.Current.EnableObsOverlay;
                if (!obsEnabled || obsHtmlAsset is null)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return Task.CompletedTask;
                }
                return obsHtmlAsset.WriteAsync(context);
            });

            app.MapGet("/obs-overlay.js", context =>
            {
                bool obsEnabled;
                lock (ConfigService.StateSyncRoot)
                    obsEnabled = _configService.Current.EnableObsOverlay;
                if (!obsEnabled || obsJsAsset is null)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return Task.CompletedTask;
                }
                return obsJsAsset.WriteAsync(context);
            });

            app.MapGet("/api/obs-state", async context =>
            {
                bool obsEnabled;
                string accentHex;
                string secondaryHex;
                string interfaceLanguage;
                lock (ConfigService.StateSyncRoot)
                {
                    var cfg = _configService.Current;
                    obsEnabled = cfg.EnableObsOverlay;
                    accentHex = cfg.ThemeAccentHex;
                    secondaryHex = cfg.ThemeSecondaryHex;
                    interfaceLanguage = cfg.InterfaceLanguage;
                }
                if (!obsEnabled)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                var fl = FlightTranslations.ForLanguage(interfaceLanguage);
                var rawSt = _fileWatcher.State;
                var privacy = _streamerPrivacy;
                bool privacyActive = privacy?.IsActiveForSurface("obs") == true;
                var st = privacy is not null ? privacy.CreateSanitizedSnapshot(rawSt, "obs") : rawSt;
                var radio = CockpitRadio?.GetStatus();
                var (rawPrompt, rawReply, replyUtc) = _aiCopilot.LastCovasExchange;
                string prompt = privacy is not null ? privacy.RedactFreeText(rawPrompt, rawSt, "obs") : rawPrompt;
                string reply = privacy is not null ? privacy.RedactFreeText(rawReply, rawSt, "obs") : rawReply;
                int hullPct = -1;
                if (st.HasHullTelemetry && double.IsFinite(st.HullHealth))
                {
                    double clampedHull = Math.Clamp(st.HullHealth, 0, 100);
                    hullPct = clampedHull > 0 && clampedHull < 1 ? 1 : (int)Math.Floor(clampedHull);
                }
                int fuelPct = !st.InSRV && st.HasFuelTelemetry && st.HasFuelCapacity && double.IsFinite(st.FuelMax) && st.FuelMax > 0 && double.IsFinite(st.FuelMain) && st.FuelMain >= 0
                    ? (int)Math.Round(Math.Clamp(st.FuelMain / st.FuelMax * 100.0, 0, 100))
                    : -1;

                await WriteJsonAsync(context, new
                {
                    accentHex,
                    secondaryHex,
                    language = interfaceLanguage,
                    labels = new
                    {
                        ship = fl["obsLabelShip"],
                        system = fl["obsLabelSystem"],
                        unsoldData = fl["obsLabelUnsoldData"],
                        session = fl["obsLabelSession"],
                        radio = fl["obsLabelRadio"],
                        covas = fl["obsLabelCovas"],
                        hull = fl["overlayHullShort"],
                        fuel = fl["overlayFuelShort"],
                        shd = fl["overlayShdShort"],
                        up = fl["overlayShieldUp"],
                        down = fl["overlayShieldDown"],
                        deepSpace = fl["obsDeepSpace"],
                        standby = fl["obsStandby"],
                        systems = fl["obsSystemsCount"],
                        cartography = fl["obsCartographyLabel"],
                        covasReady = fl["obsCovasReady"],
                        cmdr = fl["obsCmdrPrefix"]
                    },
                    privacyActive,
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
                    if (!File.Exists(path) || JournalEventHelpers.HasReparsePointInPath(path)) { context.Response.StatusCode = 404; return; }
                    template = await File.ReadAllTextAsync(path, context.RequestAborted);
                    Volatile.Write(ref _cachedManifestTemplate, template);
                }
                string accentHex = ReadConfigLocked(static c => c.ThemeAccentHex) ?? "#FF7100";
                var cached = Volatile.Read(ref _cachedManifestAsset);
                if (cached is null || !string.Equals(cached.AccentHex, accentHex, StringComparison.OrdinalIgnoreCase))
                {
                    string text = template.Replace("#FF7100", accentHex, StringComparison.OrdinalIgnoreCase);
                    cached = new ManifestAssetCache(accentHex, new PrecompressedAsset(text, "application/manifest+json; charset=utf-8"));
                    Volatile.Write(ref _cachedManifestAsset, cached);
                }
                await cached.Asset.WriteAsync(context);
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
            foreach (string pngName in new[] { "icon-192.png", "icon-512.png", "apple-touch-icon.png" })
            {
                string capturedPng = pngName;
                app.MapGet($"/{capturedPng}", async context =>
                {
                    if (pngIcons is null || !pngIcons.TryGetValue(capturedPng, out byte[]? bytes))
                    {
                        context.Response.StatusCode = StatusCodes.Status404NotFound;
                        return;
                    }
                    context.Response.ContentType = "image/png";
                    context.Response.Headers["Cache-Control"] = "public, max-age=86400";
                    await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
                });
            }

            app.MapPost("/api/radio", async (HttpContext context) =>
            {
                string action;
                string stationId;
                int? volume;
                string dspMode;
                int? sleepMinutes;
                bool? optAutoDuck, optSquelch, optCombatDuck, optWitchspace, optAutoContext;
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { success = false, message = "Invalid JSON object payload." });
                        return;
                    }
                    action = (JsonElementExtensions.GetStr(doc.RootElement, "action") ?? "").Trim().ToLowerInvariant();
                    stationId = (JsonElementExtensions.GetStr(doc.RootElement, "stationId") ?? "").Trim();
                    volume = JsonElementExtensions.GetInt(doc.RootElement, "volume");
                    dspMode = (JsonElementExtensions.GetStr(doc.RootElement, "dspMode") ?? "").Trim();
                    sleepMinutes = JsonElementExtensions.GetInt(doc.RootElement, "sleepMinutes");
                    optAutoDuck = GetOptionalBool(doc.RootElement, "autoDuck");
                    optSquelch = GetOptionalBool(doc.RootElement, "squelch");
                    optCombatDuck = GetOptionalBool(doc.RootElement, "combatDuck");
                    optWitchspace = GetOptionalBool(doc.RootElement, "witchspaceStatic");
                    optAutoContext = GetOptionalBool(doc.RootElement, "autoContext");
                }
                var radio = CockpitRadio;
                if (radio is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { success = false, message = "Cockpit Radio unavailable." });
                    return;
                }
                if (action == "play")
                {
                    var (ok, msg) = await radio.PlayAsync(stationId);
                    await WriteJsonAsync(context, new { success = ok, message = msg, status = radio.GetStatus() }, camelCase: true);
                }
                else if (action == "next")
                {
                    var (ok, msg) = await radio.PlayNextAsync();
                    await WriteJsonAsync(context, new { success = ok, message = msg, status = radio.GetStatus() }, camelCase: true);
                }
                else if (action == "prev")
                {
                    var (ok, msg) = await radio.PlayPreviousAsync();
                    await WriteJsonAsync(context, new { success = ok, message = msg, status = radio.GetStatus() }, camelCase: true);
                }
                else if (action == "favorite")
                {
                    bool isFav = radio.ToggleFavorite(stationId);
                    await WriteJsonAsync(context, new { success = true, isFavorite = isFav, status = radio.GetStatus(), presets = radio.GetPresetStations() }, camelCase: true);
                }
                else if (action == "dsp" && !string.IsNullOrWhiteSpace(dspMode))
                {
                    radio.SetDspMode(dspMode);
                    await WriteJsonAsync(context, new { success = true, status = radio.GetStatus() }, camelCase: true);
                }
                else if (action == "sleep" && sleepMinutes.HasValue)
                {
                    radio.SetSleepTimerMinutes(sleepMinutes.Value);
                    await WriteJsonAsync(context, new { success = true, status = radio.GetStatus() }, camelCase: true);
                }
                else if (action == "options")
                {
                    lock (ConfigService.StateSyncRoot)
                    {
                        var cfg = _configService.Current;
                        if (optAutoDuck.HasValue) cfg.RadioAutoDuckEnabled = optAutoDuck.Value;
                        if (optSquelch.HasValue) cfg.RadioSquelchEnabled = optSquelch.Value;
                        if (optCombatDuck.HasValue) cfg.RadioCombatDuckEnabled = optCombatDuck.Value;
                        if (optWitchspace.HasValue) cfg.RadioWitchspaceStaticEnabled = optWitchspace.Value;
                        if (optAutoContext.HasValue) cfg.RadioAutoContextEnabled = optAutoContext.Value;
                    }
                    _configService.Save();
                    radio.RefreshDuckingState();
                    await WriteJsonAsync(context, new { success = true, status = radio.GetStatus() }, camelCase: true);
                }
                else if (action == "volume" && volume.HasValue)
                {
                    radio.SetVolumePercent(volume.Value);
                    _configService.Save();
                    await WriteJsonAsync(context, new { success = true, status = radio.GetStatus() }, camelCase: true);
                }
                else if (action == "stop")
                {
                    radio.Stop();
                    await WriteJsonAsync(context, new { success = true, status = radio.GetStatus() }, camelCase: true);
                }
                else
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { success = false, message = "Invalid or incomplete radio action." }, camelCase: true);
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
                int? mv = JsonElementExtensions.GetInt(root, "masterVolume");
                int? vv = JsonElementExtensions.GetInt(root, "voiceVolume");
                int? av = JsonElementExtensions.GetInt(root, "alertsVolume");
                int? rv = JsonElementExtensions.GetInt(root, "radioVolume");
                bool? mm = GetOptionalBool(root, "masterMuted");
                bool? vm = GetOptionalBool(root, "voiceMuted");
                bool? am = GetOptionalBool(root, "alertsMuted");
                bool? rm = GetOptionalBool(root, "radioMuted");
                string? vd = JsonElementExtensions.GetStr(root, "voiceDspMode");
                bool? rb = GetOptionalBool(root, "rogerBeep");
                bool? dc = GetOptionalBool(root, "deckClick");

                bool changed = false;
                lock (ConfigService.StateSyncRoot)
                {
                    var cfg = _configService.Current;
                    if (mv is int mvi)
                    {
                        int clamped = Math.Clamp(mvi, 0, 100);
                        if (cfg.AudioMasterVolumePercent != clamped) { cfg.AudioMasterVolumePercent = clamped; changed = true; }
                    }
                    if (vv is int vvi)
                    {
                        int clamped = Math.Clamp(vvi, 0, 100);
                        if (cfg.AudioVoiceVolumePercent != clamped) { cfg.AudioVoiceVolumePercent = clamped; changed = true; }
                    }
                    if (av is int avi)
                    {
                        int clamped = Math.Clamp(avi, 0, 100);
                        if (cfg.AlertSoundVolumePercent != clamped) { cfg.AlertSoundVolumePercent = clamped; changed = true; }
                    }
                    if (rv is int rvi)
                    {
                        int clamped = Math.Clamp(rvi, 0, 100);
                        if (cfg.RadioVolumePercent != clamped) { cfg.RadioVolumePercent = clamped; changed = true; }
                    }
                    if (mm is bool mmb && cfg.AudioMasterMuted != mmb) { cfg.AudioMasterMuted = mmb; changed = true; }
                    if (vm is bool vmb && cfg.AudioVoiceMuted != vmb) { cfg.AudioVoiceMuted = vmb; changed = true; }
                    if (am is bool amb && cfg.AudioAlertsMuted != amb) { cfg.AudioAlertsMuted = amb; changed = true; }
                    if (rm is bool rmb && cfg.AudioRadioMuted != rmb) { cfg.AudioRadioMuted = rmb; changed = true; }
                    if (!string.IsNullOrWhiteSpace(vd))
                    {
                        string normalizedDsp = AudioPlaybackHelper.NormalizeVoiceDspMode(vd);
                        if (!string.Equals(cfg.AudioVoiceDspMode, normalizedDsp, StringComparison.Ordinal))
                        {
                            cfg.AudioVoiceDspMode = normalizedDsp;
                            changed = true;
                        }
                    }
                    if (rb is bool rbb && cfg.AudioRogerBeepEnabled != rbb) { cfg.AudioRogerBeepEnabled = rbb; changed = true; }
                    if (dc is bool dcb && cfg.AudioDeckClickEnabled != dcb) { cfg.AudioDeckClickEnabled = dcb; changed = true; }
                }

                if (changed)
                    _configService.Save();
                CockpitRadio?.RefreshMixerGain();
                if (changed)
                    OnBroadcastRequested();
                await WriteJsonAsync(context, new { success = true }, camelCase: true);
            });

            app.MapGet("/api/state", async context =>
            {
                var payload = BuildFullPayload();
                await WriteJsonAsync(context, payload, WebSnapshotJsonContext.Default.WebFullStatePayload);
            });

            app.MapPost("/api/command/{actionId}", async (HttpContext context, string actionId) =>
            {
                var (privacySettings, privacyActive, _, _, _, _, _) = GetWebPrivacyFlags();
                if (CockpitRadio is not null)
                {
                    var radioRes = await CockpitRadio.TryHandleDeckActionAsync(actionId);
                    if (radioRes.Handled)
                    {
                        string radioMsg = privacyActive
                            ? StreamerPrivacyService.RedactFreeText(radioRes.Message, _fileWatcher.State, privacySettings, "web")
                            : radioRes.Message;
                        await WriteJsonAsync(context, new { success = radioRes.Success, message = radioMsg });
                        return;
                    }
                }
                var (success, message) = await _inputSimulator.ExecuteActionAsync(actionId, context.RequestAborted);
                if (!string.IsNullOrWhiteSpace(message))
                    SetStatusBarMessage(success ? $"✓ {message}" : $"⚠ {message}", notifyDesktop: true);
                var rawState = _fileWatcher.State;
                var state = privacyActive && _streamerPrivacy is not null
                    ? _streamerPrivacy.CreateSanitizedSnapshot(rawState, privacySettings, "web")
                    : rawState;
                string safeMessage = privacyActive
                    ? StreamerPrivacyService.RedactFreeText(message, rawState, privacySettings, "web")
                    : message;
                string language = GetConfigInterfaceLanguage();
                await WriteJsonAsync(context, new
                {
                    success,
                    message = safeMessage,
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
            MapHardwareAndMetricsEndpoints(app);
            MapImmersionAndUtilityEndpoints(app);
            MapMcpEndpoints(app);
    }
}
