// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Infrastructure/HttpCircuitBreaker.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Zero-dependency per-host HTTP circuit breaker registry and
//              DelegatingHandler protecting external community integrations
//              from repeated timeouts during upstream outages.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace HUDnopy.Services;

internal enum CircuitBreakerState
{
    Closed,
    Open,
    HalfOpen
}

/// <summary>
/// Exception thrown immediately when an outbound HTTP request is short-circuited
/// because the target host's circuit breaker is currently open or probing.
/// Uses an "HTTP 503" prefix so <c>ExternalServiceHealthEvaluator</c> flags the
/// upstream outage consistently across all integration LED indicators.
/// </summary>
internal sealed class HttpCircuitOpenException : HttpRequestException
{
    public string Host { get; }
    public TimeSpan RemainingCooldown { get; }

    public HttpCircuitOpenException(string host, TimeSpan remainingCooldown)
        : base(
            $"HTTP 503: Circuit breaker open for '{host}' (cooldown {Math.Max(1, (int)Math.Ceiling(remainingCooldown.TotalSeconds))}s).",
            inner: null,
            statusCode: HttpStatusCode.ServiceUnavailable)
    {
        Host = host;
        RemainingCooldown = remainingCooldown > TimeSpan.Zero ? remainingCooldown : TimeSpan.Zero;
    }
}

/// <summary>
/// Thread-safe, bounded per-host circuit breaker registry with exponential cooldown
/// backoff, Retry-After honoring, and single-flight Half-Open probing.
/// Loopback hosts are bypassed so local services (Ollama, Whisper, Web HUD) never trip.
/// </summary>
internal sealed class HostCircuitBreakerRegistry
{
    internal const int DefaultFailureThreshold = 3;
    internal static readonly TimeSpan DefaultBaseCooldown = TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan DefaultMaxCooldown = TimeSpan.FromMinutes(3);
    internal const int MaxTrackedHosts = 128;

    private sealed class HostEntry
    {
        public CircuitBreakerState State = CircuitBreakerState.Closed;
        public int ConsecutiveFailures;
        public int ConsecutiveOpenCount;
        public bool ProbeInFlight;
        public DateTimeOffset OpenUntilUtc;
        public DateTimeOffset LastActivityUtc;
    }

    private readonly int _failureThreshold;
    private readonly TimeSpan _baseCooldown;
    private readonly Func<TimeProvider> _timeProviderAccessor;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, HostEntry> _hosts = new(StringComparer.OrdinalIgnoreCase);

    internal TimeSpan MaxCooldown { get; }
    internal TimeProvider TimeProvider => _timeProviderAccessor();

    internal int TrackedHostCount
    {
        get
        {
            lock (_sync)
                return _hosts.Count;
        }
    }

    internal HostCircuitBreakerRegistry(
        int failureThreshold = DefaultFailureThreshold,
        TimeSpan? baseCooldown = null,
        TimeSpan? maxCooldown = null,
        Func<TimeProvider>? timeProviderAccessor = null)
    {
        _failureThreshold = Math.Max(1, failureThreshold);
        _baseCooldown = baseCooldown is { } b && b > TimeSpan.Zero ? b : DefaultBaseCooldown;
        TimeSpan resolvedMax = maxCooldown is { } m && m > TimeSpan.Zero ? m : DefaultMaxCooldown;
        MaxCooldown = resolvedMax < _baseCooldown ? _baseCooldown : resolvedMax;
        _timeProviderAccessor = timeProviderAccessor ?? (static () => HttpClientHeaderDefaults.CircuitBreakerTimeProvider);
    }

    internal static bool TryGetTrackedHost(Uri? uri, out string host)
    {
        if (uri is null || !uri.IsAbsoluteUri || string.IsNullOrWhiteSpace(uri.Host))
        {
            host = "";
            return false;
        }

        string normalized = uri.Host.Trim('[', ']');
        if (string.IsNullOrWhiteSpace(normalized) ||
            normalized.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            host = "";
            return false;
        }

        if (IPAddress.TryParse(normalized, out IPAddress? ip))
        {
            if (ip.IsIPv4MappedToIPv6)
                ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip))
            {
                host = "";
                return false;
            }
        }

        host = normalized;
        return true;
    }

    internal bool TryAcquire(string host, out bool isProbe, out TimeSpan remainingCooldown)
    {
        DateTimeOffset now = TimeProvider.GetUtcNow();
        lock (_sync)
        {
            if (!_hosts.TryGetValue(host, out HostEntry? entry))
            {
                isProbe = false;
                remainingCooldown = TimeSpan.Zero;
                return true;
            }

            if (entry.State == CircuitBreakerState.Closed)
            {
                entry.LastActivityUtc = now;
                isProbe = false;
                remainingCooldown = TimeSpan.Zero;
                return true;
            }

            if (entry.State == CircuitBreakerState.Open)
            {
                if (now < entry.OpenUntilUtc)
                {
                    isProbe = false;
                    remainingCooldown = entry.OpenUntilUtc - now;
                    return false;
                }

                entry.State = CircuitBreakerState.HalfOpen;
                entry.ProbeInFlight = true;
                entry.LastActivityUtc = now;
                isProbe = true;
                remainingCooldown = TimeSpan.Zero;
                return true;
            }

            // HalfOpen: allow only a single concurrent probe request.
            if (entry.ProbeInFlight)
            {
                isProbe = false;
                remainingCooldown = TimeSpan.FromSeconds(1);
                return false;
            }

            entry.ProbeInFlight = true;
            entry.LastActivityUtc = now;
            isProbe = true;
            remainingCooldown = TimeSpan.Zero;
            return true;
        }
    }

    internal void RecordSuccess(string host, bool isProbe)
    {
        DateTimeOffset now = TimeProvider.GetUtcNow();
        bool logRecovery = false;
        lock (_sync)
        {
            if (_hosts.TryGetValue(host, out HostEntry? entry))
            {
                // Ignore stale responses from non-probe requests that started before the circuit opened.
                if (entry.State != CircuitBreakerState.Closed && !isProbe)
                    return;

                logRecovery = entry.State != CircuitBreakerState.Closed || isProbe;
                entry.State = CircuitBreakerState.Closed;
                entry.ConsecutiveFailures = 0;
                entry.ConsecutiveOpenCount = 0;
                entry.ProbeInFlight = false;
                entry.OpenUntilUtc = default;
                entry.LastActivityUtc = now;
            }
        }

        if (logRecovery)
            AppDiagnosticsLogger.Info("HttpCircuitBreaker", $"Circuit closed for '{host}' after successful probe.");
    }

    internal void RecordFailure(string host, bool isProbe, TimeSpan? retryAfter)
    {
        DateTimeOffset now = TimeProvider.GetUtcNow();
        bool logOpened = false;
        TimeSpan openedFor = TimeSpan.Zero;
        int failures = 0;

        lock (_sync)
        {
            if (!_hosts.TryGetValue(host, out HostEntry? entry))
            {
                if (_hosts.Count >= MaxTrackedHosts)
                    EvictOneLocked();
                entry = new HostEntry();
                _hosts[host] = entry;
            }

            entry.LastActivityUtc = now;
            if (isProbe)
                entry.ProbeInFlight = false;

            if (isProbe)
            {
                entry.ConsecutiveFailures++;
                entry.ConsecutiveOpenCount = Math.Min(entry.ConsecutiveOpenCount + 1, 5);
                openedFor = ComputeCooldown(entry.ConsecutiveOpenCount, retryAfter);
                entry.State = CircuitBreakerState.Open;
                entry.OpenUntilUtc = now + openedFor;
                logOpened = true;
                failures = entry.ConsecutiveFailures;
            }
            else if (entry.State == CircuitBreakerState.Closed)
            {
                entry.ConsecutiveFailures++;
                if (entry.ConsecutiveFailures >= _failureThreshold)
                {
                    entry.ConsecutiveOpenCount = Math.Min(entry.ConsecutiveOpenCount + 1, 5);
                    openedFor = ComputeCooldown(entry.ConsecutiveOpenCount, retryAfter);
                    entry.State = CircuitBreakerState.Open;
                    entry.OpenUntilUtc = now + openedFor;
                    logOpened = true;
                    failures = entry.ConsecutiveFailures;
                }
            }
            else
            {
                // Stale non-probe failure from a request started before the circuit opened:
                // count it without prematurely escalating backoff or clearing an active HalfOpen probe.
                entry.ConsecutiveFailures++;
            }
        }

        if (logOpened)
            AppDiagnosticsLogger.Warn("HttpCircuitBreaker", $"Circuit opened for '{host}' for {(int)Math.Ceiling(openedFor.TotalSeconds)}s after {failures} failure(s).");
    }

    internal void ReleaseCanceledProbe(string host, bool isProbe)
    {
        if (!isProbe)
            return;

        DateTimeOffset now = TimeProvider.GetUtcNow();
        lock (_sync)
        {
            if (_hosts.TryGetValue(host, out HostEntry? entry) && entry.State == CircuitBreakerState.HalfOpen)
            {
                entry.ProbeInFlight = false;
                entry.LastActivityUtc = now;
            }
        }
    }

    internal CircuitBreakerState GetState(string host)
    {
        lock (_sync)
            return _hosts.TryGetValue(host, out HostEntry? entry) ? entry.State : CircuitBreakerState.Closed;
    }

    internal TimeSpan? TryGetOpenRemaining(string host)
    {
        DateTimeOffset now = TimeProvider.GetUtcNow();
        lock (_sync)
        {
            if (!_hosts.TryGetValue(host, out HostEntry? entry) || entry.State != CircuitBreakerState.Open)
                return null;
            return now < entry.OpenUntilUtc ? entry.OpenUntilUtc - now : TimeSpan.Zero;
        }
    }

    internal void Reset()
    {
        lock (_sync)
            _hosts.Clear();
    }

    private TimeSpan ComputeCooldown(int openCount, TimeSpan? retryAfter)
    {
        int shift = Math.Clamp(openCount - 1, 0, 4);
        double scaledSec = _baseCooldown.TotalSeconds * (1 << shift);
        TimeSpan backoff = TimeSpan.FromSeconds(Math.Min(scaledSec, MaxCooldown.TotalSeconds));

        if (retryAfter is TimeSpan ra && ra > TimeSpan.Zero)
        {
            TimeSpan clamped = ra > MaxCooldown ? MaxCooldown : ra;
            return clamped > backoff ? clamped : backoff;
        }

        return backoff;
    }

    private void EvictOneLocked()
    {
        string? oldestClosedKey = null;
        DateTimeOffset oldestClosedAt = DateTimeOffset.MaxValue;

        string? oldestNonProbeKey = null;
        DateTimeOffset oldestNonProbeAt = DateTimeOffset.MaxValue;

        string? oldestAnyKey = null;
        DateTimeOffset oldestAnyAt = DateTimeOffset.MaxValue;

        foreach (var (key, entry) in _hosts)
        {
            if (entry.State == CircuitBreakerState.Closed && entry.LastActivityUtc < oldestClosedAt)
            {
                oldestClosedAt = entry.LastActivityUtc;
                oldestClosedKey = key;
            }

            if (!entry.ProbeInFlight && entry.LastActivityUtc < oldestNonProbeAt)
            {
                oldestNonProbeAt = entry.LastActivityUtc;
                oldestNonProbeKey = key;
            }

            if (entry.LastActivityUtc < oldestAnyAt)
            {
                oldestAnyAt = entry.LastActivityUtc;
                oldestAnyKey = key;
            }
        }

        string? victim = oldestClosedKey ?? oldestNonProbeKey ?? oldestAnyKey;
        if (victim is not null)
            _hosts.Remove(victim);
    }
}

/// <summary>
/// Outbound <see cref="DelegatingHandler"/> wrapping transient retry logic to short-circuit
/// calls to hosts whose circuit breaker is open or currently executing a single Half-Open probe.
/// Also enforces per-request timeouts inside the handler so <c>HttpClient.Timeout</c> expirations
/// count accurately toward circuit failure thresholds and Half-Open backoff escalation.
/// </summary>
internal sealed class HttpCircuitBreakerHandler(
    HttpMessageHandler innerHandler,
    HostCircuitBreakerRegistry registry,
    TimeSpan? requestTimeout = null)
    : DelegatingHandler(innerHandler)
{
    internal static readonly HttpRequestOptionsKey<bool> CircuitProbeOptionKey = new("HUDnopy.CircuitProbe");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!HostCircuitBreakerRegistry.TryGetTrackedHost(request.RequestUri, out string host))
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (!registry.TryAcquire(host, out bool isProbe, out TimeSpan remaining))
            throw new HttpCircuitOpenException(host, remaining);

        if (isProbe)
            request.Options.Set(CircuitProbeOptionKey, true);

        TimeSpan? activeTimeout = requestTimeout is { } rt && rt > TimeSpan.Zero && rt != Timeout.InfiniteTimeSpan
            ? rt
            : null;
        CancellationTokenSource? timeoutCts = null;
        CancellationTokenSource? linkedCts = null;
        if (activeTimeout.HasValue)
        {
            TimeProvider timeProvider = registry.TimeProvider;
            if (ReferenceEquals(timeProvider, TimeProvider.System))
            {
                // Single CTS allocation on the production fast path.
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                linkedCts.CancelAfter(activeTimeout.Value);
            }
            else
            {
                timeoutCts = new CancellationTokenSource(activeTimeout.Value, timeProvider);
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            }
        }
        using CancellationTokenSource? ownedTimeoutCts = timeoutCts;
        using CancellationTokenSource? ownedLinkedCts = linkedCts;
        CancellationToken effectiveCt = ownedLinkedCts?.Token ?? cancellationToken;

        bool completed = false;
        try
        {
            HttpResponseMessage response = await base.SendAsync(request, effectiveCt).ConfigureAwait(false);
            if (IsFailureStatus(response.StatusCode))
            {
                TimeSpan? retryAfter = HttpClientHeaderDefaults.TryGetRetryAfterDelay(
                    response,
                    registry.MaxCooldown,
                    registry.TimeProvider);
                registry.RecordFailure(host, isProbe, retryAfter);
            }
            else
            {
                registry.RecordSuccess(host, isProbe);
            }

            completed = true;
            return response;
        }
        catch (HttpRequestException)
        {
            registry.RecordFailure(host, isProbe, retryAfter: null);
            completed = true;
            throw;
        }
        catch (TimeoutException)
        {
            registry.RecordFailure(host, isProbe, retryAfter: null);
            completed = true;
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && ownedLinkedCts is { IsCancellationRequested: true })
        {
            registry.RecordFailure(host, isProbe, retryAfter: null);
            completed = true;
            throw new TaskCanceledException(
                $"The request was canceled due to the configured timeout of {activeTimeout!.Value.TotalSeconds:0.###} seconds elapsing.",
                new TimeoutException());
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            registry.RecordFailure(host, isProbe, retryAfter: null);
            completed = true;
            throw;
        }
        finally
        {
            if (!completed && isProbe)
                registry.ReleaseCanceledProbe(host, isProbe);
        }
    }

    private static bool IsFailureStatus(HttpStatusCode code) =>
        (int)code >= 500 ||
        code == HttpStatusCode.RequestTimeout ||
        code == HttpStatusCode.TooManyRequests;
}
