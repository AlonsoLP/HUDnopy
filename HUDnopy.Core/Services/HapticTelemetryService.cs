// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/HapticTelemetryService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Opt-in sub-bass NAudio 3.3 synthesizer (22-58 Hz) for ButtKicker /
//              Bass Shaker transducers driven by Status.json and Journal events.
// -----------------------------------------------------------------------------

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;
using NAudio.Wave;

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
    private readonly Lock _stateLock = new();

    private bool _hasPrevState;
    private bool _prevGearDown;
    private bool _prevHardpoints;
    private bool _prevScoop;
    private bool _prevShieldsUp;
    private DateTimeOffset _lastHeatPulseUtc = DateTimeOffset.MinValue;
    private int _activePulses;
    private int _disposed;

    public HapticTelemetryService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));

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
        using var ms = new MemoryStream(44 + dataSize);
        using var writer = new BinaryWriter(ms);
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

        writer.Flush();
        return ms.ToArray();
    }

    public bool TriggerTestPulse(HapticEffectKind kind = HapticEffectKind.Impact)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;
        double gain = Math.Clamp(_configService.Current.HapticGainPercent, 10, 100) / 100.0;
        PlayPulseAsync(kind, gain, _configService.Current.HapticOutputDeviceId);
        return true;
    }

    private void OnShipStateUpdated(ShipState s)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        HapticEffectKind? triggered = null;
        lock (_stateLock)
        {
            if (!_hasPrevState)
            {
                _hasPrevState = s.HasStatusTelemetry;
                _prevGearDown = s.LandingGearDown;
                _prevHardpoints = s.HardpointsDeployed;
                _prevScoop = s.CargoScoopDeployed;
                _prevShieldsUp = s.ShieldsUp;
                return;
            }

            if (s.HasStatusTelemetry)
            {
                if (_prevShieldsUp && !s.ShieldsUp && s.InMainShip && !s.Docked)
                    triggered = HapticEffectKind.Impact;
                else if (s.LandingGearDown != _prevGearDown ||
                         s.HardpointsDeployed != _prevHardpoints ||
                         s.CargoScoopDeployed != _prevScoop)
                {
                    triggered = HapticEffectKind.Mechanical;
                }
                else if (s.OverHeating && (DateTimeOffset.UtcNow - _lastHeatPulseUtc).TotalSeconds >= 4.0)
                {
                    _lastHeatPulseUtc = DateTimeOffset.UtcNow;
                    triggered = HapticEffectKind.HeatPulse;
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

        HapticEffectKind? kind = gameEvent.EventType switch
        {
            "UnderAttack" or "HullDamage" or "ShieldState" => HapticEffectKind.Impact,
            "StartJump" or "FSDJump" => HapticEffectKind.FsdJump,
            "Touchdown" or "Docked" => HapticEffectKind.Touchdown,
            "HeatDamage" => HapticEffectKind.HeatPulse,
            _ => null
        };

        if (kind is { } effect)
            TryEmitConfiguredPulse(effect);
    }

    private void TryEmitConfiguredPulse(HapticEffectKind kind)
    {
        var cfg = _configService.Current;
        if (!cfg.EnableHaptics || cfg.HapticGainPercent <= 0)
            return;

        double gain = Math.Clamp(cfg.HapticGainPercent, 0, 100) / 100.0;
        PlayPulseAsync(kind, gain, cfg.HapticOutputDeviceId);
    }

    private void PlayPulseAsync(HapticEffectKind kind, double gain, string? deviceId)
    {
        if (Interlocked.Increment(ref _activePulses) > MaxConcurrentPulses)
        {
            Interlocked.Decrement(ref _activePulses);
            return;
        }

        byte[] wav = SynthesizeEffectWav(kind, gain);
        CancellationToken ct = _disposeCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                using var ms = new MemoryStream(wav, writable: false);
                using var reader = new WaveFileReader(ms);
                var sampleProvider = reader.ToSampleProvider();
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var output = AudioPlaybackHelper.CreateAndInitOutputPlayer(sampleProvider, latencyMs: 40, deviceId: deviceId);
                EventHandler<StoppedEventArgs> onStopped = (_, _) => tcs.TrySetResult();
                output.PlaybackStopped += onStopped;
                try
                {
                    output.Play();
                    await Task.WhenAny(tcs.Task, Task.Delay(900, ct)).ConfigureAwait(false);
                }
                finally
                {
                    output.PlaybackStopped -= onStopped;
                }
            }
            catch (OperationCanceledException) { }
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
