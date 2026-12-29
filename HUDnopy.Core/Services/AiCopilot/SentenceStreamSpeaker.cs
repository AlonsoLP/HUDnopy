// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/AiCopilot/SentenceStreamSpeaker.cs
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
    Action? onFirstToken = null,
    Func<string, string>? speechSanitizer = null,
    bool hasPriorUiChunk = false)
{
    private static readonly string[] InternalTagPrefixes =
    [
        "[ACTION", "[QUERY", "[PROPOSE", "[PROPOSAL", "[WAKE", "[IGNORE", "[SILENCE", "[CALLSIGN"
    ];

    private readonly StringBuilder _buffer = new();
    private bool _suppressed;
    private bool _inThinkBlock;
    private string _activeThinkCloseTag = "</think>";
    private bool _sawFirstToken;
    private int _uiChunkCount = hasPriorUiChunk ? 1 : 0;
    private int _spokenSentenceCount;
    private bool _bufferMayHaveTag;

    public bool SpokeAnySentence => _spokenSentenceCount > 0;
    public bool HasEmittedUiChunk => _uiChunkCount > 0;

    public void Reset()
    {
        _buffer.Clear();
        _suppressed = false;
        _inThinkBlock = false;
        _activeThinkCloseTag = "</think>";
        _sawFirstToken = false;
        _uiChunkCount = hasPriorUiChunk ? 1 : 0;
        _spokenSentenceCount = 0;
        _bufferMayHaveTag = false;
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
        if (!speakEnabled && onTextChunk is null)
            return;

        // Filter out <think>...</think> and <thinking>...</thinking> reasoning blocks incrementally across SSE chunks.
        if (_inThinkBlock)
        {
            _buffer.Append(chunk);
            if (!chunk.Contains('>') && !chunk.Contains('/') && !chunk.Contains('<'))
            {
                int keepTail = Math.Max(8, _activeThinkCloseTag.Length - 1);
                if (_buffer.Length > keepTail)
                    _buffer.Remove(0, _buffer.Length - keepTail);
                return;
            }
            string thinkCur = _buffer.ToString();
            int endIdx = thinkCur.IndexOf(_activeThinkCloseTag, StringComparison.OrdinalIgnoreCase);
            if (endIdx < 0)
            {
                int keepTail = Math.Max(8, _activeThinkCloseTag.Length - 1);
                if (thinkCur.Length > keepTail)
                    _buffer.Remove(0, thinkCur.Length - keepTail);
                return;
            }
            _buffer.Remove(0, endIdx + _activeThinkCloseTag.Length);
            _inThinkBlock = false;
            if (_buffer.Length == 0)
            {
                _bufferMayHaveTag = false;
                return;
            }
            _bufferMayHaveTag = true;
        }
        else
        {
            _buffer.Append(chunk);
            if (!_bufferMayHaveTag && (chunk.Contains('[') || chunk.Contains('<')))
                _bufferMayHaveTag = true;
            if (!_bufferMayHaveTag && _buffer.Length < 18)
                return;
        }

        string current = _buffer.ToString();

        if (current.Contains("<think", StringComparison.OrdinalIgnoreCase))
        {
            int searchFrom = 0;
            while (searchFrom < current.Length)
            {
                int startIdx = current.IndexOf("<think", searchFrom, StringComparison.OrdinalIgnoreCase);
                if (startIdx < 0)
                    break;

                int tagNameEnd = startIdx + 6;
                string closeTag;
                int attrStart;
                if (tagNameEnd >= current.Length)
                    break;

                if (current.AsSpan(tagNameEnd).StartsWith("ing", StringComparison.OrdinalIgnoreCase))
                {
                    if (tagNameEnd + 3 >= current.Length)
                        break;
                    char delim = current[tagNameEnd + 3];
                    if (delim != '>' && !char.IsWhiteSpace(delim))
                    {
                        searchFrom = tagNameEnd + 3;
                        continue;
                    }
                    closeTag = "</thinking>";
                    attrStart = tagNameEnd + 3;
                }
                else
                {
                    char delim = current[tagNameEnd];
                    if (delim == '>' || char.IsWhiteSpace(delim))
                    {
                        closeTag = "</think>";
                        attrStart = tagNameEnd;
                    }
                    else if ("ing".StartsWith(current.AsSpan(tagNameEnd), StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                    else
                    {
                        searchFrom = tagNameEnd;
                        continue;
                    }
                }

                int openClose = current.IndexOf('>', attrStart);
                if (openClose < 0)
                    break;
                int closeIdx = current.IndexOf(closeTag, openClose + 1, StringComparison.OrdinalIgnoreCase);
                if (closeIdx >= 0)
                {
                    _buffer.Remove(startIdx, (closeIdx + closeTag.Length) - startIdx);
                    current = _buffer.ToString();
                    searchFrom = Math.Min(startIdx, current.Length);
                    continue;
                }

                // Unclosed <think>/<thinking> started mid-stream: flush any prose before it and wait for closing tag.
                string proseBeforeThink = AiTextUtilities.StripInternalTags(current[..startIdx]);
                if (!string.IsNullOrWhiteSpace(proseBeforeThink))
                    EmitSentence(proseBeforeThink);
                _buffer.Clear();
                string tailAfterThink = current[(openClose + 1)..];
                int keepTail = Math.Max(8, closeTag.Length - 1);
                if (tailAfterThink.Length > keepTail)
                    tailAfterThink = tailAfterThink[^keepTail..];
                _buffer.Append(tailAfterThink);
                _activeThinkCloseTag = closeTag;
                _inThinkBlock = true;
                return;
            }
        }

        // Check leading suppression BEFORE in-flight stripping so [[IGNORE]]/[[SILENCE]] suppress trailing prose too.
        string trimmedStart = current.TrimStart();
        if (IsLeadingSuppressedTag(trimmedStart))
        {
            _suppressed = true;
            _buffer.Clear();
            return;
        }

        // Wait only if a leading '[' or '<' could still become an internal control/query/think tag.
        int thinkHoldAtStart = FindUnclosedThinkStart(trimmedStart);
        if (thinkHoldAtStart == 0)
            return;
        int potentialOpen = FindPotentialInternalTagStart(current);
        if (trimmedStart.StartsWith('[') &&
            trimmedStart.Length < 14 &&
            FindPotentialInternalTagStart(trimmedStart) == 0)
        {
            return;
        }

        // Strip completed internal tags strictly BEFORE any unclosed tag prefix so ']' inside '[[' or split ']]' never leaks.
        bool rescanned = false;
        if (potentialOpen != 0)
        {
            string stripTarget = potentialOpen > 0 ? current[..potentialOpen] : current;
            if (stripTarget.Contains('[') && stripTarget.Contains(']'))
            {
                string cleaned = stripTarget;
                if (cleaned.Contains("ACTION", StringComparison.OrdinalIgnoreCase))
                    cleaned = AiTextUtilities.ActionTagRegex().Replace(cleaned, "");
                if (cleaned.Contains("PROPOSE_CONFIG", StringComparison.OrdinalIgnoreCase))
                    cleaned = AiTextUtilities.ProposeConfigTagRegex().Replace(cleaned, "");
                if (cleaned.Contains("PROPOSAL_", StringComparison.OrdinalIgnoreCase))
                    cleaned = AiTextUtilities.ProposalActionTagRegex().Replace(cleaned, "");
                if (cleaned.Contains("WAKE", StringComparison.OrdinalIgnoreCase))
                    cleaned = AiTextUtilities.WakeTagRegex().Replace(cleaned, "");
                if (cleaned.Contains("IGNORE", StringComparison.OrdinalIgnoreCase) ||
                    cleaned.Contains("SILENCE", StringComparison.OrdinalIgnoreCase) ||
                    cleaned.Contains("CALLSIGN", StringComparison.OrdinalIgnoreCase))
                {
                    cleaned = AiTextUtilities.ControlTagRegex().Replace(cleaned, "");
                }

                if (!string.Equals(cleaned, stripTarget, StringComparison.Ordinal))
                {
                    _buffer.Remove(0, stripTarget.Length);
                    _buffer.Insert(0, cleaned);
                    current = _buffer.ToString();
                    rescanned = true;
                }
            }
        }

        int queryIdx = FindQueryTagStart(current);
        if (queryIdx >= 0)
        {
            string beforeQuery = AiTextUtilities.StripInternalTags(current[..queryIdx]);
            if (!string.IsNullOrWhiteSpace(beforeQuery))
                EmitSentence(beforeQuery);
            _buffer.Clear();
            _bufferMayHaveTag = false;
            _suppressed = true;
            return;
        }

        // Emit completed sentences as soon as a sentence terminator arrives, holding back potential unclosed internal '[' or '<think' tags.
        string buf = current;
        int cachedBracketHold = rescanned ? (buf.Contains('[') ? FindPotentialInternalTagStart(buf) : -1) : potentialOpen;
        int cachedThinkHold = buf.Contains('<') ? FindUnclosedThinkStart(buf) : -1;
        while (true)
        {
            int holdIdx = CombineHoldback(cachedBracketHold, cachedThinkHold);
            ReadOnlySpan<char> searchable = holdIdx >= 0 ? buf.AsSpan(0, holdIdx) : buf.AsSpan();
            int splitIdx = FindSentenceSplitIndex(searchable);
            if (splitIdx < 0)
                break;

            string sentence = AiTextUtilities.StripInternalTags(buf[..(splitIdx + 1)]);
            _buffer.Remove(0, splitIdx + 1);
            if (!string.IsNullOrWhiteSpace(sentence))
                EmitSentence(sentence);
            buf = _buffer.ToString();
            _bufferMayHaveTag = buf.Contains('[') || buf.Contains('<');
            cachedBracketHold = _bufferMayHaveTag ? FindPotentialInternalTagStart(buf) : -1;
            cachedThinkHold = _bufferMayHaveTag ? FindUnclosedThinkStart(buf) : -1;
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

    private static bool IsLeadingSuppressedTag(string trimmedStart)
    {
        if (trimmedStart.Length < 6 || trimmedStart[0] != '[')
            return false;
        int pos = 1;
        if (pos < trimmedStart.Length && trimmedStart[pos] == '[')
            pos++;
        while (pos < trimmedStart.Length && char.IsWhiteSpace(trimmedStart[pos]))
            pos++;
        ReadOnlySpan<char> rest = trimmedStart.AsSpan(pos);
        return rest.StartsWith("QUERY", StringComparison.OrdinalIgnoreCase) ||
               rest.StartsWith("IGNORE", StringComparison.OrdinalIgnoreCase) ||
               rest.StartsWith("SILENCE", StringComparison.OrdinalIgnoreCase);
    }

    private static int FindUnclosedThinkStart(string text)
    {
        int idx = 0;
        while ((idx = text.IndexOf('<', idx)) >= 0)
        {
            ReadOnlySpan<char> tail = text.AsSpan(idx);
            if ("<think>".StartsWith(tail, StringComparison.OrdinalIgnoreCase) ||
                "<thinking>".StartsWith(tail, StringComparison.OrdinalIgnoreCase))
            {
                return idx;
            }
            if (tail.StartsWith("<think", StringComparison.OrdinalIgnoreCase))
            {
                int afterName = tail.StartsWith("<thinking", StringComparison.OrdinalIgnoreCase) ? 9 : 6;
                if (afterName >= tail.Length || char.IsWhiteSpace(tail[afterName]) || tail[afterName] == '>')
                {
                    if (tail[afterName..].IndexOf('>') < 0)
                        return idx;
                }
            }
            idx++;
        }
        return -1;
    }

    private static int CombineHoldback(int bracketIdx, int thinkHold)
    {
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
        onTextChunk?.Invoke(_uiChunkCount == 0 ? sentence : " " + sentence);
        _uiChunkCount++;
        if (speakEnabled)
        {
            // Sanitize sensitive raw tokens (e.g., CMDR_Shadow, HMS_Vanguard) BEFORE stripping punctuation for TTS.
            string safeRaw = speechSanitizer is not null ? speechSanitizer(sentence) : sentence;
            string normalized = AiTextUtilities.NormalizeTextForSpeech(safeRaw, language);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                speechService.SpeakStreamSentence(normalized, interruptPrevious: _spokenSentenceCount == 0);
                _spokenSentenceCount++;
            }
        }
    }

    private static bool IsAbbreviationBeforePeriod(ReadOnlySpan<char> text, int periodIdx)
    {
        if (periodIdx <= 0)
            return false;
        // Single-letter initials (e.g. "H.M.S.", "U.S.S.", "J.")
        if (periodIdx == 1 && char.IsLetter(text[0]))
            return true;
        if (periodIdx >= 2 && char.IsLetter(text[periodIdx - 1]) && text[periodIdx - 2] is ' ' or '.')
            return true;
        // Common title abbreviations (St., Dr., Mr., Ms., Lt.)
        int start = periodIdx;
        while (start > 0 && char.IsLetter(text[start - 1]))
            start--;
        ReadOnlySpan<char> word = text.Slice(start, periodIdx - start);
        return word.Equals("St", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("Dr", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("Mr", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("Ms", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("Mrs", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("Lt", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("Cmdr", StringComparison.OrdinalIgnoreCase);
    }

    private static int FindSentenceSplitIndex(ReadOnlySpan<char> text)
    {
        if (text.Length < 18)
            return -1;

        for (int i = 15; i < text.Length - 1; i++)
        {
            char c = text[i];
            if (c is '.' or '!' or '?' or '\n')
            {
                char next = text[i + 1];
                // Avoid splitting decimal numbers like 98.5 or abbreviations (H.M.S., St., Dr.)
                if (c == '.' && (char.IsDigit(next) || IsAbbreviationBeforePeriod(text, i)))
                    continue;
                if (c == '\n' || char.IsWhiteSpace(next))
                    return i;
            }
        }
        return -1;
    }
}
