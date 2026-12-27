// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Suites/V120LinuxAudioTests.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Regression suite #84 covering Block D3 cross-platform audio
//              abstraction, Linux PulseAudio/PipeWire player backend, pactl
//              parser, pipe-only ffmpeg radio stream, and Core consumer gating.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Abstractions;
using HUDnopy.Platform.Linux;
using HUDnopy.Services;
using NAudio.Wave;

namespace HUDnopy.Tests;

internal static partial class Program
{
    private sealed class StubAudioOutputBackend : IAudioOutputBackend
    {
        public bool IsSupported { get; init; }
        public bool IsStreamDecoderSupported { get; init; }
        public IReadOnlyList<AudioDeviceOption> Devices { get; init; } = [new("", "System Default")];
        public int GetOutputDevicesCalls { get; private set; }
        public int CreatePlayerCalls { get; private set; }
        public int CreateRadioReaderCalls { get; private set; }

        public IReadOnlyList<AudioDeviceOption> GetOutputDevices(string defaultLabel = "System Default")
        {
            GetOutputDevicesCalls++;
            return Devices;
        }

        public IWavePlayer CreateAndInitOutputPlayer(
            ISampleProvider source,
            int latencyMs = 80,
            string? deviceId = null,
            bool allowDefaultFallback = true)
        {
            CreatePlayerCalls++;
            throw new InvalidOperationException("Stub player not expected to open hardware.");
        }

        public WaveStream CreateRadioStreamReader(
            string resolvedStreamUrl,
            Stream? validatedHttpStream = null,
            IDisposable? ownedHttpResource = null)
        {
            CreateRadioReaderCalls++;
            try { validatedHttpStream?.Dispose(); } catch { }
            try { ownedHttpResource?.Dispose(); } catch { }
            throw new InvalidOperationException("Stub radio reader not expected to spawn decoder.");
        }
    }

    private sealed class RecordingPulseSink : IPulseSimpleSink
    {
        private readonly List<float> _written = new();
        private readonly Lock _sync = new();
        public int DrainCalls;
        public int FlushCalls;
        public int DisposeCalls;
        public int WriteDelayMs { get; init; }
        public ManualResetEventSlim? FirstWriteEntered { get; init; }
        public ManualResetEventSlim? WriteGate { get; init; }

        public float[] GetWrittenSamples()
        {
            lock (_sync)
                return _written.ToArray();
        }

        public void Write(ReadOnlySpan<float> samples)
        {
            FirstWriteEntered?.Set();
            WriteGate?.Wait(TimeSpan.FromSeconds(5));
            if (WriteDelayMs > 0)
                Thread.Sleep(WriteDelayMs);
            lock (_sync)
            {
                for (int i = 0; i < samples.Length; i++)
                    _written.Add(samples[i]);
            }
        }

        public void Drain() => Interlocked.Increment(ref DrainCalls);
        public void Flush() => Interlocked.Increment(ref FlushCalls);
        public void Dispose() => Interlocked.Increment(ref DisposeCalls);
    }

    private sealed class FiniteSampleProvider(float[] samples, int sampleRate = 44100, int channels = 2) : ISampleProvider
    {
        private int _offset;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);

        public int Read(Span<float> buffer)
        {
            int remaining = samples.Length - _offset;
            if (remaining <= 0)
                return 0;
            int toCopy = Math.Min(remaining, buffer.Length);
            samples.AsSpan(_offset, toCopy).CopyTo(buffer);
            _offset += toCopy;
            return toCopy;
        }
    }

    private sealed class RepeatingSampleProvider(int sampleRate = 44100, int channels = 2) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);

        public int Read(Span<float> buffer)
        {
            buffer.Fill(0.25f);
            return buffer.Length;
        }
    }

    private sealed class DelegateSampleProvider(int sampleRate, int channels, Func<Span<float>, int> read) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        public int Read(Span<float> buffer) => read(buffer);
    }

    private sealed class TrackingDisposable(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    private sealed class ChunkedByteStream(byte[] data, int[] chunkSizes) : Stream
    {
        private int _offset;
        private int _chunkIndex;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _offset; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int remaining = data.Length - _offset;
            if (remaining <= 0)
                return 0;
            int planned = chunkSizes[_chunkIndex % chunkSizes.Length];
            _chunkIndex++;
            int toCopy = Math.Min(remaining, Math.Min(count, planned));
            Buffer.BlockCopy(data, _offset, buffer, offset, toCopy);
            _offset += toCopy;
            return toCopy;
        }
    }

    private static async Task TestV120BlockD3LinuxAudioAsync()
    {
        var origSecret = PlatformServices.SecretProtector;
        var origCert = PlatformServices.CertificateTrustStore;
        var origInjector = PlatformServices.InputInjector;
        var origPaths = PlatformServices.ElitePathResolver;
        var origAudio = PlatformServices.AudioOutput;

        try
        {
            // 1. PlatformServices.AudioOutput null-guard and AudioPlaybackHelper delegation
            bool threwNull = false;
            try { PlatformServices.AudioOutput = null!; }
            catch (ArgumentNullException) { threwNull = true; }
            Assert(threwNull, "PlatformServices.AudioOutput setter must reject null.");

            var stubBackend = new StubAudioOutputBackend
            {
                IsSupported = true,
                IsStreamDecoderSupported = false,
                Devices = [new("", "Default"), new("alsa_output.test", "Test Sink")]
            };
            PlatformServices.AudioOutput = stubBackend;
            Assert(AudioPlaybackHelper.IsLocalOutputSupported, "IsLocalOutputSupported must delegate to AudioOutput.");
            Assert(!AudioPlaybackHelper.IsRadioStreamDecoderSupported, "IsRadioStreamDecoderSupported must delegate to AudioOutput.");
            var devices = AudioPlaybackHelper.GetOutputDevices("Default");
            Assert(stubBackend.GetOutputDevicesCalls == 1 && devices.Count == 2 && devices[1].Id == "alsa_output.test",
                "AudioPlaybackHelper.GetOutputDevices must delegate to PlatformServices.AudioOutput.");

            // 2. Native PulseAudio ABI struct sizes, endianness, and buffer calculation
            Assert(Marshal.SizeOf<PaSampleSpec>() == 12, $"PaSampleSpec must be 12 bytes, got {Marshal.SizeOf<PaSampleSpec>()}.");
            Assert(Marshal.SizeOf<PaBufferAttr>() == 20, $"PaBufferAttr must be 20 bytes, got {Marshal.SizeOf<PaBufferAttr>()}.");
            Assert(PulseSimpleNative.PaSampleFloat32Ne == (BitConverter.IsLittleEndian ? 5 : 6),
                "PaSampleFloat32Ne must match host endianness.");
            uint bufBytes80 = NativePulseSimpleSink.ComputeTargetBufferBytes(44100, 2, 80);
            Assert(bufBytes80 > 0 && bufBytes80 % (2 * sizeof(float)) == 0,
                $"ComputeTargetBufferBytes must be positive and frame-aligned, got {bufBytes80}.");
            uint bufBytesMin = NativePulseSimpleSink.ComputeTargetBufferBytes(48000, 1, 1);
            uint bufBytes20 = NativePulseSimpleSink.ComputeTargetBufferBytes(48000, 1, 20);
            Assert(bufBytesMin == bufBytes20, "ComputeTargetBufferBytes must clamp latency below 20 ms.");
            uint bufBytesMax = NativePulseSimpleSink.ComputeTargetBufferBytes(48000, 2, 5000);
            uint bufBytes500 = NativePulseSimpleSink.ComputeTargetBufferBytes(48000, 2, 500);
            Assert(bufBytesMax == bufBytes500, "ComputeTargetBufferBytes must clamp latency above 500 ms.");

            // 3. PulseSimpleWavePlayer: natural EOF -> Drain(), NOT Flush(), volume applied, self-Dispose safe
            {
                var sink = new RecordingPulseSink();
                var source = new FiniteSampleProvider(Enumerable.Repeat(1.0f, 1024).ToArray(), 44100, 2);
                var stoppedTcs = new TaskCompletionSource<StoppedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
                int disposeCallsDuringCallback = -1;
                var player = new PulseSimpleWavePlayer(80, null, true, (_, _, _, _) => sink) { Volume = 0.5f };
                player.PlaybackStopped += (_, e) =>
                {
                    try
                    {
                        disposeCallsDuringCallback = Volatile.Read(ref sink.DisposeCalls);
                        player.Dispose();
                    }
                    finally
                    {
                        stoppedTcs.TrySetResult(e);
                    }
                };
                // Direct Init(ISampleProvider) overload
                player.Init(source);
                player.Play();
                var args = await stoppedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert(args.Exception is null, $"Unexpected playback exception: {args.Exception?.Message}");
                Assert(disposeCallsDuringCallback == 0, "Sink must not be disposed before PlaybackStopped completes.");

                SpinWait.SpinUntil(() => Volatile.Read(ref sink.DisposeCalls) == 1, 1000);
                Assert(sink.DrainCalls == 1 && sink.FlushCalls == 0,
                    $"Natural EOF must call Drain once and Flush zero times (drain={sink.DrainCalls}, flush={sink.FlushCalls}).");
                Assert(sink.DisposeCalls == 1, $"Expected single deferred sink Dispose, got {sink.DisposeCalls}.");
                float[] written = sink.GetWrittenSamples();
                Assert(written.Length == 1024 && written.All(static s => MathF.Abs(s - 0.5f) < 0.0001f),
                    $"Expected 1024 samples scaled to 0.5, got length={written.Length}.");
            }

            // 4. PulseSimpleWavePlayer: preemptive Stop() -> Flush(), NOT Drain(), Pause()/Play() resume, Pause() ignored after Stop()
            {
                using var firstWrite = new ManualResetEventSlim(false);
                var sink = new RecordingPulseSink { WriteDelayMs = 15, FirstWriteEntered = firstWrite };
                var player = new PulseSimpleWavePlayer(80, null, true, (_, _, _, _) => sink);
                player.Init(new RepeatingSampleProvider(44100, 2));
                player.Play();
                Assert(firstWrite.Wait(TimeSpan.FromSeconds(3)), "Playback loop did not start writing.");

                player.Pause();
                Assert(player.PlaybackState == PlaybackState.Paused, "Expected Paused state.");
                player.Play();
                Assert(player.PlaybackState == PlaybackState.Playing, "Expected Playing state after resume.");

                player.Stop();
                player.Pause(); // Must be a no-op when stopped
                Assert(player.PlaybackState == PlaybackState.Stopped, "Expected Stopped state after Stop.");
                Assert(sink.FlushCalls == 1 && sink.DrainCalls == 0,
                    $"Preemptive Stop must call Flush once and Drain zero times (flush={sink.FlushCalls}, drain={sink.DrainCalls}).");
                player.Dispose();
                player.Dispose(); // Idempotent double-dispose
                Assert(sink.DisposeCalls == 1, $"Expected idempotent single sink Dispose, got {sink.DisposeCalls}.");

                bool playAfterDisposeThrew = false;
                try { player.Play(); }
                catch (ObjectDisposedException) { playAfterDisposeThrew = true; }
                Assert(playAfterDisposeThrew, "Play() after Dispose() must throw ObjectDisposedException.");
            }

            // 5. PulseSimpleWavePlayer: Dispose() timeout MUST defer sink disposal (no native UAF while write is blocked)
            {
                using var firstWrite = new ManualResetEventSlim(false);
                using var writeGate = new ManualResetEventSlim(false);
                var sink = new RecordingPulseSink { FirstWriteEntered = firstWrite, WriteGate = writeGate };
                var player = new PulseSimpleWavePlayer(80, null, true, (_, _, _, _) => sink, joinTimeoutMs: 60);
                player.Init(new RepeatingSampleProvider(44100, 2));
                player.Play();
                Assert(firstWrite.Wait(TimeSpan.FromSeconds(3)), "Playback loop did not enter blocked write.");

                player.Dispose();
                Assert(Volatile.Read(ref sink.DisposeCalls) == 0,
                    "Dispose() must NOT free the sink while PlaybackLoop is still blocked inside Write().");

                writeGate.Set();
                SpinWait.SpinUntil(() => Volatile.Read(ref sink.DisposeCalls) == 1, 2000);
                Assert(Volatile.Read(ref sink.DisposeCalls) == 1,
                    $"Deferred sink Dispose must run exactly once after blocked Write exits, got {sink.DisposeCalls}.");
            }

            // 6. PulseSimpleWavePlayer: re-Play() from inside PlaybackStopped must not clobber new thread tracking
            {
                int stopCount = 0;
                int runIndex = 0;
                Exception? callbackEx = null;
                var secondDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var sink = new RecordingPulseSink();
                var player = new PulseSimpleWavePlayer(80, null, true, (_, _, _, _) => sink);
                int remaining = 128;
                var restartableSource = new DelegateSampleProvider(44100, 2, buf =>
                {
                    if (remaining <= 0)
                        return 0;
                    int take = Math.Min(remaining, buf.Length);
                    buf[..take].Fill(0.5f);
                    remaining -= take;
                    return take;
                });
                player.PlaybackStopped += (_, _) =>
                {
                    try
                    {
                        int n = Interlocked.Increment(ref stopCount);
                        if (n == 1)
                        {
                            runIndex = 2;
                            remaining = 128;
                            player.Play();
                        }
                        else
                        {
                            secondDone.TrySetResult(true);
                        }
                    }
                    catch (Exception ex)
                    {
                        callbackEx = ex;
                        secondDone.TrySetResult(false);
                    }
                };
                runIndex = 1;
                player.Init(restartableSource);
                player.Play();
                Assert(await secondDone.Task.WaitAsync(TimeSpan.FromSeconds(5)) && callbackEx is null,
                    $"Re-Play from PlaybackStopped failed (run={runIndex}, ex={callbackEx?.Message}).");
                SpinWait.SpinUntil(() => player.PlaybackState == PlaybackState.Stopped, 1000);
                player.Dispose();
                Assert(stopCount == 2 && sink.DisposeCalls == 1,
                    $"Expected 2 stops and 1 sink dispose on restart (stops={stopCount}, disposes={sink.DisposeCalls}).");
            }

            // 7. PulseSimpleWavePlayer: allowDefaultFallback contract
            {
                var openedDevices = new List<string?>();
                var strictPlayer = new PulseSimpleWavePlayer(80, "missing.sink", allowDefaultFallback: false, (_, _, dev, allowFallback) =>
                {
                    openedDevices.Add(dev);
                    if (!allowFallback && dev is not null)
                        throw new InvalidOperationException($"Requested Linux audio output device '{dev}' is unavailable.");
                    return new RecordingPulseSink();
                });
                bool strictFailed = false;
                try { strictPlayer.Init(new RepeatingSampleProvider()); }
                catch (InvalidOperationException) { strictFailed = true; }
                strictPlayer.Dispose();
                Assert(strictFailed && openedDevices.Count == 1 && openedDevices[0] == "missing.sink",
                    "allowDefaultFallback: false must throw without opening the default sink.");

                string? fallbackChosen = "unset";
                var lenientSink = new RecordingPulseSink();
                var lenientPlayer = new PulseSimpleWavePlayer(80, "missing.sink", allowDefaultFallback: true, (_, _, dev, allowFallback) =>
                {
                    fallbackChosen = allowFallback ? null : dev;
                    return lenientSink;
                });
                lenientPlayer.Init(new RepeatingSampleProvider());
                lenientPlayer.Dispose();
                Assert(fallbackChosen is null, "allowDefaultFallback: true must permit default sink fallback.");
            }

            // 8. LinuxPulseAudioOutputBackend: ParsePactlSinksOutput ignores nested Properties/Ports/Formats + cache invalidation
            {
                string verbose = """
                    Name: pre-sink-noise
                    Sink #42
                        State: RUNNING
                        Name: alsa_output.pci-0000_00_1f.3.analog-stereo
                        Description: Built-in Audio Analog Stereo
                        Properties:
                            Name: should.be.ignored
                            Description: Wrong Property Description
                        Ports:
                            analog-output-speaker: Speakers (type: Speaker)
                            Name: port-noise
                        Formats:
                            pcm
                            Description: format-noise
                    Sink #43
                        State: SUSPENDED
                        Name: alsa_output.usb-ButtKicker
                        Description: ButtKicker USB Transducer
                    Sink #44
                        State: SUSPENDED
                        Name: alsa_output.usb-ButtKicker
                        Description: Duplicate Should Be Ignored
                    """;
                var parsedVerbose = LinuxPulseAudioOutputBackend.ParsePactlSinksOutput(verbose, "System Default");
                Assert(parsedVerbose.Count == 3 &&
                       parsedVerbose[0].Id == "" &&
                       parsedVerbose[1].Id == "alsa_output.pci-0000_00_1f.3.analog-stereo" &&
                       parsedVerbose[1].Name == "Built-in Audio Analog Stereo" &&
                       parsedVerbose[2].Id == "alsa_output.usb-ButtKicker" &&
                       parsedVerbose[2].Name == "ButtKicker USB Transducer",
                    "Verbose pactl sink parsing must ignore pre-sink lines and nested subsections.");

                string compact = "42\talsa_output.short-1\tPipeWire\tfloat32le 2ch 48000Hz\tRUNNING\n43\talsa_output.short-2\tPipeWire\tfloat32le 2ch 48000Hz\tSUSPENDED";
                var parsedCompact = LinuxPulseAudioOutputBackend.ParsePactlSinksOutput(compact, "System Default");
                Assert(parsedCompact.Count == 3 && parsedCompact[1].Id == "alsa_output.short-1" && parsedCompact[2].Id == "alsa_output.short-2",
                    "Compact pactl short sinks fallback parsing failed.");

                var parsedEmpty = LinuxPulseAudioOutputBackend.ParsePactlSinksOutput("", "Default");
                Assert(parsedEmpty.Count == 1 && parsedEmpty[0].Id == "", "Empty pactl output must return default option only.");

                // Truncated/nameless verbose Sink # block must NOT fall through to compact parser
                string truncatedVerbose = "Sink #42\n\tState: RUNNING\n\tDriver: PipeWire\n";
                var parsedTruncated = LinuxPulseAudioOutputBackend.ParsePactlSinksOutput(truncatedVerbose, "System Default");
                Assert(parsedTruncated.Count == 1 && parsedTruncated[0].Id == "",
                    $"Truncated verbose Sink block must not emit fake sinks (got {parsedTruncated.Count}).");

                // Positive probe cache: preserved on ArgumentException & specific-device failure, invalidated + re-probed on default-sink failure
                int probeCalls = 0;
                bool throwArgEx = false;
                var cachedBackend = new LinuxPulseAudioOutputBackend(
                    cachedPulseProbeOverride: () =>
                    {
                        probeCalls++;
                        return probeCalls == 1;
                    },
                    simulateLinux: true,
                    playerFactoryOverride: (_, _, dev, allowFb) =>
                        new PulseSimpleWavePlayer(80, dev, allowFb, (_, _, _, _) =>
                            throwArgEx
                                ? throw new ArgumentException("Bad format.")
                                : throw new InvalidOperationException("Daemon died.")));
                Assert(cachedBackend.IsSupported && probeCalls == 1, "Initial cached probe should succeed once.");
                Assert(cachedBackend.IsSupported && probeCalls == 1, "Positive probe result must be cached.");

                // ArgumentException must NOT invalidate the probe cache
                throwArgEx = true;
                bool argFailed = false;
                try { _ = cachedBackend.CreateAndInitOutputPlayer(new RepeatingSampleProvider()); }
                catch (ArgumentException) { argFailed = true; }
                Assert(argFailed && cachedBackend.IsSupported && probeCalls == 1,
                    "ArgumentException must NOT invalidate the IsSupported probe cache.");
                throwArgEx = false;

                // Specific device failure with allowDefaultFallback: false must NOT invalidate the probe cache
                bool specificFailed = false;
                try { _ = cachedBackend.CreateAndInitOutputPlayer(new RepeatingSampleProvider(), deviceId: "missing.usb", allowDefaultFallback: false); }
                catch (InvalidOperationException) { specificFailed = true; }
                Assert(specificFailed && cachedBackend.IsSupported && probeCalls == 1,
                    "Specific-device failure with allowDefaultFallback=false must NOT invalidate the IsSupported probe cache.");

                // Default-sink failure invalidates cache -> next IsSupported does ONE real re-probe (probeCalls==2), then caches negative TTL
                bool initFailed = false;
                try { _ = cachedBackend.CreateAndInitOutputPlayer(new RepeatingSampleProvider()); }
                catch (InvalidOperationException) { initFailed = true; }
                Assert(initFailed && !cachedBackend.IsSupported && probeCalls == 2,
                    $"Default-sink Init failure must trigger a real re-probe (probeCalls={probeCalls}).");
                Assert(!cachedBackend.IsSupported && probeCalls == 2,
                    "Negative TTL must cache the failed re-probe result.");
            }

            // 9. FfmpegPipeWaveStream: pipe-only zero-SSRF arguments + CreateRadioStreamReader enforces validatedHttpStream
            {
                var args = FfmpegPipeWaveStream.BuildPipeFfmpegArguments();
                Assert(args.Contains("-protocol_whitelist", StringComparer.Ordinal) &&
                       args.Contains("pipe", StringComparer.Ordinal) &&
                       args.Contains("pipe:0", StringComparer.Ordinal) &&
                       args.Contains("f32le", StringComparer.Ordinal) &&
                       args.Contains("44100", StringComparer.Ordinal) &&
                       args[^1] == "pipe:1" &&
                       !args.Any(static a => a.Contains("http", StringComparison.OrdinalIgnoreCase) ||
                                             a.Contains("reconnect", StringComparison.OrdinalIgnoreCase)),
                    $"Expected strict pipe-only ffmpeg arguments, got: {string.Join(' ', args)}");

                var linuxBackend = new LinuxPulseAudioOutputBackend(() => true, () => true);
                bool rejectedNullStream = false;
                try { _ = linuxBackend.CreateRadioStreamReader("https://ice2.somafm.com/deepspaceone-128-mp3", validatedHttpStream: null); }
                catch (ArgumentNullException) { rejectedNullStream = true; }
                Assert(rejectedNullStream, "Linux CreateRadioStreamReader must require a pre-validated HTTP stream.");
            }

            // 10. FfmpegPipeWaveStream frame-aligned reads: fragmented chunks, offset != 0, non-aligned count, trailing partial, count edge cases, post-Abort
            {
                var expectedFloats = new float[64]; // 32 stereo frames = 256 bytes
                for (int i = 0; i < expectedFloats.Length; i++)
                    expectedFloats[i] = (i - 32) / 32.0f;
                byte[] expectedBytes = MemoryMarshal.AsBytes(expectedFloats.AsSpan()).ToArray();
                byte[] withTrailingPartial = new byte[expectedBytes.Length + 3];
                Buffer.BlockCopy(expectedBytes, 0, withTrailingPartial, 0, expectedBytes.Length);
                withTrailingPartial[^1] = 0xAA;

                using var fragmented = new ChunkedByteStream(withTrailingPartial, [3, 5, 11, 1, 7]);
                using var pipeStream = new FfmpegPipeWaveStream(fragmented);

                Assert(pipeStream.Read(new byte[16], 0, 0) == 0, "Read with count=0 must return 0.");
                bool smallCountRejected = false;
                try { _ = pipeStream.Read(new byte[16], 0, 4); }
                catch (ArgumentOutOfRangeException) { smallCountRejected = true; }
                Assert(smallCountRejected, "Read with 0 < count < FrameBytes must throw ArgumentOutOfRangeException.");

                bool nullBufRejected = false;
                try { _ = pipeStream.Read(null!, 0, 8); }
                catch (ArgumentNullException) { nullBufRejected = true; }
                Assert(nullBufRejected, "Read with null buffer must throw ArgumentNullException.");

                bool overflowBoundsRejected = false;
                try { _ = pipeStream.Read(new byte[16], int.MaxValue, 8); }
                catch (ArgumentException) { overflowBoundsRejected = true; }
                Assert(overflowBoundsRejected, "Read with overflowing offset+count must throw ArgumentException.");

                // Constructor failure with missing executable must dispose ownedHttpResource
                int ownedDisposed = 0;
                var ownedTracker = new TrackingDisposable(() => Interlocked.Increment(ref ownedDisposed));
                using var dummyInput = new MemoryStream();
                bool missingExeThrew = false;
                try { _ = new FfmpegPipeWaveStream(dummyInput, ownedTracker, ffmpegPath: Path.Combine(Path.GetTempPath(), $"missing_ffmpeg_{Guid.NewGuid():N}")); }
                catch { missingExeThrew = true; }
                Assert(missingExeThrew && ownedDisposed == 1,
                    $"FfmpegPipeWaveStream ctor failure must dispose ownedHttpResource (disposed={ownedDisposed}).");

                using var assembled = new MemoryStream();
                byte[] readBuf = new byte[40];
                const int offset = 5;
                while (true)
                {
                    int n = pipeStream.Read(readBuf, offset, 29); // non-aligned count with non-zero offset
                    if (n == 0)
                        break;
                    Assert(n % FfmpegPipeWaveStream.FrameBytes == 0,
                        $"FfmpegPipeWaveStream.Read returned unaligned count {n}.");
                    assembled.Write(readBuf, offset, n);
                }

                byte[] actualBytes = assembled.ToArray();
                Assert(actualBytes.SequenceEqual(expectedBytes),
                    $"Frame-aligned pipe payload mismatch (expected {expectedBytes.Length} bytes, got {actualBytes.Length}).");
                Assert(pipeStream.Position == expectedBytes.Length,
                    $"Expected stream Position={expectedBytes.Length}, got {pipeStream.Position}.");

                pipeStream.Abort();
                Assert(pipeStream.Read(readBuf, 0, 16) == 0, "Read after Abort() must return 0.");
            }

            // 11. Core consumer gating: AlertSoundService, AlertSpeechService, HapticTelemetryService, CockpitRadioService
            using (var scope = new TempTestDir("v120_d3_audio"))
            {
                bool nullPathRejected = false;
                try { using var _ = AlertSoundService.OpenCustomAlertReader("   ", isWindows: false); }
                catch (ArgumentException) { nullPathRejected = true; }
                Assert(nullPathRejected, "OpenCustomAlertReader must reject null/whitespace paths.");

                string wavPath = scope.Combine("alert.wav");
                await File.WriteAllBytesAsync(wavPath, HapticTelemetryService.SynthesizeEffectWav(HapticEffectKind.Mechanical, 0.5));
                using (var wavReader = AlertSoundService.OpenCustomAlertReader(wavPath, isWindows: false))
                    Assert(wavReader is WaveFileReader && wavReader.Length > 0, "Non-Windows .wav must open with WaveFileReader.");

                foreach (string badExt in new[] { "alert.mp3", "alert.wma" })
                {
                    bool notSupported = false;
                    try { using var _ = AlertSoundService.OpenCustomAlertReader(scope.Combine(badExt), isWindows: false); }
                    catch (NotSupportedException) { notSupported = true; }
                    Assert(notSupported, $"Non-Windows custom alert '{badExt}' must throw NotSupportedException.");
                }

                var cfg = CreateIsolatedConfig(scope.Path);
                var bindings = new BindingsService(cfg);
                using var inputSim = new InputSimulatorService(bindings, cfg);
                var hub = new GameEventHub();
                using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);
                using var alerts = new AlertService(cfg, watcher, hub);
                using var piper = new PiperTtsService();
                using var speech = new AlertSpeechService(alerts, cfg, piper);
                using var haptics = new HapticTelemetryService(cfg, watcher, hub);
                using var radio = new CockpitRadioService(cfg);

                var stubNoOut = new StubAudioOutputBackend { IsSupported = false, IsStreamDecoderSupported = false };
                PlatformServices.AudioOutput = stubNoOut;
                Assert(!speech.CanDeliverSpeech(), "CanDeliverSpeech must be false when no local output or external sink exists.");
                Assert(!haptics.TriggerTestPulse(), "HapticTelemetryService.TriggerTestPulse must return false when local output is unsupported.");
                speech.HasExternalAudioSink = () => true;
                Assert(speech.CanDeliverSpeech(), "CanDeliverSpeech must be true when HasExternalAudioSink returns true.");
                speech.HasExternalAudioSink = null;

                var noOutResult = await radio.PlayAsync("sidewinder");
                Assert(!noOutResult.Success && noOutResult.Message.Contains("Web MFD", StringComparison.OrdinalIgnoreCase),
                    $"Unexpected radio no-output message: '{noOutResult.Message}'");
                Assert(stubNoOut.CreateRadioReaderCalls == 0 && stubNoOut.CreatePlayerCalls == 0,
                    "Radio must not invoke decoder or player factory when local output is unsupported.");

                var stubNoDecoder = new StubAudioOutputBackend { IsSupported = true, IsStreamDecoderSupported = false };
                PlatformServices.AudioOutput = stubNoDecoder;
                Assert(speech.CanDeliverSpeech(), "CanDeliverSpeech must be true when AudioOutput.IsSupported is true.");
                var noDecoderResult = await radio.PlayAsync("sidewinder");
                Assert(!noDecoderResult.Success && noDecoderResult.Message.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase),
                    $"Unexpected radio no-decoder message: '{noDecoderResult.Message}'");
                Assert(stubNoDecoder.CreateRadioReaderCalls == 0 && stubNoDecoder.CreatePlayerCalls == 0,
                    "Radio must not invoke decoder or player factory when stream decoder is unsupported.");
            }

            // 12. LinuxPlatformBootstrap.Register() wires LinuxPulseAudioOutputBackend
            LinuxPlatformBootstrap.Register();
            Assert(PlatformServices.AudioOutput is LinuxPulseAudioOutputBackend,
                "LinuxPlatformBootstrap.Register() must install LinuxPulseAudioOutputBackend.");
        }
        finally
        {
            PlatformServices.SecretProtector = origSecret;
            PlatformServices.CertificateTrustStore = origCert;
            var prevLinuxInj = PlatformServices.InputInjector;
            PlatformServices.InputInjector = origInjector;
            if (!ReferenceEquals(prevLinuxInj, origInjector))
                (prevLinuxInj as IDisposable)?.Dispose();
            PlatformServices.ElitePathResolver = origPaths;
            PlatformServices.AudioOutput = origAudio;
        }
    }
}
