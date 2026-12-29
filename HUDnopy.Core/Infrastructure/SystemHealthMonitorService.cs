// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Infrastructure/SystemHealthMonitorService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Opt-in lightweight monitor for Elite Dangerous process CPU/RAM
//              and Frontier server latency shown in a discrete HUD mini-strip.
// -----------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Samples local Elite Dangerous process resource usage (CPU % and memory) and optional
/// Frontier server latency without blocking UI or telemetry loops.
/// </summary>
public sealed class SystemHealthMonitorService : IDisposable
{
    private const string FrontierStatusProbeUrl = "https://ed-server-status.orerve.net/health";
    private static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MinNetworkProbeInterval = TimeSpan.FromSeconds(15);

    private readonly ConfigService _configService;
    private readonly Func<CancellationToken, Task<int?>>? _latencyProbeOverride;
    private readonly HttpClient _http;
    private readonly Lock _sync = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private Timer? _timer;
    private int _disposed;
    private int _sampling;

    private int _lastPid;
    private TimeSpan _lastCpuTime;
    private DateTimeOffset _lastCpuSampleUtc;

    private DateTimeOffset _lastNetworkProbeUtc;
    private int? _lastLatencyMs;

    private volatile ProcessNetworkHealthSnapshot _current = ProcessNetworkHealthSnapshot.Empty;

    public ProcessNetworkHealthSnapshot Current => _current;

    public event Action<ProcessNetworkHealthSnapshot>? HealthUpdated;

    public SystemHealthMonitorService(
        ConfigService configService,
        Func<CancellationToken, Task<int?>>? latencyProbeOverride = null)
    {
        _configService = configService;
        _latencyProbeOverride = latencyProbeOverride;
        _http = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(4), allowAutoRedirect: false, enableCircuitBreaker: false);
        RefreshConfig();
    }

    /// <summary>
    /// Starts or stops the periodic sampler strictly according to AppConfig toggles.
    /// </summary>
    public void RefreshConfig()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        bool enabled;
        bool probeEnabled;
        lock (ConfigService.StateSyncRoot)
        {
            enabled = _configService.Current.EnableHealthMiniStrip;
            probeEnabled = _configService.Current.EnableFrontierLatencyProbe;
        }

        ProcessNetworkHealthSnapshot? resetSnap = null;
        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            if (!enabled)
            {
                _timer?.Dispose();
                _timer = null;
                _lastPid = 0;
                _lastCpuTime = TimeSpan.Zero;
                _lastCpuSampleUtc = default;
                _lastLatencyMs = null;
                _lastNetworkProbeUtc = default;
                _current = ProcessNetworkHealthSnapshot.Empty;
                resetSnap = ProcessNetworkHealthSnapshot.Empty;
            }
            else
            {
                if (!probeEnabled)
                {
                    _lastLatencyMs = null;
                    _lastNetworkProbeUtc = default;
                }
                _timer ??= new Timer(OnTimerTick, null, TimeSpan.FromMilliseconds(250), SampleInterval);
            }
        }

        if (resetSnap is not null)
            RaiseHealthUpdated(resetSnap);
    }

    /// <summary>
    /// Samples Elite Dangerous process metrics and optional Frontier server latency now.
    /// </summary>
    public async Task<ProcessNetworkHealthSnapshot> SampleNowAsync(
        bool forceNetworkProbe = false,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return ProcessNetworkHealthSnapshot.Empty;

        bool stripEnabled;
        bool probeEnabled;
        lock (ConfigService.StateSyncRoot)
        {
            stripEnabled = _configService.Current.EnableHealthMiniStrip;
            probeEnabled = _configService.Current.EnableFrontierLatencyProbe;
        }

        if (!stripEnabled && (!forceNetworkProbe || !probeEnabled))
        {
            _current = ProcessNetworkHealthSnapshot.Empty;
            RaiseHealthUpdated(ProcessNetworkHealthSnapshot.Empty);
            return ProcessNetworkHealthSnapshot.Empty;
        }

        CancellationTokenSource? linked = null;
        try
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            return ProcessNetworkHealthSnapshot.Empty;
        }

        if (Interlocked.Exchange(ref _sampling, 1) != 0)
        {
            linked.Dispose();
            return _current;
        }

        try
        {
            CancellationToken effectiveCt = linked.Token;
            var (running, procName, pid, cpuPct, workingSetMb, privateMb) = SampleEliteProcess();

            int? latencyMs = null;
            bool shouldProbe = false;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (probeEnabled)
            {
                lock (_sync)
                {
                    latencyMs = _lastLatencyMs;
                    shouldProbe = forceNetworkProbe ||
                                  _lastNetworkProbeUtc == default ||
                                  (now - _lastNetworkProbeUtc) >= MinNetworkProbeInterval;
                }
            }

            if (probeEnabled && shouldProbe)
            {
                latencyMs = await ProbeFrontierLatencyAsync(effectiveCt).ConfigureAwait(false);
                lock (_sync)
                {
                    _lastLatencyMs = latencyMs;
                    _lastNetworkProbeUtc = now;
                }
            }

            string netStatus = ClassifyNetworkStatus(probeEnabled, latencyMs);
            string summary = FormatSummaryText(running, cpuPct, workingSetMb, probeEnabled, latencyMs);
            string sampledAt = DateTimeOffset.UtcNow.ToString("HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

            var snap = new ProcessNetworkHealthSnapshot(
                stripEnabled,
                probeEnabled,
                running,
                procName,
                pid,
                Math.Round(cpuPct, 1),
                Math.Round(workingSetMb, 0),
                Math.Round(privateMb, 0),
                latencyMs,
                probeEnabled ? FrontierStatusProbeUrl : "",
                netStatus,
                summary,
                sampledAt);

            bool currentStripEnabled;
            lock (ConfigService.StateSyncRoot)
                currentStripEnabled = _configService.Current.EnableHealthMiniStrip;

            if (Volatile.Read(ref _disposed) != 0 || (!currentStripEnabled && !forceNetworkProbe))
                return ProcessNetworkHealthSnapshot.Empty;

            _current = snap;
            RaiseHealthUpdated(snap);
            return snap;
        }
        finally
        {
            Interlocked.Exchange(ref _sampling, 0);
            linked.Dispose();
        }
    }

    internal static double ComputeCpuPercent(
        TimeSpan previousCpu,
        TimeSpan currentCpu,
        TimeSpan elapsedWall,
        int processorCount)
    {
        if (processorCount <= 0 || elapsedWall <= TimeSpan.Zero)
            return 0.0;

        double deltaCpuMs = (currentCpu - previousCpu).TotalMilliseconds;
        if (!double.IsFinite(deltaCpuMs) || deltaCpuMs <= 0)
            return 0.0;

        double pct = (deltaCpuMs / (elapsedWall.TotalMilliseconds * processorCount)) * 100.0;
        return double.IsFinite(pct) ? Math.Clamp(pct, 0.0, 100.0) : 0.0;
    }

    internal static string ClassifyNetworkStatus(bool probeEnabled, int? latencyMs)
    {
        if (!probeEnabled)
            return "off";
        if (latencyMs is null)
            return "offline";
        if (latencyMs.Value < 120)
            return "ok";
        if (latencyMs.Value < 250)
            return "warn";
        return "degraded";
    }

    private (bool Running, string Name, int Pid, double CpuPct, double WorkingSetMb, double PrivateMb) SampleEliteProcess()
    {
        Process? matched = null;
        try
        {
            int cachedPid;
            lock (_sync)
                cachedPid = _lastPid;

            if (cachedPid > 0)
            {
                Process? existing = null;
                try
                {
                    existing = Process.GetProcessById(cachedPid);
                    string existingName = existing.ProcessName;
                    bool isValidElite = !existing.HasExited && (
                        existingName.Equals("EliteDangerous64", StringComparison.OrdinalIgnoreCase) ||
                        existingName.Equals("EliteDangerous32", StringComparison.OrdinalIgnoreCase) ||
                        (OperatingSystem.IsLinux() && LinuxProcMatchesElite(cachedPid)));
                    if (isValidElite)
                    {
                        matched = existing;
                        existing = null;
                    }
                }
                catch
                {
                    // Cached PID exited or became inaccessible; fall back to process enumeration.
                }
                finally
                {
                    existing?.Dispose();
                }
            }

            if (matched is null)
            {
                var candidates = Process.GetProcessesByName("EliteDangerous64");
                if (candidates.Length == 0)
                    candidates = Process.GetProcessesByName("EliteDangerous32");

                if (candidates.Length == 0 && OperatingSystem.IsLinux())
                {
                    var truncated = Process.GetProcessesByName("EliteDangerous6");
                    for (int i = 0; i < truncated.Length; i++)
                    {
                        if (matched is null && LinuxProcMatchesElite(truncated[i].Id))
                            matched = truncated[i];
                        else
                            truncated[i].Dispose();
                    }

                    if (matched is null)
                        matched = FindLinuxEliteProcessByCmdline();
                }
                else
                {
                    for (int i = 0; i < candidates.Length; i++)
                    {
                        if (i == 0)
                            matched = candidates[i];
                        else
                            candidates[i].Dispose();
                    }
                }
            }

            if (matched is null)
            {
                lock (_sync)
                {
                    _lastPid = 0;
                    _lastCpuTime = TimeSpan.Zero;
                    _lastCpuSampleUtc = default;
                }
                return (false, "", 0, 0, 0, 0);
            }

            matched.Refresh();
            int pid = matched.Id;
            string name = matched.ProcessName;
            double workingSetMb = 0.0;
            double privateMb = 0.0;
            try { workingSetMb = matched.WorkingSet64 / (1024.0 * 1024.0); } catch { }
            try { privateMb = matched.PrivateMemorySize64 / (1024.0 * 1024.0); } catch { }
            DateTimeOffset now = DateTimeOffset.UtcNow;

            double cpuPct = 0.0;
            try
            {
                TimeSpan cpuTime = matched.TotalProcessorTime;
                lock (_sync)
                {
                    if (_lastPid == pid && _lastCpuSampleUtc != default)
                        cpuPct = ComputeCpuPercent(_lastCpuTime, cpuTime, now - _lastCpuSampleUtc, Environment.ProcessorCount);

                    _lastPid = pid;
                    _lastCpuTime = cpuTime;
                    _lastCpuSampleUtc = now;
                }
            }
            catch
            {
                // Elevated game process may deny TotalProcessorTime when HUDnopy runs unelevated.
                lock (_sync)
                {
                    _lastPid = pid;
                    _lastCpuTime = TimeSpan.Zero;
                    _lastCpuSampleUtc = default;
                }
            }

            return (true, name, pid, cpuPct, workingSetMb, privateMb);
        }
        catch
        {
            return (false, "", 0, 0, 0, 0);
        }
        finally
        {
            matched?.Dispose();
        }
    }

    internal static bool LinuxProcMatchesElite(int pid, byte[]? sharedBuffer = null)
    {
        byte[]? rented = null;
        try
        {
            string cmdlinePath = $"/proc/{pid}/cmdline";
            if (!File.Exists(cmdlinePath))
                return false;
            using var fs = new FileStream(cmdlinePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] buf = sharedBuffer ?? (rented = ArrayPool<byte>.Shared.Rent(4096));
            int read = fs.Read(buf, 0, Math.Min(buf.Length, 4096));
            return read > 0 && ContainsEliteCmdlineBytes(buf.AsSpan(0, read));
        }
        catch
        {
            return false;
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal static bool TryFindLinuxEliteProcessByCmdline(out int matchedPid)
    {
        matchedPid = 0;
        byte[] sharedBuffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            foreach (string dir in Directory.EnumerateDirectories("/proc"))
            {
                string name = Path.GetFileName(dir);
                if (!int.TryParse(name, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int pid))
                    continue;
                if (LinuxProcMatchesElite(pid, sharedBuffer))
                {
                    matchedPid = pid;
                    return true;
                }
            }
        }
        catch
        {
            // Ignore unreadable /proc entries.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(sharedBuffer);
        }
        return false;
    }

    internal static bool ContainsEliteCmdlineBytes(ReadOnlySpan<byte> rawCmdline) =>
        ContainsAsciiIgnoreCase(rawCmdline, "EliteDangerous64.exe"u8) ||
        ContainsAsciiIgnoreCase(rawCmdline, "EliteDangerous32.exe"u8);

    private static bool ContainsAsciiIgnoreCase(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        if (needle.IsEmpty || haystack.Length < needle.Length)
            return false;

        int maxStart = haystack.Length - needle.Length;
        for (int i = 0; i <= maxStart; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (ToLowerAscii(haystack[i + j]) != ToLowerAscii(needle[j]))
                {
                    match = false;
                    break;
                }
            }
            if (match)
                return true;
        }
        return false;

        static byte ToLowerAscii(byte b) => (byte)(b is >= (byte)'A' and <= (byte)'Z' ? b + 32 : b);
    }

    private static Process? FindLinuxEliteProcessByCmdline()
    {
        byte[] sharedBuffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            foreach (string dir in Directory.EnumerateDirectories("/proc"))
            {
                string name = Path.GetFileName(dir);
                if (!int.TryParse(name, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int pid))
                    continue;
                if (LinuxProcMatchesElite(pid, sharedBuffer))
                {
                    try { return Process.GetProcessById(pid); }
                    catch { }
                }
            }
        }
        catch
        {
            // Ignore unreadable /proc entries.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(sharedBuffer);
        }
        return null;
    }

    private async Task<int?> ProbeFrontierLatencyAsync(CancellationToken ct)
    {
        if (_latencyProbeOverride is not null)
        {
            try
            {
                return await _latencyProbeOverride(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        try
        {
            var sw = Stopwatch.StartNew();
            using var req = new HttpRequestMessage(HttpMethod.Head, FrontierStatusProbeUrl);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            sw.Stop();
            if ((int)resp.StatusCode >= 500)
                return null;
            return (int)Math.Clamp(sw.ElapsedMilliseconds, 1, 60_000);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.ExternalFailure("SystemHealth", "Frontier latency probe failed", ex);
            return null;
        }
    }

    private static string FormatSummaryText(
        bool running,
        double cpuPct,
        double workingSetMb,
        bool probeEnabled,
        int? latencyMs)
    {
        string procPart = running
            ? $"ED {cpuPct.ToString("F1", CultureInfo.InvariantCulture)}% · {(workingSetMb / 1024.0).ToString("F1", CultureInfo.InvariantCulture)} GB"
            : "ED Offline";

        string netPart = !probeEnabled
            ? "Ping OFF"
            : latencyMs.HasValue
                ? $"{latencyMs.Value} ms"
                : "Net Down";

        return $"{procPart} · {netPart}";
    }

    private void OnTimerTick(object? _)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await SampleNowAsync(forceNetworkProbe: false, _disposeCts.Token).ConfigureAwait(false);
            }
            catch { }
        });
    }

    private void RaiseHealthUpdated(ProcessNetworkHealthSnapshot snapshot)
    {
        foreach (var h in Delegate.EnumerateInvocationList(HealthUpdated))
        {
            try { h(snapshot); }
            catch (Exception ex) { AppDiagnosticsLogger.Error("SystemHealth", "HealthUpdated subscriber failed.", ex); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        lock (_sync)
        {
            _timer?.Dispose();
            _timer = null;
        }
        try { _disposeCts.Cancel(); } catch { }
        _http.Dispose();
        try { _disposeCts.Dispose(); } catch { }
    }
}
