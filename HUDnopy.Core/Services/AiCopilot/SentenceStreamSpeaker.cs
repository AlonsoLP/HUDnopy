// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/AiCopilot/SentenceStreamSpeaker.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Streaming sentence buffer that strips COVAS internal tags and dispatches
//              completed sentences incrementally to TTS and UI callbacks.
// -----------------------------------------------------------------------------

using System;
using System.Text;

namespace HUDnopy.Services.AiCopilot;

/// <summary>
/// Buffers streamed LLM tokens and dispatches each completed sentence immediately to TTS
/// while skipping control/query/action tags ([[QUERY]], [[ACTION]], [[IGNORE]], [[SILENCE]]).
/// </summary>
internal sealed class SentenceStreamSpeaker(
    AlertSpeechService speechService,
    string language,
    bool speakEnabled,
    Action<string>? onTextChunk = null,
    Action? onFirstToken = null)
{
    private static readonly string[] InternalTagPrefixes =
    [
        "[ACTION", "[QUERY", "[PROPOSE", "[PROPOSAL", "[WAKE", "[IGNORE", "[SILENCE"
    ];

    private readonly StringBuilder _buffer = new();
    private bool _suppressed;
    private bool _sawFirstToken;
    private int _sentenceCount;

    public bool SpokeAnySentence => _sentenceCount > 0;

    public void Reset()
    {
        _buffer.Clear();
        _suppressed = false;
    }

    public void Append(string chunk)
    {
        if (!_sawFirstToken && !string.IsNullOrEmpty(chunk))
        {
            _sawFirstToken = true;
            onFirstToken?.Invoke();
        }
        if (_suppressed || string.IsNullOrEmpty(chunk))
            return;

        _buffer.Append(chunk);
        string current = _buffer.ToString();

        // Strip any completed [[ACTION:...]], [[PROPOSE_CONFIG|...]], [[PROPOSAL_*]], or [[WAKE]] tags in-flight so prose still streams and speaks cleanly
        if (current.Contains("ACTION", StringComparison.OrdinalIgnoreCase) ||
            current.Contains("PROPOSE_CONFIG", StringComparison.OrdinalIgnoreCase) ||
            current.Contains("PROPOSAL_", StringComparison.OrdinalIgnoreCase) ||
            current.Contains("WAKE", StringComparison.OrdinalIgnoreCase))
        {
            string cleaned = AiTextUtilities.WakeTagRegex().Replace(
                AiTextUtilities.ProposalActionTagRegex().Replace(
                    AiTextUtilities.ProposeConfigTagRegex().Replace(
                        AiTextUtilities.ActionTagRegex().Replace(current, ""),
                        ""),
                    ""),
                "");
            if (!string.Equals(cleaned, current, StringComparison.Ordinal))
            {
                _buffer.Clear();
                _buffer.Append(cleaned);
                current = cleaned;
            }
        }

        string trimmedStart = current.TrimStart();

        // Wait only if a leading '[' could be the start of a known internal control/query tag
        if (trimmedStart.StartsWith("[", StringComparison.Ordinal) &&
            trimmedStart.Length < 12 &&
            FindPotentialInternalTagStart(trimmedStart) == 0)
        {
            return;
        }

        if (trimmedStart.StartsWith("[[QUERY", StringComparison.OrdinalIgnoreCase) ||
            trimmedStart.StartsWith("[QUERY", StringComparison.OrdinalIgnoreCase) ||
            trimmedStart.StartsWith("[[IGNORE", StringComparison.OrdinalIgnoreCase) ||
            trimmedStart.StartsWith("[IGNORE", StringComparison.OrdinalIgnoreCase) ||
            trimmedStart.StartsWith("[[SILENCE", StringComparison.OrdinalIgnoreCase) ||
            trimmedStart.StartsWith("[SILENCE", StringComparison.OrdinalIgnoreCase))
        {
            _suppressed = true;
            _buffer.Clear();
            return;
        }

        int queryIdx = current.IndexOf("[[QUERY", StringComparison.OrdinalIgnoreCase);
        if (queryIdx < 0)
            queryIdx = current.IndexOf("[QUERY:", StringComparison.OrdinalIgnoreCase);
        if (queryIdx >= 0)
        {
            string beforeQuery = AiTextUtilities.StripInternalTags(current[..queryIdx]);
            if (!string.IsNullOrWhiteSpace(beforeQuery))
                EmitSentence(beforeQuery);
            _buffer.Clear();
            _suppressed = true;
            return;
        }

        // Emit completed sentences as soon as a sentence terminator arrives, holding back only potential unclosed internal '[' tags
        while (true)
        {
            string buf = _buffer.ToString();
            int openBracketIdx = FindPotentialInternalTagStart(buf);
            string searchable = openBracketIdx >= 0 ? buf[..openBracketIdx] : buf;
            int splitIdx = FindSentenceSplitIndex(searchable);
            if (splitIdx < 0)
                break;

            string sentence = AiTextUtilities.StripInternalTags(buf[..(splitIdx + 1)]);
            _buffer.Remove(0, splitIdx + 1);
            if (!string.IsNullOrWhiteSpace(sentence))
                EmitSentence(sentence);
        }
    }

    private static int FindPotentialInternalTagStart(string text)
    {
        int idx = 0;
        while (idx < text.Length)
        {
            int open = text.IndexOf('[', idx);
            if (open < 0)
                return -1;

            int after = open + 1;
            bool doubleOpen = after < text.Length && text[after] == '[';
            if (doubleOpen)
                after++;
            while (after < text.Length && char.IsWhiteSpace(text[after]))
                after++;

            if (after >= text.Length)
                return open;

            ReadOnlySpan<char> tail = text.AsSpan(after);
            bool matchesPrefix = false;
            foreach (string prefix in InternalTagPrefixes)
            {
                ReadOnlySpan<char> tagName = prefix.AsSpan(1);
                if (tail.Length < tagName.Length)
                {
                    if (tagName.StartsWith(tail, StringComparison.OrdinalIgnoreCase))
                    {
                        matchesPrefix = true;
                        break;
                    }
                }
                else if (tail.StartsWith(tagName, StringComparison.OrdinalIgnoreCase))
                {
                    matchesPrefix = true;
                    break;
                }
            }

            if (matchesPrefix)
            {
                if (doubleOpen)
                {
                    int closeDouble = text.IndexOf("]]", after, StringComparison.Ordinal);
                    if (closeDouble < 0)
                        return open;
                    idx = closeDouble + 2;
                    continue;
                }
                int closeSingle = text.IndexOf(']', after);
                if (closeSingle < 0)
                    return open;
                idx = closeSingle + 1;
                continue;
            }

            idx = open + 1;
        }
        return -1;
    }

    public void FlushRemaining()
    {
        if (_suppressed)
            return;

        string rem = _buffer.ToString();
        _buffer.Clear();
        rem = AiTextUtilities.StripInternalTags(rem);
        if (!string.IsNullOrWhiteSpace(rem) &&
            !rem.Contains("[[IGNORE]]", StringComparison.OrdinalIgnoreCase) &&
            !rem.Contains("[[SILENCE]]", StringComparison.OrdinalIgnoreCase))
        {
            EmitSentence(rem);
        }
    }

    private void EmitSentence(string sentence)
    {
        onTextChunk?.Invoke(_sentenceCount == 0 ? sentence : " " + sentence);
        if (speakEnabled)
        {
            string normalized = AiTextUtilities.NormalizeTextForSpeech(sentence, language);
            if (!string.IsNullOrWhiteSpace(normalized))
                speechService.SpeakStreamSentence(normalized, interruptPrevious: _sentenceCount == 0);
        }
        _sentenceCount++;
    }

    private static int FindSentenceSplitIndex(string text)
    {
        if (text.Length < 18)
            return -1;

        for (int i = 15; i < text.Length - 1; i++)
        {
            char c = text[i];
            if (c is '.' or '!' or '?' or '\n')
            {
                char next = text[i + 1];
                // Avoid splitting decimal numbers like 98.5 or abbreviations
                if (c == '.' && char.IsDigit(next))
                    continue;
                if (c == '\n' || char.IsWhiteSpace(next))
                    return i;
            }
        }
        return -1;
    }
}
