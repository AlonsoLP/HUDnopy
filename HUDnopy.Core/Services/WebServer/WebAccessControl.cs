// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/WebServer/WebAccessControl.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Access-mode policy, session code validation, and loopback/VPN interface filtering.
// -----------------------------------------------------------------------------

using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace HUDnopy.Services;

/// <summary>
/// Access-mode policy, session code validation, and loopback/VPN interface filtering.
/// </summary>
internal sealed class WebAccessControl
{
    private const int MaxTrackedIps = 256;
    private sealed class LoginAttemptState
    {
        public int Failures;
        public DateTimeOffset BlockedUntil;
        public DateTimeOffset LastSeen;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, (DateTimeOffset Expiry, string IpKey)> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LoginAttemptState> _attemptsByIp = new(StringComparer.OrdinalIgnoreCase);
    private volatile string _code = RandomNumberGenerator.GetInt32(100_000_000).ToString("D8", CultureInfo.InvariantCulture);

    public string Code => _code;

    internal static string NormalizeIpKey(string? remoteIp)
    {
        if (string.IsNullOrWhiteSpace(remoteIp))
            return "unknown";
        string trimmed = remoteIp.Trim();
        if (IPAddress.TryParse(trimmed, out var parsed))
            return (parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4() : parsed).ToString();
        return trimmed;
    }

    internal static string NormalizeRateLimitKey(string? remoteIp, out bool isLoopback)
    {
        isLoopback = false;
        if (string.IsNullOrWhiteSpace(remoteIp))
            return "unknown";
        string trimmed = remoteIp.Trim();
        if (IPAddress.TryParse(trimmed, out var parsed))
        {
            if (parsed.IsIPv4MappedToIPv6)
                parsed = parsed.MapToIPv4();
            isLoopback = IPAddress.IsLoopback(parsed);
            if (!isLoopback && parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                Span<byte> bytes = stackalloc byte[16];
                if (parsed.TryWriteBytes(bytes, out _))
                {
                    ushort g0 = (ushort)((bytes[0] << 8) | bytes[1]);
                    ushort g1 = (ushort)((bytes[2] << 8) | bytes[3]);
                    ushort g2 = (ushort)((bytes[4] << 8) | bytes[5]);
                    ushort g3 = (ushort)((bytes[6] << 8) | bytes[7]);
                    return string.Create(CultureInfo.InvariantCulture, $"{g0:x}:{g1:x}:{g2:x}:{g3:x}::/64");
                }
            }
            return parsed.ToString();
        }
        return trimmed;
    }

    /// <summary>
    /// Generates a new 8-digit session code and invalidates all existing session tokens.
    /// </summary>
    public string RegenerateCode()
    {
        lock (_gate)
        {
            string next = RandomNumberGenerator.GetInt32(100_000_000).ToString("D8", CultureInfo.InvariantCulture);
            _code = next;
            _sessions.Clear();
            _attemptsByIp.Clear();
            return next;
        }
    }

    /// <summary>
    /// Revokes a single session token so the disconnected client must authenticate again.
    /// </summary>
    public void RevokeToken(string? token)
    {
        if (string.IsNullOrEmpty(token))
            return;
        lock (_gate)
        {
            _sessions.Remove(token);
        }
    }

    /// <summary>
    /// Revokes all active session tokens without changing the current session code.
    /// </summary>
    public void RevokeAllSessions()
    {
        lock (_gate)
        {
            _sessions.Clear();
        }
    }

    /// <summary>
    /// Revokes every active session token associated with the normalized remote IP address.
    /// </summary>
    public int RevokeTokensForIp(string? remoteIp)
    {
        string ipKey = NormalizeIpKey(remoteIp);
        lock (_gate)
        {
            string[] matching = _sessions
                .Where(kv => string.Equals(kv.Value.IpKey, ipKey, StringComparison.OrdinalIgnoreCase))
                .Select(static kv => kv.Key)
                .ToArray();
            foreach (string key in matching)
                _sessions.Remove(key);
            return matching.Length;
        }
    }

    public bool TryLogin(string code, string remoteIp, out string? token, out bool blocked)
    {
        string ipKey = NormalizeIpKey(remoteIp);
        string rateLimitKey = NormalizeRateLimitKey(remoteIp, out bool isLoopback);
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            token = null;

            if (!_attemptsByIp.TryGetValue(rateLimitKey, out var state))
            {
                if (!isLoopback && _attemptsByIp.Count >= MaxTrackedIps)
                {
                    foreach (string stale in _attemptsByIp
                        .Where(kv => kv.Value.BlockedUntil <= now && (now - kv.Value.LastSeen).TotalMinutes >= 10)
                        .Select(kv => kv.Key)
                        .ToArray())
                    {
                        _attemptsByIp.Remove(stale);
                    }
                    if (_attemptsByIp.Count >= MaxTrackedIps)
                    {
                        var oldestUnblocked = _attemptsByIp
                            .Where(kv => kv.Value.BlockedUntil <= now)
                            .OrderBy(kv => kv.Value.LastSeen)
                            .Select(kv => kv.Key)
                            .FirstOrDefault();
                        if (oldestUnblocked is null)
                        {
                            // Never evict actively locked-out IPs; fail closed while table is saturated.
                            blocked = true;
                            return false;
                        }
                        _attemptsByIp.Remove(oldestUnblocked);
                    }
                }
                state = new LoginAttemptState { LastSeen = now };
                _attemptsByIp[rateLimitKey] = state;
            }
            state.LastSeen = now;

            blocked = now < state.BlockedUntil;
            if (blocked)
                return false;

            byte[] expected = Encoding.UTF8.GetBytes(_code);
            byte[] supplied = Encoding.UTF8.GetBytes(code ?? "");
            if (supplied.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(supplied, expected))
            {
                if (++state.Failures >= 5)
                {
                    state.Failures = 0;
                    state.BlockedUntil = now.AddMinutes(1);
                    blocked = true;
                }
                return false;
            }
            state.Failures = 0;
            state.BlockedUntil = DateTimeOffset.MinValue;
            foreach (string expired in _sessions.Where(session => session.Value.Expiry <= now).Select(session => session.Key).ToArray())
                _sessions.Remove(expired);
            if (_sessions.Count >= 64)
                _sessions.Remove(_sessions.MinBy(session => session.Value.Expiry).Key);
            token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            _sessions.Add(token, (now.AddHours(12), ipKey));
            return true;
        }
    }

    public DateTimeOffset? GetExpiry(string? token)
    {
        if (string.IsNullOrEmpty(token))
            return null;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(token, out var session))
                return null;
            if (session.Expiry <= DateTimeOffset.UtcNow)
            {
                _sessions.Remove(token);
                return null;
            }
            return session.Expiry;
        }
    }
}
