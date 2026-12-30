// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/AiCopilot/AiCopilotService.Actions.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Embedded [[ACTION:...]] execution, instant voice macros, voice
//              timers, screen capture helper, and zero-LLM cockpit telemetry replies.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;
using HUDnopy.Services.AiCopilot;

namespace HUDnopy.Services;

public sealed partial class AiCopilotService
{
    private static readonly FrozenSet<string> DangerousHandsFreeBindings = new[]
    {
        "EjectAllCargo",
        "EjectAllCargo_Buggy",
        "SilentRunning",
        "ToggleButtonUpInput",
        "Macro:SilentEscape"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> VoiceMacroNegationWords = new[]
    {
        "no", "not", "dont", "never", "nunca", "jamas", "tampoco",
        "pas", "jamais", "nicht", "kein", "keine", "nein",
        "не", "нет", "никогда", "nao"
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> VoiceMacroQuestionStarters = new[]
    {
        "porque", "por", "como", "cuando", "cuanto", "donde", "quien", "que", "cual",
        "why", "how", "when", "where", "what", "which", "who", "should", "would", "could", "can", "do", "does", "did", "is", "are",
        "pourquoi", "comment", "quand", "ou", "est",
        "warum", "wie", "wann", "wo", "ist", "sind",
        "почему", "как", "когда", "где", "кто", "что",
        "quanto", "quando", "onde"
    }.ToFrozenSet(StringComparer.Ordinal);

    internal static bool IsDangerousHandsFreeAction(AppConfig cfg, string? actionId, int depth = 0)
    {
        if (string.IsNullOrWhiteSpace(actionId))
            return false;

        string trimmed = actionId.Trim();
        int starIdx = trimmed.LastIndexOf('*');
        if (starIdx > 0 && starIdx < trimmed.Length - 1 &&
            int.TryParse(trimmed.AsSpan(starIdx + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            trimmed = trimmed[..starIdx].TrimEnd();
        }
        if (DangerousHandsFreeBindings.Contains(trimmed))
            return true;

        // Fail closed when recursion depth limit is reached to prevent nested macro bypasses.
        if (depth >= 3)
            return true;

        if (trimmed.StartsWith("Seq:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains(',', StringComparison.Ordinal))
        {
            string rawSeq = trimmed.StartsWith("Seq:", StringComparison.OrdinalIgnoreCase) ? trimmed[4..] : trimmed;
            foreach (string step in rawSeq.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (step.StartsWith("DELAY:", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (IsDangerousHandsFreeAction(cfg, step, depth + 1))
                    return true;
            }
            return false;
        }

        if (trimmed.StartsWith("Macro:", StringComparison.OrdinalIgnoreCase))
        {
            List<DeckMacroDefinition>? macrosSnapshot;
            lock (ConfigService.StateSyncRoot)
                macrosSnapshot = cfg.CustomMacros?.ToList();

            var customMacro = macrosSnapshot?.FirstOrDefault(m =>
                !string.IsNullOrWhiteSpace(m?.Id) &&
                string.Equals(
                    m.Id.StartsWith("Macro:", StringComparison.OrdinalIgnoreCase) ? m.Id : "Macro:" + m.Id,
                    trimmed,
                    StringComparison.OrdinalIgnoreCase));
            if (customMacro is not null && !string.IsNullOrWhiteSpace(customMacro.Steps))
            {
                foreach (string step in customMacro.Steps.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (step.StartsWith("DELAY:", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (IsDangerousHandsFreeAction(cfg, step, depth + 1))
                        return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Captures the primary display via the injected <see cref="IScreenCaptureProvider"/>
    /// for multimodal cockpit screen vision and Discord screenshot actions.
    /// </summary>
    public byte[]? CapturePrimaryScreenJpeg(int maxWidth = 1280, long jpegQuality = 78) =>
        ScreenCaptureProvider?.CapturePrimaryScreenJpeg(maxWidth, jpegQuality);

    private void ScheduleVoiceTimer(TimeSpan delay, string reason, string language)
    {
        CancellationToken token;
        lock (_activeRequestCtsLock)
        {
            if (_disposed)
                return;
            token = _timerCts.Token;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token);
                if (_disposed)
                    return;
                string alert = string.Format(OperationsTranslations.ForLanguage(language)["covasTimerDone"], reason);
                string safeAlert = RedactForDisplayIfPrivacyActive(alert);
                string safeReason = RedactForDisplayIfPrivacyActive(reason);
                InvokeSafe(CopilotMessageAdded, "COVAS ⏱", safeAlert, nameof(CopilotMessageAdded));
                InvokeSafe(TimerCompleted, safeReason, safeAlert, nameof(TimerCompleted));
                bool speakReplies;
                lock (ConfigService.StateSyncRoot)
                    speakReplies = _configService.Current.AiSpeakReplies;
                if (speakReplies)
                    _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(RedactForTtsBeforeNormalize(alert), language));
            }
            catch (OperationCanceledException)
            {
                // Application shutting down.
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("AI.Timer", $"Scheduled COVAS voice timer error: {ex.Message}");
            }
        }, token);
    }

    private async Task<(string CleanProse, string DisplayReply, bool ActionSpoke)> ProcessEmbeddedActionsAsync(
        AppConfig cfg,
        string rawReply,
        bool isHandsFree = false,
        bool allowActions = true,
        CancellationToken ct = default,
        long? expectedCommanderGen = null)
    {
        bool IsCommanderStale() =>
            expectedCommanderGen.HasValue && Volatile.Read(ref _commanderGeneration) != expectedCommanderGen.Value;
        // Strip <think>/<thinking> blocks before parsing any embedded tags so reasoning traces never execute actions or proposals.
        string withoutThink = AiTextUtilities.StripThinkBlocks(rawReply);
        // Always strip any residual [[QUERY:...]] tags; extract [[PROPOSE_CONFIG|...]] only when actions are allowed.
        string sanitized = AiTextUtilities.QueryTagRegex().Replace(withoutThink, "").Trim();
        if (allowActions)
            _proposalManager.ExtractConfigProposals(ref sanitized);

        bool aiAllowActions;
        string interfaceLanguage;
        bool aiSpeakReplies;
        int speechRate;
        bool enableSpanshSystemData;
        bool enableEdsmSync;
        bool enableInaraSync;
        bool enableAiCopilot;
        lock (ConfigService.StateSyncRoot)
        {
            var current = _configService.Current;
            aiAllowActions = cfg.AiAllowActions;
            interfaceLanguage = cfg.InterfaceLanguage;
            aiSpeakReplies = cfg.AiSpeakReplies;
            speechRate = cfg.SpeechRate;
            enableSpanshSystemData = current.EnableSpanshSystemData;
            enableEdsmSync = current.EnableEdsmSync;
            enableInaraSync = current.EnableInaraSync;
            enableAiCopilot = current.EnableAiCopilot;
        }

        if (!allowActions || !aiAllowActions || !sanitized.Contains("ACTION", StringComparison.OrdinalIgnoreCase))
        {
            string cleanOnly = AiTextUtilities.StripInternalTags(sanitized);
            return (cleanOnly, cleanOnly, false);
        }

        var matches = AiTextUtilities.ActionCaptureRegex().Matches(sanitized);
        string cleanText = AiTextUtilities.StripInternalTags(AiTextUtilities.ActionTagRegex().Replace(sanitized, ""));
        var actionLogs = new List<string>();
        bool actionSpoke = false;

        var privacySnap = StreamerPrivacy?.GetSettingsSnapshot();
        bool privacyGlobalActive = privacySnap is { } ps2 && StreamerPrivacyService.ShouldRedact(ps2, "desktop");
        bool hideLocDesktop = privacyGlobalActive && privacySnap!.Value.HideLocation;
        bool hideCarrierDesktop = privacyGlobalActive && privacySnap!.Value.HideCarrier;
        bool hideCreditsDesktop = privacyGlobalActive && privacySnap!.Value.HideCredits;
        int matchCount = Math.Min(matches.Count, 8);
        for (int matchIdx = 0; matchIdx < matchCount; matchIdx++)
        {
            Match m = matches[matchIdx];
            ct.ThrowIfCancellationRequested();
            string kind = m.Groups[1].Value.Trim().ToUpperInvariant();
            string param = AiTextUtilities.TrimOuterQuotes(m.Groups[2].Value);

            switch (kind)
            {
                case "BIND":
                    if (isHandsFree && IsDangerousHandsFreeAction(cfg, param))
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionHandsFreeBlocked(interfaceLanguage, param));
                        break;
                    }
                    var (ok, msg) = await _inputSimulator.ExecuteActionAsync(param, ct).ConfigureAwait(false);
                    actionLogs.Add(ok ? $"⚡ {msg}" : $"⚠ {msg}");
                    break;

                case "GALNET_READ":
                    {
                        if (_galnetService.Articles.Count == 0)
                            await _galnetService.RefreshAsync(interfaceLanguage, ct).ConfigureAwait(false);
                        var articlesSnapshot = _galnetService.Articles;
                        int idx = int.TryParse(param, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n - 1 : 0;
                        if (idx >= 0 && idx < articlesSnapshot.Count)
                        {
                            var art = articlesSnapshot[idx];
                            string fullText = $"{art.Title}. {art.Body}";
                            if (aiSpeakReplies)
                            {
                                _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(fullText, interfaceLanguage));
                                Volatile.Write(ref _lastSpokenReply, fullText);
                                actionSpoke = true;
                            }
                            actionLogs.Add($"📰 GalNet #{idx + 1}: {art.Title}\n{art.Body}");
                        }
                        else
                        {
                            actionLogs.Add(AiCopilotLocalizer.ActionGalnetNotFound(interfaceLanguage, param));
                        }
                        break;
                    }

                case "SPANSH":
                    if (!enableSpanshSystemData)
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionIntegrationDisabled(interfaceLanguage, "Spansh"));
                        break;
                    }
                    if (SpanshServiceRequested is not null)
                    {
                        InvokeSafe(SpanshServiceRequested, param, nameof(SpanshServiceRequested));
                        actionLogs.Add(AiCopilotLocalizer.ActionSpanshSearch(interfaceLanguage, param));
                    }
                    else if (hideLocDesktop)
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionPrivacyBlocked(interfaceLanguage, $"Spansh ({param})"));
                    }
                    else
                    {
                        var state = _fileWatcher.State;
                        var (sOk, results, sMsg) = await _spanshService.SearchNearestServicesAsync(param, state.CurrentSystem, state.StarPos, ct: ct).ConfigureAwait(false);
                        if (sOk && results.Count > 0)
                        {
                            var top = results[0];
                            actionLogs.Add($"🛰 {top.SystemName} — {top.StationName} ({top.DistanceDisplay}, Pad {top.LandingPad})");
                        }
                        else
                        {
                            actionLogs.Add($"⚠ {sMsg}");
                        }
                    }
                    break;

                case "SPANSH_ROUTE":
                    if (!enableSpanshSystemData)
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionIntegrationDisabled(interfaceLanguage, "Spansh"));
                        break;
                    }
                    string[] parts = param.Split(new[] { '|', ':' }, 2, StringSplitOptions.TrimEntries);
                    if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[1]))
                    {
                        InvokeSafe(SpanshRouteRequested, parts[0].ToLowerInvariant(), parts[1], nameof(SpanshRouteRequested));
                        actionLogs.Add(AiCopilotLocalizer.ActionSpanshRoute(interfaceLanguage, parts[0], parts[1]));
                    }
                    break;

                case "SPANSH_ITEM":
                    if (!enableSpanshSystemData)
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionIntegrationDisabled(interfaceLanguage, "Spansh"));
                        break;
                    }
                    string[] itemParts = param.Split('|', 2, StringSplitOptions.TrimEntries);
                    if (itemParts.Length >= 1 && !string.IsNullOrWhiteSpace(itemParts[0]))
                    {
                        bool lyr = itemParts.Length == 2 && bool.TryParse(itemParts[1], out bool b) && b;
                        InvokeSafe(SpanshItemRequested, itemParts[0], lyr, nameof(SpanshItemRequested));
                        actionLogs.Add(AiCopilotLocalizer.ActionSpanshSearch(interfaceLanguage, $"{itemParts[0]}{(lyr ? " (Li Yong-Rui -15%)" : "")}"));
                    }
                    break;

                case "COPY":
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        InvokeSafe(CopySystemRequested, param, nameof(CopySystemRequested));
                        actionLogs.Add(AiCopilotLocalizer.ActionCopied(interfaceLanguage, param));
                    }
                    break;

                case "BOOKMARK":
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        InvokeSafe(SurfaceBookmarkSaveRequested, param, nameof(SurfaceBookmarkSaveRequested));
                        actionLogs.Add(AiCopilotLocalizer.ActionBookmark(interfaceLanguage, param));
                    }
                    break;

                case "NAV_BOOKMARK":
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        InvokeSafe(SurfaceNavigateRequested, param, nameof(SurfaceNavigateRequested));
                        actionLogs.Add(AiCopilotLocalizer.ActionSurfaceCompass(interfaceLanguage, param));
                    }
                    break;

                case "EXPORT_SHIP":
                    if (param.Equals("edsy", StringComparison.OrdinalIgnoreCase) || param.Equals("coriolis", StringComparison.OrdinalIgnoreCase))
                    {
                        InvokeSafe(ExportShipRequested, param.ToLowerInvariant(), nameof(ExportShipRequested));
                        actionLogs.Add(AiCopilotLocalizer.ActionExportShip(interfaceLanguage, param.ToUpperInvariant()));
                    }
                    break;

                case "UI":
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        InvokeSafe(UiNavigationRequested, param.ToLowerInvariant(), nameof(UiNavigationRequested));
                        actionLogs.Add(AiCopilotLocalizer.ActionUiView(interfaceLanguage, param));
                    }
                    break;

                case "SPANSH_TRADE":
                    if (!enableSpanshSystemData)
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionIntegrationDisabled(interfaceLanguage, "Spansh"));
                        break;
                    }
                    InvokeSafe(SpanshTradeRequested, nameof(SpanshTradeRequested));
                    actionLogs.Add(AiCopilotLocalizer.ActionSpanshTrade(interfaceLanguage));
                    break;

                case "SPANSH_MINING":
                    if (!enableSpanshSystemData)
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionIntegrationDisabled(interfaceLanguage, "Spansh"));
                        break;
                    }
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        InvokeSafe(SpanshMiningRequested, param, nameof(SpanshMiningRequested));
                        actionLogs.Add(AiCopilotLocalizer.ActionSpanshMining(interfaceLanguage, param));
                    }
                    break;

                case "COLONISATION_SUPPLIER":
                    if (!enableSpanshSystemData)
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionIntegrationDisabled(interfaceLanguage, "Spansh"));
                        break;
                    }
                    InvokeSafe(ColonisationSupplierRequested, nameof(ColonisationSupplierRequested));
                    actionLogs.Add(AiCopilotLocalizer.ActionSpanshColonisation(interfaceLanguage));
                    break;

                case "WISHLIST_ADD":
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        InvokeSafe(WishlistAddRequested, param, nameof(WishlistAddRequested));
                        actionLogs.Add(AiCopilotLocalizer.ActionWishlistAdd(interfaceLanguage, param));
                    }
                    break;

                case "WISHLIST_CLEAR":
                    if (isHandsFree)
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionHandsFreeBlocked(interfaceLanguage, "WISHLIST_CLEAR"));
                        break;
                    }
                    lock (ConfigService.StateSyncRoot)
                        _configService.Current.EngineeringWishlistBlueprints?.Clear();
                    _configService.Save();
                    InvokeSafe(WishlistAddRequested, "__CLEAR__", nameof(WishlistAddRequested));
                    actionLogs.Add(AiCopilotLocalizer.ActionWishlistCleared(interfaceLanguage));
                    break;

                case "PIP_PRESET":
                    {
                        string preset = (param ?? "balanced").Trim().ToLowerInvariant();
                        IReadOnlyList<string> seq = PipAdvisorEngine.GetPresetSequence(preset);
                        bool allOk = true;
                        string? lastError = null;
                        foreach (string step in seq)
                        {
                            var (pipOk, pipMsg) = await _inputSimulator.ExecuteActionAsync(step, ct).ConfigureAwait(false);
                            if (!pipOk)
                            {
                                allOk = false;
                                lastError = pipMsg;
                                break;
                            }
                            await Task.Delay(65, ct).ConfigureAwait(false);
                        }
                        actionLogs.Add(allOk
                            ? AiCopilotLocalizer.ActionPipsSet(interfaceLanguage, preset)
                            : AiCopilotLocalizer.ActionPipsError(interfaceLanguage, preset, lastError));
                        break;
                    }

                case "MINING_FILTER":
                    {
                        string[] mfParts = param.Split('|', 2, StringSplitOptions.TrimEntries);
                        string mineralsDisplay;
                        int minPercentDisplay;
                        lock (ConfigService.StateSyncRoot)
                        {
                            if (mfParts.Length >= 1 && !string.IsNullOrWhiteSpace(mfParts[0]))
                                _configService.Current.MiningTargetMinerals = mfParts[0];
                            if (mfParts.Length == 2 && int.TryParse(mfParts[1].TrimEnd('%'), NumberStyles.Integer, CultureInfo.InvariantCulture, out int minPct))
                                _configService.Current.MiningMinPercent = Math.Clamp(minPct, 5, 80);
                            mineralsDisplay = _configService.Current.MiningTargetMinerals;
                            minPercentDisplay = _configService.Current.MiningMinPercent;
                        }
                        _configService.Save();
                        actionLogs.Add(AiCopilotLocalizer.ActionMiningFilter(interfaceLanguage, mineralsDisplay, minPercentDisplay));
                        break;
                    }

                case "RESET_SESSION":
                    {
                        string targetSess = (param ?? "").Trim().ToLowerInvariant();
                        if (targetSess is "mining" or "mineria")
                        {
                            _fileWatcher.ResetMiningSession();
                            actionLogs.Add(AiCopilotLocalizer.ActionSessionReset(interfaceLanguage, mining: true));
                        }
                        else
                        {
                            _fileWatcher.ResetCombatSession();
                            actionLogs.Add(AiCopilotLocalizer.ActionSessionReset(interfaceLanguage, mining: false));
                        }
                        break;
                    }

                case "SURFACE_TARGET":
                    {
                        string[] coordParts = param.Split(new[] { '|', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        if (coordParts.Length >= 2 &&
                            double.TryParse(coordParts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double lat) &&
                            double.TryParse(coordParts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double lon) &&
                            lat is >= -90 and <= 90 && lon is >= -180 and <= 180)
                        {
                            string latS = lat.ToString("0.0000", CultureInfo.InvariantCulture);
                            string lonS = lon.ToString("0.0000", CultureInfo.InvariantCulture);
                            InvokeSafe(SurfaceNavigateRequested, $"COORDS:{latS}|{lonS}", nameof(SurfaceNavigateRequested));
                            actionLogs.Add(AiCopilotLocalizer.ActionSurfaceCompass(interfaceLanguage, $"{latS}°, {lonS}°"));
                        }
                        break;
                    }

                case "REMEMBER":
                    if (!string.IsNullOrWhiteSpace(param) && !IsCommanderStale())
                    {
                        bool added = false;
                        lock (ConfigService.StateSyncRoot)
                        {
                            if (IsCommanderStale())
                                break;
                            var mem = _configService.Current.AiCommanderMemory ??= new List<string>();
                            if (!mem.Contains(param, StringComparer.OrdinalIgnoreCase))
                            {
                                mem.Add(param);
                                if (mem.Count > 20)
                                    mem.RemoveAt(0);
                                added = true;
                            }
                        }
                        if (added && !IsCommanderStale())
                        {
                            _configService.Save();
                            PersistCommanderState(expectedCommanderGen);
                            InvokeSafe(MemoryChanged, nameof(MemoryChanged));
                        }
                        if (!IsCommanderStale())
                            actionLogs.Add(AiCopilotLocalizer.ActionRemembered(interfaceLanguage, param));
                    }
                    break;

                case "FORGET":
                    if (!string.IsNullOrWhiteSpace(param) && !IsCommanderStale())
                    {
                        int removed;
                        lock (ConfigService.StateSyncRoot)
                        {
                            if (IsCommanderStale())
                                break;
                            var mem = _configService.Current.AiCommanderMemory;
                            removed = mem is { Count: > 0 }
                                ? mem.RemoveAll(m => m.Contains(param, StringComparison.OrdinalIgnoreCase))
                                : 0;
                        }
                        if (removed > 0 && !IsCommanderStale())
                        {
                            _configService.Save();
                            PersistCommanderState(expectedCommanderGen);
                            InvokeSafe(MemoryChanged, nameof(MemoryChanged));
                            actionLogs.Add(AiCopilotLocalizer.ActionForgot(interfaceLanguage, param));
                        }
                    }
                    break;

                case "TIMER":
                    string[] tParts = param.Split('|', 2, StringSplitOptions.TrimEntries);
                    if (tParts.Length >= 1 && double.TryParse(tParts[0].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double mins) && mins is > 0 and <= 180)
                    {
                        string reason = tParts.Length == 2 && !string.IsNullOrWhiteSpace(tParts[1]) ? tParts[1] : "Temporizador completado";
                        ScheduleVoiceTimer(TimeSpan.FromMinutes(mins), reason, interfaceLanguage);
                        actionLogs.Add(AiCopilotLocalizer.ActionTimerSet(interfaceLanguage, (int)Math.Ceiling(mins), reason));
                    }
                    break;

                case "TRITIUM_CALC":
                    if (double.TryParse(param.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double ly) &&
                        double.IsFinite(ly) && ly > 0 && ly <= 100_000)
                    {
                        InvokeSafe(TritiumCalcRequested, ly, nameof(TritiumCalcRequested));
                        actionLogs.Add(AiCopilotLocalizer.ActionTritiumCalc(interfaceLanguage, ly.ToString("N0", CultureInfo.InvariantCulture)));
                    }
                    break;

                case "VOICE_RATE":
                    if (AiConfigProposalManager.TryParseFlexibleInt(param, out int delta))
                    {
                        int targetRate = delta == 0 ? 0 : Math.Clamp(speechRate + delta, -5, 5);
                        string sign = targetRate > 0 ? $"+{targetRate}" : targetRate.ToString(CultureInfo.InvariantCulture);
                        _proposalManager.EnqueueConfigProposal(
                            "SpeechRate",
                            targetRate.ToString(CultureInfo.InvariantCulture),
                            AiConfigProposalManager.FormatLocalizedProposalQuestion(interfaceLanguage, "speech_rate", sign));
                    }
                    break;

                case "DELAY":
                    if (int.TryParse(param, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ms))
                        await Task.Delay(Math.Clamp(ms, 100, 5000), ct).ConfigureAwait(false);
                    break;

                case "NOTE":
                    if (IsCommanderStale())
                        break;
                    string sys = _fileWatcher.State.CurrentSystem;
                    if (!string.IsNullOrWhiteSpace(sys) &&
                        !string.Equals(sys, "---", StringComparison.Ordinal) &&
                        !string.IsNullOrWhiteSpace(param))
                    {
                        bool noteSaved = false;
                        lock (ConfigService.StateSyncRoot)
                        {
                            if (IsCommanderStale())
                                break;
                            _configService.Current.SystemNotes ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            _configService.Current.SystemNotes[sys] = param;
                            noteSaved = true;
                        }
                        if (!noteSaved || IsCommanderStale())
                            break;
                        _configService.Save();
                        _fileWatcher.SyncCurrentSystemNote();
                        if (enableEdsmSync)
                        {
                            CancellationToken edsmCt;
                            bool canSyncEdsm;
                            lock (_activeRequestCtsLock)
                            {
                                canSyncEdsm = !_disposed;
                                edsmCt = _timerCts.Token;
                            }
                            if (canSyncEdsm)
                            {
                                _ = _communitySync.SetEdsmSystemCommentAsync(sys, param, edsmCt).ContinueWith(
                                    t => AppDiagnosticsLogger.ExternalFailure("AI Copilot EDSM Note", $"Failed updating EDSM comment for {sys}.", t.Exception!.GetBaseException()),
                                    CancellationToken.None,
                                    TaskContinuationOptions.OnlyOnFaulted,
                                    TaskScheduler.Default);
                            }
                        }
                        actionLogs.Add(AiCopilotLocalizer.ActionNoteSaved(interfaceLanguage, sys));
                    }
                    break;

                case "DISCORD":
                    if (privacyGlobalActive)
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionPrivacyBlocked(interfaceLanguage, "Discord"));
                        break;
                    }
                    if (_discord is not null && !string.IsNullOrWhiteSpace(param))
                    {
                        var (dOk, dMsg) = await _discord.SendWebhookAsync("🛰 COVAS Report", param, ct: ct).ConfigureAwait(false);
                        actionLogs.Add(dOk ? $"📨 {dMsg}" : $"⚠ {dMsg}");
                    }
                    break;

                case "DISCORD_SUMMARY":
                    if (hideLocDesktop || hideCreditsDesktop)
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionPrivacyBlocked(interfaceLanguage, "Discord summary"));
                        break;
                    }
                    if (_discord is not null)
                    {
                        var st = GetEffectiveStateForCopilot();
                        string mode = (param ?? "session").Trim().ToLowerInvariant();
                        string title = mode == "ship" ? $"🚀 {st.CommanderName} — Ship Status" : $"📊 {st.CommanderName} — Session Summary";
                        string body = mode == "ship"
                            ? string.Create(CultureInfo.InvariantCulture, $"**Ship:** {st.ShipType} ({st.ShipName} / {st.ShipIdent})\n**System:** `{st.CurrentSystem}`{(string.IsNullOrWhiteSpace(st.StationName) ? "" : $" — {st.StationName}")}\n**Hull:** {st.HullHealth:0}% | **Fuel:** {st.FuelMain:0.0}/{st.FuelMax:0.0} t | **Cargo:** {st.CargoUsed}/{st.CargoCapacity} t | **Credits:** {st.Credits:N0} CR")
                            : string.Create(CultureInfo.InvariantCulture, $"**System:** `{st.CurrentSystem}` | **Ship:** {st.ShipType}\n**Net Credits:** {st.SessionStats.NetCredits:+#,0;-#,0;0} CR ({st.SessionStats.CreditsPerHour:N0} CR/h)\n**Systems:** {st.SessionStats.SystemsVisited} ({st.SessionStats.TotalDistanceLy:0.0} LY) | **Scans:** {st.SessionStats.BodiesScanned} | **Exobiology:** {st.SessionStats.OrganicsAnalysed} | **Missions:** {st.SessionStats.MissionsCompleted}");
                        var (dsOk, dsMsg) = await _discord.SendWebhookAsync(title, body, ct: ct).ConfigureAwait(false);
                        actionLogs.Add(dsOk ? $"📨 {dsMsg}" : $"⚠ {dsMsg}");
                    }
                    break;

                case "DISCORD_EXPEDITION":
                    if (hideLocDesktop || hideCreditsDesktop)
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionPrivacyBlocked(interfaceLanguage, "Discord expedition"));
                        break;
                    }
                    if (_discord is not null)
                    {
                        bool discordOn;
                        string journalDir;
                        lock (ConfigService.StateSyncRoot)
                        {
                            discordOn = _configService.Current.EnableDiscord;
                            journalDir = _configService.Current.JournalFolderPath;
                        }
                        if (!discordOn)
                        {
                            actionLogs.Add(AiCopilotLocalizer.ActionIntegrationDisabled(interfaceLanguage, "Discord"));
                            break;
                        }
                        var st = GetEffectiveStateForCopilot();
                        var exp = await ExpeditionAnalyticsService.AnalyzeFolderAsync(
                            journalDir,
                            maxFiles: 100,
                            commanderFidFilter: _fileWatcher.State.CommanderFid,
                            ct: ct).ConfigureAwait(false);
                        string body = string.Create(CultureInfo.InvariantCulture, $"**Journals:** {exp.JournalsScanned:N0} | **Jumps:** {exp.TotalJumps:N0} ({exp.TotalDistanceLy:N1} LY)\n**Unique Systems:** {exp.UniqueSystems:N0} | **ELW/WW/AW:** {exp.EarthLikeWorlds}/{exp.WaterWorlds}/{exp.AmmoniaWorlds}\n**Exobiology:** {exp.OrganicsAnalysed:N0} | **Missions:** {exp.MissionsCompleted:N0} | **Earnings:** {exp.TotalBountiesAndSalesCredits:N0} CR");
                        var (deOk, deMsg) = await _discord.SendWebhookAsync($"🧭 {st.CommanderName} — Expedition Report", body, 0x3498DB, ct: ct).ConfigureAwait(false);
                        actionLogs.Add(deOk ? $"📨 {deMsg}" : $"⚠ {deMsg}");
                    }
                    break;

                case "DISCORD_SCREENSHOT":
                    if (isHandsFree)
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionHandsFreeBlocked(interfaceLanguage, "DISCORD_SCREENSHOT"));
                        break;
                    }
                    if (privacyGlobalActive)
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionPrivacyBlocked(interfaceLanguage, "Discord screenshot"));
                        break;
                    }
                    if (_discord is not null)
                    {
                        bool discordOn;
                        lock (ConfigService.StateSyncRoot)
                            discordOn = _configService.Current.EnableDiscord;
                        if (!discordOn)
                        {
                            actionLogs.Add(AiCopilotLocalizer.ActionIntegrationDisabled(interfaceLanguage, "Discord"));
                            break;
                        }
                        byte[]? shot = await Task.Run(() => CapturePrimaryScreenJpeg(maxWidth: 1600, jpegQuality: 84), ct).ConfigureAwait(false);
                        if (shot is { Length: > 0 })
                        {
                            var st = GetEffectiveStateForCopilot();
                            string caption = string.IsNullOrWhiteSpace(param) || param.Equals("now", StringComparison.OrdinalIgnoreCase)
                                ? ""
                                : $"{param}\n\n";
                            string loc = !string.IsNullOrWhiteSpace(st.BodyName) ? $"{st.CurrentSystem} · {st.BodyName}" : st.CurrentSystem;
                            string desc = $"{caption}**System:** `{loc}` | **Ship:** {st.ShipType} ({st.ShipName}) | **CMDR:** {st.CommanderName}";
                            var (ssOk, ssMsg) = await _discord.SendWebhookWithImageAsync($"📸 {st.CommanderName} — Cockpit Capture", desc, shot, ct: ct).ConfigureAwait(false);
                            actionLogs.Add(ssOk ? $"📸 {ssMsg}" : $"⚠ {ssMsg}");
                        }
                        else
                        {
                            actionLogs.Add(AiCopilotLocalizer.ActionDiscordCaptureFailed(interfaceLanguage));
                        }
                    }
                    break;

                case "DISCORD_CARRIER":
                    if (hideCarrierDesktop || hideLocDesktop || hideCreditsDesktop)
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionPrivacyBlocked(interfaceLanguage, "Discord carrier"));
                        break;
                    }
                    if (_discord is not null)
                    {
                        var st = GetEffectiveStateForCopilot();
                        if (st.Carrier is { } fc)
                        {
                            string depLine = fc.DepartureTime.HasValue
                                ? $"\n**Next Jump:** `{fc.Destination}` (<t:{fc.DepartureTime.Value.ToUnixTimeSeconds()}:R>)"
                                : "";
                            string svcs = st.CarrierServices.Count > 0 ? $"\n**Services:** {string.Join(", ", st.CarrierServices)}" : "";
                            string body = string.Create(CultureInfo.InvariantCulture, $"**System:** `{fc.System}` | **Tritium:** {fc.Fuel?.ToString(CultureInfo.InvariantCulture) ?? "?"} t\n**Free Space:** {fc.FreeSpace?.ToString("N0", CultureInfo.InvariantCulture) ?? "?"}/{fc.Capacity?.ToString("N0", CultureInfo.InvariantCulture) ?? "?"} t | **Balance:** {fc.Balance?.ToString("N0", CultureInfo.InvariantCulture) ?? "?"} CR{depLine}{svcs}");
                            var (dcOk, dcMsg) = await _discord.SendWebhookAsync($"🚢 {fc.Name} [{fc.Callsign}] — Carrier Status", body, 0xFF7100, ct: ct).ConfigureAwait(false);
                            actionLogs.Add(dcOk ? $"📨 {dcMsg}" : $"⚠ {dcMsg}");
                        }
                        else
                        {
                            actionLogs.Add(AiCopilotLocalizer.ActionDiscordNoCarrier(interfaceLanguage));
                        }
                    }
                    break;

                case "DISCORD_BUILD":
                    if (privacyGlobalActive)
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionPrivacyBlocked(interfaceLanguage, "Discord"));
                        break;
                    }
                    if (_discord is not null)
                    {
                        var st = GetEffectiveStateForCopilot();
                        string body = string.Create(CultureInfo.InvariantCulture, $"**Ship:** {st.ShipType} ({st.ShipName} / {st.ShipIdent})\n**Hull:** {st.HullHealth:0}% | **Fuel:** {st.FuelMax:0.0} t | **Cargo:** {st.CargoCapacity} t");
                        if (!string.IsNullOrWhiteSpace(st.LastLoadoutJson))
                        {
                            var (edsyUrl, coriolisUrl) = ShipLoadoutExportService.BuildExportUrls(st.LastLoadoutJson);
                            var linkParts = new List<string>(2);
                            if (!string.IsNullOrWhiteSpace(edsyUrl))
                                linkParts.Add($"**[Open in EDSY]({edsyUrl})**");
                            if (!string.IsNullOrWhiteSpace(coriolisUrl))
                                linkParts.Add($"**[Open in Coriolis]({coriolisUrl})**");

                            if (linkParts.Count > 0)
                            {
                                string fullLinks = $"\n🔗 {string.Join(" · ", linkParts)}";
                                if (body.Length + fullLinks.Length <= 4096)
                                    body += fullLinks;
                                else if (!string.IsNullOrWhiteSpace(coriolisUrl) && body.Length + coriolisUrl.Length + 28 <= 4096)
                                    body += $"\n🔗 **[Open in Coriolis]({coriolisUrl})**";
                            }
                        }
                        if (body.Length > 4096)
                            body = AiTextUtilities.Truncate(body, 4093);
                        var (dbOk, dbMsg) = await _discord.SendWebhookAsync($"🛠 {st.CommanderName} — Ship Loadout", body, 0x9B59B6, ct: ct).ConfigureAwait(false);
                        actionLogs.Add(dbOk ? $"📨 {dbMsg}" : $"⚠ {dbMsg}");
                    }
                    break;

                case "ALERTS_CLEAR":
                    if (_alertService is not null)
                    {
                        int cleared = _alertService.DismissAllActiveAlerts();
                        _speechService.StopSpeaking();
                        actionLogs.Add(AiCopilotLocalizer.ActionAlertsClearedCount(interfaceLanguage, cleared));
                    }
                    break;

                case "HUD_MODE":
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        InvokeSafe(UiNavigationRequested, param.Trim().ToLowerInvariant(), nameof(UiNavigationRequested));
                        actionLogs.Add(AiCopilotLocalizer.ActionHudMode(interfaceLanguage, param.Trim()));
                    }
                    break;

                case "BGS_WATCH_ADD":
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        string fac = param.Trim();
                        _proposalManager.EnqueueConfigProposal(
                            "AddBgsFaction",
                            fac,
                            AiConfigProposalManager.FormatLocalizedProposalQuestion(interfaceLanguage, "bgs_add", fac));
                    }
                    break;

                case "BGS_WATCH_REMOVE":
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        string fac = param.Trim();
                        _proposalManager.EnqueueConfigProposal(
                            "RemoveBgsFaction",
                            fac,
                            AiConfigProposalManager.FormatLocalizedProposalQuestion(interfaceLanguage, "bgs_remove", fac));
                    }
                    break;

                case "INARA_OPEN":
                    if (!enableInaraSync)
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionIntegrationDisabled(interfaceLanguage, "Inara"));
                        break;
                    }
                    {
                        string[] iParts = param.Split('|', 2, StringSplitOptions.TrimEntries);
                        string iKind = iParts.Length >= 1 ? iParts[0] : "system";
                        bool hasExplicitTarget = iParts.Length == 2 && !string.IsNullOrWhiteSpace(iParts[1]);
                        if (!hasExplicitTarget && hideLocDesktop)
                        {
                            actionLogs.Add(AiCopilotLocalizer.ActionPrivacyBlocked(interfaceLanguage, "Inara"));
                            break;
                        }
                        string iTarget = hasExplicitTarget
                            ? iParts[1]
                            : _fileWatcher.State.CurrentSystem;
                        if (!string.IsNullOrWhiteSpace(iTarget))
                        {
                            string url = CommunitySyncService.BuildInaraDeepLink(iKind, iTarget);
                            if (!url.StartsWith("https://inara.cz/", StringComparison.OrdinalIgnoreCase))
                            {
                                actionLogs.Add(AiCopilotLocalizer.ActionInaraInvalidUrl(interfaceLanguage));
                                break;
                            }
                            try
                            {
                                using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = url, UseShellExecute = true });
                                actionLogs.Add(AiCopilotLocalizer.ActionInaraOpened(interfaceLanguage, iKind, iTarget));
                            }
                            catch (Exception ex)
                            {
                                AppDiagnosticsLogger.Warn("AI.Inara", $"Failed to launch Inara deep link: {ex.Message}");
                                actionLogs.Add(AiCopilotLocalizer.ActionInaraError(interfaceLanguage, AppDiagnosticsLogger.SanitizeText(ex.Message)));
                            }
                        }
                        break;
                    }

                case "CAPI_SYNC":
                    if (_frontierCapi is not null)
                    {
                        var (cOk, cMsg) = await _frontierCapi.SyncAllAsync(includeDockedEndpoints: _fileWatcher.State.Docked, ct: ct).ConfigureAwait(false);
                        actionLogs.Add(cOk ? $"🔄 {cMsg}" : $"⚠ {cMsg}");
                    }
                    break;

                case "CAPI_JOURNAL":
                    if (_frontierCapi is not null)
                    {
                        var (jOk, _, jMsg) = await _frontierCapi.FetchJournalHistoryAsync(ct: ct).ConfigureAwait(false);
                        actionLogs.Add(jOk ? $"📜 {jMsg}" : $"⚠ {jMsg}");
                    }
                    break;

                case "BGS_REFRESH":
                    if (_eliteBgsWatchlist is not null)
                    {
                        var (bOk, _, bMsg) = await _eliteBgsWatchlist.RefreshAsync(ct).ConfigureAwait(false);
                        actionLogs.Add(bOk ? $"🏛 {bMsg}" : $"⚠ {bMsg}");
                    }
                    break;

                case "DSSA_FIND":
                    if (_edastroCanonn is not null)
                    {
                        var (dsOk, carriers, dsMsg) = await _edastroCanonn.GetNearestDssaCarriersAsync(ct: ct).ConfigureAwait(false);
                        if (dsOk && carriers.Count > 0)
                        {
                            var top = carriers[0];
                            if (hideLocDesktop)
                            {
                                actionLogs.Add(AiCopilotLocalizer.ActionDssaNearest(interfaceLanguage, StreamerPrivacyService.RedactedTag));
                            }
                            else
                            {
                                InvokeSafe(CopySystemRequested, top.SystemName, nameof(CopySystemRequested));
                                actionLogs.Add(AiCopilotLocalizer.ActionDssaNearest(interfaceLanguage, $"{top.Callsign} {top.Name} ({top.SystemName}, {top.DistanceDisplay})"));
                            }
                        }
                        else
                        {
                            actionLogs.Add($"⚠ {dsMsg}");
                        }
                    }
                    break;

                case "ARDENT_SEARCH":
                    if (_ardentMarket is not null)
                    {
                        string[] aParts = param.Split('|', 2, StringSplitOptions.TrimEntries);
                        string comm = aParts.Length > 0 ? aParts[0] : "";
                        string mode = aParts.Length > 1 && aParts[1].Equals("buy", StringComparison.OrdinalIgnoreCase) ? "buy" : "sell";
                        var (aOk, offers, aMsg) = await _ardentMarket.SearchCommodityAsync(comm, mode, ct: ct).ConfigureAwait(false);
                        if (aOk && offers.Count > 0)
                        {
                            var best = offers[0];
                            if (hideLocDesktop)
                                actionLogs.Add($"💰 Ardent ({mode}): {StreamerPrivacyService.RedactedTag} — {best.PriceDisplay} (Pad {best.MaxLandingPad})");
                            else
                                actionLogs.Add($"💰 Ardent ({mode}): {best.StationName} en {best.SystemName} — {best.PriceDisplay} ({best.DistanceDisplay}, Pad {best.MaxLandingPad})");
                        }
                        else
                        {
                            actionLogs.Add($"⚠ {aMsg}");
                        }
                    }
                    break;

                case "GALAXY_REFRESH":
                    {
                        var snap = await _galaxyStatus.RefreshAsync(ct).ConfigureAwait(false);
                        actionLogs.Add(AiCopilotLocalizer.ActionGalaxyStatus(interfaceLanguage, snap.ServerMessage, snap.LastBgsTickUtc?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "?"));
                        break;
                    }

                case "LOGBOOK_GENERATE":
                    if (Logbook is not null)
                    {
                        string scope = string.IsNullOrWhiteSpace(param) ? "session" : param.Trim();
                        var (lbOk, lbEntry, lbMsg) = await Logbook.GenerateEntryAsync(scope, useAiNarrative: enableAiCopilot, ct: ct).ConfigureAwait(false);
                        actionLogs.Add(lbOk && lbEntry is not null
                            ? string.Create(CultureInfo.InvariantCulture, $"📖 {lbEntry.Title} ({lbEntry.TotalJumps} jumps, {lbEntry.TotalDistanceLy:0.1} LY)")
                            : $"⚠ {lbMsg}");
                    }
                    break;

                case "TOGGLE_INTEGRATION":
                    {
                        string[] tgParts = param.Split('|', 2, StringSplitOptions.TrimEntries);
                        if (tgParts.Length == 2 && AiConfigProposalManager.TryParseFlexibleBool(tgParts[1], out bool enable))
                        {
                            string api = tgParts[0].ToLowerInvariant();
                            string? mappedKey = api switch
                            {
                                "bgs" or "elitebgs" => "EnableEliteBgsWatchlist",
                                "edsm" => "EnableEdsmSync",
                                "inara" => "EnableInaraSync",
                                "eddn" => "EnableEddnUpload",
                                "capi" or "frontier" => "EnableFrontierCapi",
                                "spansh" => "EnableSpanshSystemData",
                                "ardent" => "EnableArdentMarketApi",
                                "galpedia" => "EnableGalpedia",
                                "dssa" or "edastro" => "EnableEdastroDssa",
                                "canonn" => "EnableCanonnUpload",
                                "discord" => "EnableDiscord",
                                "ravencolonial" or "raven" => "EnableRavenColonial",
                                "mobilepush" or "push" => "EnableMobilePush",
                                "wingsync" or "wing" => "EnableWingSync",
                                "obs" or "obsoverlay" => "EnableObsOverlay",
                                "mcp" => "EnableMcpServer",
                                "hardware" or "opendeck" => "EnableHardwareApi",
                                "hardwareactions" => "EnableHardwareActions",
                                "prometheus" or "metrics" => "EnablePrometheusMetrics",
                                "autodj" or "radioautodj" => "RadioAutoContextEnabled",
                                "vulkan" or "whispervulkan" => "WhisperUseGpuVulkan",
                                "nightmode" or "redshift" => "NightModeSetting",
                                _ => null
                            };
                            if (mappedKey is not null)
                            {
                                if (mappedKey == "NightModeSetting")
                                {
                                    string nmVal = enable ? "on" : "off";
                                    _proposalManager.EnqueueConfigProposal(
                                        mappedKey,
                                        nmVal,
                                        AiConfigProposalManager.FormatLocalizedProposalQuestion(interfaceLanguage, "night_mode", nmVal));
                                }
                                else
                                {
                                    _proposalManager.EnqueueConfigProposal(
                                        mappedKey,
                                        enable ? "true" : "false",
                                        AiConfigProposalManager.FormatLocalizedProposalQuestion(interfaceLanguage, enable ? "toggle_on" : "toggle_off", tgParts[0].ToUpperInvariant()));
                                }
                            }
                        }
                        break;
                    }

                case "RADIO":
                    if (CockpitRadio is not null && !string.IsNullOrWhiteSpace(param))
                    {
                        string radioArg = param.Trim();
                        if (radioArg.Equals("stop", StringComparison.OrdinalIgnoreCase) ||
                            radioArg.Equals("off", StringComparison.OrdinalIgnoreCase) ||
                            radioArg.Equals("apagar", StringComparison.OrdinalIgnoreCase))
                        {
                            CockpitRadio.Stop();
                            actionLogs.Add(AiCopilotLocalizer.ActionRadioStopped(interfaceLanguage));
                        }
                        else if (radioArg.StartsWith("autodj:", StringComparison.OrdinalIgnoreCase) &&
                                 AiConfigProposalManager.TryParseFlexibleBool(radioArg[7..].Trim(), out bool autoDj))
                        {
                            _proposalManager.EnqueueConfigProposal(
                                "RadioAutoContextEnabled",
                                autoDj ? "true" : "false",
                                AiConfigProposalManager.FormatLocalizedProposalQuestion(interfaceLanguage, autoDj ? "toggle_on" : "toggle_off", "Auto-DJ"));
                        }
                        else if (radioArg.StartsWith("dsp:", StringComparison.OrdinalIgnoreCase))
                        {
                            string dspVal = radioArg[4..].Trim().ToLowerInvariant();
                            if (dspVal is "hifi" or "cockpit" or "comms")
                            {
                                _proposalManager.EnqueueConfigProposal(
                                    "RadioDspMode",
                                    dspVal,
                                    AiConfigProposalManager.FormatLocalizedProposalQuestion(interfaceLanguage, "radio_dsp", dspVal));
                            }
                            else
                            {
                                actionLogs.Add($"⚠ Invalid radio DSP mode: {dspVal}");
                            }
                        }
                        else if (radioArg.StartsWith("volume:", StringComparison.OrdinalIgnoreCase) &&
                                 AiConfigProposalManager.TryParseFlexibleInt(radioArg[7..].Trim(), out int vol))
                        {
                            int clamped = Math.Clamp(vol, 0, 100);
                            _proposalManager.EnqueueConfigProposal(
                                "RadioVolumePercent",
                                clamped.ToString(CultureInfo.InvariantCulture),
                                AiConfigProposalManager.FormatLocalizedProposalQuestion(interfaceLanguage, "radio_volume", $"{clamped}%"));
                        }
                        else if (radioArg.Equals("play", StringComparison.OrdinalIgnoreCase) ||
                                 radioArg.Equals("on", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!AudioPlaybackHelper.IsLocalOutputSupported || !AudioPlaybackHelper.IsRadioStreamDecoderSupported)
                            {
                                actionLogs.Add("⚠ Local cockpit radio playback requires local audio output and Windows Media Foundation or ffmpeg on Linux.");
                                break;
                            }
                            _ = CockpitRadio.PlayAsync().ContinueWith(
                                t => AppDiagnosticsLogger.ExternalFailure("AI Copilot Radio", "Failed starting cockpit radio playback.", t.Exception!.GetBaseException()),
                                CancellationToken.None,
                                TaskContinuationOptions.OnlyOnFaulted,
                                TaskScheduler.Default);
                            actionLogs.Add(AiCopilotLocalizer.ActionRadioPlaying(interfaceLanguage));
                        }
                        else
                        {
                            if (!AudioPlaybackHelper.IsLocalOutputSupported || !AudioPlaybackHelper.IsRadioStreamDecoderSupported)
                            {
                                actionLogs.Add("⚠ Local cockpit radio playback requires local audio output and Windows Media Foundation or ffmpeg on Linux.");
                                break;
                            }
                            var match = CockpitRadio.GetAllStations().FirstOrDefault(st =>
                                st.Id.Equals(radioArg, StringComparison.OrdinalIgnoreCase) ||
                                st.Name.Contains(radioArg, StringComparison.OrdinalIgnoreCase));
                            if (match is not null)
                            {
                                _ = CockpitRadio.PlayAsync(match.Id).ContinueWith(
                                    t => AppDiagnosticsLogger.ExternalFailure("AI Copilot Radio", $"Failed tuning station {match.Name}.", t.Exception!.GetBaseException()),
                                    CancellationToken.None,
                                    TaskContinuationOptions.OnlyOnFaulted,
                                    TaskScheduler.Default);
                                actionLogs.Add(AiCopilotLocalizer.ActionRadioStation(interfaceLanguage, match.Name));
                            }
                            else
                            {
                                actionLogs.Add(AiCopilotLocalizer.ActionRadioNotFound(interfaceLanguage, radioArg));
                            }
                        }
                    }
                    break;

                case "COMMS_REPLY":
                    if (isHandsFree)
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionHandsFreeBlocked(interfaceLanguage, "COMMS_REPLY"));
                        break;
                    }
                    if (CommsHub is null)
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionCommsUnavailable(interfaceLanguage));
                        break;
                    }
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        string[] cParts = param.Split('|', 2, StringSplitOptions.TrimEntries);
                        if (cParts.Length == 2 && cParts[0].StartsWith('/'))
                        {
                            var (cOk, cStatus) = await CommsHub.SendCustomChatAsync(cParts[0], cParts[1], ct).ConfigureAwait(false);
                            actionLogs.Add(cOk ? $"💬 {cStatus}" : $"⚠ {cStatus}");
                        }
                        else
                        {
                            var (qOk, qStatus) = await CommsHub.SendQuickReplyByIdAsync(param.Trim(), ct).ConfigureAwait(false);
                            actionLogs.Add(qOk ? $"💬 {qStatus}" : $"⚠ {qStatus}");
                        }
                    }
                    break;

                case "DISCOVERY_CARD":
                    if (ScreenshotManager is null)
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionDiscoveryCardUnavailable(interfaceLanguage));
                        break;
                    }
                    {
                        bool hideInfo = StreamerPrivacy?.IsActiveForSurface("desktop") == true;
                        string accentHex = _configService.ResolveActiveColorPalette().AccentHex;
                        var cardRes = await ScreenshotManager.GenerateDiscoveryCardAsync(
                            sourceImagePath: null,
                            hideSensitiveInfo: hideInfo,
                            accentHex: accentHex,
                            shareToDiscord: false,
                            ct: ct).ConfigureAwait(false);
                        actionLogs.Add(cardRes.Success ? $"🖼 {cardRes.Message}" : $"⚠ {cardRes.Message}");
                    }
                    break;

                case "FLIGHT_RECORDER":
                    if (FlightRecorder is null)
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionFlightRecorderUnavailable(interfaceLanguage));
                        break;
                    }
                    {
                        string recMode = (param ?? "status").Trim().ToLowerInvariant();
                        if (recMode == "start")
                        {
                            var (rOk, rMsg, _) = FlightRecorder.StartRecording();
                            actionLogs.Add(rOk ? $"⏺ {rMsg}" : $"⚠ {rMsg}");
                        }
                        else if (recMode == "stop")
                        {
                            var (rOk, _, frames) = FlightRecorder.StopRecording();
                            actionLogs.Add(rOk ? $"⏹ Recording stopped ({frames} frames)." : "⚠ No active recording.");
                        }
                        else
                        {
                            var st = FlightRecorder.GetStatus();
                            actionLogs.Add($"⏺ Recorder: {(st.IsRecording ? "REC" : st.IsReplaying ? "REPLAY" : "IDLE")} ({st.FramesRecorded} frames)");
                        }
                    }
                    break;

                case "MOBILE_PUSH":
                    if (privacyGlobalActive)
                    {
                        actionLogs.Add(AiCopilotLocalizer.ActionPrivacyBlocked(interfaceLanguage, "Mobile Push"));
                        break;
                    }
                    {
                        bool pushEnabled;
                        lock (ConfigService.StateSyncRoot)
                            pushEnabled = _configService.Current.EnableMobilePush;
                        if (!pushEnabled || MobilePush is null)
                        {
                            actionLogs.Add(AiCopilotLocalizer.ActionMobilePushDisabled(interfaceLanguage));
                            break;
                        }
                        if (!string.IsNullOrWhiteSpace(param))
                        {
                            string safeMsg = param.Trim();
                            if (StreamerPrivacy is { } spPush)
                            {
                                var psPush = spPush.GetSettingsSnapshot();
                                if (StreamerPrivacyService.ShouldRedact(psPush, "desktop"))
                                    safeMsg = StreamerPrivacyService.RedactFreeText(safeMsg, _fileWatcher.State, psPush, "desktop");
                            }
                            var (pOk, pMsg) = await MobilePush.SendPushAsync("COVAS", safeMsg, priority: "default", ct: ct).ConfigureAwait(false);
                            actionLogs.Add(pOk ? AiCopilotLocalizer.ActionMobilePushSent(interfaceLanguage) : $"⚠ {pMsg}");
                        }
                    }
                    break;
            }
        }

        if (actionLogs.Count == 0)
            return (cleanText, cleanText, actionSpoke);

        string joined = string.Join("\n", actionLogs);
        string displayReply = string.IsNullOrWhiteSpace(cleanText)
            ? joined
            : $"{cleanText}\n\n{joined}";
        return (cleanText, displayReply, actionSpoke);
    }

    private static bool ShouldRejectVoiceMacroInput(string rawPrompt, string normalizedInput)
    {
        if (rawPrompt.Contains('?', StringComparison.Ordinal) || rawPrompt.Contains('¿', StringComparison.Ordinal))
            return true;

        ReadOnlySpan<char> span = normalizedInput.AsSpan().Trim();
        if (span.IsEmpty)
            return true;

        bool firstWord = true;
        var starterLookup = VoiceMacroQuestionStarters.GetAlternateLookup<ReadOnlySpan<char>>();
        var negationLookup = VoiceMacroNegationWords.GetAlternateLookup<ReadOnlySpan<char>>();
        ReadOnlySpan<char> prevToken = ReadOnlySpan<char>.Empty;
        foreach (Range r in span.Split(' '))
        {
            ReadOnlySpan<char> token = span[r];
            if (token.IsEmpty)
                continue;
            if (firstWord)
            {
                if (starterLookup.Contains(token))
                    return true;
                firstWord = false;
            }
            if (negationLookup.Contains(token))
                return true;
            // English contractions ("don't", "won't", "can't", etc.) split on apostrophe into "<stem> t"
            if (token.Equals("t", StringComparison.Ordinal) &&
                prevToken is "don" or "doesn" or "didn" or "won" or "can" or "shouldn" or "wouldn" or "couldn"
                    or "isn" or "aren" or "wasn" or "weren" or "hasn" or "haven" or "hadn")
            {
                return true;
            }
            prevToken = token;
        }

        return firstWord;
    }

    private readonly record struct NormalizedVoiceMacroAlias(string NormAlias, int WordCount);

    private sealed record CachedVoiceMacroAliases(string RawTriggerPhrase, NormalizedVoiceMacroAlias[] Aliases);

    private static readonly ConditionalWeakTable<VoiceMacroDefinition, CachedVoiceMacroAliases> VoiceMacroAliasCache = new();

    private static NormalizedVoiceMacroAlias[] GetNormalizedMacroAliases(VoiceMacroDefinition macro)
    {
        string raw = macro.TriggerPhrase ?? "";
        if (VoiceMacroAliasCache.TryGetValue(macro, out var cached) &&
            string.Equals(cached.RawTriggerPhrase, raw, StringComparison.Ordinal))
        {
            return cached.Aliases;
        }

        string[] parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var built = new List<NormalizedVoiceMacroAlias>(parts.Length);
        foreach (string alias in parts)
        {
            string normAlias = AiTextUtilities.NormalizeVoiceMatchText(alias, null);
            if (!string.IsNullOrWhiteSpace(normAlias))
                built.Add(new NormalizedVoiceMacroAlias(normAlias, CountWords(normAlias)));
        }

        var result = built.Count > 0 ? built.ToArray() : Array.Empty<NormalizedVoiceMacroAlias>();
        VoiceMacroAliasCache.AddOrUpdate(macro, new CachedVoiceMacroAliases(raw, result));
        return result;
    }

    /// <summary>
    /// Checks whether the commander's input matches an instant zero-LLM voice macro and executes it immediately.
    /// </summary>
    private async Task<(bool Matched, string Reply)> TryExecuteVoiceMacroAsync(
        AppConfig cfg,
        string rawPrompt,
        string? preNormalizedInput = null,
        bool isHandsFree = false,
        bool speakOverride = true,
        CancellationToken ct = default)
    {
        List<VoiceMacroDefinition>? macrosSnapshot;
        lock (ConfigService.StateSyncRoot)
            macrosSnapshot = cfg.AiVoiceMacros?.ToList();

        if (DeclarativePlugins?.GetEnabledVoiceMacros() is { Count: > 0 } pluginMacros)
        {
            macrosSnapshot ??= new List<VoiceMacroDefinition>();
            macrosSnapshot.AddRange(pluginMacros);
        }

        if (macrosSnapshot is not { Count: > 0 } || string.IsNullOrWhiteSpace(rawPrompt))
            return (false, "");

        string normalizedInput = string.IsNullOrWhiteSpace(preNormalizedInput)
            ? AiTextUtilities.NormalizeVoiceMatchText(rawPrompt, cfg.AiWakeWord)
            : preNormalizedInput;
        if (string.IsNullOrWhiteSpace(normalizedInput) || ShouldRejectVoiceMacroInput(rawPrompt, normalizedInput))
            return (false, "");

        int inputWordCount = CountWords(normalizedInput);
        VoiceMacroDefinition? match = null;
        foreach (var macro in macrosSnapshot)
        {
            if (macro is null || string.IsNullOrWhiteSpace(macro.TriggerPhrase) || string.IsNullOrWhiteSpace(macro.Steps))
                continue;

            foreach (var aliasEntry in GetNormalizedMacroAliases(macro))
            {
                string normAlias = aliasEntry.NormAlias;
                int aliasWordCount = aliasEntry.WordCount;
                if (inputWordCount <= aliasWordCount + 1 &&
                    (normalizedInput.Equals(normAlias, StringComparison.Ordinal) ||
                     (normalizedInput.Length > normAlias.Length &&
                      normalizedInput.StartsWith(normAlias, StringComparison.Ordinal) &&
                      normalizedInput[normAlias.Length] == ' ') ||
                     (normalizedInput.Length > normAlias.Length &&
                      normalizedInput.EndsWith(normAlias, StringComparison.Ordinal) &&
                      normalizedInput[^(normAlias.Length + 1)] == ' ')))
                {
                    match = macro;
                    break;
                }

                // Fuzzy tolerance for minor STT phonetic/spelling slips (Levenshtein distance)
                int maxDist = normAlias.Length >= 10 ? 2 : (normAlias.Length >= 5 ? 1 : 0);
                if (maxDist > 0 && Math.Abs(normalizedInput.Length - normAlias.Length) <= maxDist &&
                    AiTextUtilities.ComputeLevenshteinDistance(normalizedInput, normAlias) <= maxDist)
                {
                    match = macro;
                    break;
                }
            }
            if (match is not null)
                break;
        }

        if (match is null)
            return (false, "");

        var steps = match.Steps.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(32).ToList();
        if (isHandsFree)
        {
            string? blockedStep = steps.FirstOrDefault(step =>
                !step.StartsWith("DELAY:", StringComparison.OrdinalIgnoreCase) &&
                IsDangerousHandsFreeAction(cfg, step));
            if (!string.IsNullOrWhiteSpace(blockedStep))
            {
                string interfaceLanguage;
                lock (ConfigService.StateSyncRoot)
                    interfaceLanguage = cfg.InterfaceLanguage;
                string blockedMsg = AiCopilotLocalizer.ActionHandsFreeBlocked(interfaceLanguage, blockedStep);
                return (true, blockedMsg);
            }
        }

        var logs = new List<string>();
        int totalDelayMs = 0;
        foreach (string step in steps)
        {
            ct.ThrowIfCancellationRequested();
            if (step.StartsWith("DELAY:", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(step["DELAY:".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ms))
                {
                    int clamped = Math.Clamp(ms, 50, 5000);
                    int waitMs = Math.Min(clamped, Math.Max(0, 15_000 - totalDelayMs));
                    if (waitMs > 0)
                    {
                        totalDelayMs += waitMs;
                        await Task.Delay(waitMs, ct).ConfigureAwait(false);
                    }
                }
                continue;
            }

            var (ok, msg) = await _inputSimulator.ExecuteActionAsync(step, ct).ConfigureAwait(false);
            logs.Add(ok ? $"⚡ {msg}" : $"⚠ {msg}");
            if (!ok)
                break;
            await Task.Delay(75, ct).ConfigureAwait(false);
        }

        string spoken = !string.IsNullOrWhiteSpace(match.SpokenConfirmation)
            ? match.SpokenConfirmation.Trim()
            : $"Macro ejecutada: {match.TriggerPhrase.Split(',')[0].Trim()}.";

        if (speakOverride && cfg.AiSpeakReplies)
        {
            _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(RedactForTtsBeforeNormalize(spoken), cfg.InterfaceLanguage));
            Volatile.Write(ref _lastSpokenReply, RedactForDisplayIfPrivacyActive(spoken));
        }

        string reply = logs.Count > 0 ? $"{spoken}\n\n{string.Join("\n", logs)}" : spoken;
        return (true, reply);
    }

    private static int CountWords(ReadOnlySpan<char> text)
    {
        int count = 0;
        bool inWord = false;
        foreach (char c in text)
        {
            if (c == ' ')
            {
                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                count++;
            }
        }
        return count;
    }
}
