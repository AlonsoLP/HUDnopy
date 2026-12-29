// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.OpenDeckBridge/BridgeConfigLoader.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Parses OpenAction CLI launch arguments, resolves live HUDnopy
//              port/thumbprint discovery, and enforces strict SHA-256 TLS pinning.
// -----------------------------------------------------------------------------

using System;
using System.IO;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;

namespace HUDnopy.OpenDeckBridge;

internal static class BridgeConfigLoader
{
    public static bool TryParseLaunchArgs(string[] args, out OpenDeckLaunchArgs? parsed, out string? error)
    {
        parsed = null;
        error = null;
        if (args is null || args.Length == 0)
        {
            error = "Missing OpenAction launch arguments (-port, -pluginUUID, -registerEvent).";
            return false;
        }

        int port = 0;
        string uuid = "";
        string registerEvent = "";
        string info = "";

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i] ?? "";
            if (arg.Equals("-port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                if (int.TryParse(args[++i], out int p) && p is >= 1 and <= 65535)
                    port = p;
            }
            else if (arg.Equals("-pluginUUID", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                uuid = args[++i];
            }
            else if (arg.Equals("-registerEvent", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                registerEvent = args[++i];
            }
            else if (arg.Equals("-info", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                info = args[++i];
            }
            // Ignore any unknown flags injected by alternative hosts (e.g. Tacto / StreamDock).
        }

        if (port <= 0 || string.IsNullOrWhiteSpace(uuid) || string.IsNullOrWhiteSpace(registerEvent))
        {
            error = "Invalid OpenAction launch arguments. Required: -port, -pluginUUID, -registerEvent.";
            return false;
        }

        parsed = new OpenDeckLaunchArgs(port, uuid, registerEvent, info);
        return true;
    }

    public static BridgeConfigFile LoadStaticConfig(string? pluginRootDir = null)
    {
        string root = ResolvePluginRoot(pluginRootDir);
        string path = Path.Combine(root, "bridge-config.json");
        try
        {
            if (File.Exists(path) && !HasReparsePointInPath(path))
            {
                byte[]? bytes = ReadSharedFileBounded(path, 64 * 1024);
                if (bytes is not null)
                    return JsonSerializer.Deserialize(bytes, BridgeJsonContext.Default.BridgeConfigFile) ?? new BridgeConfigFile();
            }
        }
        catch { }
        return new BridgeConfigFile();
    }

    private sealed record DiscoveryCacheEntry(
        string Path,
        int FallbackPort,
        string FallbackCertSha,
        long LastWriteUtcTicks,
        long Length,
        BridgeEndpoint Endpoint);

    private static readonly Lock DiscoveryCacheLock = new();
    private static DiscoveryCacheEntry? _discoveryCache;

    public static BridgeEndpoint ResolveEndpoint(BridgeConfigFile staticConfig)
    {
        int port = staticConfig.Port is >= 1024 and <= 65535 ? staticConfig.Port : 5050;
        string certSha = NormalizeThumbprint(staticConfig.CertSha256);

        if (!string.IsNullOrWhiteSpace(staticConfig.RuntimeDiscoveryPath))
        {
            try
            {
                string discPath = staticConfig.RuntimeDiscoveryPath.Trim();
                if (!HasReparsePointInPath(discPath))
                {
                    var fi = new FileInfo(discPath);
                    if (fi.Exists)
                    {
                        long mtime = fi.LastWriteTimeUtc.Ticks;
                        long len = fi.Length;
                        lock (DiscoveryCacheLock)
                        {
                            if (_discoveryCache is { } cached &&
                                cached.FallbackPort == port &&
                                cached.LastWriteUtcTicks == mtime &&
                                cached.Length == len &&
                                string.Equals(cached.Path, discPath, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(cached.FallbackCertSha, certSha, StringComparison.Ordinal))
                            {
                                return cached.Endpoint;
                            }
                        }

                        byte[]? bytes = ReadSharedFileBounded(discPath, 64 * 1024);
                        if (bytes is not null)
                        {
                            int resolvedPort = port;
                            string resolvedSha = certSha;
                            var disc = JsonSerializer.Deserialize(bytes, BridgeJsonContext.Default.BridgeDiscoveryFile);
                            if (disc is not null)
                            {
                                if (disc.Port is >= 1024 and <= 65535)
                                    resolvedPort = disc.Port;
                                string discSha = NormalizeThumbprint(disc.CertSha256);
                                if (discSha.Length == 64)
                                    resolvedSha = discSha;
                            }
                            var resolved = new BridgeEndpoint(resolvedPort, resolvedSha);
                            lock (DiscoveryCacheLock)
                                _discoveryCache = new DiscoveryCacheEntry(discPath, port, certSha, mtime, len, resolved);
                            return resolved;
                        }
                    }
                }
            }
            catch { }
        }

        return new BridgeEndpoint(port, certSha);
    }

    /// <summary>
    /// Strict fail-closed SHA-256 certificate thumbprint pinning validator for loopback HTTPS.
    /// Rejects connections whenever the expected thumbprint is empty, malformed, or mismatched.
    /// </summary>
    public static bool ValidatePinnedCertificate(X509Certificate2? certificate, string? expectedSha256Hex, SslPolicyErrors sslPolicyErrors)
    {
        if (certificate is null)
            return false;

        string expected = NormalizeThumbprint(expectedSha256Hex);
        if (expected.Length != 64)
            return false;

        string actual = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeThumbprint(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        Span<char> buf = stackalloc char[64];
        int len = 0;
        foreach (char c in raw)
        {
            bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (isHex)
            {
                if (len >= 64)
                    return "";
                buf[len++] = char.ToUpperInvariant(c);
            }
        }
        return len == 64 ? new string(buf) : "";
    }

    private static string ResolvePluginRoot(string? explicitRoot)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
            return explicitRoot;
        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        string trimmed = baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Path.GetFileName(trimmed).Equals("bin", StringComparison.OrdinalIgnoreCase))
            return Path.GetDirectoryName(trimmed) ?? baseDir;
        return baseDir;
    }

    private static byte[]? ReadSharedFileBounded(string path, int maxBytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length <= 0 || fs.Length > maxBytes)
            return null;
        int len = (int)fs.Length;
        byte[] buf = new byte[len];
        int offset = 0;
        while (offset < len)
        {
            int read = fs.Read(buf, offset, len - offset);
            if (read <= 0)
                break;
            offset += read;
        }
        return offset == len ? buf : buf[..offset];
    }

    private static bool HasReparsePointInPath(string path)
    {
        string? current = path;
        for (int depth = 0; depth < 128 && !string.IsNullOrWhiteSpace(current); depth++)
        {
            if (IsReparsePoint(current))
                return true;
            string? next = Path.GetDirectoryName(current);
            if (string.Equals(next, current, StringComparison.Ordinal))
                break;
            current = next;
        }
        return false;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }
}
