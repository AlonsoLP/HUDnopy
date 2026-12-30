// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/AiCopilot/AiConfigProposalManager.cs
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
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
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
    private readonly Func<WingSyncService?>? _getWingSync;
    private readonly Action _clearWakeWordFollowUpWindow;
    private readonly Action<string>? _onProposalSpokenReply;

    private readonly Lock _proposalLock = new();
    private readonly List<(AiConfigProposal Proposal, long CreatedTickMs)> _pendingConfigProposals = new();

    public event Action<AiConfigProposal>? ConfigProposalSuggested;
    public event Action? ConfigProposalApplied;

    private static readonly FrozenSet<string> AllowedConfigProposalKeys = new[]
    {
        "EnableEliteBgsWatchlist", "AddBgsFaction", "RemoveBgsFaction",
        "EnableEdsmSync", "EnableInaraSync", "EnableEddnUpload", "EnableFrontierCapi",
        "EnableSpanshSystemData", "EnableArdentMarketApi",
        "EnableGalpedia", "EnableEdastroDssa", "EnableCanonnUpload", "EnableDiscord",
        "EnableRavenColonial", "EnableMobilePush", "EnableWingSync", "EnableObsOverlay",
        "EnableMcpServer", "EnableHardwareApi", "EnableHardwareActions", "EnablePrometheusMetrics",
        "RadioAutoContextEnabled", "RadioDspMode", "WhisperUseGpuVulkan", "NightModeSetting",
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
        Action<string>? onProposalSpokenReply = null,
        Func<WingSyncService?>? getWingSync = null)
    {
        _configService = configService;
        _fileWatcher = fileWatcher;
        _speechService = speechService;
        _eliteBgsWatchlist = eliteBgsWatchlist;
        _discord = discord;
        _getCockpitRadio = getCockpitRadio;
        _getWingSync = getWingSync;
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
            InvokeConfigProposalAppliedSafe();
        return removed;
    }

    public (int AppliedCount, string Message) ApplyAllConfigProposals()
    {
        List<AiConfigProposal> batch;
        lock (_proposalLock)
        {
            PruneExpiredConfigProposalsUnsafe();
            if (_pendingConfigProposals.Count == 0)
                return (0, "No pending proposals.");
            batch = _pendingConfigProposals.Select(static e => e.Proposal).ToList();
            _pendingConfigProposals.Clear();
        }

        return ApplyProposalBatch(batch);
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
            InvokeConfigProposalAppliedSafe();
        return removed;
    }

    internal static AiCopilotService.ProposalVoiceAction ClassifyPendingProposalVoiceCommand(string rawPrompt, string? wakeWord, bool allowShortYesNo, string? preNormalizedInput = null)
    {
        if (string.IsNullOrWhiteSpace(rawPrompt))
            return AiCopilotService.ProposalVoiceAction.None;

        string normalized = !string.IsNullOrEmpty(preNormalizedInput)
            ? preNormalizedInput
            : AiTextUtilities.NormalizeVoiceMatchText(rawPrompt, wakeWord);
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

    internal (bool Handled, string Reply) TryHandlePendingProposalVoiceCommand(AppConfig cfg, string rawPrompt, bool allowShortYesNo = true, bool speakOverride = true, string? preNormalizedInput = null)
    {
        var pending = GetPendingConfigProposals();
        if (pending.Count == 0)
            return (false, "");

        var action = ClassifyPendingProposalVoiceCommand(rawPrompt, cfg.AiWakeWord, allowShortYesNo, preNormalizedInput);
        if (action == AiCopilotService.ProposalVoiceAction.None)
            return (false, "");

        string langCode = ResolveShortLang(cfg.InterfaceLanguage);
        bool isEs = langCode == "es";
        bool isFr = langCode == "fr";
        bool isDe = langCode == "de";
        bool isRu = langCode == "ru";
        bool isPt = langCode == "pt";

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
                    bool dismissed = DismissConfigProposal(pending[0].Id);
                    reply = dismissed
                        ? (isEs ? "Propuesta descartada."
                           : isFr ? "Proposition annulée."
                           : isDe ? "Vorschlag verworfen."
                           : isRu ? "Предложение отменено."
                           : isPt ? "Proposta descartada."
                           : "Proposal dismissed.")
                        : (isEs ? "No quedaban propuestas pendientes." : "No pending proposals left.");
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
            .Select(static m => m.Groups[1].Value.Trim().ToUpperInvariant())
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

        string trimmed = raw.Trim();
        string lower = trimmed.ToLowerInvariant();
        if (lower is "null" or "none" or "n/a" or "na" or "nan" or "infinity" or "+infinity" or "-infinity" or "ninguno" or "valor")
            return false;

        var match = AiTextUtilities.FlexibleNumberRegex().Match(trimmed.Replace(',', '.'));
        if (match.Success &&
            double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) &&
            double.IsFinite(d) &&
            d >= int.MinValue &&
            d <= int.MaxValue)
        {
            if (d > 0 && HasNegativeWordPrefix(lower, match.Index))
                d = -d;
            result = (int)Math.Round(d);
            return true;
        }

        int? wordVal = lower switch
        {
            "menos cinco" or "minus five" or "moins cinq" or "minus fünf" or "minus funf" or "минус пять" => -5,
            "menos cuatro" or "minus four" or "moins quatre" or "minus vier" or "menos quatro" or "минус четыре" => -4,
            "menos tres" or "minus three" or "moins trois" or "minus drei" or "menos três" or "минус три" => -3,
            "menos dos" or "minus two" or "moins deux" or "minus zwei" or "menos dois" or "минус два" => -2,
            "menos uno" or "minus one" or "moins un" or "minus eins" or "menos um" or "минус один" => -1,
            "cero" or "zero" or "zéro" or "ноль" or "mínimo" or "minimo" or "min" or "normal" => 0,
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
            "setenta" or "seventy" or "soixante-dix" or "siebzig" or "семьдесят" => 70,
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

        string trimmed = raw.Trim();
        string lower = trimmed.ToLowerInvariant();
        if (lower is "null" or "none" or "n/a" or "na" or "nan" or "infinity" or "+infinity" or "-infinity" or "ninguno" or "valor")
            return false;

        var match = AiTextUtilities.FlexibleNumberRegex().Match(trimmed.Replace(',', '.'));
        if (match.Success &&
            double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed))
        {
            if (parsed > 0 && HasNegativeWordPrefix(lower, match.Index))
                parsed = -parsed;
            result = parsed;
            return true;
        }
        return false;
    }

    private static bool HasNegativeWordPrefix(string lower, int matchIndex)
    {
        if (matchIndex <= 0 || matchIndex > lower.Length)
            return false;
        string prefix = lower[..matchIndex];
        return prefix.Contains("menos", StringComparison.Ordinal) ||
               prefix.Contains("minus", StringComparison.Ordinal) ||
               prefix.Contains("moins", StringComparison.Ordinal) ||
               prefix.Contains("минус", StringComparison.Ordinal);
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

    internal static string ResolveShortLang(string? language)
    {
        if (string.IsNullOrWhiteSpace(language) || language.Length < 2)
            return "en";
        return language[..2].ToLowerInvariant() switch
        {
            "es" => "es",
            "fr" => "fr",
            "de" => "de",
            "ru" => "ru",
            "pt" => "pt",
            _ => "en"
        };
    }

    internal static string FormatLocalizedProposalQuestion(string? lang, string kind, string arg)
    {
        string langCode = ResolveShortLang(lang);
        bool isEs = langCode == "es";
        bool isFr = langCode == "fr";
        bool isDe = langCode == "de";
        bool isRu = langCode == "ru";
        bool isPt = langCode == "pt";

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
            "radio_dsp" => isEs ? $"¿Cambiar el DSP de radio a {arg}?"
                         : isFr ? $"Régler le DSP radio sur {arg} ?"
                         : isDe ? $"Radio-DSP auf {arg} ändern?"
                         : isRu ? $"Переключить DSP радио на {arg}?"
                         : isPt ? $"Alterar DSP do rádio para {arg}?"
                         : $"Set radio DSP mode to {arg}?",
            "night_mode" => isEs ? $"¿Cambiar modo nocturno Red Shift a {arg}?"
                          : isFr ? $"Régler le mode nuit Red Shift sur {arg} ?"
                          : isDe ? $"Nachtmodus Red Shift auf {arg} setzen?"
                          : isRu ? $"Переключить ночной режим Red Shift на {arg}?"
                          : isPt ? $"Alterar modo noturno Red Shift para {arg}?"
                          : $"Set Red Shift night mode to {arg}?",
            _ => arg
        };
    }

    private static bool TryNormalizeProposalValue(string key, string rawValue, out string normalizedValue)
    {
        normalizedValue = "";
        string val = (rawValue ?? "").Trim();

        string lowerKey = key.Trim().ToLowerInvariant();
        switch (lowerKey)
        {
            case "audiomastervolumepercent":
            case "audiovoicevolumepercent":
            case "alertsoundvolumepercent":
            case "radiovolumepercent":
                if (TryParseFlexibleInt(val, out int volPct))
                {
                    normalizedValue = Math.Clamp(volPct, 0, 100).ToString(CultureInfo.InvariantCulture);
                    return true;
                }
                return false;

            case "speechrate":
                if (TryParseFlexibleInt(val, out int sr))
                {
                    normalizedValue = Math.Clamp(sr, -5, 5).ToString(CultureInfo.InvariantCulture);
                    return true;
                }
                return false;

            case "aiwakewordfollowupseconds":
                if (TryParseFlexibleInt(val, out int fSecs))
                {
                    normalizedValue = Math.Clamp(fSecs, 5, 60).ToString(CultureInfo.InvariantCulture);
                    return true;
                }
                return false;

            case "fuellowthresholdpercent":
                if (TryParseFlexibleInt(val, out int fuelLow))
                {
                    normalizedValue = Math.Clamp(fuelLow, 10, 60).ToString(CultureInfo.InvariantCulture);
                    return true;
                }
                return false;

            case "fuelcriticalthresholdpercent":
                if (TryParseFlexibleInt(val, out int fuelCrit))
                {
                    normalizedValue = Math.Clamp(fuelCrit, 5, 30).ToString(CultureInfo.InvariantCulture);
                    return true;
                }
                return false;

            case "hullcriticalthresholdpercent":
                if (TryParseFlexibleInt(val, out int hullCrit))
                {
                    normalizedValue = Math.Clamp(hullCrit, 15, 80).ToString(CultureInfo.InvariantCulture);
                    return true;
                }
                return false;

            case "highgravitythresholdg":
                if (TryParseFlexibleDouble(val, out double grav))
                {
                    normalizedValue = Math.Round(Math.Clamp(grav, 0.5, 5.0), 1).ToString(CultureInfo.InvariantCulture);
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
            case "enableravencolonial":
            case "enablemobilepush":
            case "enablewingsync":
            case "enableobsoverlay":
            case "enablemcpserver":
            case "enablehardwareapi":
            case "enablehardwareactions":
            case "enableprometheusmetrics":
            case "radioautocontextenabled":
            case "whisperusegpuvulkan":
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
                if (val.Equals("tiny", StringComparison.OrdinalIgnoreCase) ||
                    val.Equals("base", StringComparison.OrdinalIgnoreCase) ||
                    val.Equals("small", StringComparison.OrdinalIgnoreCase))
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

            case "radiodspmode":
                string rDsp = val.ToLowerInvariant();
                if (rDsp is "hifi" or "cockpit" or "comms")
                {
                    normalizedValue = rDsp;
                    return true;
                }
                return false;

            case "nightmodesetting":
                string nm = val.ToLowerInvariant();
                if (nm is "off" or "on" or "auto")
                {
                    normalizedValue = nm;
                    return true;
                }
                return false;

            case "addbgsfaction":
            case "removebgsfaction":
                val = val.Trim('"', '\'', '«', '»', ' ');
                if (!IsValidFactionProposalValue(val))
                    return false;
                normalizedValue = val;
                return true;
            case "aiwakeword":
                val = val.Trim('"', '\'', '«', '»', ' ');
                if (!IsValidWakeWordProposalValue(val))
                    return false;
                normalizedValue = val;
                return true;

            default:
                return false;
        }
    }

    private const int MaxBgsFactionNameLength = 80;
    private const int MaxBgsWatchedFactions = 25;

    private static bool ContainsDisallowedProposalChars(string value)
    {
        foreach (char c in value)
        {
            if (char.IsControl(c) || c is ',' or '<' or '>' or '[' or ']')
                return true;
        }
        return false;
    }

    private static bool IsValidFactionProposalValue(string? val)
    {
        if (string.IsNullOrWhiteSpace(val) || val.Length > MaxBgsFactionNameLength || val == "?")
            return false;
        if (ContainsDisallowedProposalChars(val))
            return false;
        return !val.Equals("null", StringComparison.OrdinalIgnoreCase) &&
               !val.Equals("none", StringComparison.OrdinalIgnoreCase) &&
               !val.Equals("ninguno", StringComparison.OrdinalIgnoreCase) &&
               !val.Equals("valor", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsValidWakeWordProposalValue(string? val)
    {
        if (string.IsNullOrWhiteSpace(val) || val.Length is < 2 or > 24 || val == "?")
            return false;
        if (ContainsDisallowedProposalChars(val))
            return false;
        if (val.Equals("null", StringComparison.OrdinalIgnoreCase) ||
            val.Equals("none", StringComparison.OrdinalIgnoreCase) ||
            val.Equals("ninguno", StringComparison.OrdinalIgnoreCase) ||
            val.Equals("valor", StringComparison.OrdinalIgnoreCase))
            return false;
        return AiTextUtilities.NormalizeVoiceMatchText(val, null).Length >= 2;
    }

    internal void EnqueueConfigProposal(string key, string value, string questionSummary)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(questionSummary))
            return;
        string trimmedKey = key.Trim();
        if (!AllowedConfigProposalKeys.Contains(trimmedKey))
            return;
        if (!TryNormalizeProposalValue(trimmedKey, value, out string normalizedValue))
            return;

        var proposal = new AiConfigProposal(Guid.NewGuid().ToString("N")[..10], trimmedKey, normalizedValue, questionSummary.Trim());
        bool isMultiFactionProposal =
            proposal.Key.Equals("AddBgsFaction", StringComparison.OrdinalIgnoreCase) ||
            proposal.Key.Equals("RemoveBgsFaction", StringComparison.OrdinalIgnoreCase);

        lock (_proposalLock)
        {
            PruneExpiredConfigProposalsUnsafe();
            // Deduplicate multi-faction proposals by (Key, Value), single-value settings by Key
            _pendingConfigProposals.RemoveAll(e =>
                e.Proposal.Key.Equals(proposal.Key, StringComparison.OrdinalIgnoreCase) &&
                (!isMultiFactionProposal || e.Proposal.Value.Equals(proposal.Value, StringComparison.OrdinalIgnoreCase)));
            while (_pendingConfigProposals.Count >= 30)
                _pendingConfigProposals.RemoveAt(0);
            _pendingConfigProposals.Add((proposal, Environment.TickCount64));
        }
        InvokeConfigProposalSuggestedSafe(proposal);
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
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;
        if (string.IsNullOrWhiteSpace(proposalId))
            return (false, SettingsTranslations.ForLanguage(lang)["aiProposalInvalidIdMsg"]);

        AiConfigProposal? proposal;
        lock (_proposalLock)
        {
            PruneExpiredConfigProposalsUnsafe();
            int idx = _pendingConfigProposals.FindIndex(e => e.Proposal.Id.Equals(proposalId, StringComparison.Ordinal));
            if (idx < 0)
                return (false, SettingsTranslations.ForLanguage(lang)["aiProposalExpiredMsg"]);
            proposal = _pendingConfigProposals[idx].Proposal;
            _pendingConfigProposals.RemoveAt(idx);
        }

        var (count, msg) = ApplyProposalBatch([proposal]);
        return (count == 1, msg);
    }

    private (int AppliedCount, string Message) ApplyProposalBatch(IReadOnlyList<AiConfigProposal> batch)
    {
        var orderedBatch = batch.Count > 1
            ? batch.OrderBy(static p => p.Key.Equals("FuelLowThresholdPercent", StringComparison.OrdinalIgnoreCase) ? 0
                : (p.Key.Equals("FuelCriticalThresholdPercent", StringComparison.OrdinalIgnoreCase) ? 1 : 2)).ToList()
            : batch;

        var cfg = _configService.Current;
        var rollbackActions = new List<Action>(orderedBatch.Count * 2);
        var sideEffects = new HashSet<string>(StringComparer.Ordinal);
        var appliedProposals = new List<AiConfigProposal>(orderedBatch.Count);
        var appliedMessages = new List<string>(orderedBatch.Count);
        int failed = 0;
        string lastErr = "";
        bool enableBgs;
        bool enableDiscord;
        bool wakeFollowUpEnabled;

        lock (ConfigService.StateSyncRoot)
        {
            foreach (var proposal in orderedBatch)
            {
                if (TryApplySingleMutationUnsafe(cfg, proposal, rollbackActions, sideEffects, out string? errorMsg))
                {
                    appliedProposals.Add(proposal);
                    appliedMessages.Add(proposal.QuestionSummary);
                }
                else
                {
                    failed++;
                    lastErr = errorMsg ?? "Could not apply proposal.";
                }
            }
            enableBgs = cfg.EnableEliteBgsWatchlist;
            enableDiscord = cfg.EnableDiscord;
            wakeFollowUpEnabled = cfg.AiWakeWordFollowUpEnabled;
        }

        if (appliedMessages.Count == 0)
        {
            InvokeConfigProposalAppliedSafe();
            return (0, string.IsNullOrWhiteSpace(lastErr) ? "Proposals expired or already applied." : lastErr);
        }

        try
        {
            _configService.SaveChecked();
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("AI.Proposal", $"Failed saving configuration proposal(s): {ex.Message}");
            lock (ConfigService.StateSyncRoot)
            {
                for (int i = rollbackActions.Count - 1; i >= 0; i--)
                    rollbackActions[i]();
            }
            RestoreFailedProposals(appliedProposals);
            InvokeConfigProposalAppliedSafe();
            return (0, $"Failed saving configuration: {ex.Message}");
        }

        RunCoalescedPostSaveSideEffects(enableBgs, enableDiscord, wakeFollowUpEnabled, sideEffects);
        InvokeConfigProposalAppliedSafe();

        if (failed > 0)
            return (appliedMessages.Count, $"{appliedMessages.Count} COVAS changes applied ({failed} failed: {lastErr}).");

        return (appliedMessages.Count, appliedMessages.Count == 1
            ? appliedMessages[0]
            : $"{appliedMessages.Count} COVAS changes applied.");
    }

    private void RunCoalescedPostSaveSideEffects(bool enableBgs, bool enableDiscord, bool wakeFollowUpEnabled, HashSet<string> sideEffects)
    {
        if (sideEffects.Contains("bgs"))
        {
            if (enableBgs && _eliteBgsWatchlist is not null)
            {
                _ = _eliteBgsWatchlist.RefreshAsync().ContinueWith(
                    static t => AppDiagnosticsLogger.ExternalFailure("AI Proposal BGS Refresh", "Failed refreshing EliteBGS watchlist after proposal apply.", t.Exception!.GetBaseException()),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
            }
            else if (!enableBgs)
            {
                _fileWatcher.ApplyCapiEnrichment(static s => s.WatchedBgsFactions = new List<EliteBgsFactionWatchItem>());
            }
        }

        if (sideEffects.Contains("discord"))
        {
            if (enableDiscord && _discord is not null)
            {
                _ = _discord.RefreshPresenceAsync().ContinueWith(
                    static t => AppDiagnosticsLogger.ExternalFailure("AI Proposal Discord", "Failed refreshing Discord presence after proposal apply.", t.Exception!.GetBaseException()),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
            }
            else if (!enableDiscord)
            {
                _discord?.DisconnectIpc();
            }
        }

        if (sideEffects.Contains("wake_followup_clear") && !wakeFollowUpEnabled)
            _clearWakeWordFollowUpWindow();

        if (sideEffects.Contains("speech_stop"))
            _speechService.StopSpeaking();

        if (sideEffects.Contains("radio_gain"))
            _getCockpitRadio()?.RefreshMixerGain();

        if (sideEffects.Contains("radio_dsp"))
            _getCockpitRadio()?.RefreshDspMode();

        if (sideEffects.Contains("wingsync"))
            _getWingSync?.Invoke()?.ConfigureFromConfig();

        if (sideEffects.Contains("theme"))
            _configService.ApplyThemeToApplication();
    }

    private static bool TryApplySingleMutationUnsafe(
        AppConfig cfg,
        AiConfigProposal proposal,
        List<Action> rollbackActions,
        HashSet<string> sideEffects,
        out string? errorMsg)
    {
        errorMsg = null;
        string key = proposal.Key.Trim();
        string val = proposal.Value.Trim();
        bool allowMuteWords = key.EndsWith("muted", StringComparison.OrdinalIgnoreCase);
        bool TryRequireBool(string s, out bool parsedBool, out string? boolErr)
        {
            if (TryParseFlexibleBool(s, out parsedBool, allowMuteWords))
            {
                boolErr = null;
                return true;
            }
            boolErr = $"Invalid boolean value '{s}' for '{key}'.";
            return false;
        }

        void SetBool(bool prev, Action<bool> assign, bool next)
        {
            rollbackActions.Add(() => assign(prev));
            assign(next);
        }

        void SetInt(int prev, Action<int> assign, int next)
        {
            rollbackActions.Add(() => assign(prev));
            assign(next);
        }

        void SetDouble(double prev, Action<double> assign, double next)
        {
            rollbackActions.Add(() => assign(prev));
            assign(next);
        }

        void SetString(string? prev, Action<string?> assign, string next)
        {
            rollbackActions.Add(() => assign(prev));
            assign(next);
        }

        switch (key.ToLowerInvariant())
        {
            case "enableelitebgswatchlist":
                if (!TryRequireBool(val, out bool bBgs, out errorMsg)) return false;
                SetBool(cfg.EnableEliteBgsWatchlist, v => cfg.EnableEliteBgsWatchlist = v, bBgs);
                sideEffects.Add("bgs");
                return true;
            case "addbgsfaction":
                if (!IsValidFactionProposalValue(val)) { errorMsg = "Invalid faction name."; return false; }
                {
                    var list = (cfg.EliteBgsWatchedFactions ?? "")
                        .Split([',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .ToList();
                    if (!list.Contains(val, StringComparer.OrdinalIgnoreCase))
                    {
                        if (list.Count >= MaxBgsWatchedFactions) { errorMsg = $"BGS watchlist limit ({MaxBgsWatchedFactions}) reached."; return false; }
                        list.Add(val);
                    }
                    SetString(cfg.EliteBgsWatchedFactions, v => cfg.EliteBgsWatchedFactions = v ?? "", string.Join(", ", list));
                    SetBool(cfg.EnableEliteBgsWatchlist, v => cfg.EnableEliteBgsWatchlist = v, true);
                    sideEffects.Add("bgs");
                    return true;
                }
            case "removebgsfaction":
                if (string.IsNullOrWhiteSpace(val)) { errorMsg = "Empty faction name."; return false; }
                {
                    var list = (cfg.EliteBgsWatchedFactions ?? "")
                        .Split([',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .ToList();
                    int matchIndex = FindBestFactionIndexToRemove(list, val);
                    if (matchIndex < 0)
                    {
                        errorMsg = $"Faction '{val}' not found in BGS watchlist.";
                        return false;
                    }
                    list.RemoveAt(matchIndex);
                    SetString(cfg.EliteBgsWatchedFactions, v => cfg.EliteBgsWatchedFactions = v ?? "", string.Join(", ", list));
                    sideEffects.Add("bgs");
                    return true;
                }
            case "enableedsmsync": if (!TryRequireBool(val, out bool bEdsm, out errorMsg)) return false; SetBool(cfg.EnableEdsmSync, v => cfg.EnableEdsmSync = v, bEdsm); return true;
            case "enableinarasync": if (!TryRequireBool(val, out bool bInara, out errorMsg)) return false; SetBool(cfg.EnableInaraSync, v => cfg.EnableInaraSync = v, bInara); return true;
            case "enableeddnupload": if (!TryRequireBool(val, out bool bEddn, out errorMsg)) return false; SetBool(cfg.EnableEddnUpload, v => cfg.EnableEddnUpload = v, bEddn); return true;
            case "enablefrontiercapi": if (!TryRequireBool(val, out bool bCapi, out errorMsg)) return false; SetBool(cfg.EnableFrontierCapi, v => cfg.EnableFrontierCapi = v, bCapi); return true;
            case "enablespanshsystemdata": if (!TryRequireBool(val, out bool bSpansh, out errorMsg)) return false; SetBool(cfg.EnableSpanshSystemData, v => cfg.EnableSpanshSystemData = v, bSpansh); return true;
            case "enableardentmarketapi": if (!TryRequireBool(val, out bool bArdent, out errorMsg)) return false; SetBool(cfg.EnableArdentMarketApi, v => cfg.EnableArdentMarketApi = v, bArdent); return true;
            case "enablegalpedia": if (!TryRequireBool(val, out bool bGalpedia, out errorMsg)) return false; SetBool(cfg.EnableGalpedia, v => cfg.EnableGalpedia = v, bGalpedia); return true;
            case "enableedastrodssa": if (!TryRequireBool(val, out bool bDssa, out errorMsg)) return false; SetBool(cfg.EnableEdastroDssa, v => cfg.EnableEdastroDssa = v, bDssa); return true;
            case "enablecanonnupload": if (!TryRequireBool(val, out bool bCanonn, out errorMsg)) return false; SetBool(cfg.EnableCanonnUpload, v => cfg.EnableCanonnUpload = v, bCanonn); return true;
            case "enablediscord":
                if (!TryRequireBool(val, out bool bDisc, out errorMsg)) return false;
                SetBool(cfg.EnableDiscord, v => cfg.EnableDiscord = v, bDisc);
                sideEffects.Add("discord");
                return true;
            case "enableravencolonial": if (!TryRequireBool(val, out bool bRaven, out errorMsg)) return false; SetBool(cfg.EnableRavenColonial, v => cfg.EnableRavenColonial = v, bRaven); return true;
            case "enablemobilepush": if (!TryRequireBool(val, out bool bPush, out errorMsg)) return false; SetBool(cfg.EnableMobilePush, v => cfg.EnableMobilePush = v, bPush); return true;
            case "enablewingsync":
                if (!TryRequireBool(val, out bool bWing, out errorMsg)) return false;
                SetBool(cfg.EnableWingSync, v => cfg.EnableWingSync = v, bWing);
                sideEffects.Add("wingsync");
                return true;
            case "enableobsoverlay": if (!TryRequireBool(val, out bool bObs, out errorMsg)) return false; SetBool(cfg.EnableObsOverlay, v => cfg.EnableObsOverlay = v, bObs); return true;
            case "enablemcpserver": if (!TryRequireBool(val, out bool bMcp, out errorMsg)) return false; SetBool(cfg.EnableMcpServer, v => cfg.EnableMcpServer = v, bMcp); return true;
            case "enablehardwareapi":
                if (!TryRequireBool(val, out bool bHw, out errorMsg)) return false;
                SetBool(cfg.EnableHardwareApi, v => cfg.EnableHardwareApi = v, bHw);
                if (!bHw)
                    SetBool(cfg.EnableHardwareActions, v => cfg.EnableHardwareActions = v, false);
                return true;
            case "enablehardwareactions":
                if (!TryRequireBool(val, out bool bHwAct, out errorMsg)) return false;
                if (bHwAct && !cfg.EnableHardwareApi) { errorMsg = "EnableHardwareApi must be enabled before enabling hardware actions."; return false; }
                SetBool(cfg.EnableHardwareActions, v => cfg.EnableHardwareActions = v, bHwAct);
                return true;
            case "enableprometheusmetrics": if (!TryRequireBool(val, out bool bProm, out errorMsg)) return false; SetBool(cfg.EnablePrometheusMetrics, v => cfg.EnablePrometheusMetrics = v, bProm); return true;
            case "radioautocontextenabled": if (!TryRequireBool(val, out bool bAutoDj, out errorMsg)) return false; SetBool(cfg.RadioAutoContextEnabled, v => cfg.RadioAutoContextEnabled = v, bAutoDj); return true;
            case "radiodspmode":
                {
                    string rDsp = val.ToLowerInvariant();
                    if (rDsp is not ("hifi" or "cockpit" or "comms")) { errorMsg = "Invalid radio DSP mode."; return false; }
                    SetString(cfg.RadioDspMode, v => cfg.RadioDspMode = v ?? "hifi", rDsp);
                    sideEffects.Add("radio_dsp");
                    return true;
                }
            case "whisperusegpuvulkan": if (!TryRequireBool(val, out bool bVulkan, out errorMsg)) return false; SetBool(cfg.WhisperUseGpuVulkan, v => cfg.WhisperUseGpuVulkan = v, bVulkan); return true;
            case "nightmodesetting":
                {
                    string nm = val.ToLowerInvariant();
                    if (nm is not ("off" or "on" or "auto")) { errorMsg = "Invalid night mode setting."; return false; }
                    SetString(cfg.NightModeSetting, v => cfg.NightModeSetting = v ?? "off", nm);
                    sideEffects.Add("theme");
                    return true;
                }
            case "airequirewakeword": if (!TryRequireBool(val, out bool bReqWake, out errorMsg)) return false; SetBool(cfg.AiRequireWakeWord, v => cfg.AiRequireWakeWord = v, bReqWake); return true;
            case "aiwakeword":
                if (!IsValidWakeWordProposalValue(val)) { errorMsg = "Wake word must contain at least 2 alphanumeric chars (2-24 total)."; return false; }
                SetString(cfg.AiWakeWord, v => cfg.AiWakeWord = v ?? "COVAS", val);
                return true;
            case "aiwakewordfollowupenabled":
                {
                    if (!TryRequireBool(val, out bool enabled, out errorMsg)) return false;
                    SetBool(cfg.AiWakeWordFollowUpEnabled, v => cfg.AiWakeWordFollowUpEnabled = v, enabled);
                    if (!enabled) sideEffects.Add("wake_followup_clear");
                    return true;
                }
            case "aiwakewordfollowupseconds":
                if (!TryParseFlexibleInt(val, out int fSecs)) { errorMsg = "Invalid seconds."; return false; }
                SetInt(cfg.AiWakeWordFollowUpSeconds, v => cfg.AiWakeWordFollowUpSeconds = v, Math.Clamp(fSecs, 5, 60));
                return true;
            case "aipttautostoponsilence": if (!TryRequireBool(val, out bool bPtt, out errorMsg)) return false; SetBool(cfg.AiPttAutoStopOnSilence, v => cfg.AiPttAutoStopOnSilence = v, bPtt); return true;
            case "aiautodisablewhennomic": if (!TryRequireBool(val, out bool bAutoMic, out errorMsg)) return false; SetBool(cfg.AiAutoDisableWhenNoMic, v => cfg.AiAutoDisableWhenNoMic = v, bAutoMic); return true;
            case "aispeakreplies":
                {
                    if (!TryRequireBool(val, out bool speak, out errorMsg)) return false;
                    SetBool(cfg.AiSpeakReplies, v => cfg.AiSpeakReplies = v, speak);
                    if (!speak) sideEffects.Add("speech_stop");
                    return true;
                }
            case "whispermodelid":
                if (!val.Equals("tiny", StringComparison.OrdinalIgnoreCase) &&
                    !val.Equals("base", StringComparison.OrdinalIgnoreCase) &&
                    !val.Equals("small", StringComparison.OrdinalIgnoreCase))
                {
                    errorMsg = "Unsupported Whisper model.";
                    return false;
                }
                SetString(cfg.WhisperModelId, v => cfg.WhisperModelId = v ?? "tiny", val.ToLowerInvariant());
                return true;
            case "audiomastervolumepercent":
                if (!TryParseFlexibleInt(val, out int mVol)) { errorMsg = "Invalid master volume."; return false; }
                {
                    int clamped = Math.Clamp(mVol, 0, 100);
                    SetInt(cfg.AudioMasterVolumePercent, v => cfg.AudioMasterVolumePercent = v, clamped);
                    if (clamped > 0) SetBool(cfg.AudioMasterMuted, v => cfg.AudioMasterMuted = v, false);
                    sideEffects.Add("radio_gain");
                    return true;
                }
            case "audiomastermuted":
                {
                    if (!TryRequireBool(val, out bool muted, out errorMsg)) return false;
                    SetBool(cfg.AudioMasterMuted, v => cfg.AudioMasterMuted = v, muted);
                    if (muted) sideEffects.Add("speech_stop");
                    sideEffects.Add("radio_gain");
                    return true;
                }
            case "audiovoicevolumepercent":
                if (!TryParseFlexibleInt(val, out int vol)) { errorMsg = "Invalid volume."; return false; }
                {
                    int clamped = Math.Clamp(vol, 0, 100);
                    SetInt(cfg.AudioVoiceVolumePercent, v => cfg.AudioVoiceVolumePercent = v, clamped);
                    if (clamped > 0) SetBool(cfg.AudioVoiceMuted, v => cfg.AudioVoiceMuted = v, false);
                    return true;
                }
            case "audiovoicemuted":
                {
                    if (!TryRequireBool(val, out bool muted, out errorMsg)) return false;
                    SetBool(cfg.AudioVoiceMuted, v => cfg.AudioVoiceMuted = v, muted);
                    if (muted) sideEffects.Add("speech_stop");
                    return true;
                }
            case "alertsoundvolumepercent":
                if (!TryParseFlexibleInt(val, out int aVol)) { errorMsg = "Invalid alerts volume."; return false; }
                {
                    int clamped = Math.Clamp(aVol, 0, 100);
                    SetInt(cfg.AlertSoundVolumePercent, v => cfg.AlertSoundVolumePercent = v, clamped);
                    if (clamped > 0) SetBool(cfg.AudioAlertsMuted, v => cfg.AudioAlertsMuted = v, false);
                    return true;
                }
            case "audioalertsmuted": if (!TryRequireBool(val, out bool bAlertMute, out errorMsg)) return false; SetBool(cfg.AudioAlertsMuted, v => cfg.AudioAlertsMuted = v, bAlertMute); return true;
            case "radiovolumepercent":
                if (!TryParseFlexibleInt(val, out int rVol)) { errorMsg = "Invalid radio volume."; return false; }
                {
                    int clamped = Math.Clamp(rVol, 0, 100);
                    SetInt(cfg.RadioVolumePercent, v => cfg.RadioVolumePercent = v, clamped);
                    if (clamped > 0) SetBool(cfg.AudioRadioMuted, v => cfg.AudioRadioMuted = v, false);
                    sideEffects.Add("radio_gain");
                    return true;
                }
            case "audioradiomuted":
                if (!TryRequireBool(val, out bool bRadioMute, out errorMsg)) return false;
                SetBool(cfg.AudioRadioMuted, v => cfg.AudioRadioMuted = v, bRadioMute);
                sideEffects.Add("radio_gain");
                return true;
            case "speechrate":
                if (!TryParseFlexibleInt(val, out int sr)) { errorMsg = "Invalid speech rate."; return false; }
                SetInt(cfg.SpeechRate, v => cfg.SpeechRate = v, Math.Clamp(sr, -5, 5));
                return true;
            case "audiovoicedspmode":
                {
                    string dsp = val.ToLowerInvariant();
                    if (dsp is not ("natural" or "covas" or "eva")) { errorMsg = "Invalid DSP mode."; return false; }
                    SetString(cfg.AudioVoiceDspMode, v => cfg.AudioVoiceDspMode = v ?? "natural", dsp);
                    return true;
                }
            case "audiorogerbeepenabled": if (!TryRequireBool(val, out bool bRoger, out errorMsg)) return false; SetBool(cfg.AudioRogerBeepEnabled, v => cfg.AudioRogerBeepEnabled = v, bRoger); return true;
            case "fuellowthresholdpercent":
                if (!TryParseFlexibleInt(val, out int fl)) { errorMsg = "Invalid fuel threshold."; return false; }
                {
                    int clamped = Math.Clamp(fl, 10, 60);
                    SetInt(cfg.FuelLowThresholdPercent, v => cfg.FuelLowThresholdPercent = v, clamped);
                    if (cfg.FuelCriticalThresholdPercent >= clamped)
                        SetInt(cfg.FuelCriticalThresholdPercent, v => cfg.FuelCriticalThresholdPercent = v, Math.Max(5, clamped - 5));
                    return true;
                }
            case "fuelcriticalthresholdpercent":
                if (!TryParseFlexibleInt(val, out int fc)) { errorMsg = "Invalid critical fuel threshold."; return false; }
                SetInt(cfg.FuelCriticalThresholdPercent, v => cfg.FuelCriticalThresholdPercent = v, Math.Clamp(fc, 5, Math.Min(30, Math.Max(5, cfg.FuelLowThresholdPercent - 1))));
                return true;
            case "hullcriticalthresholdpercent":
                if (!TryParseFlexibleInt(val, out int hc)) { errorMsg = "Invalid hull threshold."; return false; }
                SetInt(cfg.HullCriticalThresholdPercent, v => cfg.HullCriticalThresholdPercent = v, Math.Clamp(hc, 15, 80));
                return true;
            case "highgravitythresholdg":
                if (!TryParseFlexibleDouble(val, out double hg)) { errorMsg = "Invalid gravity threshold."; return false; }
                SetDouble(cfg.HighGravityThresholdG, v => cfg.HighGravityThresholdG = v, Math.Round(Math.Clamp(hg, 0.5, 5.0), 1));
                return true;
            default:
                errorMsg = $"Setting '{key}' is not modifiable by COVAS.";
                return false;
        }
    }

    private static int FindBestFactionIndexToRemove(List<string> factions, string target)
    {
        string trimmedTarget = target.Trim();
        for (int i = 0; i < factions.Count; i++)
        {
            if (factions[i].Trim().Equals(trimmedTarget, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        string normTarget = AiTextUtilities.NormalizeVoiceMatchText(trimmedTarget, null);
        var wordsTargetAll = normTarget.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool targetOnlyGeneric = wordsTargetAll.Length > 0 && wordsTargetAll.All(GenericBgsFactionWords.Contains);
        var targetDistinctiveWords = wordsTargetAll
            .Where(static w => w.Length >= 5 && !GenericBgsFactionWords.Contains(w))
            .ToHashSet(StringComparer.Ordinal);

        int bestIdx = -1;
        int bestScore = 0;
        for (int i = 0; i < factions.Count; i++)
        {
            string existing = factions[i].Trim();
            string normExisting = AiTextUtilities.NormalizeVoiceMatchText(existing, null);
            int score = 0;

            if (normExisting.Length > 0 && normExisting.Equals(normTarget, StringComparison.Ordinal))
            {
                score = 100;
            }
            else if (!targetOnlyGeneric && trimmedTarget.Length >= 3 && existing.Length >= 3 &&
                     (existing.Contains(trimmedTarget, StringComparison.OrdinalIgnoreCase) ||
                      trimmedTarget.Contains(existing, StringComparison.OrdinalIgnoreCase)))
            {
                score = Math.Max(50, 85 - Math.Abs(existing.Length - trimmedTarget.Length));
            }
            else if (normExisting.Length >= 4 && normTarget.Length >= 4)
            {
                int dist = AiTextUtilities.ComputeLevenshteinDistance(normExisting, normTarget);
                if (dist <= 2)
                    score = 65 - dist * 5;
            }

            if (score == 0 && targetDistinctiveWords.Count > 0)
            {
                bool sharedDistinctive = normExisting
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Any(w => w.Length >= 5 && targetDistinctiveWords.Contains(w));
                if (sharedDistinctive)
                    score = 40;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestIdx = i;
            }
        }

        return bestIdx;
    }

    private void RestoreFailedProposals(IReadOnlyList<AiConfigProposal> batch)
    {
        if (batch.Count == 0)
            return;

        long now = Environment.TickCount64;
        lock (_proposalLock)
        {
            PruneExpiredConfigProposalsUnsafe();
            foreach (var proposal in batch)
            {
                bool isMultiFactionProposal =
                    proposal.Key.Equals("AddBgsFaction", StringComparison.OrdinalIgnoreCase) ||
                    proposal.Key.Equals("RemoveBgsFaction", StringComparison.OrdinalIgnoreCase);
                bool alreadyQueued = _pendingConfigProposals.Any(e =>
                    e.Proposal.Key.Equals(proposal.Key, StringComparison.OrdinalIgnoreCase) &&
                    (!isMultiFactionProposal || e.Proposal.Value.Equals(proposal.Value, StringComparison.OrdinalIgnoreCase)));
                if (alreadyQueued)
                    continue;

                while (_pendingConfigProposals.Count >= 30)
                    _pendingConfigProposals.RemoveAt(0);
                _pendingConfigProposals.Add((proposal, now));
            }
        }
    }

    private void InvokeConfigProposalSuggestedSafe(AiConfigProposal proposal)
    {
        var handler = ConfigProposalSuggested;
        if (handler is null)
            return;
        foreach (var sub in Delegate.EnumerateInvocationList(handler))
        {
            try { sub(proposal); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("AI.Proposal", $"ConfigProposalSuggested subscriber failed: {ex.Message}"); }
        }
    }

    private void InvokeConfigProposalAppliedSafe()
    {
        var handler = ConfigProposalApplied;
        if (handler is null)
            return;
        foreach (var sub in Delegate.EnumerateInvocationList(handler))
        {
            try { sub(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("AI.Proposal", $"ConfigProposalApplied subscriber failed: {ex.Message}"); }
        }
    }

    /// <summary>
    /// Builds a sanitized, secret-free audit of the current HUDnopy configuration so COVAS can diagnose, evaluate, and propose safe changes.
    /// </summary>
    internal string QueryAppConfigAudit(bool hideLocation = false)
    {
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            string rawWatched = cfg.EliteBgsWatchedFactions ?? "";
            string watched = hideLocation
                ? StreamerPrivacyService.RedactedTag
                : (string.IsNullOrWhiteSpace(rawWatched) ? "(ninguna)" : AiTextUtilities.StripInternalTags(rawWatched.Trim()));
            string safeWakeWord = AiTextUtilities.StripInternalTags(cfg.AiWakeWord ?? "");
            return
                $"Configuración actual de HUDnopy (sin claves secretas): " +
                $"Idioma={cfg.InterfaceLanguage}, Escala={cfg.DesktopFontScalePercent}%, " +
                $"IA={cfg.AiActiveProvider} (APIKey={(string.IsNullOrWhiteSpace(cfg.AiGeminiApiKey) && string.IsNullOrWhiteSpace(cfg.AiOpenAiApiKey) ? "no" : "sí")}), " +
                $"STT={cfg.AiSttEngine} (WhisperModel={cfg.WhisperModelId}), " +
                $"PalabraClave={(cfg.AiRequireWakeWord ? $"ON:'{safeWakeWord}'" : "OFF")}, " +
                $"VentanaSeguimiento={(cfg.AiWakeWordFollowUpEnabled ? $"ON:{cfg.AiWakeWordFollowUpSeconds}s" : "OFF")}, " +
                $"PTTAutoStop={(cfg.AiPttAutoStopOnSilence ? "ON" : "OFF")}, " +
                $"AutoDesactivarSinMicro={(cfg.AiAutoDisableWhenNoMic ? "ON" : "OFF")}, " +
                $"Audio=[Maestro={cfg.AudioMasterVolumePercent}%{(cfg.AudioMasterMuted ? "(MUTE)" : "")}, VozCOVAS={cfg.AudioVoiceVolumePercent}%{(cfg.AudioVoiceMuted ? "(MUTE)" : "")}, Alertas={cfg.AlertSoundVolumePercent}%{(cfg.AudioAlertsMuted ? "(MUTE)" : "")}, Radio={cfg.RadioVolumePercent}%{(cfg.AudioRadioMuted ? "(MUTE)" : "")}, RadioAutoDJ={cfg.RadioAutoContextEnabled}, RadioDSP={cfg.RadioDspMode}, Soundboard={cfg.EnableCockpitSoundboard}, Haptics={cfg.EnableHaptics}], " +
                $"Voz={cfg.SpeechEngine} (Hablar={(cfg.AiSpeakReplies ? "ON" : "OFF")}, Velocidad={cfg.SpeechRate}, DSP={cfg.AudioVoiceDspMode}, RogerBeep={(cfg.AudioRogerBeepEnabled ? "ON" : "OFF")}, WhisperVulkan={cfg.WhisperUseGpuVulkan}), " +
                $"UI=[NightMode={cfg.NightModeSetting}, ObsOverlay={cfg.EnableObsOverlay}, HeadTracking={cfg.EnableHeadTrackingUdp}, Mcp={cfg.EnableMcpServer}, HardwareApi={cfg.EnableHardwareApi}, HardwareActions={cfg.EnableHardwareActions}, Prometheus={cfg.EnablePrometheusMetrics}], " +
                $"UmbralesAlertas=[CombustibleBajo={cfg.FuelLowThresholdPercent}%, CombustibleCritico={cfg.FuelCriticalThresholdPercent}%, CascoCritico={cfg.HullCriticalThresholdPercent}%, GravedadAlta={cfg.HighGravityThresholdG:0.#}G], " +
                $"Integraciones=[EDSM={cfg.EnableEdsmSync}, Spansh={cfg.EnableSpanshSystemData}, SpanshFactionsDump={cfg.EnableSpanshFactionsDump}, EliteBGS={cfg.EnableEliteBgsWatchlist} (FaccionesConfiguradas: {watched}), Ardent={cfg.EnableArdentMarketApi}, Galpedia={cfg.EnableGalpedia}, DSSA={cfg.EnableEdastroDssa}, Canonn={cfg.EnableCanonnUpload}, Inara={cfg.EnableInaraSync}, EDDN={cfg.EnableEddnUpload}, cAPI={cfg.EnableFrontierCapi}, Discord={cfg.EnableDiscord}, RavenColonial={cfg.EnableRavenColonial}, MobilePush={cfg.EnableMobilePush}, WingSync={cfg.EnableWingSync}].";
        }
    }
}
