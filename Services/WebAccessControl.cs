// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/WebAccessControl.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Access-mode policy, session code validation, and loopback/VPN interface filtering.
// -----------------------------------------------------------------------------

using System.Globalization;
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
    private readonly Dictionary<string, DateTimeOffset> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LoginAttemptState> _attemptsByIp = new(StringComparer.OrdinalIgnoreCase);

    public string Code { get; private set; } = RandomNumberGenerator.GetInt32(100_000_000).ToString("D8", CultureInfo.InvariantCulture);

    /// <summary>
    /// Generates a new 8-digit session code and invalidates all existing session tokens.
    /// </summary>
    public string RegenerateCode()
    {
        lock (_gate)
        {
            Code = RandomNumberGenerator.GetInt32(100_000_000).ToString("D8", CultureInfo.InvariantCulture);
            _sessions.Clear();
            _attemptsByIp.Clear();
            return Code;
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

    public bool TryLogin(string code, string remoteIp, out string? token, out bool blocked)
    {
        string ipKey = string.IsNullOrWhiteSpace(remoteIp) ? "unknown" : remoteIp.Trim();
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            token = null;

            if (!_attemptsByIp.TryGetValue(ipKey, out var state))
            {
                if (_attemptsByIp.Count >= MaxTrackedIps)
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
                        string oldest = _attemptsByIp.MinBy(kv => kv.Value.LastSeen).Key;
                        _attemptsByIp.Remove(oldest);
                    }
                }
                state = new LoginAttemptState { LastSeen = now };
                _attemptsByIp[ipKey] = state;
            }
            state.LastSeen = now;

            blocked = now < state.BlockedUntil;
            if (blocked)
                return false;

            byte[] expected = Encoding.UTF8.GetBytes(Code);
            byte[] supplied = Encoding.UTF8.GetBytes(code);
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
            foreach (string expired in _sessions.Where(session => session.Value <= now).Select(session => session.Key).ToArray())
                _sessions.Remove(expired);
            if (_sessions.Count >= 64)
                _sessions.Remove(_sessions.MinBy(session => session.Value).Key);
            token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            _sessions.Add(token, now.AddHours(12));
            return true;
        }
    }

    public DateTimeOffset? GetExpiry(string? token)
    {
        if (string.IsNullOrEmpty(token))
            return null;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(token, out var expiry))
                return null;
            if (expiry <= DateTimeOffset.UtcNow)
            {
                _sessions.Remove(token);
                return null;
            }
            return expiry;
        }
    }
}
