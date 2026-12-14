// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/WebServer/WebServerService.Endpoints.Tactical.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: HTTP routes for combat/AX, emergency rescue, GCZ, Powerplay, wing sync, recorder, plugins, health, and binds.
//              
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using HUDnopy.Models;

namespace HUDnopy.Services;

public partial class WebServerService
{
    private void MapTacticalAndSurvivalEndpoints(WebApplication app)
    {
            app.MapPost("/api/pips/preset", async (HttpContext context) =>
            {
                string preset = "balanced";
                var (isValidBody, doc) = await TryReadOptionalJsonBodyAsync(context);
                if (!isValidBody)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { success = false, message = "Invalid JSON payload." }, camelCase: true);
                    return;
                }
                using (doc)
                {
                    if (doc is not null)
                        preset = JsonElementExtensions.GetStr(doc.RootElement, "preset") ?? "balanced";
                }

                if (!await _pipPresetLock.WaitAsync(TimeSpan.FromMilliseconds(250), context.RequestAborted).ConfigureAwait(false))
                {
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    await WriteJsonAsync(context, new { success = false, message = "PIP sequence already in progress." }, camelCase: true);
                    return;
                }
                try
                {
                    IReadOnlyList<string> seq = PipAdvisorEngine.GetPresetSequence(preset);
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
                }
                finally
                {
                    _pipPresetLock.Release();
                }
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
                if (!doc.RootElement.TryGetProperty("enabled", out var en) ||
                    en.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { success = false, message = "Boolean 'enabled' property is required." }, camelCase: true);
                    return;
                }
                bool enabled = en.ValueKind == JsonValueKind.True;
                bool ok = _declarativePlugins.SetPluginEnabled(id, enabled);
                _ = BroadcastStateAsync();
                await WriteJsonAsync(context, new
                {
                    success = ok,
                    plugins = _declarativePlugins.GetPluginSummaries()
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

            app.MapGet("/api/emergency/status", async (HttpContext context) =>
            {
                var canopy = CanopyBreach?.Current ?? CanopyBreachSnapshot.Empty;
                var rescue = EmergencyRescueService.BuildSnapshot(_fileWatcher.State, canopy);
                await WriteJsonAsync(context, new { success = true, rescue, canopy }, camelCase: true);
            });

            app.MapPost("/api/emergency/find-repair", async (HttpContext context) =>
            {
                if (CanopyBreach is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false }, camelCase: true);
                    return;
                }

                await CanopyBreach.RefreshNearestRepairStationAsync(context.RequestAborted).ConfigureAwait(false);
                await WriteJsonAsync(context, new { ok = true, canopy = CanopyBreach.Current }, camelCase: true);
            });

            app.MapGet("/api/gcz/status", async (HttpContext context) =>
            {
                var gcz = GroundCz?.Current ?? GroundConflictZoneSnapshot.Empty;
                await WriteJsonAsync(context, new { success = true, gcz }, camelCase: true);
            });

            app.MapPost("/api/gcz/outcome", async (HttpContext context) =>
            {
                if (GroundCz is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false }, camelCase: true);
                    return;
                }

                using var doc = await TryReadJsonBodyAsync(context);
                string outcome = doc is not null ? (JsonElementExtensions.GetStr(doc.RootElement, "outcome") ?? "") : "";
                if (string.Equals(outcome, "win", StringComparison.OrdinalIgnoreCase))
                    GroundCz.RecordRoundOutcome(won: true);
                else if (string.Equals(outcome, "loss", StringComparison.OrdinalIgnoreCase))
                    GroundCz.RecordRoundOutcome(won: false);
                else if (string.Equals(outcome, "reset", StringComparison.OrdinalIgnoreCase))
                    GroundCz.ResetSession();

                await WriteJsonAsync(context, new { ok = true, gcz = GroundCz.Current }, camelCase: true);
            });

            app.MapGet("/api/system/health", async (HttpContext context) =>
            {
                var snap = SystemHealth?.Current ?? ProcessNetworkHealthSnapshot.Empty;
                await WriteJsonAsync(context, new { success = true, health = snap }, camelCase: true);
            });

            app.MapPost("/api/system/health/sample", async (HttpContext context) =>
            {
                if (SystemHealth is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false }, camelCase: true);
                    return;
                }

                var snap = await SystemHealth.SampleNowAsync(forceNetworkProbe: true, context.RequestAborted).ConfigureAwait(false);
                await WriteJsonAsync(context, new { ok = true, health = snap }, camelCase: true);
            });

            app.MapGet("/api/binds/vault", async (HttpContext context) =>
            {
                var snap = BindsLauncher?.Current ?? BindsLauncherSnapshot.Empty;
                await WriteJsonAsync(context, new { success = true, vault = snap }, camelCase: true);
            });

            app.MapPost("/api/binds/backup", async (HttpContext context) =>
            {
                if (BindsLauncher is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false }, camelCase: true);
                    return;
                }

                using var doc = await TryReadJsonBodyAsync(context);
                string reason = (doc is not null ? (JsonElementExtensions.GetStr(doc.RootElement, "reason") ?? "web") : "web")
                    .Replace("\r", " ", StringComparison.Ordinal)
                    .Replace("\n", " ", StringComparison.Ordinal)
                    .Trim();
                if (reason.Length > 80)
                    reason = reason[..80];
                else if (reason.Length == 0)
                    reason = "web";
                bool force = doc is not null &&
                             doc.RootElement.TryGetProperty("force", out var forceProp) &&
                             forceProp.ValueKind == JsonValueKind.True;
                var (created, msg, entry) = BindsLauncher.CreateBackupIfChanged(reason, force);
                await WriteJsonAsync(context, new { ok = true, created, message = msg, entry, vault = BindsLauncher.Current }, camelCase: true);
            });

            app.MapGet("/api/tactical/ax", async (HttpContext context) =>
            {
                await WriteJsonAsync(context, new
                {
                    success = true,
                    antiXeno = AntiXenoTactical?.CurrentSnapshot ?? AntiXenoTacticalSnapshot.Empty
                }, camelCase: true);
            });

            app.MapPost("/api/tactical/ax/action", async (HttpContext context) =>
            {
                if (AntiXenoTactical is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false }, camelCase: true);
                    return;
                }

                using var doc = await TryReadJsonBodyAsync(context);
                string action = doc is not null && doc.RootElement.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String
                    ? a.GetString() ?? ""
                    : "";

                if (string.Equals(action, "reset", StringComparison.OrdinalIgnoreCase))
                    AntiXenoTactical.ResetSession();
                else
                    AntiXenoTactical.ClearCaustic();

                await WriteJsonAsync(context, new
                {
                    ok = true,
                    antiXeno = AntiXenoTactical.CurrentSnapshot
                }, camelCase: true);
            });


            app.MapPost("/api/combat/reset", async (HttpContext context) =>
            {
                _fileWatcher.ResetCombatSession();
                await WriteJsonAsync(context, new { success = true });
            });

            app.MapPost("/api/afk-guardian/control", async (HttpContext context) =>
            {
                if (AfkGuardian is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false, success = false }, camelCase: true);
                    return;
                }

                bool acknowledge = false;
                bool toggle = false;
                bool? enabled = null;
                double? fuelPct = null;
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is not null && doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        var root = doc.RootElement;
                        if (root.TryGetProperty("acknowledge", out var ack) && ack.ValueKind == JsonValueKind.True)
                            acknowledge = true;
                        if (root.TryGetProperty("toggle", out var tg) && tg.ValueKind == JsonValueKind.True)
                            toggle = true;
                        if (root.TryGetProperty("enabled", out var en) &&
                            (en.ValueKind == JsonValueKind.True || en.ValueKind == JsonValueKind.False))
                            enabled = en.GetBoolean();
                        if (root.TryGetProperty("fuelThresholdPercent", out var ft) && ft.TryGetDouble(out double fv))
                            fuelPct = fv;
                    }
                }

                if (fuelPct is double fp)
                    AfkGuardian.SetFuelThresholdPercent(fp);

                AfkGuardianSnapshot snap = acknowledge
                    ? AfkGuardian.AcknowledgeAlarm()
                    : toggle
                        ? AfkGuardian.ToggleEnabled()
                        : (enabled.HasValue ? AfkGuardian.SetEnabled(enabled.Value) : AfkGuardian.GetSnapshot());

                OnBroadcastRequested();
                await WriteJsonAsync(context, new { ok = true, success = true, afkGuardian = snap }, camelCase: true);
            });

            app.MapPost("/api/notoriety/adjust", async (HttpContext context) =>
            {
                var svc = NotorietyTracker;
                if (svc is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { success = false, message = "NotorietyTracker unavailable." });
                    return;
                }

                string action;
                int? level;
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { success = false, message = "Invalid JSON object payload." });
                        return;
                    }
                    action = (JsonElementExtensions.GetStr(doc.RootElement, "action") ?? "").Trim().ToLowerInvariant();
                    level = JsonElementExtensions.GetInt(doc.RootElement, "level");
                }

                var snap = action switch
                {
                    "inc" => svc.AdjustNotoriety(1),
                    "dec" => svc.AdjustNotoriety(-1),
                    "reset" => svc.ResetNotoriety(),
                    "set" when level.HasValue => svc.SetNotoriety(level.Value),
                    _ => null
                };

                if (snap is null)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { success = false, message = "Unknown action. Expected inc, dec, reset, or set." });
                    return;
                }

                await WriteJsonAsync(context, new { success = true, notoriety = snap }, camelCase: true);
            });

            app.MapPost("/api/slf-crew/audit", async (HttpContext context) =>
            {
                var svc = SlfCrewTracker;
                if (svc is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { success = false, message = "SlfCrewTracker unavailable." });
                    return;
                }

                var snap = await svc.AuditHistoricalJournalsAsync(
                    _configService.Current.JournalFolderPath,
                    CommanderProfiles?.ActiveFid,
                    ct: context.RequestAborted).ConfigureAwait(false);
                await WriteJsonAsync(context, new { success = true, slfCrew = snap }, camelCase: true);
            });

            app.MapPost("/api/combat/post-mortem/clear", async (HttpContext context) =>
            {
                if (CombatPostMortem is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { success = false, ok = false }, camelCase: true);
                    return;
                }

                var privacy = _streamerPrivacy;
                bool privacyActive = privacy?.IsActiveForSurface("web") == true;
                var privacySettings = privacy?.GetSettings();
                bool hideLoc = privacyActive && privacySettings?.HideLocation == true;
                bool hideTargets = privacyActive && privacySettings?.HideTargetsAndCmdr == true;

                _ = CombatPostMortem.ClearHistory();
                var snap = CombatPostMortem.GetSnapshot(hideLoc, _configService.Current.InterfaceLanguage, hideTargets);
                OnBroadcastRequested();
                await WriteJsonAsync(context, new { success = true, ok = true, combatPostMortem = snap }, camelCase: true);
            });

            app.MapPost("/api/cqc/audit", async (HttpContext context) =>
            {
                if (CqcTracker is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { success = false, ok = false }, camelCase: true);
                    return;
                }

                var snap = await CqcTracker.AuditHistoricalCqcAsync(
                    _configService.Current.JournalFolderPath,
                    _fileWatcher.State.CommanderFid,
                    context.RequestAborted).ConfigureAwait(false);
                OnBroadcastRequested();
                await WriteJsonAsync(context, new { success = true, ok = true, cqcTracker = snap }, camelCase: true);
            });

            app.MapPost("/api/cqc/match", async (HttpContext context) =>
            {
                if (CqcTracker is null)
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

                var r = doc.RootElement;
                string mode = JsonElementExtensions.GetStr(r, "mode") ?? "Deathmatch";
                string map = JsonElementExtensions.GetStr(r, "map") ?? "Unknown Arena";
                int kills = JsonElementExtensions.GetInt(r, "kills") ?? 0;
                int deaths = JsonElementExtensions.GetInt(r, "deaths") ?? 0;
                bool won = r.TryGetProperty("won", out var w) && w.ValueKind == JsonValueKind.True;

                var snap = CqcTracker.AddManualMatch(mode, map, kills, deaths, won);
                OnBroadcastRequested();
                await WriteJsonAsync(context, new { success = true, ok = true, cqcTracker = snap }, camelCase: true);
            });
    }
}
