// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/AiCopilot/IAiProviderClient.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Abstraction for LLM text, vision, multimodal audio, STT, and model discovery requests.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;

namespace HUDnopy.Services.AiCopilot;

/// <summary>
/// Provider transport contract consumed by <see cref="AiCopilotService"/> and <see cref="AiQueryExecutor"/>
/// so LLM, vision, speech recognition, and model-discovery workflows can be tested offline without live APIs.
/// </summary>
internal interface IAiProviderClient : IDisposable
{
    /// <summary>Sends a text chat turn (optionally streaming sentences to <paramref name="streamSpeaker"/>).</summary>
    Task<(bool Success, string Reply)> SendTextRequestAsync(
        AppConfig cfg,
        string systemPrompt,
        List<(string Role, string Content)> messages,
        int thinkingBudget = 0,
        SentenceStreamSpeaker? streamSpeaker = null,
        CancellationToken ct = default,
        int? maxTokensOverride = null);

    /// <summary>Sends a JPEG cockpit screen capture alongside a user vision prompt.</summary>
    Task<(bool Success, string Reply)> SendVisionRequestAsync(
        AppConfig cfg,
        string systemPrompt,
        string userPrompt,
        byte[] jpegBytes,
        SentenceStreamSpeaker? streamSpeaker,
        CancellationToken ct = default,
        int? maxTokensOverride = null);

    /// <summary>Streams a WAV voice utterance directly to Gemini multimodal audio understanding.</summary>
    Task<(bool Success, string Reply)> SendGeminiAudioAsync(
        AppConfig cfg,
        string systemPrompt,
        byte[] wavBytes,
        string? requiredWakeWord,
        IReadOnlyList<AiConfigProposal> pendingProposals,
        SentenceStreamSpeaker? streamSpeaker = null,
        List<(string Role, string Content)>? history = null,
        CancellationToken ct = default,
        int? maxTokensOverride = null,
        int? thinkingBudgetOverride = null);

    /// <summary>Transcribes WAV audio via an OpenAI/Groq-compatible Whisper HTTP endpoint.</summary>
    Task<(bool Success, string Transcript)> TranscribeWithWhisperAsync(
        AppConfig cfg,
        byte[] wavBytes,
        CancellationToken ct = default);

    /// <summary>Transcribes WAV audio offline using the installed Windows Speech recognition engine.</summary>
    (bool Success, string Transcript) TranscribeWithWindowsSpeech(
        byte[] wavBytes,
        string language,
        AppConfig? cfg = null,
        CancellationToken ct = default);

    /// <summary>Fetches available chat/generateContent model identifiers from the selected provider.</summary>
    Task<(bool Success, List<string> Models, string Message)> FetchAvailableModelsAsync(
        string provider,
        string endpoint,
        string apiKey,
        CancellationToken ct = default,
        string? interfaceLanguage = null);
}
