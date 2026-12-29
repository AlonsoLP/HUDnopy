// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Audio/AudioPlaybackHelper.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: NAudio 3.4 helpers providing low-latency WasapiPlayer output with
//              per-channel device routing, master/channel gain mixer, EffectChain
//              mic conditioning, COVAS voice DSP + live FFT spectrum, and sci-fi SFX.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Abstractions;
using HUDnopy.Models;
using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Effects;
using NAudio.Wave;

namespace HUDnopy.Services;

/// <summary>
/// Represents an active audio output (render) or capture device.
/// </summary>
public sealed record AudioDeviceOption(string Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>
/// Shared NAudio 3.4 audio helpers for low-latency WASAPI playback, device routing,
/// master mixer gains, COVAS voice DSP + FFT analysis, and synthesized console SFX.
/// </summary>
public static class AudioPlaybackHelper
{
    private const int SharedFftSize = 512;
    private static readonly Lazy<byte[]> DeckClickWav = new(SynthesizeDeckClickWav);
    private static long _lastDeckClickTick;
    private static int _activeDeckClicks;

    /// <summary>
    /// Precomputed 512-point Hann window shared by voice and radio real-time FFT visualizers.
    /// </summary>
    internal static readonly float[] HannWindow512 = CreateHannWindow(SharedFftSize);

    private static float[] CreateHannWindow(int size)
    {
        var window = new float[size];
        float denom = Math.Max(1, size - 1);
        for (int i = 0; i < size; i++)
            window[i] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / denom));
        return window;
    }

    private sealed class OwnedDeviceWavePlayer(IWavePlayer inner, MMDevice ownedDevice) : IWavePlayer
    {
        private int _disposed;

        public PlaybackState PlaybackState => inner.PlaybackState;
        public float Volume { get => inner.Volume; set => inner.Volume = value; }
        public WaveFormat OutputWaveFormat => inner.OutputWaveFormat;

        public event EventHandler<StoppedEventArgs>? PlaybackStopped
        {
            add => inner.PlaybackStopped += value;
            remove => inner.PlaybackStopped -= value;
        }

        public void Init(IWaveProvider waveProvider) => inner.Init(waveProvider);
        public void Play() => inner.Play();
        public void Stop() => inner.Stop();
        public void Pause() => inner.Pause();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try { inner.Dispose(); } catch { }
            if (OperatingSystem.IsWindows())
            {
                try { ownedDevice.Dispose(); } catch { }
            }
        }
    }

    /// <summary>Gets whether local PCM audio output playback is supported on the active platform.</summary>
    public static bool IsLocalOutputSupported => PlatformServices.AudioOutput.IsSupported;

    /// <summary>Gets whether local live internet radio stream decoding is supported on the active platform.</summary>
    public static bool IsRadioStreamDecoderSupported => PlatformServices.AudioOutput.IsStreamDecoderSupported;

    /// <summary>
    /// Enumerates active audio output (render) devices via the active platform audio backend.
    /// </summary>
    public static IReadOnlyList<AudioDeviceOption> GetOutputDevices(string defaultLabel = "System Default") =>
        PlatformServices.AudioOutput.GetOutputDevices(defaultLabel);

    /// <summary>
    /// Enumerates active Windows audio output (render) devices.
    /// </summary>
    internal static IReadOnlyList<AudioDeviceOption> GetWindowsOutputDevices(string defaultLabel = "System Default")
    {
        var list = new List<AudioDeviceOption> { new("", defaultLabel) };
        if (!OperatingSystem.IsWindows())
            return list;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var dev in endpoints)
            {
                try
                {
                    list.Add(new AudioDeviceOption(dev.ID, dev.FriendlyName));
                }
                finally
                {
                    dev.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Audio", $"Could not enumerate output devices: {ex.Message}");
        }
        return list;
    }

    /// <summary>
    /// Computes the effective linear gain (0..1) for a mixer channel ("radio", "voice", "alerts")
    /// taking master volume/mute and per-channel volume/mute into account.
    /// </summary>
    public static float ComputeChannelGain(AppConfig cfg, string channel)
    {
        if (cfg.AudioMasterMuted)
            return 0f;

        float master = Math.Clamp(cfg.AudioMasterVolumePercent, 0, 100) / 100f;
        return channel.ToLowerInvariant() switch
        {
            "radio" => cfg.AudioRadioMuted ? 0f : master * (Math.Clamp(cfg.RadioVolumePercent, 0, 100) / 100f),
            "voice" => cfg.AudioVoiceMuted ? 0f : master * (Math.Clamp(cfg.AudioVoiceVolumePercent, 0, 100) / 100f),
            "alerts" => cfg.AudioAlertsMuted ? 0f : master * (Math.Clamp(cfg.AlertSoundVolumePercent, 0, 100) / 100f),
            _ => master
        };
    }

    public static string NormalizeVoiceDspMode(string? mode) =>
        (mode ?? "natural").Trim().ToLowerInvariant() switch
        {
            "covas" or "ship" or "cabin" => "covas",
            "eva" or "helmet" or "intercom" => "eva",
            _ => "natural"
        };

    /// <summary>
    /// Creates and initializes an audio player for <paramref name="source"/> via the active platform audio backend.
    /// </summary>
    public static IWavePlayer CreateAndInitOutputPlayer(
        ISampleProvider source,
        int latencyMs = 80,
        string? deviceId = null,
        bool allowDefaultFallback = true) =>
        PlatformServices.AudioOutput.CreateAndInitOutputPlayer(source, latencyMs, deviceId, allowDefaultFallback);

    /// <summary>
    /// Creates and initializes a Windows audio player for <paramref name="source"/>, falling back to <see cref="WaveOut"/>
    /// if WASAPI <c>Init()</c> fails (e.g., unsupported format, exclusive-mode lock, or unplugged device).
    /// </summary>
    internal static IWavePlayer CreateWindowsOutputPlayer(
        ISampleProvider source,
        int latencyMs = 80,
        string? deviceId = null,
        bool allowDefaultFallback = true)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Audio output playback via WASAPI/WaveOut is currently supported on Windows only.");

        IWavePlayer? wasapi = null;
        try
        {
            wasapi = CreateWasapiPlayerInternal(latencyMs, deviceId, allowDefaultFallback);
            wasapi.Init(source);
            return wasapi;
        }
        catch (Exception ex)
        {
            try { wasapi?.Dispose(); } catch { }
            if (!allowDefaultFallback && !string.IsNullOrWhiteSpace(deviceId))
                throw;

            AppDiagnosticsLogger.Warn("Audio", $"WasapiPlayer init failed (HResult=0x{ex.HResult:X8}: {ex.Message}); falling back to WaveOut.");
            var waveOut = new WaveOut
            {
                BufferMilliseconds = Math.Max(20, latencyMs / 2),
                NumberOfBuffers = 2
            };
            try
            {
                waveOut.Init(source);
                return waveOut;
            }
            catch
            {
                if (OperatingSystem.IsWindows())
                {
                    try { waveOut.Dispose(); } catch { }
                }
                throw;
            }
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IWavePlayer CreateWasapiPlayerInternal(int latencyMs, string? deviceId, bool allowDefaultFallback = true)
    {
        var builder = new WasapiPlayerBuilder()
            .WithLatency(latencyMs)
            .WithLowLatency()
            .WithMmcssThreadPriority("Audio");

        MMDevice? selectedDevice = null;
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var dev = enumerator.GetDevice(deviceId.Trim());
                if (dev is not null)
                {
                    bool active = false;
                    try
                    {
                        active = dev.State == DeviceState.Active;
                    }
                    catch
                    {
                        dev.Dispose();
                        throw;
                    }

                    if (active)
                    {
                        selectedDevice = dev;
                        builder = builder.WithDevice(dev);
                    }
                    else
                    {
                        dev.Dispose();
                    }
                }
            }
            catch (Exception devEx)
            {
                if (!allowDefaultFallback)
                    throw new InvalidOperationException($"Requested output device '{deviceId}' unavailable: {devEx.Message}", devEx);
                AppDiagnosticsLogger.Warn("Audio", $"Requested output device '{deviceId}' unavailable ({devEx.Message}); using default.");
            }

            if (selectedDevice is null && !allowDefaultFallback)
                throw new InvalidOperationException($"Requested output device '{deviceId}' is inactive or unavailable.");
        }

        IWavePlayer player;
        try
        {
            player = builder.Build();
        }
        catch
        {
            selectedDevice?.Dispose();
            throw;
        }

        return selectedDevice is not null
            ? new OwnedDeviceWavePlayer(player, selectedDevice)
            : player;
    }

    /// <summary>
    /// Plays a brief synthesized sci-fi cockpit switch click on Control Deck button presses.
    /// </summary>
    public static void PlayDeckClickSfx(AppConfig cfg)
    {
        if (!IsLocalOutputSupported)
            return;

        bool enabled;
        float gain;
        string deviceId;
        lock (ConfigService.StateSyncRoot)
        {
            enabled = cfg.AudioDeckClickEnabled;
            gain = enabled ? ComputeChannelGain(cfg, "alerts") * 0.42f : 0f;
            deviceId = cfg.AudioAlertsOutputDeviceId;
        }
        if (!enabled || gain <= 0.005f)
            return;

        long nowTick = Environment.TickCount64;
        long prevTick = Volatile.Read(ref _lastDeckClickTick);
        if (nowTick - prevTick < 30 || Volatile.Read(ref _activeDeckClicks) >= 2)
            return;
        if (Interlocked.CompareExchange(ref _lastDeckClickTick, nowTick, prevTick) != prevTick)
            return;

        if (Interlocked.Increment(ref _activeDeckClicks) > 2)
        {
            Interlocked.Decrement(ref _activeDeckClicks);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var ms = new MemoryStream(DeckClickWav.Value, writable: false);
                using var reader = new WaveFileReader(ms);
                var vol = new NAudio.Wave.SampleProviders.VolumeSampleProvider(reader.ToSampleProvider()) { Volume = gain };
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var output = CreateAndInitOutputPlayer(vol, latencyMs: 40, deviceId: deviceId);
                using var delayCts = new CancellationTokenSource();
                EventHandler<StoppedEventArgs> onStopped = (_, _) => tcs.TrySetResult();
                output.PlaybackStopped += onStopped;
                try
                {
                    output.Play();
                    await Task.WhenAny(tcs.Task, Task.Delay(500, delayCts.Token)).ConfigureAwait(false);
                }
                finally
                {
                    delayCts.Cancel();
                    output.PlaybackStopped -= onStopped;
                }
            }
            catch
            {
                // Non-fatal UI feedback SFX failure
            }
            finally
            {
                Interlocked.Decrement(ref _activeDeckClicks);
            }
        });
    }

    /// <summary>
    /// Safely extracts a ZIP archive to <paramref name="destinationDir"/> enforcing path traversal,
    /// Unix symlink rejection, entry count, and uncompressed byte limits.
    /// </summary>
    internal static void ExtractZipSafely(string zipPath, string destinationDir, int maxEntries, long maxTotalBytes)
    {
        if (JournalEventHelpers.HasReparsePointInPath(zipPath))
            throw new IOException($"Refusing to extract symbolic link ZIP archive '{zipPath}'.");
        string rootFull = Path.GetFullPath(destinationDir);
        if (JournalEventHelpers.HasReparsePointInPath(rootFull))
            throw new IOException($"Refusing to extract archive into reparse-point path '{destinationDir}'.");
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar))
            rootFull += Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > maxEntries)
            throw new InvalidDataException($"Zip archive exceeds entry limit ({archive.Entries.Count} > {maxEntries}).");

        long totalBytes = 0;
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        Span<byte> buf = stackalloc byte[8192];
        foreach (var entry in archive.Entries)
        {
            // Skip Unix symlink entries (st_mode S_IFLNK == 0xA000).
            uint unixMode = (uint)(entry.ExternalAttributes >> 16) & 0xF000u;
            if (unixMode == 0xA000u)
                continue;

            string destPath = Path.GetFullPath(Path.Combine(rootFull, entry.FullName));
            if (!destPath.StartsWith(rootFull, pathComparison))
                throw new InvalidDataException($"Blocked unsafe zip entry path: '{entry.FullName}'.");

            if (string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                if (JournalEventHelpers.HasReparsePointInPath(destPath))
                    throw new IOException($"Refusing to extract into reparse-point directory '{destPath}'.");
                Directory.CreateDirectory(destPath);
                continue;
            }

            if (entry.Length < 0 || entry.Length > maxTotalBytes || totalBytes + entry.Length > maxTotalBytes)
                throw new InvalidDataException("Zip archive uncompressed size exceeds limit.");

            string? parentDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                if (JournalEventHelpers.HasReparsePointInPath(parentDir))
                    throw new IOException($"Refusing to extract into reparse-point directory '{parentDir}'.");
                Directory.CreateDirectory(parentDir);
            }
            if (JournalEventHelpers.HasReparsePointInPath(destPath))
                throw new IOException($"Refusing to overwrite reparse-point file '{destPath}'.");

            using var entryStream = entry.Open();
            using var outFs = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            int read;
            while ((read = entryStream.Read(buf)) > 0)
            {
                totalBytes += read;
                if (totalBytes > maxTotalBytes)
                    throw new InvalidDataException("Zip archive extracted byte limit exceeded.");
                outFs.Write(buf[..read]);
            }
        }
    }

    /// <summary>
    /// Recursively moves staged files and directories from <paramref name="sourceDir"/> into <paramref name="destDir"/>.
    /// </summary>
    internal static void MergeDirectoryContents(string sourceDir, string destDir)
    {
        if (JournalEventHelpers.HasReparsePointInPath(destDir))
            throw new IOException($"Refusing to merge into reparse-point directory '{destDir}'.");
        Directory.CreateDirectory(destDir);
        foreach (string subDir in Directory.EnumerateDirectories(sourceDir))
        {
            string targetSubDir = Path.Combine(destDir, Path.GetFileName(subDir));
            MergeDirectoryContents(subDir, targetSubDir);
        }
        foreach (string file in Directory.EnumerateFiles(sourceDir))
        {
            string destFile = Path.Combine(destDir, Path.GetFileName(file));
            if (JournalEventHelpers.HasReparsePointInPath(destFile))
                throw new IOException($"Refusing to overwrite reparse-point file '{destFile}'.");
            File.Move(file, destFile, overwrite: true);
        }
    }

    /// <summary>
    /// Writes a standard 44-byte little-endian PCM16 RIFF/WAVE header to <paramref name="writer"/>.
    /// </summary>
    internal static void WritePcm16WavHeader(BinaryWriter writer, int sampleRate, int dataSize, short channels = 1)
    {
        short blockAlign = checked((short)(channels * sizeof(short)));
        int byteRate = checked(sampleRate * blockAlign);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataSize);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write(channels);
        writer.Write(sampleRate);
        writer.Write(byteRate);
        writer.Write(blockAlign);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataSize);
    }

    private static byte[] SynthesizeDeckClickWav()
    {
        const int sr = 22050;
        const int samples = 620; // ~28 ms crisp sci-fi tactile click
        int dataSize = samples * sizeof(short);
        var buf = new byte[44 + dataSize];
        using var ms = new MemoryStream(buf, writable: true);
        using var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true);
        WritePcm16WavHeader(w, sr, dataSize);

        double phase = 0;
        for (int i = 0; i < samples; i++)
        {
            double t = i / (double)samples;
            double freq = 1850.0 - 950.0 * t;
            phase += 2.0 * Math.PI * freq / sr;
            double env = Math.Sin(Math.Min(1.0, t * 14.0) * Math.PI * 0.5) * Math.Exp(-t * 6.2);
            double s = Math.Sin(phase) * 0.65 * env;
            w.Write((short)Math.Clamp(s * short.MaxValue, short.MinValue, short.MaxValue));
        }
        return buf;
    }

    /// <summary>
    /// Acoustic features extracted from a mono PCM16 voice frame for lightweight VAD filtering.
    /// </summary>
    public readonly record struct VoiceActivityFeatures(double Rms, double VocalRms, double Zcr, double VocalBandRatio);

    /// <summary>
    /// Computes full-band RMS, vocal-band RMS (~170–3400 Hz), high-passed zero-crossing rate,
    /// and vocal-band energy ratio in a single pass over 16-bit little-endian PCM so sub-bass
    /// engine rumble, DC bias, cooling fans, and low-frequency thumps are rejected without
    /// rejecting deep male voices.
    /// </summary>
    public static VoiceActivityFeatures AnalyzeVoiceFramePcm16(ReadOnlySpan<byte> pcm16, int sampleRate = 16000)
    {
        int samples = pcm16.Length / 2;
        if (samples <= 0)
            return new VoiceActivityFeatures(0, 0, 0, 0);

        int sr = Math.Clamp(sampleRate, 8000, 192000);
        double aHp = Math.Exp(-2.0 * Math.PI * 170.0 / sr);
        double aLp = 1.0 - Math.Exp(-2.0 * Math.PI * 3400.0 / sr);

        double sumSq = 0;
        double sumVocalSq = 0;
        int zeroCrossings = 0;
        double prevX = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(pcm16.Slice(0, 2)) / 32768.0;
        double prevHp = 0;
        double yHp = 0;
        double yLp = 0;

        for (int i = 0; i < samples; i++)
        {
            short s = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(pcm16.Slice(i * 2, 2));
            double x = s / 32768.0;
            sumSq += x * x;

            // Exact-exponential 1st-order HPF (~170 Hz) cascaded with 1st-order LPF (~3400 Hz)
            yHp = aHp * (yHp + x - prevX);
            prevX = x;
            yLp += aLp * (yHp - yLp);
            sumVocalSq += yLp * yLp;

            // Measure ZCR after DC/sub-bass removal so USB mic DC offset or engine rumble cannot collapse ZCR to 0
            if (i > 0 && ((yHp >= 0 && prevHp < 0) || (yHp < 0 && prevHp >= 0)))
                zeroCrossings++;
            prevHp = yHp;
        }

        double rms = Math.Sqrt(sumSq / samples);
        double vocalRms = Math.Sqrt(sumVocalSq / samples);
        double zcr = (double)zeroCrossings / samples;
        double vocalRatio = sumSq > 1e-12 ? Math.Clamp(sumVocalSq / sumSq, 0.0, 1.0) : 0.0;
        return new VoiceActivityFeatures(rms, vocalRms, zcr, vocalRatio);
    }

    /// <summary>
    /// Evaluates whether a mono PCM16 frame represents human speech energy rather than ambient rumble or hiss.
    /// Compares <see cref="VoiceActivityFeatures.VocalRms"/> against <paramref name="rmsThreshold"/> so
    /// sub-bass rumble never masquerades as voice energy.
    /// </summary>
    public static bool IsVoiceActivityFrame(
        VoiceActivityFeatures features,
        double rmsThreshold,
        double minZcr = 0.02,
        double maxZcr = 0.50,
        double minVocalRatio = 0.22) =>
        features.VocalRms >= rmsThreshold &&
        features.Zcr >= minZcr &&
        features.Zcr <= maxZcr &&
        features.VocalBandRatio >= minVocalRatio;

    /// <summary>
    /// Conditions 16-bit PCM voice audio using NAudio 3's <see cref="EffectChain"/>
    /// (<see cref="GateEffect"/> + <see cref="CompressorEffect"/>) to suppress background
    /// fan/HOTAS noise and normalize commander speech before Whisper/Gemini transcription.
    /// </summary>
    public static byte[] ProcessVoicePcmForRecognition(byte[] rawPcm16, int sampleRate = 16000, int channels = 1)
    {
        if (rawPcm16.Length < 64)
            return rawPcm16;

        try
        {
            var waveFormat = new WaveFormat(sampleRate, 16, channels);
            using var inputMs = new MemoryStream(rawPcm16, writable: false);
            using var rawStream = new RawSourceWaveStream(inputMs, waveFormat);

            var chain = new EffectChain(rawStream.ToSampleProvider())
                .Add(new GateEffect { ThresholdDb = -45f })
                .Add(new CompressorEffect { ThresholdDb = -18f, Ratio = 3.5f });

            var pcm16Out = chain.ToWaveProvider16();
            using var output = new MemoryStream(rawPcm16.Length);
            Span<byte> chunk = stackalloc byte[4096];
            int read;
            while ((read = pcm16Out.Read(chunk)) > 0)
                output.Write(chunk[..read]);

            return output.Length > 0 ? output.ToArray() : rawPcm16;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Audio", $"EffectChain voice conditioning failed; using raw PCM ({ex.Message}).");
            return rawPcm16;
        }
    }

    /// <summary>
    /// NAudio ISampleProvider for COVAS/TTS playback: applies ship-computer ("covas") or
    /// EVA-helmet ("eva") BiQuadFilter DSP, optional opening roger-beep, channel volume gain,
    /// and real-time 18-band pre-fader FFT spectrum extraction.
    /// </summary>
    public sealed class VoiceDspSampleProvider : ISampleProvider
    {
        private enum VoiceDspKind : byte { Natural, Covas, Eva }

        private const int FftSize = SharedFftSize;
        private const int FftM = 9;
        private const int BandCount = 18;

        private readonly ISampleProvider _source;
        private readonly int _channels;
        private readonly int _sampleRate;
        private readonly float _maxCutoff;
        private readonly string _dspMode;
        private readonly VoiceDspKind _dspKind;
        private readonly float _gain;
        private readonly BiQuadFilter[] _hp;
        private readonly BiQuadFilter[] _lp;
        private readonly BiQuadFilter[] _peak;
        private readonly float[] _delayBuf;
        private int _delayPos;
        private int _rogerSamplesRemaining;
        private int _rogerTotalSamples;
        private double _rogerPhase;
        private int _fftSeq;
        private readonly Complex[] _fftBuf = new Complex[FftSize];
        private readonly float[] _scratchBands = new float[BandCount];
        private readonly float[] _smoothedBands = new float[BandCount];
        private readonly float[] _publishedBands = new float[BandCount];
        private readonly int[] _bandStart = new int[BandCount];
        private readonly int[] _bandEnd = new int[BandCount];
        private readonly double[] _bandTiltDb = new double[BandCount];
        private int _fftPos;

        public WaveFormat WaveFormat => _source.WaveFormat;

        public VoiceDspSampleProvider(ISampleProvider source, string dspMode, float gain, bool rogerBeep)
        {
            _source = source;
            _channels = Math.Max(1, source.WaveFormat.Channels);
            _sampleRate = Math.Max(8000, source.WaveFormat.SampleRate);
            _maxCutoff = _sampleRate * 0.45f;
            _dspMode = NormalizeVoiceDspMode(dspMode);
            _dspKind = _dspMode switch
            {
                "covas" => VoiceDspKind.Covas,
                "eva" => VoiceDspKind.Eva,
                _ => VoiceDspKind.Natural
            };
            _gain = Math.Clamp(gain, 0f, 1.5f);

            if (_dspKind != VoiceDspKind.Natural)
            {
                _hp = new BiQuadFilter[_channels];
                _lp = new BiQuadFilter[_channels];
                _peak = new BiQuadFilter[_channels];
                for (int c = 0; c < _channels; c++)
                    InitFiltersForChannel(c);
            }
            else
            {
                _hp = Array.Empty<BiQuadFilter>();
                _lp = Array.Empty<BiQuadFilter>();
                _peak = Array.Empty<BiQuadFilter>();
            }

            int usableMaxBin = Math.Clamp((int)(7500.0 * FftSize / _sampleRate), 24, FftSize / 2);
            double logRatio = Math.Log(usableMaxBin / 1.0);
            for (int b = 0; b < BandCount; b++)
            {
                int bStart = Math.Clamp((int)Math.Round(Math.Exp(logRatio * b / BandCount)), 1, usableMaxBin - 1);
                int bEnd = Math.Clamp((int)Math.Round(Math.Exp(logRatio * (b + 1) / BandCount)), bStart + 1, usableMaxBin);
                _bandStart[b] = bStart;
                _bandEnd[b] = bEnd;
                _bandTiltDb[b] = 12.0 * (b / (double)(BandCount - 1));
            }

            // 18 ms subtle cockpit slapback delay buffer for COVAS mode
            if (_dspMode == "covas")
            {
                int delaySamples = Math.Max(1, (int)(_sampleRate * 0.018)) * _channels;
                _delayBuf = new float[delaySamples];
            }
            else
            {
                _delayBuf = Array.Empty<float>();
            }

            if (rogerBeep)
            {
                _rogerTotalSamples = Math.Max(1, (int)(_sampleRate * 0.048)) * _channels;
                _rogerSamplesRemaining = _rogerTotalSamples;
            }
        }

        private void InitFiltersForChannel(int ch)
        {
            if (_dspMode == "eva")
            {
                _hp[ch] = BiQuadFilter.HighPassFilter(_sampleRate, MathF.Min(380f, _maxCutoff * 0.5f), 0.85f);
                _lp[ch] = BiQuadFilter.LowPassFilter(_sampleRate, MathF.Min(2900f, _maxCutoff), 0.85f);
                _peak[ch] = BiQuadFilter.PeakingEQ(_sampleRate, MathF.Min(1550f, _maxCutoff), 1.3f, 4.0f);
            }
            else if (_dspMode == "covas")
            {
                _hp[ch] = BiQuadFilter.HighPassFilter(_sampleRate, MathF.Min(120f, _maxCutoff * 0.5f), 0.7f);
                _lp[ch] = BiQuadFilter.LowPassFilter(_sampleRate, MathF.Min(7800f, _maxCutoff), 0.7f);
                _peak[ch] = BiQuadFilter.PeakingEQ(_sampleRate, MathF.Min(2200f, _maxCutoff), 1.1f, 3.2f);
            }
        }

        public float[] GetSpectrumSnapshot()
        {
            var snap = new float[BandCount];
            CopySpectrumSnapshot(snap);
            return snap;
        }

        public int CopySpectrumSnapshot(Span<float> destination)
        {
            int count = Math.Min(BandCount, destination.Length);
            if (count <= 0)
                return 0;

            for (int attempt = 0; attempt < 16; attempt++)
            {
                int seq1 = Volatile.Read(ref _fftSeq);
                if ((seq1 & 1) != 0)
                {
                    Thread.SpinWait(1);
                    continue;
                }
                _publishedBands.AsSpan(0, count).CopyTo(destination);
                Thread.MemoryBarrier();
                if (Volatile.Read(ref _fftSeq) == seq1)
                    return count;
            }

            destination[..count].Clear();
            return count;
        }

        public int Read(Span<float> buffer)
        {
            int read = _source.Read(buffer);
            if (read <= 0)
                return read;

            int channels = _channels;
            var dspKind = _dspKind;
            bool applyDsp = dspKind != VoiceDspKind.Natural;
            bool isCovas = dspKind == VoiceDspKind.Covas;
            bool isEva = dspKind == VoiceDspKind.Eva;
            float gain = _gain;
            float[] hann = HannWindow512;
            var hp = _hp;
            var lp = _lp;
            var peak = _peak;
            var delayBuf = _delayBuf;
            int delayLen = delayBuf.Length;
            double rogerPhaseScale = 2.0 * Math.PI / (_sampleRate * channels);
            double invRogerTotal = _rogerTotalSamples > 0 ? 1.0 / _rogerTotalSamples : 0.0;
            int ch = 0;

            for (int i = 0; i < read; i++)
            {
                float s = buffer[i];
                s = float.IsFinite(s) ? Math.Clamp(s, -16f, 16f) : 0f;

                if (applyDsp)
                {
                    if (MathF.Abs(s) < 1e-20f)
                        s = 0f;
                    s = hp[ch].Transform(s);
                    s = lp[ch].Transform(s);
                    s = peak[ch].Transform(s);
                    if (!float.IsFinite(s))
                    {
                        s = 0f;
                        InitFiltersForChannel(ch);
                        if (delayLen > 0)
                            Array.Clear(delayBuf, 0, delayLen);
                    }
                    else if (MathF.Abs(s) < 1e-20f)
                    {
                        s = 0f;
                    }
                    if (isCovas)
                    {
                        float delayed = delayBuf[_delayPos];
                        delayBuf[_delayPos] = s;
                        if (++_delayPos >= delayLen)
                            _delayPos = 0;
                        s = MathF.Tanh((s + delayed * 0.14f) * 1.15f) * 0.92f;
                    }
                    else if (isEva)
                    {
                        s = MathF.Tanh(s * 1.45f) * 0.85f;
                    }
                }

                if (_rogerSamplesRemaining > 0)
                {
                    double prog = 1.0 - (_rogerSamplesRemaining * invRogerTotal);
                    double freq = prog < 0.5 ? 1320.0 : 1760.0;
                    _rogerPhase += rogerPhaseScale * freq;
                    double env = Math.Sin(prog * Math.PI);
                    s += (float)(Math.Sin(_rogerPhase) * 0.14 * env);
                    _rogerSamplesRemaining--;
                }

                if (!float.IsFinite(s))
                    s = 0f;
                float preFader = s;
                buffer[i] = s * gain;

                if (ch == 0)
                {
                    _fftBuf[_fftPos].X = preFader * hann[_fftPos];
                    _fftBuf[_fftPos].Y = 0;
                    _fftPos++;
                    if (_fftPos >= FftSize)
                    {
                        _fftPos = 0;
                        ComputeBandsIntoScratchAndPublish();
                    }
                }

                if (++ch == channels)
                    ch = 0;
            }
            return read;
        }

        private void ComputeBandsIntoScratchAndPublish()
        {
            FastFourierTransform.FFT(true, FftM, _fftBuf);
            for (int b = 0; b < BandCount; b++)
            {
                int bStart = _bandStart[b];
                int bEnd = _bandEnd[b];
                double sumSq = 0.0;
                for (int k = bStart; k < bEnd; k++)
                {
                    float re = _fftBuf[k].X;
                    float im = _fftBuf[k].Y;
                    sumSq += re * re + im * im;
                }
                int count = bEnd - bStart;
                double rms = count > 0 ? Math.Sqrt(sumSq / count) : 0.0;
                double db = 20.0 * Math.Log10(rms + 1e-6) + _bandTiltDb[b];
                _scratchBands[b] = double.IsFinite(db) ? (float)Math.Clamp((db + 52.0) / 40.0, 0.0, 1.0) : 0f;
            }

            for (int b = 0; b < BandCount; b++)
            {
                float norm = _scratchBands[b];
                _smoothedBands[b] = norm > _smoothedBands[b]
                    ? _smoothedBands[b] * 0.25f + norm * 0.75f
                    : _smoothedBands[b] * 0.74f + norm * 0.26f;
            }

            int seq = _fftSeq;
            Volatile.Write(ref _fftSeq, seq + 1);
            Thread.MemoryBarrier();
            _smoothedBands.AsSpan().CopyTo(_publishedBands);
            Volatile.Write(ref _fftSeq, seq + 2);
        }
    }
}
