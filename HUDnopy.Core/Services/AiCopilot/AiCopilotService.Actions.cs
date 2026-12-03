// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/AiCopilot/AiCopilotService.Actions.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Embedded [[ACTION:...]] execution, instant voice macros, voice
//              normalization, and zero-LLM cockpit telemetry replies.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Speech.Recognition;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using HUDnopy.Models;
using HUDnopy.Services.Integrations;
using static HUDnopy.Services.JsonElementExtensions;

namespace HUDnopy.Services;

public sealed partial class AiCopilotService
{
    private static readonly FrozenSet<string> DangerousHandsFreeBindings = new[]
    {
        "EjectAllCargo",
        "SilentRunning",
        "ToggleButtonUpInput",
        "Macro:SilentEscape"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static bool IsDangerousHandsFreeAction(AppConfig cfg, string? actionId, int depth = 0)
    {
        if (string.IsNullOrWhiteSpace(actionId))
            return false;

        string trimmed = actionId.Trim();
        if (DangerousHandsFreeBindings.Contains(trimmed))
            return true;

        if (depth >= 3)
            return false;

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

    private async Task<string> ProcessEmbeddedActionsAsync(
        AppConfig cfg,
        string rawReply,
        bool isHandsFree = false,
        CancellationToken ct = default)
    {
        // Always strip any residual [[QUERY:...]] tags and extract safe [[PROPOSE_CONFIG|...]] proposals
        string sanitized = QueryTagRegex().Replace(rawReply, "").Trim();
        ExtractConfigProposals(ref sanitized);

        if (!cfg.AiAllowActions || !sanitized.Contains("ACTION", StringComparison.OrdinalIgnoreCase))
            return StripInternalTags(sanitized);

        var matches = ActionCaptureRegex().Matches(sanitized);
        string cleanText = ActionTagRegex().Replace(sanitized, "").Trim();
        var actionLogs = new List<string>();

        foreach (Match m in matches.Cast<Match>().Take(8))
        {
            ct.ThrowIfCancellationRequested();
            string kind = m.Groups[1].Value.Trim().ToUpperInvariant();
            string param = TrimOuterQuotes(m.Groups[2].Value);

            switch (kind)
            {
                case "BIND":
                    if (isHandsFree && IsDangerousHandsFreeAction(cfg, param))
                    {
                        actionLogs.Add($"🛡 Seguridad manos libres: '{param}' bloqueado (usa Push-to-Talk o teclado para confirmar).");
                        break;
                    }
                    var (ok, msg) = await _inputSimulator.ExecuteActionAsync(param, ct);
                    actionLogs.Add(ok ? $"⚡ {msg}" : $"⚠ {msg}");
                    break;

                case "GALNET_READ":
                    {
                        if (_galnetService.Articles.Count == 0)
                            await _galnetService.RefreshAsync(cfg.InterfaceLanguage);
                        int idx = int.TryParse(param, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n - 1 : 0;
                        if (idx >= 0 && idx < _galnetService.Articles.Count)
                        {
                            var art = _galnetService.Articles[idx];
                            string fullText = $"{art.Title}. {art.Body}";
                            if (cfg.AiSpeakReplies)
                                _speechService.SpeakCustomText(NormalizeTextForSpeech(fullText, cfg.InterfaceLanguage));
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
                        var (sOk, results, sMsg) = await _spanshService.SearchNearestServicesAsync(param, state.CurrentSystem, state.StarPos);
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
                    string[] parts = param.Split(new[] { '|', ':' }, 2, StringSplitOptions.TrimEntries);
                    if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[1]))
                    {
                        SpanshRouteRequested?.Invoke(parts[0].ToLowerInvariant(), parts[1]);
                        actionLogs.Add($"🧭 Ruta Spansh ({parts[0]}) → {parts[1]} solicitada.");
                    }
                    break;

                case "SPANSH_ITEM":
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
                        CopySystemRequested?.Invoke(param);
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
                    SpanshTradeRequested?.Invoke();
                    actionLogs.Add("💰 Planificando ruta comercial en Spansh...");
                    break;

                case "SPANSH_MINING":
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        SpanshMiningRequested?.Invoke(param);
                        actionLogs.Add($"⛏ Buscando anillos prístinos de {param} en Spansh...");
                    }
                    break;

                case "COLONISATION_SUPPLIER":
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
                    lock (ConfigService.StateSyncRoot)
                        _configService.Current.EngineeringWishlistBlueprints?.Clear();
                    _configService.Save();
                    WishlistAddRequested?.Invoke("__CLEAR__");
                    actionLogs.Add("★ Lista de deseos de ingeniería vaciada.");
                    break;

                case "PIP_PRESET":
                    {
                        string preset = (param ?? "balanced").Trim().ToLowerInvariant();
                        string[] seq = preset switch
                        {
                            "combat" or "combate" or "attack" => ["ResetPowerDistribution", "IncreaseWeaponsPower", "IncreaseWeaponsPower", "IncreaseSystemsPower", "IncreaseWeaponsPower"],
                            "tank" or "shields" or "escudos" => ["ResetPowerDistribution", "IncreaseSystemsPower", "IncreaseSystemsPower", "IncreaseWeaponsPower", "IncreaseSystemsPower"],
                            "escape" or "huida" or "flee" => ["ResetPowerDistribution", "IncreaseSystemsPower", "IncreaseSystemsPower", "IncreaseEnginesPower", "IncreaseEnginesPower"],
                            "explore" or "exploracion" or "speed" => ["ResetPowerDistribution", "IncreaseEnginesPower", "IncreaseEnginesPower", "IncreaseSystemsPower", "IncreaseEnginesPower"],
                            "mining" or "mineria" => ["ResetPowerDistribution", "IncreaseWeaponsPower", "IncreaseWeaponsPower", "IncreaseEnginesPower", "IncreaseWeaponsPower"],
                            _ => ["ResetPowerDistribution"]
                        };
                        bool allOk = true;
                        string? lastError = null;
                        foreach (string step in seq)
                        {
                            var (pipOk, pipMsg) = await _inputSimulator.ExecuteActionAsync(step, ct);
                            if (!pipOk)
                            {
                                allOk = false;
                                lastError = pipMsg;
                                break;
                            }
                            await Task.Delay(65, ct);
                        }
                        actionLogs.Add(allOk
                            ? $"⚡ Pips configurados: {preset}"
                            : $"⚠ Error configurando pips ({preset}): {lastError}");
                        break;
                    }

                case "MINING_FILTER":
                    {
                        string[] mfParts = param.Split('|', 2, StringSplitOptions.TrimEntries);
                        if (mfParts.Length >= 1 && !string.IsNullOrWhiteSpace(mfParts[0]))
                            _configService.Current.MiningTargetMinerals = mfParts[0];
                        if (mfParts.Length == 2 && int.TryParse(mfParts[1].TrimEnd('%'), NumberStyles.Integer, CultureInfo.InvariantCulture, out int minPct))
                            _configService.Current.MiningMinPercent = Math.Clamp(minPct, 1, 100);
                        _configService.Save();
                        actionLogs.Add($"⛏ Filtro minería: {_configService.Current.MiningTargetMinerals} (≥{_configService.Current.MiningMinPercent}%)");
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
                            MemoryChanged?.Invoke();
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
                            MemoryChanged?.Invoke();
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
                    if (TryParseFlexibleInt(param, out int delta))
                    {
                        int targetRate = delta == 0 ? 0 : Math.Clamp(cfg.SpeechRate + delta, -5, 5);
                        string sign = targetRate > 0 ? $"+{targetRate}" : targetRate.ToString(CultureInfo.InvariantCulture);
                        EnqueueConfigProposal("SpeechRate", targetRate.ToString(CultureInfo.InvariantCulture), FormatLocalizedProposalQuestion(cfg.InterfaceLanguage, "speech_rate", sign));
                    }
                    break;

                case "DELAY":
                    if (int.TryParse(param, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ms))
                        await Task.Delay(Math.Clamp(ms, 100, 5000), ct);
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
                            _ = _communitySync.SetEdsmSystemCommentAsync(sys, param);
                        actionLogs.Add($"📝 Nota guardada en {sys}.");
                    }
                    break;

                case "DISCORD":
                    if (_discord is not null && !string.IsNullOrWhiteSpace(param))
                    {
                        var (dOk, dMsg) = await _discord.SendWebhookAsync("🛰 COVAS Report", param);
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
                        var (dsOk, dsMsg) = await _discord.SendWebhookAsync(title, body);
                        actionLogs.Add(dsOk ? $"📨 {dsMsg}" : $"⚠ {dsMsg}");
                    }
                    break;

                case "DISCORD_EXPEDITION":
                    if (_discord is not null)
                    {
                        var exp = await ExpeditionAnalyticsService.AnalyzeFolderAsync(_configService.Current.JournalFolderPath, maxFiles: 100);
                        string body = $"**Journals:** {exp.JournalsScanned:N0} | **Jumps:** {exp.TotalJumps:N0} ({exp.TotalDistanceLy:N1} LY)\n**Unique Systems:** {exp.UniqueSystems:N0} | **ELW/WW/AW:** {exp.EarthLikeWorlds}/{exp.WaterWorlds}/{exp.AmmoniaWorlds}\n**Exobiology:** {exp.OrganicsAnalysed:N0} | **Missions:** {exp.MissionsCompleted:N0} | **Earnings:** {exp.TotalBountiesAndSalesCredits:N0} CR";
                        var (deOk, deMsg) = await _discord.SendWebhookAsync($"🧭 {_fileWatcher.State.CommanderName} — Expedition Report", body, 0x3498DB);
                        actionLogs.Add(deOk ? $"📨 {deMsg}" : $"⚠ {deMsg}");
                    }
                    break;

                case "DISCORD_SCREENSHOT":
                    if (_discord is not null)
                    {
                        byte[]? shot = CapturePrimaryScreenJpeg(maxWidth: 1600, jpegQuality: 84);
                        if (shot is { Length: > 0 })
                        {
                            var st = _fileWatcher.State;
                            string caption = string.IsNullOrWhiteSpace(param) || param.Equals("now", StringComparison.OrdinalIgnoreCase)
                                ? ""
                                : $"{param}\n\n";
                            string loc = !string.IsNullOrWhiteSpace(st.BodyName) ? $"{st.CurrentSystem} · {st.BodyName}" : st.CurrentSystem;
                            string desc = $"{caption}**System:** `{loc}` | **Ship:** {st.ShipType} ({st.ShipName}) | **CMDR:** {st.CommanderName}";
                            var (ssOk, ssMsg) = await _discord.SendWebhookWithImageAsync($"📸 {st.CommanderName} — Cockpit Capture", desc, shot);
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
                            var (dcOk, dcMsg) = await _discord.SendWebhookAsync($"🚢 {fc.Name} [{fc.Callsign}] — Carrier Status", body, 0xFF7100);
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
                        var (dbOk, dbMsg) = await _discord.SendWebhookAsync($"🛠 {st.CommanderName} — Ship Loadout", body, 0x9B59B6);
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
                        EnqueueConfigProposal("AddBgsFaction", fac, FormatLocalizedProposalQuestion(cfg.InterfaceLanguage, "bgs_add", fac));
                    }
                    break;

                case "BGS_WATCH_REMOVE":
                    if (!string.IsNullOrWhiteSpace(param))
                    {
                        string fac = param.Trim();
                        EnqueueConfigProposal("RemoveBgsFaction", fac, FormatLocalizedProposalQuestion(cfg.InterfaceLanguage, "bgs_remove", fac));
                    }
                    break;

                case "INARA_OPEN":
                    {
                        string[] iParts = param.Split('|', 2, StringSplitOptions.TrimEntries);
                        string iKind = iParts.Length >= 1 ? iParts[0] : "system";
                        string iTarget = iParts.Length == 2 && !string.IsNullOrWhiteSpace(iParts[1])
                            ? iParts[1]
                            : _fileWatcher.State.CurrentSystem;
                        if (!string.IsNullOrWhiteSpace(iTarget))
                        {
                            string url = CommunitySyncService.BuildInaraDeepLink(iKind, iTarget);
                            try
                            {
                                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = url, UseShellExecute = true });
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
                        var (cOk, cMsg) = await _frontierCapi.SyncAllAsync(includeDockedEndpoints: _fileWatcher.State.Docked);
                        actionLogs.Add(cOk ? $"🔄 {cMsg}" : $"⚠ {cMsg}");
                    }
                    break;

                case "CAPI_JOURNAL":
                    if (_frontierCapi is not null)
                    {
                        var (jOk, _, jMsg) = await _frontierCapi.FetchJournalHistoryAsync();
                        actionLogs.Add(jOk ? $"📜 {jMsg}" : $"⚠ {jMsg}");
                    }
                    break;

                case "BGS_REFRESH":
                    if (_eliteBgsWatchlist is not null)
                    {
                        var (bOk, _, bMsg) = await _eliteBgsWatchlist.RefreshAsync();
                        actionLogs.Add(bOk ? $"🏛 {bMsg}" : $"⚠ {bMsg}");
                    }
                    break;

                case "DSSA_FIND":
                    if (_edastroCanonn is not null)
                    {
                        var (dsOk, carriers, dsMsg) = await _edastroCanonn.GetNearestDssaCarriersAsync();
                        if (dsOk && carriers.Count > 0)
                        {
                            var top = carriers[0];
                            CopySystemRequested?.Invoke(top.SystemName);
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
                        var (aOk, offers, aMsg) = await _ardentMarket.SearchCommodityAsync(comm, mode);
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
                        var snap = await _galaxyStatus.RefreshAsync();
                        actionLogs.Add($"🌌 Servidor: {snap.ServerMessage} | BGS Tick: {(snap.LastBgsTickUtc?.ToString("yyyy-MM-dd HH:mm") ?? "?")}Z");
                        break;
                    }

                case "TOGGLE_INTEGRATION":
                    {
                        string[] tgParts = param.Split('|', 2, StringSplitOptions.TrimEntries);
                        if (tgParts.Length == 2)
                        {
                            string api = tgParts[0].ToLowerInvariant();
                            bool enable = tgParts[1].Equals("on", StringComparison.OrdinalIgnoreCase) || tgParts[1].Equals("true", StringComparison.OrdinalIgnoreCase);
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
                                EnqueueConfigProposal(mappedKey, enable ? "true" : "false", FormatLocalizedProposalQuestion(cfg.InterfaceLanguage, enable ? "toggle_on" : "toggle_off", tgParts[0].ToUpperInvariant()));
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
                                 TryParseFlexibleInt(radioArg[7..].Trim(), out int vol))
                        {
                            int clamped = Math.Clamp(vol, 0, 100);
                            EnqueueConfigProposal(
                                "RadioVolumePercent",
                                clamped.ToString(CultureInfo.InvariantCulture),
                                FormatLocalizedProposalQuestion(cfg.InterfaceLanguage, "radio_volume", $"{clamped}%"));
                        }
                        else if (radioArg.Equals("play", StringComparison.OrdinalIgnoreCase) ||
                                 radioArg.Equals("on", StringComparison.OrdinalIgnoreCase))
                        {
                            _ = CockpitRadio.PlayAsync();
                            actionLogs.Add("📻 Reproduciendo radio de cabina.");
                        }
                        else
                        {
                            var match = CockpitRadio.GetAllStations().FirstOrDefault(st =>
                                st.Id.Equals(radioArg, StringComparison.OrdinalIgnoreCase) ||
                                st.Name.Contains(radioArg, StringComparison.OrdinalIgnoreCase));
                            if (match is not null)
                            {
                                _ = CockpitRadio.PlayAsync(match.Id);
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
            return cleanText;

        return string.IsNullOrWhiteSpace(cleanText)
            ? string.Join("\n", actionLogs)
            : $"{cleanText}\n\n{string.Join("\n", actionLogs)}";
    }

    // =========================================================================
    // Dynamic Bindings, Zero-LLM Voice Macros & 2-Step ReAct Live Queries
    // =========================================================================

    /// <summary>
    /// Builds a compact list of keyboard-bound actions and macros relevant to the active vehicle mode
    /// (Main Ship, SRV, Fighter, or On-Foot) from the commander's live .binds profile.
    /// </summary>
    private string BuildDynamicBindingsPromptList(ShipState s)
    {
        var all = _bindingsService.Bindings;
        if (all is null || all.Count == 0)
            return "LandingGearToggle, ShipSpotLightToggle, ToggleCargoScoop, DeployHardpointToggle, NightVisionToggle";

        IEnumerable<GameBinding> filtered = all.Where(static b =>
            b.HasKeyboardBind || string.Equals(b.PrimaryDevice, "Macro", StringComparison.OrdinalIgnoreCase));

        if (s.OnFoot)
        {
            filtered = filtered.Where(static b =>
                b.Category.Contains("Pie", StringComparison.OrdinalIgnoreCase) ||
                b.Category.Contains("Macro", StringComparison.OrdinalIgnoreCase) ||
                b.ActionId.StartsWith("Humanoid", StringComparison.OrdinalIgnoreCase));
        }
        else if (s.InSRV)
        {
            filtered = filtered.Where(static b =>
                b.Category.Contains("SRV", StringComparison.OrdinalIgnoreCase) ||
                b.Category.Contains("Paneles", StringComparison.OrdinalIgnoreCase) ||
                b.Category.Contains("Macro", StringComparison.OrdinalIgnoreCase));
        }
        else if (s.InFighter)
        {
            filtered = filtered.Where(static b =>
                b.Category.Contains("Combate", StringComparison.OrdinalIgnoreCase) ||
                b.Category.Contains("Energía", StringComparison.OrdinalIgnoreCase) ||
                b.Category.Contains("Caza", StringComparison.OrdinalIgnoreCase) ||
                b.Category.Contains("Macro", StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            filtered = filtered.Where(static b =>
                !b.Category.Contains("Pie", StringComparison.OrdinalIgnoreCase) &&
                !b.Category.Contains("SRV", StringComparison.OrdinalIgnoreCase) &&
                !b.Category.Contains("Otros", StringComparison.OrdinalIgnoreCase));
        }

        var ids = filtered.Select(static b => b.ActionId).Distinct(StringComparer.OrdinalIgnoreCase).Take(45).ToList();
        return ids.Count > 0 ? string.Join(", ", ids) : "LandingGearToggle, ShipSpotLightToggle, ToggleCargoScoop";
    }

    /// <summary>
    /// Checks whether the commander's input matches an instant zero-LLM voice macro and executes it immediately.
    /// </summary>
    private async Task<(bool Matched, string Reply)> TryExecuteVoiceMacroAsync(
        AppConfig cfg,
        string rawPrompt,
        bool isHandsFree = false)
    {
        List<VoiceMacroDefinition>? macrosSnapshot;
        lock (ConfigService.StateSyncRoot)
            macrosSnapshot = cfg.AiVoiceMacros?.ToList();

        if (macrosSnapshot is not { Count: > 0 } || string.IsNullOrWhiteSpace(rawPrompt))
            return (false, "");

        string normalizedInput = NormalizeVoiceMatchText(rawPrompt, cfg.AiWakeWord);
        if (string.IsNullOrWhiteSpace(normalizedInput))
            return (false, "");

        VoiceMacroDefinition? match = null;
        foreach (var macro in macrosSnapshot)
        {
            if (string.IsNullOrWhiteSpace(macro.TriggerPhrase) || string.IsNullOrWhiteSpace(macro.Steps))
                continue;

            var aliases = macro.TriggerPhrase.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (string alias in aliases)
            {
                string normAlias = NormalizeVoiceMatchText(alias, null);
                if (string.IsNullOrWhiteSpace(normAlias))
                    continue;

                if (normalizedInput.Equals(normAlias, StringComparison.Ordinal) ||
                    normalizedInput.StartsWith(normAlias + " ", StringComparison.Ordinal) ||
                    normalizedInput.EndsWith(" " + normAlias, StringComparison.Ordinal))
                {
                    match = macro;
                    break;
                }

                // Fuzzy tolerance for minor STT phonetic/spelling slips (Levenshtein distance)
                int maxDist = normAlias.Length >= 10 ? 2 : (normAlias.Length >= 5 ? 1 : 0);
                if (maxDist > 0 && Math.Abs(normalizedInput.Length - normAlias.Length) <= maxDist &&
                    ComputeLevenshteinDistance(normalizedInput, normAlias) <= maxDist)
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
        foreach (string step in steps)
        {
            if (step.StartsWith("DELAY:", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(step["DELAY:".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ms))
                    await Task.Delay(Math.Clamp(ms, 50, 5000));
                continue;
            }

            var (ok, msg) = await _inputSimulator.ExecuteActionAsync(step);
            logs.Add(ok ? $"⚡ {msg}" : $"⚠ {msg}");
            if (!ok)
                break;
            await Task.Delay(75);
        }

        string spoken = !string.IsNullOrWhiteSpace(match.SpokenConfirmation)
            ? match.SpokenConfirmation.Trim()
            : $"Macro ejecutada: {match.TriggerPhrase.Split(',')[0].Trim()}.";

        if (cfg.AiSpeakReplies)
            _speechService.SpeakCustomText(NormalizeTextForSpeech(spoken, cfg.InterfaceLanguage));

        string reply = logs.Count > 0 ? $"{spoken}\n\n{string.Join("\n", logs)}" : spoken;
        return (true, reply);
    }

    internal static string NormalizeVoiceMatchText(string text, string? wakeWord)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";

        string s = text.Trim().ToLowerInvariant();
        string formD;
        try
        {
            formD = s.Normalize(NormalizationForm.FormD);
        }
        catch (ArgumentException)
        {
            formD = s;
        }

        var sb = new StringBuilder(formD.Length);
        for (int i = 0; i < formD.Length; i++)
        {
            char c = formD[i];
            // Preserve Cyrillic 'й' ('и' + combining breve U+0306 in FormD)
            if (c == 'и' && i + 1 < formD.Length && formD[i + 1] == '\u0306')
            {
                sb.Append('й');
                i++;
                continue;
            }
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat == UnicodeCategory.NonSpacingMark)
                continue;
            if (char.IsLetterOrDigit(c) || char.IsWhiteSpace(c))
                sb.Append(c);
            else
                sb.Append(' ');
        }

        string cleaned = MultiWhitespaceRegex().Replace(sb.ToString(), " ").Trim();
        string normWake = string.IsNullOrWhiteSpace(wakeWord) ? "" : NormalizeVoiceMatchText(wakeWord, null);
        string phonWake = string.IsNullOrEmpty(normWake) ? "" : NormalizePhonetic(normWake);
        string[] leadingFillers = ["por favor ", "oye ", "eh ", "please ", "hey ", "ok ", "okay ", "bitte ", "dis ", "ei "];

        bool stripped;
        do
        {
            stripped = false;
            foreach (string filler in leadingFillers)
            {
                if (cleaned.StartsWith(filler, StringComparison.Ordinal))
                {
                    cleaned = cleaned[filler.Length..].TrimStart();
                    stripped = true;
                }
            }

            if (!string.IsNullOrEmpty(normWake))
            {
                if (cleaned.Equals(normWake, StringComparison.Ordinal))
                {
                    cleaned = "";
                    stripped = true;
                }
                else if (cleaned.StartsWith(normWake + " ", StringComparison.Ordinal))
                {
                    cleaned = cleaned[(normWake.Length + 1)..].TrimStart();
                    stripped = true;
                }
                else if (!normWake.Contains(' ') && phonWake.Length >= 4)
                {
                    int firstSpace = cleaned.IndexOf(' ');
                    string firstToken = firstSpace > 0 ? cleaned[..firstSpace] : cleaned;
                    string phonFirst = NormalizePhonetic(firstToken);
                    bool phoneticMatch = firstSpace > 0
                        ? Math.Abs(phonFirst.Length - phonWake.Length) <= 1 && ComputeEditDistance(phonFirst, phonWake) <= 1
                        : string.Equals(phonFirst, phonWake, StringComparison.Ordinal);
                    if (phoneticMatch)
                    {
                        cleaned = firstSpace > 0 ? cleaned[(firstSpace + 1)..].TrimStart() : "";
                        stripped = true;
                    }
                }
            }
        } while (stripped);

        return cleaned;
    }

    internal static int ComputeLevenshteinDistance(string a, string b)
    {
        if (string.IsNullOrEmpty(a)) return b?.Length ?? 0;
        if (string.IsNullOrEmpty(b)) return a.Length;

        int n = a.Length, m = b.Length;
        int[] prev = new int[m + 1];
        int[] curr = new int[m + 1];
        for (int j = 0; j <= m; j++) prev[j] = j;

        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[m];
    }

    /// <summary>
    /// Answers ultra-frequent single-stat cockpit voice queries in 0 ms / 0 LLM tokens.
    /// </summary>
    private (bool Matched, string Reply) TryAnswerInstantTelemetryQuery(AppConfig cfg, string rawPrompt)
    {
        string norm = NormalizeVoiceMatchText(rawPrompt, cfg.AiWakeWord);
        if (string.IsNullOrWhiteSpace(norm))
            return (false, "");

        int wordCount = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        if (wordCount > 6)
            return (false, "");

        var s = _fileWatcher.State;
        var ops = HUDnopy.Localization.OperationsTranslations.ForLanguage(cfg.InterfaceLanguage);
        var cult = CultureInfo.GetCultureInfo(cfg.InterfaceLanguage);

        if (norm is "combustible" or "nivel de combustible" or "cuanto combustible" or "cuanto combustible tengo"
            or "fuel" or "fuel level" or "how much fuel" or "how much fuel left"
            or "carburant" or "niveau de carburant" or "treibstoff" or "treibstoffstand"
            or "топливо" or "сколько топлива" or "combustivel" or "nivel de combustivel")
        {
            if (s.FuelMax <= 0) return (false, "");
            double pct = Math.Clamp((s.FuelMain / s.FuelMax) * 100.0, 0, 100);
            return (true, string.Format(cult, ops["covasInstantFuel"], pct.ToString("0", cult), s.FuelMain.ToString("0.0", cult), s.FuelMax.ToString("0.0", cult)));
        }

        if (norm is "casco" or "estado del casco" or "como esta el casco" or "integridad del casco"
            or "hull" or "hull status" or "hull integrity"
            or "coque" or "etat de la coque" or "hulle" or "hullenintegritat"
            or "корпус" or "целостность корпуса" or "integridade do casco")
        {
            string shields = s.ShieldsUp ? ops["covasInstantShieldsOnline"] : ops["covasInstantShieldsOffline"];
            return (true, string.Format(cult, ops["covasInstantHull"], s.HullHealth.ToString("0", cult), shields));
        }

        if (norm is "plataforma" or "que plataforma" or "que plataforma tengo" or "donde aterrizo"
            or "landing pad" or "which landing pad" or "where do i land"
            or "aire d atterrissage" or "landeplatz" or "площадка" or "посадочная площадка" or "onde pouso")
        {
            if (s.AssignedLandingPad is int pad && pad > 0)
            {
                var padInfo = LandingPadLocatorService.Resolve(pad, s.AssignedLandingStationType);
                return (true, padInfo.FormatGuidance(cfg.InterfaceLanguage));
            }
            return (true, ops["covasInstantNoPad"]);
        }

        if (norm is "saltos" or "cuantos saltos" or "cuantos saltos quedan" or "saltos restantes"
            or "jumps" or "jumps left" or "jumps remaining" or "how many jumps left"
            or "sauts" or "combien de sauts" or "sprunge" or "wie viele sprunge"
            or "прыжки" or "сколько прыжков" or "quantos saltos" or "saltos restantes")
        {
            int curIdx = s.NavRoute.FindIndex(static w => w.IsCurrentSystem);
            int rem = Math.Max(0, s.NavRoute.Count - 1 - Math.Max(0, curIdx));
            if (rem == 0)
                return (true, ops["covasInstantNoRoute"]);
            string tpl = s.RouteHasNoFuelStar ? ops["covasInstantJumpsNoFuel"] : ops["covasInstantJumps"];
            return (true, string.Format(cult, tpl, rem));
        }

        if (norm is "creditos" or "cuantos creditos" or "cuantos creditos tengo" or "saldo" or "mi saldo"
            or "credits" or "balance" or "how many credits" or "my credits"
            or "combien de credits" or "wie viele credits" or "кредиты" or "сколько кредитов" or "quantos creditos")
        {
            return (true, string.Format(cult, ops["covasInstantCredits"], s.Credits.ToString("N0", cult)));
        }

        if (norm is "donde estoy" or "en que sistema estoy" or "sistema actual" or "ubicacion" or "mi ubicacion"
            or "where am i" or "current system" or "my location"
            or "ou suis je" or "systeme actuel" or "wo bin ich" or "aktuelles system"
            or "где я" or "текущая система" or "onde estou" or "sistema atual")
        {
            string sys = string.IsNullOrWhiteSpace(s.CurrentSystem) ? "---" : s.CurrentSystem;
            if (!string.IsNullOrWhiteSpace(s.StationName))
                return (true, string.Format(cult, ops["covasInstantLocationDocked"], sys, s.StationName));
            if (!string.IsNullOrWhiteSpace(s.BodyName))
                return (true, string.Format(cult, ops["covasInstantLocationBody"], sys, s.BodyName));
            return (true, string.Format(cult, ops["covasInstantLocation"], sys));
        }

        if (norm is "carga" or "cuanta carga" or "cuanta carga llevo" or "bodega" or "estado de la bodega"
            or "cargo" or "how much cargo" or "cargo hold"
            or "soute" or "fracht" or "frachtraum" or "груз" or "трюм" or "porao" or "quanta carga")
        {
            string amount = s.CargoCapacity > 0 ? $"{s.CargoUsed}/{s.CargoCapacity}" : s.CargoUsed.ToString(cult);
            return (true, string.Format(cult, ops["covasInstantCargo"], amount));
        }

        if (norm is "drones" or "cuantos drones" or "cuantos drones llevo"
            or "limpets" or "how many limpets" or "combien de drones" or "drohnen" or "дроны" or "сколько дронов" or "quantos drones")
        {
            return (true, string.Format(cult, ops["covasInstantLimpets"], s.LimpetCount));
        }

        if (norm is "valor sin vender" or "cuanto llevo en exploracion" or "valor de exploracion" or "exobiologia acumulada"
            or "unsold exploration" or "exploration value" or "exobiology value"
            or "donnees non vendues" or "unverkaufte daten" or "непроданные данные" or "dados nao vendidos")
        {
            long total = s.UnsoldCartographyCredits + s.UnsoldExobiologyCredits;
            return (true, string.Format(
                cult,
                ops["covasInstantUnsold"],
                total.ToString("N0", cult),
                s.UnsoldCartographyCredits.ToString("N0", cult),
                s.UnsoldExobiologyCredits.ToString("N0", cult)));
        }

        if (norm is "objetivo" or "a quien apunto" or "quien es mi objetivo" or "estado del objetivo"
            or "target" or "current target" or "target status"
            or "cible" or "ziel" or "цель" or "alvo")
        {
            if (s.CurrentTarget is null || string.IsNullOrWhiteSpace(s.CurrentTarget.PilotName))
                return (true, ops["covasInstantNoTarget"]);
            return (true, QueryCurrentTargetReport());
        }

        if (norm is "siguiente estrella" or "es repostable" or "estrella repostable"
            or "next star" or "is next star scoopable"
            or "prochaine etoile" or "nachster stern" or "следующая звезда" or "proxima estrela")
        {
            if (string.IsNullOrWhiteSpace(s.JumpTargetSystem))
                return (true, ops["covasInstantNoJumpTarget"]);
            string cls = string.IsNullOrWhiteSpace(s.JumpTargetStarClass) ? "?" : s.JumpTargetStarClass;
            string tpl = s.JumpTargetIsScoopable ? ops["covasInstantNextStarScoop"] : ops["covasInstantNextStarNoScoop"];
            return (true, string.Format(cult, tpl, s.JumpTargetSystem, cls));
        }

        return (false, "");
    }

}
