// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/AiCopilot/AiConfigProposalManager.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Level 3 COVAS configuration audit, FIFO proposal queue with TTL,
//              6-language value normalization, and hands-free voice confirmation.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using HUDnopy.Models;
using HUDnopy.Services.Integrations;

namespace HUDnopy.Services.AiCopilot;

/// <summary>
/// Manages Level 3 COVAS configuration proposals (enqueueing, TTL pruning, whitelist/range normalization,
/// tactile/voice confirmation or dismissal, and secret-free configuration auditing).
/// </summary>
internal sealed class AiConfigProposalManager
{
    private const long ConfigProposalTtlMs = 120_000;

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly AlertSpeechService _speechService;
    private readonly EliteBgsWatchlistService? _eliteBgsWatchlist;
    private readonly DiscordIntegrationService? _discord;
    private readonly Func<CockpitRadioService?> _getCockpitRadio;
    private readonly Action _clearWakeWordFollowUpWindow;
    private readonly Action<string>? _onProposalSpokenReply;

    private readonly object _proposalLock = new();
    private readonly List<(AiConfigProposal Proposal, long CreatedTickMs)> _pendingConfigProposals = new();

    public event Action<AiConfigProposal>? ConfigProposalSuggested;
    public event Action? ConfigProposalApplied;

    private static readonly FrozenSet<string> AllowedConfigProposalKeys = new[]
    {
        "EnableEliteBgsWatchlist", "AddBgsFaction", "RemoveBgsFaction",
        "EnableEdsmSync", "EnableInaraSync", "EnableEddnUpload", "EnableFrontierCapi",
        "EnableSpanshSystemData", "EnableArdentMarketApi",
        "EnableGalpedia", "EnableEdastroDssa", "EnableCanonnUpload", "EnableDiscord",
        "AiRequireWakeWord", "AiWakeWord", "AiWakeWordFollowUpEnabled", "AiWakeWordFollowUpSeconds",
        "AiPttAutoStopOnSilence", "AiAutoDisableWhenNoMic", "AiSpeakReplies",
        "WhisperModelId",
        "AudioMasterVolumePercent", "AudioMasterMuted",
        "AudioVoiceVolumePercent", "AudioVoiceMuted",
        "AlertSoundVolumePercent", "AudioAlertsMuted",
        "RadioVolumePercent", "AudioRadioMuted",
        "SpeechRate", "AudioVoiceDspMode", "AudioRogerBeepEnabled",
        "FuelLowThresholdPercent", "FuelCriticalThresholdPercent", "HullCriticalThresholdPercent",
        "HighGravityThresholdG"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> GenericBgsFactionWords = new[]
    {
        "corporation", "united", "empire", "federal", "federation", "alliance", "system", "systems",
        "party", "future", "silver", "league", "cartel", "brotherhood", "company", "holdings",
        "group", "network", "solutions", "industries", "galactic", "interstellar", "blue", "gold",
        "green", "purple", "crimson", "jet", "mob", "mafia", "gang", "crew", "clan", "order",
        "church", "council", "union", "front", "movement", "libre", "free", "people", "citizens",
        "workers", "miners", "traders", "transport", "mining", "energy", "dynamic", "advanced",
        "national", "imperial", "independent", "regulatory", "state", "pilot", "pilots", "syndicate"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public AiConfigProposalManager(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        AlertSpeechService speechService,
        EliteBgsWatchlistService? eliteBgsWatchlist,
        DiscordIntegrationService? discord,
        Func<CockpitRadioService?> getCockpitRadio,
        Action clearWakeWordFollowUpWindow,
        Action<string>? onProposalSpokenReply = null)
    {
        _configService = configService;
        _fileWatcher = fileWatcher;
        _speechService = speechService;
        _eliteBgsWatchlist = eliteBgsWatchlist;
        _discord = discord;
        _getCockpitRadio = getCockpitRadio;
        _clearWakeWordFollowUpWindow = clearWakeWordFollowUpWindow;
        _onProposalSpokenReply = onProposalSpokenReply;
    }

    private void PruneExpiredConfigProposalsUnsafe()
    {
        long now = Environment.TickCount64;
        _pendingConfigProposals.RemoveAll(entry => now - entry.CreatedTickMs > ConfigProposalTtlMs);
    }

    public IReadOnlyList<AiConfigProposal> GetPendingConfigProposals()
    {
        lock (_proposalLock)
        {
            PruneExpiredConfigProposalsUnsafe();
            return _pendingConfigProposals.Select(static e => e.Proposal).ToList();
        }
    }

    public bool DismissConfigProposal(string proposalId)
    {
        if (string.IsNullOrWhiteSpace(proposalId))
            return false;
        bool removed;
        lock (_proposalLock)
        {
            PruneExpiredConfigProposalsUnsafe();
            removed = _pendingConfigProposals.RemoveAll(e => e.Proposal.Id.Equals(proposalId, StringComparison.Ordinal)) > 0;
        }
        if (removed)
            ConfigProposalApplied?.Invoke();
        return removed;
    }

    public (int AppliedCount, string Message) ApplyAllConfigProposals()
    {
        List<string> ids;
        lock (_proposalLock)
        {
            PruneExpiredConfigProposalsUnsafe();
            ids = _pendingConfigProposals.Select(static e => e.Proposal.Id).ToList();
        }
        if (ids.Count == 0)
            return (0, "No pending proposals.");

        int applied = 0;
        int failed = 0;
        string lastMsg = "";
        string lastErr = "";
        foreach (string id in ids)
        {
            var (ok, msg) = ApplyConfigProposal(id);
            if (ok)
            {
                applied++;
                lastMsg = msg;
            }
            else
            {
                failed++;
                lastErr = msg;
            }
        }
        if (applied > 0 && failed > 0)
            return (applied, $"{applied} COVAS changes applied ({failed} failed: {lastErr}).");
        if (applied > 0)
            return (applied, applied == 1 ? lastMsg : $"{applied} COVAS changes applied.");
        return (0, string.IsNullOrWhiteSpace(lastErr) ? "Proposals expired or already applied." : lastErr);
    }

    public int DismissAllConfigProposals()
    {
        int removed;
        lock (_proposalLock)
        {
            PruneExpiredConfigProposalsUnsafe();
            removed = _pendingConfigProposals.Count;
            _pendingConfigProposals.Clear();
        }
        if (removed > 0)
            ConfigProposalApplied?.Invoke();
        return removed;
    }

    internal static AiCopilotService.ProposalVoiceAction ClassifyPendingProposalVoiceCommand(string rawPrompt, string? wakeWord, bool allowShortYesNo)
    {
        if (string.IsNullOrWhiteSpace(rawPrompt))
            return AiCopilotService.ProposalVoiceAction.None;

        string normalized = AiTextUtilities.NormalizeVoiceMatchText(rawPrompt, wakeWord);
        if (string.IsNullOrWhiteSpace(normalized))
            return AiCopilotService.ProposalVoiceAction.None;

        string[] words = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0 || words.Length > 4)
            return AiCopilotService.ProposalVoiceAction.None;

        // 1. Multi-proposal batch commands (all 6 languages)
        if (normalized is "confirmar todo" or "confirmar todos" or "confirmar todas" or "aplicar todo" or "aplicar todos" or "aceptar todo" or "aceptar todos"
            or "confirm all" or "apply all" or "accept all"
            or "tout confirmer" or "tout appliquer" or "tout accepter"
            or "alle bestatigen" or "alle anwenden" or "alle akzeptieren"
            or "подтвердить все" or "применить все"
            or "confirmar tudo" or "aplicar tudo" or "aceitar tudo")
            return AiCopilotService.ProposalVoiceAction.ConfirmAll;

        if (normalized is "cancelar todo" or "cancelar todos" or "descartar todo" or "descartar todos" or "rechazar todo"
            or "cancel all" or "dismiss all" or "reject all"
            or "tout annuler" or "tout rejeter"
            or "alle abbrechen" or "alle verwerfen"
            or "отменить все" or "отклонить все"
            or "cancelar tudo" or "descartar tudo")
            return AiCopilotService.ProposalVoiceAction.DismissAll;

        // 2. Explicit single-proposal confirm verbs (safe even without wake word when a popup is open)
        if (normalized is "confirmar" or "confirma" or "confirmo" or "aceptar" or "acepta" or "acepto"
            or "aplicar" or "aplica" or "aplico" or "procede" or "proceder" or "adelante" or "dale"
            or "si aplica" or "si confirma" or "si adelante" or "si procede"
            or "confirm" or "accept" or "apply" or "proceed" or "yes apply" or "yes confirm"
            or "confirmer" or "accepter" or "appliquer" or "oui appliquer" or "oui confirmer"
            or "bestatigen" or "akzeptieren" or "anwenden" or "ja anwenden" or "ja bestatigen"
            or "подтвердить" or "подтверждаю" or "применить" or "применяй" or "да применить"
            or "aceitar" or "sim aplicar" or "sim confirmar")
            return AiCopilotService.ProposalVoiceAction.ConfirmOne;

        // 3. Explicit single-proposal dismiss verbs (safe even without wake word when a popup is open)
        if (normalized is "cancelar" or "cancela" or "cancelo" or "descartar" or "descarta" or "descarto"
            or "rechazar" or "rechaza" or "denegar" or "no apliques" or "no confirmar" or "no cambiar"
            or "cancel" or "dismiss" or "reject" or "abort" or "no cancel" or "dont apply" or "don t apply" or "do not apply"
            or "annuler" or "rejeter" or "refuser"
            or "abbrechen" or "verwerfen" or "ablehnen"
            or "отменить" or "отмена" or "отклонить"
            or "recusar" or "nao aplicar")
            return AiCopilotService.ProposalVoiceAction.DismissOne;

        // 4. Short yes/no replies (only when wake word was spoken, follow-up window is active, PTT, or typed)
        if (allowShortYesNo)
        {
            if (normalized is "si" or "vale" or "ok" or "okey" or "okay" or "de acuerdo" or "hecho" or "claro"
                or "yes" or "yep" or "yeah" or "sure" or "do it"
                or "oui" or "d accord" or "daccord"
                or "ja" or "klar" or "einverstanden"
                or "да" or "хорошо" or "ладно"
                or "sim" or "beleza")
                return AiCopilotService.ProposalVoiceAction.ConfirmOne;

            if (normalized is "no" or "nope" or "nah" or "non" or "nein" or "nao" or "нет")
                return AiCopilotService.ProposalVoiceAction.DismissOne;
        }

        return AiCopilotService.ProposalVoiceAction.None;
    }

    internal (bool Handled, string Reply) TryHandlePendingProposalVoiceCommand(AppConfig cfg, string rawPrompt, bool allowShortYesNo = true, bool speakOverride = true)
    {
        var pending = GetPendingConfigProposals();
        if (pending.Count == 0)
            return (false, "");

        var action = ClassifyPendingProposalVoiceCommand(rawPrompt, cfg.AiWakeWord, allowShortYesNo);
        if (action == AiCopilotService.ProposalVoiceAction.None)
            return (false, "");

        string code = (cfg.InterfaceLanguage ?? "en-GB").ToLowerInvariant();
        bool isEs = code.StartsWith("es");
        bool isFr = code.StartsWith("fr");
        bool isDe = code.StartsWith("de");
        bool isRu = code.StartsWith("ru");
        bool isPt = code.StartsWith("pt");

        string reply;
        switch (action)
        {
            case AiCopilotService.ProposalVoiceAction.ConfirmAll:
                {
                    var (count, _) = ApplyAllConfigProposals();
                    reply = count > 0
                        ? (isEs ? $"Aplicados {count} cambios de configuración."
                           : isFr ? $"{count} modifications appliquées."
                           : isDe ? $"{count} Änderungen angewendet."
                           : isRu ? $"Применено изменений: {count}."
                           : isPt ? $"{count} alterações aplicadas."
                           : $"Applied {count} configuration changes.")
                        : (isEs ? "No quedaban propuestas pendientes." : "No pending proposals left.");
                    break;
                }
            case AiCopilotService.ProposalVoiceAction.DismissAll:
                {
                    int count = DismissAllConfigProposals();
                    reply = count > 0
                        ? (isEs ? $"Descartadas {count} propuestas."
                           : isFr ? $"{count} propositions annulées."
                           : isDe ? $"{count} Vorschläge verworfen."
                           : isRu ? $"Отменено предложений: {count}."
                           : isPt ? $"{count} propostas descartadas."
                           : $"Dismissed {count} proposals.")
                        : (isEs ? "No quedaban propuestas pendientes." : "No pending proposals left.");
                    break;
                }
            case AiCopilotService.ProposalVoiceAction.ConfirmOne:
                {
                    var (ok, _) = ApplyConfigProposal(pending[0].Id);
                    reply = ok
                        ? (isEs ? "Cambio aplicado."
                           : isFr ? "Modification appliquée."
                           : isDe ? "Änderung angewendet."
                           : isRu ? "Изменение применено."
                           : isPt ? "Alteração aplicada."
                           : "Change applied.")
                        : (isEs ? "No se pudo aplicar la propuesta." : "Could not apply proposal.");
                    break;
                }
            default:
                {
                    DismissConfigProposal(pending[0].Id);
                    reply = isEs ? "Propuesta descartada."
                          : isFr ? "Proposition annulée."
                          : isDe ? "Vorschlag verworfen."
                          : isRu ? "Предложение отменено."
                          : isPt ? "Proposta descartada."
                          : "Proposal dismissed.";
                    break;
                }
        }

        _onProposalSpokenReply?.Invoke(reply);
        if (speakOverride && cfg.AiSpeakReplies)
            _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(reply, cfg.InterfaceLanguage ?? "en-GB"));
        return (true, reply);
    }

    internal void ProcessGeminiProposalActionTags(ref string text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.Contains("PROPOSAL_", StringComparison.OrdinalIgnoreCase))
            return;

        var matches = AiTextUtilities.ProposalActionTagRegex().Matches(text);
        if (matches.Count == 0)
            return;

        var actions = matches
            .Select(static m => (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim().ToUpperInvariant())
            .Where(static a => !string.IsNullOrEmpty(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        text = AiTextUtilities.ProposalActionTagRegex().Replace(text, "").Trim();

        var pending = GetPendingConfigProposals();
        if (pending.Count == 0)
            return;

        foreach (string act in actions)
        {
            switch (act)
            {
                case "PROPOSAL_CONFIRM_ALL":
                    ApplyAllConfigProposals();
                    break;
                case "PROPOSAL_CONFIRM":
                    var remConfirm = GetPendingConfigProposals();
                    if (remConfirm.Count > 0) ApplyConfigProposal(remConfirm[0].Id);
                    break;
                case "PROPOSAL_DISMISS_ALL":
                    DismissAllConfigProposals();
                    break;
                case "PROPOSAL_DISMISS":
                    var remDismiss = GetPendingConfigProposals();
                    if (remDismiss.Count > 0) DismissConfigProposal(remDismiss[0].Id);
                    break;
            }
        }
    }

    internal static bool TryParseFlexibleInt(string raw, out int result)
    {
        result = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var match = AiTextUtilities.FlexibleNumberRegex().Match(raw.Replace(',', '.'));
        if (match.Success && double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
        {
            result = (int)Math.Round(d);
            return true;
        }

        string lower = raw.Trim().ToLowerInvariant();
        int? wordVal = lower switch
        {
            "menos cinco" or "minus five" or "moins cinq" or "minus fünf" or "minus funf" or "минус пять" => -5,
            "menos cuatro" or "minus four" or "moins quatre" or "minus vier" or "menos quatro" or "минус четыре" => -4,
            "menos tres" or "minus three" or "moins trois" or "minus drei" or "menos três" or "минус три" => -3,
            "menos dos" or "minus two" or "moins deux" or "minus zwei" or "menos dois" or "минус два" => -2,
            "menos uno" or "minus one" or "moins un" or "minus eins" or "menos um" or "минус один" => -1,
            "cero" or "zero" or "zéro" or "null" or "ноль" or "mínimo" or "minimo" or "min" or "normal" => 0,
            "uno" or "one" or "un" or "eins" or "um" or "один" => 1,
            "dos" or "two" or "deux" or "zwei" or "dois" or "два" => 2,
            "tres" or "three" or "trois" or "drei" or "três" or "три" => 3,
            "cuatro" or "four" or "quatre" or "vier" or "quatro" or "четыре" => 4,
            "cinco" or "five" or "cinq" or "fünf" or "funf" or "пять" => 5,
            "diez" or "ten" or "dix" or "zehn" or "dez" or "десять" => 10,
            "quince" or "fifteen" or "quinze" or "fünfzehn" or "funfzehn" or "пятнадцать" => 15,
            "veinte" or "twenty" or "vingt" or "zwanzig" or "vinte" or "двадцать" => 20,
            "veinticinco" or "twenty-five" or "twenty five" or "vingt-cinq" or "fünfundzwanzig" or "vinte e cinco" or "двадцать пять" => 25,
            "treinta" or "thirty" or "trente" or "dreißig" or "dreissig" or "trinta" or "тридцать" => 30,
            "cuarenta" or "forty" or "quarante" or "vierzig" or "quarenta" or "сорок" => 40,
            "cincuenta" or "fifty" or "cinquante" or "fünfzig" or "funfzig" or "cinquenta" or "пятьдесят" or "mitad" or "half" or "moitié" or "hälfte" or "metade" or "половина" => 50,
            "sesenta" or "sixty" or "soixante" or "sechzig" or "sessenta" or "шестьдесят" => 60,
            "setenta" or "seventy" or "soixante-dix" or "siebzig" or "setenta e zero" or "семьдесят" => 70,
            "setenta y cinco" or "seventy-five" or "seventy five" or "soixante-quinze" or "fünfundsiebzig" or "setenta e cinco" or "семьдесят пять" => 75,
            "ochenta" or "eighty" or "quatre-vingts" or "achtzig" or "oitenta" or "восемьдесят" => 80,
            "noventa" or "ninety" or "quatre-vingt-dix" or "neunzig" or "девяносто" => 90,
            "cien" or "ciento" or "hundred" or "one hundred" or "cent" or "hundert" or "cem" or "сто" or "máximo" or "maximo" or "max" => 100,
            _ => null
        };
        if (wordVal.HasValue)
        {
            result = wordVal.Value;
            return true;
        }
        return false;
    }

    internal static bool TryParseFlexibleDouble(string raw, out double result)
    {
        result = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var match = AiTextUtilities.FlexibleNumberRegex().Match(raw.Replace(',', '.'));
        return match.Success && double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out result);
    }

    internal static bool TryParseFlexibleBool(string raw, out bool result, bool allowMuteWords = false)
    {
        result = false;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim().ToLowerInvariant();
        if (s is "true" or "on" or "1" or "yes" or "sí" or "si" or "oui" or "ja" or "ein" or "sim" or "да" or "вкл"
            or "activar" or "activer" or "aktivieren" or "ativar" or "включить" or "enabled" ||
            (allowMuteWords && s is "mute" or "silenciar" or "muet" or "stumm" or "mudo" or "тихо"))
        {
            result = true;
            return true;
        }
        if (s is "false" or "off" or "0" or "no" or "non" or "nein" or "aus" or "não" or "nao" or "нет" or "выкл"
            or "desactivar" or "désactiver" or "desactiver" or "deaktivieren" or "desativar" or "выключить" or "disabled" ||
            (allowMuteWords && s is "unmute"))
        {
            result = false;
            return true;
        }
        return false;
    }

    internal static string FormatLocalizedProposalQuestion(string? lang, string kind, string arg)
    {
        string code = (lang ?? "en-GB").ToLowerInvariant();
        bool isEs = code.StartsWith("es");
        bool isFr = code.StartsWith("fr");
        bool isDe = code.StartsWith("de");
        bool isRu = code.StartsWith("ru");
        bool isPt = code.StartsWith("pt");

        return kind switch
        {
            "speech_rate" => isEs ? $"¿Cambiar la velocidad de voz a {arg}?"
                           : isFr ? $"Régler la vitesse de la voix sur {arg} ?"
                           : isDe ? $"Sprechgeschwindigkeit auf {arg} ändern?"
                           : isRu ? $"Изменить скорость речи на {arg}?"
                           : isPt ? $"Alterar a velocidade da voz para {arg}?"
                           : $"Set speech rate to {arg}?",
            "radio_volume" => isEs ? $"¿Ajustar el volumen de la radio al {arg}?"
                            : isFr ? $"Régler le volume de la radio sur {arg} ?"
                            : isDe ? $"Radiolautstärke auf {arg} einstellen?"
                            : isRu ? $"Установить громкость радио на {arg}?"
                            : isPt ? $"Definir volume do rádio para {arg}?"
                            : $"Set radio volume to {arg}?",
            "bgs_add" => isEs ? $"¿Añadir \"{arg}\" al seguimiento BGS?"
                       : isFr ? $"Ajouter « {arg} » au suivi BGS ?"
                       : isDe ? $"„{arg}“ zur BGS-Überwachung hinzufügen?"
                       : isRu ? $"Добавить «{arg}» в отслеживание BGS?"
                       : isPt ? $"Adicionar \"{arg}\" ao monitoramento BGS?"
                       : $"Add \"{arg}\" to BGS watchlist?",
            "bgs_remove" => isEs ? $"¿Quitar \"{arg}\" del seguimiento BGS?"
                          : isFr ? $"Retirer « {arg} » du suivi BGS ?"
                          : isDe ? $"„{arg}“ aus der BGS-Überwachung entfernen?"
                          : isRu ? $"Удалить «{arg}» из отслеживания BGS?"
                          : isPt ? $"Remover \"{arg}\" do monitoramento BGS?"
                          : $"Remove \"{arg}\" from BGS watchlist?",
            "toggle_on" => isEs ? $"¿Activar {arg}?"
                         : isFr ? $"Activer {arg} ?"
                         : isDe ? $"{arg} aktivieren?"
                         : isRu ? $"Включить {arg}?"
                         : isPt ? $"Ativar {arg}?"
                         : $"Enable {arg}?",
            "toggle_off" => isEs ? $"¿Desactivar {arg}?"
                          : isFr ? $"Désactiver {arg} ?"
                          : isDe ? $"{arg} deaktivieren?"
                          : isRu ? $"Отключить {arg}?"
                          : isPt ? $"Desativar {arg}?"
                          : $"Disable {arg}?",
            _ => arg
        };
    }

    private static bool TryNormalizeProposalValue(string key, string rawValue, string questionSummary, out string normalizedValue)
    {
        normalizedValue = "";
        string val = (rawValue ?? "").Trim();
        string q = (questionSummary ?? "").Trim();

        switch (key.Trim().ToLowerInvariant())
        {
            case "audiomastervolumepercent":
            case "audiovoicevolumepercent":
            case "alertsoundvolumepercent":
            case "radiovolumepercent":
            case "speechrate":
            case "aiwakewordfollowupseconds":
            case "fuellowthresholdpercent":
            case "fuelcriticalthresholdpercent":
            case "hullcriticalthresholdpercent":
                if (TryParseFlexibleInt(val, out int n) || TryParseFlexibleInt(q, out n))
                {
                    normalizedValue = n.ToString(CultureInfo.InvariantCulture);
                    return true;
                }
                return false;

            case "highgravitythresholdg":
                if (TryParseFlexibleDouble(val, out double d) || TryParseFlexibleDouble(q, out d))
                {
                    normalizedValue = Math.Round(d, 1).ToString(CultureInfo.InvariantCulture);
                    return true;
                }
                return false;

            case "enableelitebgswatchlist":
            case "enableedsmsync":
            case "enableinarasync":
            case "enableeddnupload":
            case "enablefrontiercapi":
            case "enablespanshsystemdata":
            case "enableardentmarketapi":
            case "enablegalpedia":
            case "enableedastrodssa":
            case "enablecanonnupload":
            case "enablediscord":
            case "airequirewakeword":
            case "aiwakewordfollowupenabled":
            case "aipttautostoponsilence":
            case "aiautodisablewhennomic":
            case "aispeakreplies":
            case "audiomastermuted":
            case "audiovoicemuted":
            case "audioalertsmuted":
            case "audioradiomuted":
            case "audiorogerbeepenabled":
                bool allowMute = key.Trim().EndsWith("muted", StringComparison.OrdinalIgnoreCase);
                if (TryParseFlexibleBool(val, out bool b, allowMute))
                {
                    normalizedValue = b ? "true" : "false";
                    return true;
                }
                return false;

            case "whispermodelid":
                if (val.Equals("tiny", StringComparison.OrdinalIgnoreCase) || val.Equals("base", StringComparison.OrdinalIgnoreCase))
                {
                    normalizedValue = val.ToLowerInvariant();
                    return true;
                }
                return false;

            case "audiovoicedspmode":
                string dsp = val.ToLowerInvariant();
                if (dsp is "natural" or "covas" or "eva")
                {
                    normalizedValue = dsp;
                    return true;
                }
                return false;

            case "addbgsfaction":
            case "removebgsfaction":
            case "aiwakeword":
                val = val.Trim('"', '\'', '«', '»', ' ');
                if (string.IsNullOrWhiteSpace(val) || val.Contains('<') || val.Contains('>') || val == "?" ||
                    val.Equals("null", StringComparison.OrdinalIgnoreCase) || val.Equals("none", StringComparison.OrdinalIgnoreCase) ||
                    val.Equals("ninguno", StringComparison.OrdinalIgnoreCase) || val.Equals("valor", StringComparison.OrdinalIgnoreCase))
                    return false;
                if (key.Trim().Equals("aiwakeword", StringComparison.OrdinalIgnoreCase) && val.Length is < 2 or > 24)
                    return false;
                normalizedValue = val;
                return true;

            default:
                return false;
        }
    }

    internal void EnqueueConfigProposal(string key, string value, string questionSummary)
    {
        if (!AllowedConfigProposalKeys.Contains(key) || string.IsNullOrWhiteSpace(questionSummary))
            return;
        if (!TryNormalizeProposalValue(key, value, questionSummary, out string normalizedValue))
            return;

        var proposal = new AiConfigProposal(Guid.NewGuid().ToString("N")[..10], key.Trim(), normalizedValue, questionSummary.Trim());
        bool isMultiFactionProposal =
            proposal.Key.Equals("AddBgsFaction", StringComparison.OrdinalIgnoreCase) ||
            proposal.Key.Equals("RemoveBgsFaction", StringComparison.OrdinalIgnoreCase);

        lock (_proposalLock)
        {
            PruneExpiredConfigProposalsUnsafe();
            if (_pendingConfigProposals.Count > 30)
                _pendingConfigProposals.Clear();
            // Deduplicate multi-faction proposals by (Key, Value), single-value settings by Key
            _pendingConfigProposals.RemoveAll(e =>
                e.Proposal.Key.Equals(proposal.Key, StringComparison.OrdinalIgnoreCase) &&
                (!isMultiFactionProposal || e.Proposal.Value.Equals(proposal.Value, StringComparison.OrdinalIgnoreCase)));
            _pendingConfigProposals.Add((proposal, Environment.TickCount64));
        }
        ConfigProposalSuggested?.Invoke(proposal);
    }

    internal void ExtractConfigProposals(ref string text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.Contains("PROPOSE_CONFIG", StringComparison.OrdinalIgnoreCase))
            return;

        var matches = AiTextUtilities.ProposeConfigCaptureRegex().Matches(text);
        text = AiTextUtilities.ProposeConfigTagRegex().Replace(text, "").Trim();

        foreach (Match m in matches)
        {
            string key = m.Groups[1].Value.Trim();
            string val = m.Groups[2].Value.Trim();
            string question = m.Groups[3].Value.Trim();
            EnqueueConfigProposal(key, val, question);
        }
    }

    public (bool Success, string Message) ApplyConfigProposal(string proposalId)
    {
        if (string.IsNullOrWhiteSpace(proposalId))
            return (false, "Invalid proposal id.");

        AiConfigProposal? proposal;
        lock (_proposalLock)
        {
            PruneExpiredConfigProposalsUnsafe();
            int idx = _pendingConfigProposals.FindIndex(e => e.Proposal.Id.Equals(proposalId, StringComparison.Ordinal));
            if (idx < 0)
                return (false, "Proposal expired or already applied.");
            proposal = _pendingConfigProposals[idx].Proposal;
            _pendingConfigProposals.RemoveAt(idx);
        }

        (bool Success, string Message) FailProposal(string msg)
        {
            ConfigProposalApplied?.Invoke();
            return (false, msg);
        }

        var cfg = _configService.Current;
        string key = proposal.Key.Trim();
        string val = proposal.Value.Trim();
        bool allowMuteWords = key.EndsWith("muted", StringComparison.OrdinalIgnoreCase);
        bool ParseBool(string s) => TryParseFlexibleBool(s, out bool b, allowMuteWords) && b;

        switch (key.ToLowerInvariant())
        {
            case "enableelitebgswatchlist":
                cfg.EnableEliteBgsWatchlist = ParseBool(val);
                if (cfg.EnableEliteBgsWatchlist && _eliteBgsWatchlist is not null)
                    _ = _eliteBgsWatchlist.RefreshAsync();
                else if (!cfg.EnableEliteBgsWatchlist)
                    _fileWatcher.ApplyCapiEnrichment(static s => s.WatchedBgsFactions = new List<EliteBgsFactionWatchItem>());
                break;
            case "addbgsfaction":
                if (string.IsNullOrWhiteSpace(val)) return FailProposal("Empty faction name.");
                lock (ConfigService.StateSyncRoot)
                {
                    var list = (cfg.EliteBgsWatchedFactions ?? "")
                        .Split([',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .ToList();
                    if (!list.Contains(val, StringComparer.OrdinalIgnoreCase))
                        list.Add(val);
                    cfg.EliteBgsWatchedFactions = string.Join(", ", list);
                    cfg.EnableEliteBgsWatchlist = true;
                }
                if (_eliteBgsWatchlist is not null) _ = _eliteBgsWatchlist.RefreshAsync();
                break;
            case "removebgsfaction":
                if (string.IsNullOrWhiteSpace(val)) return FailProposal("Empty faction name.");
                {
                    static bool MatchesFaction(string existing, string target)
                    {
                        string t = target.Trim();
                        string e = existing.Trim();
                        if (e.Equals(t, StringComparison.OrdinalIgnoreCase))
                            return true;

                        string normA = AiTextUtilities.NormalizeVoiceMatchText(e, null);
                        string normB = AiTextUtilities.NormalizeVoiceMatchText(t, null);
                        var wordsBAll = normB.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        bool targetOnlyGeneric = wordsBAll.Length > 0 && wordsBAll.All(GenericBgsFactionWords.Contains);

                        if (!targetOnlyGeneric && t.Length >= 3 && e.Length >= 3 &&
                            (e.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                             t.Contains(e, StringComparison.OrdinalIgnoreCase)))
                        {
                            return true;
                        }
                        if (normA.Length >= 4 && normB.Length >= 4 && AiTextUtilities.ComputeLevenshteinDistance(normA, normB) <= 2)
                            return true;
                        // Match shared distinctive non-generic surname/word (>= 5 chars, e.g. "Jeremy Archer" vs "Jerome Archer")
                        var wordsA = normA.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                            .Where(static w => w.Length >= 5 && !GenericBgsFactionWords.Contains(w));
                        var wordsB = normB.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                            .Where(static w => w.Length >= 5 && !GenericBgsFactionWords.Contains(w))
                            .ToHashSet(StringComparer.Ordinal);
                        return wordsA.Any(wordsB.Contains);
                    }
                    int removedCount;
                    lock (ConfigService.StateSyncRoot)
                    {
                        var list = (cfg.EliteBgsWatchedFactions ?? "")
                            .Split([',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .ToList();
                        removedCount = list.RemoveAll(f => MatchesFaction(f, val));
                        if (removedCount > 0)
                            cfg.EliteBgsWatchedFactions = string.Join(", ", list);
                    }
                    if (removedCount == 0)
                        return FailProposal($"Faction '{val}' not found in BGS watchlist.");
                    if (_eliteBgsWatchlist is not null) _ = _eliteBgsWatchlist.RefreshAsync();
                }
                break;
            case "enableedsmsync": cfg.EnableEdsmSync = ParseBool(val); break;
            case "enableinarasync": cfg.EnableInaraSync = ParseBool(val); break;
            case "enableeddnupload": cfg.EnableEddnUpload = ParseBool(val); break;
            case "enablefrontiercapi": cfg.EnableFrontierCapi = ParseBool(val); break;
            case "enablespanshsystemdata": cfg.EnableSpanshSystemData = ParseBool(val); break;
            case "enableardentmarketapi": cfg.EnableArdentMarketApi = ParseBool(val); break;
            case "enablegalpedia": cfg.EnableGalpedia = ParseBool(val); break;
            case "enableedastrodssa": cfg.EnableEdastroDssa = ParseBool(val); break;
            case "enablecanonnupload": cfg.EnableCanonnUpload = ParseBool(val); break;
            case "enablediscord":
                cfg.EnableDiscord = ParseBool(val);
                if (cfg.EnableDiscord) _ = _discord?.RefreshPresenceAsync();
                else _discord?.DisconnectIpc();
                break;
            case "airequirewakeword": cfg.AiRequireWakeWord = ParseBool(val); break;
            case "aiwakeword":
                if (val.Length is < 2 or > 24) return FailProposal("Wake word must be 2-24 chars.");
                cfg.AiWakeWord = val;
                break;
            case "aiwakewordfollowupenabled":
                cfg.AiWakeWordFollowUpEnabled = ParseBool(val);
                if (!cfg.AiWakeWordFollowUpEnabled) _clearWakeWordFollowUpWindow();
                break;
            case "aiwakewordfollowupseconds":
                if (!TryParseFlexibleInt(val, out int fSecs)) return FailProposal("Invalid seconds.");
                cfg.AiWakeWordFollowUpSeconds = Math.Clamp(fSecs, 5, 60);
                break;
            case "aipttautostoponsilence": cfg.AiPttAutoStopOnSilence = ParseBool(val); break;
            case "aiautodisablewhennomic": cfg.AiAutoDisableWhenNoMic = ParseBool(val); break;
            case "aispeakreplies":
                cfg.AiSpeakReplies = ParseBool(val);
                if (!cfg.AiSpeakReplies) _speechService.StopSpeaking();
                break;
            case "whispermodelid":
                if (!val.Equals("tiny", StringComparison.OrdinalIgnoreCase) && !val.Equals("base", StringComparison.OrdinalIgnoreCase))
                    return FailProposal("Unsupported Whisper model.");
                cfg.WhisperModelId = val.ToLowerInvariant();
                break;
            case "audiomastervolumepercent":
                if (!TryParseFlexibleInt(val, out int mVol)) return FailProposal("Invalid master volume.");
                cfg.AudioMasterVolumePercent = Math.Clamp(mVol, 0, 100);
                if (cfg.AudioMasterVolumePercent > 0) cfg.AudioMasterMuted = false;
                _getCockpitRadio()?.RefreshMixerGain();
                break;
            case "audiomastermuted":
                cfg.AudioMasterMuted = ParseBool(val);
                if (cfg.AudioMasterMuted) _speechService.StopSpeaking();
                _getCockpitRadio()?.RefreshMixerGain();
                break;
            case "audiovoicevolumepercent":
                if (!TryParseFlexibleInt(val, out int vol)) return FailProposal("Invalid volume.");
                cfg.AudioVoiceVolumePercent = Math.Clamp(vol, 0, 100);
                if (cfg.AudioVoiceVolumePercent > 0) cfg.AudioVoiceMuted = false;
                break;
            case "audiovoicemuted":
                cfg.AudioVoiceMuted = ParseBool(val);
                if (cfg.AudioVoiceMuted) _speechService.StopSpeaking();
                break;
            case "alertsoundvolumepercent":
                if (!TryParseFlexibleInt(val, out int aVol)) return FailProposal("Invalid alerts volume.");
                cfg.AlertSoundVolumePercent = Math.Clamp(aVol, 0, 100);
                if (cfg.AlertSoundVolumePercent > 0) cfg.AudioAlertsMuted = false;
                break;
            case "audioalertsmuted": cfg.AudioAlertsMuted = ParseBool(val); break;
            case "radiovolumepercent":
                if (!TryParseFlexibleInt(val, out int rVol)) return FailProposal("Invalid radio volume.");
                cfg.RadioVolumePercent = Math.Clamp(rVol, 0, 100);
                if (cfg.RadioVolumePercent > 0) cfg.AudioRadioMuted = false;
                var radioForVol = _getCockpitRadio();
                radioForVol?.SetVolumePercent(cfg.RadioVolumePercent);
                radioForVol?.RefreshMixerGain();
                break;
            case "audioradiomuted":
                cfg.AudioRadioMuted = ParseBool(val);
                _getCockpitRadio()?.RefreshMixerGain();
                break;
            case "speechrate":
                if (!TryParseFlexibleInt(val, out int sr)) return FailProposal("Invalid speech rate.");
                cfg.SpeechRate = Math.Clamp(sr, -5, 5);
                break;
            case "audiovoicedspmode":
                string dsp = val.ToLowerInvariant();
                if (dsp is not ("natural" or "covas" or "eva")) return FailProposal("Invalid DSP mode.");
                cfg.AudioVoiceDspMode = dsp;
                break;
            case "audiorogerbeepenabled": cfg.AudioRogerBeepEnabled = ParseBool(val); break;
            case "fuellowthresholdpercent":
                if (!TryParseFlexibleInt(val, out int fl)) return FailProposal("Invalid fuel threshold.");
                cfg.FuelLowThresholdPercent = Math.Clamp(fl, 10, 60);
                if (cfg.FuelCriticalThresholdPercent >= cfg.FuelLowThresholdPercent)
                    cfg.FuelCriticalThresholdPercent = Math.Max(5, cfg.FuelLowThresholdPercent - 5);
                break;
            case "fuelcriticalthresholdpercent":
                if (!TryParseFlexibleInt(val, out int fc)) return FailProposal("Invalid critical fuel threshold.");
                cfg.FuelCriticalThresholdPercent = Math.Clamp(fc, 5, Math.Min(30, Math.Max(5, cfg.FuelLowThresholdPercent - 1)));
                break;
            case "hullcriticalthresholdpercent":
                if (!TryParseFlexibleInt(val, out int hc)) return FailProposal("Invalid hull threshold.");
                cfg.HullCriticalThresholdPercent = Math.Clamp(hc, 15, 80);
                break;
            case "highgravitythresholdg":
                if (!TryParseFlexibleDouble(val, out double hg)) return FailProposal("Invalid gravity threshold.");
                cfg.HighGravityThresholdG = Math.Round(Math.Clamp(hg, 0.5, 5.0), 1);
                break;
            default:
                return FailProposal($"Setting '{key}' is not modifiable by COVAS.");
        }

        _configService.Save();
        ConfigProposalApplied?.Invoke();
        return (true, proposal.QuestionSummary);
    }

    /// <summary>
    /// Builds a sanitized, secret-free audit of the current HUDnopy configuration so COVAS can diagnose, evaluate, and propose safe changes.
    /// </summary>
    internal string QueryAppConfigAudit()
    {
        var cfg = _configService.Current;
        string rawWatched;
        lock (ConfigService.StateSyncRoot)
            rawWatched = cfg.EliteBgsWatchedFactions ?? "";
        string watched = string.IsNullOrWhiteSpace(rawWatched) ? "(ninguna)" : rawWatched.Trim();
        return
            $"Configuración actual de HUDnopy (sin claves secretas): " +
            $"Idioma={cfg.InterfaceLanguage}, Escala={cfg.DesktopFontScalePercent}%, " +
            $"IA={cfg.AiActiveProvider} (APIKey={(string.IsNullOrWhiteSpace(cfg.AiGeminiApiKey) && string.IsNullOrWhiteSpace(cfg.AiOpenAiApiKey) ? "no" : "sí")}), " +
            $"STT={cfg.AiSttEngine} (WhisperModel={cfg.WhisperModelId}), " +
            $"PalabraClave={(cfg.AiRequireWakeWord ? $"ON:'{cfg.AiWakeWord}'" : "OFF")}, " +
            $"VentanaSeguimiento={(cfg.AiWakeWordFollowUpEnabled ? $"ON:{cfg.AiWakeWordFollowUpSeconds}s" : "OFF")}, " +
            $"PTTAutoStop={(cfg.AiPttAutoStopOnSilence ? "ON" : "OFF")}, " +
            $"AutoDesactivarSinMicro={(cfg.AiAutoDisableWhenNoMic ? "ON" : "OFF")}, " +
            $"Audio=[Maestro={cfg.AudioMasterVolumePercent}%{(cfg.AudioMasterMuted ? "(MUTE)" : "")}, VozCOVAS={cfg.AudioVoiceVolumePercent}%{(cfg.AudioVoiceMuted ? "(MUTE)" : "")}, Alertas={cfg.AlertSoundVolumePercent}%{(cfg.AudioAlertsMuted ? "(MUTE)" : "")}, Radio={cfg.RadioVolumePercent}%{(cfg.AudioRadioMuted ? "(MUTE)" : "")}], " +
            $"Voz={cfg.SpeechEngine} (Hablar={(cfg.AiSpeakReplies ? "ON" : "OFF")}, Velocidad={cfg.SpeechRate}, DSP={cfg.AudioVoiceDspMode}, RogerBeep={(cfg.AudioRogerBeepEnabled ? "ON" : "OFF")}), " +
            $"UmbralesAlertas=[CombustibleBajo={cfg.FuelLowThresholdPercent}%, CombustibleCritico={cfg.FuelCriticalThresholdPercent}%, CascoCritico={cfg.HullCriticalThresholdPercent}%, GravedadAlta={cfg.HighGravityThresholdG:0.#}G], " +
            $"Integraciones=[EDSM={cfg.EnableEdsmSync}, Spansh={cfg.EnableSpanshSystemData}, EliteBGS={cfg.EnableEliteBgsWatchlist} (FaccionesConfiguradas: {watched}), Ardent={cfg.EnableArdentMarketApi}, Galpedia={cfg.EnableGalpedia}, DSSA={cfg.EnableEdastroDssa}, Inara={cfg.EnableInaraSync}, EDDN={cfg.EnableEddnUpload}, cAPI={cfg.EnableFrontierCapi}, Discord={cfg.EnableDiscord}].";
    }
}
