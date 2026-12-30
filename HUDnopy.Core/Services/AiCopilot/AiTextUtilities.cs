// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/AiCopilot/AiTextUtilities.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Shared compiled regexes, speech normalization, fuzzy wake-word/voice matching,
//              endpoint URI validation, and Gemini thinking/payload utilities for COVAS.
// -----------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services.AiCopilot;

/// <summary>
/// Stateless text processing, regex matching, speech normalization, URI validation,
/// and Gemini generation helpers shared across the COVAS copilot collaborators.
/// </summary>
internal static partial class AiTextUtilities
{
    [GeneratedRegex(@"<think(?:ing)?(?:\s[^>]*)?>[\s\S]*?(?:</think(?:ing)?>|$)", RegexOptions.IgnoreCase)]
    internal static partial Regex ThinkBlockRegex();

    [GeneratedRegex(@"(?:\[\[\s*QUERY\s*[:|](?:(?!\]\]).)*?\]\]|\[{1,2}\s*QUERY\s*[:|][^\]]*\]{1,2})", RegexOptions.IgnoreCase)]
    internal static partial Regex QueryTagRegex();

    [GeneratedRegex(@"(?:\[\[\s*ACTION\s*[:|](?:(?!\]\]).)*?\]\]|\[{1,2}\s*ACTION\s*[:|][^\]]*\]{1,2})", RegexOptions.IgnoreCase)]
    internal static partial Regex ActionTagRegex();

    [GeneratedRegex(@"(?:\[\[\s*PROPOSE_CONFIG\s*[:|](?:(?!\]\]).)*?\]\]|\[{1,2}\s*PROPOSE_CONFIG\s*[:|][^\]]*\]{1,2})", RegexOptions.IgnoreCase)]
    internal static partial Regex ProposeConfigTagRegex();

    [GeneratedRegex(@"(?:\[\[\s*PROPOSE_CONFIG\s*[:|]\s*(?<k>[^|:\]]+)\s*\|\s*(?<v>[^|\]]*)\s*\|\s*(?<q>(?:(?!\]\]).)+?)\s*\]\]|\[{1,2}\s*PROPOSE_CONFIG\s*[:|]\s*(?<k>[^|:\]]+)\s*\|\s*(?<v>[^|\]]*)\s*\|\s*(?<q>[^\]]+?)\s*\]{1,2})", RegexOptions.IgnoreCase)]
    internal static partial Regex ProposeConfigCaptureRegex();

    [GeneratedRegex(@"(?:\[\[\s*ACTION\s*[:|]\s*(?<k>[A-Z_]+)(?:\s*[:|]\s*(?<p>(?:(?!\]\]).)*?))?\s*\]\]|\[{1,2}\s*ACTION\s*[:|]\s*(?<k>[A-Z_]+)(?:\s*[:|]\s*(?<p>[^\]]*?))?\s*\]{1,2})", RegexOptions.IgnoreCase)]
    internal static partial Regex ActionCaptureRegex();

    [GeneratedRegex(@"(?:\[\[\s*QUERY\s*[:|]\s*(?<k>[A-Z_]+)(?:\s*[:|]\s*(?<p>(?:(?!\]\]).)*?))?\s*\]\]|\[{1,2}\s*QUERY\s*[:|]\s*(?<k>[A-Z_]+)(?:\s*[:|]\s*(?<p>[^\]]*?))?\s*\]{1,2})", RegexOptions.IgnoreCase)]
    internal static partial Regex QueryCaptureRegex();

    [GeneratedRegex(@"\[{1,2}\s*(PROPOSAL_(?:CONFIRM_ALL|CONFIRM|DISMISS_ALL|DISMISS))\s*\]{1,2}", RegexOptions.IgnoreCase)]
    internal static partial Regex ProposalActionTagRegex();

    [GeneratedRegex(@"\[{1,2}\s*WAKE\s*\]{1,2}", RegexOptions.IgnoreCase)]
    internal static partial Regex WakeTagRegex();

    [GeneratedRegex(@"(?:\[\[\s*(?:IGNORE|SILENCE|CALLSIGN(?:\s*[:|](?:(?!\]\]).)*?)?)\s*\]\]|\[{1,2}\s*(?:IGNORE|SILENCE|CALLSIGN(?:\s*[:|][^\]]*)?)\s*\]{1,2})", RegexOptions.IgnoreCase)]
    internal static partial Regex ControlTagRegex();

    [GeneratedRegex(@"\s{2,}")]
    internal static partial Regex MultiWhitespaceRegex();

    [GeneratedRegex(@"-?\d+(?:\.\d+)?")]
    internal static partial Regex FlexibleNumberRegex();

    [GeneratedRegex(@"[*_`#]+")]
    private static partial Regex RxSpeechMarkdown();

    // Match full UTF-16 surrogate pairs for astral emojis instead of splitting surrogate halves inside [...]
    [GeneratedRegex(@"(?:[\uD83C-\uDBFF][\uDC00-\uDFFF]\uFE0F?|[⚡⚠✨⏹➤•·—|])")]
    private static partial Regex RxSpeechSymbols();

    [GeneratedRegex(@"(?<!(?:LAT|LON):?\s+-?\d+)(?:(?<=[1-9]\d{0,2}),(?=\d{3}(?!\d))|(?<=\d(?:,\d{3})+),(?=\d{3}(?!\d)))|(?<=\d)\.(?=\d{3}(?:\.\d{3})+(?!\d))|(?<=\d(?:\.\d{3})+)\.(?=\d{3}(?!\d))", RegexOptions.IgnoreCase)]
    private static partial Regex RxSpeechThousandsSep();

    // In comma-decimal European locales, strip multi-group thousands (1,250,000 or 1.250.000) or credits (500,000 CR / 500.000 CR)
    [GeneratedRegex(@"(?<!(?:LAT|LON):?\s+-?\d+)(?:(?<=[1-9]\d{0,2}),(?=\d{3},\d{3}(?!\d))|(?<=\d(?:,\d{3})+),(?=\d{3}(?!\d))|(?<=[1-9]\d{0,2}),(?=\d{3}\s*CR\b)|(?<=[1-9]\d{0,2})\.(?=\d{3}\.\d{3}(?!\d))|(?<=\d(?:\.\d{3})+)\.(?=\d{3}(?!\d))|(?<=[1-9]\d{0,2})\.(?=\d{3}\s*CR\b))", RegexOptions.IgnoreCase)]
    private static partial Regex RxSpeechEuroThousandsSep();

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)\s*/\s*(\d+(?:[.,]\d+)?)\s*t\b", RegexOptions.IgnoreCase)]
    private static partial Regex RxSpeechFractionTons();

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)\s*CR\b", RegexOptions.IgnoreCase)]
    private static partial Regex RxSpeechCredits();

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)\s*CR/h\b", RegexOptions.IgnoreCase)]
    private static partial Regex RxSpeechCreditsPerHour();

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)\s*t\b", RegexOptions.IgnoreCase)]
    private static partial Regex RxSpeechTons();

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)\s*(?:(?-i:AL)|(?i:LY))\b")]
    private static partial Regex RxSpeechLightYears();

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)\s*LS\b", RegexOptions.IgnoreCase)]
    private static partial Regex RxSpeechLightSeconds();

    [GeneratedRegex(@"\bCMDR\b", RegexOptions.IgnoreCase)]
    private static partial Regex RxSpeechCmdr();

    private static readonly string[] LeadingFillers =
        ["por favor ", "oye ", "eh ", "please ", "hey ", "ok ", "okay ", "bitte ", "dis ", "ei "];

    private static readonly string[] UnclosedInternalTagMarkers =
    [
        "[[ACTION", "[[QUERY", "[[PROPOSE_CONFIG", "[[PROPOSAL_", "[[WAKE", "[[IGNORE", "[[SILENCE", "[[CALLSIGN",
        "[ACTION:", "[ACTION|", "[QUERY:", "[QUERY|", "[PROPOSE_CONFIG:", "[PROPOSE_CONFIG|",
        "[PROPOSAL_", "[WAKE", "[IGNORE", "[SILENCE", "[CALLSIGN"
    ];

    internal static string TrimOuterQuotes(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        string s = raw.Trim();
        if (s.Length >= 2 &&
            ((s[0] == '"' && s[^1] == '"') ||
             (s[0] == '\'' && s[^1] == '\'')))
        {
            return s[1..^1].Trim();
        }
        return s;
    }

    private static readonly SearchValues<char> SpeechMarkdownChars = SearchValues.Create("*_`#");

    internal static string StripThinkBlocks(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        return text.Contains("<think", StringComparison.OrdinalIgnoreCase)
            ? ThinkBlockRegex().Replace(text, "")
            : text;
    }

    internal static string StripInternalTags(string rawReply)
    {
        if (string.IsNullOrEmpty(rawReply))
            return "";

        string s = StripThinkBlocks(rawReply);

        if (!s.Contains('['))
            return s.Trim();

        s = QueryTagRegex().Replace(s, "");
        s = ActionTagRegex().Replace(s, "");
        s = ProposeConfigTagRegex().Replace(s, "");
        s = ProposalActionTagRegex().Replace(s, "");
        s = WakeTagRegex().Replace(s, "");
        s = ControlTagRegex().Replace(s, "");
        s = StripTrailingUnclosedInternalTag(s);
        return s.Trim();
    }

    private static string StripTrailingUnclosedInternalTag(string text)
    {
        int lastOpen = text.LastIndexOf('[');
        if (lastOpen < 0)
            return text;

        // Walk back to include the opening '[' of a '[[' pair when the unclosed tag uses double brackets
        if (lastOpen > 0 && text[lastOpen - 1] == '[')
            lastOpen--;

        ReadOnlySpan<char> tail = text.AsSpan(lastOpen);
        if (tail.IndexOf(']') >= 0)
            return text;

        string tailUpper = tail.Trim().ToString().ToUpperInvariant();
        foreach (string marker in UnclosedInternalTagMarkers)
        {
            if (tailUpper.StartsWith(marker, StringComparison.Ordinal) ||
                marker.StartsWith(tailUpper, StringComparison.Ordinal))
            {
                return text[..lastOpen];
            }
        }
        return text;
    }

    internal static string NormalizeTextForSpeech(string text, string? language)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";

        string lang = language ?? "";
        bool isEn = string.IsNullOrWhiteSpace(lang) || lang.StartsWith("en", StringComparison.OrdinalIgnoreCase);
        bool isEs = lang.StartsWith("es", StringComparison.OrdinalIgnoreCase);
        bool isFr = lang.StartsWith("fr", StringComparison.OrdinalIgnoreCase);
        bool isDe = lang.StartsWith("de", StringComparison.OrdinalIgnoreCase);
        bool isRu = lang.StartsWith("ru", StringComparison.OrdinalIgnoreCase);
        bool isPt = lang.StartsWith("pt", StringComparison.OrdinalIgnoreCase);

        string creditsWord = isEs || isPt ? "créditos" : isFr ? "crédits" : isDe ? "Credits" : isRu ? "кредитов" : "credits";
        string perHourWord = isEs || isPt ? "por hora" : isFr ? "par heure" : isDe ? "pro Stunde" : isRu ? "в час" : "per hour";
        string tonsWord = isEs || isPt ? "toneladas" : isFr ? "tonnes" : isDe ? "Tonnen" : isRu ? "тонн" : "tons";
        string lyWord = isEs ? "años luz" : isPt ? "anos-luz" : isFr ? "années-lumière" : isDe ? "Lichtjahre" : isRu ? "световых лет" : "light years";
        string lsWord = isEs ? "segundos luz" : isPt ? "segundos-luz" : isFr ? "secondes-lumière" : isDe ? "Lichtsekunden" : isRu ? "световых секунд" : "light seconds";
        string ofWord = isEs || isPt || isFr ? "de" : isDe ? "von" : isRu ? "из" : "of";
        string cmdrWord = isEs || isPt ? "Comandante" : isFr ? "Commandant" : isDe ? "Kommandant" : isRu ? "Командир" : "Commander";

        string s = text;
        if (s.AsSpan().IndexOfAny(SpeechMarkdownChars) >= 0)
            s = RxSpeechMarkdown().Replace(s, "");
        s = RxSpeechSymbols().Replace(s, " ");
        if (s.AsSpan().IndexOfAnyInRange('0', '9') >= 0)
        {
            if (s.Contains(',') || s.Contains('.'))
            {
                s = isEn
                    ? RxSpeechThousandsSep().Replace(s, "")
                    : RxSpeechEuroThousandsSep().Replace(s, "");
            }
            if (s.Contains('/') && s.Contains('t', StringComparison.OrdinalIgnoreCase))
                s = RxSpeechFractionTons().Replace(s, $"$1 {ofWord} $2 {tonsWord}");
            if (s.Contains("cr", StringComparison.OrdinalIgnoreCase))
            {
                if (s.Contains('/'))
                    s = RxSpeechCreditsPerHour().Replace(s, $"$1 {creditsWord} {perHourWord}");
                s = RxSpeechCredits().Replace(s, $"$1 {creditsWord}");
            }
            if (s.Contains('t', StringComparison.OrdinalIgnoreCase))
                s = RxSpeechTons().Replace(s, $"$1 {tonsWord}");
            if (s.Contains("AL", StringComparison.Ordinal) || s.Contains("ly", StringComparison.OrdinalIgnoreCase))
                s = RxSpeechLightYears().Replace(s, $"$1 {lyWord}");
            if (s.Contains("ls", StringComparison.OrdinalIgnoreCase))
                s = RxSpeechLightSeconds().Replace(s, $"$1 {lsWord}");
        }
        if (s.Contains("cmdr", StringComparison.OrdinalIgnoreCase))
            s = RxSpeechCmdr().Replace(s, cmdrWord);
        s = MultiWhitespaceRegex().Replace(s, " ").Trim();
        return s;
    }

    internal static string Truncate(string s, int max)
    {
        if (string.IsNullOrWhiteSpace(s) || max <= 0)
            return "";
        if (s.Length <= max)
            return s;
        int take = max;
        if (char.IsHighSurrogate(s[take - 1]))
            take--;
        return s[..take] + "...";
    }

    internal static string NormalizeVoiceMatchText(string text, string? wakeWord) =>
        NormalizeVoiceMatchCore(text, wakeWord, stripFillers: true);

    private static string NormalizeVoiceMatchCore(string text, string? wakeWord, bool stripFillers)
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
        if (!stripFillers && string.IsNullOrWhiteSpace(wakeWord))
            return cleaned;

        string normWake = string.IsNullOrWhiteSpace(wakeWord) ? "" : NormalizeVoiceMatchCore(wakeWord, null, stripFillers: false);
        string phonWake = string.IsNullOrEmpty(normWake) ? "" : NormalizePhonetic(normWake);

        bool stripped;
        do
        {
            stripped = false;
            if (stripFillers)
            {
                foreach (string filler in LeadingFillers)
                {
                    if (cleaned.StartsWith(filler, StringComparison.Ordinal))
                    {
                        cleaned = cleaned[filler.Length..].TrimStart();
                        stripped = true;
                    }
                }
            }

            if (!string.IsNullOrEmpty(normWake))
            {
                if (cleaned.Equals(normWake, StringComparison.Ordinal))
                {
                    cleaned = "";
                    stripped = true;
                }
                else if (cleaned.Length > normWake.Length &&
                         cleaned.StartsWith(normWake, StringComparison.Ordinal) &&
                         cleaned[normWake.Length] == ' ')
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
                        ? Math.Abs(phonFirst.Length - phonWake.Length) <= 1 && ComputeLevenshteinDistance(phonFirst, phonWake) <= 1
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

    private static string NormalizePhonetic(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c == 'v') sb.Append('b');
            else if (c is 'k' or 'q') sb.Append('c');
            else if (c == 'z') sb.Append('s');
            else if (c != 'h') sb.Append(c);
        }
        return sb.ToString();
    }

    internal static int ComputeLevenshteinDistance(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        if (a.IsEmpty) return b.Length;
        if (b.IsEmpty) return a.Length;

        if (b.Length > a.Length)
        {
            var tmp = a;
            a = b;
            b = tmp;
        }

        int n = a.Length, m = b.Length;
        int[]? pooled = m > 128 ? ArrayPool<int>.Shared.Rent((m + 1) * 2) : null;
        try
        {
            Span<int> prev = pooled is null ? stackalloc int[m + 1] : pooled.AsSpan(0, m + 1);
            Span<int> curr = pooled is null ? stackalloc int[m + 1] : pooled.AsSpan(m + 1, m + 1);
            for (int j = 0; j <= m; j++) prev[j] = j;

            for (int i = 1; i <= n; i++)
            {
                curr[0] = i;
                for (int j = 1; j <= m; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
                }
                curr.CopyTo(prev);
            }
            return prev[m];
        }
        finally
        {
            if (pooled is not null)
                ArrayPool<int>.Shared.Return(pooled);
        }
    }

    internal static bool ContainsWakeWord(string transcript, string wakeWord)
    {
        if (string.IsNullOrWhiteSpace(transcript) || string.IsNullOrWhiteSpace(wakeWord))
            return false;
        string normText = NormalizeVoiceMatchCore(transcript, null, stripFillers: true);
        string normWake = NormalizeVoiceMatchCore(wakeWord, null, stripFillers: false);
        if (string.IsNullOrWhiteSpace(normText) || string.IsNullOrWhiteSpace(normWake))
            return false;

        if (ContainsWholePhrase(normText, normWake))
            return true;

        // Phonetic normalization + edit-distance <= 1 fallback for STT variants (e.g. Whisper transcribing "COVAS" as "cobas", "kovas", "copas")
        string phonWake = NormalizePhonetic(normWake);
        if (phonWake.Length < 3)
            return false;
        string phonText = NormalizePhonetic(normText);
        if (ContainsWholePhrase(phonText, phonWake))
            return true;

        if (phonWake.Length >= 4 && !phonWake.Contains(' ', StringComparison.Ordinal))
        {
            ReadOnlySpan<char> phonSpan = phonText.AsSpan();
            ReadOnlySpan<char> wakeSpan = phonWake.AsSpan();
            foreach (Range r in phonSpan.Split(' '))
            {
                ReadOnlySpan<char> token = phonSpan[r];
                if (!token.IsEmpty && Math.Abs(token.Length - wakeSpan.Length) <= 1 && ComputeLevenshteinDistance(token, wakeSpan) <= 1)
                    return true;
            }
        }
        return false;
    }

    private static bool ContainsWholePhrase(string haystack, string phrase)
    {
        int idx = 0;
        while ((idx = haystack.IndexOf(phrase, idx, StringComparison.Ordinal)) >= 0)
        {
            bool leftOk = idx == 0 || haystack[idx - 1] == ' ';
            int after = idx + phrase.Length;
            bool rightOk = after == haystack.Length || haystack[after] == ' ';
            if (leftOk && rightOk)
                return true;
            idx++;
        }
        return false;
    }

    private static bool IsExactSilencePhrase(string lower) =>
        lower is "silencio" or "callate" or "para" or "detente"
            or "stop" or "silence" or "shut up" or "quiet"
            or "tais toi" or "arrete" or "chut"
            or "ruhe" or "stopp" or "halt" or "still"
            or "cala" or "pare"
            or "тихо" or "стоп" or "молчи";

    internal static bool IsSilenceVoiceCommand(string text, string? wakeWord = null)
    {
        string lower = NormalizeVoiceMatchText(text, wakeWord);
        if (string.IsNullOrEmpty(lower))
            return false;
        if (IsExactSilencePhrase(lower))
            return true;

        // When no wakeWord was passed explicitly, still accept "<single-prefix-word> <silence-phrase>" (e.g. "COVAS arrête")
        // without misclassifying full questions like "COVAS where is the nearest pit stop?" or commands like "COVAS radio stop".
        if (string.IsNullOrWhiteSpace(wakeWord))
        {
            int firstSpace = lower.IndexOf(' ');
            if (firstSpace > 0)
                return IsExactSilencePhrase(lower[(firstSpace + 1)..]);
        }

        return false;
    }

    internal static bool IsRepeatVoiceCommand(string text, string? wakeWord) =>
        IsRepeatVoiceCommandNormalized(NormalizeVoiceMatchText(text, wakeWord));

    internal static bool IsRepeatVoiceCommandNormalized(string lower) =>
        lower is "repite" or "repitelo" or "repite eso" or "que dijiste"
            or "repeat" or "repeat that" or "say again" or "say that again"
            or "repete" or "repete ca"
            or "wiederhole" or "wiederhole das"
            or "repita" or "repita isso"
            or "повтори" or "повтори это";

    internal static bool IsScreenVisionPrompt(string text, string? wakeWord) =>
        IsScreenVisionPromptNormalized(NormalizeVoiceMatchText(text, wakeWord));

    internal static bool IsScreenVisionPromptNormalized(string lower) =>
        lower.Contains("mira mi pantalla", StringComparison.Ordinal)
        || lower.Contains("mira la pantalla", StringComparison.Ordinal)
        || lower.Contains("analiza la pantalla", StringComparison.Ordinal)
        || lower.Contains("analiza mi pantalla", StringComparison.Ordinal)
        || lower.Contains("que ves en pantalla", StringComparison.Ordinal)
        || lower.Contains("que hay en pantalla", StringComparison.Ordinal)
        || lower.Contains("look at my screen", StringComparison.Ordinal)
        || lower.Contains("analyze my screen", StringComparison.Ordinal)
        || lower.Contains("analyse my screen", StringComparison.Ordinal)
        || lower.Contains("whats on my screen", StringComparison.Ordinal)
        || lower.Contains("what s on my screen", StringComparison.Ordinal)
        || lower.Contains("what is on my screen", StringComparison.Ordinal)
        || lower.Contains("regarde mon ecran", StringComparison.Ordinal)
        || lower.Contains("analyse mon ecran", StringComparison.Ordinal)
        || lower.Contains("que vois tu a l ecran", StringComparison.Ordinal)
        || lower.Contains("schau auf meinen bildschirm", StringComparison.Ordinal)
        || lower.Contains("analysiere meinen bildschirm", StringComparison.Ordinal)
        || lower.Contains("was siehst du auf dem bildschirm", StringComparison.Ordinal)
        || lower.Contains("посмотри на экран", StringComparison.Ordinal)
        || lower.Contains("проанализируй экран", StringComparison.Ordinal)
        || lower.Contains("что на экране", StringComparison.Ordinal)
        || lower.Contains("olha minha tela", StringComparison.Ordinal)
        || lower.Contains("analisa minha tela", StringComparison.Ordinal)
        || lower.Contains("o que tem na tela", StringComparison.Ordinal);

    internal static bool IsMissionBoardVisionPrompt(string text, string? wakeWord) =>
        IsMissionBoardVisionPromptNormalized(NormalizeVoiceMatchText(text, wakeWord));

    internal static bool IsMissionBoardVisionPromptNormalized(string lower) =>
        lower.Contains("mission board", StringComparison.Ordinal)
        || lower.Contains("scan missions", StringComparison.Ordinal)
        || lower.Contains("massacre stack", StringComparison.Ordinal)
        || lower.Contains("tablon de misiones", StringComparison.Ordinal)
        || lower.Contains("analiza las misiones", StringComparison.Ordinal)
        || lower.Contains("escanea las misiones", StringComparison.Ordinal)
        || lower.Contains("apilar misiones", StringComparison.Ordinal)
        || lower.Contains("tableau des missions", StringComparison.Ordinal)
        || lower.Contains("missionsbrett", StringComparison.Ordinal)
        || lower.Contains("доска миссий", StringComparison.Ordinal)
        || lower.Contains("quadro de missoes", StringComparison.Ordinal);

    internal static bool IsPioneerVisionPrompt(string text, string? wakeWord) =>
        IsPioneerVisionPromptNormalized(NormalizeVoiceMatchText(text, wakeWord));

    internal static bool IsPioneerVisionPromptNormalized(string lower) =>
        lower.Contains("pioneer supplies", StringComparison.Ordinal)
        || lower.Contains("scan pioneer", StringComparison.Ordinal)
        || lower.Contains("escanea pioneer", StringComparison.Ordinal)
        || lower.Contains("tienda pioneer", StringComparison.Ordinal)
        || lower.Contains("pioneer shop", StringComparison.Ordinal)
        || lower.Contains("bartender", StringComparison.Ordinal)
        || lower.Contains("trajes g3", StringComparison.Ordinal)
        || lower.Contains("armas g3", StringComparison.Ordinal)
        || lower.Contains("pre engineered", StringComparison.Ordinal)
        || lower.Contains("pre ingenierizado", StringComparison.Ordinal)
        || lower.Contains("camarero", StringComparison.Ordinal);

    internal static bool ContainsAny(string text, params ReadOnlySpan<string> terms)
    {
        foreach (string t in terms)
        {
            if (text.Contains(t, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static bool TryBuildAiEndpointUri(
        string? baseUrl,
        string relativeSegment,
        string? apiKey,
        out Uri? uri,
        out string error,
        string? language = null)
    {
        var st = SettingsTranslations.ForLanguage(string.IsNullOrWhiteSpace(language) ? "en-GB" : language);
        uri = null;
        error = "";
        string trimmed = (baseUrl ?? "").Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? baseUri) ||
            (!string.Equals(baseUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            error = st["aiInvalidEndpointSchemeMsg"];
            return false;
        }

        if (!string.IsNullOrEmpty(baseUri.UserInfo))
        {
            error = st["aiInvalidEndpointCredsMsg"];
            return false;
        }

        if (!string.IsNullOrWhiteSpace(apiKey) &&
            string.Equals(baseUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !IsLoopbackHost(baseUri))
        {
            error = st["aiInvalidEndpointHttpsKeyMsg"];
            return false;
        }

        var builder = new UriBuilder(baseUri);
        string cleanPath = (builder.Path ?? "").TrimEnd('/');
        string cleanSeg = relativeSegment.StartsWith('/') ? relativeSegment : "/" + relativeSegment;
        builder.Path = cleanPath + cleanSeg;
        uri = builder.Uri;
        return true;
    }

    private static bool IsLoopbackHost(Uri uri)
    {
        if (uri.IsLoopback)
            return true;
        string host = uri.Host;
        return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(host, "127.0.0.1", StringComparison.Ordinal) ||
               string.Equals(host, "::1", StringComparison.Ordinal) ||
               string.Equals(host, "[::1]", StringComparison.Ordinal);
    }

    /// <summary>
    /// Resolves the Gemini thinking token budget according to user config ("no", "auto", "yes")
    /// and prompt complexity in dynamic ("auto") mode.
    /// </summary>
    internal static int ResolveThinkingBudget(AppConfig cfg, string? userPrompt, string? verbosityOverride = null)
    {
        string mode = (cfg.AiThinkingMode ?? "auto").Trim().ToLowerInvariant();
        string effectiveVerbosity = string.IsNullOrWhiteSpace(verbosityOverride) ? cfg.AiVerbosity : verbosityOverride;
        int activeBudget = string.Equals(effectiveVerbosity?.Trim(), "detailed", StringComparison.OrdinalIgnoreCase) ? 1024 : 512;
        return mode switch
        {
            "no" => 0,
            "yes" => activeBudget,
            _ => IsComplexPrompt(userPrompt) ? activeBudget : 0
        };
    }

    internal static bool IsComplexPrompt(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return false;

        string p = prompt.Trim();
        if (p.Length >= 95)
            return true;

        int qMarks = 0;
        foreach (char c in p)
        {
            if (c == '?') qMarks++;
        }
        if (qMarks >= 2)
            return true;

        return ContainsAny(p,
            "compara", "estrategia", "recomienda", "optimiza", "planifica", "calcula",
            "por qué", "por que", "explica", "analiza", "ventajas", "desventajas",
            "mejor build", "configuración", "compare", "strategy", "recommend",
            "optimize", "plan", "explain", "analyze", "why");
    }

    internal static bool SupportsGeminiThinking(string model)
    {
        string m = (model ?? "").Trim().ToLowerInvariant();
        return m.Contains("2.5") || m.Contains("flash-lite-latest") || m.Contains("flash-latest") || m.Contains("pro-latest") || m.Contains("gemini-3");
    }

    internal static int GetVerbosityMaxTokens(AppConfig cfg, string? verbosityOverride = null) =>
        (string.IsNullOrWhiteSpace(verbosityOverride) ? cfg.AiVerbosity ?? "normal" : verbosityOverride).Trim().ToLowerInvariant() switch
        {
            "brief" => 320,
            "detailed" => 1100,
            _ => 600
        };

    internal static Dictionary<string, object> BuildGeminiGenerationConfig(
        AppConfig cfg,
        string model,
        int thinkingBudget,
        bool includeThinking = true,
        int? maxTokensOverride = null)
    {
        int baseMax = maxTokensOverride ?? GetVerbosityMaxTokens(cfg);
        var gen = new Dictionary<string, object>
        {
            ["temperature"] = 0.6,
            ["maxOutputTokens"] = thinkingBudget > 0 ? Math.Max(baseMax, thinkingBudget + 400) : baseMax
        };

        if (includeThinking && SupportsGeminiThinking(model))
        {
            string m = (model ?? "").Trim().ToLowerInvariant();
            bool isFlashLite = m.Contains("flash-lite");
            bool isPro = m.Contains("-pro") || m.Contains("pro-latest");
            bool isGemini3 = m.Contains("gemini-3");

            // Flash-Lite has thinking OFF by default and rejects explicit thinkingBudget=0 with HTTP 400.
            // Pro requires thinkingBudget >= 128 (omitting it lets Pro think up to 32k tokens and time out).
            // Standard 2.5-flash and gemini-flash-latest have thinking ON by default unless thinkingBudget=0 is sent.
            if (thinkingBudget > 0)
            {
                gen["thinkingConfig"] = new { thinkingBudget };
            }
            else if (isPro)
            {
                gen["thinkingConfig"] = new { thinkingBudget = 128 };
                gen["maxOutputTokens"] = Math.Max(baseMax, 640);
            }
            else if (!isFlashLite && !isGemini3 && (m.Contains("2.5-flash") || m.Contains("flash-latest")))
            {
                gen["thinkingConfig"] = new { thinkingBudget = 0 };
            }
        }

        return gen;
    }

    internal static string? ExtractGeminiReplyText(JsonElement root, bool preserveWhitespace = false)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("candidates", out var cands) ||
            cands.ValueKind != JsonValueKind.Array ||
            cands.GetArrayLength() == 0 ||
            cands[0].ValueKind != JsonValueKind.Object ||
            !cands[0].TryGetProperty("content", out var cObj) ||
            cObj.ValueKind != JsonValueKind.Object ||
            !cObj.TryGetProperty("parts", out var parts) ||
            parts.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? single = null;
        StringBuilder? sb = null;
        foreach (var part in parts.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object ||
                !part.TryGetProperty("text", out var txtProp) ||
                txtProp.ValueKind != JsonValueKind.String)
                continue;

            bool isThought = part.TryGetProperty("thought", out var thProp) && thProp.ValueKind == JsonValueKind.True;
            if (isThought)
                continue;

            string raw = txtProp.GetString() ?? "";
            if (string.IsNullOrEmpty(raw))
                continue;

            if (sb is not null)
            {
                sb.Append(raw);
            }
            else if (single is null)
            {
                single = raw;
            }
            else
            {
                sb = new StringBuilder(single.Length + raw.Length);
                sb.Append(single);
                sb.Append(raw);
            }
        }

        if (single is null)
            return null;

        string joined = sb is not null ? sb.ToString() : single;
        if (preserveWhitespace)
            return joined;
        string trimmed = joined.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}
