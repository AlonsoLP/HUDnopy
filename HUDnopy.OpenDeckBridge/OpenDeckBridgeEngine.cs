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
    public Timer? FlushTimer { get; set; }
    public Timer? DialTimer { get; set; }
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
        lock (Sync)
        {
            Removed = true;
            flush = FlushTimer;
            FlushTimer = null;
            dial = DialTimer;
            DialTimer = null;
            PendingSvg = null;
            PendingVolumeDelta = 0;
            PendingPipCycle = false;
        }
        flush?.Dispose();
        dial?.Dispose();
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
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using var openDeckWs = new ClientWebSocket();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _sessionCt = linkedCts.Token;
        Volatile.Write(ref _openDeckWs, openDeckWs);

        try
        {
            var hostUri = new Uri($"ws://127.0.0.1:{_launchArgs.Port}");
            await openDeckWs.ConnectAsync(hostUri, linkedCts.Token).ConfigureAwait(false);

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
                    if (!string.Equals(prevMode, NormalizeDialMode(nextSettings.DialMode), StringComparison.Ordinal))
                    {
                        Timer? dialToStop = null;
                        lock (existing.Sync)
                        {
                            existing.PendingVolumeDelta = 0;
                            existing.PendingPipCycle = false;
                            dialToStop = existing.DialTimer;
                            existing.DialTimer = null;
                        }
                        dialToStop?.Dispose();
                    }
                    TileRenderThrottle.Reset(existing);
                    _ = SafeBackgroundAsync(() => RenderContextAsync(existing, Volatile.Read(ref _latestState), force: true, ct));
                }
                break;

            case "keyDown":
                if (!string.IsNullOrEmpty(context) && _contexts.TryGetValue(context, out var keyBinding))
                    _ = SafeBackgroundAsync(() => HandleKeyDownAsync(keyBinding, ct));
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
            case "touchTap":
                if (!string.IsNullOrEmpty(context) && _contexts.TryGetValue(context, out var pushBinding))
                    _ = SafeBackgroundAsync(() => HandleDialPressAsync(pushBinding, ct));
                break;

            case "sendToPlugin":
                if (!string.IsNullOrEmpty(context))
                {
                    string cmd = "";
                    if (root.TryGetProperty("payload", out var p) && p.TryGetProperty("cmd", out var cmdProp) && cmdProp.ValueKind == JsonValueKind.String)
                        cmd = cmdProp.GetString() ?? "";
                    if (cmd.Equals("getCatalog", StringComparison.OrdinalIgnoreCase))
                        _ = SafeBackgroundAsync(() => ForwardCatalogToPropertyInspectorAsync(action, context, ct));
                }
                break;
        }
    }

    private Task HandleKeyDownAsync(ContextBinding binding, CancellationToken ct)
    {
        if (binding.ActionUuid.Equals(AlertsUuid, StringComparison.OrdinalIgnoreCase))
            return DispatchActionAsync(binding.Context, new BridgeActionRequest("alerts_dismiss"), ct);

        if (binding.ActionUuid.Equals(MonitorKeyUuid, StringComparison.OrdinalIgnoreCase))
            return Task.CompletedTask;

        var s = binding.GetSettings();
        string type = string.IsNullOrWhiteSpace(s.ActionType) ? "bind" : s.ActionType.Trim().ToLowerInvariant();
        if (type is "alerts_dismiss" or "macro_cancel" or "radio_toggle")
            return DispatchActionAsync(binding.Context, new BridgeActionRequest(type), ct);

        if (string.IsNullOrWhiteSpace(s.ActionId))
            return Task.CompletedTask;

        return DispatchActionAsync(binding.Context, new BridgeActionRequest(type, Id: s.ActionId), ct);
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
        int delta;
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
            delta = mode == "radio_volume" ? binding.PendingVolumeDelta : 0;
            binding.PendingVolumeDelta = 0;
        }
        CancellationToken ct = _sessionCt;
        if (ct.IsCancellationRequested)
            return;
        if (sendPip)
        {
            _ = SafeBackgroundAsync(() => DispatchActionAsync(binding.Context, new BridgeActionRequest("pip_preset", Id: pipPreset), ct));
            return;
        }
        if (delta == 0 || mode != "radio_volume")
            return;
        _ = SafeBackgroundAsync(() => DispatchActionAsync(binding.Context, new BridgeActionRequest("radio_volume", Delta: delta), ct));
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
            return DispatchActionAsync(binding.Context, new BridgeActionRequest("pip_preset", Id: "balanced"), ct);
        }
        return DispatchActionAsync(binding.Context, new BridgeActionRequest("radio_toggle"), ct);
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
        HardwareSvgData? svgData = state is not null ? state.ToSvgData() : null;
        foreach (var (_, binding) in _contexts)
            await RenderContextAsync(binding, state, force, ct, svgData).ConfigureAwait(false);
    }

    private async Task RenderContextAsync(ContextBinding binding, BridgeHardwareState? state, bool force, CancellationToken ct, HardwareSvgData? prebuiltSvgData = null)
    {
        if (binding.ActionUuid.Equals(DialUuid, StringComparison.OrdinalIgnoreCase))
        {
            await SendDialFeedbackAsync(binding, state, force, ct).ConfigureAwait(false);
            return;
        }

        string iconKey = ResolveIconKey(binding);
        string svg = state is not null
            ? HardwareTelemetrySvgRenderer.BuildSvgIcon(iconKey, prebuiltSvgData ?? state.ToSvgData())
            : HardwareTelemetrySvgRenderer.BuildOfflineSvgIcon(iconKey);

        long nowMs = Environment.TickCount64;
        if (!TileRenderThrottle.TryClaimSend(binding, svg, nowMs, force, out int deferMs, out long sendSeq))
        {
            if (deferMs > 0)
                ScheduleTrailingSvgFlush(binding, deferMs);
            return;
        }

        await EmitSetImageAsync(binding, svg, sendSeq, ct).ConfigureAwait(false);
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
        if (Volatile.Read(ref _disposed) != 0 || _sessionCt.IsCancellationRequested)
            return;
        if (!TileRenderThrottle.TryTakePendingSvg(binding, Environment.TickCount64, out string? svg, out long sendSeq) || svg is null)
            return;
        _ = SafeBackgroundAsync(() => EmitSetImageAsync(binding, svg, sendSeq, _sessionCt));
    }

    private Task EmitSetImageAsync(ContextBinding binding, string svg, long sendSeq, CancellationToken ct)
    {
        lock (binding.Sync)
        {
            if (binding.Removed || binding.SendSeq != sendSeq)
                return Task.CompletedTask;
        }
        string uri = HardwareTelemetrySvgRenderer.ToSvgDataUri(svg);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(
            new OpenDeckSetImageMessage("setImage", binding.Context, new OpenDeckImagePayload(uri)),
            BridgeJsonContext.Default.OpenDeckSetImageMessage);
        return SendOpenDeckBytesAsync(bytes, ct, binding, sendSeq);
    }

    private async Task SendDialFeedbackAsync(ContextBinding binding, BridgeHardwareState? state, bool force, CancellationToken ct)
    {
        var settings = binding.GetSettings();
        string mode = NormalizeDialMode(settings.DialMode);
        string title;
        string value;
        int indicator;
        if (state is null)
        {
            title = "HUDNOPY";
            value = "OFFLINE";
            indicator = 0;
        }
        else if (mode == "pip_cycle")
        {
            title = "PIPS";
            value = string.Create(CultureInfo.InvariantCulture, $"{state.PipsSys:0.#}/{state.PipsEng:0.#}/{state.PipsWep:0.#}");
            indicator = Math.Clamp((int)Math.Round(state.PipsWep / 4.0 * 100.0), 0, 100);
        }
        else
        {
            title = state.RadioPlaying ? "RADIO LIVE" : "RADIO OFF";
            value = $"{Math.Clamp(state.RadioVolume, 0, 100)}%";
            indicator = Math.Clamp(state.RadioVolume, 0, 100);
        }

        string key = $"{title}|{value}|{indicator}";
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

    private async Task DispatchActionAsync(string context, BridgeActionRequest request, CancellationToken ct)
    {
        var endpoint = BridgeConfigLoader.ResolveEndpoint(_staticConfig);
        var http = GetOrCreatePinnedHttpClient(endpoint.CertSha256);
        if (http is null)
        {
            if (!ct.IsCancellationRequested)
            {
                byte[] alertBytes = JsonSerializer.SerializeToUtf8Bytes(
                    new OpenDeckContextOnlyMessage("showAlert", context),
                    BridgeJsonContext.Default.OpenDeckContextOnlyMessage);
                await SendOpenDeckBytesAsync(alertBytes, ct).ConfigureAwait(false);
            }
            return;
        }

        bool ok = false;
        try
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(request, BridgeJsonContext.Default.BridgeActionRequest);
            using var content = new ByteArrayContent(payload);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            using var resp = await http.PostAsync($"https://127.0.0.1:{endpoint.Port}/api/hardware/action", content, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                byte[]? body = await ReadBoundedBytesAsync(resp.Content, 32 * 1024, ct).ConfigureAwait(false);
                if (body is not null)
                {
                    var result = JsonSerializer.Deserialize(body, BridgeJsonContext.Default.BridgeActionResult);
                    ok = result?.Success == true;
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ObjectDisposedException or JsonException)
        {
            ok = false;
        }

        if (!ok && !ct.IsCancellationRequested)
        {
            byte[] alertBytes = JsonSerializer.SerializeToUtf8Bytes(
                new OpenDeckContextOnlyMessage("showAlert", context),
                BridgeJsonContext.Default.OpenDeckContextOnlyMessage);
            await SendOpenDeckBytesAsync(alertBytes, ct).ConfigureAwait(false);
        }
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
