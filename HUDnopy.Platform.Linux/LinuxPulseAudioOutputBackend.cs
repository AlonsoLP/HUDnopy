// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Platform.Linux/LinuxPulseAudioOutputBackend.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Linux/SteamOS IAudioOutputBackend using libpulse-simple.so.0 for
//              PCM playback, pactl for sink enumeration, and pipe-only ffmpeg for radio.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Abstractions;
using HUDnopy.Services;
using NAudio.Wave;

namespace HUDnopy.Platform.Linux;

/// <summary>
/// Cross-platform Linux/SteamOS audio output backend built on PulseAudio / PipeWire
/// (<c>libpulse-simple.so.0</c>) and optional pipe-only <c>ffmpeg</c> stream decoding.
/// </summary>
public sealed class LinuxPulseAudioOutputBackend : IAudioOutputBackend
{
    private const int PactlTimeoutMs = 1500;
    private const int PactlMaxOutputChars = 256 * 1024;
    private const long NegativeProbeTtlMs = 15_000;

    private readonly Func<bool>? _supportedProbeOverride;
    private readonly Func<bool>? _decoderProbeOverride;
    private readonly Func<bool>? _cachedPulseProbeOverride;
    private readonly bool? _isLinuxOverride;
    private readonly Func<ISampleProvider, int, string?, bool, PulseSimpleWavePlayer>? _playerFactoryOverride;
    private readonly Lock _probeLock = new();
    private bool _probeConfirmedSupported;
    private long _lastProbeFailedTick;
    private long _probeEpoch;

    public LinuxPulseAudioOutputBackend()
    {
    }

    internal LinuxPulseAudioOutputBackend(Func<bool> supportedProbeOverride, Func<bool>? decoderProbeOverride = null)
    {
        _supportedProbeOverride = supportedProbeOverride;
        _decoderProbeOverride = decoderProbeOverride;
    }

    internal LinuxPulseAudioOutputBackend(
        Func<bool> cachedPulseProbeOverride,
        bool simulateLinux,
        Func<ISampleProvider, int, string?, bool, PulseSimpleWavePlayer>? playerFactoryOverride = null)
    {
        _cachedPulseProbeOverride = cachedPulseProbeOverride;
        _isLinuxOverride = simulateLinux;
        _playerFactoryOverride = playerFactoryOverride;
    }

    public bool IsSupported
    {
        get
        {
            if (_supportedProbeOverride is not null)
                return _supportedProbeOverride();

            if (!(_isLinuxOverride ?? OperatingSystem.IsLinux()))
                return false;

            long epoch;
            lock (_probeLock)
            {
                if (_probeConfirmedSupported)
                    return true;

                long now = Environment.TickCount64;
                if (_lastProbeFailedTick != 0 && now - _lastProbeFailedTick < NegativeProbeTtlMs)
                    return false;

                epoch = _probeEpoch;
            }

            bool ok = (_cachedPulseProbeOverride ?? ProbePulseAudioConnection)();
            lock (_probeLock)
            {
                if (_probeEpoch != epoch)
                    return _probeConfirmedSupported;

                if (ok)
                {
                    _probeConfirmedSupported = true;
                    _lastProbeFailedTick = 0;
                }
                else
                {
                    long failNow = Environment.TickCount64;
                    _lastProbeFailedTick = failNow == 0 ? 1 : failNow;
                }
                return ok;
            }
        }
    }

    public bool IsStreamDecoderSupported
    {
        get
        {
            if (_decoderProbeOverride is not null)
                return IsSupported && _decoderProbeOverride();

            return IsSupported && !string.IsNullOrWhiteSpace(FfmpegPipeWaveStream.FindFfmpegExecutable());
        }
    }

    internal void InvalidateSupportedProbeCache()
    {
        lock (_probeLock)
        {
            _probeEpoch++;
            _probeConfirmedSupported = false;
            // Reset negative TTL so the next IsSupported check performs a real re-probe
            // rather than blacking out audio for 15 s on transient or format errors.
            _lastProbeFailedTick = 0;
        }
    }

    public IReadOnlyList<AudioDeviceOption> GetOutputDevices(string defaultLabel = "System Default")
    {
        var fallback = new List<AudioDeviceOption> { new("", defaultLabel) };
        if (!IsSupported)
            return fallback;

        try
        {
            string? stdout = RunPactlListSinks();
            if (string.IsNullOrWhiteSpace(stdout))
                return fallback;

            return ParsePactlSinksOutput(stdout, defaultLabel);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Audio", $"Could not enumerate Linux audio sinks: {ex.Message}");
            return fallback;
        }
    }

    public IWavePlayer CreateAndInitOutputPlayer(
        ISampleProvider source,
        int latencyMs = 80,
        string? deviceId = null,
        bool allowDefaultFallback = true)
    {
        ArgumentNullException.ThrowIfNull(source);
        PulseSimpleWavePlayer player = _playerFactoryOverride is not null
            ? _playerFactoryOverride(source, latencyMs, deviceId, allowDefaultFallback)
            : new PulseSimpleWavePlayer(latencyMs, deviceId, allowDefaultFallback);
        try
        {
            player.Init(source);
            return player;
        }
        catch (Exception ex)
        {
            if (ex is not ArgumentException && (string.IsNullOrWhiteSpace(deviceId) || allowDefaultFallback))
                InvalidateSupportedProbeCache();
            player.Dispose();
            throw;
        }
    }

    public WaveStream CreateRadioStreamReader(
        string resolvedStreamUrl,
        Stream? validatedHttpStream = null,
        IDisposable? ownedHttpResource = null)
    {
        if (validatedHttpStream is null)
        {
            try { ownedHttpResource?.Dispose(); } catch { }
            throw new ArgumentNullException(
                nameof(validatedHttpStream),
                "Linux ffmpeg radio decoding requires a pre-validated HTTP stream (pipe:0 mode).");
        }

        try
        {
            return new FfmpegPipeWaveStream(validatedHttpStream, ownedHttpResource);
        }
        catch
        {
            try { validatedHttpStream.Dispose(); } catch { }
            try { ownedHttpResource?.Dispose(); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Parses verbose <c>pactl list sinks</c> output (falling back to tab-separated
    /// <c>pactl list short sinks</c> lines) and always prepends the default sink option.
    /// Ignores nested <c>Properties:</c>, <c>Ports:</c>, and <c>Formats:</c> subsections.
    /// </summary>
    internal static IReadOnlyList<AudioDeviceOption> ParsePactlSinksOutput(string stdout, string defaultLabel = "System Default")
    {
        var result = new List<AudioDeviceOption> { new("", defaultLabel) };
        if (string.IsNullOrWhiteSpace(stdout))
            return result;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool sawSinkHeader = false;
        bool inSink = false;
        bool inSubSection = false;
        string? currentName = null;
        string? currentDesc = null;

        void FlushBlock()
        {
            if (!string.IsNullOrWhiteSpace(currentName) && seen.Add(currentName))
            {
                string display = !string.IsNullOrWhiteSpace(currentDesc) ? currentDesc : currentName;
                result.Add(new AudioDeviceOption(currentName, display));
            }
            currentName = null;
            currentDesc = null;
        }

        string[] lines = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.StartsWith("Sink #", StringComparison.Ordinal))
            {
                FlushBlock();
                sawSinkHeader = true;
                inSink = true;
                inSubSection = false;
                continue;
            }
            if (!inSink)
                continue;

            if (line.StartsWith("Properties:", StringComparison.Ordinal) ||
                line.StartsWith("Ports:", StringComparison.Ordinal) ||
                line.StartsWith("Formats:", StringComparison.Ordinal))
            {
                inSubSection = true;
                continue;
            }

            if (inSubSection)
                continue;

            if (currentName is null && line.StartsWith("Name:", StringComparison.Ordinal))
            {
                currentName = line["Name:".Length..].Trim();
                continue;
            }
            if (currentDesc is null && line.StartsWith("Description:", StringComparison.Ordinal))
            {
                currentDesc = line["Description:".Length..].Trim();
                continue;
            }
        }
        FlushBlock();

        if (result.Count > 1 || sawSinkHeader)
            return result;

        // Compact fallback: `pactl list short sinks` format (`<idx>\t<name>\t<module>\t<spec>\t<state>`)
        foreach (string rawLine in lines)
        {
            int tab1 = rawLine.IndexOf('\t');
            if (tab1 <= 0 || !int.TryParse(rawLine.AsSpan(0, tab1), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _))
                continue;
            int tab2 = rawLine.IndexOf('\t', tab1 + 1);
            string sinkName = (tab2 > tab1 ? rawLine[(tab1 + 1)..tab2] : rawLine[(tab1 + 1)..]).Trim();
            if (!string.IsNullOrWhiteSpace(sinkName) && seen.Add(sinkName))
                result.Add(new AudioDeviceOption(sinkName, sinkName));
        }

        return result;
    }

    private static bool ProbePulseAudioConnection()
    {
        if (!NativeLibrary.TryLoad(PulseSimpleNative.LibraryName, out nint libHandle))
            return false;

        try
        {
            var spec = new PaSampleSpec
            {
                Format = PulseSimpleNative.PaSampleFloat32Ne,
                Rate = 44100,
                Channels = 2
            };
            var attr = new PaBufferAttr
            {
                MaxLength = uint.MaxValue,
                TLength = NativePulseSimpleSink.ComputeTargetBufferBytes(44100, 2, 80),
                PreBuf = uint.MaxValue,
                MinReq = uint.MaxValue,
                FragSize = uint.MaxValue
            };

            nint handle = PulseSimpleNative.New(
                server: null,
                name: "HUDnopy",
                dir: PulseSimpleNative.PaStreamPlayback,
                dev: null,
                streamName: "HUDnopy Probe",
                in spec,
                map: 0,
                in attr,
                out _);

            if (handle == 0)
                return false;

            PulseSimpleNative.Free(handle);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            NativeLibrary.Free(libHandle);
        }
    }

    private static string? RunPactlListSinks()
    {
        string? pactlPath = LinuxInputInjector.ResolveExecutableInPath("pactl");
        if (string.IsNullOrWhiteSpace(pactlPath) || !Path.IsPathRooted(pactlPath))
            return null;

        var psi = new ProcessStartInfo
        {
            FileName = pactlPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("list");
        psi.ArgumentList.Add("sinks");
        psi.Environment["LC_ALL"] = "C";

        using var proc = Process.Start(psi);
        if (proc is null)
            return null;

        Task<string> stdoutTask = ReadBoundedAsync(proc.StandardOutput, PactlMaxOutputChars);
        Task<string> stderrTask = ReadBoundedAsync(proc.StandardError, 2048);
        bool readersWaited = false;
        try
        {
            if (!proc.WaitForExit(PactlTimeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                try { proc.WaitForExit(250); } catch { }
                return null;
            }

            if (proc.ExitCode != 0)
                return null;

            readersWaited = true;
            try { Task.WhenAll(stdoutTask, stderrTask).Wait(500); } catch { }
            return stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : null;
        }
        finally
        {
            if (!readersWaited)
            {
                try { Task.WhenAll(stdoutTask, stderrTask).Wait(250); } catch { }
            }
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars)
    {
        var sb = new StringBuilder();
        char[] buf = new char[1024];
        try
        {
            int n;
            while ((n = await reader.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
            {
                int remaining = maxChars - sb.Length;
                if (remaining > 0)
                    sb.Append(buf, 0, Math.Min(n, remaining));
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (IOException)
        {
        }
        catch (InvalidOperationException)
        {
        }
        return sb.ToString();
    }
}
