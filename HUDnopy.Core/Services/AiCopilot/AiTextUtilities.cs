// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/AiCopilot/AiTextUtilities.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Shared compiled regexes, speech normalization, fuzzy wake-word/voice matching,
//              endpoint URI validation, and Gemini thinking/payload utilities for COVAS.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HUDnopy.Models;

namespace HUDnopy.Services.AiCopilot;

/// <summary>
/// Stateless text processing, regex matching, speech normalization, URI validation,
/// and Gemini generation helpers shared across the COVAS copilot collaborators.
/// </summary>
internal static partial class AiTextUtilities
{
    [GeneratedRegex(@"(?:\[\[\s*QUERY\s*[:|][^\]]*\]\]|(?<!\[)\[\s*QUERY\s*[:|][^\]]*\](?!\]))", RegexOptions.IgnoreCase)]
    internal static partial Regex QueryTagRegex();

    [GeneratedRegex(@"(?:\[\[\s*ACTION\s*[:|][^\]]*\]\]|(?<!\[)\[\s*ACTION\s*[:|][^\]]*\](?!\]))", RegexOptions.IgnoreCase)]
    internal static partial Regex ActionTagRegex();

    [GeneratedRegex(@"(?:\[\[\s*PROPOSE_CONFIG\s*[:|][^\]]*\]\]|(?<!\[)\[\s*PROPOSE_CONFIG\s*[:|][^\]]*\](?!\]))", RegexOptions.IgnoreCase)]
    internal static partial Regex ProposeConfigTagRegex();

    [GeneratedRegex(@"\[{1,2}\s*PROPOSE_CONFIG\s*[:|]\s*([^|:\]]+)\s*\|\s*([^|\]]*)\s*\|\s*([^\]]+)\s*\]{1,2}", RegexOptions.IgnoreCase)]
    internal static partial Regex ProposeConfigCaptureRegex();

    [GeneratedRegex(@"\[{1,2}\s*ACTION\s*[:|]\s*([A-Z_]+)\s*[:|]\s*([^\]]+?)\s*\]{1,2}", RegexOptions.IgnoreCase)]
    internal static partial Regex ActionCaptureRegex();

    [GeneratedRegex(@"\[{1,2}\s*QUERY\s*[:|]\s*([A-Z_]+)(?:\s*[:|]\s*([^\]]*?))?\s*\]{1,2}", RegexOptions.IgnoreCase)]
    internal static partial Regex QueryCaptureRegex();

    [GeneratedRegex(@"(?:\[\[\s*(PROPOSAL_(?:CONFIRM_ALL|CONFIRM|DISMISS_ALL|DISMISS))\s*\]\]|(?<!\[)\[\s*(PROPOSAL_(?:CONFIRM_ALL|CONFIRM|DISMISS_ALL|DISMISS))\s*\](?!\]))", RegexOptions.IgnoreCase)]
    internal static partial Regex ProposalActionTagRegex();

    [GeneratedRegex(@"(?:\[\[\s*WAKE\s*\]\]|(?<!\[)\[\s*WAKE\s*\](?!\]))", RegexOptions.IgnoreCase)]
    internal static partial Regex WakeTagRegex();

    [GeneratedRegex(@"\s{2,}")]
    internal static partial Regex MultiWhitespaceRegex();

    [GeneratedRegex(@"-?\d+(?:\.\d+)?")]
    internal static partial Regex FlexibleNumberRegex();

    [GeneratedRegex(@"[*_`#]+")]
    private static partial Regex RxSpeechMarkdown();

    [GeneratedRegex(@"[⚡🛰📝⚠🔍✨📖🧹⏹➤•·—|]")]
    private static partial Regex RxSpeechSymbols();

    [GeneratedRegex(@"(?<!(?:LAT|LON)\s+-?\d+)(?<=\d),(?=\d{3}(?!\d))|(?<=\d)\.(?=\d{3}(?:\.\d{3})+(?!\d))|(?<=\d(?:\.\d{3})+)\.(?=\d{3}(?!\d))", RegexOptions.IgnoreCase)]
    private static partial Regex RxSpeechThousandsSep();

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)\s*/\s*(\d+(?:[.,]\d+)?)\s*t\b", RegexOptions.IgnoreCase)]
    private static partial Regex RxSpeechFractionTons();

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)\s*CR\b", RegexOptions.IgnoreCase)]
    private static partial Regex RxSpeechCredits();

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)\s*CR/h\b", RegexOptions.IgnoreCase)]
    private static partial Regex RxSpeechCreditsPerHour();

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)\s*t\b", RegexOptions.IgnoreCase)]
    private static partial Regex RxSpeechTons();

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)\s*(?:AL|LY)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RxSpeechLightYears();

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)\s*LS\b", RegexOptions.IgnoreCase)]
    private static partial Regex RxSpeechLightSeconds();

    [GeneratedRegex(@"\bCMDR\b", RegexOptions.IgnoreCase)]
    private static partial Regex RxSpeechCmdr();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex RxSpeechMultiSpace();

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

    internal static string StripInternalTags(string rawReply)
    {
        if (string.IsNullOrEmpty(rawReply))
            return "";
        string noQuery = QueryTagRegex().Replace(rawReply, "");
        string noAction = ActionTagRegex().Replace(noQuery, "");
        string noProposal = ProposeConfigTagRegex().Replace(noAction, "");
        string noProposalAction = ProposalActionTagRegex().Replace(noProposal, "");
        return WakeTagRegex().Replace(noProposalAction, "").Trim();
    }

    internal static string NormalizeTextForSpeech(string text, string language)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";

        bool isEs = language.StartsWith("es", StringComparison.OrdinalIgnoreCase);
        bool isFr = language.StartsWith("fr", StringComparison.OrdinalIgnoreCase);
        bool isDe = language.StartsWith("de", StringComparison.OrdinalIgnoreCase);
        bool isRu = language.StartsWith("ru", StringComparison.OrdinalIgnoreCase);
        bool isPt = language.StartsWith("pt", StringComparison.OrdinalIgnoreCase);

        string creditsWord = isEs || isPt ? "créditos" : isFr ? "crédits" : isDe ? "Credits" : isRu ? "кредитов" : "credits";
        string perHourWord = isEs || isPt ? "por hora" : isFr ? "par heure" : isDe ? "pro Stunde" : isRu ? "в час" : "per hour";
        string tonsWord = isEs || isPt ? "toneladas" : isFr ? "tonnes" : isDe ? "Tonnen" : isRu ? "тонн" : "tons";
        string lyWord = isEs ? "años luz" : isPt ? "anos-luz" : isFr ? "années-lumière" : isDe ? "Lichtjahre" : isRu ? "световых лет" : "light years";
        string lsWord = isEs ? "segundos luz" : isPt ? "segundos-luz" : isFr ? "secondes-lumière" : isDe ? "Lichtsekunden" : isRu ? "световых секунд" : "light seconds";
        string ofWord = isEs || isPt || isFr ? "de" : isDe ? "von" : isRu ? "из" : "of";
        string cmdrWord = isEs || isPt ? "Comandante" : isFr ? "Commandant" : isDe ? "Kommandant" : isRu ? "Командир" : "Commander";

        string s = text;
        s = RxSpeechMarkdown().Replace(s, "");
        s = RxSpeechSymbols().Replace(s, " ");
        s = RxSpeechThousandsSep().Replace(s, "");
        s = RxSpeechFractionTons().Replace(s, $"$1 {ofWord} $2 {tonsWord}");
        s = RxSpeechCreditsPerHour().Replace(s, $"$1 {creditsWord} {perHourWord}");
        s = RxSpeechCredits().Replace(s, $"$1 {creditsWord}");
        s = RxSpeechTons().Replace(s, $"$1 {tonsWord}");
        s = RxSpeechLightYears().Replace(s, $"$1 {lyWord}");
        s = RxSpeechLightSeconds().Replace(s, $"$1 {lsWord}");
        s = RxSpeechCmdr().Replace(s, cmdrWord);
        s = RxSpeechMultiSpace().Replace(s, " ").Trim();
        return s;
    }

    internal static string Truncate(string s, int max) =>
        string.IsNullOrWhiteSpace(s) ? "" : (s.Length <= max ? s : s[..max] + "...");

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

    internal static string NormalizePhonetic(string text)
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

    internal static bool ContainsWakeWord(string transcript, string wakeWord)
    {
        if (string.IsNullOrWhiteSpace(transcript) || string.IsNullOrWhiteSpace(wakeWord))
            return false;
        string normText = NormalizeVoiceMatchText(transcript, null);
        string normWake = NormalizeVoiceMatchText(wakeWord, null);
        if (string.IsNullOrWhiteSpace(normWake))
            return false;
        if (normText.Contains(normWake, StringComparison.Ordinal))
            return true;

        // Phonetic normalization + edit-distance <= 1 fallback for STT variants (e.g. Whisper transcribing "COVAS" as "cobas", "kovas", "copas")
        string phonWake = NormalizePhonetic(normWake);
        if (string.IsNullOrWhiteSpace(phonWake))
            return false;
        string phonText = NormalizePhonetic(normText);
        if (phonText.Contains(phonWake, StringComparison.Ordinal))
            return true;

        if (phonWake.Length >= 4)
        {
            foreach (string token in phonText.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (Math.Abs(token.Length - phonWake.Length) <= 1 && ComputeLevenshteinDistance(token, phonWake) <= 1)
                    return true;
            }
        }
        return false;
    }

    internal static bool IsSilenceVoiceCommand(string text)
    {
        string lower = NormalizeVoiceMatchText(text, null);
        return lower is "silencio" or "callate" or "para" or "detente"
            or "stop" or "silence" or "shut up" or "quiet"
            or "tais toi" or "arrete" or "chut"
            or "ruhe" or "stopp" or "halt" or "still"
            or "cala" or "pare"
            or "тихо" or "стоп" or "молчи"
            || lower.EndsWith(" silencio", StringComparison.Ordinal)
            || lower.EndsWith(" callate", StringComparison.Ordinal)
            || lower.EndsWith(" stop", StringComparison.Ordinal)
            || lower.EndsWith(" silence", StringComparison.Ordinal)
            || lower.EndsWith(" ruhe", StringComparison.Ordinal)
            || lower.EndsWith(" стоп", StringComparison.Ordinal);
    }

    internal static bool IsRepeatVoiceCommand(string text, string? wakeWord)
    {
        string lower = NormalizeVoiceMatchText(text, wakeWord);
        return lower is "repite" or "repitelo" or "repite eso" or "que dijiste"
            or "repeat" or "repeat that" or "say again" or "say that again"
            or "repete" or "repete ca"
            or "wiederhole" or "wiederhole das"
            or "repita" or "repita isso"
            or "повтори" or "повтори это";
    }

    internal static bool IsScreenVisionPrompt(string text, string? wakeWord)
    {
        string lower = NormalizeVoiceMatchText(text, wakeWord);
        return lower.Contains("mira mi pantalla", StringComparison.Ordinal)
            || lower.Contains("mira la pantalla", StringComparison.Ordinal)
            || lower.Contains("analiza la pantalla", StringComparison.Ordinal)
            || lower.Contains("analiza mi pantalla", StringComparison.Ordinal)
            || lower.Contains("que ves en pantalla", StringComparison.Ordinal)
            || lower.Contains("que hay en pantalla", StringComparison.Ordinal)
            || lower.Contains("look at my screen", StringComparison.Ordinal)
            || lower.Contains("analyze my screen", StringComparison.Ordinal)
            || lower.Contains("whats on my screen", StringComparison.Ordinal)
            || lower.Contains("what s on my screen", StringComparison.Ordinal)
            || lower.Contains("what is on my screen", StringComparison.Ordinal);
    }

    internal static bool ContainsAny(string text, params string[] terms)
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
        out string error)
    {
        uri = null;
        error = "";
        string trimmed = (baseUrl ?? "").Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? baseUri) ||
            (!string.Equals(baseUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            error = "URL de endpoint inválida (usa http:// o https://).";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(apiKey) &&
            string.Equals(baseUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !IsLoopbackHost(baseUri))
        {
            error = "Por seguridad, no se permite enviar una API Key por HTTP sin cifrar a hosts remotos (usa HTTPS).";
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
    internal static int ResolveThinkingBudget(AppConfig cfg, string? userPrompt)
    {
        string mode = (cfg.AiThinkingMode ?? "auto").Trim().ToLowerInvariant();
        int activeBudget = string.Equals(cfg.AiVerbosity, "detailed", StringComparison.OrdinalIgnoreCase) ? 1024 : 512;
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

    internal static int GetVerbosityMaxTokens(AppConfig cfg) =>
        (cfg.AiVerbosity ?? "normal").Trim().ToLowerInvariant() switch
        {
            "brief" => 320,
            "detailed" => 1100,
            _ => 600
        };

    internal static Dictionary<string, object> BuildGeminiGenerationConfig(AppConfig cfg, string model, int thinkingBudget, bool includeThinking = true)
    {
        int baseMax = GetVerbosityMaxTokens(cfg);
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

        var sb = new StringBuilder();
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
            string text = preserveWhitespace ? raw : raw.Trim();
            if (!string.IsNullOrEmpty(text))
                sb.Append(text);
        }

        if (sb.Length == 0)
            return null;

        string joined = sb.ToString();
        return preserveWhitespace ? joined : joined.Trim();
    }
}
