// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/HardwareAndInput/HardwareTelemetryBridgeService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Opt-in local/LAN UDP telemetry emitter for Arduino/ESP32 RGB LED
//              strips and SimHub bridges (loopback or RFC1918 LAN targets only).
// -----------------------------------------------------------------------------

using System;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Pushes lightweight JSON telemetry &amp; RGB LED pattern datagrams via UDP to loopback
/// or private LAN receivers (SimHub, WLED/ESP32, Arduino Ethernet/Wi-Fi).
/// Performs zero network activity when disabled.
/// </summary>
public sealed class HardwareTelemetryBridgeService : IDisposable
{
    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly Lock _sendLock = new();

    private UdpClient? _udpClient;
    private AddressFamily _udpClientFamily;
    private byte[] _lastSentPayload = [];
    private DateTimeOffset _lastSentUtc = DateTimeOffset.MinValue;
    private long _packetsSent;
    private int _disposed;

    public HardwareTelemetryBridgeService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _fileWatcher.StateUpdated += OnShipStateUpdated;
    }

    public StreamerPrivacyService? StreamerPrivacy { get; set; }

    public Func<ShipState, HardwareLiveContext>? LiveContextProvider { get; set; }

    public long PacketsSent => Volatile.Read(ref _packetsSent);

    /// <summary>
    /// Restricts UDP destination hosts strictly to loopback or RFC1918 private LAN addresses.
    /// </summary>
    public static bool IsAllowedLocalOrLanHost(string? host, out IPAddress? resolvedIp)
    {
        resolvedIp = null;
        if (string.IsNullOrWhiteSpace(host))
            return false;

        string trimmed = host.Trim();
        if (trimmed.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            resolvedIp = IPAddress.Loopback;
            return true;
        }

        if (!IPAddress.TryParse(trimmed, out var ip))
            return false;

        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip))
        {
            resolvedIp = ip;
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            bool isRfc1918 = b[0] == 10 ||
                             (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                             (b[0] == 192 && b[1] == 168);
            if (isRfc1918)
            {
                resolvedIp = ip;
                return true;
            }
        }

        return false;
    }

    public bool SendTestPacket()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;
        return TrySendSnapshot(_fileWatcher.State, force: true);
    }

    private void OnShipStateUpdated(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0 || _fileWatcher.IsReplayMode)
            return;

        bool enabled;
        lock (ConfigService.StateSyncRoot)
            enabled = _configService.Current.EnableHardwareUdp;
        if (!enabled)
            return;

        TrySendSnapshot(state, force: false);
    }

    private bool TrySendSnapshot(ShipState state, bool force)
    {
        string host;
        int rawPort;
        string themeAccentHex;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            host = cfg.HardwareUdpHost;
            rawPort = cfg.HardwareUdpPort;
            themeAccentHex = cfg.ThemeAccentHex;
        }

        if (!IsAllowedLocalOrLanHost(host, out var ip) || ip is null)
            return false;

        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (!force)
        {
            lock (_sendLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return false;
                if ((now - _lastSentUtc).TotalMilliseconds < 100.0)
                    return false;
            }
        }

        int port = Math.Clamp(rawPort, 1024, 65535);
        var effectiveState = StreamerPrivacy is { } sp
            ? sp.CreateSanitizedSnapshot(state, "web")
            : state;
        HardwareLiveContext? live = null;
        try { live = LiveContextProvider?.Invoke(effectiveState); } catch { }
        var dto = HardwareTelemetrySnapshotBuilder.Build(effectiveState, themeAccentHex, live);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(dto, CoreJsonContext.Default.HardwareTelemetrySnapshot);

        lock (_sendLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;

            if (!force)
            {
                double ms = (now - _lastSentUtc).TotalMilliseconds;
                if (ms < 100.0)
                    return false;
                if (payload.AsSpan().SequenceEqual(_lastSentPayload) && ms < 2000.0)
                    return false;
            }

            try
            {
                if (_udpClient is null || _udpClientFamily != ip.AddressFamily)
                {
                    try { _udpClient?.Dispose(); } catch { }
                    _udpClient = new UdpClient(ip.AddressFamily);
                    _udpClientFamily = ip.AddressFamily;
                }
                _udpClient.Send(payload, payload.Length, new IPEndPoint(ip, port));
                _lastSentPayload = payload;
                _lastSentUtc = now;
                Interlocked.Increment(ref _packetsSent);
                return true;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                AppDiagnosticsLogger.Warn("HardwareUDP", $"UDP send failed: {ex.Message}");
                return false;
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        lock (_sendLock)
        {
            try { _udpClient?.Dispose(); } catch { }
            _udpClient = null;
        }
    }
}
