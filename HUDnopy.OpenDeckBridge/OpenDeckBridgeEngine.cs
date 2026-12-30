// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.OpenDeckBridge/OpenDeckBridgeEngine.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Dual-WebSocket OpenAction bridge linking OpenDeck/Elgato/clones
//              to HUDnopy's loopback /ws/hardware & /api/hardware/* endpoints.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Services;

namespace HUDnopy.OpenDeckBridge;

internal sealed class ContextBinding : IDisposable
{
    public required string Context { get; init; }
    public required string ActionUuid { get; init; }
    public readonly object Sync = new();
    private BridgeActionSettings _settings = new();
    public string LastSvg { get; set; } = "";
    public string? PendingSvg { get; set; }
    public string LastFeedbackKey { get; set; } = "";
    public long LastImageSentTickMs { get; set; }
    public long SendSeq { get; set; }
    public int PipCycleIndex { get; set; }
    public bool PendingPipCycle { get; set; }
    public int PendingVolumeDelta { get; set; }
    public int PendingStepDelta { get; set; }
    public long KeyDownTickMs { get; set; }
    public bool LongPressTriggered { get; set; }
    public Timer? FlushTimer { get; set; }
    public Timer? DialTimer { get; set; }
    public Timer? LongPressTimer { get; set; }
    public bool Removed { get; set; }

    public BridgeActionSettings GetSettings()
    {
        lock (Sync)
            return _settings;
    }

    public void SetSettings(BridgeActionSettings settings)
    {
        lock (Sync)
            _settings = settings;
    }

    public void Dispose()
    {
        Timer? flush;
        Timer? dial;
        Timer? longPress;
        lock (Sync)
        {
            Removed = true;
            flush = FlushTimer;
            FlushTimer = null;
            dial = DialTimer;
            DialTimer = null;
            longPress = LongPressTimer;
            LongPressTimer = null;
            PendingSvg = null;
            PendingVolumeDelta = 0;
            PendingStepDelta = 0;
            PendingPipCycle = false;
            KeyDownTickMs = 0;
            LongPressTriggered = false;
        }
        flush?.Dispose();
        dial?.Dispose();
        longPress?.Dispose();
    }
}

/// <summary>
/// Tracks per-context SVG diff caching and a 150 ms per-key throttle with trailing-edge
/// deferral so rapid updates never leave LCD keys stuck on stale state.
/// </summary>
internal static class TileRenderThrottle
{
    public const int MinIntervalMs = 150;

    public static bool TryClaimSend(ContextBinding binding, string svg, long nowTickMs, bool force, out int deferMs, out long sendSeq)
    {
        deferMs = 0;
        sendSeq = 0;
        lock (binding.Sync)
        {
            if (binding.Removed)
                return false;
            if (!force && string.Equals(binding.LastSvg, svg, StringComparison.Ordinal))
            {
                binding.PendingSvg = null;
                return false;
            }
            long elapsed = nowTickMs - binding.LastImageSentTickMs;
            if (!force && binding.LastImageSentTickMs != 0 && elapsed < MinIntervalMs)
            {
                binding.PendingSvg = svg;
                deferMs = (int)Math.Clamp(MinIntervalMs - elapsed, 10, MinIntervalMs);
                return false;
            }
            binding.PendingSvg = null;
            binding.LastSvg = svg;
            binding.LastImageSentTickMs = nowTickMs;
            sendSeq = ++binding.SendSeq;
            return true;
        }
    }

    public static bool TryTakePendingSvg(ContextBinding binding, long nowTickMs, out string? svg, out long sendSeq)
    {
        svg = null;
        sendSeq = 0;
        lock (binding.Sync)
        {
            if (binding.Removed || binding.PendingSvg is null)
                return false;
            string pending = binding.PendingSvg;
            binding.PendingSvg = null;
            if (string.Equals(binding.LastSvg, pending, StringComparison.Ordinal))
                return false;
            binding.LastSvg = pending;
            binding.LastImageSentTickMs = nowTickMs;
            svg = pending;
            sendSeq = ++binding.SendSeq;
            return true;
        }
    }

    public static void Reset(ContextBinding binding)
    {
        lock (binding.Sync)
        {
            binding.LastSvg = "";
            binding.PendingSvg = null;
            binding.LastFeedbackKey = "";
            binding.LastImageSentTickMs = 0;
        }
    }
}

internal sealed class OpenDeckBridgeEngine : IDisposable
{
    private const string ActionKeyUuid = "com.hudnopy.deck.action";
    private const string MonitorKeyUuid = "com.hudnopy.deck.monitor";
    private const string DialUuid = "com.hudnopy.deck.dial";
    private const string AlertsUuid = "com.hudnopy.deck.alerts";
    private const int MaxHttpResponseBytes = 256 * 1024;

    private static readonly string[] PipCycleOrder = ["balanced", "combat", "tank", "escape", "explore", "mining"];
    private static readonly TimeSpan[] ReconnectBackoff = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)];

    private readonly OpenDeckLaunchArgs _launchArgs;
    private readonly BridgeConfigFile _staticConfig;
    private readonly BridgeHostProfile _hostProfile;
    private readonly ConcurrentDictionary<string, ContextBinding> _contexts = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _openDeckSendLock = new(1, 1);
    private readonly object _httpCacheLock = new();

    private HttpClient? _cachedHttpClient;
    private string _cachedHttpThumbprint = "";
    private readonly System.Collections.Generic.List<HttpClient> _retiredHttpClients = new();
    private ClientWebSocket? _openDeckWs;
    private BridgeHardwareState? _latestState;
    private CancellationToken _sessionCt;
    private int _disposed;

    public OpenDeckBridgeEngine(OpenDeckLaunchArgs launchArgs, BridgeConfigFile staticConfig)
    {
        _launchArgs = launchArgs ?? throw new ArgumentNullException(nameof(launchArgs));
        _staticConfig = staticConfig ?? throw new ArgumentNullException(nameof(staticConfig));
        _hostProfile = BridgeConfigLoader.ParseHostInfo(launchArgs.InfoJson);
    }

    private string ResolveImageEncoding(ContextBinding binding)
    {
        string? mode = binding.GetSettings().ImageEncoding;
        if (string.Equals(mode, "png", StringComparison.OrdinalIgnoreCase))
            return "png";
        if (string.Equals(mode, "base64", StringComparison.OrdinalIgnoreCase))
            return "base64";
        if (string.Equals(mode, "utf8", StringComparison.OrdinalIgnoreCase))
            return "utf8";
        return _hostProfile.PreferBase64Svg ? "base64" : "utf8";
    }

    private Task SendHostLogAsync(string message, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(message))
            return Task.CompletedTask;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(
            new OpenDeckLogMessage("logMessage", new OpenDeckLogPayload($"[HUDnopy] {message}")),
            BridgeJsonContext.Default.OpenDeckLogMessage);
        return SendOpenDeckBytesAsync(bytes, ct);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _sessionCt = linkedCts.Token;
        ClientWebSocket? openDeckWs = null;

        try
        {
            var hostUri = new Uri($"ws://127.0.0.1:{_launchArgs.Port}");
            int[] retryDelaysMs = [0, 150, 350, 700];
            for (int attempt = 0; attempt < retryDelaysMs.Length; attempt++)
            {
                if (retryDelaysMs[attempt] > 0)
                    await Task.Delay(retryDelaysMs[attempt], linkedCts.Token).ConfigureAwait(false);
                var candidate = new ClientWebSocket();
                try
                {
                    await candidate.ConnectAsync(hostUri, linkedCts.Token).ConfigureAwait(false);
                    openDeckWs = candidate;
                    break;
                }
                catch (Exception ex) when (ex is WebSocketException or HttpRequestException && attempt + 1 < retryDelaysMs.Length && !linkedCts.IsCancellationRequested)
                {
                    candidate.Dispose();
                }
                catch
                {
                    candidate.Dispose();
                    throw;
                }
            }
            if (openDeckWs is null)
                return;

            Volatile.Write(ref _openDeckWs, openDeckWs);

            byte[] regBytes = JsonSerializer.SerializeToUtf8Bytes(
                new OpenDeckRegisterMessage(_launchArgs.RegisterEvent, _launchArgs.PluginUuid),
                BridgeJsonContext.Default.OpenDeckRegisterMessage);
            await SendOpenDeckBytesAsync(regBytes, linkedCts.Token).ConfigureAwait(false);

            Task hudLoop = RunHudnopyTelemetryLoopAsync(linkedCts.Token);
            Task hostLoop = RunOpenDeckReceiveLoopAsync(openDeckWs, linkedCts.Token);

            await Task.WhenAny(hudLoop, hostLoop).ConfigureAwait(false);
            try { linkedCts.Cancel(); } catch { }
            try { await Task.WhenAll(hudLoop, hostLoop).ConfigureAwait(false); } catch { }
        }
        finally
        {
            try { linkedCts.Cancel(); } catch { }
            Volatile.Write(ref _openDeckWs, null);
            try { openDeckWs?.Dispose(); } catch { }
            DisposeAllContextTimers();
        }
    }

    private void DisposeAllContextTimers()
    {
        foreach (var (_, binding) in _contexts)
            binding.Dispose();
        _contexts.Clear();
    }

    private async Task RunOpenDeckReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        byte[] buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            ms.SetLength(0);
            WebSocketReceiveResult res;
            do
            {
                res = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                if (res.MessageType == WebSocketMessageType.Close)
                    return;
                if (ms.Length + res.Count > 512 * 1024)
                    return;
                ms.Write(buffer, 0, res.Count);
            }
            while (!res.EndOfMessage);

            if (res.MessageType != WebSocketMessageType.Text || ms.Length == 0)
                continue;

            try
            {
                using var doc = JsonDocument.Parse(ms.GetBuffer().AsMemory(0, (int)ms.Length));
                HandleOpenDeckMessage(doc.RootElement, ct);
            }
            catch (JsonException) { }
        }
    }

    private void HandleOpenDeckMessage(JsonElement root, CancellationToken ct)
    {
        if (!root.TryGetProperty("event", out var evProp) || evProp.ValueKind != JsonValueKind.String)
            return;
        string ev = evProp.GetString() ?? "";
        string action = root.TryGetProperty("action", out var actProp) && actProp.ValueKind == JsonValueKind.String ? actProp.GetString() ?? "" : "";
        string context = root.TryGetProperty("context", out var ctxProp) && ctxProp.ValueKind == JsonValueKind.String ? ctxProp.GetString() ?? "" : "";

        switch (ev)
        {
            case "willAppear":
                if (!string.IsNullOrEmpty(context))
                {
                    var binding = new ContextBinding
                    {
                        Context = context,
                        ActionUuid = action
                    };
                    binding.SetSettings(ReadSettingsFromPayload(root));
                    if (_contexts.TryRemove(context, out var oldBinding))
                        oldBinding.Dispose();
                    _contexts[context] = binding;
                    _ = SafeBackgroundAsync(() => RenderContextAsync(binding, Volatile.Read(ref _latestState), force: true, ct));
                }
                break;

            case "willDisappear":
                if (!string.IsNullOrEmpty(context) && _contexts.TryRemove(context, out var removed))
                    removed.Dispose();
                break;

            case "didReceiveSettings":
                if (!string.IsNullOrEmpty(context) && _contexts.TryGetValue(context, out var existing))
                {
                    var prevMode = NormalizeDialMode(existing.GetSettings().DialMode);
                    var nextSettings = ReadSettingsFromPayload(root);
                    existing.SetSettings(nextSettings);
                    Timer? lpToStop;
                    Timer? dialToStop = null;
                    bool modeChanged = !string.Equals(prevMode, NormalizeDialMode(nextSettings.DialMode), StringComparison.Ordinal);
                    lock (existing.Sync)
                    {
                        existing.KeyDownTickMs = 0;
                        existing.LongPressTriggered = false;
                        lpToStop = existing.LongPressTimer;
                        existing.LongPressTimer = null;
                        if (modeChanged)
                        {
                            existing.PendingVolumeDelta = 0;
                            existing.PendingStepDelta = 0;
                            existing.PendingPipCycle = false;
                            dialToStop = existing.DialTimer;
                            existing.DialTimer = null;
                        }
                    }
                    lpToStop?.Dispose();
                    dialToStop?.Dispose();
                    TileRenderThrottle.Reset(existing);
                    _ = SafeBackgroundAsync(() => RenderContextAsync(existing, Volatile.Read(ref _latestState), force: true, ct));
                }
                break;

            case "keyDown":
                if (!string.IsNullOrEmpty(context) && _contexts.TryGetValue(context, out var keyBinding))
                    _ = SafeBackgroundAsync(() => HandleKeyDownAsync(keyBinding, ct));
                break;

            case "keyUp":
                if (!string.IsNullOrEmpty(context) && _contexts.TryGetValue(context, out var keyUpBinding))
                    _ = SafeBackgroundAsync(() => HandleKeyUpAsync(keyUpBinding, ct));
                break;

            case "dialRotate":
                if (!string.IsNullOrEmpty(context) && _contexts.TryGetValue(context, out var dialBinding))
                {
                    int ticks = 0;
                    if (root.TryGetProperty("payload", out var payload) && payload.TryGetProperty("ticks", out var ticksProp) && ticksProp.TryGetInt32(out int t))
                        ticks = t;
                    if (ticks != 0)
                        HandleDialRotate(dialBinding, ticks, ct);
                }
                break;

            case "dialDown":
                if (!string.IsNullOrEmpty(context) && _contexts.TryGetValue(context, out var dialDownBinding))
                    _ = SafeBackgroundAsync(() => HandleDialDownAsync(dialDownBinding, ct));
                break;

            case "dialUp":
                if (!string.IsNullOrEmpty(context) && _contexts.TryGetValue(context, out var dialUpBinding))
                    _ = SafeBackgroundAsync(() => HandleDialUpAsync(dialUpBinding, ct));
                break;

            case "touchTap":
                if (!string.IsNullOrEmpty(context) && _contexts.TryGetValue(context, out var pushBinding))
                    _ = SafeBackgroundAsync(() => HandleDialPressAsync(pushBinding, ct));
                break;

            case "systemDidWakeUp":
            case "deviceDidConnect":
                foreach (var (_, ctxBinding) in _contexts)
                    TileRenderThrottle.Reset(ctxBinding);
                _ = SafeBackgroundAsync(() => RenderAllContextsAsync(Volatile.Read(ref _latestState), force: true, ct));
                break;

            case "sendToPlugin":
                if (!string.IsNullOrEmpty(context))
                {
                    if (root.TryGetProperty("payload", out var p) && p.ValueKind == JsonValueKind.Object)
                    {
                        string cmd = p.TryGetProperty("cmd", out var cmdProp) && cmdProp.ValueKind == JsonValueKind.String
                            ? cmdProp.GetString() ?? ""
                            : "";
                        if (cmd.Equals("getCatalog", StringComparison.OrdinalIgnoreCase))
                        {
                            _ = SafeBackgroundAsync(() => ForwardCatalogToPropertyInspectorAsync(action, context, ct));
                        }
                        else if (cmd.Equals("previewIcon", StringComparison.OrdinalIgnoreCase))
                        {
                            string iconKey = p.TryGetProperty("iconKey", out var ikProp) && ikProp.ValueKind == JsonValueKind.String
                                ? ikProp.GetString() ?? "led"
                                : "led";
                            string? imageEnc = p.TryGetProperty("imageEncoding", out var ieProp) && ieProp.ValueKind == JsonValueKind.String
                                ? ieProp.GetString()
                                : null;
                            string? customTitle = p.TryGetProperty("customTitle", out var ctProp) && ctProp.ValueKind == JsonValueKind.String
                                ? ctProp.GetString()
                                : null;
                            string? actType = p.TryGetProperty("actionType", out var actTypeProp) && actTypeProp.ValueKind == JsonValueKind.String
                                ? actTypeProp.GetString()
                                : null;
                            string? actId = p.TryGetProperty("actionId", out var actIdProp) && actIdProp.ValueKind == JsonValueKind.String
                                ? actIdProp.GetString()
                                : null;
                            _ = SafeBackgroundAsync(() => SendPreviewIconToPropertyInspectorAsync(action, context, iconKey, imageEnc, customTitle, actType, actId, ct));
                        }
                        else if (cmd.Equals("testAction", StringComparison.OrdinalIgnoreCase))
                        {
                            string aType = p.TryGetProperty("actionType", out var atProp) && atProp.ValueKind == JsonValueKind.String
                                ? atProp.GetString() ?? "bind"
                                : "bind";
                            string? aId = p.TryGetProperty("actionId", out var aiProp) && aiProp.ValueKind == JsonValueKind.String
                                ? aiProp.GetString()
                                : null;
                            _ = SafeBackgroundAsync(() => TestActionFromPropertyInspectorAsync(action, context, aType, aId, ct));
                        }
                    }
                }
                break;
        }
    }

    private static bool HasLongPressConfigured(BridgeActionSettings s) =>
        !string.IsNullOrWhiteSpace(s.LongPressActionType) &&
        !s.LongPressActionType.Trim().Equals("none", StringComparison.OrdinalIgnoreCase);

    private static BridgeActionRequest? BuildActionRequest(string? rawType, string? rawId)
    {
        string type = string.IsNullOrWhiteSpace(rawType) ? "bind" : rawType.Trim().ToLowerInvariant();
        string? id = string.IsNullOrWhiteSpace(rawId) ? null : rawId.Trim();

        switch (type)
        {
            case "alerts_dismiss":
            case "macro_cancel":
            case "radio_toggle":
            case "tts_stop":
            case "route_copy_next":
            case "flight_recorder_toggle":
            case "checklist_reset":
                return new BridgeActionRequest(type);

            case "pip_preset":
                return new BridgeActionRequest(type, Id: id ?? "balanced");

            case "covas_quick":
                return new BridgeActionRequest(type, Id: id ?? "status");

            case "route_step":
            case "radio_station_step":
                return new BridgeActionRequest(type, Id: id ?? "next");

            case "audio_mute_toggle":
                return new BridgeActionRequest(type, Id: id ?? "master");

            case "bind":
            case "radio_station":
            case "comms_preset":
                return id is null ? null : new BridgeActionRequest(type, Id: id);

            default:
                return new BridgeActionRequest(type, Id: id);
        }
    }

    private Task HandleKeyDownAsync(ContextBinding binding, CancellationToken ct)
    {
        if (binding.ActionUuid.Equals(AlertsUuid, StringComparison.OrdinalIgnoreCase))
            return DispatchActionAsync(binding.Context, new BridgeActionRequest("alerts_dismiss"), ct, showOkOnSuccess: true);

        if (binding.ActionUuid.Equals(MonitorKeyUuid, StringComparison.OrdinalIgnoreCase))
            return Task.CompletedTask;

        var s = binding.GetSettings();
        if (!HasLongPressConfigured(s))
        {
            var req = BuildActionRequest(s.ActionType, s.ActionId);
            return req is null ? Task.CompletedTask : DispatchActionAsync(binding.Context, req, ct, showOkOnSuccess: true);
        }

        int holdMs = Math.Clamp(s.LongPressMs ?? 600, 300, 3000);
        lock (binding.Sync)
        {
            if (binding.Removed || Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
                return Task.CompletedTask;
            binding.KeyDownTickMs = Environment.TickCount64;
            binding.LongPressTriggered = false;
            if (binding.LongPressTimer is null)
                binding.LongPressTimer = new Timer(_ => OnLongPressTimerFired(binding), null, holdMs, Timeout.Infinite);
            else
                binding.LongPressTimer.Change(holdMs, Timeout.Infinite);
        }
        return Task.CompletedTask;
    }

    private Task HandleKeyUpAsync(ContextBinding binding, CancellationToken ct)
    {
        if (binding.ActionUuid.Equals(AlertsUuid, StringComparison.OrdinalIgnoreCase) ||
            binding.ActionUuid.Equals(MonitorKeyUuid, StringComparison.OrdinalIgnoreCase))
        {
            return Task.CompletedTask;
        }

        BridgeActionSettings? settings = null;
        Timer? lpTimer;
        lock (binding.Sync)
        {
            lpTimer = binding.LongPressTimer;
            binding.LongPressTimer = null;
            if (binding.Removed || binding.KeyDownTickMs == 0)
            {
                binding.LongPressTriggered = false;
            }
            else if (binding.LongPressTriggered)
            {
                binding.KeyDownTickMs = 0;
                binding.LongPressTriggered = false;
            }
            else
            {
                binding.KeyDownTickMs = 0;
                settings = binding.GetSettings();
            }
        }
        lpTimer?.Dispose();
        if (settings is null)
            return Task.CompletedTask;

        var req = BuildActionRequest(settings.ActionType, settings.ActionId);
        return req is null ? Task.CompletedTask : DispatchActionAsync(binding.Context, req, ct, showOkOnSuccess: true);
    }

    private void OnLongPressTimerFired(ContextBinding binding)
    {
        try
        {
            BridgeActionSettings? settings;
            lock (binding.Sync)
            {
                if (binding.Removed || Volatile.Read(ref _disposed) != 0 || binding.KeyDownTickMs == 0 || binding.LongPressTriggered)
                    return;
                binding.LongPressTriggered = true;
                binding.KeyDownTickMs = 0;
                settings = binding.GetSettings();
            }
            CancellationToken ct = _sessionCt;
            if (ct.IsCancellationRequested || !HasLongPressConfigured(settings))
                return;
            var req = BuildActionRequest(settings.LongPressActionType, settings.LongPressActionId);
            if (req is not null)
                _ = SafeBackgroundAsync(() => DispatchActionAsync(binding.Context, req, ct, showOkOnSuccess: true));
        }
        catch
        {
            // Never let a thread-pool timer callback terminate the bridge process.
        }
    }

    private static string NormalizeDialMode(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? "radio_volume" : raw.Trim().ToLowerInvariant();

    private void HandleDialRotate(ContextBinding binding, int ticks, CancellationToken ct)
    {
        var settings = binding.GetSettings();
        string mode = NormalizeDialMode(settings.DialMode);
        if (mode == "pip_cycle")
        {
            lock (binding.Sync)
            {
                if (binding.Removed || Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
                    return;
                int dir = ticks > 0 ? 1 : -1;
                binding.PipCycleIndex = (binding.PipCycleIndex + dir + PipCycleOrder.Length) % PipCycleOrder.Length;
                binding.PendingPipCycle = true;
                if (binding.DialTimer is null)
                    binding.DialTimer = new Timer(_ => FlushCoalescedDial(binding), null, 85, Timeout.Infinite);
                else
                    binding.DialTimer.Change(85, Timeout.Infinite);
            }
            return;
        }

        if (mode is "radio_station_cycle" or "route_step")
        {
            lock (binding.Sync)
            {
                if (binding.Removed || Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
                    return;
                binding.PendingStepDelta = Math.Clamp(binding.PendingStepDelta + ticks, -10, 10);
                if (binding.DialTimer is null)
                    binding.DialTimer = new Timer(_ => FlushCoalescedDial(binding), null, 85, Timeout.Infinite);
                else
                    binding.DialTimer.Change(85, Timeout.Infinite);
            }
            return;
        }

        int step = Math.Clamp(settings.DialStep ?? 5, 1, 25);
        int delta = (int)Math.Clamp((long)ticks * step, -50L, 50L);
        lock (binding.Sync)
        {
            if (binding.Removed || Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
                return;
            binding.PendingVolumeDelta = Math.Clamp(binding.PendingVolumeDelta + delta, -50, 50);
            if (binding.DialTimer is null)
                binding.DialTimer = new Timer(_ => FlushCoalescedDial(binding), null, 50, Timeout.Infinite);
            else
                binding.DialTimer.Change(50, Timeout.Infinite);
        }
    }

    private void FlushCoalescedDial(ContextBinding binding)
    {
        try
        {
            int delta;
            int stepDelta;
            bool sendPip;
            string pipPreset;
            string mode;
            lock (binding.Sync)
            {
                if (binding.Removed || Volatile.Read(ref _disposed) != 0)
                    return;
                mode = NormalizeDialMode(binding.GetSettings().DialMode);
                sendPip = mode == "pip_cycle" && binding.PendingPipCycle;
                binding.PendingPipCycle = false;
                pipPreset = PipCycleOrder[binding.PipCycleIndex];
                delta = mode is "radio_volume" or "master_volume" or "voice_volume" ? binding.PendingVolumeDelta : 0;
                binding.PendingVolumeDelta = 0;
                stepDelta = mode is "radio_station_cycle" or "route_step" ? binding.PendingStepDelta : 0;
                binding.PendingStepDelta = 0;
            }
            CancellationToken ct = _sessionCt;
            if (ct.IsCancellationRequested)
                return;
            if (sendPip)
            {
                _ = SafeBackgroundAsync(() => DispatchActionAsync(binding.Context, new BridgeActionRequest("pip_preset", Id: pipPreset), ct, showOkOnSuccess: false));
                return;
            }
            if (stepDelta != 0)
            {
                int dir = Math.Sign(stepDelta);
                if (mode == "radio_station_cycle")
                    _ = SafeBackgroundAsync(() => DispatchActionAsync(binding.Context, new BridgeActionRequest("radio_station_step", Delta: dir), ct, showOkOnSuccess: false));
                else if (mode == "route_step")
                    _ = SafeBackgroundAsync(() => DispatchActionAsync(binding.Context, new BridgeActionRequest("route_step", Delta: dir), ct, showOkOnSuccess: false));
                return;
            }
            if (delta == 0)
                return;
            BridgeActionRequest? volReq = mode switch
            {
                "radio_volume" => new BridgeActionRequest("radio_volume", Delta: delta),
                "master_volume" => new BridgeActionRequest("audio_volume", Id: "master", Delta: delta),
                "voice_volume" => new BridgeActionRequest("audio_volume", Id: "voice", Delta: delta),
                _ => null
            };
            if (volReq is not null)
                _ = SafeBackgroundAsync(() => DispatchActionAsync(binding.Context, volReq, ct, showOkOnSuccess: false));
        }
        catch
        {
            // Never let a thread-pool timer callback terminate the bridge process.
        }
    }

    private Task HandleDialDownAsync(ContextBinding binding, CancellationToken ct)
    {
        var s = binding.GetSettings();
        if (!HasLongPressConfigured(s))
            return HandleDialPressAsync(binding, ct);

        int holdMs = Math.Clamp(s.LongPressMs ?? 600, 300, 3000);
        lock (binding.Sync)
        {
            if (binding.Removed || Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
                return Task.CompletedTask;
            binding.KeyDownTickMs = Environment.TickCount64;
            binding.LongPressTriggered = false;
            if (binding.LongPressTimer is null)
                binding.LongPressTimer = new Timer(_ => OnLongPressTimerFired(binding), null, holdMs, Timeout.Infinite);
            else
                binding.LongPressTimer.Change(holdMs, Timeout.Infinite);
        }
        return Task.CompletedTask;
    }

    private Task HandleDialUpAsync(ContextBinding binding, CancellationToken ct)
    {
        bool dispatchShort = false;
        Timer? lpTimer;
        lock (binding.Sync)
        {
            lpTimer = binding.LongPressTimer;
            binding.LongPressTimer = null;
            if (binding.Removed || binding.KeyDownTickMs == 0)
            {
                binding.LongPressTriggered = false;
            }
            else if (binding.LongPressTriggered)
            {
                binding.KeyDownTickMs = 0;
                binding.LongPressTriggered = false;
            }
            else
            {
                binding.KeyDownTickMs = 0;
                dispatchShort = true;
            }
        }
        lpTimer?.Dispose();
        return dispatchShort ? HandleDialPressAsync(binding, ct) : Task.CompletedTask;
    }

    private Task HandleDialPressAsync(ContextBinding binding, CancellationToken ct)
    {
        var settings = binding.GetSettings();
        string mode = NormalizeDialMode(settings.DialMode);
        if (mode == "pip_cycle")
        {
            lock (binding.Sync)
            {
                binding.PipCycleIndex = 0;
                binding.PendingPipCycle = false;
            }
            return DispatchActionAsync(binding.Context, new BridgeActionRequest("pip_preset", Id: "balanced"), ct, showOkOnSuccess: true);
        }
        if (mode == "master_volume")
            return DispatchActionAsync(binding.Context, new BridgeActionRequest("audio_mute_toggle", Id: "master"), ct, showOkOnSuccess: true);
        if (mode == "voice_volume")
            return DispatchActionAsync(binding.Context, new BridgeActionRequest("audio_mute_toggle", Id: "voice"), ct, showOkOnSuccess: true);
        if (mode == "route_step")
            return DispatchActionAsync(binding.Context, new BridgeActionRequest("route_copy_next"), ct, showOkOnSuccess: true);
        return DispatchActionAsync(binding.Context, new BridgeActionRequest("radio_toggle"), ct, showOkOnSuccess: true);
    }

    private async Task RunHudnopyTelemetryLoopAsync(CancellationToken ct)
    {
        int attempt = 0;
        bool offlineRendered = false;
        while (!ct.IsCancellationRequested)
        {
            var endpoint = BridgeConfigLoader.ResolveEndpoint(_staticConfig);
            if (endpoint.CertSha256.Length != 64)
            {
                // Avoid guaranteed-fail TLS handshakes until HUDnopy writes a valid SHA-256 certificate thumbprint.
                if (!offlineRendered)
                {
                    await SendHostLogAsync("Missing or invalid HUDnopy TLS certificate thumbprint; waiting for discovery file.", ct).ConfigureAwait(false);
                    Volatile.Write(ref _latestState, null);
                    await RenderAllContextsAsync(null, force: true, ct).ConfigureAwait(false);
                    offlineRendered = true;
                }
                int waitSec = Math.Min(15, 2 + attempt);
                attempt = Math.Min(attempt + 1, 13);
                try { await Task.Delay(TimeSpan.FromSeconds(waitSec), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }
            try
            {
                using var ws = new ClientWebSocket();
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                ws.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                    BridgeConfigLoader.ValidatePinnedCertificate(cert as X509Certificate2, endpoint.CertSha256, errors);

                var uri = new Uri($"wss://127.0.0.1:{endpoint.Port}/ws/hardware");
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(4));
                await ws.ConnectAsync(uri, connectCts.Token).ConfigureAwait(false);
                if (attempt > 0 || offlineRendered)
                    await SendHostLogAsync($"Connected to HUDnopy telemetry stream (port {endpoint.Port}, base64={_hostProfile.PreferBase64Svg}).", ct).ConfigureAwait(false);
                attempt = 0;
                offlineRendered = false;

                byte[] buffer = new byte[16 * 1024];
                using var ms = new MemoryStream();
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult res;
                    do
                    {
                        res = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                        if (res.MessageType == WebSocketMessageType.Close)
                            goto Disconnected;
                        if (ms.Length + res.Count > 256 * 1024)
                            goto Disconnected;
                        ms.Write(buffer, 0, res.Count);
                    }
                    while (!res.EndOfMessage);

                    if (res.MessageType != WebSocketMessageType.Text || ms.Length == 0)
                        continue;

                    var state = JsonSerializer.Deserialize(ms.GetBuffer().AsSpan(0, (int)ms.Length), BridgeJsonContext.Default.BridgeHardwareState);
                    if (state is not null)
                    {
                        Volatile.Write(ref _latestState, state);
                        await RenderAllContextsAsync(state, force: false, ct).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch { }

        Disconnected:
            Volatile.Write(ref _latestState, null);
            if (!offlineRendered)
            {
                offlineRendered = true;
                await RenderAllContextsAsync(null, force: true, ct).ConfigureAwait(false);
            }

            TimeSpan delay = ReconnectBackoff[Math.Min(attempt, ReconnectBackoff.Length - 1)];
            attempt++;
            try { await Task.Delay(delay, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task RenderAllContextsAsync(BridgeHardwareState? state, bool force, CancellationToken ct)
    {
        if (_contexts.IsEmpty)
            return;
        HardwareSvgData? svgData = state is not null ? state.ToSvgData() : null;
        System.Collections.Generic.Dictionary<string, string>? svgCache = null;
        foreach (var (_, binding) in _contexts)
        {
            if (binding.ActionUuid.Equals(DialUuid, StringComparison.OrdinalIgnoreCase))
            {
                await SendDialFeedbackAsync(binding, state, force, ct).ConfigureAwait(false);
                continue;
            }
            string iconKey = ResolveIconKey(binding);
            string? customLabel = ResolveCustomTileLabel(binding);
            string cacheKey = string.IsNullOrEmpty(customLabel) ? iconKey : $"{iconKey}|{customLabel}";
            svgCache ??= new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!svgCache.TryGetValue(cacheKey, out string? svg))
            {
                svg = state is not null
                    ? HardwareTelemetrySvgRenderer.BuildSvgIcon(iconKey, svgData!.Value, customLabel)
                    : HardwareTelemetrySvgRenderer.BuildOfflineSvgIcon(iconKey, customLabel);
                svgCache[cacheKey] = svg;
            }
            await RenderContextAsync(binding, state, force, ct, svgData, svg, customLabel).ConfigureAwait(false);
        }
    }

    private async Task RenderContextAsync(ContextBinding binding, BridgeHardwareState? state, bool force, CancellationToken ct, HardwareSvgData? prebuiltSvgData = null, string? prebuiltSvg = null, string? prebuiltCustomLabel = null)
    {
        if (binding.ActionUuid.Equals(DialUuid, StringComparison.OrdinalIgnoreCase))
        {
            await SendDialFeedbackAsync(binding, state, force, ct).ConfigureAwait(false);
            return;
        }

        string iconKey = ResolveIconKey(binding);
        string? customLabel = prebuiltCustomLabel ?? ResolveCustomTileLabel(binding);
        HardwareSvgData? data = prebuiltSvgData ?? (state is not null ? state.ToSvgData() : null);
        string svg = prebuiltSvg ?? (data is not null
            ? HardwareTelemetrySvgRenderer.BuildSvgIcon(iconKey, data.Value, customLabel)
            : HardwareTelemetrySvgRenderer.BuildOfflineSvgIcon(iconKey, customLabel));

        long nowMs = Environment.TickCount64;
        if (!TileRenderThrottle.TryClaimSend(binding, svg, nowMs, force, out int deferMs, out long sendSeq))
        {
            if (deferMs > 0)
                ScheduleTrailingSvgFlush(binding, deferMs);
            return;
        }

        await EmitSetImageAsync(binding, iconKey, customLabel, data, svg, sendSeq, ct).ConfigureAwait(false);
    }

    private void ScheduleTrailingSvgFlush(ContextBinding binding, int deferMs)
    {
        lock (binding.Sync)
        {
            if (binding.Removed || Volatile.Read(ref _disposed) != 0 || _sessionCt.IsCancellationRequested)
                return;
            if (binding.FlushTimer is null)
                binding.FlushTimer = new Timer(_ => FlushPendingSvg(binding), null, deferMs, Timeout.Infinite);
            else
                binding.FlushTimer.Change(deferMs, Timeout.Infinite);
        }
    }

    private void FlushPendingSvg(ContextBinding binding)
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || _sessionCt.IsCancellationRequested)
                return;
            if (!TileRenderThrottle.TryTakePendingSvg(binding, Environment.TickCount64, out string? svg, out long sendSeq) || svg is null)
                return;
            var latest = Volatile.Read(ref _latestState);
            HardwareSvgData? data = latest is not null ? latest.ToSvgData() : null;
            string iconKey = ResolveIconKey(binding);
            string? customLabel = ResolveCustomTileLabel(binding);
            _ = SafeBackgroundAsync(() => EmitSetImageAsync(binding, iconKey, customLabel, data, svg, sendSeq, _sessionCt));
        }
        catch
        {
            // Never let a thread-pool timer callback terminate the bridge process.
        }
    }

    private Task EmitSetImageAsync(ContextBinding binding, string iconKey, string? customLabel, HardwareSvgData? svgData, string svg, long sendSeq, CancellationToken ct)
    {
        lock (binding.Sync)
        {
            if (binding.Removed || binding.SendSeq != sendSeq)
                return Task.CompletedTask;
        }
        string encoding = ResolveImageEncoding(binding);
        string uri;
        if (encoding == "png")
        {
            byte[] png = svgData is not null
                ? HardwareTelemetryPngRenderer.BuildPngIcon(iconKey, svgData.Value, customLabel)
                : HardwareTelemetryPngRenderer.BuildOfflinePngIcon(iconKey, customLabel);
            uri = HardwareTelemetryPngRenderer.ToPngDataUri(png);
        }
        else if (encoding == "base64")
        {
            uri = HardwareTelemetrySvgRenderer.ToSvgBase64DataUri(svg);
        }
        else
        {
            uri = HardwareTelemetrySvgRenderer.ToSvgDataUri(svg);
        }
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(
            new OpenDeckSetImageMessage("setImage", binding.Context, new OpenDeckImagePayload(uri)),
            BridgeJsonContext.Default.OpenDeckSetImageMessage);
        return SendOpenDeckBytesAsync(bytes, ct, binding, sendSeq);
    }

    private static string TruncateDialText(string? raw, int maxLen = 14)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "---";
        string trimmed = raw.Trim();
        if (trimmed.Length <= maxLen)
            return trimmed;
        int cut = maxLen;
        if (cut > 0 && char.IsHighSurrogate(trimmed[cut - 1]))
            cut--;
        return cut > 0 ? trimmed[..cut] : "---";
    }

    private async Task SendDialFeedbackAsync(ContextBinding binding, BridgeHardwareState? state, bool force, CancellationToken ct)
    {
        var settings = binding.GetSettings();
        string mode = NormalizeDialMode(settings.DialMode);
        string title;
        string value;
        int indicator;
        string accent;
        if (state is null)
        {
            title = "HUDNOPY";
            value = "OFFLINE";
            indicator = 0;
            accent = "#475569";
        }
        else if (mode == "pip_cycle")
        {
            title = "PIPS";
            value = string.Create(CultureInfo.InvariantCulture, $"{state.PipsSys:0.#}/{state.PipsEng:0.#}/{state.PipsWep:0.#}");
            indicator = Math.Clamp((int)Math.Round(state.PipsWep / 4.0 * 100.0), 0, 100);
            accent = "#FF9E2C";
        }
        else if (mode == "master_volume")
        {
            int vol = Math.Clamp(state.MasterVolume, 0, 100);
            title = state.MasterMuted ? "MASTER MUTE" : "MASTER VOL";
            value = state.MasterMuted ? "MUTED" : $"{vol}%";
            indicator = state.MasterMuted ? 0 : vol;
            accent = state.MasterMuted ? "#EF4444" : "#38BDF8";
        }
        else if (mode == "voice_volume")
        {
            int vol = Math.Clamp(state.VoiceVolume, 0, 100);
            title = state.VoiceMuted ? "VOICE MUTE" : "VOICE VOL";
            value = state.VoiceMuted ? "MUTED" : $"{vol}%";
            indicator = state.VoiceMuted ? 0 : vol;
            accent = state.VoiceMuted ? "#EF4444" : "#A855F7";
        }
        else if (mode == "radio_station_cycle")
        {
            title = state.RadioPlaying ? "STATION LIVE" : "STATION OFF";
            value = TruncateDialText(state.RadioStationName);
            indicator = state.RadioPlaying ? 100 : 0;
            accent = state.RadioPlaying ? "#22C55E" : "#64748B";
        }
        else if (mode == "route_step")
        {
            title = state.RouteRemaining > 0 ? $"ROUTE ({state.RouteRemaining})" : "ROUTE";
            value = TruncateDialText(state.RouteNextSystem);
            indicator = state.RouteRemaining > 0 ? Math.Clamp(100 - Math.Min(state.RouteRemaining * 5, 90), 10, 100) : 0;
            accent = state.RouteRemaining > 0 ? "#F59E0B" : "#64748B";
        }
        else
        {
            title = state.RadioPlaying ? "RADIO LIVE" : "RADIO OFF";
            value = $"{Math.Clamp(state.RadioVolume, 0, 100)}%";
            indicator = Math.Clamp(state.RadioVolume, 0, 100);
            accent = state.RadioPlaying ? "#22C55E" : "#64748B";
        }

        bool isNightMode = state?.NightMode == true;
        string encoding = ResolveImageEncoding(binding);
        string key = $"{title}|{value}|{indicator}|{(isNightMode ? "1" : "0")}|{encoding}";
        long sendSeq;
        lock (binding.Sync)
        {
            if (binding.Removed)
                return;
            if (!force && string.Equals(binding.LastFeedbackKey, key, StringComparison.Ordinal))
                return;
            binding.LastFeedbackKey = key;
            sendSeq = ++binding.SendSeq;
        }

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(
            new OpenDeckSetFeedbackMessage("setFeedback", binding.Context, new OpenDeckFeedbackPayload(title, value, indicator)),
            BridgeJsonContext.Default.OpenDeckSetFeedbackMessage);
        await SendOpenDeckBytesAsync(bytes, ct, binding, sendSeq).ConfigureAwait(false);

        if (_hostProfile.SendDialImageFallback || encoding is "base64" or "png")
        {
            string dialUri;
            if (encoding == "png")
            {
                byte[] dialPng = HardwareTelemetryPngRenderer.BuildDialPngIcon(title, value, indicator, accent, nightMode: isNightMode);
                dialUri = HardwareTelemetryPngRenderer.ToPngDataUri(dialPng);
            }
            else
            {
                string dialSvg = HardwareTelemetrySvgRenderer.BuildDialSvgIcon(title, value, indicator, accent, nightMode: isNightMode);
                dialUri = encoding == "base64"
                    ? HardwareTelemetrySvgRenderer.ToSvgBase64DataUri(dialSvg)
                    : HardwareTelemetrySvgRenderer.ToSvgDataUri(dialSvg);
            }
            byte[] imgBytes = JsonSerializer.SerializeToUtf8Bytes(
                new OpenDeckSetImageMessage("setImage", binding.Context, new OpenDeckImagePayload(dialUri)),
                BridgeJsonContext.Default.OpenDeckSetImageMessage);
            await SendOpenDeckBytesAsync(imgBytes, ct, binding, sendSeq).ConfigureAwait(false);
        }
    }

    private HttpClient? GetOrCreatePinnedHttpClient(string expectedCertSha256)
    {
        string normalized = BridgeConfigLoader.NormalizeThumbprint(expectedCertSha256);
        if (normalized.Length != 64)
            return null;
        lock (_httpCacheLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return null;
            if (_cachedHttpClient is not null && string.Equals(_cachedHttpThumbprint, normalized, StringComparison.Ordinal))
                return _cachedHttpClient;

            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            };
            handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                BridgeConfigLoader.ValidatePinnedCertificate(cert as X509Certificate2, normalized, errors);
            var client = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(5) };
            // Defer disposal of retired clients (capped at 2) so concurrent in-flight requests finish safely.
            if (_cachedHttpClient is not null)
            {
                _retiredHttpClients.Add(_cachedHttpClient);
                if (_retiredHttpClients.Count > 2)
                {
                    var oldest = _retiredHttpClients[0];
                    _retiredHttpClients.RemoveAt(0);
                    try { oldest.Dispose(); } catch { }
                }
            }
            _cachedHttpClient = client;
            _cachedHttpThumbprint = normalized;
            return client;
        }
    }

    private static async Task<byte[]?> ReadBoundedBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        byte[] buf = new byte[8192];
        while (true)
        {
            int read = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (read <= 0)
                return ms.ToArray();
            if (ms.Length + read > maxBytes)
                return null;
            ms.Write(buf, 0, read);
        }
    }

    private async Task ForwardCatalogToPropertyInspectorAsync(string action, string context, CancellationToken ct)
    {
        var endpoint = BridgeConfigLoader.ResolveEndpoint(_staticConfig);
        var http = GetOrCreatePinnedHttpClient(endpoint.CertSha256);
        if (http is null)
        {
            if (!ct.IsCancellationRequested)
                await SendPiReplyAsync(action, context, new OpenDeckPropertyInspectorPayload(Error: "Missing HUDnopy TLS certificate thumbprint. Start HUDnopy once to generate/sync."), ct).ConfigureAwait(false);
            return;
        }

        try
        {
            using var resp = await http.GetAsync($"https://127.0.0.1:{endpoint.Port}/api/hardware/catalog", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                await SendPiReplyAsync(action, context, new OpenDeckPropertyInspectorPayload(Error: $"HTTP {(int)resp.StatusCode}"), ct).ConfigureAwait(false);
                return;
            }
            byte[]? json = await ReadBoundedBytesAsync(resp.Content, MaxHttpResponseBytes, ct).ConfigureAwait(false);
            if (json is null)
            {
                await SendPiReplyAsync(action, context, new OpenDeckPropertyInspectorPayload(Error: "Catalog response too large."), ct).ConfigureAwait(false);
                return;
            }
            var catalog = JsonSerializer.Deserialize(json, BridgeJsonContext.Default.BridgeCatalogDto);
            await SendPiReplyAsync(action, context, new OpenDeckPropertyInspectorPayload(Catalog: catalog), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ObjectDisposedException or JsonException)
        {
            if (!ct.IsCancellationRequested)
                await SendPiReplyAsync(action, context, new OpenDeckPropertyInspectorPayload(Error: "HUDnopy offline or Hardware API disabled."), ct).ConfigureAwait(false);
        }
    }

    private Task SendPreviewIconToPropertyInspectorAsync(string action, string context, string iconKey, string? imageEncoding, string? customTitle, string? actionType, string? actionId, CancellationToken ct)
    {
        var state = Volatile.Read(ref _latestState);
        string? customLabel = ResolveTileLabel(action, iconKey, customTitle, actionType, actionId);
        bool wantsPng = string.Equals(imageEncoding, "png", StringComparison.OrdinalIgnoreCase);
        string uri;
        if (wantsPng)
        {
            byte[] png = state is not null
                ? HardwareTelemetryPngRenderer.BuildPngIcon(iconKey, state.ToSvgData(), customLabel)
                : HardwareTelemetryPngRenderer.BuildOfflinePngIcon(iconKey, customLabel);
            uri = HardwareTelemetryPngRenderer.ToPngDataUri(png);
        }
        else
        {
            string svg = state is not null
                ? HardwareTelemetrySvgRenderer.BuildSvgIcon(iconKey, state.ToSvgData(), customLabel)
                : HardwareTelemetrySvgRenderer.BuildOfflineSvgIcon(iconKey, customLabel);
            uri = HardwareTelemetrySvgRenderer.ToSvgBase64DataUri(svg);
        }
        return SendPiReplyAsync(action, context, new OpenDeckPropertyInspectorPayload(PreviewSvg: uri), ct);
    }

    private async Task TestActionFromPropertyInspectorAsync(string action, string context, string actionType, string? actionId, CancellationToken ct)
    {
        var req = BuildActionRequest(actionType, actionId);
        if (req is null)
        {
            if (!ct.IsCancellationRequested)
                await SendPiReplyAsync(action, context, new OpenDeckPropertyInspectorPayload(TestOk: false, TestMessage: "Select a target action id first."), ct).ConfigureAwait(false);
            return;
        }
        var result = await ExecuteActionForResultAsync(req, ct).ConfigureAwait(false);
        if (!ct.IsCancellationRequested)
        {
            await SendPiReplyAsync(action, context, new OpenDeckPropertyInspectorPayload(TestOk: result.Success, TestMessage: result.Message), ct).ConfigureAwait(false);
        }
    }

    private async Task<BridgeActionResult> ExecuteActionForResultAsync(BridgeActionRequest request, CancellationToken ct)
    {
        var endpoint = BridgeConfigLoader.ResolveEndpoint(_staticConfig);
        var http = GetOrCreatePinnedHttpClient(endpoint.CertSha256);
        if (http is null)
            return new BridgeActionResult(false, "Missing TLS certificate thumbprint.");

        try
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(request, BridgeJsonContext.Default.BridgeActionRequest);
            using var content = new ByteArrayContent(payload);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            using var resp = await http.PostAsync($"https://127.0.0.1:{endpoint.Port}/api/hardware/action", content, ct).ConfigureAwait(false);
            byte[]? body = await ReadBoundedBytesAsync(resp.Content, 32 * 1024, ct).ConfigureAwait(false);
            if (body is not null)
            {
                var parsed = JsonSerializer.Deserialize(body, BridgeJsonContext.Default.BridgeActionResult);
                if (parsed is not null)
                    return parsed;
            }
            return new BridgeActionResult(resp.IsSuccessStatusCode, $"HTTP {(int)resp.StatusCode}");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ObjectDisposedException or JsonException)
        {
            return new BridgeActionResult(false, "HUDnopy offline or actions disabled.");
        }
    }

    private async Task DispatchActionAsync(string context, BridgeActionRequest request, CancellationToken ct, bool showOkOnSuccess = true)
    {
        var result = await ExecuteActionForResultAsync(request, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
            return;
        if (result.Success)
        {
            if (showOkOnSuccess)
            {
                byte[] okBytes = JsonSerializer.SerializeToUtf8Bytes(
                    new OpenDeckContextOnlyMessage("showOk", context),
                    BridgeJsonContext.Default.OpenDeckContextOnlyMessage);
                await SendOpenDeckBytesAsync(okBytes, ct).ConfigureAwait(false);
            }
            return;
        }
        await SendHostLogAsync($"Action '{request.Type}' failed: {result.Message}", ct).ConfigureAwait(false);
        byte[] alertBytes = JsonSerializer.SerializeToUtf8Bytes(
            new OpenDeckContextOnlyMessage("showAlert", context),
            BridgeJsonContext.Default.OpenDeckContextOnlyMessage);
        await SendOpenDeckBytesAsync(alertBytes, ct).ConfigureAwait(false);
    }

    private Task SendPiReplyAsync(string action, string context, OpenDeckPropertyInspectorPayload payload, CancellationToken ct)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(
            new OpenDeckPropertyInspectorReply("sendToPropertyInspector", action, context, payload),
            BridgeJsonContext.Default.OpenDeckPropertyInspectorReply);
        return SendOpenDeckBytesAsync(bytes, ct);
    }

    private async Task SendOpenDeckBytesAsync(byte[] bytes, CancellationToken ct, ContextBinding? seqBinding = null, long expectedSeq = 0)
    {
        var ws = Volatile.Read(ref _openDeckWs);
        if (ws is null || ws.State != WebSocketState.Open || Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
            return;

        bool acquired = false;
        try
        {
            await _openDeckSendLock.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            if (seqBinding is not null)
            {
                lock (seqBinding.Sync)
                {
                    if (seqBinding.Removed || seqBinding.SendSeq != expectedSeq)
                        return;
                }
            }
            ws = Volatile.Read(ref _openDeckWs);
            if (ws is not null && ws.State == WebSocketState.Open && Volatile.Read(ref _disposed) == 0)
                await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException or WebSocketException or InvalidOperationException)
        {
            // Expected during shutdown or disconnect.
        }
        finally
        {
            if (acquired)
            {
                try { _openDeckSendLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private static async Task SafeBackgroundAsync(Func<Task> work)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception) { }
    }

    private static string? ResolveCustomTileLabel(ContextBinding binding)
    {
        var s = binding.GetSettings();
        return ResolveTileLabel(binding.ActionUuid, ResolveIconKey(binding), s.CustomTitle, s.ActionType, s.ActionId);
    }

    private static string? ResolveTileLabel(string actionUuid, string iconKey, string? customTitle, string? actionType, string? actionId)
    {
        if (!string.IsNullOrWhiteSpace(customTitle))
            return customTitle.Trim();

        if (!actionUuid.Equals(ActionKeyUuid, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(iconKey, "led", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string type = (actionType ?? "bind").Trim().ToLowerInvariant();
        string id = (actionId ?? "").Trim();
        switch (type)
        {
            case "tts_stop": return "STOP TTS";
            case "route_copy_next": return "COPY HOP";
            case "route_step": return id.Equals("prev", StringComparison.OrdinalIgnoreCase) ? "PREV HOP" : "NEXT HOP";
            case "flight_recorder_toggle": return "RECORDER";
            case "checklist_reset": return "CHK RESET";
            case "audio_mute_toggle": return id.Equals("voice", StringComparison.OrdinalIgnoreCase) ? "MUTE TTS" : "MUTE ALL";
            case "macro_cancel": return "STOP MAC";
            case "alerts_dismiss": return "CLR ALRT";
            case "radio_toggle": return "RADIO";
            case "radio_station": return string.IsNullOrEmpty(id) ? "STATION" : id.Replace('_', ' ').Replace('-', ' ');
            case "pip_preset": return string.IsNullOrEmpty(id) ? "PIPS" : id;
            case "comms_preset": return string.IsNullOrEmpty(id) ? "COMMS" : id.Replace('_', ' ').Replace('-', ' ');
            case "covas_quick": return string.IsNullOrEmpty(id) ? "COVAS" : id;
            case "bind":
                if (string.IsNullOrEmpty(id))
                    return null;
                string cleaned = id;
                if (cleaned.StartsWith("Macro:", StringComparison.OrdinalIgnoreCase))
                    cleaned = cleaned[6..];
                if (cleaned.EndsWith("Toggle", StringComparison.OrdinalIgnoreCase) && cleaned.Length > 6)
                    cleaned = cleaned[..^6];
                cleaned = cleaned.Replace('_', ' ').Replace('-', ' ').Trim();
                return string.IsNullOrEmpty(cleaned) ? null : cleaned;
            default:
                return null;
        }
    }

    private static string ResolveIconKey(ContextBinding binding)
    {
        if (binding.ActionUuid.Equals(AlertsUuid, StringComparison.OrdinalIgnoreCase))
            return "alerts";
        string? iconKey = binding.GetSettings().IconKey;
        if (!string.IsNullOrWhiteSpace(iconKey))
            return iconKey.Trim();
        return binding.ActionUuid.Equals(ActionKeyUuid, StringComparison.OrdinalIgnoreCase) ? "led" : "fuel";
    }

    private static BridgeActionSettings ReadSettingsFromPayload(JsonElement root)
    {
        try
        {
            if (root.TryGetProperty("payload", out var payload) && payload.TryGetProperty("settings", out var settingsEl))
            {
                return JsonSerializer.Deserialize(settingsEl, BridgeJsonContext.Default.BridgeActionSettings) ?? new BridgeActionSettings();
            }
        }
        catch (JsonException) { }
        return new BridgeActionSettings();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Volatile.Write(ref _openDeckWs, null);
        DisposeAllContextTimers();

        HttpClient? http;
        System.Collections.Generic.List<HttpClient> retired;
        lock (_httpCacheLock)
        {
            http = _cachedHttpClient;
            _cachedHttpClient = null;
            _cachedHttpThumbprint = "";
            retired = new System.Collections.Generic.List<HttpClient>(_retiredHttpClients);
            _retiredHttpClients.Clear();
        }
        try { http?.Dispose(); } catch { }
        foreach (var old in retired)
        {
            try { old.Dispose(); } catch { }
        }
        try { _openDeckSendLock.Dispose(); } catch { }
    }
}
