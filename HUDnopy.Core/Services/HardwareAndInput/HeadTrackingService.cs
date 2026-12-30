// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/HardwareAndInput/HeadTrackingService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Opt-in OpenTrack UDP loopback head-pose listener and cockpit
//              GuiFocus fallback for automatic tactical overlay dimming.
// -----------------------------------------------------------------------------

using System;
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Listens on loopback UDP for 48-byte OpenTrack 6-DOF packets and combines gaze angles
/// with Elite Dangerous GuiFocus state to auto-dim the overlay when viewing side panels.
/// </summary>
public sealed class HeadTrackingService : IDisposable
{
    private const int OpenTrackPacketBytes = 48;
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(3);
    private const int HysteresisMarginDeg = 4;

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly Lock _sync = new();
    private readonly Timer _signalExpiryTimer;

    private CancellationTokenSource? _listenerCts;
    private UdpClient? _udpClient;
    private Task? _listenerTask;
    private HeadPoseSample? _latestSample;
    private bool _wasLookingAway;
    private int _boundPort;
    private int _disposed;

    private HeadTrackingOverlayState _currentState = HeadTrackingOverlayState.Inactive;
    private HeadTrackingOverlayState _lastPublishedState = HeadTrackingOverlayState.Inactive;

    public HeadTrackingOverlayState CurrentState => Volatile.Read(ref _currentState);
    public int ActiveBoundPort => Volatile.Read(ref _boundPort);

    public event Action<HeadTrackingOverlayState>? StateChanged;

    public HeadTrackingService(ConfigService configService, EliteFileWatcherService fileWatcher)
    {
        _configService = configService;
        _fileWatcher = fileWatcher;
        _signalExpiryTimer = new Timer(_ =>
            AppDiagnosticsLogger.RunSafeTimerCallback("HeadTracking", "SignalExpiryTimer", () =>
            {
                if (Volatile.Read(ref _disposed) == 0)
                    ReevaluateState(DateTimeOffset.UtcNow);
            }), null, Timeout.Infinite, Timeout.Infinite);
        _fileWatcher.StateUpdated += OnShipStateUpdated;
        ConfigureFromConfig();
    }

    /// <summary>
    /// Parses a standard 48-byte OpenTrack UDP packet (6 little-endian IEEE 754 doubles:
    /// X, Y, Z, Yaw, Pitch, Roll).
    /// </summary>
    public static bool TryParseOpenTrackPacket(
        ReadOnlySpan<byte> bytes,
        out HeadPoseSample sample,
        DateTimeOffset? receivedAtUtc = null)
    {
        sample = default!;
        if (bytes.Length < OpenTrackPacketBytes)
            return false;

        double x = BinaryPrimitives.ReadDoubleLittleEndian(bytes[0..8]);
        double y = BinaryPrimitives.ReadDoubleLittleEndian(bytes[8..16]);
        double z = BinaryPrimitives.ReadDoubleLittleEndian(bytes[16..24]);
        double yaw = BinaryPrimitives.ReadDoubleLittleEndian(bytes[24..32]);
        double pitch = BinaryPrimitives.ReadDoubleLittleEndian(bytes[32..40]);
        double roll = BinaryPrimitives.ReadDoubleLittleEndian(bytes[40..48]);

        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z) ||
            !double.IsFinite(yaw) || !double.IsFinite(pitch) || !double.IsFinite(roll))
        {
            return false;
        }

        if (Math.Abs(yaw) > 360.0 || Math.Abs(pitch) > 360.0 || Math.Abs(roll) > 360.0)
            return false;

        sample = new HeadPoseSample(x, y, z, yaw, pitch, roll, receivedAtUtc ?? DateTimeOffset.UtcNow);
        return true;
    }

    /// <summary>
    /// Hysteresis gaze check to prevent overlay opacity flicker near threshold angles.
    /// </summary>
    internal static bool EvaluateLookingAway(
        double yawDeg,
        double pitchDeg,
        int yawThresholdDeg,
        int pitchThresholdDeg,
        bool wasLookingAway)
    {
        int clampedYaw = Math.Clamp(yawThresholdDeg, 8, 70);
        int clampedPitch = Math.Clamp(pitchThresholdDeg, 8, 60);

        if (!wasLookingAway)
            return Math.Abs(yawDeg) >= clampedYaw || pitchDeg <= -clampedPitch;

        int exitYaw = Math.Max(4, clampedYaw - HysteresisMarginDeg);
        int exitPitch = Math.Max(4, clampedPitch - HysteresisMarginDeg);
        return Math.Abs(yawDeg) >= exitYaw || pitchDeg <= -exitPitch;
    }

    /// <summary>
    /// Reconciles UDP socket binding and auto-dim evaluation with the active <see cref="AppConfig"/>.
    /// </summary>
    public void ConfigureFromConfig()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        bool wantUdp;
        int wantPort;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            wantUdp = cfg.EnableHeadTrackingUdp;
            wantPort = Math.Clamp(cfg.HeadTrackingUdpPort, 1024, 65535);
        }

        CancellationTokenSource? oldCts = null;
        UdpClient? oldUdp = null;

        lock (_sync)
        {
            bool socketMatches = wantUdp
                ? (_udpClient is not null && _boundPort == wantPort && _listenerTask is { IsCompleted: false })
                : (_udpClient is null);

            if (!socketMatches)
            {
                oldCts = _listenerCts;
                oldUdp = _udpClient;
                _listenerCts = null;
                _udpClient = null;
                _listenerTask = null;
                _boundPort = 0;
                _latestSample = null;
                _wasLookingAway = false;
            }
        }

        if (oldCts is not null || oldUdp is not null)
            StopListenerResources(oldCts, oldUdp);

        if (wantUdp && Volatile.Read(ref _disposed) == 0)
        {
            bool stillWantUdp;
            int latestPort;
            lock (ConfigService.StateSyncRoot)
            {
                var cfg = _configService.Current;
                stillWantUdp = cfg.EnableHeadTrackingUdp;
                latestPort = Math.Clamp(cfg.HeadTrackingUdpPort, 1024, 65535);
            }

            if (stillWantUdp)
            {
                lock (_sync)
                {
                    if (_udpClient is null && Volatile.Read(ref _disposed) == 0)
                        StartListenerLocked(latestPort);
                }
            }
        }

        ReevaluateState(DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Deterministic entry point for unit tests injecting a synthetic pose sample without waiting on UDP.
    /// </summary>
    public void IngestSampleForTest(HeadPoseSample sample)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_sync)
        {
            _latestSample = sample;
        }

        ReevaluateState(sample.ReceivedAtUtc == default ? DateTimeOffset.UtcNow : sample.ReceivedAtUtc);
    }

    private void StartListenerLocked(int port)
    {
        UdpClient? udp = null;
        try
        {
            udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            // Strictly loopback-only so no LAN interface is ever exposed.
            udp.Client.Bind(new IPEndPoint(IPAddress.Loopback, port));

            var cts = new CancellationTokenSource();
            _udpClient = udp;
            _listenerCts = cts;
            _boundPort = (udp.Client.LocalEndPoint as IPEndPoint)?.Port ?? port;
            _listenerTask = Task.Run(() => ReceiveLoopAsync(udp, cts.Token), cts.Token);
        }
        catch (Exception ex)
        {
            try { udp?.Dispose(); } catch { }
            AppDiagnosticsLogger.Warn("HeadTracking", $"OpenTrack UDP bind failed on 127.0.0.1:{port}: {ex.Message}");
            _udpClient = null;
            _listenerCts = null;
            _boundPort = 0;
        }
    }

    private async Task ReceiveLoopAsync(UdpClient udp, CancellationToken ct)
    {
        try
        {
            byte[] buffer = new byte[128];
            while (!ct.IsCancellationRequested)
            {
                int received = await udp.Client.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, ct).ConfigureAwait(false);
                if (received > 0 && TryParseOpenTrackPacket(buffer.AsSpan(0, received), out var sample, DateTimeOffset.UtcNow))
                {
                    lock (_sync)
                    {
                        if (ct.IsCancellationRequested || !ReferenceEquals(_udpClient, udp))
                            break;
                        _latestSample = sample;
                    }
                    ReevaluateState(sample.ReceivedAtUtc);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Clean cancellation
        }
        catch (ObjectDisposedException)
        {
            // Socket closed during reconfiguration/dispose
        }
        catch (SocketException ex) when (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
        {
            AppDiagnosticsLogger.Info("HeadTracking", $"OpenTrack UDP socket closed ({ex.SocketErrorCode}).");
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("HeadTracking", $"OpenTrack UDP receive loop stopped: {ex.Message}");
        }
    }

    private void OnShipStateUpdated(ShipState _)
    {
        if (Volatile.Read(ref _disposed) == 0)
            ReevaluateState(DateTimeOffset.UtcNow);
    }

    private void ReevaluateState(DateTimeOffset utcNow)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        bool udpEnabled;
        bool overlayDimOnGuiFocus;
        int yawThresholdDeg;
        int pitchThresholdDeg;
        int dimOpacityPercent;
        bool collapseWhenDimmed;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            udpEnabled = cfg.EnableHeadTrackingUdp;
            overlayDimOnGuiFocus = cfg.OverlayDimOnGuiFocus;
            yawThresholdDeg = cfg.HeadTrackingYawThresholdDeg;
            pitchThresholdDeg = cfg.HeadTrackingPitchThresholdDeg;
            dimOpacityPercent = cfg.HeadTrackingDimOpacityPercent;
            collapseWhenDimmed = cfg.HeadTrackingCollapseContextWhenDimmed;
        }

        var ship = _fileWatcher.State;
        bool guiPanelOpen = overlayDimOnGuiFocus && ship.GuiFocus != 0;

        HeadTrackingOverlayState next;
        bool shouldPublish = false;
        int nextExpiryDelayMs = Timeout.Infinite;

        lock (_sync)
        {
            var sample = _latestSample;
            TimeSpan age = sample is not null ? (utcNow - sample.ReceivedAtUtc) : TimeSpan.MaxValue;
            bool signalActive = udpEnabled &&
                                sample is not null &&
                                age <= SignalTimeout;
            if (signalActive)
            {
                double remMs = (SignalTimeout - age).TotalMilliseconds + 200.0;
                nextExpiryDelayMs = Math.Clamp((int)Math.Ceiling(remMs), 200, 10_000);
            }

            double yaw = signalActive ? sample!.Yaw : 0;
            double pitch = signalActive ? sample!.Pitch : 0;
            double roll = signalActive ? sample!.Roll : 0;

            bool lookingAtSidePanel = signalActive &&
                                      EvaluateLookingAway(
                                          yaw,
                                          pitch,
                                          yawThresholdDeg,
                                          pitchThresholdDeg,
                                          _wasLookingAway);
            _wasLookingAway = lookingAtSidePanel;

            bool dimmed = lookingAtSidePanel || guiPanelOpen;
            double opacityFactor = dimmed
                ? Math.Clamp(dimOpacityPercent, 5, 80) / 100.0
                : 1.0;
            bool collapseContext = dimmed && collapseWhenDimmed;

            string statusText;
            if (!udpEnabled)
            {
                statusText = guiPanelOpen ? $"GuiFocus #{ship.GuiFocus} · Dim {dimOpacityPercent}%" : "Off";
            }
            else if (!signalActive)
            {
                statusText = _boundPort == 0
                    ? (guiPanelOpen ? $"UDP bind error · GuiFocus #{ship.GuiFocus}" : "UDP bind error")
                    : (guiPanelOpen
                        ? $"UDP :{_boundPort} (idle) · GuiFocus #{ship.GuiFocus}"
                        : $"UDP :{_boundPort} waiting");
            }
            else
            {
                string gazeTag = lookingAtSidePanel ? "DIM" : "CENTER";
                statusText = string.Create(
                    CultureInfo.InvariantCulture,
                    $"UDP :{_boundPort} · Y:{yaw:0.#}° P:{pitch:0.#}° · {gazeTag}");
            }

            next = new HeadTrackingOverlayState(
                Enabled: udpEnabled,
                SignalActive: signalActive,
                Yaw: Math.Round(yaw, 1),
                Pitch: Math.Round(pitch, 1),
                Roll: Math.Round(roll, 1),
                IsLookingAtSidePanel: lookingAtSidePanel,
                GuiPanelOpen: guiPanelOpen,
                TargetOpacityFactor: Math.Round(opacityFactor, 3),
                CollapseSecondaryContext: collapseContext,
                StatusText: statusText);

            Volatile.Write(ref _currentState, next);

            var prev = _lastPublishedState;
            bool significantAngleDelta =
                Math.Abs(next.Yaw - prev.Yaw) >= 1.5 ||
                Math.Abs(next.Pitch - prev.Pitch) >= 1.5;
            bool statusChanged = !string.Equals(next.StatusText, prev.StatusText, StringComparison.Ordinal) &&
                                 !next.SignalActive;

            if (next.Enabled != prev.Enabled ||
                next.SignalActive != prev.SignalActive ||
                next.IsLookingAtSidePanel != prev.IsLookingAtSidePanel ||
                next.GuiPanelOpen != prev.GuiPanelOpen ||
                Math.Abs(next.TargetOpacityFactor - prev.TargetOpacityFactor) > 0.001 ||
                next.CollapseSecondaryContext != prev.CollapseSecondaryContext ||
                significantAngleDelta ||
                statusChanged)
            {
                _lastPublishedState = next;
                shouldPublish = true;
            }
        }

        if (Volatile.Read(ref _disposed) == 0)
        {
            try { _signalExpiryTimer.Change(nextExpiryDelayMs, Timeout.Infinite); } catch (ObjectDisposedException) { }
        }

        if (shouldPublish)
            RaiseStateChanged(next);
    }

    private void RaiseStateChanged(HeadTrackingOverlayState state)
    {
        foreach (var h in Delegate.EnumerateInvocationList(StateChanged))
        {
            try { h(state); }
            catch (Exception ex) { AppDiagnosticsLogger.Error("HeadTracking", "StateChanged subscriber failed.", ex); }
        }
    }

    private static void StopListenerResources(CancellationTokenSource? cts, UdpClient? udp)
    {
        try { cts?.Cancel(); } catch { }
        try { udp?.Close(); } catch { }
        try { udp?.Dispose(); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        try { _signalExpiryTimer.Dispose(); } catch { }

        CancellationTokenSource? cts;
        UdpClient? udp;
        lock (_sync)
        {
            cts = _listenerCts;
            udp = _udpClient;
            _listenerCts = null;
            _udpClient = null;
            _listenerTask = null;
            _boundPort = 0;
        }

        StopListenerResources(cts, udp);
    }
}
