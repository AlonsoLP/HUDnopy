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
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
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

    private sealed class ManualTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private long _utcTicks = startUtc.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref _utcTicks, delta.Ticks);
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
        public bool Disposed { get; private set; }

        public Func<AppConfig, string, List<(string Role, string Content)>, int, SentenceStreamSpeaker?, (bool Success, string Reply)>? OnText { get; set; }
        public Func<AppConfig, string, string, byte[], SentenceStreamSpeaker?, (bool Success, string Reply)>? OnVision { get; set; }
        public Func<AppConfig, string, byte[], string?, IReadOnlyList<AiConfigProposal>, SentenceStreamSpeaker?, List<(string Role, string Content)>?, (bool Success, string Reply)>? OnGeminiAudio { get; set; }

        public Task<(bool Success, string Reply)> SendTextRequestAsync(
            AppConfig cfg,
            string systemPrompt,
            List<(string Role, string Content)> messages,
            int thinkingBudget = 0,
            SentenceStreamSpeaker? streamSpeaker = null,
            CancellationToken ct = default,
            int? maxTokensOverride = null)
        {
            _ = maxTokensOverride;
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
            CancellationToken ct = default,
            int? maxTokensOverride = null)
        {
            _ = maxTokensOverride;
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
            CancellationToken ct = default,
            int? maxTokensOverride = null,
            int? thinkingBudgetOverride = null)
        {
            _ = maxTokensOverride;
            _ = thinkingBudgetOverride;
            var res = OnGeminiAudio is not null
                ? OnGeminiAudio(cfg, systemPrompt, wavBytes, requiredWakeWord, pendingProposals, streamSpeaker, history)
                : (true, "Audio OK");
            return Task.FromResult(res);
        }

        public Task<(bool Success, string Transcript)> TranscribeWithWhisperAsync(
            AppConfig cfg,
            byte[] wavBytes,
            CancellationToken ct = default) =>
            Task.FromResult((true, "whisper text"));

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
            CancellationToken ct = default,
            string? interfaceLanguage = null) =>
            Task.FromResult((true, new List<string> { "stub-model" }, "1"));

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
        public EliteFileWatcherService Watcher => _watcher;
        public GameEventHub Hub => _hub;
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
            _watcher = new EliteFileWatcherService(cfg, _input, _hub, autoStart: false);
            _alerts = new AlertService(cfg, _watcher, _hub);
            _piper = new PiperTtsService();
            _speech = new AlertSpeechService(_alerts, cfg, _piper);
            _spansh = new SpanshSystemDataService(cfg, _watcher);
            _comm = new CommunitySyncService(cfg, _watcher, _hub);
            _galnet = new GalnetService();
            _galStatus = new GalaxyStatusService(autoStart: false);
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

    private sealed class TempTestDir : IDisposable
    {
        public string Path { get; }

        public TempTestDir(string prefix = "test")
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"hudnopy_{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Combine(params string[] parts)
        {
            string[] all = new string[parts.Length + 1];
            all[0] = Path;
            Array.Copy(parts, 0, all, 1, parts.Length);
            return System.IO.Path.Combine(all);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); } catch { }
        }
    }

    private sealed class MockHttpScope : IDisposable
    {
        private readonly Func<HttpMessageHandler>? _prevFactory;
        private readonly TimeProvider _prevRetryTimeProvider;
        private readonly TimeProvider _prevCircuitBreakerTimeProvider;

        public MockHttpScope(Func<HttpRequestMessage, HttpResponseMessage> responder, bool instantRetries = true)
            : this(() => new FakeHttpMessageHandler(responder), instantRetries)
        {
        }

        public MockHttpScope(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> asyncResponder, bool instantRetries = true)
            : this(() => new DelegateHttpMessageHandler(asyncResponder), instantRetries)
        {
        }

        private MockHttpScope(Func<HttpMessageHandler> factory, bool instantRetries)
        {
            _prevFactory = HttpClientHeaderDefaults.TestHttpHandlerFactory;
            _prevRetryTimeProvider = HttpClientHeaderDefaults.RetryTimeProvider;
            _prevCircuitBreakerTimeProvider = HttpClientHeaderDefaults.CircuitBreakerTimeProvider;
            HttpClientHeaderDefaults.TestHttpHandlerFactory = factory;
            if (instantRetries)
                HttpClientHeaderDefaults.RetryTimeProvider = new InstantTimeProvider();
            HttpClientHeaderDefaults.ResetCircuitBreakers();
        }

        public void Dispose()
        {
            HttpClientHeaderDefaults.TestHttpHandlerFactory = _prevFactory;
            HttpClientHeaderDefaults.RetryTimeProvider = _prevRetryTimeProvider;
            HttpClientHeaderDefaults.CircuitBreakerTimeProvider = _prevCircuitBreakerTimeProvider;
            HttpClientHeaderDefaults.ResetCircuitBreakers();
        }
    }

    private static int ReserveLoopbackPort()
    {
        using var tcp = new TcpListener(System.Net.IPAddress.Loopback, 0);
        tcp.Start();
        return ((System.Net.IPEndPoint)tcp.LocalEndpoint).Port;
    }

    private static HttpClient CreateLoopbackHttpClient(TimeSpan? timeout = null) =>
        new(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        })
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(10)
        };

    /// <summary>
    /// Shared headless core service stack for tests, disposing all components in reverse-dependency order.
    /// </summary>
    private sealed class TestCoreStack : IDisposable
    {
        public ConfigService Config { get; }
        public BindingsService Bindings { get; }
        public InputSimulatorService InputSim { get; }
        public GameEventHub Hub { get; }
        public EliteFileWatcherService Watcher { get; }
        public AlertService Alerts { get; }
        public PiperTtsService Piper { get; }
        public AlertSpeechService Speech { get; }
        public SpanshSystemDataService Spansh { get; }
        public CommunitySyncService Comm { get; }
        public GalnetService Galnet { get; }
        public GalaxyStatusService Galaxy { get; }
        public AiCopilotService Ai { get; }

        public TestCoreStack(
            ConfigService cfg,
            bool autoStartWatcher = false,
            EliteBgsWatchlistService? eliteBgsWatchlist = null,
            IAiProviderClient? providerClient = null)
        {
            Config = cfg;
            Bindings = new BindingsService(cfg);
            InputSim = new InputSimulatorService(Bindings, cfg);
            Hub = new GameEventHub();
            Watcher = new EliteFileWatcherService(cfg, InputSim, Hub, autoStart: autoStartWatcher);
            Alerts = new AlertService(cfg, Watcher, Hub);
            Piper = new PiperTtsService();
            Speech = new AlertSpeechService(Alerts, cfg, Piper);
            Spansh = new SpanshSystemDataService(cfg, Watcher);
            Comm = new CommunitySyncService(cfg, Watcher, Hub);
            Galnet = new GalnetService();
            Galaxy = new GalaxyStatusService(autoStart: false);
            Ai = new AiCopilotService(
                cfg,
                Watcher,
                Bindings,
                InputSim,
                Spansh,
                Comm,
                Galnet,
                Galaxy,
                Speech,
                Hub,
                eliteBgsWatchlist: eliteBgsWatchlist,
                ardentMarket: null,
                edastroCanonn: null,
                discord: null,
                frontierCapi: null,
                alertService: Alerts,
                providerClient: providerClient);
        }

        public WebServerService CreateWebServer(EliteBgsWatchlistService? eliteBgsWatchlist = null) =>
            new(Config, Watcher, Bindings, InputSim, Alerts, Spansh, Ai, Galaxy, Galnet, eliteBgsWatchlist);

        public void Dispose()
        {
            Ai.Dispose();
            Galaxy.Dispose();
            Galnet.Dispose();
            Comm.Dispose();
            Spansh.Dispose();
            Speech.Dispose();
            Alerts.Dispose();
            Piper.Dispose();
            Watcher.Dispose();
            InputSim.Dispose();
        }
    }

    private static JsonElement ParseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// Isolated Kestrel loopback host backed by a <see cref="TestCoreStack"/> for tests that exercise
    /// server configuration, auth modes, WebSockets, or routes reading server-owned state.
    /// </summary>
    private sealed class TestWebServerScope : IDisposable, IAsyncDisposable
    {
        public TestCoreStack Stack { get; }
        public WebServerService Server { get; }
        public HttpClient Http { get; }
        public int Port { get; }
        public string BaseUrl { get; }

        private TestWebServerScope(TestCoreStack stack, WebServerService server, int port, TimeSpan timeout)
        {
            Stack = stack;
            Server = server;
            Port = port;
            BaseUrl = $"https://127.0.0.1:{port}";
            Http = CreateLoopbackHttpClient(timeout);
        }

        public static async Task<TestWebServerScope> StartAsync(
            ConfigService cfg,
            string accessMode = "local",
            Action<WebServerService>? attach = null,
            bool autoStartWatcher = false,
            EliteBgsWatchlistService? eliteBgsWatchlist = null,
            IAiProviderClient? providerClient = null,
            TimeSpan? httpTimeout = null,
            Action<TestCoreStack, WebServerService>? attachWithStack = null)
        {
            cfg.Current.WebAccessMode = accessMode;
            for (int attempt = 1; ; attempt++)
            {
                int port = ReserveLoopbackPort();
                cfg.Current.WebServerPort = port;
                TestCoreStack? stack = null;
                WebServerService? server = null;
                try
                {
                    stack = new TestCoreStack(cfg, autoStartWatcher, eliteBgsWatchlist, providerClient);
                    server = stack.CreateWebServer(eliteBgsWatchlist);
                    attach?.Invoke(server);
                    attachWithStack?.Invoke(stack, server);
                    await server.StartAsync();
                    if (server.IsRunning)
                        return new TestWebServerScope(stack, server, port, httpTimeout ?? TimeSpan.FromSeconds(5));
                    if (attempt >= 3)
                        throw new InvalidOperationException($"TestWebServerScope failed to bind port {port}: {server.StatusMessage}");
                }
                catch
                {
                    server?.Dispose();
                    stack?.Dispose();
                    if (attempt >= 3)
                        throw;
                    continue;
                }
                server?.Dispose();
                stack?.Dispose();
            }
        }

        public void Dispose()
        {
            Http.Dispose();
            Server.Dispose();
            Stack.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            try { await Server.StopAsync(); } catch { }
            Server.Dispose();
            Stack.Dispose();
        }
    }

    /// <summary>
    /// Lazily initialized warm Kestrel loopback host shared across v0.8.0 feature REST tests whose
    /// endpoints only read attached feature services, avoiding repeated server boot overhead.
    /// </summary>
    private static class SharedRestWebHost
    {
        private static readonly SemaphoreSlim Gate = new(1, 1);
        private static TempTestDir? _tempDir;
        private static TestCoreStack? _stack;
        private static WebServerService? _server;
        private static HttpClient? _http;
        private static string _baseUrl = "";

        public sealed class RestLease : IDisposable
        {
            public WebServerService Server { get; }
            public HttpClient Http { get; }
            public string BaseUrl { get; }

            public RestLease(WebServerService server, HttpClient http, string baseUrl)
            {
                Server = server;
                Http = http;
                BaseUrl = baseUrl;
            }

            public void Dispose() => ResetAttachments(Server);
        }

        public static async Task<RestLease> LeaseAsync(Action<WebServerService>? attach = null)
        {
            await Gate.WaitAsync();
            try
            {
                if (_server is null || _http is null)
                {
                    for (int attempt = 1; ; attempt++)
                    {
                        var tempDir = new TempTestDir("shared_rest_host");
                        var cfg = CreateIsolatedConfig(tempDir.Path);
                        int port = ReserveLoopbackPort();
                        cfg.Current.WebAccessMode = "local";
                        cfg.Current.WebServerPort = port;
                        cfg.Current.EnableAiCopilot = false;
                        cfg.Current.AiSpeakReplies = false;

                        TestCoreStack? stack = null;
                        WebServerService? server = null;
                        try
                        {
                            stack = new TestCoreStack(cfg, autoStartWatcher: false);
                            server = stack.CreateWebServer();
                            await server.StartAsync();
                            if (server.IsRunning)
                            {
                                _tempDir = tempDir;
                                _stack = stack;
                                _server = server;
                                _http = CreateLoopbackHttpClient(TimeSpan.FromSeconds(5));
                                _baseUrl = $"https://127.0.0.1:{port}";
                                break;
                            }
                            if (attempt >= 3)
                                throw new InvalidOperationException($"SharedRestWebHost failed to bind port {port}: {server.StatusMessage}");
                        }
                        catch
                        {
                            server?.Dispose();
                            stack?.Dispose();
                            tempDir.Dispose();
                            if (attempt >= 3)
                                throw;
                            continue;
                        }
                        server?.Dispose();
                        stack?.Dispose();
                        tempDir.Dispose();
                    }
                }

                ResetAttachments(_server);
                try
                {
                    attach?.Invoke(_server);
                }
                catch
                {
                    ResetAttachments(_server);
                    throw;
                }
                return new RestLease(_server, _http, _baseUrl);
            }
            finally
            {
                Gate.Release();
            }
        }

        public static async Task ShutdownAsync()
        {
            await Gate.WaitAsync();
            try
            {
                var server = _server;
                var http = _http;
                var stack = _stack;
                var tempDir = _tempDir;

                _server = null;
                _http = null;
                _stack = null;
                _tempDir = null;
                _baseUrl = "";

                if (server is not null)
                {
                    ResetAttachments(server);
                    try { await server.StopAsync(); } catch { }
                    server.Dispose();
                }
                http?.Dispose();
                stack?.Dispose();
                tempDir?.Dispose();
            }
            finally
            {
                Gate.Release();
            }
        }

        private static void ResetAttachments(WebServerService server)
        {
            server.CockpitRadio = null;
            server.OutfittingComparator = null;
            server.ShipAutonomy = null;
            server.RebuyAudit = null;
            server.CanopyBreach = null;
            server.GroundCz = null;
            server.FlightChecklist = null;
            server.HeadTracking = null;
            server.BindsLauncher = null;
            server.SystemHealth = null;
            server.PlanetaryNav = null;
            server.RouteFeeder = null;
            server.CarrierAnalytics = null;
            server.AntiXenoTactical = null;
            server.SmugglingAndRareGoods = null;
            server.CommanderProfiles = null;
            server.FieldNotes = null;
            server.GalnetPlayer = null;
            server.CockpitSoundboard = null;
            server.SpecializedVision = null;
            server.PowerplayTactical = null;
            server.WingSync = null;
            server.FlightRecorder = null;
            server.DeclarativePlugins = null;
            server.TacticalEncounters = null;
            server.SessionLedger = null;
            server.RavenColonial = null;
            server.Galpedia = null;
            server.SpanshFactionsDump = null;
            server.CommanderLogbook = null;
            server.ScreenshotManager = null;
            server.StreamerPrivacy = null;
            server.JournalArchiver = null;
            server.ShipIntegrity = null;
            server.AsteroidRespawns = null;
            server.CommsHub = null;
            server.NotorietyTracker = null;
            server.SlfCrewTracker = null;
            server.CombatPostMortem = null;
            server.BuckyballTimer = null;
            server.AfkGuardian = null;
            server.CadetTutor = null;
            server.CqcTracker = null;
            server.CodexTracker = null;
            server.LoreRadar = null;
            server.IsDesktopAiHandsFreeActive = false;
            server.SetStatusBarMessage("");
            server.SetActiveSpanshRoute(null);
        }
    }

    private sealed class FakeScreenshotConverter : IScreenshotImageConverter
    {
        public int ConvertCalls { get; private set; }

        public bool ConvertBmp(string sourceBmpPath, string targetPath, string format, int jpegQuality, ScreenshotMetadata metadata, out string errorMessage)
        {
            ConvertCalls++;
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            File.WriteAllBytes(targetPath, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            errorMessage = "";
            return true;
        }
    }
}
