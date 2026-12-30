// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/AiCopilot/HttpAiProviderClient.cs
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
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services.AiCopilot;

/// <summary>
/// Production <see cref="IAiProviderClient"/> communicating over HTTPS/SSE with Gemini,
/// OpenAI-compatible endpoints, Ollama, and cloud Whisper, plus local Windows Speech dictation.
/// </summary>
internal sealed class HttpAiProviderClient : IAiProviderClient
{
    private const int MaxSseChars = 64_000;
    private const long MaxSseStreamBytes = 4L * 1024 * 1024;
    private static readonly TimeSpan BodyReadTimeout = TimeSpan.FromSeconds(45);
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private int _disposed;

    private static string Loc(string? interfaceLanguage, string key) =>
        SettingsTranslations.ForLanguage(string.IsNullOrWhiteSpace(interfaceLanguage) ? "en-GB" : interfaceLanguage)[key];

    private static string LocFmt(string? interfaceLanguage, string key, params object[] args)
    {
        string lang = string.IsNullOrWhiteSpace(interfaceLanguage) ? "en-GB" : interfaceLanguage;
        return string.Format(CultureInfo.InvariantCulture, SettingsTranslations.ForLanguage(lang)[key], args);
    }

    private sealed class BoundedReadStream(Stream inner, long maxBytes, bool leaveOpen = false) : Stream
    {
        private long _totalRead;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => _totalRead;
            set => throw new NotSupportedException();
        }
        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = inner.Read(buffer, offset, count);
            AccountBytes(n);
            return n;
        }

        public override int Read(Span<byte> buffer)
        {
            int n = inner.Read(buffer);
            AccountBytes(n);
            return n;
        }

        public override int ReadByte()
        {
            int b = inner.ReadByte();
            if (b >= 0)
                AccountBytes(1);
            return b;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int n = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            AccountBytes(n);
            return n;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            int n = await inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            AccountBytes(n);
            return n;
        }

        private void AccountBytes(int n)
        {
            if (n > 0)
            {
                _totalRead += n;
                if (_totalRead > maxBytes)
                    throw new IOException("SSE stream exceeded maximum byte limit.");
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !leaveOpen)
                inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (!leaveOpen)
                await inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    public HttpAiProviderClient()
        : this(HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(75), allowAutoRedirect: false), ownsHttpClient: true)
    {
    }

    internal HttpAiProviderClient(HttpClient httpClient, bool ownsHttpClient = false)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _ownsHttpClient = ownsHttpClient;
    }

    private static bool TryNormalizeApiKey(string? rawKey, out string cleanKey, out string error, string? language = null)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            cleanKey = "";
            return true;
        }

        string s = rawKey.Trim();
        if (s.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            s = s["Bearer ".Length..].Trim();

        foreach (char c in s)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c) || c > 0x7E)
            {
                cleanKey = "";
                error = SettingsTranslations.ForLanguage(string.IsNullOrWhiteSpace(language) ? "en-GB" : language)["aiInvalidApiKeyFormatMsg"];
                return false;
            }
        }

        cleanKey = s;
        return true;
    }

    private static string SafeMessage(string? message, string? activeKey = null)
    {
        string sanitized = AppDiagnosticsLogger.SanitizeText(message ?? "");
        if (!string.IsNullOrEmpty(activeKey) && activeKey.Length >= 8)
            sanitized = sanitized.Replace(activeKey, "[REDACTED]", StringComparison.Ordinal);
        return sanitized;
    }

    private static async Task<string> ReadBoundedWithTimeoutAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bodyCts.CancelAfter(BodyReadTimeout);
        return await HttpClientHeaderDefaults.ReadBoundedStringAsync(content, maxBytes, bodyCts.Token).ConfigureAwait(false);
    }

    private static string? TryExtractJsonErrorMessage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("error", out var errProp))
            return null;
        if (errProp.ValueKind == JsonValueKind.String)
            return errProp.GetString();
        if (errProp.ValueKind == JsonValueKind.Object &&
            errProp.TryGetProperty("message", out var msgProp) &&
            msgProp.ValueKind == JsonValueKind.String)
            return msgProp.GetString();
        return null;
    }

    private static string ExtractOpenAiMessageContent(JsonElement msgObj)
    {
        if (!msgObj.TryGetProperty("content", out var contentProp))
            return "";
        if (contentProp.ValueKind == JsonValueKind.String)
            return contentProp.GetString()?.Trim() ?? "";
        if (contentProp.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var part in contentProp.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object &&
                    part.TryGetProperty("text", out var txtProp) &&
                    txtProp.ValueKind == JsonValueKind.String)
                {
                    string chunk = txtProp.GetString() ?? "";
                    if (!string.IsNullOrEmpty(chunk))
                        sb.Append(chunk);
                }
            }
            return sb.ToString().Trim();
        }
        return "";
    }

    private static string NormalizeGeminiModelName(string model)
    {
        string m = (model ?? "").Trim();
        if (m.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
            m = m["models/".Length..].Trim();
        return m;
    }

    public async Task<(bool Success, string Reply)> SendTextRequestAsync(
        AppConfig cfg,
        string systemPrompt,
        List<(string Role, string Content)> messages,
        int thinkingBudget = 0,
        SentenceStreamSpeaker? streamSpeaker = null,
        CancellationToken ct = default,
        int? maxTokensOverride = null)
    {
        string provider;
        string openAiEndpoint;
        string openAiKey;
        string openAiModel;
        string ollamaEndpoint;
        string ollamaModel;
        string geminiKey;
        string geminiModel;
        string? interfaceLanguage;
        int defaultMaxTokens;
        lock (ConfigService.StateSyncRoot)
        {
            provider = (cfg.AiActiveProvider ?? "ollama").Trim().ToLowerInvariant();
            openAiEndpoint = cfg.AiOpenAiEndpoint;
            openAiKey = cfg.AiOpenAiApiKey;
            openAiModel = cfg.AiOpenAiModel;
            ollamaEndpoint = cfg.AiOllamaEndpoint;
            ollamaModel = cfg.AiOllamaModel;
            geminiKey = cfg.AiGeminiApiKey;
            geminiModel = cfg.AiGeminiModel;
            interfaceLanguage = cfg.InterfaceLanguage;
            defaultMaxTokens = AiTextUtilities.GetVerbosityMaxTokens(cfg);
        }
        return provider switch
        {
            "gemini" => await SendGeminiAsync(cfg, geminiKey, geminiModel, systemPrompt, messages, thinkingBudget, streamSpeaker, maxTokensOverride ?? defaultMaxTokens, ct).ConfigureAwait(false),
            "openai" => await SendOpenAiCompatibleAsync(openAiEndpoint, openAiKey, openAiModel, defaultMaxTokens, systemPrompt, messages, isOllama: false, streamSpeaker: streamSpeaker, maxTokensOverride: maxTokensOverride, ct: ct, interfaceLanguage: interfaceLanguage).ConfigureAwait(false),
            _ => await SendOpenAiCompatibleAsync(ollamaEndpoint, "", ollamaModel, defaultMaxTokens, systemPrompt, messages, isOllama: true, streamSpeaker: streamSpeaker, maxTokensOverride: maxTokensOverride, ct: ct, interfaceLanguage: interfaceLanguage).ConfigureAwait(false)
        };
    }

    public async Task<(bool Success, string Reply)> SendVisionRequestAsync(
        AppConfig cfg,
        string systemPrompt,
        string userPrompt,
        byte[] jpegBytes,
        SentenceStreamSpeaker? streamSpeaker,
        CancellationToken ct = default,
        int? maxTokensOverride = null)
    {
        string provider;
        string baseUrl;
        string apiKey;
        string model;
        string geminiKey;
        string geminiModel;
        int defaultMaxTokens;
        lock (ConfigService.StateSyncRoot)
        {
            provider = (cfg.AiActiveProvider ?? "ollama").Trim().ToLowerInvariant();
            geminiKey = cfg.AiGeminiApiKey;
            geminiModel = cfg.AiGeminiModel;
            bool isOpenAi = string.Equals(provider, "openai", StringComparison.Ordinal);
            baseUrl = isOpenAi ? cfg.AiOpenAiEndpoint : cfg.AiOllamaEndpoint;
            apiKey = isOpenAi ? cfg.AiOpenAiApiKey : "";
            model = isOpenAi ? cfg.AiOpenAiModel : cfg.AiOllamaModel;
            defaultMaxTokens = AiTextUtilities.GetVerbosityMaxTokens(cfg);
        }

        if (string.Equals(provider, "gemini", StringComparison.Ordinal))
        {
            string normalizedGeminiModel = NormalizeGeminiModelName(geminiModel);
            if (string.IsNullOrWhiteSpace(geminiKey) || string.IsNullOrWhiteSpace(normalizedGeminiModel))
                return (false, Loc(cfg.InterfaceLanguage, "aiConfigGeminiKeyModelMsg"));

            string base64Gemini = Convert.ToBase64String(jpegBytes);
            var contents = new object[]
            {
                new
                {
                    role = "user",
                    parts = new object[]
                    {
                        new { text = userPrompt },
                        new { inline_data = new { mime_type = "image/jpeg", data = base64Gemini } }
                    }
                }
            };
            return await StreamGeminiInternalAsync(cfg, geminiKey, normalizedGeminiModel, systemPrompt, contents, thinkingBudget: 0, streamSpeaker, isAudio: false, maxTokensOverride: maxTokensOverride ?? defaultMaxTokens, ct: ct).ConfigureAwait(false);
        }

        // OpenAI / OpenRouter / Ollama vision-capable models (OpenAI multimodal schema)
        bool isOllama = !string.Equals(provider, "openai", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(model))
            return (false, Loc(cfg.InterfaceLanguage, "aiConfigEndpointModelMsg"));

        if (!TryNormalizeApiKey(apiKey, out string cleanKey, out string keyErr, cfg.InterfaceLanguage))
            return (false, keyErr);

        if (!AiTextUtilities.TryBuildAiEndpointUri(baseUrl, "/chat/completions", cleanKey, out Uri? endpointUri, out string uriErr, cfg.InterfaceLanguage) || endpointUri is null)
            return (false, uriErr);

        string base64 = Convert.ToBase64String(jpegBytes);
        bool useStream = streamSpeaker is not null;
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
            ["max_tokens"] = maxTokensOverride ?? defaultMaxTokens,
            ["stream"] = useStream
        };
        if (isOllama)
            payload["keep_alive"] = "15m";

        try
        {
            byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
            return await ExecuteOpenAiChatCompletionsAsync(endpointUri, cleanKey, payloadBytes, streamSpeaker, useStream, "Vision HTTP", ct, cfg.InterfaceLanguage).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            string safeErr = SafeMessage(ex.Message, cleanKey);
            AppDiagnosticsLogger.Warn("AI.Vision", $"Vision provider request failed: {safeErr}");
            string lang = string.IsNullOrWhiteSpace(cfg.InterfaceLanguage) ? "en-GB" : cfg.InterfaceLanguage;
            return (false, string.Format(LanguageCatalog.GetCulture(lang), SettingsTranslations.ForLanguage(lang)["aiVisionErrorFmt"], safeErr));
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
        CancellationToken ct = default,
        int? maxTokensOverride = null,
        int? thinkingBudgetOverride = null)
    {
        string geminiKey;
        string geminiModel;
        string thinkingMode;
        string verbosity;
        int defaultMaxTokens;
        lock (ConfigService.StateSyncRoot)
        {
            geminiKey = cfg.AiGeminiApiKey;
            geminiModel = cfg.AiGeminiModel;
            thinkingMode = cfg.AiThinkingMode;
            verbosity = cfg.AiVerbosity;
            defaultMaxTokens = AiTextUtilities.GetVerbosityMaxTokens(cfg);
        }
        string model = NormalizeGeminiModelName(geminiModel);
        if (string.IsNullOrWhiteSpace(geminiKey) || string.IsNullOrWhiteSpace(model))
            return (false, Loc(cfg.InterfaceLanguage, "aiConfigGeminiKeyModelMsg"));
        // Voice audio path defaults to fast thinking budget unless user explicitly forced "yes"
        int thinkingBudget = thinkingBudgetOverride ?? (string.Equals(thinkingMode, "yes", StringComparison.OrdinalIgnoreCase)
            ? (verbosity == "detailed" ? 1024 : 512)
            : 0);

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

        return await StreamGeminiInternalAsync(cfg, geminiKey, model, systemPrompt, contentsList.ToArray(), thinkingBudget, streamSpeaker, isAudio: true, maxTokensOverride: maxTokensOverride ?? defaultMaxTokens, ct: ct).ConfigureAwait(false);
    }

    public async Task<(bool Success, string Transcript)> TranscribeWithWhisperAsync(
        AppConfig cfg,
        byte[] wavBytes,
        CancellationToken ct = default)
    {
        string openAiEndpoint;
        string openAiKey;
        string interfaceLanguage;
        string rawWakeWord;
        List<VoiceMacroDefinition>? macroSnapshot;
        lock (ConfigService.StateSyncRoot)
        {
            openAiEndpoint = cfg.AiOpenAiEndpoint;
            openAiKey = cfg.AiOpenAiApiKey;
            interfaceLanguage = cfg.InterfaceLanguage ?? "en-GB";
            rawWakeWord = cfg.AiWakeWord;
            macroSnapshot = cfg.AiVoiceMacros?.ToList();
        }
        if (string.IsNullOrWhiteSpace(openAiEndpoint) || string.IsNullOrWhiteSpace(openAiKey))
            return (false, Loc(interfaceLanguage, "aiConfigEndpointApiKeyMsg"));

        if (!TryNormalizeApiKey(openAiKey, out string cleanKey, out string keyErr, interfaceLanguage))
            return (false, keyErr);

        if (!AiTextUtilities.TryBuildAiEndpointUri(openAiEndpoint, "/audio/transcriptions", cleanKey, out Uri? endpointUri, out string uriErr, interfaceLanguage) || endpointUri is null)
            return (false, uriErr);

        string whisperModel = endpointUri.Host.Equals("api.groq.com", StringComparison.OrdinalIgnoreCase) ||
                              endpointUri.Host.EndsWith(".groq.com", StringComparison.OrdinalIgnoreCase)
            ? "whisper-large-v3-turbo"
            : "whisper-1";

        try
        {
            string isoLang = interfaceLanguage.Split('-')[0].Trim().ToLowerInvariant();
            string wake = string.IsNullOrWhiteSpace(rawWakeWord) ? "COVAS" : rawWakeWord.Trim();
            var vocabTerms = new List<string>
            {
                wake, "Elite Dangerous", "FSD", "Supercruise", "Hyperspace", "Spansh", "GalNet",
                "EDSM", "Inara", "Tritium", "Limpets", "SRV", "AFMU", "Thargoid", "Guardian", "DSSA",
                "Platinum", "Painite", "Monazite", "Sol", "Colonia", "Sagittarius A*", "Shinrarta Dezhra", "Jameson Memorial"
            };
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
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cleanKey);

            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            string body = await ReadBoundedWithTimeoutAsync(resp.Content, 512 * 1024, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, $"Whisper HTTP {(int)resp.StatusCode}: {AiTextUtilities.Truncate(SafeMessage(body, cleanKey), 140)}");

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
            string safeErr = SafeMessage(ex.Message, cleanKey);
            AppDiagnosticsLogger.Warn("AI.Whisper", $"Cloud Whisper transcription failed: {safeErr}");
            return (false, LocFmt(interfaceLanguage, "aiWhisperErrorFmt", safeErr));
        }
    }

    public (bool Success, string Transcript) TranscribeWithWindowsSpeech(
        byte[] wavBytes,
        string language,
        AppConfig? cfg = null,
        CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
            return (false, Loc(cfg?.InterfaceLanguage ?? language, "aiWindowsSpeechWindowsOnlyMsg"));

        return TranscribeWithWindowsSpeechCore(wavBytes, language, cfg, ct);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private (bool Success, string Transcript) TranscribeWithWindowsSpeechCore(
        byte[] wavBytes,
        string language,
        AppConfig? cfg,
        CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();

            CultureInfo culture = LanguageCatalog.GetCulture(language);

            var installed = SpeechRecognitionEngine.InstalledRecognizers();
            var recognizerInfo = installed
                .FirstOrDefault(r => r.Culture.TwoLetterISOLanguageName.Equals(culture.TwoLetterISOLanguageName, StringComparison.OrdinalIgnoreCase))
                ?? installed.FirstOrDefault();

            if (recognizerInfo is null)
                return (false, Loc(language, "aiWindowsSpeechUnavailableMsg"));

            using var ms = new MemoryStream(wavBytes);
            using var engine = new SpeechRecognitionEngine(recognizerInfo);

            // Load a high-priority phrase grammar with wake word, silence/repeat commands, and user voice macros
            var phrases = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "silencio", "stop", "silence", "repite", "repeat"
            };
            string wake = "COVAS";
            List<VoiceMacroDefinition>? macroSnapshot = null;
            if (cfg is not null)
            {
                lock (ConfigService.StateSyncRoot)
                {
                    wake = (cfg.AiWakeWord ?? "COVAS").Trim();
                    macroSnapshot = cfg.AiVoiceMacros?.ToList();
                }
            }
            if (!string.IsNullOrWhiteSpace(wake))
                phrases.Add(wake);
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
                try
                {
                    var choices = new Choices(phrases.ToArray());
                    var macroGrammar = new Grammar(new GrammarBuilder(choices) { Culture = recognizerInfo.Culture })
                    {
                        Weight = 1.0f
                    };
                    engine.LoadGrammar(macroGrammar);
                }
                catch (Exception ex)
                {
                    AppDiagnosticsLogger.Warn("AI.WindowsSpeech", $"Failed loading voice macro grammar; falling back to dictation only: {ex.Message}");
                }
            }

            engine.LoadGrammar(new DictationGrammar());
            engine.SetInputToWaveStream(ms);

            using var done = new ManualResetEventSlim(false);
            var recogGate = new Lock();
            string recognizedText = "";
            Exception? recogError = null;
            EventHandler<RecognizeCompletedEventArgs> onCompleted = (_, e) =>
            {
                lock (recogGate)
                {
                    if (e.Error is not null)
                        recogError = e.Error;
                    else if (!e.Cancelled && e.Result is not null && !string.IsNullOrWhiteSpace(e.Result.Text))
                        recognizedText = e.Result.Text.Trim();
                }
                try { done.Set(); } catch (ObjectDisposedException) { }
            };
            engine.RecognizeCompleted += onCompleted;
            using var reg = ct.Register(() =>
            {
                try { engine.RecognizeAsyncCancel(); } catch { }
                try { done.Set(); } catch (ObjectDisposedException) { }
            });
            bool completed;
            try
            {
                engine.RecognizeAsync(RecognizeMode.Single);
                completed = done.Wait(TimeSpan.FromSeconds(15), ct);
                if (!completed)
                {
                    try { engine.RecognizeAsyncCancel(); } catch { }
                    done.Wait(300);
                }
            }
            finally
            {
                engine.RecognizeCompleted -= onCompleted;
                try { engine.RecognizeAsyncCancel(); } catch { }
                try { engine.SetInputToNull(); } catch { }
            }

            ct.ThrowIfCancellationRequested();
            Exception? capturedErr;
            string capturedText;
            lock (recogGate)
            {
                capturedErr = recogError;
                capturedText = recognizedText;
            }
            if (capturedErr is not null)
                throw capturedErr;
            if (!completed || string.IsNullOrWhiteSpace(capturedText))
                return (false, Loc(language, "aiAudioNotUnderstoodMsg"));
            return (true, capturedText);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("AI.WindowsSpeech", $"Windows Speech recognition failed: {ex.Message}");
            return (false, LocFmt(language, "aiLocalSpeechUnavailableFmt", SafeMessage(ex.Message)));
        }
    }

    public async Task<(bool Success, List<string> Models, string Message)> FetchAvailableModelsAsync(
        string provider,
        string endpoint,
        string apiKey,
        CancellationToken ct = default,
        string? interfaceLanguage = null)
    {
        string? activeKeyForRedaction = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        try
        {
            string normalizedProvider = (provider ?? "").Trim().ToLowerInvariant();
            if (normalizedProvider == "gemini")
            {
                if (!TryNormalizeApiKey(apiKey, out string cleanKey, out string keyErr, interfaceLanguage))
                    return (false, new List<string>(), keyErr);
                activeKeyForRedaction = cleanKey;
                if (string.IsNullOrWhiteSpace(cleanKey))
                    return (false, new List<string>(), Loc(interfaceLanguage, "aiEnterGeminiApiKeyMsg"));

                const string url = "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1000";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("x-goog-api-key", cleanKey);
                using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                string body = await ReadBoundedWithTimeoutAsync(resp.Content, resp.IsSuccessStatusCode ? 4 * 1024 * 1024 : 512 * 1024, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    return (false, new List<string>(), $"Gemini HTTP {(int)resp.StatusCode}: {AiTextUtilities.Truncate(SafeMessage(body, cleanKey), 140)}");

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
                    return (false, new List<string>(), Loc(interfaceLanguage, "aiEnterEndpointUrlMsg"));

                if (!TryNormalizeApiKey(apiKey, out string cleanKey, out string keyErr, interfaceLanguage))
                    return (false, new List<string>(), keyErr);
                activeKeyForRedaction = cleanKey;

                if (!AiTextUtilities.TryBuildAiEndpointUri(endpoint, "/models", cleanKey, out Uri? modelsUri, out string uriErr, interfaceLanguage) || modelsUri is null)
                    return (false, new List<string>(), uriErr);

                using var req = new HttpRequestMessage(HttpMethod.Get, modelsUri);
                if (!string.IsNullOrEmpty(cleanKey))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cleanKey);

                using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                string body = await ReadBoundedWithTimeoutAsync(resp.Content, resp.IsSuccessStatusCode ? 8 * 1024 * 1024 : 512 * 1024, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    return (false, new List<string>(), $"HTTP {(int)resp.StatusCode}: {AiTextUtilities.Truncate(SafeMessage(body, cleanKey), 140)}");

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
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            string safeErr = SafeMessage(ex.Message, activeKeyForRedaction);
            AppDiagnosticsLogger.Warn("AI.Models", $"Failed to fetch available models for provider '{provider}': {safeErr}");
            return (false, new List<string>(), LocFmt(interfaceLanguage, "aiModelsQueryErrorFmt", safeErr));
        }
    }

    private async Task<(bool Success, string Reply)> SendOpenAiCompatibleAsync(
        string baseUrl,
        string apiKey,
        string model,
        int defaultMaxTokens,
        string systemPrompt,
        List<(string Role, string Content)> messages,
        bool isOllama,
        SentenceStreamSpeaker? streamSpeaker = null,
        int? maxTokensOverride = null,
        CancellationToken ct = default,
        string? interfaceLanguage = null)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(model))
            return (false, Loc(interfaceLanguage, "aiConfigEndpointModelMsg"));

        if (!TryNormalizeApiKey(apiKey, out string cleanKey, out string keyErr, interfaceLanguage))
            return (false, keyErr);

        if (!AiTextUtilities.TryBuildAiEndpointUri(baseUrl, "/chat/completions", cleanKey, out Uri? endpointUri, out string uriErr, interfaceLanguage) || endpointUri is null)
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
            ["max_tokens"] = maxTokensOverride ?? defaultMaxTokens,
            ["stream"] = useStream
        };
        if (isOllama)
            payload["keep_alive"] = "15m";

        try
        {
            byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
            return await ExecuteOpenAiChatCompletionsAsync(endpointUri, cleanKey, payloadBytes, streamSpeaker, useStream, "HTTP", ct, interfaceLanguage).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            string safeErr = SafeMessage(ex.Message, cleanKey);
            AppDiagnosticsLogger.Warn("AI.OpenAI", $"Provider request failed ({endpointUri.GetLeftPart(UriPartial.Path)}): {safeErr}");
            return (false, LocFmt(interfaceLanguage, "aiConnectionErrorFmt", safeErr));
        }
    }

    private async Task<(bool Success, string Reply)> ExecuteOpenAiChatCompletionsAsync(
        Uri endpointUri,
        string cleanKey,
        byte[] payloadBytes,
        SentenceStreamSpeaker? streamSpeaker,
        bool useStream,
        string httpErrorPrefix,
        CancellationToken ct,
        string? interfaceLanguage = null)
    {
        HttpResponseMessage? resp = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, endpointUri)
            {
                Content = new ByteArrayContent(payloadBytes)
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            if (!string.IsNullOrEmpty(cleanKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cleanKey);

            resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode || (attempt == 0 && (int)resp.StatusCode is not (429 or 503)))
                break;
            if (attempt == 0 && (int)resp.StatusCode is 429 or 503)
            {
                TimeSpan delay = HttpClientHeaderDefaults.TryGetRetryAfterDelay(resp, TimeSpan.FromSeconds(3)) ?? TimeSpan.FromMilliseconds(600);
                resp.Dispose();
                resp = null;
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
        using var finalResp = resp!;
        if (!finalResp.IsSuccessStatusCode)
        {
            string errBody = await ReadBoundedWithTimeoutAsync(finalResp.Content, 512 * 1024, ct).ConfigureAwait(false);
            return (false, $"{httpErrorPrefix} {(int)finalResp.StatusCode}: {AiTextUtilities.Truncate(SafeMessage(errBody, cleanKey), 180)}");
        }

        string? mediaType = finalResp.Content.Headers.ContentType?.MediaType;
        bool returnedJson = string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase);

        if (useStream && !returnedJson)
        {
            var full = new StringBuilder(512);
            string? streamError = null;
            await using var rawStream = await finalResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var stream = new BoundedReadStream(rawStream, MaxSseStreamBytes, leaveOpen: true);
            using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            totalCts.CancelAfter(TimeSpan.FromSeconds(120));
            using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(totalCts.Token);
            idleCts.CancelAfter(TimeSpan.FromSeconds(25));
            try
            {
                await foreach (SseItem<string> sseItem in SseParser.Create(stream).EnumerateAsync(idleCts.Token).ConfigureAwait(false))
                {
                    string json = sseItem.Data.Trim();
                    if (string.IsNullOrEmpty(json))
                        continue;
                    idleCts.CancelAfter(TimeSpan.FromSeconds(25));
                    if (json == "[DONE]")
                        break;
                    try
                    {
                        using var doc = JsonDocument.Parse(json);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            streamError ??= TryExtractJsonErrorMessage(doc.RootElement);
                            if (doc.RootElement.TryGetProperty("choices", out var ch) &&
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
                                    if (full.Length >= MaxSseChars)
                                        break;
                                }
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
                // Stream idled or reached deadline after emitting content; return partial streamed response
            }
            string streamed = full.ToString().Trim();
            if (!string.IsNullOrEmpty(streamed))
                return (true, streamed);
            if (!string.IsNullOrWhiteSpace(streamError))
                return (false, LocFmt(interfaceLanguage, "aiProviderErrorFmt", AiTextUtilities.Truncate(SafeMessage(streamError, cleanKey), 180)));
            return (false, Loc(interfaceLanguage, "aiEmptyReplyMsg"));
        }

        string body = await ReadBoundedWithTimeoutAsync(finalResp.Content, 2 * 1024 * 1024, ct).ConfigureAwait(false);
        using var nonStreamDoc = JsonDocument.Parse(body);
        if (TryExtractJsonErrorMessage(nonStreamDoc.RootElement) is { } nonStreamErr && !string.IsNullOrWhiteSpace(nonStreamErr))
            return (false, LocFmt(interfaceLanguage, "aiProviderErrorFmt", AiTextUtilities.Truncate(SafeMessage(nonStreamErr, cleanKey), 180)));

        if (nonStreamDoc.RootElement.ValueKind == JsonValueKind.Object &&
            nonStreamDoc.RootElement.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array &&
            choices.GetArrayLength() > 0 &&
            choices[0].ValueKind == JsonValueKind.Object &&
            choices[0].TryGetProperty("message", out var msgObj) &&
            msgObj.ValueKind == JsonValueKind.Object)
        {
            string reply = ExtractOpenAiMessageContent(msgObj);
            if (!string.IsNullOrWhiteSpace(reply))
            {
                streamSpeaker?.Append(reply);
                return (true, reply);
            }
        }

        return (false, Loc(interfaceLanguage, "aiEmptyReplyMsg"));
    }

    private async Task<(bool Success, string Reply)> SendGeminiAsync(
        AppConfig cfg,
        string rawGeminiKey,
        string rawGeminiModel,
        string systemPrompt,
        List<(string Role, string Content)> messages,
        int thinkingBudget = 0,
        SentenceStreamSpeaker? streamSpeaker = null,
        int? maxTokensOverride = null,
        CancellationToken ct = default)
    {
        string model = NormalizeGeminiModelName(rawGeminiModel);
        if (string.IsNullOrWhiteSpace(rawGeminiKey) || string.IsNullOrWhiteSpace(model))
            return (false, Loc(cfg.InterfaceLanguage, "aiConfigGeminiKeyModelMsg"));
        var contents = messages.Select(m => new
        {
            role = m.Role == "assistant" ? "model" : "user",
            parts = new[] { new { text = m.Content } }
        }).ToArray();

        return await StreamGeminiInternalAsync(cfg, rawGeminiKey, model, systemPrompt, contents, thinkingBudget, streamSpeaker, isAudio: false, maxTokensOverride: maxTokensOverride, ct: ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Streams a Gemini text or audio request via SSE (:streamGenerateContent?alt=sse) so TTS can begin
    /// speaking Sentence 1 immediately while the remaining sentences are still being generated.
    /// Automatically retries without thinkingConfig if HTTP 400 INVALID_ARGUMENT or a thinking stall occurs.
    /// </summary>
    private async Task<(bool Success, string Reply)> StreamGeminiInternalAsync(
        AppConfig cfg,
        string rawGeminiKey,
        string model,
        string systemPrompt,
        object contents,
        int thinkingBudget,
        SentenceStreamSpeaker? streamSpeaker,
        bool isAudio,
        int? maxTokensOverride = null,
        CancellationToken ct = default)
    {
        if (!TryNormalizeApiKey(rawGeminiKey, out string geminiKey, out string keyErr, cfg.InterfaceLanguage))
            return (false, keyErr);
        if (string.IsNullOrWhiteSpace(model))
            return (false, Loc(cfg.InterfaceLanguage, "aiConfigGeminiKeyModelMsg"));

        string url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:streamGenerateContent?alt=sse";
        string prefix = isAudio ? "Gemini Audio" : "Gemini";
        byte[]? cachedBytesWithThinking = null;
        int cachedBudget = int.MinValue;

        async Task<(bool Ok, int StatusCode, TimeSpan? RetryAfter, string TextOrErr)> ExecuteOnceAsync(bool includeThinking, int currentBudget)
        {
            byte[] payloadBytes;
            if (includeThinking && cachedBytesWithThinking is not null && cachedBudget == currentBudget)
            {
                payloadBytes = cachedBytesWithThinking;
            }
            else
            {
                var payload = new
                {
                    system_instruction = new { parts = new[] { new { text = systemPrompt } } },
                    contents,
                    generationConfig = AiTextUtilities.BuildGeminiGenerationConfig(cfg, model, includeThinking ? currentBudget : 0, includeThinking, maxTokensOverride)
                };
                payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
                if (includeThinking)
                {
                    cachedBytesWithThinking = payloadBytes;
                    cachedBudget = currentBudget;
                }
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new ByteArrayContent(payloadBytes)
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            req.Headers.TryAddWithoutValidation("x-goog-api-key", geminiKey);

            using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headerCts.CancelAfter(TimeSpan.FromSeconds(24));
            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                TimeSpan? retryAfter = HttpClientHeaderDefaults.TryGetRetryAfterDelay(resp, TimeSpan.FromSeconds(3));
                string err = await ReadBoundedWithTimeoutAsync(resp.Content, 512 * 1024, headerCts.Token).ConfigureAwait(false);
                return (false, (int)resp.StatusCode, retryAfter, err);
            }

            var full = new StringBuilder(512);
            string? streamErr = null;
            await using var rawStream = await resp.Content.ReadAsStreamAsync(headerCts.Token).ConfigureAwait(false);
            await using var stream = new BoundedReadStream(rawStream, MaxSseStreamBytes, leaveOpen: true);
            using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            totalCts.CancelAfter(TimeSpan.FromSeconds(120));
            using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(totalCts.Token);
            idleCts.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                await foreach (SseItem<string> sseItem in SseParser.Create(stream).EnumerateAsync(idleCts.Token).ConfigureAwait(false))
                {
                    string json = sseItem.Data.Trim();
                    if (string.IsNullOrEmpty(json))
                        continue;
                    idleCts.CancelAfter(TimeSpan.FromSeconds(20));

                    try
                    {
                        using var doc = JsonDocument.Parse(json);
                        streamErr ??= TryExtractJsonErrorMessage(doc.RootElement);
                        string? delta = AiTextUtilities.ExtractGeminiReplyText(doc.RootElement, preserveWhitespace: true);
                        if (!string.IsNullOrEmpty(delta))
                        {
                            full.Append(delta);
                            streamSpeaker?.Append(delta);
                            if (full.Length >= MaxSseChars)
                                break;
                        }
                    }
                    catch
                    {
                        // Skip malformed SSE event
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && full.Length > 0)
            {
                // Preserve already-streamed reply instead of discarding or re-uploading audio
            }

            string text = full.ToString().Trim();
            if (text.Length == 0 && !string.IsNullOrWhiteSpace(streamErr))
                return (false, 502, null, streamErr);

            return (true, 200, null, text);
        }

        try
        {
            int activeBudget = thinkingBudget;
            (bool ok, int statusCode, TimeSpan? retryAfter, string textOrErr) result;
            try
            {
                result = await ExecuteOnceAsync(includeThinking: true, currentBudget: activeBudget).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && activeBudget > 0)
            {
                // First attempt timed out before speaking: retry once in fast zero-thinking mode
                AppDiagnosticsLogger.Warn("AI.Gemini", $"{prefix} timed out on first attempt ({model}); retrying with zero thinking budget.");
                activeBudget = 0;
                streamSpeaker?.Reset();
                result = await ExecuteOnceAsync(includeThinking: true, currentBudget: 0).ConfigureAwait(false);
            }

            if (!result.ok && result.statusCode is 429 or 503)
            {
                await Task.Delay(result.retryAfter ?? TimeSpan.FromMilliseconds(600), ct).ConfigureAwait(false);
                streamSpeaker?.Reset();
                result = await ExecuteOnceAsync(includeThinking: true, currentBudget: activeBudget).ConfigureAwait(false);
            }
            if (!result.ok && result.statusCode == 400 &&
                result.textOrErr.Contains("INVALID_ARGUMENT", StringComparison.OrdinalIgnoreCase) &&
                AiTextUtilities.SupportsGeminiThinking(model))
            {
                streamSpeaker?.Reset();
                result = await ExecuteOnceAsync(includeThinking: false, currentBudget: 0).ConfigureAwait(false);
            }

            if (!result.ok)
                return (false, $"{prefix} HTTP {result.statusCode}: {AiTextUtilities.Truncate(SafeMessage(result.textOrErr, geminiKey), 180)}");

            return !string.IsNullOrWhiteSpace(result.textOrErr)
                ? (true, result.textOrErr)
                : (false, LocFmt(cfg.InterfaceLanguage, "aiNamedEmptyReplyFmt", prefix));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            string safeErr = SafeMessage(ex.Message, geminiKey);
            AppDiagnosticsLogger.Warn("AI.Gemini", $"{prefix} stream failed: {safeErr}");
            return (false, LocFmt(cfg.InterfaceLanguage, "aiNamedConnectionErrorFmt", prefix, safeErr));
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }
}
