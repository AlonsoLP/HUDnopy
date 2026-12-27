// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/HardwareAndInput/HapticTelemetryService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Opt-in sub-bass NAudio 3.4 synthesizer (22-58 Hz) for ButtKicker /
//              Bass Shaker transducers driven by Status.json and Journal events.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace HUDnopy.Services;

public enum HapticEffectKind
{
    Impact,
    FsdJump,
    Mechanical,
    Touchdown,
    HeatPulse
}

/// <summary>
/// Generates sub-bass tactile pulses (22-58 Hz) on a secondary WASAPI output device
/// when physical ship events occur. Performs zero audio I/O when disabled.
/// </summary>
public sealed class HapticTelemetryService : IDisposable
{
    private const int SampleRate = 44100;
    private const int MaxConcurrentPulses = 2;

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _disposeToken;
    private readonly Lock _stateLock = new();
    private static readonly ConcurrentDictionary<HapticEffectKind, byte[]> UnityWavCache = new();

    private bool _hasPrevState;
    private bool _lastReplayMode;
    private bool _prevGearDown;
    private bool _prevHardpoints;
    private bool _prevScoop;
    private bool _prevShieldsUp;
    private DateTimeOffset _lastHeatPulseUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastImpactUtc = DateTimeOffset.MinValue;
    private int _activePulses;
    private int _disposed;
    internal Action<HapticEffectKind, double>? PulseEmittedForTest { get; set; }

    public HapticTelemetryService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _disposeToken = _disposeCts.Token;

        _fileWatcher.StateUpdated += OnShipStateUpdated;
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
    }

    /// <summary>
    /// Synthesizes a 44.1 kHz 16-bit mono PCM WAV sub-bass pulse with smooth attack/decay
    /// (zero DC discontinuity) for Bass Shaker transducers.
    /// </summary>
    public static byte[] SynthesizeEffectWav(HapticEffectKind kind, double gain)
    {
        double clampedGain = double.IsFinite(gain) ? Math.Clamp(gain, 0.0, 1.0) : 0.75;
        int durationMs = kind switch
        {
            HapticEffectKind.FsdJump => 520,
            HapticEffectKind.HeatPulse => 260,
            HapticEffectKind.Impact => 180,
            HapticEffectKind.Touchdown => 160,
            _ => 120
        };

        int sampleCount = SampleRate * durationMs / 1000;
        int dataSize = checked(sampleCount * sizeof(short));
        byte[] buffer = new byte[44 + dataSize];
        using (var ms = new MemoryStream(buffer, writable: true))
        using (var writer = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            AudioPlaybackHelper.WritePcm16WavHeader(writer, SampleRate, dataSize, channels: 1);

            double phase = 0.0;
            for (int i = 0; i < sampleCount; i++)
            {
                double t = i / (double)Math.Max(1, sampleCount - 1);
                double freq = kind switch
                {
                    HapticEffectKind.Impact => 34.0 - 12.0 * t,
                    HapticEffectKind.FsdJump => t < 0.5 ? (26.0 + 44.0 * t) : (48.0 - 52.0 * (t - 0.5)),
                    HapticEffectKind.Touchdown => 28.0 - 4.0 * t,
                    HapticEffectKind.HeatPulse => 52.0,
                    _ => 42.0
                };

                phase += 2.0 * Math.PI * freq / SampleRate;
                double attack = Math.Sin(Math.Min(1.0, t * 10.0) * Math.PI * 0.5);
                double release = Math.Sin(Math.Min(1.0, (1.0 - t) * 8.0) * Math.PI * 0.5);
                double pulseShape = kind == HapticEffectKind.HeatPulse
                    ? Math.Abs(Math.Sin(t * 2.0 * Math.PI))
                    : 1.0;

                double sample = Math.Sin(phase) * attack * release * pulseShape * clampedGain * 0.85;
                writer.Write((short)Math.Clamp(sample * short.MaxValue, short.MinValue, short.MaxValue));
            }
        }

        return buffer;
    }

    public bool TriggerTestPulse(HapticEffectKind kind = HapticEffectKind.Impact)
    {
        if (Volatile.Read(ref _disposed) != 0 || !AudioPlaybackHelper.IsLocalOutputSupported)
            return false;
        double gain;
        string? deviceId;
        lock (ConfigService.StateSyncRoot)
        {
            gain = Math.Clamp(_configService.Current.HapticGainPercent, 10, 100) / 100.0;
            deviceId = _configService.Current.HapticOutputDeviceId;
        }
        PlayPulseAsync(kind, gain, deviceId);
        return true;
    }

    private void OnShipStateUpdated(ShipState s)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        bool enableHaptics;
        int gainPercent;
        lock (ConfigService.StateSyncRoot)
        {
            enableHaptics = _configService.Current.EnableHaptics;
            gainPercent = _configService.Current.HapticGainPercent;
        }

        HapticEffectKind? triggered = null;
        lock (_stateLock)
        {
            bool inReplay = _fileWatcher.IsReplayMode;
            if (!_hasPrevState || inReplay != _lastReplayMode)
            {
                _hasPrevState = s.HasStatusTelemetry;
                _lastReplayMode = inReplay;
                _prevGearDown = s.LandingGearDown;
                _prevHardpoints = s.HardpointsDeployed;
                _prevScoop = s.CargoScoopDeployed;
                _prevShieldsUp = s.ShieldsUp;
                return;
            }

            if (s.HasStatusTelemetry)
            {
                bool triggeredMechanical =
                    s.LandingGearDown != _prevGearDown ||
                    s.HardpointsDeployed != _prevHardpoints ||
                    s.CargoScoopDeployed != _prevScoop;
                bool shieldLost = _prevShieldsUp && !s.ShieldsUp && s.InMainShip && !s.Docked;

                if (enableHaptics && gainPercent > 0)
                {
                    DateTimeOffset now = DateTimeOffset.UtcNow;
                    if (shieldLost && (now - _lastImpactUtc).TotalMilliseconds >= 250)
                    {
                        _lastImpactUtc = now;
                        triggered = HapticEffectKind.Impact;
                    }
                    else if (triggeredMechanical)
                    {
                        triggered = HapticEffectKind.Mechanical;
                    }
                    else if (s.OverHeating && (now - _lastHeatPulseUtc).TotalSeconds >= 4.0)
                    {
                        _lastHeatPulseUtc = now;
                        triggered = HapticEffectKind.HeatPulse;
                    }
                }

                _prevGearDown = s.LandingGearDown;
                _prevHardpoints = s.HardpointsDeployed;
                _prevScoop = s.CargoScoopDeployed;
                _prevShieldsUp = s.ShieldsUp;
            }
        }

        if (triggered is { } kind)
            TryEmitConfiguredPulse(kind);
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 || (gameEvent.IsHistorical && !gameEvent.IsReplay))
            return;

        bool enableHaptics;
        int gainPercent;
        lock (ConfigService.StateSyncRoot)
        {
            enableHaptics = _configService.Current.EnableHaptics;
            gainPercent = _configService.Current.HapticGainPercent;
        }
        if (!enableHaptics || gainPercent <= 0)
            return;

        HapticEffectKind? kind = gameEvent.EventType switch
        {
            "UnderAttack" or "HullDamage" => HapticEffectKind.Impact,
            "ShieldState" => IsShieldsDownEvent(gameEvent) ? HapticEffectKind.Impact : null,
            "StartJump" or "FSDJump" => HapticEffectKind.FsdJump,
            "Touchdown" or "Docked" => HapticEffectKind.Touchdown,
            "HeatDamage" => HapticEffectKind.HeatPulse,
            _ => null
        };

        if (kind == HapticEffectKind.Impact)
        {
            lock (_stateLock)
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                if ((now - _lastImpactUtc).TotalMilliseconds < 250)
                    return;
                _lastImpactUtc = now;
            }
        }

        if (kind is { } effect)
            TryEmitConfiguredPulse(effect);
    }

    private static bool IsShieldsDownEvent(GameJournalEvent gameEvent) =>
        gameEvent.Data.ValueKind == System.Text.Json.JsonValueKind.Object &&
        gameEvent.Data.TryGetProperty("ShieldsUp", out var su) &&
        su.ValueKind == System.Text.Json.JsonValueKind.False;

    private void TryEmitConfiguredPulse(HapticEffectKind kind)
    {
        bool enableHaptics;
        int gainPercent;
        string? deviceId;
        lock (ConfigService.StateSyncRoot)
        {
            enableHaptics = _configService.Current.EnableHaptics;
            gainPercent = _configService.Current.HapticGainPercent;
            deviceId = _configService.Current.HapticOutputDeviceId;
        }
        if (!enableHaptics || gainPercent <= 0)
            return;

        double gain = Math.Clamp(gainPercent, 0, 100) / 100.0;
        if (PulseEmittedForTest is { } hook)
        {
            hook(kind, gain);
            return;
        }
        PlayPulseAsync(kind, gain, deviceId);
    }

    private void PlayPulseAsync(HapticEffectKind kind, double gain, string? deviceId)
    {
        if (Volatile.Read(ref _disposed) != 0 || _disposeToken.IsCancellationRequested || !AudioPlaybackHelper.IsLocalOutputSupported)
            return;

        if (Interlocked.Increment(ref _activePulses) > MaxConcurrentPulses)
        {
            Interlocked.Decrement(ref _activePulses);
            return;
        }

        float clampedGain = (float)(double.IsFinite(gain) ? Math.Clamp(gain, 0.0, 1.0) : 0.75);
        _ = Task.Run(async () =>
        {
            try
            {
                if (Volatile.Read(ref _disposed) != 0 || _disposeToken.IsCancellationRequested)
                    return;

                byte[] wav = UnityWavCache.GetOrAdd(kind, static k => SynthesizeEffectWav(k, 1.0));
                using var ms = new MemoryStream(wav, writable: false);
                using var reader = new WaveFileReader(ms);
                var sampleProvider = new VolumeSampleProvider(reader.ToSampleProvider()) { Volume = clampedGain };
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var output = AudioPlaybackHelper.CreateAndInitOutputPlayer(
                    sampleProvider,
                    latencyMs: 40,
                    deviceId: deviceId,
                    allowDefaultFallback: string.IsNullOrWhiteSpace(deviceId));
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeToken);
                EventHandler<StoppedEventArgs> onStopped = (_, _) => tcs.TrySetResult();
                output.PlaybackStopped += onStopped;
                try
                {
                    if (Volatile.Read(ref _disposed) != 0 || _disposeToken.IsCancellationRequested)
                        return;
                    output.Play();
                    await Task.WhenAny(tcs.Task, Task.Delay(900, delayCts.Token)).ConfigureAwait(false);
                }
                finally
                {
                    try { delayCts.Cancel(); } catch { }
                    output.PlaybackStopped -= onStopped;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("Haptics", $"Bass shaker playback warning: {ex.Message}");
            }
            finally
            {
                Interlocked.Decrement(ref _activePulses);
            }
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        try { _disposeCts.Cancel(); } catch { }
        try { _disposeCts.Dispose(); } catch { }
    }
}
