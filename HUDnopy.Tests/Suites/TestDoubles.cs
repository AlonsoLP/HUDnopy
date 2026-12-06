// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Suites/TestDoubles.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Shared test doubles, mock HTTP handlers, WebSocket helpers, and service fixtures.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;
using HUDnopy.Services;
using HUDnopy.Services.AiCopilot;
using HUDnopy.Services.Integrations;
using NAudio.Wave;

namespace HUDnopy.Tests;

internal static partial class Program
{
    private static ConfigService CreateIsolatedConfig(string tempDir, string fileName = "config.json")
    {
        var cfg = new ConfigService(Path.Combine(tempDir, fileName));
        cfg.Current.JournalFolderPath = tempDir;
        cfg.Current.CaptureUnhandledEvents = false;
        return cfg;
    }

    private sealed class InstantTimeProvider : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != Timeout.InfiniteTimeSpan)
                ThreadPool.QueueUserWorkItem(_ => callback(state));
            return NullTimer.Instance;
        }

        private sealed class NullTimer : ITimer
        {
            public static readonly NullTimer Instance = new();
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class DelegateHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class NaNTestSampleProvider : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(44100, 1);

        public int Read(Span<float> buffer)
        {
            for (int i = 0; i < buffer.Length; i++)
                buffer[i] = i == 0 ? float.NaN : (i == 1 ? float.PositiveInfinity : 0.25f);
            return buffer.Length;
        }
    }

    private sealed class SpikeSineSampleProvider : ISampleProvider
    {
        private int _sampleIndex;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(44100, 1);

        public int Read(Span<float> buffer)
        {
            for (int i = 0; i < buffer.Length; i++)
            {
                if (_sampleIndex == 0)
                    buffer[i] = float.NaN;
                else if (_sampleIndex == 1)
                    buffer[i] = 1e35f;
                else
                    buffer[i] = 0.25f * MathF.Sin(2f * MathF.PI * 1000f * _sampleIndex / 44100f);
                _sampleIndex++;
            }
            return buffer.Length;
        }
    }

    private sealed class RecordingThemeApplier : IHudThemeApplier
    {
        public string? AccentHex { get; private set; }
        public string? SecondaryHex { get; private set; }
        public int CallCount { get; private set; }

        public void ApplyTheme(string accentHex, string secondaryHex)
        {
            AccentHex = accentHex;
            SecondaryHex = secondaryHex;
            CallCount++;
        }
    }

    private sealed class StubScreenCaptureProvider(byte[] payload) : IScreenCaptureProvider
    {
        public int LastMaxWidth { get; private set; }
        public long LastJpegQuality { get; private set; }

        public byte[]? CapturePrimaryScreenJpeg(int maxWidth = 1280, long jpegQuality = 78)
        {
            LastMaxWidth = maxWidth;
            LastJpegQuality = jpegQuality;
            return payload;
        }
    }

    private sealed class StubAiProviderClient : IAiProviderClient
    {
        public List<(AppConfig Cfg, string SystemPrompt, List<(string Role, string Content)> Messages, int ThinkingBudget)> TextCalls { get; } = new();
        public List<(AppConfig Cfg, string SystemPrompt, string UserPrompt, byte[] JpegBytes)> VisionCalls { get; } = new();
        public List<(AppConfig Cfg, string SystemPrompt, byte[] WavBytes, string? RequiredWakeWord, IReadOnlyList<AiConfigProposal> PendingProposals)> GeminiAudioCalls { get; } = new();
        public bool Disposed { get; private set; }

        public Func<AppConfig, string, List<(string Role, string Content)>, int, SentenceStreamSpeaker?, (bool Success, string Reply)>? OnText { get; set; }
        public Func<AppConfig, string, string, byte[], SentenceStreamSpeaker?, (bool Success, string Reply)>? OnVision { get; set; }
        public Func<AppConfig, string, byte[], string?, IReadOnlyList<AiConfigProposal>, SentenceStreamSpeaker?, List<(string Role, string Content)>?, (bool Success, string Reply)>? OnGeminiAudio { get; set; }
        public Func<AppConfig, byte[], (bool Success, string Transcript)>? OnWhisper { get; set; }
        public Func<string, string, string, (bool Success, List<string> Models, string Message)>? OnFetchModels { get; set; }

        public Task<(bool Success, string Reply)> SendTextRequestAsync(
            AppConfig cfg,
            string systemPrompt,
            List<(string Role, string Content)> messages,
            int thinkingBudget = 0,
            SentenceStreamSpeaker? streamSpeaker = null,
            CancellationToken ct = default)
        {
            TextCalls.Add((cfg, systemPrompt, new List<(string, string)>(messages), thinkingBudget));
            var res = OnText is not null
                ? OnText(cfg, systemPrompt, messages, thinkingBudget, streamSpeaker)
                : (true, "OK");
            return Task.FromResult(res);
        }

        public Task<(bool Success, string Reply)> SendVisionRequestAsync(
            AppConfig cfg,
            string systemPrompt,
            string userPrompt,
            byte[] jpegBytes,
            SentenceStreamSpeaker? streamSpeaker,
            CancellationToken ct = default)
        {
            VisionCalls.Add((cfg, systemPrompt, userPrompt, jpegBytes));
            var res = OnVision is not null
                ? OnVision(cfg, systemPrompt, userPrompt, jpegBytes, streamSpeaker)
                : (true, "Vision OK");
            return Task.FromResult(res);
        }

        public Task<(bool Success, string Reply)> SendGeminiAudioAsync(
            AppConfig cfg,
            string systemPrompt,
            byte[] wavBytes,
            string? requiredWakeWord,
            IReadOnlyList<AiConfigProposal> pendingProposals,
            SentenceStreamSpeaker? streamSpeaker = null,
            List<(string Role, string Content)>? history = null,
            CancellationToken ct = default)
        {
            GeminiAudioCalls.Add((cfg, systemPrompt, wavBytes, requiredWakeWord, pendingProposals));
            var res = OnGeminiAudio is not null
                ? OnGeminiAudio(cfg, systemPrompt, wavBytes, requiredWakeWord, pendingProposals, streamSpeaker, history)
                : (true, "Audio OK");
            return Task.FromResult(res);
        }

        public Task<(bool Success, string Transcript)> TranscribeWithWhisperAsync(
            AppConfig cfg,
            byte[] wavBytes,
            CancellationToken ct = default) =>
            Task.FromResult(OnWhisper is not null ? OnWhisper(cfg, wavBytes) : (true, "whisper text"));

        public (bool Success, string Transcript) TranscribeWithWindowsSpeech(
            byte[] wavBytes,
            string language,
            AppConfig? cfg = null,
            CancellationToken ct = default) =>
            (true, "windows speech text");

        public Task<(bool Success, List<string> Models, string Message)> FetchAvailableModelsAsync(
            string provider,
            string endpoint,
            string apiKey,
            CancellationToken ct = default) =>
            Task.FromResult(OnFetchModels is not null
                ? OnFetchModels(provider, endpoint, apiKey)
                : (true, new List<string> { "stub-model" }, "1"));

        public void Dispose() => Disposed = true;
    }

    private static async Task<string> ReceiveFullWebSocketTextAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16384];
        using var ms = new MemoryStream();
        while (true)
        {
            var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (result.MessageType == WebSocketMessageType.Close)
                break;
            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                break;
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private sealed class TestAiQueryFixture : IDisposable
    {
        public ShipState State => _watcher.State;
        public AiCopilotService Ai { get; }
        private readonly EliteFileWatcherService _watcher;
        private readonly BindingsService _bindings;
        private readonly InputSimulatorService _input;
        private readonly GameEventHub _hub;
        private readonly SpanshSystemDataService _spansh;
        private readonly CommunitySyncService _comm;
        private readonly GalnetService _galnet;
        private readonly GalaxyStatusService _galStatus;
        private readonly AlertService _alerts;
        private readonly PiperTtsService _piper;
        private readonly AlertSpeechService _speech;
        private readonly CockpitRadioService _radio;

        public TestAiQueryFixture(ConfigService cfg, GalpediaService galpedia, IAiProviderClient? providerClient = null)
        {
            _hub = new GameEventHub();
            _bindings = new BindingsService(cfg);
            _input = new InputSimulatorService(_bindings, cfg);
            _watcher = new EliteFileWatcherService(cfg, _input, _hub);
            _alerts = new AlertService(cfg, _watcher, _hub);
            _piper = new PiperTtsService();
            _speech = new AlertSpeechService(_alerts, cfg, _piper);
            _spansh = new SpanshSystemDataService(cfg, _watcher);
            _comm = new CommunitySyncService(cfg, _watcher, _hub);
            _galnet = new GalnetService();
            _galStatus = new GalaxyStatusService();
            _radio = new CockpitRadioService(cfg);
            Ai = new AiCopilotService(
                cfg, _watcher, _bindings, _input, _spansh, _comm, _galnet, _galStatus, _speech, _hub,
                eliteBgsWatchlist: null, ardentMarket: null, edastroCanonn: null, discord: null,
                frontierCapi: null, alertService: _alerts, providerClient: providerClient)
            {
                Galpedia = galpedia,
                CockpitRadio = _radio
            };
        }

        public void Dispose()
        {
            Ai.Dispose();
            _radio.Dispose();
            _galStatus.Dispose();
            _galnet.Dispose();
            _comm.Dispose();
            _spansh.Dispose();
            _speech.Dispose();
            _alerts.Dispose();
            _piper.Dispose();
            _watcher.Dispose();
            _input.Dispose();
        }
    }
}
