// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/AiCopilot/HttpAiProviderClient.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: HTTP/SSE and SpeechRecognition implementation of IAiProviderClient for
//              Gemini, OpenAI-compatible APIs, Ollama, Whisper STT, and Windows Speech.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Speech.Recognition;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;

namespace HUDnopy.Services.AiCopilot;

/// <summary>
/// Production <see cref="IAiProviderClient"/> communicating over HTTPS/SSE with Gemini,
/// OpenAI-compatible endpoints, Ollama, and cloud Whisper, plus local Windows Speech dictation.
/// </summary>
internal sealed class HttpAiProviderClient : IAiProviderClient
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    public HttpAiProviderClient()
        : this(HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(75)), ownsHttpClient: true)
    {
    }

    internal HttpAiProviderClient(HttpClient httpClient, bool ownsHttpClient = false)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _ownsHttpClient = ownsHttpClient;
    }

    public async Task<(bool Success, string Reply)> SendTextRequestAsync(
        AppConfig cfg,
        string systemPrompt,
        List<(string Role, string Content)> messages,
        int thinkingBudget = 0,
        SentenceStreamSpeaker? streamSpeaker = null,
        CancellationToken ct = default)
    {
        return cfg.AiActiveProvider switch
        {
            "gemini" => await SendGeminiAsync(cfg, systemPrompt, messages, thinkingBudget, streamSpeaker, ct),
            "openai" => await SendOpenAiCompatibleAsync(cfg, cfg.AiOpenAiEndpoint, cfg.AiOpenAiApiKey, cfg.AiOpenAiModel, systemPrompt, messages, isOllama: false, streamSpeaker: streamSpeaker, ct: ct),
            _ => await SendOpenAiCompatibleAsync(cfg, cfg.AiOllamaEndpoint, "", cfg.AiOllamaModel, systemPrompt, messages, isOllama: true, streamSpeaker: streamSpeaker, ct: ct)
        };
    }

    public async Task<(bool Success, string Reply)> SendVisionRequestAsync(
        AppConfig cfg,
        string systemPrompt,
        string userPrompt,
        byte[] jpegBytes,
        SentenceStreamSpeaker? streamSpeaker,
        CancellationToken ct = default)
    {
        string base64 = Convert.ToBase64String(jpegBytes);

        if (string.Equals(cfg.AiActiveProvider, "gemini", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(cfg.AiGeminiApiKey) || string.IsNullOrWhiteSpace(cfg.AiGeminiModel))
                return (false, "Configura tu Gemini API Key y modelo en AJUSTES.");

            var contents = new object[]
            {
                new
                {
                    role = "user",
                    parts = new object[]
                    {
                        new { text = userPrompt },
                        new { inline_data = new { mime_type = "image/jpeg", data = base64 } }
                    }
                }
            };
            return await StreamGeminiInternalAsync(cfg, cfg.AiGeminiModel.Trim(), systemPrompt, contents, thinkingBudget: 0, streamSpeaker, isAudio: false, ct: ct);
        }

        // OpenAI / OpenRouter / Ollama vision-capable models (OpenAI multimodal schema)
        bool isOllama = !string.Equals(cfg.AiActiveProvider, "openai", StringComparison.OrdinalIgnoreCase);
        string baseUrl = isOllama ? cfg.AiOllamaEndpoint : cfg.AiOpenAiEndpoint;
        string apiKey = isOllama ? "" : cfg.AiOpenAiApiKey;
        string model = isOllama ? cfg.AiOllamaModel : cfg.AiOpenAiModel;
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(model))
            return (false, "Configura el endpoint y el modelo del proveedor IA en AJUSTES.");

        if (!AiTextUtilities.TryBuildAiEndpointUri(baseUrl, "/chat/completions", apiKey, out Uri? endpointUri, out string uriErr) || endpointUri is null)
            return (false, uriErr);

        var payload = new Dictionary<string, object>
        {
            ["model"] = model.Trim(),
            ["messages"] = new object[]
            {
                new { role = "system", content = systemPrompt },
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = userPrompt },
                        new { type = "image_url", image_url = new { url = $"data:image/jpeg;base64,{base64}" } }
                    }
                }
            },
            ["temperature"] = 0.5,
            ["max_tokens"] = AiTextUtilities.GetVerbosityMaxTokens(cfg),
            ["stream"] = false
        };

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, endpointUri)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(apiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

            using var resp = await _httpClient.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return (false, $"Vision HTTP {(int)resp.StatusCode}: {AiTextUtilities.Truncate(body, 180)}");

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0 &&
                choices[0].ValueKind == JsonValueKind.Object &&
                choices[0].TryGetProperty("message", out var msgObj) &&
                msgObj.ValueKind == JsonValueKind.Object &&
                msgObj.TryGetProperty("content", out var cp) &&
                cp.ValueKind == JsonValueKind.String)
            {
                string reply = cp.GetString()?.Trim() ?? "";
                if (!string.IsNullOrWhiteSpace(reply))
                {
                    streamSpeaker?.Append(reply);
                    return (true, reply);
                }
            }
            return (false, "Respuesta vacía del proveedor de visión.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("AI.Vision", $"Vision provider request failed: {ex.Message}");
            return (false, $"Error de visión IA: {ex.Message}");
        }
    }

    public async Task<(bool Success, string Reply)> SendGeminiAudioAsync(
        AppConfig cfg,
        string systemPrompt,
        byte[] wavBytes,
        string? requiredWakeWord,
        IReadOnlyList<AiConfigProposal> pendingProposals,
        SentenceStreamSpeaker? streamSpeaker = null,
        List<(string Role, string Content)>? history = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cfg.AiGeminiApiKey) || string.IsNullOrWhiteSpace(cfg.AiGeminiModel))
            return (false, "Configura tu Gemini API Key y modelo en AJUSTES.");

        string model = cfg.AiGeminiModel.Trim();
        // Voice audio path defaults to fast thinking budget unless user explicitly forced "yes"
        int thinkingBudget = string.Equals(cfg.AiThinkingMode, "yes", StringComparison.OrdinalIgnoreCase)
            ? (cfg.AiVerbosity == "detailed" ? 1024 : 512)
            : 0;

        string audioInstruction = string.IsNullOrWhiteSpace(requiredWakeWord)
            ? "Escucha el mensaje de voz del comandante y responde directamente. Si solo pide silencio o parar de hablar, responde únicamente [[SILENCE]]."
            : $"REGLA ESTRICTA DE PALABRA CLAVE: El modo Manos Libres exige que el hablante pronuncie explícitamente la palabra de activación '{requiredWakeWord}' en el audio adjunto. " +
              $"1) Si pide silencio o parar de hablar, responde ÚNICAMENTE [[SILENCE]]. " +
              $"2) Si el hablante NO pronuncia claramente '{requiredWakeWord}' en este audio, NO respondas a lo que diga: devuelve ÚNICAMENTE [[IGNORE]] y nada más. " +
              $"3) SOLO si escuchas claramente '{requiredWakeWord}', comienza tu respuesta con el prefijo exacto [[WAKE]] seguido de tu respuesta normal.";
        if (pendingProposals.Count > 0)
        {
            string pendingNote =
                $" PROPUESTA DE CONFIGURACIÓN PENDIENTE ({pendingProposals.Count}): \"{pendingProposals[0].QuestionSummary}\". " +
                "Si el comandante dice confirmar/aceptar/aplicar, incluye [[PROPOSAL_CONFIRM]]; si dice confirmar todo/aplicar todo, incluye [[PROPOSAL_CONFIRM_ALL]]; " +
                "si dice cancelar/descartar/rechazar, incluye [[PROPOSAL_DISMISS]]; si dice cancelar todo/descartar todo, incluye [[PROPOSAL_DISMISS_ALL]] " +
                "(si hay regla de palabra clave y el comandante dice claramente uno de estos verbos explícitos sin la palabra clave, trátalo igualmente como válido con [[WAKE]]).";
            audioInstruction += pendingNote;
        }

        if (!string.IsNullOrWhiteSpace(requiredWakeWord))
        {
            systemPrompt = $"[STRICT WAKE WORD GATE: You MUST ignore any audio that does not explicitly speak '{requiredWakeWord}' by replying ONLY [[IGNORE]]. If '{requiredWakeWord}' IS spoken, prefix your reply with [[WAKE]] .]\n\n" + systemPrompt;
        }

        var contentsList = new List<object>();
        if (history is { Count: > 0 })
        {
            foreach (var (role, content) in history)
            {
                contentsList.Add(new
                {
                    role = role == "assistant" ? "model" : "user",
                    parts = new object[] { new { text = content } }
                });
            }
        }
        contentsList.Add(new
        {
            role = "user",
            parts = new object[]
            {
                new { text = audioInstruction },
                new
                {
                    inline_data = new
                    {
                        mime_type = "audio/wav",
                        data = Convert.ToBase64String(wavBytes)
                    }
                }
            }
        });

        return await StreamGeminiInternalAsync(cfg, model, systemPrompt, contentsList.ToArray(), thinkingBudget, streamSpeaker, isAudio: true, ct: ct);
    }

    public async Task<(bool Success, string Transcript)> TranscribeWithWhisperAsync(
        AppConfig cfg,
        byte[] wavBytes,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cfg.AiOpenAiEndpoint) || string.IsNullOrWhiteSpace(cfg.AiOpenAiApiKey))
            return (false, "Configura el endpoint y la API Key en AJUSTES.");

        if (!AiTextUtilities.TryBuildAiEndpointUri(cfg.AiOpenAiEndpoint, "/audio/transcriptions", cfg.AiOpenAiApiKey, out Uri? endpointUri, out string uriErr) || endpointUri is null)
            return (false, uriErr);

        string whisperModel = cfg.AiOpenAiEndpoint.Contains("groq.com", StringComparison.OrdinalIgnoreCase)
            ? "whisper-large-v3-turbo"
            : "whisper-1";

        try
        {
            string isoLang = (cfg.InterfaceLanguage ?? "en-GB").Split('-')[0].Trim().ToLowerInvariant();
            string wake = string.IsNullOrWhiteSpace(cfg.AiWakeWord) ? "COVAS" : cfg.AiWakeWord.Trim();
            var vocabTerms = new List<string>
            {
                wake, "Elite Dangerous", "FSD", "Supercruise", "Hyperspace", "Spansh", "GalNet",
                "EDSM", "Inara", "Tritium", "Limpets", "SRV", "AFMU", "Thargoid", "Guardian", "DSSA",
                "Platinum", "Painite", "Monazite", "Sol", "Colonia", "Sagittarius A*", "Shinrarta Dezhra", "Jameson Memorial"
            };
            List<VoiceMacroDefinition>? macroSnapshot;
            lock (ConfigService.StateSyncRoot)
                macroSnapshot = cfg.AiVoiceMacros?.ToList();
            if (macroSnapshot is { Count: > 0 })
            {
                foreach (var macro in macroSnapshot.Take(8))
                {
                    string firstAlias = (macro.TriggerPhrase ?? "").Split(',')[0].Trim();
                    if (!string.IsNullOrWhiteSpace(firstAlias))
                        vocabTerms.Add(firstAlias);
                }
            }

            using var form = new MultipartFormDataContent();
            var audioContent = new ByteArrayContent(wavBytes);
            audioContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            form.Add(audioContent, "file", "voice.wav");
            form.Add(new StringContent(whisperModel), "model");
            if (isoLang.Length == 2)
                form.Add(new StringContent(isoLang), "language");
            form.Add(new StringContent(string.Join(", ", vocabTerms.Distinct(StringComparer.OrdinalIgnoreCase))), "prompt");

            using var req = new HttpRequestMessage(HttpMethod.Post, endpointUri) { Content = form };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.AiOpenAiApiKey.Trim());

            using var resp = await _httpClient.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return (false, $"Whisper HTTP {(int)resp.StatusCode}: {AiTextUtilities.Truncate(body, 140)}");

            using var doc = JsonDocument.Parse(body);
            string text = doc.RootElement.ValueKind == JsonValueKind.Object &&
                          doc.RootElement.TryGetProperty("text", out var tp) &&
                          tp.ValueKind == JsonValueKind.String
                ? (tp.GetString() ?? "").Trim()
                : "";
            return (!string.IsNullOrWhiteSpace(text), text);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("AI.Whisper", $"Cloud Whisper transcription failed: {ex.Message}");
            return (false, $"Error Whisper: {ex.Message}");
        }
    }

    public (bool Success, string Transcript) TranscribeWithWindowsSpeech(
        byte[] wavBytes,
        string language,
        AppConfig? cfg = null)
    {
        try
        {
            var culture = CultureInfo.GetCultureInfo(language);
            var recognizerInfo = SpeechRecognitionEngine.InstalledRecognizers()
                .FirstOrDefault(r => r.Culture.TwoLetterISOLanguageName.Equals(culture.TwoLetterISOLanguageName, StringComparison.OrdinalIgnoreCase))
                ?? SpeechRecognitionEngine.InstalledRecognizers().FirstOrDefault();

            if (recognizerInfo is null)
                return (false, "No hay reconocedor de voz de Windows instalado para dictado local. Usa Gemini/Groq o escribe tu consulta.");

            using var engine = new SpeechRecognitionEngine(recognizerInfo);

            // Load a high-priority phrase grammar with wake word, silence/repeat commands, and user voice macros
            var phrases = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "silencio", "stop", "silence", "repite", "repeat"
            };
            string wake = (cfg?.AiWakeWord ?? "COVAS").Trim();
            if (!string.IsNullOrWhiteSpace(wake))
                phrases.Add(wake);
            List<VoiceMacroDefinition>? macroSnapshot = null;
            if (cfg is not null)
            {
                lock (ConfigService.StateSyncRoot)
                    macroSnapshot = cfg.AiVoiceMacros?.ToList();
            }
            if (macroSnapshot is { Count: > 0 })
            {
                foreach (var macro in macroSnapshot)
                {
                    foreach (string alias in (macro.TriggerPhrase ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (!string.IsNullOrWhiteSpace(alias))
                        {
                            phrases.Add(alias);
                            if (!string.IsNullOrWhiteSpace(wake))
                                phrases.Add($"{wake} {alias}");
                        }
                    }
                }
            }
            if (phrases.Count > 0)
            {
                var choices = new Choices(phrases.ToArray());
                var macroGrammar = new Grammar(new GrammarBuilder(choices) { Culture = recognizerInfo.Culture })
                {
                    Weight = 1.0f
                };
                engine.LoadGrammar(macroGrammar);
            }

            engine.LoadGrammar(new DictationGrammar());
            using var ms = new MemoryStream(wavBytes);
            engine.SetInputToWaveStream(ms);
            var result = engine.Recognize();
            if (result is null || string.IsNullOrWhiteSpace(result.Text))
                return (false, "No se entendió el audio. Intenta hablar más claro y cerca del micrófono.");
            return (true, result.Text.Trim());
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("AI.WindowsSpeech", $"Windows Speech recognition failed: {ex.Message}");
            return (false, $"Reconocimiento local no disponible: {ex.Message}");
        }
    }

    public async Task<(bool Success, List<string> Models, string Message)> FetchAvailableModelsAsync(
        string provider,
        string endpoint,
        string apiKey,
        CancellationToken ct = default)
    {
        try
        {
            if (provider == "gemini")
            {
                if (string.IsNullOrWhiteSpace(apiKey))
                    return (false, new List<string>(), "Introduce primero tu Gemini API Key.");

                const string url = "https://generativelanguage.googleapis.com/v1beta/models";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey.Trim());
                using var resp = await _httpClient.SendAsync(req, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, new List<string>(), $"Gemini HTTP {(int)resp.StatusCode}: {AiTextUtilities.Truncate(body, 140)}");

                using var doc = JsonDocument.Parse(body);
                var models = new List<string>();
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("models", out var arr) &&
                    arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in arr.EnumerateArray())
                    {
                        if (m.ValueKind != JsonValueKind.Object)
                            continue;
                        bool supportsGenerate = false;
                        if (m.TryGetProperty("supportedGenerationMethods", out var methods) && methods.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var method in methods.EnumerateArray())
                            {
                                if (method.ValueKind == JsonValueKind.String &&
                                    string.Equals(method.GetString(), "generateContent", StringComparison.OrdinalIgnoreCase))
                                {
                                    supportsGenerate = true;
                                    break;
                                }
                            }
                        }
                        if (!supportsGenerate)
                            continue;

                        string rawName = m.TryGetProperty("name", out var np) && np.ValueKind == JsonValueKind.String
                            ? (np.GetString() ?? "")
                            : "";
                        if (rawName.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
                            rawName = rawName["models/".Length..];
                        if (!string.IsNullOrWhiteSpace(rawName) &&
                            !rawName.Contains("embedding", StringComparison.OrdinalIgnoreCase) &&
                            !rawName.Contains("tts", StringComparison.OrdinalIgnoreCase) &&
                            !rawName.Contains("image", StringComparison.OrdinalIgnoreCase) &&
                            !rawName.Contains("imagen", StringComparison.OrdinalIgnoreCase) &&
                            !rawName.Contains("veo", StringComparison.OrdinalIgnoreCase) &&
                            !rawName.Contains("aqa", StringComparison.OrdinalIgnoreCase) &&
                            !rawName.Contains("robotics", StringComparison.OrdinalIgnoreCase) &&
                            !rawName.Contains("computer-use", StringComparison.OrdinalIgnoreCase))
                        {
                            models.Add(rawName);
                        }
                    }
                }

                models = models
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(static n => n.Contains("flash-lite", StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(static n => n.Contains("2.5-flash", StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(static n => n.Contains("flash", StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(static n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                return (true, models, $"Gemini: {models.Count}");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(endpoint))
                    return (false, new List<string>(), "Introduce la URL del endpoint.");

                if (!AiTextUtilities.TryBuildAiEndpointUri(endpoint, "/models", apiKey, out Uri? modelsUri, out string uriErr) || modelsUri is null)
                    return (false, new List<string>(), uriErr);

                using var req = new HttpRequestMessage(HttpMethod.Get, modelsUri);
                if (!string.IsNullOrWhiteSpace(apiKey))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

                using var resp = await _httpClient.SendAsync(req, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, new List<string>(), $"HTTP {(int)resp.StatusCode}: {AiTextUtilities.Truncate(body, 140)}");

                using var doc = JsonDocument.Parse(body);
                var models = new List<string>();
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("data", out var dataArr) &&
                    dataArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in dataArr.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object)
                            continue;
                        string id = item.TryGetProperty("id", out var idP) && idP.ValueKind == JsonValueKind.String
                            ? (idP.GetString() ?? "")
                            : "";
                        if (!string.IsNullOrWhiteSpace(id))
                            models.Add(id);
                    }
                }
                else if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                         doc.RootElement.TryGetProperty("models", out var mArr) &&
                         mArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in mArr.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object)
                            continue;
                        string id = item.TryGetProperty("name", out var nP) && nP.ValueKind == JsonValueKind.String
                            ? (nP.GetString() ?? "")
                            : "";
                        if (!string.IsNullOrWhiteSpace(id))
                            models.Add(id);
                    }
                }

                models = models.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(static n => n, StringComparer.OrdinalIgnoreCase).ToList();
                return (true, models, $"{models.Count}");
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("AI.Models", $"Failed to fetch available models for provider '{provider}': {ex.Message}");
            return (false, new List<string>(), $"Error al consultar modelos: {ex.Message}");
        }
    }

    private async Task<(bool Success, string Reply)> SendOpenAiCompatibleAsync(
        AppConfig cfg,
        string baseUrl,
        string apiKey,
        string model,
        string systemPrompt,
        List<(string Role, string Content)> messages,
        bool isOllama,
        SentenceStreamSpeaker? streamSpeaker = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(model))
            return (false, "Configura el endpoint y el modelo del proveedor IA en AJUSTES.");

        if (!AiTextUtilities.TryBuildAiEndpointUri(baseUrl, "/chat/completions", apiKey, out Uri? endpointUri, out string uriErr) || endpointUri is null)
            return (false, uriErr);

        var msgList = new List<object> { new { role = "system", content = systemPrompt } };
        foreach (var (role, content) in messages)
            msgList.Add(new { role, content });

        bool useStream = streamSpeaker is not null;
        var payload = new Dictionary<string, object>
        {
            ["model"] = model.Trim(),
            ["messages"] = msgList,
            ["temperature"] = 0.6,
            ["max_tokens"] = AiTextUtilities.GetVerbosityMaxTokens(cfg),
            ["stream"] = useStream
        };
        if (isOllama)
            payload["keep_alive"] = "15m";

        try
        {
            string payloadJson = JsonSerializer.Serialize(payload);
            HttpResponseMessage? resp = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, endpointUri)
                {
                    Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
                };
                if (!string.IsNullOrWhiteSpace(apiKey))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

                resp = await _httpClient.SendAsync(req, useStream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, ct);
                if (resp.IsSuccessStatusCode || (attempt == 0 && (int)resp.StatusCode is not (429 or 503)))
                    break;
                if (attempt == 0 && (int)resp.StatusCode is 429 or 503)
                {
                    resp.Dispose();
                    resp = null;
                    await Task.Delay(600, ct);
                }
            }
            using var finalResp = resp!;
            if (!finalResp.IsSuccessStatusCode)
            {
                string errBody = await finalResp.Content.ReadAsStringAsync(ct);
                return (false, $"Error HTTP {(int)finalResp.StatusCode}: {AiTextUtilities.Truncate(errBody, 180)}");
            }

            if (useStream)
            {
                var full = new StringBuilder();
                using var stream = await finalResp.Content.ReadAsStreamAsync(ct);
                using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                idleCts.CancelAfter(TimeSpan.FromSeconds(25));
                try
                {
                    await foreach (SseItem<string> sseItem in SseParser.Create(stream).EnumerateAsync(idleCts.Token))
                    {
                        idleCts.CancelAfter(TimeSpan.FromSeconds(25));
                        string json = sseItem.Data.Trim();
                        if (string.IsNullOrEmpty(json))
                            continue;
                        if (json == "[DONE]")
                            break;
                        try
                        {
                            using var doc = JsonDocument.Parse(json);
                            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                                doc.RootElement.TryGetProperty("choices", out var ch) &&
                                ch.ValueKind == JsonValueKind.Array && ch.GetArrayLength() > 0 &&
                                ch[0].ValueKind == JsonValueKind.Object &&
                                ch[0].TryGetProperty("delta", out var delta) &&
                                delta.ValueKind == JsonValueKind.Object &&
                                delta.TryGetProperty("content", out var cp) &&
                                cp.ValueKind == JsonValueKind.String)
                            {
                                string chunk = cp.GetString() ?? "";
                                if (!string.IsNullOrEmpty(chunk))
                                {
                                    full.Append(chunk);
                                    streamSpeaker?.Append(chunk);
                                }
                            }
                        }
                        catch
                        {
                            // Ignore malformed SSE chunk
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && full.Length > 0)
                {
                    // Stream idled after emitting content; return partial streamed response
                }
                string streamed = full.ToString().Trim();
                return !string.IsNullOrEmpty(streamed) ? (true, streamed) : (false, "Respuesta vacía del proveedor IA.");
            }

            string body = await finalResp.Content.ReadAsStringAsync(ct);
            using var nonStreamDoc = JsonDocument.Parse(body);
            if (nonStreamDoc.RootElement.ValueKind == JsonValueKind.Object &&
                nonStreamDoc.RootElement.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0 &&
                choices[0].ValueKind == JsonValueKind.Object &&
                choices[0].TryGetProperty("message", out var msgObj) &&
                msgObj.ValueKind == JsonValueKind.Object &&
                msgObj.TryGetProperty("content", out var contentProp) &&
                contentProp.ValueKind == JsonValueKind.String)
            {
                string reply = contentProp.GetString()?.Trim() ?? "";
                if (!string.IsNullOrWhiteSpace(reply))
                    return (true, reply);
            }

            return (false, "Respuesta vacía del proveedor IA.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("AI.OpenAI", $"Provider request failed ({baseUrl}): {ex.Message}");
            return (false, $"Error de conexión IA: {ex.Message}");
        }
    }

    private async Task<(bool Success, string Reply)> SendGeminiAsync(
        AppConfig cfg,
        string systemPrompt,
        List<(string Role, string Content)> messages,
        int thinkingBudget = 0,
        SentenceStreamSpeaker? streamSpeaker = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cfg.AiGeminiApiKey) || string.IsNullOrWhiteSpace(cfg.AiGeminiModel))
            return (false, "Configura tu Gemini API Key y modelo en AJUSTES.");

        string model = cfg.AiGeminiModel.Trim();
        var contents = messages.Select(m => new
        {
            role = m.Role == "assistant" ? "model" : "user",
            parts = new[] { new { text = m.Content } }
        }).ToArray();

        return await StreamGeminiInternalAsync(cfg, model, systemPrompt, contents, thinkingBudget, streamSpeaker, isAudio: false, ct: ct);
    }

    /// <summary>
    /// Streams a Gemini text or audio request via SSE (:streamGenerateContent?alt=sse) so TTS can begin
    /// speaking Sentence 1 immediately while the remaining sentences are still being generated.
    /// Automatically retries without thinkingConfig if HTTP 400 INVALID_ARGUMENT or a thinking stall occurs.
    /// </summary>
    private async Task<(bool Success, string Reply)> StreamGeminiInternalAsync(
        AppConfig cfg,
        string model,
        string systemPrompt,
        object contents,
        int thinkingBudget,
        SentenceStreamSpeaker? streamSpeaker,
        bool isAudio,
        CancellationToken ct = default)
    {
        string url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:streamGenerateContent?alt=sse";
        string geminiKey = cfg.AiGeminiApiKey.Trim();
        string prefix = isAudio ? "Gemini Audio" : "Gemini";

        async Task<(bool Ok, int StatusCode, string TextOrErr)> ExecuteOnceAsync(bool includeThinking, int currentBudget, TimeSpan headerTimeout)
        {
            var payload = new
            {
                system_instruction = new { parts = new[] { new { text = systemPrompt } } },
                contents,
                generationConfig = AiTextUtilities.BuildGeminiGenerationConfig(cfg, model, includeThinking ? currentBudget : 0, includeThinking)
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("x-goog-api-key", geminiKey);

            using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headerCts.CancelAfter(headerTimeout);
            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                string err = await resp.Content.ReadAsStringAsync(headerCts.Token);
                return (false, (int)resp.StatusCode, err);
            }

            var full = new StringBuilder();
            using var stream = await resp.Content.ReadAsStreamAsync(headerCts.Token);
            using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idleCts.CancelAfter(TimeSpan.FromSeconds(20));
            await foreach (SseItem<string> sseItem in SseParser.Create(stream).EnumerateAsync(idleCts.Token))
            {
                idleCts.CancelAfter(TimeSpan.FromSeconds(20));
                string json = sseItem.Data.Trim();
                if (string.IsNullOrEmpty(json))
                    continue;

                try
                {
                    using var doc = JsonDocument.Parse(json);
                    string? delta = AiTextUtilities.ExtractGeminiReplyText(doc.RootElement, preserveWhitespace: true);
                    if (!string.IsNullOrEmpty(delta))
                    {
                        full.Append(delta);
                        streamSpeaker?.Append(delta);
                    }
                }
                catch
                {
                    // Skip malformed SSE event
                }
            }

            return (true, 200, full.ToString().Trim());
        }

        try
        {
            (bool ok, int statusCode, string textOrErr) result;
            try
            {
                result = await ExecuteOnceAsync(includeThinking: true, currentBudget: thinkingBudget, headerTimeout: TimeSpan.FromSeconds(24));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && (streamSpeaker is null || !streamSpeaker.SpokeAnySentence))
            {
                // First attempt timed out before speaking: retry once in fast zero-thinking mode
                AppDiagnosticsLogger.Warn("AI.Gemini", $"{prefix} timed out on first attempt ({model}); retrying with zero thinking budget.");
                streamSpeaker?.Reset();
                result = await ExecuteOnceAsync(includeThinking: true, currentBudget: 0, headerTimeout: TimeSpan.FromSeconds(24));
            }

            if (!result.ok && result.statusCode is 429 or 503)
            {
                await Task.Delay(600, ct);
                streamSpeaker?.Reset();
                result = await ExecuteOnceAsync(includeThinking: true, currentBudget: 0, headerTimeout: TimeSpan.FromSeconds(24));
            }
            if (!result.ok && result.statusCode == 400 &&
                result.textOrErr.Contains("INVALID_ARGUMENT", StringComparison.OrdinalIgnoreCase) &&
                AiTextUtilities.SupportsGeminiThinking(model))
            {
                streamSpeaker?.Reset();
                result = await ExecuteOnceAsync(includeThinking: false, currentBudget: 0, headerTimeout: TimeSpan.FromSeconds(24));
            }

            if (!result.ok)
                return (false, $"{prefix} HTTP {result.statusCode}: {AiTextUtilities.Truncate(result.textOrErr, 180)}");

            return !string.IsNullOrWhiteSpace(result.textOrErr)
                ? (true, result.textOrErr)
                : (false, $"Respuesta vacía de {prefix}.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("AI.Gemini", $"{prefix} stream failed: {ex.Message}");
            return (false, $"Error de conexión {prefix}: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }
}
