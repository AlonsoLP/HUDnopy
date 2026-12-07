// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/ProfileBundleService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Portable ZIP profile bundle exporter/importer preserving local
//              DPAPI secrets and enforcing Zip-Slip and size bounds.
// -----------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace HUDnopy.Services;

/// <summary>
/// Exports and imports portable HUDnopy configuration bundles (<c>.zip</c>) across PCs
/// without exposing local DPAPI secrets and without overwriting destination secrets.
/// </summary>
public static class ProfileBundleService
{
    public const int MaxBundleEntries = 100;
    public const long MaxTotalUncompressedBytes = 25L * 1024 * 1024;
    public const long MaxSingleFileBytes = 20L * 1024 * 1024;
    public const long MaxPluginFileBytes = 256L * 1024;

    private static readonly string[] CompanionFiles =
    [
        "commander-logbook.json",
        "tactical-encounters.json",
        "session-ledger.json"
    ];

    public static string DefaultAppDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HUDnopy");

    public static (bool Success, string Message, int IncludedFiles) ExportBundleZip(
        string destinationZipPath,
        ConfigService configService,
        string? appDataDir = null)
    {
        ArgumentNullException.ThrowIfNull(configService);
        if (string.IsNullOrWhiteSpace(destinationZipPath))
            return (false, "Destination ZIP path is required.", 0);

        string dataRoot = string.IsNullOrWhiteSpace(appDataDir) ? DefaultAppDataDir : appDataDir;
        string? outDir = Path.GetDirectoryName(destinationZipPath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        string tempZip = $"{destinationZipPath}.{Guid.NewGuid():N}.tmp";
        int fileCount = 0;

        try
        {
            using (var archive = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                string portableJson = configService.SerializePortableConfigJson();
                WriteUtf8Entry(archive, "config.portable.json", portableJson);
                fileCount++;

                var includedCompanions = new List<string>();
                foreach (string companion in CompanionFiles)
                {
                    string src = Path.Combine(dataRoot, companion);
                    if (!File.Exists(src))
                        continue;
                    var info = new FileInfo(src);
                    if (info.Length > MaxSingleFileBytes)
                        continue;

                    WriteUtf8Entry(archive, companion, File.ReadAllText(src, Encoding.UTF8));
                    includedCompanions.Add(companion);
                    fileCount++;
                }

                string pluginsDir = Path.Combine(dataRoot, "Plugins");
                int pluginCount = 0;
                if (Directory.Exists(pluginsDir))
                {
                    foreach (string pluginFile in Directory.GetFiles(pluginsDir, "*.plugin.json").Take(50))
                    {
                        var info = new FileInfo(pluginFile);
                        if (info.Length > MaxPluginFileBytes)
                            continue;
                        string safeName = Path.GetFileName(pluginFile);
                        WriteUtf8Entry(archive, $"Plugins/{safeName}", File.ReadAllText(pluginFile, Encoding.UTF8));
                        pluginCount++;
                        fileCount++;
                    }
                }

                string manifestJson = JsonSerializer.Serialize(new
                {
                    format = "hudnopy-profile-bundle",
                    version = 1,
                    appVersion = HttpClientHeaderDefaults.ProductVersion,
                    exportedAtUtc = DateTimeOffset.UtcNow,
                    secretsIncluded = false,
                    companions = includedCompanions,
                    pluginFiles = pluginCount
                }, HttpClientHeaderDefaults.IndentedJsonOptions);
                WriteUtf8Entry(archive, "bundle-manifest.json", manifestJson);
                fileCount++;
            }

            File.Move(tempZip, destinationZipPath, overwrite: true);
            return (true, $"Exported portable profile bundle ({fileCount} files, secrets stripped).", fileCount);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or JsonException)
        {
            return (false, $"Bundle export failed: {ex.Message}", 0);
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }
    }

    public static (bool Success, string Message, int ImportedFiles) ImportBundleZip(
        string sourceZipPath,
        ConfigService configService,
        string? appDataDir = null)
    {
        ArgumentNullException.ThrowIfNull(configService);
        if (string.IsNullOrWhiteSpace(sourceZipPath) || !File.Exists(sourceZipPath))
            return (false, "Bundle file not found.", 0);

        string dataRoot = string.IsNullOrWhiteSpace(appDataDir) ? DefaultAppDataDir : appDataDir;
        string fullDataRoot = Path.GetFullPath(dataRoot);
        string dataRootPrefix = Path.TrimEndingDirectorySeparator(fullDataRoot) + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(fullDataRoot);

        try
        {
            using var archive = ZipFile.OpenRead(sourceZipPath);
            if (archive.Entries.Count == 0 || archive.Entries.Count > MaxBundleEntries)
                return (false, $"Invalid bundle entry count ({archive.Entries.Count}).", 0);

            long totalBytes = 0;
            string? configJson = null;
            var companionPayloads = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var pluginPayloads = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                    continue; // directory entry

                string relPath = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (relPath.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(relPath))
                    return (false, $"Rejected unsafe archive path: {entry.FullName}", 0);

                if (relPath.Equals("bundle-manifest.json", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool isConfig = relPath.Equals("config.portable.json", StringComparison.OrdinalIgnoreCase);
                bool isCompanion = !isConfig && CompanionFiles.Contains(relPath, StringComparer.OrdinalIgnoreCase);
                bool isPlugin = !isConfig && !isCompanion &&
                                relPath.StartsWith("Plugins/", StringComparison.OrdinalIgnoreCase) &&
                                relPath.EndsWith(".plugin.json", StringComparison.OrdinalIgnoreCase);

                if (!isConfig && !isCompanion && !isPlugin)
                    continue;

                string? pluginFileName = null;
                if (isPlugin)
                {
                    pluginFileName = Path.GetFileName(relPath);
                    if (!string.Equals("Plugins/" + pluginFileName, relPath, StringComparison.OrdinalIgnoreCase) ||
                        pluginFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    {
                        return (false, $"Rejected invalid plugin entry name: {relPath}", 0);
                    }
                }

                long limit = isPlugin ? MaxPluginFileBytes : MaxSingleFileBytes;
                string content = ReadBoundedEntryUtf8(entry, limit, ref totalBytes);

                if (isConfig)
                {
                    configJson = content;
                }
                else if (isCompanion)
                {
                    // Verify JSON syntax before touching local data
                    using var doc = JsonDocument.Parse(content);
                    companionPayloads[relPath] = content;
                }
                else if (isPlugin && pluginFileName is not null)
                {
                    using var doc = JsonDocument.Parse(content);
                    pluginPayloads[pluginFileName] = content;
                }
            }

            if (string.IsNullOrWhiteSpace(configJson))
                return (false, "Bundle does not contain config.portable.json.", 0);

            if (!configService.ApplyPortableConfigJson(configJson, out string applyMsg))
                return (false, applyMsg, 0);

            int imported = 1;
            foreach (var (name, content) in companionPayloads)
            {
                string target = Path.GetFullPath(Path.Combine(fullDataRoot, name));
                if (!target.StartsWith(dataRootPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                JournalEventHelpers.AtomicWriteUtf8File(target, content);
                imported++;
            }

            if (pluginPayloads.Count > 0)
            {
                string pluginsRoot = Path.GetFullPath(Path.Combine(fullDataRoot, "Plugins"));
                string pluginsPrefix = Path.TrimEndingDirectorySeparator(pluginsRoot) + Path.DirectorySeparatorChar;
                if (pluginsRoot.StartsWith(dataRootPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(pluginsRoot);
                    foreach (var (name, content) in pluginPayloads)
                    {
                        string target = Path.GetFullPath(Path.Combine(pluginsRoot, name));
                        if (!target.StartsWith(pluginsPrefix, StringComparison.OrdinalIgnoreCase))
                            continue;
                        JournalEventHelpers.AtomicWriteUtf8File(target, content);
                        imported++;
                    }
                }
            }

            return (true, $"Imported portable profile ({imported} files). Local API secrets preserved.", imported);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        {
            return (false, $"Bundle import failed: {ex.Message}", 0);
        }
    }

    private static string ReadBoundedEntryUtf8(ZipArchiveEntry entry, long maxFileBytes, ref long totalRunningBytes)
    {
        if (entry.Length > maxFileBytes)
            throw new InvalidDataException($"Archive entry '{entry.FullName}' exceeds size limit.");

        using var stream = entry.Open();
        using var ms = new MemoryStream();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            long entryRead = 0;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                entryRead += read;
                totalRunningBytes += read;
                if (entryRead > maxFileBytes || totalRunningBytes > MaxTotalUncompressedBytes)
                    throw new InvalidDataException("Archive uncompressed content exceeds safety size limit.");
                ms.Write(buffer, 0, read);
            }
            return ms.TryGetBuffer(out ArraySegment<byte> seg)
                ? Encoding.UTF8.GetString(seg.AsSpan())
                : Encoding.UTF8.GetString(ms.ToArray());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void WriteUtf8Entry(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }
}
