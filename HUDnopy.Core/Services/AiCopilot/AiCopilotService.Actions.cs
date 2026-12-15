// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/AiCopilot/AiCopilotService.Actions.cs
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
                string alert = string.Format(OperationsTranslations.ForLanguage(language)["covasTimerDone"], reason);
                InvokeSafe(CopilotMessageAdded, "COVAS ⏱", RedactForDisplayIfPrivacyActive(alert), nameof(CopilotMessageAdded));
                InvokeSafe(TimerCompleted, reason, RedactForDisplayIfPrivacyActive(alert), nameof(TimerCompleted));
                if (_configService.Current.AiSpeakReplies)
                    _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(alert, language));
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
        CancellationToken ct = default)
    {
        // Always strip any residual [[QUERY:...]] tags; extract [[PROPOSE_CONFIG|...]] only when actions are allowed.
        string sanitized = AiTextUtilities.QueryTagRegex().Replace(rawReply, "").Trim();
        if (allowActions)
            _proposalManager.ExtractConfigProposals(ref sanitized);

        if (!allowActions || !cfg.AiAllowActions || !sanitized.Contains("ACTION", StringComparison.OrdinalIgnoreCase))
        {
            string cleanOnly = AiTextUtilities.StripInternalTags(sanitized);
            return (cleanOnly, cleanOnly, false);
        }

        var matches = AiTextUtilities.ActionCaptureRegex().Matches(sanitized);
        string cleanText = AiTextUtilities.StripInternalTags(AiTextUtilities.ActionTagRegex().Replace(sanitized, ""));
        var actionLogs = new List<string>();
        bool actionSpoke = false;

        foreach (Match m in matches.Cast<Match>().Take(8))
        {
            ct.ThrowIfCancellationRequested();
            string kind = m.Groups[1].Value.Trim().ToUpperInvariant();
            string param = AiTextUtilities.TrimOuterQuotes(m.Groups[2].Value);

            switch (kind)
            {
                case "BIND":
                    if (isHandsFree && IsDangerousHandsFreeAction(cfg, param))
                    {
                        actionLogs.Add($"🛡 Seguridad manos libres: '{param}' bloqueado (usa Push-to-Talk o teclado para confirmar).");
                        break;
                    }
                    var (ok, msg) = await _inputSimulator.ExecuteActionAsync(param, ct).ConfigureAwait(false);
                    actionLogs.Add(ok ? $"⚡ {msg}" : $"⚠ {msg}");
                    break;

                case "GALNET_READ":
                    {
                        if (_galnetService.Articles.Count == 0)
                            await _galnetService.RefreshAsync(cfg.InterfaceLanguage, ct).ConfigureAwait(false);
                        var articlesSnapshot = _galnetService.Articles.ToList();
                        int idx = int.TryParse(param, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n - 1 : 0;
                        if (idx >= 0 && idx < articlesSnapshot.Count)
                        {
                            var art = articlesSnapshot[idx];
                            string fullText = $"{art.Title}. {art.Body}";
                            if (cfg.AiSpeakReplies)
                            {
                                _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(fullText, cfg.InterfaceLanguage));
                                Volatile.Write(ref _lastSpokenReply, fullText);
                                actionSpoke = true;
                            }
                            actionLogs.Add($"📰 GalNet #{idx + 1}: {art.Title}\n{art.Body}");
                        }
                        else
                        {
                            actionLogs.Add($"⚠ Artículo GalNet #{param} no encontrado.");
                        }
                        break;
                    }

                case "SPANSH":
                    if (!_configService.Current.EnableSpanshSystemData)
                    {
                        actionLogs.Add("⚠ Spansh está desactivado en Ajustes -> Integraciones.");
                        break;
                    }
                    if (SpanshServiceRequested is not null)
                    {
                        SpanshServiceRequested.Invoke(param);
                        actionLogs.Add($"🛰 Buscando {param} en Spansh...");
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
                    if (!_configService.Current.EnableSpanshSystemData)
                    {
                        actionLogs.Add("⚠ Spansh está desactivado en Ajustes -> Integraciones.");
                        break;
                    }
                    string[] parts = param.Split(new[] { '|', ':' }, 2, StringSplitOptions.TrimEntries);
                    if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[1]))
                    {
                        SpanshRouteRequested?.Invoke(parts[0].ToLowerInvariant(), parts[1]);
                        actionLogs.Add($"🧭 Ruta Spansh ({parts[0]}) → {parts[1]} solicitada.");
                    }
                    break;

                case "SPANSH_ITEM":
                    if (!_configService.Current.EnableSpanshSystemData)
                    {
                        actionLogs.Add("⚠ Spansh está desactivado en Ajustes -> Integraciones.");
                        break;
                    }
                    string[] itemParts = param.Split('|', 2, StringSplitOptions.TrimEntries);
                    if (itemParts.Length >= 1 && !string.IsNullOrWhiteSpace(itemParts[0]))
                    {
                        bool lyr = itemParts.Length == 2 && bool.TryParse(itemParts[1], out bool b) && b;
                        SpanshItemRequested?.Invoke(itemParts[0], lyr);
                        actionLogs.Add($"🛰 Buscando {itemParts[0]}{(lyr ? " (Li Yong-Rui -15%)" : "")} en Spansh...");
                    }
                    break;

                case "COPY":
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        InvokeSafe(CopySystemRequested, param, nameof(CopySystemRequested));
                        actionLogs.Add($"📋 Copiado al portapapeles: {param}");
                    }
                    break;

                case "BOOKMARK":
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        SurfaceBookmarkSaveRequested?.Invoke(param);
                        actionLogs.Add($"📍 Marcador de superficie solicitado: {param}");
                    }
                    break;

                case "NAV_BOOKMARK":
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        SurfaceNavigateRequested?.Invoke(param);
                        actionLogs.Add($"🧭 Brújula de superficie dirigida a: {param}");
                    }
                    break;

                case "EXPORT_SHIP":
                    if (param.Equals("edsy", StringComparison.OrdinalIgnoreCase) || param.Equals("coriolis", StringComparison.OrdinalIgnoreCase))
                    {
                        ExportShipRequested?.Invoke(param.ToLowerInvariant());
                        actionLogs.Add($"🔗 Abriendo nave en {param.ToUpperInvariant()}...");
                    }
                    break;

                case "UI":
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        UiNavigationRequested?.Invoke(param.ToLowerInvariant());
                        actionLogs.Add($"🖥 Vista HUD: {param}");
                    }
                    break;

                case "SPANSH_TRADE":
                    if (!_configService.Current.EnableSpanshSystemData)
                    {
                        actionLogs.Add("⚠ Spansh está desactivado en Ajustes -> Integraciones.");
                        break;
                    }
                    SpanshTradeRequested?.Invoke();
                    actionLogs.Add("💰 Planificando ruta comercial en Spansh...");
                    break;

                case "SPANSH_MINING":
                    if (!_configService.Current.EnableSpanshSystemData)
                    {
                        actionLogs.Add("⚠ Spansh está desactivado en Ajustes -> Integraciones.");
                        break;
                    }
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        SpanshMiningRequested?.Invoke(param);
                        actionLogs.Add($"⛏ Buscando anillos prístinos de {param} en Spansh...");
                    }
                    break;

                case "COLONISATION_SUPPLIER":
                    if (!_configService.Current.EnableSpanshSystemData)
                    {
                        actionLogs.Add("⚠ Spansh está desactivado en Ajustes -> Integraciones.");
                        break;
                    }
                    ColonisationSupplierRequested?.Invoke();
                    actionLogs.Add("🏗 Buscando proveedor cercano de colonización en Spansh...");
                    break;

                case "WISHLIST_ADD":
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        WishlistAddRequested?.Invoke(param);
                        actionLogs.Add($"★ Plano añadido a Wishlist: {param}");
                    }
                    break;

                case "WISHLIST_CLEAR":
                    if (isHandsFree)
                    {
                        actionLogs.Add("🛡 Seguridad manos libres: 'WISHLIST_CLEAR' bloqueado (usa Push-to-Talk o teclado para confirmar).");
                        break;
                    }
                    lock (ConfigService.StateSyncRoot)
                        _configService.Current.EngineeringWishlistBlueprints?.Clear();
                    _configService.Save();
                    WishlistAddRequested?.Invoke("__CLEAR__");
                    actionLogs.Add("★ Lista de deseos de ingeniería vaciada.");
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
                            ? $"⚡ Pips configurados: {preset}"
                            : $"⚠ Error configurando pips ({preset}): {lastError}");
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
                        actionLogs.Add($"⛏ Filtro minería: {mineralsDisplay} (≥{minPercentDisplay}%)");
                        break;
                    }

                case "RESET_SESSION":
                    {
                        string targetSess = (param ?? "").Trim().ToLowerInvariant();
                        if (targetSess is "mining" or "mineria")
                        {
                            _fileWatcher.ResetMiningSession();
                            actionLogs.Add("⛏ Sesión de minería reiniciada.");
                        }
                        else
                        {
                            _fileWatcher.ResetCombatSession();
                            actionLogs.Add("⚔ Sesión de combate reiniciada.");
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
                            SurfaceNavigateRequested?.Invoke($"COORDS:{latS}|{lonS}");
                            actionLogs.Add($"🧭 Brújula de superficie fijada en {latS}°, {lonS}°");
                        }
                        break;
                    }

                case "REMEMBER":
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        bool added = false;
                        lock (ConfigService.StateSyncRoot)
                        {
                            cfg.AiCommanderMemory ??= new List<string>();
                            if (!cfg.AiCommanderMemory.Contains(param, StringComparer.OrdinalIgnoreCase))
                            {
                                cfg.AiCommanderMemory.Add(param);
                                if (cfg.AiCommanderMemory.Count > 20)
                                    cfg.AiCommanderMemory.RemoveAt(0);
                                added = true;
                            }
                        }
                        if (added)
                        {
                            _configService.Save();
                            InvokeSafe(MemoryChanged, nameof(MemoryChanged));
                        }
                        actionLogs.Add($"🧠 Recordado: {param}");
                    }
                    break;

                case "FORGET":
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        int removed;
                        lock (ConfigService.StateSyncRoot)
                        {
                            removed = cfg.AiCommanderMemory is { Count: > 0 }
                                ? cfg.AiCommanderMemory.RemoveAll(m => m.Contains(param, StringComparison.OrdinalIgnoreCase))
                                : 0;
                        }
                        if (removed > 0)
                        {
                            _configService.Save();
                            InvokeSafe(MemoryChanged, nameof(MemoryChanged));
                            actionLogs.Add($"🧹 Olvidado ({removed}): {param}");
                        }
                    }
                    break;

                case "TIMER":
                    string[] tParts = param.Split('|', 2, StringSplitOptions.TrimEntries);
                    if (tParts.Length >= 1 && double.TryParse(tParts[0].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double mins) && mins is > 0 and <= 180)
                    {
                        string reason = tParts.Length == 2 && !string.IsNullOrWhiteSpace(tParts[1]) ? tParts[1] : "Temporizador completado";
                        ScheduleVoiceTimer(TimeSpan.FromMinutes(mins), reason, cfg.InterfaceLanguage);
                        actionLogs.Add($"⏱ Temporizador programado: {mins:0.#} min — {reason}");
                    }
                    break;

                case "TRITIUM_CALC":
                    if (double.TryParse(param.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double ly) &&
                        double.IsFinite(ly) && ly > 0 && ly <= 100_000)
                    {
                        TritiumCalcRequested?.Invoke(ly);
                        actionLogs.Add($"⛽ Calculadora de tritio actualizada: {ly:N0} AL");
                    }
                    break;

                case "VOICE_RATE":
                    if (AiConfigProposalManager.TryParseFlexibleInt(param, out int delta))
                    {
                        int targetRate = delta == 0 ? 0 : Math.Clamp(cfg.SpeechRate + delta, -5, 5);
                        string sign = targetRate > 0 ? $"+{targetRate}" : targetRate.ToString(CultureInfo.InvariantCulture);
                        _proposalManager.EnqueueConfigProposal(
                            "SpeechRate",
                            targetRate.ToString(CultureInfo.InvariantCulture),
                            AiConfigProposalManager.FormatLocalizedProposalQuestion(cfg.InterfaceLanguage, "speech_rate", sign));
                    }
                    break;

                case "DELAY":
                    if (int.TryParse(param, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ms))
                        await Task.Delay(Math.Clamp(ms, 100, 5000), ct).ConfigureAwait(false);
                    break;

                case "NOTE":
                    string sys = _fileWatcher.State.CurrentSystem;
                    if (!string.IsNullOrWhiteSpace(sys) &&
                        !string.Equals(sys, "---", StringComparison.Ordinal) &&
                        !string.IsNullOrWhiteSpace(param))
                    {
                        lock (ConfigService.StateSyncRoot)
                        {
                            _configService.Current.SystemNotes ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            _configService.Current.SystemNotes[sys] = param;
                        }
                        _configService.Save();
                        _fileWatcher.SyncCurrentSystemNote();
                        if (_configService.Current.EnableEdsmSync)
                        {
                            _ = _communitySync.SetEdsmSystemCommentAsync(sys, param, ct).ContinueWith(
                                t => AppDiagnosticsLogger.ExternalFailure("AI Copilot EDSM Note", $"Failed updating EDSM comment for {sys}.", t.Exception!.GetBaseException()),
                                CancellationToken.None,
                                TaskContinuationOptions.OnlyOnFaulted,
                                TaskScheduler.Default);
                        }
                        actionLogs.Add($"📝 Nota guardada en {sys}.");
                    }
                    break;

                case "DISCORD":
                    if (_discord is not null && !string.IsNullOrWhiteSpace(param))
                    {
                        var (dOk, dMsg) = await _discord.SendWebhookAsync("🛰 COVAS Report", param, ct: ct).ConfigureAwait(false);
                        actionLogs.Add(dOk ? $"📨 {dMsg}" : $"⚠ {dMsg}");
                    }
                    break;

                case "DISCORD_SUMMARY":
                    if (_discord is not null)
                    {
                        var st = _fileWatcher.State;
                        string mode = (param ?? "session").Trim().ToLowerInvariant();
                        string title = mode == "ship" ? $"🚀 {st.CommanderName} — Ship Status" : $"📊 {st.CommanderName} — Session Summary";
                        string body = mode == "ship"
                            ? $"**Ship:** {st.ShipType} ({st.ShipName} / {st.ShipIdent})\n**System:** `{st.CurrentSystem}`{(string.IsNullOrWhiteSpace(st.StationName) ? "" : $" — {st.StationName}")}\n**Hull:** {st.HullHealth:0}% | **Fuel:** {st.FuelMain:0.0}/{st.FuelMax:0.0} t | **Cargo:** {st.CargoUsed}/{st.CargoCapacity} t | **Credits:** {st.Credits:N0} CR"
                            : $"**System:** `{st.CurrentSystem}` | **Ship:** {st.ShipType}\n**Net Credits:** {st.SessionStats.NetCredits:+#,0;-#,0;0} CR ({st.SessionStats.CreditsPerHour:N0} CR/h)\n**Systems:** {st.SessionStats.SystemsVisited} ({st.SessionStats.TotalDistanceLy:0.0} LY) | **Scans:** {st.SessionStats.BodiesScanned} | **Exobiology:** {st.SessionStats.OrganicsAnalysed} | **Missions:** {st.SessionStats.MissionsCompleted}";
                        var (dsOk, dsMsg) = await _discord.SendWebhookAsync(title, body, ct: ct).ConfigureAwait(false);
                        actionLogs.Add(dsOk ? $"📨 {dsMsg}" : $"⚠ {dsMsg}");
                    }
                    break;

                case "DISCORD_EXPEDITION":
                    if (_discord is not null)
                    {
                        var exp = await ExpeditionAnalyticsService.AnalyzeFolderAsync(
                            _configService.Current.JournalFolderPath,
                            maxFiles: 100,
                            commanderFidFilter: _fileWatcher.State.CommanderFid,
                            ct: ct).ConfigureAwait(false);
                        string body = $"**Journals:** {exp.JournalsScanned:N0} | **Jumps:** {exp.TotalJumps:N0} ({exp.TotalDistanceLy:N1} LY)\n**Unique Systems:** {exp.UniqueSystems:N0} | **ELW/WW/AW:** {exp.EarthLikeWorlds}/{exp.WaterWorlds}/{exp.AmmoniaWorlds}\n**Exobiology:** {exp.OrganicsAnalysed:N0} | **Missions:** {exp.MissionsCompleted:N0} | **Earnings:** {exp.TotalBountiesAndSalesCredits:N0} CR";
                        var (deOk, deMsg) = await _discord.SendWebhookAsync($"🧭 {_fileWatcher.State.CommanderName} — Expedition Report", body, 0x3498DB, ct: ct).ConfigureAwait(false);
                        actionLogs.Add(deOk ? $"📨 {deMsg}" : $"⚠ {deMsg}");
                    }
                    break;

                case "DISCORD_SCREENSHOT":
                    if (isHandsFree)
                    {
                        actionLogs.Add("🛡 Seguridad manos libres: 'DISCORD_SCREENSHOT' bloqueado (usa Push-to-Talk o teclado para confirmar).");
                        break;
                    }
                    if (_discord is not null)
                    {
                        byte[]? shot = await Task.Run(() => CapturePrimaryScreenJpeg(maxWidth: 1600, jpegQuality: 84), ct).ConfigureAwait(false);
                        if (shot is { Length: > 0 })
                        {
                            var st = _fileWatcher.State;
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
                            actionLogs.Add("⚠ No se pudo capturar la pantalla para Discord.");
                        }
                    }
                    break;

                case "DISCORD_CARRIER":
                    if (_discord is not null)
                    {
                        var st = _fileWatcher.State;
                        if (st.Carrier is { } fc)
                        {
                            string depLine = fc.DepartureTime.HasValue
                                ? $"\n**Next Jump:** `{fc.Destination}` (<t:{fc.DepartureTime.Value.ToUnixTimeSeconds()}:R>)"
                                : "";
                            string svcs = st.CarrierServices.Count > 0 ? $"\n**Services:** {string.Join(", ", st.CarrierServices)}" : "";
                            string body = $"**System:** `{fc.System}` | **Tritium:** {fc.Fuel?.ToString() ?? "?"} t\n**Free Space:** {fc.FreeSpace?.ToString("N0") ?? "?"}/{fc.Capacity?.ToString("N0") ?? "?"} t | **Balance:** {fc.Balance?.ToString("N0") ?? "?"} CR{depLine}{svcs}";
                            var (dcOk, dcMsg) = await _discord.SendWebhookAsync($"🚢 {fc.Name} [{fc.Callsign}] — Carrier Status", body, 0xFF7100, ct: ct).ConfigureAwait(false);
                            actionLogs.Add(dcOk ? $"📨 {dcMsg}" : $"⚠ {dcMsg}");
                        }
                        else
                        {
                            actionLogs.Add("⚠ Sin datos de Fleet Carrier para publicar en Discord.");
                        }
                    }
                    break;

                case "DISCORD_BUILD":
                    if (_discord is not null)
                    {
                        var st = _fileWatcher.State;
                        string body = $"**Ship:** {st.ShipType} ({st.ShipName} / {st.ShipIdent})\n**Hull:** {st.HullHealth:0}% | **Fuel:** {st.FuelMax:0.0} t | **Cargo:** {st.CargoCapacity} t";
                        if (!string.IsNullOrWhiteSpace(st.LastLoadoutJson))
                        {
                            string? edsyUrl = ShipLoadoutExportService.BuildEdsyUrl(st.LastLoadoutJson);
                            string? coriolisUrl = ShipLoadoutExportService.BuildCoriolisUrl(st.LastLoadoutJson);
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
                            body = body[..4096];
                        var (dbOk, dbMsg) = await _discord.SendWebhookAsync($"🛠 {st.CommanderName} — Ship Loadout", body, 0x9B59B6, ct: ct).ConfigureAwait(false);
                        actionLogs.Add(dbOk ? $"📨 {dbMsg}" : $"⚠ {dbMsg}");
                    }
                    break;

                case "ALERTS_CLEAR":
                    if (_alertService is not null)
                    {
                        int cleared = _alertService.DismissAllActiveAlerts();
                        _speechService.StopSpeaking();
                        actionLogs.Add($"🔕 Alertas activas limpiadas ({cleared}).");
                    }
                    break;

                case "HUD_MODE":
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        UiNavigationRequested?.Invoke(param.Trim().ToLowerInvariant());
                        actionLogs.Add($"🖥 Modo HUD: {param.Trim()}");
                    }
                    break;

                case "BGS_WATCH_ADD":
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        string fac = param.Trim();
                        _proposalManager.EnqueueConfigProposal(
                            "AddBgsFaction",
                            fac,
                            AiConfigProposalManager.FormatLocalizedProposalQuestion(cfg.InterfaceLanguage, "bgs_add", fac));
                    }
                    break;

                case "BGS_WATCH_REMOVE":
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        string fac = param.Trim();
                        _proposalManager.EnqueueConfigProposal(
                            "RemoveBgsFaction",
                            fac,
                            AiConfigProposalManager.FormatLocalizedProposalQuestion(cfg.InterfaceLanguage, "bgs_remove", fac));
                    }
                    break;

                case "INARA_OPEN":
                    if (!_configService.Current.EnableInaraSync)
                    {
                        actionLogs.Add("⚠ Inara está desactivado en Ajustes -> Integraciones.");
                        break;
                    }
                    {
                        string[] iParts = param.Split('|', 2, StringSplitOptions.TrimEntries);
                        string iKind = iParts.Length >= 1 ? iParts[0] : "system";
                        string iTarget = iParts.Length == 2 && !string.IsNullOrWhiteSpace(iParts[1])
                            ? iParts[1]
                            : _fileWatcher.State.CurrentSystem;
                        if (!string.IsNullOrWhiteSpace(iTarget))
                        {
                            string url = CommunitySyncService.BuildInaraDeepLink(iKind, iTarget);
                            if (!url.StartsWith("https://inara.cz/", StringComparison.OrdinalIgnoreCase))
                            {
                                actionLogs.Add("⚠ URL de Inara inválida.");
                                break;
                            }
                            try
                            {
                                using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = url, UseShellExecute = true });
                                actionLogs.Add($"🌐 Inara abierto ({iKind}): {iTarget}");
                            }
                            catch (Exception ex)
                            {
                                AppDiagnosticsLogger.Warn("AI.Inara", $"Failed to launch Inara deep link: {ex.Message}");
                                actionLogs.Add($"⚠ No se pudo abrir Inara: {ex.Message}");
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
                            InvokeSafe(CopySystemRequested, top.SystemName, nameof(CopySystemRequested));
                            actionLogs.Add($"🛰 DSSA más cercano: {top.Callsign} {top.Name} en {top.SystemName} ({top.DistanceDisplay})");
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
                        actionLogs.Add($"🌌 Servidor: {snap.ServerMessage} | BGS Tick: {(snap.LastBgsTickUtc?.ToString("yyyy-MM-dd HH:mm") ?? "?")}Z");
                        break;
                    }

                case "LOGBOOK_GENERATE":
                    if (Logbook is not null)
                    {
                        string scope = string.IsNullOrWhiteSpace(param) ? "session" : param.Trim();
                        var (lbOk, lbEntry, lbMsg) = await Logbook.GenerateEntryAsync(scope, useAiNarrative: _configService.Current.EnableAiCopilot, ct: ct).ConfigureAwait(false);
                        actionLogs.Add(lbOk && lbEntry is not null
                            ? $"📖 {lbEntry.Title} ({lbEntry.TotalJumps} jumps, {lbEntry.TotalDistanceLy:0.1} LY)"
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
                                _ => null
                            };
                            if (mappedKey is not null)
                            {
                                _proposalManager.EnqueueConfigProposal(
                                    mappedKey,
                                    enable ? "true" : "false",
                                    AiConfigProposalManager.FormatLocalizedProposalQuestion(cfg.InterfaceLanguage, enable ? "toggle_on" : "toggle_off", tgParts[0].ToUpperInvariant()));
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
                            actionLogs.Add("📻 Radio detenida.");
                        }
                        else if (radioArg.StartsWith("volume:", StringComparison.OrdinalIgnoreCase) &&
                                 AiConfigProposalManager.TryParseFlexibleInt(radioArg[7..].Trim(), out int vol))
                        {
                            int clamped = Math.Clamp(vol, 0, 100);
                            _proposalManager.EnqueueConfigProposal(
                                "RadioVolumePercent",
                                clamped.ToString(CultureInfo.InvariantCulture),
                                AiConfigProposalManager.FormatLocalizedProposalQuestion(cfg.InterfaceLanguage, "radio_volume", $"{clamped}%"));
                        }
                        else if (radioArg.Equals("play", StringComparison.OrdinalIgnoreCase) ||
                                 radioArg.Equals("on", StringComparison.OrdinalIgnoreCase))
                        {
                            _ = CockpitRadio.PlayAsync().ContinueWith(
                                t => AppDiagnosticsLogger.ExternalFailure("AI Copilot Radio", "Failed starting cockpit radio playback.", t.Exception!.GetBaseException()),
                                CancellationToken.None,
                                TaskContinuationOptions.OnlyOnFaulted,
                                TaskScheduler.Default);
                            actionLogs.Add("📻 Reproduciendo radio de cabina.");
                        }
                        else
                        {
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
                                actionLogs.Add($"📻 Sintonizando {match.Name}.");
                            }
                            else
                            {
                                actionLogs.Add($"⚠ Emisora no encontrada: {radioArg}");
                            }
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

        string[] words = normalizedInput.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
            return true;

        if (VoiceMacroQuestionStarters.Contains(words[0]))
            return true;

        foreach (string w in words)
        {
            if (VoiceMacroNegationWords.Contains(w))
                return true;
        }

        return false;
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

            var aliases = macro.TriggerPhrase.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (string alias in aliases)
            {
                string normAlias = AiTextUtilities.NormalizeVoiceMatchText(alias, null);
                if (string.IsNullOrWhiteSpace(normAlias))
                    continue;

                int aliasWordCount = CountWords(normAlias);
                if (inputWordCount <= aliasWordCount + 1 &&
                    (normalizedInput.Equals(normAlias, StringComparison.Ordinal) ||
                     normalizedInput.StartsWith(normAlias + " ", StringComparison.Ordinal) ||
                     normalizedInput.EndsWith(" " + normAlias, StringComparison.Ordinal)))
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
                string blockedMsg = $"🛡 Seguridad manos libres: '{blockedStep}' bloqueado (usa Push-to-Talk o teclado para confirmar).";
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
            _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(spoken, cfg.InterfaceLanguage));
            Volatile.Write(ref _lastSpokenReply, spoken);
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
