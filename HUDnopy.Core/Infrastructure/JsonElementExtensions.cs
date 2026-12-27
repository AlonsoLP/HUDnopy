// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Infrastructure/JsonElementExtensions.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Shared JsonElement property accessors and HTTP User-Agent
//              defaults used across telemetry and external integration services.
// -----------------------------------------------------------------------------

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HUDnopy.Services;

/// <summary>
/// Shared extension and static helpers for safely reading typed properties from <see cref="JsonElement"/> objects.
/// </summary>
internal static class JsonElementExtensions
{
    public static string? GetStr(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    public static string? GetStr(JsonElement el, string parent, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(parent, out var p) && p.ValueKind == JsonValueKind.Object
            ? GetStr(p, prop)
            : null;

    public static long? GetLong(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v))
            return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n))
            return n;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long sn))
            return sn;
        return null;
    }

    public static int? GetInt(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v))
            return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n))
            return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int sn))
            return sn;
        return null;
    }

    public static double? GetDouble(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v))
            return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double n) && double.IsFinite(n))
            return n;
        if (v.ValueKind == JsonValueKind.String &&
            double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sn) &&
            double.IsFinite(sn))
            return sn;
        return null;
    }
}

/// <summary>
/// Centralized application version and HTTP User-Agent metadata read dynamically from assembly attributes (<c>Directory.Build.props</c>).
/// </summary>
internal static class HttpClientHeaderDefaults
{
    public const string ProductName = "HUDnopy";

    /// <summary>
    /// Semantic version resolved from <see cref="AssemblyInformationalVersionAttribute"/> (defined in <c>Directory.Build.props</c>).
    /// </summary>
    public static string ProductVersion { get; } = ResolveAssemblyVersion();

    public static string Authors { get; } = ResolveAssemblyMetadata("Authors", "AlonsoLP");
    public static string Copyright { get; } = ResolveAssemblyCopyright();
    public static string License { get; } = ResolveAssemblyMetadata("License", "GNU GPL-3.0-only");
    public static string WebsiteUrl { get; } = ResolveAssemblyMetadata("WebsiteUrl", "https://alonsolp.github.io/HUDnopy/");
    public static string RepositoryUrl { get; } = ResolveAssemblyMetadata("RepositoryUrl", "https://github.com/AlonsoLP/HUDnopy");
    public static string WikiUrl => $"{RepositoryUrl.TrimEnd('/')}/wiki";
    public static string ReleasesUrl => $"{RepositoryUrl.TrimEnd('/')}/releases";
    public static string IssuesUrl => $"{RepositoryUrl.TrimEnd('/')}/issues";
    public static string FrontierCallbackUrl => $"{WebsiteUrl.TrimEnd('/')}/callback.html";

    public static ProductInfoHeaderValue UserAgent => new(ProductName, ProductVersion);

    private static readonly string DefaultLocalDataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        ProductName);

    private static readonly string DefaultRoamingDataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        ProductName);

    /// <summary>
    /// Optional test-only override redirecting <see cref="LocalDataDirectory"/> to an isolated temp directory.
    /// </summary>
    internal static string? LocalDataDirectoryOverride { get; set; }

    /// <summary>
    /// Optional test-only override redirecting <see cref="RoamingDataDirectory"/> to an isolated temp directory.
    /// </summary>
    internal static string? RoamingDataDirectoryOverride { get; set; }

    /// <summary>
    /// Root per-user local data directory (<c>%LocalAppData%\HUDnopy</c>).
    /// </summary>
    public static string LocalDataDirectory =>
        !string.IsNullOrWhiteSpace(LocalDataDirectoryOverride)
            ? LocalDataDirectoryOverride
            : DefaultLocalDataDirectory;

    /// <summary>
    /// Root per-user roaming data directory (<c>%AppData%\HUDnopy</c>).
    /// </summary>
    public static string RoamingDataDirectory =>
        !string.IsNullOrWhiteSpace(RoamingDataDirectoryOverride)
            ? RoamingDataDirectoryOverride
            : DefaultRoamingDataDirectory;

    /// <summary>
    /// Builds a path under <see cref="LocalDataDirectory"/>.
    /// </summary>
    public static string GetLocalDataPath(params string[] segments)
    {
        if (segments is null || segments.Length == 0)
            return LocalDataDirectory;
        string[] all = new string[segments.Length + 1];
        all[0] = LocalDataDirectory;
        Array.Copy(segments, 0, all, 1, segments.Length);
        return Path.Combine(all);
    }

    /// <summary>
    /// Builds a path under <see cref="RoamingDataDirectory"/>.
    /// </summary>
    public static string GetRoamingDataPath(params string[] segments)
    {
        if (segments is null || segments.Length == 0)
            return RoamingDataDirectory;
        string[] all = new string[segments.Length + 1];
        all[0] = RoamingDataDirectory;
        Array.Copy(segments, 0, all, 1, segments.Length);
        return Path.Combine(all);
    }

    /// <summary>
    /// Computes remaining whole seconds until either a local manual-action interval or a server Retry-After cooldown expires.
    /// </summary>
    internal static int GetCooldownRemainingSeconds(
        long lastTicks,
        TimeSpan minInterval,
        long cooldownUntilTicks = 0,
        long? nowUtcTicks = null)
    {
        long nowTicks = nowUtcTicks ?? DateTimeOffset.UtcNow.UtcTicks;
        long minRemTicks = lastTicks > 0 ? Math.Max(0, (lastTicks + minInterval.Ticks) - nowTicks) : 0;
        long serverRemTicks = cooldownUntilTicks > nowTicks ? cooldownUntilTicks - nowTicks : 0;
        long maxRemTicks = Math.Max(minRemTicks, serverRemTicks);
        return maxRemTicks > 0 ? Math.Max(1, (int)Math.Ceiling(TimeSpan.FromTicks(maxRemTicks).TotalSeconds)) : 0;
    }

    internal static bool IsForbiddenIpAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip) ||
            ip.Equals(IPAddress.Any) ||
            ip.Equals(IPAddress.IPv6Any) ||
            ip.Equals(IPAddress.None) ||
            ip.Equals(IPAddress.Broadcast) ||
            ip.IsIPv6LinkLocal ||
            ip.IsIPv6Multicast ||
            ip.IsIPv6SiteLocal ||
            ip.IsIPv6UniqueLocal ||
            ip.IsIPv6Teredo)
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            if (ip.TryWriteBytes(b, out int written) && written == 4)
            {
                if (b[0] is 0 or 10 or 127 ||
                    (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||
                    (b[0] == 169 && b[1] == 254) ||
                    (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                    (b[0] == 192 && (b[1] == 168 || (b[1] == 0 && (b[2] == 0 || b[2] == 2)))) ||
                    (b[0] == 198 && ((b[1] >= 18 && b[1] <= 19) || (b[1] == 51 && b[2] == 100))) ||
                    (b[0] == 203 && b[1] == 0 && b[2] == 113) ||
                    b[0] >= 224)
                {
                    return true;
                }
            }
        }
        else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            Span<byte> b = stackalloc byte[16];
            if (ip.TryWriteBytes(b, out int written) && written == 16)
            {
                if ((b[0] & 0xFE) == 0xFC) // ULA fc00::/7
                    return true;
                if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8) // 2001:db8::/32
                    return true;
                if (b[0] == 0x20 && b[1] == 0x02) // 6to4 2002::/16
                    return true;
                if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B)
                {
                    // 64:ff9b::/96 (NAT64 well-known prefix)
                    if (b[4] == 0 && b[5] == 0 && b[6] == 0 && b[7] == 0 &&
                        b[8] == 0 && b[9] == 0 && b[10] == 0 && b[11] == 0)
                        return true;
                    // 64:ff9b:1::/48 (NAT64 local-use prefix)
                    if (b[4] == 0x00 && b[5] == 0x01)
                        return true;
                }
                if (b[0] == 0x01 && b[1] == 0x00 &&
                    b[2] == 0 && b[3] == 0 && b[4] == 0 && b[5] == 0 && b[6] == 0 && b[7] == 0) // 100::/64 discard
                    return true;
            }
        }

        return false;
    }

    internal static SocketsHttpHandler CreatePublicOnlySocketsHandler(bool allowAutoRedirect = false) => new()
    {
        AllowAutoRedirect = allowAutoRedirect,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = async (ctx, ct) =>
        {
            string host = ctx.DnsEndPoint.Host.Trim('[', ']');
            IPAddress[] addresses = IPAddress.TryParse(host, out var literalIp)
                ? [literalIp]
                : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);

            if (addresses.Length == 0 || addresses.Any(IsForbiddenIpAddress))
                throw new HttpRequestException($"Blocked connection to non-public host '{host}'.");

            Exception? lastErr = null;
            foreach (var addr in addresses)
            {
                var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(addr, ctx.DnsEndPoint.Port, ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    socket.Dispose();
                    throw;
                }
                catch (Exception ex)
                {
                    socket.Dispose();
                    lastErr = ex;
                }
            }

            throw lastErr ?? new HttpRequestException($"Failed connecting to host '{host}'.");
        }
    };

    internal static HttpClient CreatePublicOnlyHttpClient(TimeSpan timeout, bool allowAutoRedirect = false, bool enableCircuitBreaker = true)
    {
        HttpMessageHandler handler = TestHttpHandlerFactory?.Invoke() ?? CreatePublicOnlySocketsHandler(allowAutoRedirect);
        return CreateHttpClient(timeout, handler, allowAutoRedirect, enableCircuitBreaker);
    }

    /// <summary>
    /// Optional test-only handler factory used by automated tests to intercept outbound HTTP calls deterministically.
    /// </summary>
    internal static Func<HttpMessageHandler>? TestHttpHandlerFactory { get; set; }

    /// <summary>
    /// Optional time provider for <see cref="TransientHttpRetryHandler"/> backoff delays (defaults to <see cref="TimeProvider.System"/>).
    /// </summary>
    internal static TimeProvider RetryTimeProvider { get; set; } = TimeProvider.System;

    /// <summary>
    /// Optional time provider for <see cref="DefaultCircuitBreaker"/> cooldowns (defaults to <see cref="TimeProvider.System"/>).
    /// </summary>
    internal static TimeProvider CircuitBreakerTimeProvider { get; set; } = TimeProvider.System;

    /// <summary>
    /// Shared per-host circuit breaker registry protecting outbound community integrations.
    /// </summary>
    internal static HostCircuitBreakerRegistry DefaultCircuitBreaker { get; } = new();

    /// <summary>
    /// Clears all tracked host circuit breaker state (intended for test isolation).
    /// </summary>
    internal static void ResetCircuitBreakers() => DefaultCircuitBreaker.Reset();

    /// <summary>
    /// Creates an <see cref="HttpClient"/> configured with the specified timeout, automatic GZip/Brotli decompression,
    /// DNS-safe connection pooling, transient idempotent GET/HEAD retries, optional per-host circuit breaking,
    /// and the unified HUDnopy User-Agent.
    /// </summary>
    public static HttpClient CreateHttpClient(
        TimeSpan timeout,
        HttpMessageHandler? handler = null,
        bool allowAutoRedirect = true,
        bool enableCircuitBreaker = true)
    {
        HttpMessageHandler innerHandler = handler
            ?? TestHttpHandlerFactory?.Invoke()
            ?? new SocketsHttpHandler
            {
                AllowAutoRedirect = allowAutoRedirect,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            };
        HttpMessageHandler pipeline = new TransientHttpRetryHandler(innerHandler);
        TimeSpan clientTimeout = timeout;
        if (enableCircuitBreaker)
        {
            bool hasFiniteTimeout = timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan;
            pipeline = new HttpCircuitBreakerHandler(pipeline, DefaultCircuitBreaker, hasFiniteTimeout ? timeout : null);
            // Keep HttpClient.Timeout slightly above the handler's internal CTS so ResponseContentRead still has
            // a hard upper bound without masking timeout expirations as caller cancellation.
            if (hasFiniteTimeout)
                clientTimeout = timeout + TimeSpan.FromSeconds(5);
        }
        var client = new HttpClient(pipeline) { Timeout = clientTimeout };
        client.DefaultRequestHeaders.UserAgent.Add(UserAgent);
        return client;
    }

    /// <summary>
    /// Sends an HTTP POST request and returns once response headers are available so callers can apply bounded body reads.
    /// </summary>
    public static Task<HttpResponseMessage> PostHeadersReadAsync(
        this HttpClient httpClient, string requestUri, HttpContent content, CancellationToken ct = default) =>
        httpClient.PostHeadersReadAsync(new Uri(requestUri, UriKind.RelativeOrAbsolute), content, ct);

    /// <summary>
    /// Sends an HTTP POST request and returns once response headers are available so callers can apply bounded body reads.
    /// </summary>
    public static async Task<HttpResponseMessage> PostHeadersReadAsync(
        this HttpClient httpClient, Uri requestUri, HttpContent content, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, requestUri) { Content = content };
        try
        {
            return await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        finally
        {
            req.Content = null;
        }
    }

    private static async Task<MemoryStream> ReadBoundedStreamAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        int initialCapacity = 0;
        if (content.Headers.ContentLength is long cl)
        {
            if (cl > maxBytes)
                throw new InvalidDataException($"HTTP response size ({cl} bytes) exceeds limit ({maxBytes} bytes).");
            if (cl > 0)
                initialCapacity = (int)Math.Min(cl, 256 * 1024);
        }

        using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var ms = initialCapacity > 0 ? new MemoryStream(initialCapacity) : new MemoryStream();
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            long totalRead = 0;
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read == 0)
                    break;
                totalRead += read;
                if (totalRead > maxBytes)
                {
                    ms.Dispose();
                    throw new InvalidDataException($"HTTP response body exceeds {maxBytes} byte limit.");
                }
                ms.Write(buffer, 0, read);
            }
            return ms;
        }
        catch
        {
            ms.Dispose();
            throw;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Reads a UTF-8 HTTP response string bounded by <paramref name="maxBytes"/>.
    /// </summary>
    public static async Task<string> ReadBoundedStringAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        using var ms = await ReadBoundedStreamAsync(content, maxBytes, ct).ConfigureAwait(false);
        if (ms.TryGetBuffer(out ArraySegment<byte> seg))
            return System.Text.Encoding.UTF8.GetString(seg.AsSpan());
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>
    /// Parses a JSON document from an HTTP response bounded by <paramref name="maxBytes"/>.
    /// </summary>
    public static async Task<JsonDocument> ReadBoundedJsonAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        using var ms = await ReadBoundedStreamAsync(content, maxBytes, ct).ConfigureAwait(false);
        ReadOnlyMemory<byte> mem = ms.TryGetBuffer(out ArraySegment<byte> seg)
            ? seg.AsMemory()
            : ms.ToArray().AsMemory();
        ReadOnlySpan<byte> span = mem.Span;
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            mem = mem[3..];
        return JsonDocument.Parse(mem);
    }

    /// <summary>
    /// Reads and parses a bounded HTTP JSON payload, returning <see langword="null"/> for empty/whitespace bodies.
    /// </summary>
    public static async Task<JsonDocument?> TryReadBoundedJsonAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        using var ms = await ReadBoundedStreamAsync(content, maxBytes, ct).ConfigureAwait(false);
        ReadOnlyMemory<byte> mem = ms.TryGetBuffer(out ArraySegment<byte> seg)
            ? seg.AsMemory()
            : ms.ToArray().AsMemory();
        ReadOnlySpan<byte> span = mem.Span;
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            mem = mem[3..];
            span = mem.Span;
        }
        bool hasNonWhitespace = false;
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] is not (byte)' ' and not (byte)'\t' and not (byte)'\r' and not (byte)'\n')
            {
                hasNonWhitespace = true;
                break;
            }
        }
        return hasNonWhitespace ? JsonDocument.Parse(mem) : null;
    }

    /// <summary>
    /// Deserializes a JSON payload directly from a bounded UTF-8 response buffer without allocating an extra copy.
    /// </summary>
    public static async Task<T?> ReadBoundedDeserializeAsync<T>(
        HttpContent content,
        int maxBytes,
        JsonSerializerOptions options,
        CancellationToken ct)
    {
        using var ms = await ReadBoundedStreamAsync(content, maxBytes, ct).ConfigureAwait(false);
        ReadOnlySpan<byte> span = ms.TryGetBuffer(out ArraySegment<byte> seg)
            ? seg.AsSpan()
            : ms.ToArray().AsSpan();
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            span = span[3..];
        return span.IsEmpty ? default : JsonSerializer.Deserialize<T>(span, options);
    }

    /// <summary>
    /// Extracts a bounded Retry-After delay from HTTP 429/503 responses.
    /// </summary>
    public static TimeSpan? TryGetRetryAfterDelay(HttpResponseMessage response, TimeSpan maxDelay, TimeProvider? timeProvider = null)
    {
        var ra = response.Headers.RetryAfter;
        if (ra is null)
            return null;

        TimeSpan? raw = null;
        if (ra.Delta is TimeSpan delta && delta > TimeSpan.Zero)
            raw = delta;
        else if (ra.Date is DateTimeOffset date)
        {
            TimeSpan diff = date - (timeProvider ?? TimeProvider.System).GetUtcNow();
            if (diff > TimeSpan.Zero)
                raw = diff;
        }

        if (!raw.HasValue)
            return null;
        return raw.Value > maxDelay ? maxDelay : raw.Value;
    }

    /// <summary>
    /// Zero-dependency HTTP retry handler for idempotent GET/HEAD requests on transient network or 5xx/408 gateway errors.
    /// Never retries POST/PUT/DELETE requests so telemetry uploads (EDDN/Inara/Discord) cannot be duplicated.
    /// </summary>
    private sealed class TransientHttpRetryHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
    {
        private const int MaxRetries = 2;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            bool isIdempotent = request.Method == HttpMethod.Get || request.Method == HttpMethod.Head;
            bool isCircuitProbe = request.Options.TryGetValue(HttpCircuitBreakerHandler.CircuitProbeOptionKey, out bool probeFlag) && probeFlag;
            if (!isIdempotent || isCircuitProbe)
                return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                    if (attempt >= MaxRetries || !IsTransientStatus(response.StatusCode))
                        return response;

                    TimeSpan delay = ResolveDelay(response, attempt);
                    response.Dispose();
                    await Task.Delay(delay, RetryTimeProvider, cancellationToken).ConfigureAwait(false);
                }
                catch (HttpRequestException) when (attempt < MaxRetries && !cancellationToken.IsCancellationRequested)
                {
                    await Task.Delay(ComputeBackoff(attempt), RetryTimeProvider, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private static bool IsTransientStatus(HttpStatusCode code) => code is
            HttpStatusCode.RequestTimeout or
            HttpStatusCode.BadGateway or
            HttpStatusCode.ServiceUnavailable or
            HttpStatusCode.GatewayTimeout;

        private static TimeSpan ResolveDelay(HttpResponseMessage response, int attempt) =>
            TryGetRetryAfterDelay(response, TimeSpan.FromSeconds(5), RetryTimeProvider) ?? ComputeBackoff(attempt);

        private static TimeSpan ComputeBackoff(int attempt)
        {
            int baseMs = attempt == 0 ? 350 : 800;
            int jitterMs = Random.Shared.Next(0, 120);
            return TimeSpan.FromMilliseconds(baseMs + jitterMs);
        }
    }

    /// <summary>
    /// Shared <see cref="JsonSerializerOptions"/> instances to avoid per-call metadata cache allocations.
    /// </summary>
    public static JsonSerializerOptions IndentedJsonOptions { get; } = new() { WriteIndented = true };
    public static JsonSerializerOptions CaseInsensitiveJsonOptions { get; } = new() { PropertyNameCaseInsensitive = true };
    public static JsonSerializerOptions CamelCaseJsonOptions { get; } = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>
    /// Strips any leading <c>CMDR </c> prefix and surrounding whitespace from a commander name.
    /// </summary>
    public static string CleanCommanderName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        ReadOnlySpan<char> span = raw.AsSpan().Trim();
        while (span.StartsWith("CMDR ", StringComparison.OrdinalIgnoreCase))
            span = span[5..].TrimStart();
        return span.ToString();
    }

    public static bool IsValidSystemName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        string trimmed = raw.Trim();
        return !trimmed.Equals("---", StringComparison.Ordinal) &&
               !trimmed.Equals("Unknown", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsValidCommanderName(string? raw)
    {
        string clean = CleanCommanderName(raw);
        return !string.IsNullOrWhiteSpace(clean) &&
               !clean.Equals("---", StringComparison.Ordinal) &&
               !clean.Equals("DESCONOCIDO", StringComparison.OrdinalIgnoreCase) &&
               !clean.Equals("UNKNOWN", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveAssemblyVersion()
    {
        var asm = typeof(HttpClientHeaderDefaults).Assembly;
        string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plusIdx = info.IndexOf('+');
            string clean = (plusIdx >= 0 ? info[..plusIdx] : info).Trim();
            if (!string.IsNullOrWhiteSpace(clean))
                return clean;
        }

        Version? v = asm.GetName().Version;
        return v is not null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "0.0.0";
    }

    private static string ResolveAssemblyMetadata(string key, string fallback)
    {
        var asm = typeof(HttpClientHeaderDefaults).Assembly;
        foreach (var attr in asm.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (string.Equals(attr.Key, key, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(attr.Value))
                return attr.Value.Trim();
        }
        return fallback;
    }

    private static string ResolveAssemblyCopyright()
    {
        var asm = typeof(HttpClientHeaderDefaults).Assembly;
        string? copy = asm.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright;
        return !string.IsNullOrWhiteSpace(copy) ? copy.Trim() : "Copyright (c) 2026 AlonsoLP";
    }
}
