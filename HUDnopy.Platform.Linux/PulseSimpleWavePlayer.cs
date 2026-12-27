// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Platform.Linux/PulseSimpleWavePlayer.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Zero-dependency Linux PulseAudio/PipeWire playback backend using
//              [LibraryImport("libpulse-simple.so.0")] implementing NAudio's IWavePlayer.
// -----------------------------------------------------------------------------

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using HUDnopy.Services;
using NAudio.Wave;

namespace HUDnopy.Platform.Linux;

/// <summary>
/// PulseAudio <c>pa_sample_spec</c> ABI struct (12 bytes on 64-bit Linux).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PaSampleSpec
{
    public int Format;
    public uint Rate;
    public byte Channels;
}

/// <summary>
/// PulseAudio <c>pa_buffer_attr</c> ABI struct (20 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PaBufferAttr
{
    public uint MaxLength;
    public uint TLength;
    public uint PreBuf;
    public uint MinReq;
    public uint FragSize;
}

internal static unsafe partial class PulseSimpleNative
{
    public const string LibraryName = "libpulse-simple.so.0";
    public const string CoreLibraryName = "libpulse.so.0";
    public const int PaStreamPlayback = 1;
    public const int PaSampleFloat32Le = 5;
    public const int PaSampleFloat32Be = 6;
    public static int PaSampleFloat32Ne => BitConverter.IsLittleEndian ? PaSampleFloat32Le : PaSampleFloat32Be;

    [LibraryImport(LibraryName, EntryPoint = "pa_simple_new", StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint New(
        string? server,
        string name,
        int dir,
        string? dev,
        string streamName,
        in PaSampleSpec ss,
        nint map,
        in PaBufferAttr attr,
        out int error);

    [LibraryImport(LibraryName, EntryPoint = "pa_simple_write")]
    public static partial int Write(nint s, float* data, nuint bytes, out int error);

    [LibraryImport(LibraryName, EntryPoint = "pa_simple_drain")]
    public static partial int Drain(nint s, out int error);

    [LibraryImport(LibraryName, EntryPoint = "pa_simple_flush")]
    public static partial int Flush(nint s, out int error);

    [LibraryImport(LibraryName, EntryPoint = "pa_simple_free")]
    public static partial void Free(nint s);

    // Return nint (not string) so the runtime never frees PulseAudio's static error string.
    [LibraryImport(CoreLibraryName, EntryPoint = "pa_strerror")]
    private static partial nint StrErrorPtr(int error);

    public static string StrError(int error)
    {
        try
        {
            nint ptr = StrErrorPtr(error);
            if (ptr != 0)
            {
                string? msg = Marshal.PtrToStringUTF8(ptr);
                if (!string.IsNullOrWhiteSpace(msg))
                    return msg;
            }
        }
        catch
        {
            // Ignore missing libpulse.so.0 when formatting error code.
        }
        return $"PulseAudio error {error}";
    }
}

/// <summary>
/// Minimal seam around a PulseAudio simple playback stream so <see cref="PulseSimpleWavePlayer"/>
/// can be deterministically unit-tested without native Linux audio daemons.
/// </summary>
internal interface IPulseSimpleSink : IDisposable
{
    void Write(ReadOnlySpan<float> samples);
    void Drain();
    void Flush();
}

internal sealed unsafe class NativePulseSimpleSink : IPulseSimpleSink
{
    private nint _handle;

    private NativePulseSimpleSink(nint handle)
    {
        _handle = handle;
    }

    internal static uint ComputeTargetBufferBytes(int sampleRate, int channels, int latencyMs)
    {
        int clampedRate = Math.Clamp(sampleRate, 8000, 192000);
        int clampedChannels = Math.Clamp(channels, 1, 8);
        int clampedLatency = Math.Clamp(latencyMs, 20, 500);
        int frameBytes = clampedChannels * sizeof(float);
        int frames = Math.Max(1, (int)((long)clampedRate * clampedLatency / 1000L));
        return checked((uint)(frames * frameBytes));
    }

    public static NativePulseSimpleSink Open(
        WaveFormat format,
        int latencyMs,
        string? deviceId,
        bool allowDefaultFallback)
    {
        ArgumentNullException.ThrowIfNull(format);
        if (format.SampleRate < 8000 || format.SampleRate > 192000)
            throw new ArgumentOutOfRangeException(nameof(format), $"Unsupported sample rate: {format.SampleRate}");
        if (format.Channels < 1 || format.Channels > 8)
            throw new ArgumentOutOfRangeException(nameof(format), $"Unsupported channel count: {format.Channels}");

        var spec = new PaSampleSpec
        {
            Format = PulseSimpleNative.PaSampleFloat32Ne,
            Rate = (uint)format.SampleRate,
            Channels = (byte)format.Channels
        };
        var attr = new PaBufferAttr
        {
            MaxLength = uint.MaxValue,
            TLength = ComputeTargetBufferBytes(format.SampleRate, format.Channels, latencyMs),
            PreBuf = uint.MaxValue,
            MinReq = uint.MaxValue,
            FragSize = uint.MaxValue
        };

        string? trimmedDevice = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();
        int error;
        nint handle = PulseSimpleNative.New(
            server: null,
            name: "HUDnopy",
            dir: PulseSimpleNative.PaStreamPlayback,
            dev: trimmedDevice,
            streamName: "HUDnopy Audio",
            in spec,
            map: 0,
            in attr,
            out error);

        if (handle == 0 && trimmedDevice is not null)
        {
            string deviceError = PulseSimpleNative.StrError(error);
            if (!allowDefaultFallback)
            {
                throw new InvalidOperationException(
                    $"Requested Linux audio output device '{trimmedDevice}' is unavailable: {deviceError}");
            }

            AppDiagnosticsLogger.Warn(
                "Audio",
                $"Linux output device '{trimmedDevice}' unavailable ({deviceError}); falling back to system default sink.");

            handle = PulseSimpleNative.New(
                server: null,
                name: "HUDnopy",
                dir: PulseSimpleNative.PaStreamPlayback,
                dev: null,
                streamName: "HUDnopy Audio",
                in spec,
                map: 0,
                in attr,
                out error);
        }

        if (handle == 0)
        {
            throw new InvalidOperationException(
                $"Could not open PulseAudio/PipeWire playback stream: {PulseSimpleNative.StrError(error)}");
        }

        return new NativePulseSimpleSink(handle);
    }

    public void Write(ReadOnlySpan<float> samples)
    {
        nint handle = Volatile.Read(ref _handle);
        if (handle == 0 || samples.IsEmpty)
            return;

        fixed (float* ptr = samples)
        {
            nuint bytes = checked((nuint)samples.Length * sizeof(float));
            if (PulseSimpleNative.Write(handle, ptr, bytes, out int error) < 0)
                throw new IOException($"PulseAudio write failed: {PulseSimpleNative.StrError(error)}");
        }
    }

    public void Drain()
    {
        nint handle = Volatile.Read(ref _handle);
        if (handle == 0)
            return;

        _ = PulseSimpleNative.Drain(handle, out _);
    }

    public void Flush()
    {
        nint handle = Volatile.Read(ref _handle);
        if (handle == 0)
            return;

        _ = PulseSimpleNative.Flush(handle, out _);
    }

    public void Dispose()
    {
        nint handle = Interlocked.Exchange(ref _handle, 0);
        if (handle != 0)
            PulseSimpleNative.Free(handle);
    }
}

/// <summary>
/// <see cref="IWavePlayer"/> backed by Linux PulseAudio / PipeWire (<c>libpulse-simple.so.0</c>).
/// Reuses all managed NAudio DSP chains (<see cref="ISampleProvider"/>) with zero extra NuGet packages.
/// </summary>
public sealed class PulseSimpleWavePlayer : IWavePlayer
{
    private const int DefaultJoinTimeoutMs = 2000;

    private readonly int _latencyMs;
    private readonly string? _deviceId;
    private readonly bool _allowDefaultFallback;
    private readonly int _joinTimeoutMs;
    private readonly Func<WaveFormat, int, string?, bool, IPulseSimpleSink> _sinkFactory;
    private readonly Lock _sync = new();
    private readonly ManualResetEventSlim _resumeGate = new(initialState: true);

    private ISampleProvider? _source;
    private WaveFormat _outputWaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);
    private IPulseSimpleSink? _sink;
    private Thread? _playbackThread;
    private int _playbackThreadId;
    private PlaybackState _playbackState = PlaybackState.Stopped;
    private float _volume = 1.0f;
    private bool _stopRequested;
    private bool _deferredDispose;
    private int _disposed;

    public event EventHandler<StoppedEventArgs>? PlaybackStopped;

    public PlaybackState PlaybackState
    {
        get
        {
            lock (_sync)
                return _playbackState;
        }
    }

    public float Volume
    {
        get => Volatile.Read(ref _volume);
        set => Volatile.Write(ref _volume, float.IsFinite(value) ? Math.Clamp(value, 0f, 1.5f) : 1.0f);
    }

    public WaveFormat OutputWaveFormat
    {
        get
        {
            lock (_sync)
                return _outputWaveFormat;
        }
    }

    public PulseSimpleWavePlayer(int latencyMs = 80, string? deviceId = null, bool allowDefaultFallback = true)
        : this(latencyMs, deviceId, allowDefaultFallback, NativePulseSimpleSink.Open, DefaultJoinTimeoutMs)
    {
    }

    internal PulseSimpleWavePlayer(
        int latencyMs,
        string? deviceId,
        bool allowDefaultFallback,
        Func<WaveFormat, int, string?, bool, IPulseSimpleSink> sinkFactory,
        int joinTimeoutMs = DefaultJoinTimeoutMs)
    {
        _latencyMs = Math.Clamp(latencyMs, 20, 500);
        _deviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();
        _allowDefaultFallback = allowDefaultFallback;
        _joinTimeoutMs = Math.Clamp(joinTimeoutMs, 20, 10_000);
        _sinkFactory = sinkFactory ?? throw new ArgumentNullException(nameof(sinkFactory));
    }

    public void Init(IWaveProvider waveProvider)
    {
        ArgumentNullException.ThrowIfNull(waveProvider);
        Init(waveProvider is ISampleProvider sp ? sp : waveProvider.ToSampleProvider());
    }

    /// <summary>
    /// Initializes playback directly from an <see cref="ISampleProvider"/>, avoiding the
    /// redundant float-to-byte-to-float round-trip of NAudio's extension helper.
    /// </summary>
    public void Init(ISampleProvider sampleProvider)
    {
        ArgumentNullException.ThrowIfNull(sampleProvider);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        WaveFormat format = WaveFormat.CreateIeeeFloatWaveFormat(
            sampleProvider.WaveFormat.SampleRate,
            sampleProvider.WaveFormat.Channels);

        IPulseSimpleSink? oldSink;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_playbackState != PlaybackState.Stopped || _playbackThread is not null)
                throw new InvalidOperationException("Cannot initialize PulseSimpleWavePlayer while playback is active.");
            oldSink = _sink;
            _sink = null;
            _source = null;
        }
        oldSink?.Dispose();

        IPulseSimpleSink newSink = _sinkFactory(format, _latencyMs, _deviceId, _allowDefaultFallback);
        bool disposedDuringInit = false;
        bool activeDuringInit = false;
        IPulseSimpleSink? replacedSink = null;
        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                disposedDuringInit = true;
            }
            else if (_playbackState != PlaybackState.Stopped || _playbackThread is not null)
            {
                activeDuringInit = true;
            }
            else
            {
                replacedSink = _sink;
                _source = sampleProvider;
                _outputWaveFormat = format;
                _sink = newSink;
                _stopRequested = false;
                _playbackState = PlaybackState.Stopped;
            }
        }

        replacedSink?.Dispose();
        if (disposedDuringInit)
        {
            newSink.Dispose();
            throw new ObjectDisposedException(nameof(PulseSimpleWavePlayer));
        }
        if (activeDuringInit)
        {
            newSink.Dispose();
            throw new InvalidOperationException("Cannot initialize PulseSimpleWavePlayer while playback is active.");
        }
    }

    public void Play()
    {
        Thread? previousThread = null;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_stopRequested && _playbackState == PlaybackState.Playing)
                return;

            if (!_stopRequested && _playbackState == PlaybackState.Paused)
            {
                _playbackState = PlaybackState.Playing;
                try { _resumeGate.Set(); } catch (ObjectDisposedException) { }
                return;
            }

            if (_source is null || _sink is null)
                throw new InvalidOperationException("PulseSimpleWavePlayer.Init must be called before Play.");

            if (_playbackThread is { IsAlive: true } t && Environment.CurrentManagedThreadId != _playbackThreadId)
                previousThread = t;
        }

        if (previousThread is not null)
        {
            try { previousThread.Join(_joinTimeoutMs); }
            catch (ThreadStateException) { }
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_stopRequested && _playbackState == PlaybackState.Playing)
                return;
            if (_source is null || _sink is null)
                throw new InvalidOperationException("PulseSimpleWavePlayer.Init must be called before Play.");
            if (_playbackThread is { IsAlive: true } alive && !ReferenceEquals(alive, Thread.CurrentThread))
                throw new InvalidOperationException("Previous PulseAudio playback thread did not stop in time.");

            _stopRequested = false;
            _playbackState = PlaybackState.Playing;
            try { _resumeGate.Set(); } catch (ObjectDisposedException) { return; }

            var thread = new Thread(PlaybackLoop)
            {
                IsBackground = true,
                Name = "HUDnopy.PulseAudio"
            };
            _playbackThread = thread;
            _playbackThreadId = thread.ManagedThreadId;
            try
            {
                thread.Start();
            }
            catch
            {
                _playbackThread = null;
                _playbackThreadId = 0;
                _playbackState = PlaybackState.Stopped;
                throw;
            }
        }
    }

    public void Pause()
    {
        lock (_sync)
        {
            if (_playbackState != PlaybackState.Playing || _stopRequested || Volatile.Read(ref _disposed) != 0)
                return;
            _playbackState = PlaybackState.Paused;
            try { _resumeGate.Reset(); } catch (ObjectDisposedException) { }
        }
    }

    public void Stop()
    {
        Thread? threadToJoin = null;
        lock (_sync)
        {
            _stopRequested = true;
            try { _resumeGate.Set(); } catch (ObjectDisposedException) { }
            if (_playbackThread is { IsAlive: true } t && Environment.CurrentManagedThreadId != _playbackThreadId)
                threadToJoin = t;
        }

        if (threadToJoin is not null)
        {
            try { threadToJoin.Join(_joinTimeoutMs); }
            catch (ThreadStateException) { }
        }
    }

    private void PlaybackLoop()
    {
        Thread currentThread = Thread.CurrentThread;
        ISampleProvider? source;
        IPulseSimpleSink? sink;
        WaveFormat format;
        lock (_sync)
        {
            source = _source;
            sink = _sink;
            format = _outputWaveFormat;
        }

        if (source is null || sink is null)
        {
            IPulseSimpleSink? orphanSink = null;
            bool shouldDisposeDeferred = false;
            lock (_sync)
            {
                if (ReferenceEquals(_playbackThread, currentThread))
                {
                    _playbackState = PlaybackState.Stopped;
                    _playbackThreadId = 0;
                    _playbackThread = null;
                    if (_deferredDispose)
                    {
                        shouldDisposeDeferred = true;
                        orphanSink = _sink;
                        _sink = null;
                    }
                }
            }
            if (shouldDisposeDeferred)
            {
                try { orphanSink?.Dispose(); } catch { }
                try { _resumeGate.Dispose(); } catch { }
            }
            return;
        }

        int channels = Math.Max(1, format.Channels);
        int chunkFrames = Math.Max(256, format.SampleRate / 50); // ~20 ms per write
        var buffer = new float[chunkFrames * channels];
        Exception? playbackException = null;
        bool naturalEof = false;

        try
        {
            while (true)
            {
                bool stopped;
                lock (_sync)
                    stopped = _stopRequested || Volatile.Read(ref _disposed) != 0;
                if (stopped)
                    break;

                try
                {
                    _resumeGate.Wait();
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                lock (_sync)
                    stopped = _stopRequested || Volatile.Read(ref _disposed) != 0;
                if (stopped)
                    break;

                int read = source.Read(buffer.AsSpan());
                if (read <= 0)
                {
                    naturalEof = true;
                    break;
                }

                float vol = Volatile.Read(ref _volume);
                if (MathF.Abs(vol - 1.0f) > 0.0001f)
                {
                    for (int i = 0; i < read; i++)
                    {
                        float s = buffer[i];
                        buffer[i] = float.IsFinite(s) ? s * vol : 0f;
                    }
                }

                sink.Write(buffer.AsSpan(0, read));
            }

            bool shouldDrain;
            lock (_sync)
                shouldDrain = naturalEof && !_stopRequested && Volatile.Read(ref _disposed) == 0;

            if (shouldDrain)
                sink.Drain();
            else
                sink.Flush();
        }
        catch (Exception ex)
        {
            playbackException = ex;
            try { sink.Flush(); } catch { }
        }
        finally
        {
            EventHandler<StoppedEventArgs>? handlers;
            lock (_sync)
            {
                if (ReferenceEquals(_playbackThread, currentThread))
                    _playbackState = PlaybackState.Stopped;
                handlers = PlaybackStopped;
            }

            // Always invoke PlaybackStopped outside internal locks (AGENTS.md Rule #9).
            // _playbackThread / _playbackThreadId remain set during callbacks so self-Dispose() skips Join().
            if (handlers is not null)
            {
                var args = new StoppedEventArgs(playbackException);
                foreach (var handler in Delegate.EnumerateInvocationList(handlers))
                {
                    try
                    {
                        handler(this, args);
                    }
                    catch
                    {
                        // Never allow subscriber exceptions to crash the audio thread.
                    }
                }
            }

            bool deferredDispose = false;
            IPulseSimpleSink? sinkToDispose = null;
            lock (_sync)
            {
                if (ReferenceEquals(_playbackThread, currentThread))
                {
                    _playbackThreadId = 0;
                    _playbackThread = null;
                    if (_deferredDispose)
                    {
                        deferredDispose = true;
                        sinkToDispose = _sink;
                        _sink = null;
                    }
                }
            }

            if (deferredDispose)
            {
                try { sinkToDispose?.Dispose(); } catch { }
                try { _resumeGate.Dispose(); } catch { }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Thread? threadToJoin = null;
        bool isSelfThread;
        IPulseSimpleSink? sinkToDispose = null;

        lock (_sync)
        {
            _stopRequested = true;
            try { _resumeGate.Set(); } catch (ObjectDisposedException) { }
            isSelfThread = _playbackThreadId != 0 && Environment.CurrentManagedThreadId == _playbackThreadId;
            if (isSelfThread)
            {
                _deferredDispose = true;
            }
            else if (_playbackThread is { } t)
            {
                threadToJoin = t;
            }
            else
            {
                sinkToDispose = _sink;
                _sink = null;
            }
        }

        if (isSelfThread)
            return;

        if (threadToJoin is not null)
        {
            try { threadToJoin.Join(_joinTimeoutMs); }
            catch (ThreadStateException) { }

            lock (_sync)
            {
                // If the playback thread has not finished finally yet, NEVER free pa_simple* underneath it.
                // Delegate both sink and _resumeGate disposal to PlaybackLoop's finally block.
                if (_playbackThread is not null)
                {
                    _deferredDispose = true;
                    return;
                }

                sinkToDispose = _sink;
                _sink = null;
            }
        }

        try { sinkToDispose?.Dispose(); } catch { }
        try { _resumeGate.Dispose(); } catch { }
    }
}
