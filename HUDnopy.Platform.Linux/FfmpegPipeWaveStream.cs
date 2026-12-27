// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Platform.Linux/FfmpegPipeWaveStream.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Linux internet radio decoder piping a pre-validated HTTP stream
//              through pipe-only ffmpeg (zero network SSRF) into a frame-aligned
//              44.1 kHz stereo float32 NAudio WaveStream.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Abstractions;
using NAudio.Wave;

namespace HUDnopy.Platform.Linux;

/// <summary>
/// Decodes an already-validated HTTP(S) audio stream on Linux by pumping bytes into
/// <c>ffmpeg</c> via <c>pipe:0</c> with <c>-protocol_whitelist pipe</c> (preventing
/// <c>ffmpeg</c> from issuing unvalidated redirects, DNS lookups, or playlist fetches)
/// and emitting frame-aligned 44.1 kHz stereo IEEE float32 PCM on <c>pipe:1</c>.
/// </summary>
public sealed class FfmpegPipeWaveStream : WaveStream, IAbortableWaveStream
{
    public const int OutputSampleRate = 44100;
    public const int OutputChannels = 2;
    public const int FrameBytes = OutputChannels * sizeof(float); // 8 bytes per stereo float32 frame
    private const int MaxStderrChars = 512;
    private const int InputPumpBufferBytes = 16384;
    private static readonly TimeSpan InputReadStallTimeout = TimeSpan.FromSeconds(15);

    private static readonly string[] CommonFfmpegPaths =
    [
        "/usr/bin/ffmpeg",
        "/usr/local/bin/ffmpeg",
        "/bin/ffmpeg"
    ];

    private static readonly Lock ExecutableCacheLock = new();
    private static string? _cachedFfmpegPath;
    private static long _lastMissingProbeTick;

    private readonly WaveFormat _waveFormat = WaveFormat.CreateIeeeFloatWaveFormat(OutputSampleRate, OutputChannels);
    private readonly Process? _process;
    private readonly Stream _stdout;
    private readonly Stream? _inputStream;
    private readonly IDisposable? _ownedHttpResource;
    private readonly CancellationTokenSource? _pumpCts;
    private readonly Task? _pumpTask;
    private readonly Task? _stderrTask;
    private readonly byte[] _pending = new byte[FrameBytes];
    private readonly StringBuilder _stderrTail = new();
    private readonly Lock _stderrLock = new();
    private readonly Lock _abortLock = new();
    private bool _abortCompleted;
    private int _pendingCount;
    private long _position;
    private int _aborted;
    private int _disposed;

    public override WaveFormat WaveFormat => _waveFormat;
    public override long Length => long.MaxValue;
    public override bool CanSeek => false;

    public override long Position
    {
        get => Volatile.Read(ref _position);
        set => throw new NotSupportedException("Live ffmpeg radio streams do not support seeking.");
    }

    /// <summary>Gets the last bounded error text captured from ffmpeg stderr, if any.</summary>
    public string LastError
    {
        get
        {
            lock (_stderrLock)
                return _stderrTail.ToString().Trim();
        }
    }

    /// <summary>
    /// Spawns pipe-only <c>ffmpeg</c> decoding <paramref name="validatedHttpStream"/> and takes
    /// ownership of <paramref name="ownedHttpResource"/> (if supplied).
    /// </summary>
    public FfmpegPipeWaveStream(
        Stream validatedHttpStream,
        IDisposable? ownedHttpResource = null,
        string? ffmpegPath = null)
    {
        ArgumentNullException.ThrowIfNull(validatedHttpStream);
        Process? proc = null;
        CancellationTokenSource? pumpCts = null;
        try
        {
            string executable = string.IsNullOrWhiteSpace(ffmpegPath)
                ? (FindFfmpegExecutable() ?? throw new FileNotFoundException("ffmpeg executable not found on this Linux host."))
                : ffmpegPath.Trim();

            var psi = new ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (string arg in BuildPipeFfmpegArguments())
                psi.ArgumentList.Add(arg);

            proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start ffmpeg radio decoder process.");

            Stream stdout = proc.StandardOutput.BaseStream;
            Stream ffmpegStdin = proc.StandardInput.BaseStream;
            StreamReader ffmpegStderr = proc.StandardError;
            pumpCts = new CancellationTokenSource();
            CancellationToken pumpToken = pumpCts.Token;

            _process = proc;
            _stdout = stdout;
            _inputStream = validatedHttpStream;
            _ownedHttpResource = ownedHttpResource;
            _pumpCts = pumpCts;

            _stderrTask = Task.Run(() => DrainStderrAsync(ffmpegStderr));
            _pumpTask = Task.Run(() => PumpInputToStdinAsync(validatedHttpStream, ffmpegStdin, pumpToken));
        }
        catch
        {
            try { pumpCts?.Cancel(); } catch { }
            if (proc is not null)
            {
                try
                {
                    if (!proc.HasExited)
                        proc.Kill(entireProcessTree: true);
                }
                catch { }
                try { proc.WaitForExit(250); } catch { }
                try { proc.Dispose(); } catch { }
            }
            try { pumpCts?.Dispose(); } catch { }
            if (ownedHttpResource is not null)
                try { ownedHttpResource.Dispose(); } catch { }
            else
                try { validatedHttpStream.Dispose(); } catch { }
            throw;
        }
    }

    /// <summary>Test-only constructor wrapping an arbitrary PCM byte stream for alignment checks.</summary>
    internal FfmpegPipeWaveStream(Stream pcmStream)
    {
        _stdout = pcmStream ?? throw new ArgumentNullException(nameof(pcmStream));
    }

    /// <summary>
    /// Locates the system <c>ffmpeg</c> executable using common Linux paths and rooted <c>PATH</c> entries,
    /// requiring execute permissions on Unix. Caches found paths permanently and negative results for 30 s.
    /// </summary>
    internal static string? FindFfmpegExecutable()
    {
        lock (ExecutableCacheLock)
        {
            if (_cachedFfmpegPath is not null && IsExecutableFile(_cachedFfmpegPath))
                return _cachedFfmpegPath;

            long now = Environment.TickCount64;
            if (_lastMissingProbeTick != 0 && now - _lastMissingProbeTick < 30_000)
                return null;

            if (!OperatingSystem.IsWindows())
            {
                foreach (string candidate in CommonFfmpegPaths)
                {
                    if (IsExecutableFile(candidate))
                    {
                        _cachedFfmpegPath = candidate;
                        _lastMissingProbeTick = 0;
                        return candidate;
                    }
                }
            }

            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrWhiteSpace(pathEnv))
            {
                string fileName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
                foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!Path.IsPathRooted(dir))
                        continue;

                    try
                    {
                        string candidate = Path.Combine(dir, fileName);
                        if (IsExecutableFile(candidate))
                        {
                            _cachedFfmpegPath = candidate;
                            _lastMissingProbeTick = 0;
                            return candidate;
                        }
                    }
                    catch
                    {
                        // Ignore malformed PATH entries.
                    }
                }
            }

            _cachedFfmpegPath = null;
            _lastMissingProbeTick = now == 0 ? 1 : now;
            return null;
        }
    }

    internal static bool IsExecutableFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;

        if (OperatingSystem.IsWindows())
            return true;

        try
        {
            UnixFileMode mode = File.GetUnixFileMode(path);
            return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Builds hardened, pipe-only <c>ffmpeg</c> arguments with zero network protocols allowed.
    /// </summary>
    internal static IReadOnlyList<string> BuildPipeFfmpegArguments() =>
    [
        "-hide_banner",
        "-loglevel", "error",
        "-protocol_whitelist", "pipe",
        "-i", "pipe:0",
        "-vn",
        "-sn",
        "-dn",
        "-f", "f32le",
        "-ac", "2",
        "-ar", "44100",
        "pipe:1"
    ];

    /// <summary>
    /// Immediately cancels the HTTP input pump, closes the owned HTTP resource, and kills
    /// <c>ffmpeg</c> so any playback thread blocked inside <see cref="Read"/> unblocks right away.
    /// </summary>
    public void Abort()
    {
        Volatile.Write(ref _aborted, 1);
        lock (_abortLock)
        {
            if (_abortCompleted)
                return;
            _abortCompleted = true;

            if (_pumpCts is not null)
            {
                try { _pumpCts.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            if (_ownedHttpResource is not null)
            {
                try { _ownedHttpResource.Dispose(); } catch { }
            }
            else if (_inputStream is not null)
            {
                try { _inputStream.Dispose(); } catch { }
            }

            if (_process is not null)
            {
                try
                {
                    if (!_process.HasExited)
                        _process.Kill(entireProcessTree: true);
                }
                catch
                {
                }
            }
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (offset > buffer.Length - count)
            throw new ArgumentException("Offset and count exceed buffer bounds.");

        if (count == 0)
            return 0;

        if (count < FrameBytes)
            throw new ArgumentOutOfRangeException(
                nameof(count),
                $"Read count ({count}) must be at least one audio frame ({FrameBytes} bytes).");

        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _aborted) != 0)
            return 0;

        int maxAligned = count - (count % FrameBytes);
        int written = 0;
        if (_pendingCount > 0)
        {
            int copy = Math.Min(_pendingCount, maxAligned);
            Buffer.BlockCopy(_pending, 0, buffer, offset, copy);
            int remain = _pendingCount - copy;
            if (remain > 0)
                Buffer.BlockCopy(_pending, copy, _pending, 0, remain);
            _pendingCount = remain;
            written += copy;
        }

        while (written < FrameBytes)
        {
            int n;
            try
            {
                n = _stdout.Read(buffer, offset + written, maxAligned - written);
            }
            catch (ObjectDisposedException)
            {
                return 0;
            }
            catch (IOException) when (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _aborted) != 0)
            {
                return 0;
            }

            if (n <= 0)
                break;

            written += n;
        }

        int remainder = written % FrameBytes;
        int aligned = written - remainder;
        if (remainder > 0)
        {
            Buffer.BlockCopy(buffer, offset + aligned, _pending, _pendingCount, remainder);
            _pendingCount += remainder;
        }

        if (aligned > 0)
        {
            Interlocked.Add(ref _position, aligned);
            return aligned;
        }

        if (Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _aborted) == 0 && _process is not null)
        {
            try { _process.WaitForExit(250); } catch { }
            try { _stderrTask?.Wait(250); } catch { }
            try
            {
                if (_process.HasExited && _process.ExitCode != 0)
                {
                    string err = LastError;
                    throw new IOException(string.IsNullOrWhiteSpace(err)
                        ? $"ffmpeg exited with code {_process.ExitCode}."
                        : $"ffmpeg exited with code {_process.ExitCode}: {err}");
                }
            }
            catch (InvalidOperationException)
            {
            }
        }

        return 0;
    }

    private async Task PumpInputToStdinAsync(Stream input, Stream ffmpegStdin, CancellationToken ct)
    {
        byte[] buf = new byte[InputPumpBufferBytes];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n;
                using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    readCts.CancelAfter(InputReadStallTimeout);
                    n = await input.ReadAsync(buf.AsMemory(0, buf.Length), readCts.Token).ConfigureAwait(false);
                }

                if (n <= 0)
                    break;

                await ffmpegStdin.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (IOException)
        {
        }
        catch (Exception ex)
        {
            lock (_stderrLock)
            {
                if (_stderrTail.Length == 0)
                    _stderrTail.Append(ex.Message);
            }
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                try { await ffmpegStdin.FlushAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            }
            try { ffmpegStdin.Dispose(); } catch { }
        }
    }

    private async Task DrainStderrAsync(StreamReader stderr)
    {
        try
        {
            char[] buf = new char[256];
            int n;
            while ((n = await stderr.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
            {
                lock (_stderrLock)
                {
                    _stderrTail.Append(buf, 0, n);
                    if (_stderrTail.Length > MaxStderrChars)
                        _stderrTail.Remove(0, _stderrTail.Length - MaxStderrChars);
                }
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (IOException)
        {
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (disposing)
        {
            // Abort FIRST: cancels HTTP pump, closes HTTP socket, and kills ffmpeg before closing _stdout.
            Abort();

            if (_process is not null)
            {
                try { _process.WaitForExit(500); } catch { }
            }

            if (_pumpTask is not null)
            {
                try { _pumpTask.Wait(250); } catch { }
            }
            if (_stderrTask is not null)
            {
                try { _stderrTask.Wait(250); } catch { }
            }

            try { _stdout.Dispose(); } catch { }
            if (_ownedHttpResource is null && _inputStream is not null)
            {
                try { _inputStream.Dispose(); } catch { }
            }
            try { _process?.Dispose(); } catch { }

            if (_pumpCts is not null)
            {
                if (_pumpTask is null || _pumpTask.IsCompleted)
                {
                    try { _pumpCts.Dispose(); } catch { }
                }
                else
                {
                    _ = _pumpTask.ContinueWith(
                        static (_, s) => { try { ((CancellationTokenSource)s!).Dispose(); } catch { } },
                        _pumpCts,
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
        }

        base.Dispose(disposing);
    }
}
