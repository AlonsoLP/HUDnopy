// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/OpenDeck/OpenDeckPluginPackager.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Generates, installs, and exports the OpenAction / Stream Deck
//              (.sdPlugin) bundle for OpenDeck (Elgato + clones) and Elgato apps,
//              plus symlink-safe atomic hardware-bridge.json discovery files.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HUDnopy.Services;

/// <summary>
/// Packages <c>com.hudnopy.deck.sdPlugin</c> with 4 universal actions
/// (<c>action</c>, <c>monitor</c>, <c>dial</c>, <c>alerts</c>) and a strict
/// <c>sendToPlugin</c>/<c>sendToPropertyInspector</c> Property Inspector.
/// </summary>
public static class OpenDeckPluginPackager
{
    public const string PluginUuid = "com.hudnopy.deck";
    public const string PluginFolderName = PluginUuid + ".sdPlugin";
    public const string WindowsBridgeBinaryName = "hudnopy-opendeck-win.exe";
    public const string LinuxBridgeBinaryName = "hudnopy-opendeck-linux";
    public const string DiscoveryFileName = "hardware-bridge.json";

    // Minimal valid 1x1 dark-amber PNG fallback for unit tests run without Web/icon-192.png.
    private static readonly byte[] FallbackIconPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private static readonly Lock DiscoveryWriteLock = new();

    private static readonly string[] PluginAssetNames =
    [
        "assets/plugin.png",
        "assets/category.png",
        "assets/action.png",
        "assets/monitor.png",
        "assets/dial.png",
        "assets/alerts.png"
    ];

    public static string GetOpenDeckPluginsDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "opendeck", "plugins", PluginFolderName);
        }

        string? xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        string configRoot = !string.IsNullOrWhiteSpace(xdgConfig)
            ? xdgConfig.Trim()
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(configRoot, "opendeck", "plugins", PluginFolderName);
    }

    public static string GetElgatoPluginsDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "Elgato", "StreamDeck", "Plugins", PluginFolderName);
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "com.elgato.StreamDeck", "Plugins", PluginFolderName);
    }

    public static string GetStreamDockPluginsDirectory() => GetStreamDockPluginsDirectory(appDataOverride: null);

    public static string GetStreamDockPluginsDirectory(string? appDataOverride)
    {
        if (OperatingSystem.IsWindows())
        {
            string appData = !string.IsNullOrWhiteSpace(appDataOverride)
                ? appDataOverride
                : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string[] candidates =
            [
                Path.Combine(appData, "HotSpot", "StreamDock"),
                Path.Combine(appData, "Mirabox", "StreamDock"),
                Path.Combine(appData, "StreamDock")
            ];
            foreach (string candidate in candidates)
            {
                if (Directory.Exists(candidate))
                    return Path.Combine(candidate, "plugins", PluginFolderName);
            }
            return Path.Combine(candidates[0], "plugins", PluginFolderName);
        }

        if (OperatingSystem.IsMacOS())
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "HotSpot", "StreamDock", "plugins", PluginFolderName);
        }

        string? xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        string configRoot = !string.IsNullOrWhiteSpace(xdgConfig)
            ? xdgConfig.Trim()
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(configRoot, "StreamDock", "plugins", PluginFolderName);
    }

    /// <summary>
    /// Stores <c>hardware-bridge.json</c> beside <paramref name="configFilePath"/> so tests,
    /// portable installs, Velopack installs, and headless <c>--config</c> runs stay isolated.
    /// </summary>
    public static string ResolveDiscoveryFilePath(string? configFilePath)
    {
        string? dir = !string.IsNullOrWhiteSpace(configFilePath)
            ? Path.GetDirectoryName(Path.GetFullPath(configFilePath))
            : null;
        if (string.IsNullOrWhiteSpace(dir))
            dir = HttpClientHeaderDefaults.GetLocalDataPath();
        return Path.Combine(dir, DiscoveryFileName);
    }

    /// <summary>
    /// Atomically writes the non-secret discovery descriptor with symlink/reparse-point guards.
    /// </summary>
    public static bool WriteDiscoveryFile(string? configFilePath, HardwareDiscoveryInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        string targetPath = ResolveDiscoveryFilePath(configFilePath);
        string? parentDir = Path.GetDirectoryName(targetPath);
        if (string.IsNullOrWhiteSpace(parentDir))
            return false;

        try
        {
            lock (DiscoveryWriteLock)
            {
                if (JournalEventHelpers.HasReparsePointInPath(parentDir) || JournalEventHelpers.IsReparsePointPath(targetPath))
                {
                    AppDiagnosticsLogger.Warn("OpenDeck", "Refused to write hardware-bridge.json through a symlink/reparse point.");
                    return false;
                }

                Directory.CreateDirectory(parentDir);
                byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(info, CoreJsonContext.Default.HardwareDiscoveryInfo);
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        WriteFileAtomically(targetPath, jsonBytes, executable: false, restrictOwnerOnly: !OperatingSystem.IsWindows());
                        return true;
                    }
                    catch (IOException) when (attempt < 2)
                    {
                        System.Threading.Thread.Sleep(25);
                    }
                }
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppDiagnosticsLogger.Warn("OpenDeck", $"Failed to write {DiscoveryFileName}: {ex.Message}");
            return false;
        }
    }

    public static string? ResolveBridgeBinaryPath(string? appBaseDir = null, bool forLinux = false)
    {
        string root = string.IsNullOrWhiteSpace(appBaseDir) ? AppDomain.CurrentDomain.BaseDirectory : appBaseDir;
        string openDeckDir = Path.Combine(root, "OpenDeck");
        if (JournalEventHelpers.HasReparsePointInPath(openDeckDir))
            return null;
        string fileName = forLinux ? LinuxBridgeBinaryName : WindowsBridgeBinaryName;
        string candidate = Path.Combine(openDeckDir, fileName);
        if (!File.Exists(candidate) || JournalEventHelpers.IsReparsePointPath(candidate))
            return null;
        return candidate;
    }

    public static OpenDeckInstallResult InstallToDirectory(
        string targetPluginDir,
        int port,
        string? certSha256,
        string? configFilePath,
        string? appBaseDir = null,
        bool requireBinary = true)
    {
        if (string.IsNullOrWhiteSpace(targetPluginDir))
            return new OpenDeckInstallResult(false, "Target plugin directory is empty.", "", false, false, "invalid_path");

        string fullTargetDir;
        try
        {
            fullTargetDir = Path.GetFullPath(targetPluginDir.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new OpenDeckInstallResult(false, $"Invalid target plugin path: {ex.Message}", targetPluginDir, false, false, "invalid_path");
        }

        if (JournalEventHelpers.HasReparsePointInPath(fullTargetDir))
            return new OpenDeckInstallResult(false, "Refused to install plugin through a symlink or reparse point.", fullTargetDir, false, false, "symlink");

        string binDir = Path.Combine(fullTargetDir, "bin");
        string piDir = Path.Combine(fullTargetDir, "pi");
        string assetsDir = Path.Combine(fullTargetDir, "assets");
        if (JournalEventHelpers.IsReparsePointPath(binDir) ||
            JournalEventHelpers.IsReparsePointPath(piDir) ||
            JournalEventHelpers.IsReparsePointPath(assetsDir))
        {
            return new OpenDeckInstallResult(false, "Refused to install plugin into a symlinked subdirectory.", fullTargetDir, false, false, "symlink");
        }

        string? winBinary = ResolveBridgeBinaryPath(appBaseDir, forLinux: false);
        string? linBinary = ResolveBridgeBinaryPath(appBaseDir, forLinux: true);
        string? hostBinary = OperatingSystem.IsWindows() ? winBinary : linBinary;

        if (requireBinary && hostBinary is null)
        {
            string expectedName = OperatingSystem.IsWindows() ? WindowsBridgeBinaryName : LinuxBridgeBinaryName;
            return new OpenDeckInstallResult(
                false,
                $"Bridge binary 'OpenDeck/{expectedName}' was not found. Publish a release build or run with the packaged OpenDeck bridge.",
                fullTargetDir,
                BinaryBundled: false,
                BinarySkippedUpToDate: false,
                ErrorKind: "missing_binary");
        }

        bool anyBinaryBundled = false;
        bool binarySkippedUpToDate = false;
        try
        {
            Directory.CreateDirectory(fullTargetDir);
            Directory.CreateDirectory(binDir);
            Directory.CreateDirectory(piDir);
            Directory.CreateDirectory(assetsDir);

            // Re-check all target files before writing so no existing leaf symlink can redirect temp moves.
            var textEntries = BuildTextEntries(port, certSha256, configFilePath, includeDiscoveryPath: true);
            foreach (var (relPath, _) in textEntries)
            {
                string dest = Path.Combine(fullTargetDir, relPath.Replace('/', Path.DirectorySeparatorChar));
                if (JournalEventHelpers.IsReparsePointPath(dest))
                    return new OpenDeckInstallResult(false, $"Refused to overwrite symlinked file '{relPath}'.", fullTargetDir, false, false, "symlink");
            }
            foreach (string assetPath in PluginAssetNames)
            {
                string dest = Path.Combine(fullTargetDir, assetPath.Replace('/', Path.DirectorySeparatorChar));
                if (JournalEventHelpers.IsReparsePointPath(dest))
                    return new OpenDeckInstallResult(false, $"Refused to overwrite symlinked asset '{assetPath}'.", fullTargetDir, false, false, "symlink");
            }

            if (winBinary is not null)
            {
                string destWin = Path.Combine(binDir, WindowsBridgeBinaryName);
                if (JournalEventHelpers.IsReparsePointPath(destWin))
                    return new OpenDeckInstallResult(false, "Refused to overwrite symlinked bridge binary.", fullTargetDir, false, false, "symlink");
                var (copied, skipped) = CopyBinaryIfChanged(winBinary, destWin, executable: false);
                anyBinaryBundled |= copied || skipped;
                binarySkippedUpToDate |= skipped;
            }

            if (linBinary is not null)
            {
                string destLin = Path.Combine(binDir, LinuxBridgeBinaryName);
                if (JournalEventHelpers.IsReparsePointPath(destLin))
                    return new OpenDeckInstallResult(false, "Refused to overwrite symlinked bridge binary.", fullTargetDir, false, false, "symlink");
                var (copied, skipped) = CopyBinaryIfChanged(linBinary, destLin, executable: true);
                anyBinaryBundled |= copied || skipped;
                binarySkippedUpToDate |= skipped;
            }

            byte[] iconBytes = LoadPluginIconPngBytes(appBaseDir);
            foreach (var (relPath, content) in textEntries)
            {
                string fullPath = Path.Combine(fullTargetDir, relPath.Replace('/', Path.DirectorySeparatorChar));
                WriteFileAtomically(fullPath, Encoding.UTF8.GetBytes(content), executable: false, restrictOwnerOnly: false);
            }

            foreach (string assetPath in PluginAssetNames)
            {
                string fullAsset = Path.Combine(fullTargetDir, assetPath.Replace('/', Path.DirectorySeparatorChar));
                byte[] assetBytes = HardwareTelemetryPngRenderer.BuildActionAssetPng(assetPath) ?? iconBytes;
                WriteFileAtomically(fullAsset, assetBytes, executable: false, restrictOwnerOnly: false);
            }

            return new OpenDeckInstallResult(
                true,
                $"Installed {PluginFolderName} to {fullTargetDir}",
                fullTargetDir,
                anyBinaryBundled,
                binarySkippedUpToDate);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new OpenDeckInstallResult(
                false,
                ex.Message,
                fullTargetDir,
                anyBinaryBundled,
                binarySkippedUpToDate,
                ErrorKind: "locked");
        }
    }

    public static OpenDeckInstallResult ExportToZip(
        string zipPath,
        int port,
        string? certSha256,
        string? configFilePath,
        string? appBaseDir = null,
        bool requireBinary = false)
    {
        if (string.IsNullOrWhiteSpace(zipPath))
            return new OpenDeckInstallResult(false, "Target ZIP path is empty.", "", false, false, "invalid_path");

        string fullZipPath;
        try
        {
            fullZipPath = Path.GetFullPath(zipPath.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new OpenDeckInstallResult(false, $"Invalid ZIP path: {ex.Message}", zipPath, false, false, "invalid_path");
        }

        string? parentDir = Path.GetDirectoryName(fullZipPath);
        if (string.IsNullOrWhiteSpace(parentDir))
            return new OpenDeckInstallResult(false, "Invalid ZIP destination directory.", fullZipPath, false, false, "invalid_path");

        if (JournalEventHelpers.HasReparsePointInPath(parentDir) || JournalEventHelpers.IsReparsePointPath(fullZipPath))
            return new OpenDeckInstallResult(false, "Refused to export ZIP through a symlink or reparse point.", fullZipPath, false, false, "symlink");

        string? winBinary = ResolveBridgeBinaryPath(appBaseDir, forLinux: false);
        string? linBinary = ResolveBridgeBinaryPath(appBaseDir, forLinux: true);
        if (requireBinary && winBinary is null && linBinary is null)
        {
            return new OpenDeckInstallResult(
                false,
                "No compiled OpenDeck bridge binary found in 'OpenDeck/'.",
                fullZipPath,
                BinaryBundled: false,
                BinarySkippedUpToDate: false,
                ErrorKind: "missing_binary");
        }

        string tempZip = $"{fullZipPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        bool binaryBundled = false;
        try
        {
            Directory.CreateDirectory(parentDir);
            using (var archive = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                // Omit local OS profile runtimeDiscoveryPath in exported ZIPs to avoid leaking usernames if shared.
                foreach (var (relPath, content) in BuildTextEntries(port, certSha256, configFilePath, includeDiscoveryPath: false))
                {
                    var entry = archive.CreateEntry($"{PluginFolderName}/{relPath}", CompressionLevel.Optimal);
                    entry.ExternalAttributes = unchecked(0x81A4 << 16); // -rw-r--r--
                    using var stream = entry.Open();
                    stream.Write(Encoding.UTF8.GetBytes(content));
                }

                byte[] iconBytes = LoadPluginIconPngBytes(appBaseDir);
                foreach (string assetPath in PluginAssetNames)
                {
                    var entry = archive.CreateEntry($"{PluginFolderName}/{assetPath}", CompressionLevel.Optimal);
                    entry.ExternalAttributes = unchecked(0x81A4 << 16);
                    using var stream = entry.Open();
                    stream.Write(HardwareTelemetryPngRenderer.BuildActionAssetPng(assetPath) ?? iconBytes);
                }

                if (winBinary is not null)
                {
                    var entry = archive.CreateEntry($"{PluginFolderName}/bin/{WindowsBridgeBinaryName}", CompressionLevel.Optimal);
                    entry.ExternalAttributes = unchecked(0x81ED << 16); // -rwxr-xr-x
                    using var src = File.OpenRead(winBinary);
                    using var dst = entry.Open();
                    src.CopyTo(dst);
                    binaryBundled = true;
                }

                if (linBinary is not null)
                {
                    var entry = archive.CreateEntry($"{PluginFolderName}/bin/{LinuxBridgeBinaryName}", CompressionLevel.Optimal);
                    entry.ExternalAttributes = unchecked(0x81ED << 16); // -rwxr-xr-x
                    using var src = File.OpenRead(linBinary);
                    using var dst = entry.Open();
                    src.CopyTo(dst);
                    binaryBundled = true;
                }
            }

            File.Move(tempZip, fullZipPath, overwrite: true);
            return new OpenDeckInstallResult(true, $"Exported {PluginFolderName} to {fullZipPath}", fullZipPath, binaryBundled, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
            return new OpenDeckInstallResult(false, $"Failed to export ZIP: {ex.Message}", fullZipPath, binaryBundled, false);
        }
    }

    private static (bool Copied, bool SkippedUpToDate) CopyBinaryIfChanged(string sourcePath, string destPath, bool executable)
    {
        if (File.Exists(destPath) && !JournalEventHelpers.IsReparsePointPath(destPath))
        {
            byte[] srcHash = ComputeFileSha256(sourcePath);
            byte[] dstHash = ComputeFileSha256(destPath);
            if (srcHash.AsSpan().SequenceEqual(dstHash))
            {
                if (executable && !OperatingSystem.IsWindows())
                    TrySetUnixExecutable(destPath);
                return (false, true);
            }
        }

        string tempPath = $"{destPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            var opts = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (executable && !OperatingSystem.IsWindows())
            {
                opts.UnixCreateMode =
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
            }
            using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var dst = new FileStream(tempPath, opts))
            {
                src.CopyTo(dst);
                dst.Flush(flushToDisk: true);
            }
            File.Move(tempPath, destPath, overwrite: true);
            return (true, false);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    private static byte[] ComputeFileSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return SHA256.HashData(fs);
    }

    private static void WriteFileAtomically(string path, byte[] bytes, bool executable, bool restrictOwnerOnly)
    {
        string tempPath = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            var opts = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows())
            {
                if (executable)
                {
                    opts.UnixCreateMode =
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                        UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
                }
                else if (restrictOwnerOnly)
                {
                    opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }
            }
            using (var fs = new FileStream(tempPath, opts))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    private static void TrySetUnixExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
            return;
        try
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        catch { }
    }

    private static byte[] LoadPluginIconPngBytes(string? appBaseDir)
    {
        string root = string.IsNullOrWhiteSpace(appBaseDir) ? AppDomain.CurrentDomain.BaseDirectory : appBaseDir;
        string webIcon = Path.Combine(root, "Web", "icon-192.png");
        if (File.Exists(webIcon) && !JournalEventHelpers.HasReparsePointInPath(webIcon))
        {
            try
            {
                var info = new FileInfo(webIcon);
                if (info.Length is > 0 and <= 1024 * 1024)
                    return File.ReadAllBytes(webIcon);
            }
            catch { }
        }
        return FallbackIconPng;
    }

    private static IReadOnlyList<(string RelativePath, string Content)> BuildTextEntries(
        int port,
        string? certSha256,
        string? configFilePath,
        bool includeDiscoveryPath)
    {
        int safePort = Math.Clamp(port, 1024, 65535);
        string discoveryPath = includeDiscoveryPath ? ResolveDiscoveryFilePath(configFilePath) : "";
        string bridgeConfigJson = BuildBridgeConfigJson(safePort, certSha256 ?? "", discoveryPath);

        return
        [
            ("manifest.json", BuildManifestJson()),
            ("bridge-config.json", bridgeConfigJson),
            ("pi/inspector.html", BuildInspectorHtml()),
            ("pi/inspector.css", BuildInspectorCss()),
            ("pi/inspector.js", BuildInspectorJs())
        ];
    }

    public static string ResolveManifestVersion()
    {
        string raw = (HttpClientHeaderDefaults.ProductVersion ?? "1.0.0").Trim();
        int dashIdx = raw.IndexOf('-');
        if (dashIdx >= 0)
            raw = raw[..dashIdx];
        string[] parts = raw.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string major = parts.Length > 0 && int.TryParse(parts[0], out int ma) ? ma.ToString() : "1";
        string minor = parts.Length > 1 && int.TryParse(parts[1], out int mi) ? mi.ToString() : "0";
        string patch = parts.Length > 2 && int.TryParse(parts[2], out int pa) ? pa.ToString() : "0";
        string build = parts.Length > 3 && int.TryParse(parts[3], out int bu) ? bu.ToString() : "0";
        return $"{major}.{minor}.{patch}.{build}";
    }

    private static string BuildBridgeConfigJson(int port, string certSha256, string discoveryPath)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("port", port);
            writer.WriteString("certSha256", certSha256.Trim().ToUpperInvariant());
            writer.WriteString("runtimeDiscoveryPath", discoveryPath);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static string BuildManifestJson() => $$"""
        {
          "$schema": "https://schemas.elgato.com/streamdeck/plugins/manifest.json",
          "UUID": "com.hudnopy.deck",
          "Name": "HUDnopy",
          "Description": "Live Elite Dangerous telemetry tiles, cockpit actions, rotary dials, and alerts for OpenDeck, Elgato Stream Deck, and compatible clones.",
          "Author": "AlonsoLP",
          "Version": "{{ResolveManifestVersion()}}",
          "Category": "HUDnopy",
          "CategoryIcon": "assets/category",
          "Icon": "assets/plugin",
          "CodePath": "bin/hudnopy-opendeck-win.exe",
          "CodePathWin": "bin/hudnopy-opendeck-win.exe",
          "CodePathLin": "bin/hudnopy-opendeck-linux",
          "PropertyInspectorPath": "pi/inspector.html",
          "SDKVersion": 2,
          "Software": {
            "MinimumVersion": "6.0"
          },
          "OS": [
            {
              "Platform": "windows",
              "MinimumVersion": "10"
            },
            {
              "Platform": "linux"
            }
          ],
          "Actions": [
            {
              "UUID": "com.hudnopy.deck.action",
              "Name": "Cockpit Action",
              "Tooltip": "Trigger binds, macros, PIP presets, radio, TTS, route, comms, COVAS, recorder, checklist, or audio actions with optional long-press and live SVG feedback.",
              "Icon": "assets/action",
              "Controllers": ["Keypad"],
              "SupportedInMultiActions": true,
              "States": [
                {
                  "Image": "assets/action",
                  "TitleAlignment": "bottom"
                }
              ]
            },
            {
              "UUID": "com.hudnopy.deck.monitor",
              "Name": "Telemetry Monitor",
              "Tooltip": "Display live ship telemetry (fuel, hull, shields, PIPs, heat, pad, exobiology, SAR, target).",
              "Icon": "assets/monitor",
              "Controllers": ["Keypad"],
              "SupportedInMultiActions": false,
              "States": [
                {
                  "Image": "assets/monitor",
                  "TitleAlignment": "bottom"
                }
              ]
            },
            {
              "UUID": "com.hudnopy.deck.dial",
              "Name": "Cockpit Dial",
              "Tooltip": "Rotate to adjust Radio/Master/Voice volume, cycle radio stations, cycle PIP presets, or step route waypoints; press to toggle/mute/copy/reset.",
              "Icon": "assets/dial",
              "Controllers": ["Encoder"],
              "Encoder": {
                "layout": "$B1",
                "TriggerDescription": {
                  "Rotate": "Adjust Volume / Cycle Stations, PIPs, or Route",
                  "Push": "Toggle Radio / Mute / Copy Hop / Balanced PIPs",
                  "Touch": "Toggle Radio / Mute / Copy Hop / Balanced PIPs"
                }
              },
              "States": [
                {
                  "Image": "assets/dial"
                }
              ]
            },
            {
              "UUID": "com.hudnopy.deck.alerts",
              "Name": "Alerts Panel",
              "Tooltip": "Show active HUDnopy alerts count and severity; tap to dismiss active alerts.",
              "Icon": "assets/alerts",
              "Controllers": ["Keypad"],
              "SupportedInMultiActions": true,
              "States": [
                {
                  "Image": "assets/alerts",
                  "TitleAlignment": "bottom"
                }
              ]
            }
          ]
        }
        """;

    private static string BuildInspectorHtml() => """
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8" />
          <meta name="viewport" content="width=device-width,initial-scale=1" />
          <title>HUDnopy Property Inspector</title>
          <link rel="stylesheet" href="inspector.css" />
        </head>
        <body>
          <div class="sdpi-wrapper">
            <div class="sdpi-heading" id="actionHeading">HUDnopy</div>

            <div class="sdpi-item" id="rowActionType">
              <label for="actionType" id="lblActionType">Action Type</label>
              <select id="actionType">
                <option value="bind">Game Bind / Deck Action</option>
                <option value="pip_preset">PIP Preset</option>
                <option value="radio_toggle">Radio Toggle</option>
                <option value="radio_station">Radio Station</option>
                <option value="tts_stop">Stop Speech / TTS</option>
                <option value="route_copy_next">Copy Next Waypoint</option>
                <option value="route_step">Step Route Waypoint</option>
                <option value="comms_preset">Comms Quick-Reply</option>
                <option value="covas_quick">COVAS Quick Briefing</option>
                <option value="flight_recorder_toggle">Toggle Flight Recorder</option>
                <option value="checklist_reset">Reset Flight Checklist</option>
                <option value="audio_mute_toggle">Toggle Audio Mute</option>
                <option value="alerts_dismiss">Dismiss Alerts</option>
                <option value="macro_cancel">Cancel Active Macro</option>
              </select>
            </div>

            <div class="sdpi-item" id="rowActionId">
              <label for="actionId" id="lblActionId">Target Action / Preset</label>
              <input id="actionSearch" type="search" placeholder="Filter actions..." />
              <select id="actionId"></select>
            </div>

            <div class="sdpi-item" id="rowLongPressType">
              <label for="longPressActionType" id="lblLongPressType">Long-Press Action</label>
              <select id="longPressActionType">
                <option value="none">None (instant press)</option>
                <option value="bind">Game Bind / Deck Action</option>
                <option value="pip_preset">PIP Preset</option>
                <option value="radio_toggle">Radio Toggle</option>
                <option value="radio_station">Radio Station</option>
                <option value="tts_stop">Stop Speech / TTS</option>
                <option value="route_copy_next">Copy Next Waypoint</option>
                <option value="route_step">Step Route Waypoint</option>
                <option value="comms_preset">Comms Quick-Reply</option>
                <option value="covas_quick">COVAS Quick Briefing</option>
                <option value="flight_recorder_toggle">Toggle Flight Recorder</option>
                <option value="checklist_reset">Reset Flight Checklist</option>
                <option value="audio_mute_toggle">Toggle Audio Mute</option>
                <option value="alerts_dismiss">Dismiss Alerts</option>
                <option value="macro_cancel">Cancel Active Macro</option>
              </select>
            </div>

            <div class="sdpi-item" id="rowLongPressId">
              <label for="longPressActionId" id="lblLongPressId">Long-Press Target</label>
              <select id="longPressActionId"></select>
            </div>

            <div class="sdpi-item" id="rowLongPressMs">
              <label for="longPressMs" id="lblLongPressMs">Hold Time (ms)</label>
              <input id="longPressMs" type="number" min="300" max="3000" step="50" value="600" />
            </div>

            <div class="sdpi-item" id="rowCustomTitle">
              <label for="customTitle" id="lblCustomTitle">Tile Label Override</label>
              <input id="customTitle" type="text" maxlength="16" placeholder="Auto (optional)" />
            </div>

            <div class="sdpi-item" id="rowIconKey">
              <label for="iconKey" id="lblIconKey">Live SVG Tile</label>
              <div class="icon-row">
                <select id="iconKey"></select>
                <img id="iconPreview" class="icon-preview" alt="" />
              </div>
            </div>

            <div class="sdpi-item" id="rowImageEncoding">
              <label for="imageEncoding" id="lblImageEncoding">Tile Image Encoding</label>
              <select id="imageEncoding">
                <option value="auto">Auto (detect host)</option>
                <option value="utf8">SVG UTF-8</option>
                <option value="base64">SVG Base64 (StreamDock)</option>
                <option value="png">PNG Raster (StreamDock legacy)</option>
              </select>
            </div>

            <div class="sdpi-item" id="rowDialMode">
              <label for="dialMode" id="lblDialMode">Dial Mode</label>
              <select id="dialMode">
                <option value="radio_volume">Radio Volume</option>
                <option value="master_volume">Master Volume</option>
                <option value="voice_volume">Voice / TTS Volume</option>
                <option value="radio_station_cycle">Cycle Radio Stations</option>
                <option value="route_step">Step Route Waypoints</option>
                <option value="pip_cycle">Cycle PIP Presets</option>
              </select>
            </div>

            <div class="sdpi-item" id="rowDialStep">
              <label for="dialStep" id="lblDialStep">Step (%)</label>
              <input id="dialStep" type="number" min="1" max="25" value="5" />
            </div>

            <div class="btn-bar">
              <button id="btnRefreshCatalog" type="button">Refresh Catalog</button>
              <button id="btnTestAction" type="button">Test Action</button>
            </div>

            <div class="sdpi-item" id="statusLine">Connecting to HUDnopy bridge...</div>
          </div>
          <script src="inspector.js"></script>
        </body>
        </html>
        """;

    private static string BuildInspectorCss() => """
        * { box-sizing: border-box; }
        body {
          margin: 0;
          padding: 10px 12px;
          background: #141923;
          color: #e2e8f0;
          font: 12px/1.4 -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif;
        }
        .sdpi-heading {
          font-weight: 700;
          color: #ff9e2c;
          margin-bottom: 10px;
          letter-spacing: 0.4px;
        }
        .sdpi-item {
          display: flex;
          flex-direction: column;
          gap: 4px;
          margin-bottom: 10px;
        }
        .sdpi-item.hidden, .hidden { display: none; }
        label { color: #94a3b8; font-size: 11px; }
        select, input, button {
          width: 100%;
          min-height: 32px;
          padding: 4px 8px;
          background: #0b1018;
          color: #f8fafc;
          border: 1px solid #334155;
          border-radius: 4px;
          font: inherit;
        }
        select optgroup { color: #ff9e2c; background: #0f172a; font-style: normal; }
        select option { color: #f8fafc; background: #0b1018; }
        .icon-row { display: flex; gap: 8px; align-items: center; }
        .icon-row select { flex: 1; }
        .icon-preview {
          width: 44px;
          height: 44px;
          border-radius: 6px;
          border: 1px solid #334155;
          background: #0b1018;
          flex-shrink: 0;
        }
        .btn-bar { display: flex; gap: 6px; margin: 10px 0 6px; }
        button { cursor: pointer; font-weight: 600; background: #1e293b; }
        button:hover { border-color: #ff9e2c; color: #ff9e2c; }
        #statusLine {
          color: #64748b;
          font-size: 11px;
          margin-top: 8px;
          word-break: break-word;
        }
        """;

    private static string BuildInspectorJs() => """
        (function () {
          'use strict';

          const I18N = {
            en: {
              headingAction: 'HUDnopy Cockpit Action', headingMonitor: 'HUDnopy Telemetry Monitor',
              headingDial: 'HUDnopy Cockpit Dial', headingAlerts: 'HUDnopy Alerts Panel',
              actionType: 'Action Type', targetAction: 'Target Action / Preset', filterPh: 'Filter actions...',
              lpType: 'Long-Press Action', lpTarget: 'Long-Press Target', lpMs: 'Hold Time (ms)', lpNone: 'None (instant press)',
              liveSvg: 'Live SVG Tile', imgEnc: 'Tile Image Encoding', dialMode: 'Dial Mode', step: 'Step (%)',
              customTitle: 'Tile Label Override', customTitlePh: 'Auto (optional)',
              encAuto: 'Auto (detect host)', encUtf8: 'SVG UTF-8', encB64: 'SVG Base64 (StreamDock)', encPng: 'PNG Raster (StreamDock legacy)',
              tBind: 'Game Bind / Deck Action', tPip: 'PIP Preset', tRadioToggle: 'Radio Toggle',
              tRadioStation: 'Radio Station', tTtsStop: 'Stop Speech / TTS', tRouteCopy: 'Copy Next Waypoint',
              tRouteStep: 'Step Route Waypoint', tCommsPreset: 'Comms Quick-Reply', tCovasQuick: 'COVAS Quick Briefing',
              tRecorder: 'Toggle Flight Recorder', tChecklistReset: 'Reset Flight Checklist', tMuteToggle: 'Toggle Audio Mute',
              tAlerts: 'Dismiss Alerts', tMacroCancel: 'Cancel Active Macro',
              mRadio: 'Radio Volume', mMaster: 'Master Volume', mVoice: 'Voice / TTS Volume',
              mStationCycle: 'Cycle Radio Stations', mRouteStep: 'Step Route Waypoints', mPip: 'Cycle PIP Presets',
              routeNext: 'Next Waypoint', routePrev: 'Previous Waypoint',
              chMaster: 'Master Audio', chVoice: 'Voice / TTS',
              refresh: 'Refresh Catalog', test: 'Test Action', macros: 'Macros', general: 'General',
              connecting: 'Connecting to HUDnopy bridge...', connectedRw: 'Connected · Actions enabled',
              connectedRo: 'Connected · Read-only (enable Hardware Actions in HUDnopy Settings)',
              disconnected: 'Disconnected from host.', wsErr: 'WebSocket error connecting to host.',
              savedSuffix: ' (saved)', testOk: 'Action OK', testFail: 'Action failed',
              icons: {
                pips: 'PIPs (SYS/ENG/WEP)', fuel: 'Fuel Tank', hull: 'Hull Integrity', gear: 'Landing Gear',
                hardpoints: 'Hardpoints / Weapons', shields: 'Shields', heat: 'Thermals / Heat', pad: 'Landing Pad',
                scoop: 'Cargo Scoop', lights: 'Ship Lights', nv: 'Night Vision', faoff: 'Flight Assist',
                silent: 'Silent Running', sco: 'Supercruise Overdrive', exo: 'Exobiology Sample',
                target: 'Target Ship', radio: 'Cockpit Radio', sar: 'Search & Rescue', alerts: 'Active Alerts',
                route: 'Active Route', cargo: 'Cargo Hold', gravity: 'Surface Gravity', canopy: 'Canopy / O2',
                covas: 'COVAS AI State', rebuy: 'Rebuy Audit', led: 'HUD Status LED'
              }
            },
            es: {
              headingAction: 'HUDnopy Acción de cabina', headingMonitor: 'HUDnopy Monitor de telemetría',
              headingDial: 'HUDnopy Dial de cabina', headingAlerts: 'HUDnopy Panel de alertas',
              actionType: 'Tipo de acción', targetAction: 'Acción / Preajuste', filterPh: 'Filtrar acciones...',
              lpType: 'Acción pulsación larga', lpTarget: 'Destino pulsación larga', lpMs: 'Tiempo pulsación (ms)', lpNone: 'Ninguna (instantáneo)',
              liveSvg: 'Icono SVG en vivo', imgEnc: 'Codificación SVG', dialMode: 'Modo del dial', step: 'Paso (%)',
              customTitle: 'Etiqueta personalizada', customTitlePh: 'Automática (opcional)',
              encAuto: 'Auto (detectar host)', encUtf8: 'SVG UTF-8', encB64: 'SVG Base64 (StreamDock)', encPng: 'PNG Raster (StreamDock antiguo)',
              tBind: 'Control del juego / Botonera', tPip: 'Preajuste PIP', tRadioToggle: 'Alternar radio',
              tRadioStation: 'Emisora de radio', tTtsStop: 'Detener voz / TTS', tRouteCopy: 'Copiar sig. salto',
              tRouteStep: 'Avanzar/retroceder ruta', tCommsPreset: 'Respuesta rápida Comms', tCovasQuick: 'Informe rápido COVAS',
              tRecorder: 'Alternar grabadora vuelo', tChecklistReset: 'Reiniciar checklist', tMuteToggle: 'Silenciar audio',
              tAlerts: 'Descartar alertas', tMacroCancel: 'Cancelar macro activa',
              mRadio: 'Volumen de radio', mMaster: 'Volumen general', mVoice: 'Volumen voz / TTS',
              mStationCycle: 'Cambiar emisora', mRouteStep: 'Cambiar salto de ruta', mPip: 'Ciclar preajustes PIP',
              routeNext: 'Siguiente salto', routePrev: 'Salto anterior',
              chMaster: 'Audio general', chVoice: 'Voz / TTS',
              refresh: 'Actualizar catálogo', test: 'Probar acción', macros: 'Macros', general: 'General',
              connecting: 'Conectando al puente HUDnopy...', connectedRw: 'Conectado · Acciones activadas',
              connectedRo: 'Conectado · Solo lectura (activa Acciones Hardware en Ajustes)',
              disconnected: 'Desconectado del host.', wsErr: 'Error de WebSocket con el host.',
              savedSuffix: ' (guardado)', testOk: 'Acción correcta', testFail: 'Error al ejecutar',
              icons: {
                pips: 'PIPs (SIS/MOT/ARM)', fuel: 'Combustible', hull: 'Integridad casco', gear: 'Tren aterrizaje',
                hardpoints: 'Anclajes / Armas', shields: 'Escudos', heat: 'Térmica / Calor', pad: 'Plataforma',
                scoop: 'Colector carga', lights: 'Luces', nv: 'Visión nocturna', faoff: 'Asistente vuelo',
                silent: 'Vuelo silencioso', sco: 'Supercrucero SCO', exo: 'Muestra exobiología',
                target: 'Objetivo', radio: 'Radio cabina', sar: 'Rescate (SAR)', alerts: 'Alertas activas',
                route: 'Ruta activa', cargo: 'Bodega carga', gravity: 'Gravedad', canopy: 'Cabina / O2',
                covas: 'Estado COVAS AI', rebuy: 'Auditoría recompra', led: 'LED de estado'
              }
            },
            fr: {
              headingAction: 'HUDnopy Action cockpit', headingMonitor: 'HUDnopy Moniteur télémétrie',
              headingDial: 'HUDnopy Molette cockpit', headingAlerts: 'HUDnopy Alertes',
              actionType: 'Type d\'action', targetAction: 'Action / Préréglage', filterPh: 'Filtrer...',
              lpType: 'Action appui long', lpTarget: 'Cible appui long', lpMs: 'Durée appui (ms)', lpNone: 'Aucune (instantané)',
              liveSvg: 'Tuile SVG live', imgEnc: 'Encodage SVG', dialMode: 'Mode molette', step: 'Pas (%)',
              customTitle: 'Libellé personnalisé', customTitlePh: 'Auto (optionnel)',
              encAuto: 'Auto (détecter hôte)', encUtf8: 'SVG UTF-8', encB64: 'SVG Base64 (StreamDock)', encPng: 'PNG Raster (StreamDock ancien)',
              tBind: 'Touche du jeu / Deck', tPip: 'Préréglage PIP', tRadioToggle: 'Basculer radio',
              tRadioStation: 'Station radio', tTtsStop: 'Arrêter voix / TTS', tRouteCopy: 'Copier saut suivant',
              tRouteStep: 'Étape de route', tCommsPreset: 'Réponse rapide Comms', tCovasQuick: 'Briefing COVAS',
              tRecorder: 'Basculer enregistreur', tChecklistReset: 'Réinit. checklist', tMuteToggle: 'Couper le son',
              tAlerts: 'Ignorer alertes', tMacroCancel: 'Annuler macro',
              mRadio: 'Volume radio', mMaster: 'Volume général', mVoice: 'Volume voix / TTS',
              mStationCycle: 'Changer station', mRouteStep: 'Étapes de route', mPip: 'Changer PIP',
              routeNext: 'Saut suivant', routePrev: 'Saut précédent',
              chMaster: 'Audio général', chVoice: 'Voix / TTS',
              refresh: 'Actualiser catalogue', test: 'Tester action', macros: 'Macros', general: 'Général',
              connecting: 'Connexion au pont HUDnopy...', connectedRw: 'Connecté · Actions actives',
              connectedRo: 'Connecté · Lecture seule (activer Actions Matériel)',
              disconnected: 'Déconnecté de l\'hôte.', wsErr: 'Erreur WebSocket.',
              savedSuffix: ' (enregistré)', testOk: 'Action OK', testFail: 'Échec action',
              icons: {
                pips: 'PIPs (SYS/MOT/ARM)', fuel: 'Carburant', hull: 'Coque', gear: 'Train',
                hardpoints: 'Armements', shields: 'Boucliers', heat: 'Thermique', pad: 'Piste',
                scoop: 'Écope', lights: 'Phares', nv: 'Vision nocturne', faoff: 'Assistance vol',
                silent: 'Silencieux', sco: 'SCO', exo: 'Exobiologie',
                target: 'Cible', radio: 'Radio', sar: 'Sauvetage', alerts: 'Alertes',
                route: 'Route active', cargo: 'Soute', gravity: 'Gravité', canopy: 'Verrière / O2',
                covas: 'État COVAS IA', rebuy: 'Audit rachat', led: 'LED HUD'
              }
            },
            de: {
              headingAction: 'HUDnopy Cockpit-Aktion', headingMonitor: 'HUDnopy Telemetrie-Monitor',
              headingDial: 'HUDnopy Cockpit-Regler', headingAlerts: 'HUDnopy Alarme',
              actionType: 'Aktionstyp', targetAction: 'Zielaktion / Vorlage', filterPh: 'Aktionen filtern...',
              lpType: 'Langer Druck Aktion', lpTarget: 'Langer Druck Ziel', lpMs: 'Haltezeit (ms)', lpNone: 'Keine (sofort)',
              liveSvg: 'Live-SVG-Kachel', imgEnc: 'SVG-Kodierung', dialMode: 'Reglermodus', step: 'Schritt (%)',
              customTitle: 'Kachel-Beschriftung', customTitlePh: 'Auto (optional)',
              encAuto: 'Auto (Host erkennen)', encUtf8: 'SVG UTF-8', encB64: 'SVG Base64 (StreamDock)', encPng: 'PNG Raster (StreamDock alt)',
              tBind: 'Spielsteuerung / Deck', tPip: 'PIP-Vorlage', tRadioToggle: 'Radio umschalten',
              tRadioStation: 'Radiosender', tTtsStop: 'Sprache stoppen / TTS', tRouteCopy: 'Nächsten Sprung kop.',
              tRouteStep: 'Routen-Schritt', tCommsPreset: 'Comms Schnellantwort', tCovasQuick: 'COVAS Kurzbericht',
              tRecorder: 'Flugrekorder umsch.', tChecklistReset: 'Checkliste zurücks.', tMuteToggle: 'Stummschalten',
              tAlerts: 'Alarme schließen', tMacroCancel: 'Makro abbrechen',
              mRadio: 'Radiolautstärke', mMaster: 'Gesamtlautstärke', mVoice: 'Stimme / TTS',
              mStationCycle: 'Sender wechseln', mRouteStep: 'Route weiterschalten', mPip: 'PIPs wechseln',
              routeNext: 'Nächster Wegpunkt', routePrev: 'Vorheriger Wegpunkt',
              chMaster: 'Gesamtaudio', chVoice: 'Stimme / TTS',
              refresh: 'Katalog aktualisieren', test: 'Aktion testen', macros: 'Makros', general: 'Allgemein',
              connecting: 'Verbinde mit HUDnopy-Bridge...', connectedRw: 'Verbunden · Aktionen aktiv',
              connectedRo: 'Verbunden · Nur Lesen (Hardware-Aktionen aktivieren)',
              disconnected: 'Vom Host getrennt.', wsErr: 'WebSocket-Fehler.',
              savedSuffix: ' (gespeichert)', testOk: 'Aktion OK', testFail: 'Aktion fehlgeschlagen',
              icons: {
                pips: 'PIPs (SYS/ANT/WAF)', fuel: 'Treibstoff', hull: 'Hülle', gear: 'Fahrwerk',
                hardpoints: 'Waffenaufh.', shields: 'Schilde', heat: 'Temperatur', pad: 'Landeplatz',
                scoop: 'Frachtluke', lights: 'Licht', nv: 'Nachtsicht', faoff: 'Flugassistent',
                silent: 'Schleichfahrt', sco: 'SCO', exo: 'Exobiologie',
                target: 'Ziel', radio: 'Radio', sar: 'Rettung (SAR)', alerts: 'Alarme',
                route: 'Aktive Route', cargo: 'Frachtraum', gravity: 'Schwerkraft', canopy: 'Kanzel / O2',
                covas: 'COVAS-KI-Status', rebuy: 'Rückkauf-Audit', led: 'HUD-LED'
              }
            },
            ru: {
              headingAction: 'HUDnopy Действие кабины', headingMonitor: 'HUDnopy Монитор телеметрии',
              headingDial: 'HUDnopy Регулятор', headingAlerts: 'HUDnopy Панель тревог',
              actionType: 'Тип действия', targetAction: 'Действие / Пресет', filterPh: 'Фильтр действий...',
              lpType: 'Долгое нажатие', lpTarget: 'Цель долгого нажатия', lpMs: 'Удержание (мс)', lpNone: 'Нет (мгновенно)',
              liveSvg: 'SVG-плитка', imgEnc: 'Кодировка SVG', dialMode: 'Режим регулятора', step: 'Шаг (%)',
              customTitle: 'Подпись кнопки', customTitlePh: 'Авто (необязательно)',
              encAuto: 'Авто (определить хост)', encUtf8: 'SVG UTF-8', encB64: 'SVG Base64 (StreamDock)', encPng: 'PNG Растр (старый StreamDock)',
              tBind: 'Управление / Панель', tPip: 'Пресет PIP', tRadioToggle: 'Вкл/выкл радио',
              tRadioStation: 'Радиостанция', tTtsStop: 'Стоп речь / TTS', tRouteCopy: 'Копировать след. прыжок',
              tRouteStep: 'Шаг маршрута', tCommsPreset: 'Быстрый ответ Comms', tCovasQuick: 'Сводка COVAS',
              tRecorder: 'Запись полёта', tChecklistReset: 'Сброс чек-листа', tMuteToggle: 'Вкл/выкл звук',
              tAlerts: 'Сбросить тревоги', tMacroCancel: 'Отмена макроса',
              mRadio: 'Громкость радио', mMaster: 'Общая громкость', mVoice: 'Громкость речи',
              mStationCycle: 'Сменить станцию', mRouteStep: 'Шаги маршрута', mPip: 'Переключить PIP',
              routeNext: 'Следующая точка', routePrev: 'Предыдущая точка',
              chMaster: 'Общий звук', chVoice: 'Речь / TTS',
              refresh: 'Обновить каталог', test: 'Тест действия', macros: 'Макросы', general: 'Общие',
              connecting: 'Подключение к HUDnopy...', connectedRw: 'Подключено · Действия активны',
              connectedRo: 'Подключено · Только чтение',
              disconnected: 'Отключено от хоста.', wsErr: 'Ошибка WebSocket.',
              savedSuffix: ' (сохранено)', testOk: 'Успешно', testFail: 'Ошибка действия',
              icons: {
                pips: 'PIPs (СИС/ДВИ/ОРУ)', fuel: 'Топливо', hull: 'Корпус', gear: 'Шасси',
                hardpoints: 'Оружие', shields: 'Щиты', heat: 'Нагрев', pad: 'Площадка',
                scoop: 'Ковш', lights: 'Свет', nv: 'ПНВ', faoff: 'Ассистент',
                silent: 'Тихий ход', sco: 'SCO', exo: 'Экзобиология',
                target: 'Цель', radio: 'Радио', sar: 'Спасение (SAR)', alerts: 'Тревоги',
                route: 'Активный маршрут', cargo: 'Трюм', gravity: 'Гравитация', canopy: 'Фонарь / O2',
                covas: 'Статус COVAS ИИ', rebuy: 'Аудит страховки', led: 'Индикатор LED'
              }
            },
            pt: {
              headingAction: 'HUDnopy Ação de cabine', headingMonitor: 'HUDnopy Monitor de telemetria',
              headingDial: 'HUDnopy Dial de cabine', headingAlerts: 'HUDnopy Alertas',
              actionType: 'Tipo de ação', targetAction: 'Ação / Predefinição', filterPh: 'Filtrar ações...',
              lpType: 'Ação toque longo', lpTarget: 'Alvo toque longo', lpMs: 'Tempo (ms)', lpNone: 'Nenhuma (instantâneo)',
              liveSvg: 'Ícone SVG ao vivo', imgEnc: 'Codificação SVG', dialMode: 'Modo do dial', step: 'Passo (%)',
              customTitle: 'Rótulo personalizado', customTitlePh: 'Auto (opcional)',
              encAuto: 'Auto (detectar host)', encUtf8: 'SVG UTF-8', encB64: 'SVG Base64 (StreamDock)', encPng: 'PNG Raster (StreamDock antigo)',
              tBind: 'Controle do jogo / Deck', tPip: 'Predefinição PIP', tRadioToggle: 'Alternar rádio',
              tRadioStation: 'Estação de rádio', tTtsStop: 'Parar voz / TTS', tRouteCopy: 'Copiar próx. salto',
              tRouteStep: 'Avançar/voltar rota', tCommsPreset: 'Resposta rápida Comms', tCovasQuick: 'Resumo rápido COVAS',
              tRecorder: 'Alternar gravador voo', tChecklistReset: 'Reiniciar checklist', tMuteToggle: 'Silenciar áudio',
              tAlerts: 'Dispensar alertas', tMacroCancel: 'Cancelar macro',
              mRadio: 'Volume do rádio', mMaster: 'Volume geral', mVoice: 'Volume voz / TTS',
              mStationCycle: 'Trocar estação', mRouteStep: 'Passos da rota', mPip: 'Alternar PIPs',
              routeNext: 'Próximo salto', routePrev: 'Salto anterior',
              chMaster: 'Áudio geral', chVoice: 'Voz / TTS',
              refresh: 'Atualizar catálogo', test: 'Testar ação', macros: 'Macros', general: 'Geral',
              connecting: 'Conectando à ponte HUDnopy...', connectedRw: 'Conectado · Ações ativas',
              connectedRo: 'Conectado · Somente leitura (ative Ações de Hardware)',
              disconnected: 'Desconectado do host.', wsErr: 'Erro de WebSocket.',
              savedSuffix: ' (salvo)', testOk: 'Ação OK', testFail: 'Falha na ação',
              icons: {
                pips: 'PIPs (SIS/MOT/ARM)', fuel: 'Combustível', hull: 'Casco', gear: 'Trem pouso',
                hardpoints: 'Armamentos', shields: 'Escudos', heat: 'Térmica', pad: 'Plataforma',
                scoop: 'Coletor', lights: 'Faróis', nv: 'Visão noturna', faoff: 'Assist. voo',
                silent: 'Voo silencioso', sco: 'SCO', exo: 'Exobiologia',
                target: 'Alvo', radio: 'Rádio', sar: 'Resgate (SAR)', alerts: 'Alertas',
                route: 'Rota ativa', cargo: 'Compartimento', gravity: 'Gravidade', canopy: 'Canopi / O2',
                covas: 'Estado COVAS IA', rebuy: 'Auditoria recompra', led: 'LED HUD'
              }
            }
          };

          let ws = null;
          let piUuid = '';
          let actionUuid = '';
          let hostLang = 'en';
          let activeLang = 'en';
          let settings = {};
          let catalog = {
            actions: [],
            macros: [],
            pipPresets: [],
            radioStations: [],
            commsPresets: [],
            covasPresets: [],
            iconKeys: ['pips', 'fuel', 'hull', 'gear', 'hardpoints', 'shields', 'heat', 'pad', 'scoop', 'lights', 'nv', 'faoff', 'silent', 'sco', 'exo', 'target', 'radio', 'sar', 'alerts', 'route', 'cargo', 'gravity', 'canopy', 'covas', 'rebuy', 'led'],
            actionsEnabled: false,
            language: ''
          };

          const elHeading = document.getElementById('actionHeading');
          const elRowActionType = document.getElementById('rowActionType');
          const elRowActionId = document.getElementById('rowActionId');
          const elRowLongPressType = document.getElementById('rowLongPressType');
          const elRowLongPressId = document.getElementById('rowLongPressId');
          const elRowLongPressMs = document.getElementById('rowLongPressMs');
          const elRowIconKey = document.getElementById('rowIconKey');
          const elRowCustomTitle = document.getElementById('rowCustomTitle');
          const elRowImageEncoding = document.getElementById('rowImageEncoding');
          const elRowDialMode = document.getElementById('rowDialMode');
          const elRowDialStep = document.getElementById('rowDialStep');
          const elActionType = document.getElementById('actionType');
          const elActionSearch = document.getElementById('actionSearch');
          const elActionId = document.getElementById('actionId');
          const elLongPressType = document.getElementById('longPressActionType');
          const elLongPressId = document.getElementById('longPressActionId');
          const elLongPressMs = document.getElementById('longPressMs');
          const elCustomTitle = document.getElementById('customTitle');
          const elIconKey = document.getElementById('iconKey');
          let lastAutoIcon = 'led';
          let iconManuallyChosen = false;
          const elIconPreview = document.getElementById('iconPreview');
          const elImageEncoding = document.getElementById('imageEncoding');
          const elDialMode = document.getElementById('dialMode');
          const elDialStep = document.getElementById('dialStep');
          const elBtnRefresh = document.getElementById('btnRefreshCatalog');
          const elBtnTest = document.getElementById('btnTestAction');
          const elStatus = document.getElementById('statusLine');

          function normLang(raw) {
            const code = String(raw || '').toLowerCase().slice(0, 2);
            return I18N[code] ? code : 'en';
          }

          function tr() {
            return I18N[activeLang] || I18N.en;
          }

          function setStatus(text) {
            elStatus.textContent = text;
          }

          function send(obj) {
            if (ws && ws.readyState === WebSocket.OPEN) {
              ws.send(JSON.stringify(obj));
            }
          }

          function defaultIconForAction() {
            return actionUuid === 'com.hudnopy.deck.monitor' ? 'fuel'
              : actionUuid === 'com.hudnopy.deck.alerts' ? 'alerts'
              : 'led';
          }

          function suggestIconForAction(actionType, actionId) {
            const t = String(actionType || 'bind').toLowerCase();
            const id = String(actionId || '').toLowerCase();
            if (t === 'pip_preset') return 'pips';
            if (t === 'radio_toggle' || t === 'radio_station') return 'radio';
            if (t === 'route_copy_next' || t === 'route_step') return 'route';
            if (t === 'covas_quick') return 'covas';
            if (t === 'alerts_dismiss') return 'alerts';
            if (t === 'bind') {
              if (id.includes('landinggear')) return 'gear';
              if (id.includes('hardpoint')) return 'hardpoints';
              if (id.includes('cargoscoop')) return 'scoop';
              if (id.includes('shiplights') || id.includes('headlight')) return 'lights';
              if (id.includes('nightvision')) return 'nv';
              if (id.includes('flightassist')) return 'faoff';
              if (id.includes('silentrunning')) return 'silent';
              if (id.includes('supercruise') || id.includes('hyperspace')) return 'sco';
              if (id.includes('target')) return 'target';
              if (id.includes('radio')) return 'radio';
              if (id.includes('pip') || id.includes('power')) return 'pips';
              if (id.includes('heat') || id.includes('heatsink')) return 'heat';
              if (id.includes('shield') || id.includes('cellbank')) return 'shields';
            }
            return 'led';
          }

          function maybeAutoSuggestIcon() {
            if (actionUuid !== 'com.hudnopy.deck.action') return;
            if (iconManuallyChosen && elIconKey.value !== lastAutoIcon) return;
            const suggested = suggestIconForAction(elActionType.value, elActionId.value || settings.actionId || '');
            lastAutoIcon = suggested;
            if (Array.from(elIconKey.options).some(o => o.value === suggested)) {
              elIconKey.value = suggested;
            }
          }

          function requestPreviewIcon() {
            const iconKey = actionUuid === 'com.hudnopy.deck.alerts'
              ? 'alerts'
              : (elIconKey.value || defaultIconForAction());
            send({
              event: 'sendToPlugin',
              action: actionUuid,
              context: piUuid,
              payload: {
                cmd: 'previewIcon',
                iconKey,
                imageEncoding: elImageEncoding.value || 'auto',
                customTitle: elCustomTitle.value || '',
                actionType: elActionType.value || 'bind',
                actionId: elActionId.value || settings.actionId || ''
              }
            });
          }

          function applyUiLanguage() {
            const t = tr();
            document.getElementById('lblActionType').textContent = t.actionType;
            document.getElementById('lblActionId').textContent = t.targetAction;
            document.getElementById('lblLongPressType').textContent = t.lpType;
            document.getElementById('lblLongPressId').textContent = t.lpTarget;
            document.getElementById('lblLongPressMs').textContent = t.lpMs;
            document.getElementById('lblCustomTitle').textContent = t.customTitle;
            elCustomTitle.placeholder = t.customTitlePh;
            document.getElementById('lblIconKey').textContent = t.liveSvg;
            document.getElementById('lblImageEncoding').textContent = t.imgEnc;
            document.getElementById('lblDialMode').textContent = t.dialMode;
            document.getElementById('lblDialStep').textContent = t.step;
            elActionSearch.placeholder = t.filterPh;
            elBtnRefresh.textContent = t.refresh;
            elBtnTest.textContent = t.test;

            const typeLabels = {
              none: t.lpNone, bind: t.tBind, pip_preset: t.tPip, radio_toggle: t.tRadioToggle,
              radio_station: t.tRadioStation, tts_stop: t.tTtsStop, route_copy_next: t.tRouteCopy,
              route_step: t.tRouteStep, comms_preset: t.tCommsPreset, covas_quick: t.tCovasQuick,
              flight_recorder_toggle: t.tRecorder, checklist_reset: t.tChecklistReset, audio_mute_toggle: t.tMuteToggle,
              alerts_dismiss: t.tAlerts, macro_cancel: t.tMacroCancel
            };
            Array.from(elActionType.options).forEach(o => { if (typeLabels[o.value]) o.textContent = typeLabels[o.value]; });
            Array.from(elLongPressType.options).forEach(o => { if (typeLabels[o.value]) o.textContent = typeLabels[o.value]; });
            const modeLabels = {
              radio_volume: t.mRadio, master_volume: t.mMaster, voice_volume: t.mVoice,
              radio_station_cycle: t.mStationCycle, route_step: t.mRouteStep, pip_cycle: t.mPip
            };
            Array.from(elDialMode.options).forEach(o => { if (modeLabels[o.value]) o.textContent = modeLabels[o.value]; });
            const encLabels = { auto: t.encAuto, utf8: t.encUtf8, base64: t.encB64, png: t.encPng };
            Array.from(elImageEncoding.options).forEach(o => { if (encLabels[o.value]) o.textContent = encLabels[o.value]; });
          }

          function saveSettings() {
            const parsedStep = parseInt(elDialStep.value, 10);
            const clampedStep = Number.isFinite(parsedStep) ? Math.max(1, Math.min(25, parsedStep)) : 5;
            elDialStep.value = String(clampedStep);
            const parsedLpMs = parseInt(elLongPressMs.value, 10);
            const clampedLpMs = Number.isFinite(parsedLpMs) ? Math.max(300, Math.min(3000, parsedLpMs)) : 600;
            elLongPressMs.value = String(clampedLpMs);
            const selectedActionId = elActionId.options.length > 0
              ? elActionId.value
              : (settings.actionId || '');
            const lpType = elLongPressType.value || 'none';
            const selectedLpId = lpType !== 'none' && elLongPressId.options.length > 0
              ? elLongPressId.value
              : (lpType === 'none' ? '' : (settings.longPressActionId || ''));
            settings = {
              actionType: elActionType.value || 'bind',
              actionId: selectedActionId,
              iconKey: elIconKey.value || defaultIconForAction(),
              customTitle: (elCustomTitle.value || '').trim(),
              imageEncoding: elImageEncoding.value || 'auto',
              dialMode: elDialMode.value || 'radio_volume',
              dialStep: clampedStep,
              longPressActionType: lpType === 'none' ? '' : lpType,
              longPressActionId: selectedLpId,
              longPressMs: clampedLpMs
            };
            send({
              event: 'setSettings',
              context: piUuid,
              payload: settings
            });
          }

          function fillSelectGrouped(selectEl, items, selectedValue, useGroups) {
            selectEl.textContent = '';
            const t = tr();
            if (useGroups && items.length > 0) {
              const groups = new Map();
              for (const item of items) {
                const cat = item.category || t.general;
                if (!groups.has(cat)) groups.set(cat, []);
                groups.get(cat).push(item);
              }
              for (const [cat, list] of groups.entries()) {
                const og = document.createElement('optgroup');
                og.label = cat;
                for (const item of list) {
                  const opt = document.createElement('option');
                  opt.value = item.id;
                  opt.textContent = item.label;
                  og.appendChild(opt);
                }
                selectEl.appendChild(og);
              }
            } else {
              for (const item of items) {
                const opt = document.createElement('option');
                opt.value = item.id;
                opt.textContent = item.label;
                selectEl.appendChild(opt);
              }
            }
            if (selectedValue) {
              if (!Array.from(selectEl.options).some(o => o.value === selectedValue)) {
                const savedOpt = document.createElement('option');
                savedOpt.value = selectedValue;
                savedOpt.textContent = selectedValue + t.savedSuffix;
                selectEl.appendChild(savedOpt);
              }
              selectEl.value = selectedValue;
            }
          }

          function getItemsForActionType(kind) {
            const t = tr();
            if (kind === 'bind') {
              return {
                useGroups: true,
                items: []
                  .concat(catalog.actions || [])
                  .concat((catalog.macros || []).map(m => ({ id: m.id, label: m.label, category: t.macros })))
              };
            }
            if (kind === 'pip_preset') {
              return { useGroups: false, items: catalog.pipPresets || [] };
            }
            if (kind === 'radio_station') {
              return { useGroups: false, items: catalog.radioStations || [] };
            }
            if (kind === 'comms_preset') {
              return { useGroups: false, items: catalog.commsPresets || [] };
            }
            if (kind === 'covas_quick') {
              return { useGroups: false, items: catalog.covasPresets || [] };
            }
            if (kind === 'route_step') {
              return { useGroups: false, items: [{ id: 'next', label: t.routeNext }, { id: 'prev', label: t.routePrev }] };
            }
            if (kind === 'audio_mute_toggle') {
              return { useGroups: false, items: [{ id: 'master', label: t.chMaster }, { id: 'voice', label: t.chVoice }] };
            }
            return { useGroups: false, items: [] };
          }

          function populateActionIds(preferredValue) {
            const data = getItemsForActionType(elActionType.value);
            const rawItems = data.items;
            const useGroups = data.useGroups;
            const q = String(elActionSearch.value || '').trim().toLowerCase();
            const filtered = q
              ? rawItems.filter(it => (it.label || '').toLowerCase().includes(q) || (it.id || '').toLowerCase().includes(q) || (it.category || '').toLowerCase().includes(q))
              : rawItems;
            const hasSaved = !!preferredValue;
            const hideRow = actionUuid !== 'com.hudnopy.deck.action' || (rawItems.length === 0 && !hasSaved);
            elRowActionId.classList.toggle('hidden', hideRow);
            elActionSearch.classList.toggle('hidden', hideRow || rawItems.length < 8);
            fillSelectGrouped(elActionId, filtered, preferredValue || '', useGroups);
          }

          function populateLongPressIds(preferredValue) {
            const lpType = elLongPressType.value || 'none';
            const supportsLp = actionUuid === 'com.hudnopy.deck.action' || actionUuid === 'com.hudnopy.deck.dial';
            const showLp = supportsLp && lpType !== 'none';
            const data = showLp ? getItemsForActionType(lpType) : { useGroups: false, items: [] };
            const hideIdRow = !showLp || (data.items.length === 0 && !preferredValue);
            elRowLongPressId.classList.toggle('hidden', hideIdRow);
            elRowLongPressMs.classList.toggle('hidden', !showLp);
            fillSelectGrouped(elLongPressId, data.items, preferredValue || '', data.useGroups);
          }

          function populateIcons(preferredIcon) {
            const t = tr();
            const fallback = defaultIconForAction();
            const icons = (catalog.iconKeys || []).map(k => ({ id: k, label: (t.icons && t.icons[k]) || k.toUpperCase() }));
            fillSelectGrouped(elIconKey, icons, preferredIcon || fallback, false);
          }

          function updateVisibility(rebuildActionIds) {
            const t = tr();
            const isAction = actionUuid === 'com.hudnopy.deck.action';
            const isMonitor = actionUuid === 'com.hudnopy.deck.monitor';
            const isDial = actionUuid === 'com.hudnopy.deck.dial';
            const isAlerts = actionUuid === 'com.hudnopy.deck.alerts';

            elHeading.textContent = isAction ? t.headingAction
              : isMonitor ? t.headingMonitor
              : isDial ? t.headingDial
              : isAlerts ? t.headingAlerts
              : 'HUDnopy';

            elRowActionType.classList.toggle('hidden', !isAction);
            elRowLongPressType.classList.toggle('hidden', !(isAction || isDial));
            elRowCustomTitle.classList.toggle('hidden', !(isAction || isMonitor));
            elRowIconKey.classList.toggle('hidden', !(isAction || isMonitor));
            elRowImageEncoding.classList.toggle('hidden', !(isAction || isMonitor || isAlerts || isDial));
            elRowDialMode.classList.toggle('hidden', !isDial);
            elRowDialStep.classList.toggle('hidden', !(isDial && (elDialMode.value === 'radio_volume' || elDialMode.value === 'master_volume' || elDialMode.value === 'voice_volume')));
            elBtnTest.classList.toggle('hidden', isMonitor);
            if (rebuildActionIds) {
              populateActionIds(settings.actionId || '');
              populateLongPressIds(settings.longPressActionId || '');
            } else {
              const hideActionId = !isAction || elActionId.options.length === 0;
              elRowActionId.classList.toggle('hidden', hideActionId);
              populateLongPressIds(elLongPressId.value || settings.longPressActionId || '');
            }
          }

          function applySettings(s) {
            settings = s || {};
            const wantType = settings.actionType || 'bind';
            elActionType.value = Array.from(elActionType.options).some(o => o.value === wantType) ? wantType : 'bind';
            const wantLpType = settings.longPressActionType || 'none';
            elLongPressType.value = Array.from(elLongPressType.options).some(o => o.value === wantLpType) ? wantLpType : 'none';
            const parsedLpMs = parseInt(settings.longPressMs, 10);
            elLongPressMs.value = String(Number.isFinite(parsedLpMs) ? Math.max(300, Math.min(3000, parsedLpMs)) : 600);
            const wantEnc = settings.imageEncoding || 'auto';
            elImageEncoding.value = Array.from(elImageEncoding.options).some(o => o.value === wantEnc) ? wantEnc : 'auto';
            const wantMode = settings.dialMode || 'radio_volume';
            elDialMode.value = Array.from(elDialMode.options).some(o => o.value === wantMode) ? wantMode : 'radio_volume';
            const parsedStep = parseInt(settings.dialStep, 10);
            elDialStep.value = String(Number.isFinite(parsedStep) ? Math.max(1, Math.min(25, parsedStep)) : 5);
            elCustomTitle.value = settings.customTitle || '';
            iconManuallyChosen = !!settings.iconKey && settings.iconKey !== 'led';
            lastAutoIcon = suggestIconForAction(elActionType.value, settings.actionId || '');
            populateIcons(settings.iconKey || defaultIconForAction());
            updateVisibility(true);
            requestPreviewIcon();
          }

          elActionType.addEventListener('change', () => {
            settings.actionId = '';
            elActionSearch.value = '';
            updateVisibility(true);
            maybeAutoSuggestIcon();
            saveSettings();
            requestPreviewIcon();
          });
          elActionId.addEventListener('change', () => {
            maybeAutoSuggestIcon();
            saveSettings();
            requestPreviewIcon();
          });
          elCustomTitle.addEventListener('input', () => {
            requestPreviewIcon();
          });
          elCustomTitle.addEventListener('change', () => {
            saveSettings();
            requestPreviewIcon();
          });
          elLongPressType.addEventListener('change', () => {
            settings.longPressActionId = '';
            populateLongPressIds('');
            saveSettings();
          });
          elActionSearch.addEventListener('input', () => {
            populateActionIds(elActionId.value || settings.actionId || '');
          });
          elDialMode.addEventListener('change', () => {
            updateVisibility(false);
            saveSettings();
          });
          elIconKey.addEventListener('change', () => {
            iconManuallyChosen = true;
            saveSettings();
            requestPreviewIcon();
          });
          elImageEncoding.addEventListener('change', () => {
            saveSettings();
            requestPreviewIcon();
          });
          [elLongPressId, elLongPressMs, elDialStep].forEach(el => {
            el.addEventListener('change', () => {
              saveSettings();
            });
          });
          elBtnRefresh.addEventListener('click', () => {
            setStatus(tr().connecting);
            send({
              event: 'sendToPlugin',
              action: actionUuid,
              context: piUuid,
              payload: { cmd: 'getCatalog' }
            });
          });
          elBtnTest.addEventListener('click', () => {
            let testType = elActionType.value || 'bind';
            let testId = elActionId.value || settings.actionId || '';
            if (actionUuid === 'com.hudnopy.deck.alerts') {
              testType = 'alerts_dismiss';
              testId = '';
            } else if (actionUuid === 'com.hudnopy.deck.dial') {
              const dm = elDialMode.value;
              if (dm === 'pip_cycle') { testType = 'pip_preset'; testId = 'balanced'; }
              else if (dm === 'master_volume') { testType = 'audio_mute_toggle'; testId = 'master'; }
              else if (dm === 'voice_volume') { testType = 'audio_mute_toggle'; testId = 'voice'; }
              else if (dm === 'route_step') { testType = 'route_copy_next'; testId = ''; }
              else { testType = 'radio_toggle'; testId = ''; }
            }
            send({
              event: 'sendToPlugin',
              action: actionUuid,
              context: piUuid,
              payload: {
                cmd: 'testAction',
                actionType: testType,
                actionId: testId
              }
            });
          });

          window.connectElgatoStreamDeckSocket = function (inPort, inPropertyInspectorUUID, inRegisterEvent, inInfo, inActionInfo) {
            piUuid = inPropertyInspectorUUID;
            try {
              const hostObj = JSON.parse(inInfo || '{}');
              hostLang = normLang(hostObj && hostObj.application && hostObj.application.language);
              activeLang = hostLang;
            } catch (_) { }
            applyUiLanguage();

            try {
              const info = JSON.parse(inActionInfo || '{}');
              actionUuid = info.action || '';
              applySettings((info.payload && info.payload.settings) || {});
            } catch (_) {
              updateVisibility(true);
            }

            ws = new WebSocket('ws://127.0.0.1:' + inPort);
            ws.addEventListener('open', () => {
              send({ event: inRegisterEvent, uuid: piUuid });
              send({
                event: 'sendToPlugin',
                action: actionUuid,
                context: piUuid,
                payload: { cmd: 'getCatalog' }
              });
              requestPreviewIcon();
            });

            ws.addEventListener('close', () => {
              setStatus(tr().disconnected);
            });
            ws.addEventListener('error', () => {
              setStatus(tr().wsErr);
            });
            ws.addEventListener('message', evt => {
              let msg = null;
              try { msg = JSON.parse(evt.data); } catch (_) { return; }
              if (!msg || !msg.event) return;
              if (msg.event === 'didReceiveSettings') {
                applySettings((msg.payload && msg.payload.settings) || {});
              } else if (msg.event === 'sendToPropertyInspector' && msg.payload) {
                if (msg.payload.previewSvg && elIconPreview) {
                  elIconPreview.src = msg.payload.previewSvg;
                }
                if (typeof msg.payload.testOk === 'boolean') {
                  const t = tr();
                  setStatus((msg.payload.testOk ? '✓ ' + t.testOk : '⚠ ' + t.testFail) + (msg.payload.testMessage ? ' · ' + msg.payload.testMessage : ''));
                }
                if (msg.payload.catalog) {
                  const hadSavedActionId = !!settings.actionId;
                  catalog = msg.payload.catalog;
                  if (catalog.language) {
                    activeLang = normLang(catalog.language);
                    applyUiLanguage();
                  }
                  populateIcons(settings.iconKey || defaultIconForAction());
                  updateVisibility(true);
                  requestPreviewIcon();
                  if (actionUuid === 'com.hudnopy.deck.action' && !hadSavedActionId && elActionId.value) {
                    saveSettings();
                  }
                  setStatus(catalog.actionsEnabled ? tr().connectedRw : tr().connectedRo);
                } else if (msg.payload.error) {
                  setStatus('Bridge: ' + msg.payload.error);
                }
              }
            });
          };
        })();
        """;
}
