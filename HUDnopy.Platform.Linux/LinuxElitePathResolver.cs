// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Platform.Linux/LinuxElitePathResolver.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Discovers Elite Dangerous (AppID 359320) Steam/Proton compatdata
//              directories on Linux and SteamOS (native, Flatpak, Snap, and
//              secondary Steam library folders from libraryfolders.vdf).
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using HUDnopy.Abstractions;

namespace HUDnopy.Platform.Linux;

/// <summary>
/// Resolves Elite Dangerous Journal, Bindings, and Screenshots paths inside Linux/SteamOS
/// Steam Proton compatibility prefixes (AppID <c>359320</c>), including Flatpak, Snap,
/// and secondary Steam library drives listed in <c>libraryfolders.vdf</c>.
/// </summary>
public sealed partial class LinuxElitePathResolver : IElitePathResolver
{
    public const string EliteSteamAppId = "359320";
    private const long MaxLibraryVdfBytes = 256 * 1024;

    private readonly string _homeDirectory;
    private readonly bool _useSystemEnv;
    private readonly Lazy<string?> _cachedProtonRoot;

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex VdfPathRegex();

    /// <summary>Creates a resolver targeting <c>$HOME</c> or an explicit override directory for tests.</summary>
    public LinuxElitePathResolver(string? homeDirectoryOverride = null)
    {
        _useSystemEnv = string.IsNullOrWhiteSpace(homeDirectoryOverride);
        _homeDirectory = _useSystemEnv
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Path.GetFullPath(homeDirectoryOverride!.Trim());
        _cachedProtonRoot = new Lazy<string?>(FindSteamUserRoot);
    }

    /// <inheritdoc />
    public bool IsSteamProtonEnvironment => _cachedProtonRoot.Value is not null;

    /// <inheritdoc />
    public string GetDefaultJournalPath()
    {
        string baseRoot = _cachedProtonRoot.Value ?? _homeDirectory;
        return Path.Combine(baseRoot, "Saved Games", "Frontier Developments", "Elite Dangerous");
    }

    /// <inheritdoc />
    public string GetDefaultBindingsPath()
    {
        string? protonRoot = _cachedProtonRoot.Value;
        if (protonRoot is not null)
            return Path.Combine(protonRoot, "AppData", "Local", "Frontier Developments", "Elite Dangerous", "Options", "Bindings");

        return Path.Combine(_homeDirectory, ".local", "share", "Frontier Developments", "Elite Dangerous", "Options", "Bindings");
    }

    /// <inheritdoc />
    public string GetDefaultScreenshotsPath()
    {
        string baseRoot = _cachedProtonRoot.Value ?? _homeDirectory;
        return Path.Combine(baseRoot, "Pictures", "Frontier Developments", "Elite Dangerous");
    }

    private string? FindSteamUserRoot()
    {
        string rel = Path.Combine("steamapps", "compatdata", EliteSteamAppId, "pfx", "drive_c", "users", "steamuser");
        var steamRoots = new List<string>(6)
        {
            Path.Combine(_homeDirectory, ".local", "share", "Steam"),
            Path.Combine(_homeDirectory, ".steam", "steam"),
            Path.Combine(_homeDirectory, ".steam", "debian-installation"),
            Path.Combine(_homeDirectory, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"),
            Path.Combine(_homeDirectory, "snap", "steam", "common", ".local", "share", "Steam")
        };

        if (_useSystemEnv)
        {
            string? xdgData = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (!string.IsNullOrWhiteSpace(xdgData))
                steamRoots.Insert(0, Path.Combine(xdgData.Trim(), "Steam"));
        }

        var checkedRoots = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (string steamRoot in steamRoots)
        {
            string? match = ProbeSteamLibrary(steamRoot, rel, checkedRoots);
            if (match is not null)
                return match;

            foreach (string extraLib in ReadLibraryFolderPaths(steamRoot))
            {
                match = ProbeSteamLibrary(extraLib, rel, checkedRoots);
                if (match is not null)
                    return match;
            }
        }
        return null;
    }

    private static string? ProbeSteamLibrary(string libraryRoot, string relProtonPath, HashSet<string> checkedRoots)
    {
        if (string.IsNullOrWhiteSpace(libraryRoot))
            return null;

        string normalized;
        try { normalized = Path.GetFullPath(libraryRoot); }
        catch { return null; }

        if (!checkedRoots.Add(normalized))
            return null;

        string candidate = Path.Combine(normalized, relProtonPath);
        return Directory.Exists(candidate) ? candidate : null;
    }

    private static IEnumerable<string> ReadLibraryFolderPaths(string steamRoot)
    {
        string[] vdfCandidates =
        [
            Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf"),
            Path.Combine(steamRoot, "config", "libraryfolders.vdf")
        ];

        foreach (string vdfPath in vdfCandidates)
        {
            string content;
            try
            {
                var fi = new FileInfo(vdfPath);
                if (!fi.Exists || fi.Length <= 0 || fi.Length > MaxLibraryVdfBytes)
                    continue;
                content = File.ReadAllText(vdfPath);
            }
            catch
            {
                continue;
            }

            foreach (Match m in VdfPathRegex().Matches(content))
            {
                string raw = m.Groups[1].Value.Replace("\\\\", "\\", StringComparison.Ordinal);
                if (!string.IsNullOrWhiteSpace(raw))
                    yield return raw;
            }
        }
    }
}
