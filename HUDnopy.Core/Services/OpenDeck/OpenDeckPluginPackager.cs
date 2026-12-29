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
                if (HasReparsePointInPath(parentDir) || JournalEventHelpers.IsReparsePointPath(targetPath))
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
        if (HasReparsePointInPath(openDeckDir))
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

        if (HasReparsePointInPath(fullTargetDir))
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
                WriteFileAtomically(fullAsset, iconBytes, executable: false, restrictOwnerOnly: false);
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

        if (HasReparsePointInPath(parentDir) || JournalEventHelpers.IsReparsePointPath(fullZipPath))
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
                    stream.Write(iconBytes);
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

    private static bool HasReparsePointInPath(string path)
    {
        string? current = path;
        for (int depth = 0; depth < 128 && !string.IsNullOrWhiteSpace(current); depth++)
        {
            if (JournalEventHelpers.IsReparsePointPath(current))
                return true;
            string? next = Path.GetDirectoryName(current);
            if (string.Equals(next, current, StringComparison.Ordinal))
                break;
            current = next;
        }
        return false;
    }

    private static byte[] LoadPluginIconPngBytes(string? appBaseDir)
    {
        string root = string.IsNullOrWhiteSpace(appBaseDir) ? AppDomain.CurrentDomain.BaseDirectory : appBaseDir;
        string webIcon = Path.Combine(root, "Web", "icon-192.png");
        if (File.Exists(webIcon) && !HasReparsePointInPath(webIcon))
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
              "Tooltip": "Trigger an Elite Dangerous bind, macro, PIP preset, or radio action with optional live SVG feedback.",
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
              "Tooltip": "Rotate to adjust Cockpit Radio volume or cycle PIP presets; press to toggle or reset.",
              "Icon": "assets/dial",
              "Controllers": ["Encoder"],
              "Encoder": {
                "layout": "$B1",
                "TriggerDescription": {
                  "Rotate": "Adjust Radio Volume / Cycle PIPs",
                  "Push": "Toggle Radio / Balanced PIPs",
                  "Touch": "Toggle Radio / Balanced PIPs"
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
              <label for="actionType">Action Type</label>
              <select id="actionType">
                <option value="bind">Game Bind / Deck Action</option>
                <option value="pip_preset">PIP Preset</option>
                <option value="radio_toggle">Radio Toggle</option>
                <option value="radio_station">Radio Station</option>
                <option value="alerts_dismiss">Dismiss Alerts</option>
                <option value="macro_cancel">Cancel Active Macro</option>
              </select>
            </div>

            <div class="sdpi-item" id="rowActionId">
              <label for="actionId">Target Action / Preset</label>
              <select id="actionId"></select>
            </div>

            <div class="sdpi-item" id="rowIconKey">
              <label for="iconKey">Live SVG Tile</label>
              <select id="iconKey"></select>
            </div>

            <div class="sdpi-item" id="rowDialMode">
              <label for="dialMode">Dial Mode</label>
              <select id="dialMode">
                <option value="radio_volume">Radio Volume</option>
                <option value="pip_cycle">Cycle PIP Presets</option>
              </select>
            </div>

            <div class="sdpi-item" id="rowDialStep">
              <label for="dialStep">Step (%)</label>
              <input id="dialStep" type="number" min="1" max="25" value="5" />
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
        .sdpi-item.hidden { display: none; }
        label { color: #94a3b8; font-size: 11px; }
        select, input {
          width: 100%;
          min-height: 32px;
          padding: 4px 8px;
          background: #0b1018;
          color: #f8fafc;
          border: 1px solid #334155;
          border-radius: 4px;
        }
        #statusLine {
          color: #64748b;
          font-size: 11px;
          margin-top: 8px;
        }
        """;

    private static string BuildInspectorJs() => """
        (function () {
          'use strict';

          let ws = null;
          let piUuid = '';
          let actionUuid = '';
          let settings = {};
          let catalog = {
            actions: [],
            macros: [],
            pipPresets: [],
            radioStations: [],
            iconKeys: ['pips', 'fuel', 'hull', 'gear', 'hardpoints', 'shields', 'heat', 'pad', 'scoop', 'lights', 'nv', 'faoff', 'silent', 'sco', 'exo', 'target', 'radio', 'sar', 'alerts', 'led'],
            actionsEnabled: false
          };

          const elHeading = document.getElementById('actionHeading');
          const elRowActionType = document.getElementById('rowActionType');
          const elRowActionId = document.getElementById('rowActionId');
          const elRowIconKey = document.getElementById('rowIconKey');
          const elRowDialMode = document.getElementById('rowDialMode');
          const elRowDialStep = document.getElementById('rowDialStep');
          const elActionType = document.getElementById('actionType');
          const elActionId = document.getElementById('actionId');
          const elIconKey = document.getElementById('iconKey');
          const elDialMode = document.getElementById('dialMode');
          const elDialStep = document.getElementById('dialStep');
          const elStatus = document.getElementById('statusLine');

          function setStatus(text) {
            elStatus.textContent = text;
          }

          function send(obj) {
            if (ws && ws.readyState === WebSocket.OPEN) {
              ws.send(JSON.stringify(obj));
            }
          }

          function defaultIconForAction() {
            return actionUuid === 'com.hudnopy.deck.monitor' ? 'fuel' : 'led';
          }

          function saveSettings() {
            const parsedStep = parseInt(elDialStep.value, 10);
            const clampedStep = Number.isFinite(parsedStep) ? Math.max(1, Math.min(25, parsedStep)) : 5;
            elDialStep.value = String(clampedStep);
            const selectedActionId = elActionId.options.length > 0
              ? elActionId.value
              : (settings.actionId || '');
            settings = {
              actionType: elActionType.value || 'bind',
              actionId: selectedActionId,
              iconKey: elIconKey.value || defaultIconForAction(),
              dialMode: elDialMode.value || 'radio_volume',
              dialStep: clampedStep
            };
            send({
              event: 'setSettings',
              context: piUuid,
              payload: settings
            });
          }

          function fillSelect(selectEl, items, selectedValue) {
            selectEl.textContent = '';
            for (const item of items) {
              const opt = document.createElement('option');
              opt.value = item.id;
              opt.textContent = item.label;
              selectEl.appendChild(opt);
            }
            if (selectedValue) {
              if (!Array.from(selectEl.options).some(o => o.value === selectedValue)) {
                const savedOpt = document.createElement('option');
                savedOpt.value = selectedValue;
                savedOpt.textContent = selectedValue + ' (saved)';
                selectEl.appendChild(savedOpt);
              }
              selectEl.value = selectedValue;
            }
          }

          function populateActionIds(preferredValue) {
            const kind = elActionType.value;
            let items = [];
            if (kind === 'bind') {
              items = []
                .concat(catalog.actions || [])
                .concat((catalog.macros || []).map(m => ({ id: m.id, label: '[Macro] ' + m.label })));
            } else if (kind === 'pip_preset') {
              items = catalog.pipPresets || [];
            } else if (kind === 'radio_station') {
              items = catalog.radioStations || [];
            }
            const hasSaved = !!preferredValue;
            const hideRow = actionUuid !== 'com.hudnopy.deck.action' || (items.length === 0 && !hasSaved);
            elRowActionId.classList.toggle('hidden', hideRow);
            fillSelect(elActionId, items, preferredValue || '');
          }

          function populateIcons(preferredIcon) {
            const fallback = defaultIconForAction();
            const icons = (catalog.iconKeys || []).map(k => ({ id: k, label: k.toUpperCase() }));
            fillSelect(elIconKey, icons, preferredIcon || fallback);
          }

          function updateVisibility(rebuildActionIds) {
            const isAction = actionUuid === 'com.hudnopy.deck.action';
            const isMonitor = actionUuid === 'com.hudnopy.deck.monitor';
            const isDial = actionUuid === 'com.hudnopy.deck.dial';
            const isAlerts = actionUuid === 'com.hudnopy.deck.alerts';

            elHeading.textContent = isAction ? 'HUDnopy Cockpit Action'
              : isMonitor ? 'HUDnopy Telemetry Monitor'
              : isDial ? 'HUDnopy Cockpit Dial'
              : isAlerts ? 'HUDnopy Alerts Panel'
              : 'HUDnopy';

            elRowActionType.classList.toggle('hidden', !isAction);
            elRowIconKey.classList.toggle('hidden', !(isAction || isMonitor));
            elRowDialMode.classList.toggle('hidden', !isDial);
            elRowDialStep.classList.toggle('hidden', !(isDial && elDialMode.value === 'radio_volume'));
            if (rebuildActionIds) {
              populateActionIds(settings.actionId || '');
            } else {
              const hideActionId = !isAction || elActionId.options.length === 0;
              elRowActionId.classList.toggle('hidden', hideActionId);
            }
          }

          function applySettings(s) {
            settings = s || {};
            const wantType = settings.actionType || 'bind';
            elActionType.value = Array.from(elActionType.options).some(o => o.value === wantType) ? wantType : 'bind';
            const wantMode = settings.dialMode || 'radio_volume';
            elDialMode.value = Array.from(elDialMode.options).some(o => o.value === wantMode) ? wantMode : 'radio_volume';
            const parsedStep = parseInt(settings.dialStep, 10);
            elDialStep.value = String(Number.isFinite(parsedStep) ? Math.max(1, Math.min(25, parsedStep)) : 5);
            populateIcons(settings.iconKey || defaultIconForAction());
            updateVisibility(true);
          }

          elActionType.addEventListener('change', () => {
            settings.actionId = '';
            updateVisibility(true);
            saveSettings();
          });
          elDialMode.addEventListener('change', () => {
            updateVisibility(false);
            saveSettings();
          });
          [elActionId, elIconKey, elDialStep].forEach(el => {
            el.addEventListener('change', () => {
              saveSettings();
            });
          });

          window.connectElgatoStreamDeckSocket = function (inPort, inPropertyInspectorUUID, inRegisterEvent, _inInfo, inActionInfo) {
            piUuid = inPropertyInspectorUUID;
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
            });

            ws.addEventListener('close', () => {
              setStatus('Disconnected from host.');
            });
            ws.addEventListener('error', () => {
              setStatus('WebSocket error connecting to host.');
            });
            ws.addEventListener('message', evt => {
              let msg = null;
              try { msg = JSON.parse(evt.data); } catch (_) { return; }
              if (!msg || !msg.event) return;
              if (msg.event === 'didReceiveSettings') {
                applySettings((msg.payload && msg.payload.settings) || {});
              } else if (msg.event === 'sendToPropertyInspector' && msg.payload) {
                if (msg.payload.catalog) {
                  const hadSavedActionId = !!settings.actionId;
                  catalog = msg.payload.catalog;
                  populateIcons(settings.iconKey || defaultIconForAction());
                  updateVisibility(true);
                  if (actionUuid === 'com.hudnopy.deck.action' && !hadSavedActionId && elActionId.value) {
                    saveSettings();
                  }
                  setStatus(catalog.actionsEnabled
                    ? 'Connected · Actions enabled'
                    : 'Connected · Read-only (enable Hardware Actions in HUDnopy Settings)');
                } else if (msg.payload.error) {
                  setStatus('Bridge: ' + msg.payload.error);
                }
              }
            });
          };
        })();
        """;
}
