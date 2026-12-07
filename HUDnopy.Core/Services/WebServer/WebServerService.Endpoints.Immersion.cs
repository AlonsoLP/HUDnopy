// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/WebServer/WebServerService.Endpoints.Immersion.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: HTTP routes for COVAS AI, vision, GalNet player, Galpedia, logbook, screenshots, checklists, multi-CMDR, notes, and soundboard.
//              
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
    private void MapImmersionAndUtilityEndpoints(WebApplication app)
    {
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

            app.MapGet("/api/accessibility/head-tracking", async (HttpContext context) =>
            {
                var snap = HeadTracking?.CurrentState ?? HeadTrackingOverlayState.Inactive;
                await WriteJsonAsync(context, new { success = true, headTracking = snap }, camelCase: true);
            });

            app.MapGet("/api/vision/mission-board", async (HttpContext context) =>
            {
                await WriteJsonAsync(context, new { success = true, result = SpecializedVision?.LastMissionScan }, camelCase: true);
            });

            app.MapPost("/api/vision/mission-board", async (HttpContext context) =>
            {
                if (SpecializedVision is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false, summary = "Specialized vision service unavailable." }, camelCase: true);
                    return;
                }

                var (ok, summary, result) = await SpecializedVision.ScanMissionBoardAsync(speakSummary: false, context.RequestAborted).ConfigureAwait(false);
                await WriteJsonAsync(context, new { ok, summary, result }, camelCase: true);
            });

            app.MapGet("/api/vision/pioneer-finds", async (HttpContext context) =>
            {
                await WriteJsonAsync(context, new
                {
                    success = true,
                    lastScan = SpecializedVision?.LastPioneerScan,
                    items = SpecializedVision?.SavedPioneerFinds ?? Array.Empty<PioneerShopItem>()
                }, camelCase: true);
            });

            app.MapPost("/api/vision/pioneer", async (HttpContext context) =>
            {
                if (SpecializedVision is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false, summary = "Specialized vision service unavailable." }, camelCase: true);
                    return;
                }

                var (ok, summary, result) = await SpecializedVision.ScanPioneerOrBartenderAsync(speakSummary: false, context.RequestAborted).ConfigureAwait(false);
                await WriteJsonAsync(context, new { ok, summary, result }, camelCase: true);
            });

            app.MapPost("/api/vision/pioneer-share", async (HttpContext context) =>
            {
                if (SpecializedVision is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false, message = "Specialized vision service unavailable." }, camelCase: true);
                    return;
                }

                using var doc = await TryReadJsonBodyAsync(context);
                string itemId = doc is not null ? (JsonElementExtensions.GetStr(doc.RootElement, "itemId") ?? "") : "";
                var (ok, message) = await SpecializedVision.SharePioneerFindToDiscordAsync(itemId, context.RequestAborted).ConfigureAwait(false);
                await WriteJsonAsync(context, new { ok, message }, camelCase: true);
            });

            app.MapPost("/api/vision/pioneer-clear", async (HttpContext context) =>
            {
                SpecializedVision?.ClearSavedPioneerFinds();
                await WriteJsonAsync(context, new { ok = true }, camelCase: true);
            });

            app.MapGet("/api/checklist/state", async (HttpContext context) =>
            {
                var snap = FlightChecklist?.Current ?? FlightChecklistSnapshot.Empty;
                await WriteJsonAsync(context, new { success = true, checklist = snap }, camelCase: true);
            });

            app.MapPost("/api/checklist/action", async (HttpContext context) =>
            {
                if (FlightChecklist is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false }, camelCase: true);
                    return;
                }

                using var doc = await TryReadJsonBodyAsync(context);
                string action = doc is not null ? (JsonElementExtensions.GetStr(doc.RootElement, "action") ?? "") : "";
                string profileId = doc is not null ? (JsonElementExtensions.GetStr(doc.RootElement, "profileId") ?? "") : "";
                string itemId = doc is not null ? (JsonElementExtensions.GetStr(doc.RootElement, "itemId") ?? "") : "";
                string label = doc is not null ? (JsonElementExtensions.GetStr(doc.RootElement, "label") ?? "") : "";

                switch (action.Trim().ToLowerInvariant())
                {
                    case "select":
                        FlightChecklist.SelectProfile(profileId);
                        break;
                    case "toggle":
                        FlightChecklist.ToggleItem(itemId);
                        break;
                    case "next":
                        FlightChecklist.CheckNextPending();
                        break;
                    case "reset":
                        FlightChecklist.ResetChecks();
                        break;
                    case "add":
                        FlightChecklist.AddCustomItem(label);
                        break;
                    case "clear-custom":
                        FlightChecklist.ClearCustomItems();
                        break;
                }

                await WriteJsonAsync(context, new { ok = true, checklist = FlightChecklist.Current }, camelCase: true);
            });

            app.MapGet("/api/commanders", async (HttpContext context) =>
            {
                await WriteJsonAsync(context, new
                {
                    success = true,
                    commanderProfiles = CommanderProfiles?.CurrentSnapshot ?? MultiCommanderSnapshot.Empty
                }, camelCase: true);
            });

            app.MapPost("/api/commanders/scan", async (HttpContext context) =>
            {
                if (CommanderProfiles is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false }, camelCase: true);
                    return;
                }

                var snap = CommanderProfiles.ScanJournalFolder();
                await WriteJsonAsync(context, new { ok = true, commanderProfiles = snap }, camelCase: true);
            });

            app.MapPost("/api/commanders/switch", async (HttpContext context) =>
            {
                if (CommanderProfiles is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false }, camelCase: true);
                    return;
                }

                using var doc = await TryReadJsonBodyAsync(context);
                string fid = doc is not null ? (JsonElementExtensions.GetStr(doc.RootElement, "fid") ?? "") : "";
                var (ok, msg) = CommanderProfiles.SwitchCommander(fid);
                await WriteJsonAsync(context, new
                {
                    ok,
                    message = msg,
                    commanderProfiles = CommanderProfiles.CurrentSnapshot
                }, camelCase: true);
            });

            app.MapGet("/api/field-notes", async (HttpContext context) =>
            {
                await WriteJsonAsync(context, new
                {
                    success = true,
                    fieldNotes = FieldNotes?.CurrentSnapshot ?? FieldNotesSnapshot.Empty
                }, camelCase: true);
            });

            app.MapPost("/api/field-notes", async (HttpContext context) =>
            {
                if (FieldNotes is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false }, camelCase: true);
                    return;
                }

                using var doc = await TryReadJsonBodyAsync(context);
                string text = doc is not null ? (JsonElementExtensions.GetStr(doc.RootElement, "text") ?? "") : "";
                var (ok, note, msg) = FieldNotes.AddNote(text);
                await WriteJsonAsync(context, new
                {
                    ok,
                    message = msg,
                    note,
                    fieldNotes = FieldNotes.CurrentSnapshot
                }, camelCase: true);
            });

            app.MapPost("/api/field-notes/delete", async (HttpContext context) =>
            {
                if (FieldNotes is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false }, camelCase: true);
                    return;
                }

                using var doc = await TryReadJsonBodyAsync(context);
                string id = doc is not null ? (JsonElementExtensions.GetStr(doc.RootElement, "id") ?? "") : "";
                bool ok = FieldNotes.DeleteNote(id);
                await WriteJsonAsync(context, new
                {
                    ok,
                    fieldNotes = FieldNotes.CurrentSnapshot
                }, camelCase: true);
            });

            app.MapPost("/api/galnet/player", async (HttpContext context) =>
            {
                if (GalnetPlayer is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false }, camelCase: true);
                    return;
                }

                using var doc = await TryReadJsonBodyAsync(context);
                string action = doc is not null ? (JsonElementExtensions.GetStr(doc.RootElement, "action") ?? "play") : "play";
                int? idx = doc is not null ? JsonElementExtensions.GetInt(doc.RootElement, "index") : null;

                var (ok, msg) = action.ToLowerInvariant() switch
                {
                    "next" => GalnetPlayer.Next(),
                    "prev" or "previous" => GalnetPlayer.Previous(),
                    "pause" or "toggle" => GalnetPlayer.TogglePause(),
                    "stop" => GalnetPlayer.Stop(),
                    _ => GalnetPlayer.Play(idx)
                };

                await WriteJsonAsync(context, new
                {
                    ok,
                    message = msg,
                    galnetPlayer = GalnetPlayer.CurrentSnapshot
                }, camelCase: true);
            });

            app.MapPost("/api/audio/soundboard/preview", async (HttpContext context) =>
            {
                if (CockpitSoundboard is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false }, camelCase: true);
                    return;
                }

                using var doc = await TryReadJsonBodyAsync(context);
                string cueId = doc is not null ? (JsonElementExtensions.GetStr(doc.RootElement, "cueId") ?? "") : "";
                bool ok = CockpitSoundboard.PreviewCue(cueId);
                await WriteJsonAsync(context, new
                {
                    ok,
                    cockpitSoundboard = CockpitSoundboard.CurrentSnapshot
                }, camelCase: true);
            });

            app.MapPost("/api/audio/soundboard/toggle", async (HttpContext context) =>
            {
                if (CockpitSoundboard is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteJsonAsync(context, new { ok = false }, camelCase: true);
                    return;
                }

                using var doc = await TryReadJsonBodyAsync(context);
                bool enabled = doc is not null && GetOptionalBool(doc.RootElement, "enabled") is bool b
                    ? b
                    : !CockpitSoundboard.CurrentSnapshot.Enabled;
                CockpitSoundboard.SetEnabled(enabled);
                await WriteJsonAsync(context, new
                {
                    ok = true,
                    cockpitSoundboard = CockpitSoundboard.CurrentSnapshot
                }, camelCase: true);
            });

    }
}
