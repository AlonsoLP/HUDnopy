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
        "[ACTION", "[QUERY", "[PROPOSE", "[PROPOSAL", "[WAKE", "[IGNORE", "[SILENCE", "[CALLSIGN"
    ];

    private readonly StringBuilder _buffer = new();
    private bool _suppressed;
    private bool _inThinkBlock;
    private bool _sawFirstToken;
    private int _sentenceCount;

    public bool SpokeAnySentence => _sentenceCount > 0;

    public void Reset()
    {
        _buffer.Clear();
        _suppressed = false;
        _inThinkBlock = false;
        _sawFirstToken = false;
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

        // Filter out <think>...</think> reasoning blocks incrementally across SSE chunk boundaries.
        if (_inThinkBlock)
        {
            int endIdx = current.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
            if (endIdx < 0)
            {
                if (current.Length > 8)
                    _buffer.Remove(0, current.Length - 8);
                return;
            }
            _buffer.Remove(0, endIdx + "</think>".Length);
            _inThinkBlock = false;
            current = _buffer.ToString();
            if (string.IsNullOrEmpty(current))
                return;
        }

        if (current.Contains("<think", StringComparison.OrdinalIgnoreCase))
        {
            while (true)
            {
                int startIdx = current.IndexOf("<think", StringComparison.OrdinalIgnoreCase);
                if (startIdx < 0)
                    break;
                int openClose = current.IndexOf('>', startIdx + 6);
                if (openClose < 0)
                    break;
                int closeIdx = current.IndexOf("</think>", openClose + 1, StringComparison.OrdinalIgnoreCase);
                if (closeIdx >= 0)
                {
                    _buffer.Remove(startIdx, (closeIdx + "</think>".Length) - startIdx);
                    current = _buffer.ToString();
                    continue;
                }

                // Unclosed <think> started mid-stream: flush any prose before it and wait for </think>.
                string proseBeforeThink = AiTextUtilities.StripInternalTags(current[..startIdx]);
                if (!string.IsNullOrWhiteSpace(proseBeforeThink))
                    EmitSentence(proseBeforeThink);
                _buffer.Clear();
                string tailAfterThink = current[(openClose + 1)..];
                if (tailAfterThink.Length > 8)
                    tailAfterThink = tailAfterThink[^8..];
                _buffer.Append(tailAfterThink);
                _inThinkBlock = true;
                return;
            }
        }

        // Strip any completed [[ACTION:...]], [[PROPOSE_CONFIG|...]], [[PROPOSAL_*]], [[WAKE]], or [[SILENCE]]/[[IGNORE]] tags in-flight.
        if (current.Contains('[') && current.Contains(']') &&
            (current.Contains("ACTION", StringComparison.OrdinalIgnoreCase) ||
             current.Contains("PROPOSE_CONFIG", StringComparison.OrdinalIgnoreCase) ||
             current.Contains("PROPOSAL_", StringComparison.OrdinalIgnoreCase) ||
             current.Contains("WAKE", StringComparison.OrdinalIgnoreCase) ||
             current.Contains("IGNORE", StringComparison.OrdinalIgnoreCase) ||
             current.Contains("SILENCE", StringComparison.OrdinalIgnoreCase)))
        {
            string cleaned = AiTextUtilities.ControlTagRegex().Replace(
                AiTextUtilities.WakeTagRegex().Replace(
                    AiTextUtilities.ProposalActionTagRegex().Replace(
                        AiTextUtilities.ProposeConfigTagRegex().Replace(
                            AiTextUtilities.ActionTagRegex().Replace(current, ""),
                            ""),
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

        // Wait only if a leading '[' or '<' could be the start of an internal control/query/think tag.
        if (trimmedStart.StartsWith('<') &&
            trimmedStart.Length < 8 &&
            "<think>".StartsWith(trimmedStart, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (trimmedStart.StartsWith('[') &&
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

        int queryIdx = FindQueryTagStart(current);
        if (queryIdx >= 0)
        {
            string beforeQuery = AiTextUtilities.StripInternalTags(current[..queryIdx]);
            if (!string.IsNullOrWhiteSpace(beforeQuery))
                EmitSentence(beforeQuery);
            _buffer.Clear();
            _suppressed = true;
            return;
        }

        // Emit completed sentences as soon as a sentence terminator arrives, holding back potential unclosed internal '[' or '<think' tags.
        string buf = current;
        while (true)
        {
            int holdIdx = FindHoldbackIndex(buf);
            string searchable = holdIdx >= 0 ? buf[..holdIdx] : buf;
            int splitIdx = FindSentenceSplitIndex(searchable);
            if (splitIdx < 0)
                break;

            string sentence = AiTextUtilities.StripInternalTags(buf[..(splitIdx + 1)]);
            _buffer.Remove(0, splitIdx + 1);
            if (!string.IsNullOrWhiteSpace(sentence))
                EmitSentence(sentence);
            buf = _buffer.ToString();
        }
    }

    private static int FindQueryTagStart(string text)
    {
        int idx = 0;
        while ((idx = text.IndexOf('[', idx)) >= 0)
        {
            int after = idx + 1;
            if (after < text.Length && text[after] == '[')
                after++;
            while (after < text.Length && char.IsWhiteSpace(text[after]))
                after++;
            if (text.AsSpan(after).StartsWith("QUERY", StringComparison.OrdinalIgnoreCase))
            {
                int sep = after + 5;
                if (sep < text.Length && text[sep] is ':' or '|' or ' ')
                    return idx;
            }
            idx++;
        }
        return -1;
    }

    private static int FindHoldbackIndex(string text)
    {
        int bracketIdx = FindPotentialInternalTagStart(text);
        int thinkHold = -1;
        int lastLt = text.LastIndexOf('<');
        if (lastLt >= 0 && text.Length - lastLt <= 7 &&
            "<think>".StartsWith(text.AsSpan(lastLt), StringComparison.OrdinalIgnoreCase))
        {
            thinkHold = lastLt;
        }

        if (bracketIdx < 0) return thinkHold;
        if (thinkHold < 0) return bracketIdx;
        return Math.Min(bracketIdx, thinkHold);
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
        if (_suppressed || _inThinkBlock)
        {
            _buffer.Clear();
            return;
        }

        string rem = _buffer.ToString();
        _buffer.Clear();
        rem = AiTextUtilities.StripInternalTags(rem);
        if (!string.IsNullOrWhiteSpace(rem))
            EmitSentence(rem);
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
