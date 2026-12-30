// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Infrastructure/ProfileBundleService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Portable ZIP profile bundle exporter/importer preserving local
//              DPAPI secrets and enforcing Zip-Slip and size bounds.
// -----------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using HUDnopy.Localization;
using HUDnopy.Storage.Repositories;
using Microsoft.Data.Sqlite;

namespace HUDnopy.Services;

/// <summary>
/// Exports and imports portable HUDnopy configuration bundles (<c>.zip</c>) across PCs
/// without exposing local DPAPI secrets and without overwriting destination secrets.
/// </summary>
public static class ProfileBundleService
{
    private static string Loc(ConfigService configService, string key)
    {
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = configService.Current.InterfaceLanguage;
        return SettingsTranslations.ForLanguage(lang)[key];
    }

    private static string LocFmt(ConfigService configService, string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, Loc(configService, key), args);

    public const int MaxBundleEntries = 100;
    public const long MaxTotalUncompressedBytes = 25L * 1024 * 1024;
    public const long MaxSingleFileBytes = 20L * 1024 * 1024;
    public const long MaxPluginFileBytes = 256L * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly string[] CompanionFiles =
    [
        "commander-logbook.json",
        "tactical-encounters.json",
        "session-ledger.json"
    ];

    public static string DefaultAppDataDir =>
        HttpClientHeaderDefaults.RoamingDataDirectory;

    public static (bool Success, string Message, int IncludedFiles) ExportBundleZip(
        string destinationZipPath,
        ConfigService configService,
        string? appDataDir = null,
        string? localDataDir = null)
    {
        ArgumentNullException.ThrowIfNull(configService);
        if (string.IsNullOrWhiteSpace(destinationZipPath))
            return (false, Loc(configService, "bundleDestPathRequiredMsg"), 0);

        string dataRoot = string.IsNullOrWhiteSpace(appDataDir) ? DefaultAppDataDir : appDataDir;
        string logbookDir = !string.IsNullOrWhiteSpace(localDataDir)
            ? Path.Combine(localDataDir, "Logbook")
            : string.IsNullOrWhiteSpace(appDataDir)
                ? HttpClientHeaderDefaults.GetLocalDataPath("Logbook")
                : Path.Combine(dataRoot, "Logbook");
        if (JournalEventHelpers.HasReparsePointInPath(destinationZipPath))
            return (false, Loc(configService, "bundleExportSymlinkBlockedMsg"), 0);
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
                string historyDbPath = Path.Combine(dataRoot, CommanderHistoryDatabase.DatabaseFileName);
                CommanderHistoryDatabase? historyDb = null;
                try
                {
                    var historyDbInfo = new FileInfo(historyDbPath);
                    if (historyDbInfo.Exists &&
                        !JournalEventHelpers.HasReparsePointInPath(historyDbPath) &&
                        historyDbInfo.Length <= MaxSingleFileBytes)
                    {
                        historyDb = new CommanderHistoryDatabase(historyDbPath, readOnly: true);
                    }
                }
                catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    AppDiagnosticsLogger.Warn("ProfileBundle", $"Skipping unreadable SQLite history DB during export: {ex.Message}");
                }

                using (historyDb)
                {
                    foreach (string companion in CompanionFiles)
                    {
                        string src = Path.Combine(dataRoot, companion);
                        if (File.Exists(src))
                        {
                            var info = new FileInfo(src);
                            if (JournalEventHelpers.HasReparsePointInPath(src) || info.Length > MaxSingleFileBytes)
                                continue;

                            WriteUtf8Entry(archive, companion, File.ReadAllText(src, Encoding.UTF8));
                            includedCompanions.Add(companion);
                            fileCount++;
                            continue;
                        }

                        if (historyDb is null)
                            continue;

                        string? exportedJson = null;
                        try
                        {
                            if (string.Equals(companion, TacticalEncounterService.LegacyFileName, StringComparison.OrdinalIgnoreCase))
                            {
                                var encounters = new TacticalEncounterRepository(historyDb).LoadAll(TacticalEncounterService.MaxEntries);
                                if (encounters.Count > 0)
                                    exportedJson = JsonSerializer.Serialize(encounters, HttpClientHeaderDefaults.IndentedJsonOptions);
                            }
                            else if (string.Equals(companion, SessionLedgerService.LegacyFileName, StringComparison.OrdinalIgnoreCase))
                            {
                                var sessions = new SessionLedgerRepository(historyDb).LoadHistory();
                                if (sessions.Count > 0)
                                    exportedJson = JsonSerializer.Serialize(sessions, HttpClientHeaderDefaults.IndentedJsonOptions);
                            }
                        }
                        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or JsonException)
                        {
                            AppDiagnosticsLogger.Warn("ProfileBundle", $"Skipping companion '{companion}' during export: {ex.Message}");
                            continue;
                        }

                        if (exportedJson is not null && Encoding.UTF8.GetByteCount(exportedJson) <= MaxSingleFileBytes)
                        {
                            WriteUtf8Entry(archive, companion, exportedJson);
                            includedCompanions.Add(companion);
                            fileCount++;
                        }
                    }
                }

                string logbookFile = Path.Combine(logbookDir, "logbook-entries.json");
                if (Directory.Exists(logbookDir) &&
                    !JournalEventHelpers.HasReparsePointInPath(logbookDir) &&
                    File.Exists(logbookFile))
                {
                    var logbookInfo = new FileInfo(logbookFile);
                    if (!JournalEventHelpers.HasReparsePointInPath(logbookFile) && logbookInfo.Length <= MaxSingleFileBytes)
                    {
                        WriteUtf8Entry(archive, "Logbook/logbook-entries.json", File.ReadAllText(logbookFile, Encoding.UTF8));
                        includedCompanions.Add("Logbook/logbook-entries.json");
                        fileCount++;
                    }
                }

                string pluginsDir = Path.Combine(dataRoot, "Plugins");
                int pluginCount = 0;
                if (Directory.Exists(pluginsDir) &&
                    !JournalEventHelpers.HasReparsePointInPath(pluginsDir))
                {
                    foreach (string pluginFile in Directory.GetFiles(pluginsDir, "*.plugin.json").Take(50))
                    {
                        var info = new FileInfo(pluginFile);
                        if (JournalEventHelpers.HasReparsePointInPath(pluginFile) || info.Length > MaxPluginFileBytes)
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
            return (true, LocFmt(configService, "bundleExportSuccessFmt", fileCount), fileCount);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or JsonException or SqliteException)
        {
            return (false, LocFmt(configService, "bundleExportFailedFmt", AppDiagnosticsLogger.SanitizeText(ex.Message)), 0);
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }
    }

    public static (bool Success, string Message, int ImportedFiles) ImportBundleZip(
        string sourceZipPath,
        ConfigService configService,
        string? appDataDir = null,
        string? localDataDir = null)
    {
        ArgumentNullException.ThrowIfNull(configService);
        if (string.IsNullOrWhiteSpace(sourceZipPath) || !File.Exists(sourceZipPath))
            return (false, Loc(configService, "bundleFileNotFoundMsg"), 0);
        if (JournalEventHelpers.HasReparsePointInPath(sourceZipPath))
            return (false, Loc(configService, "bundleImportSymlinkSrcMsg"), 0);

        string dataRoot = string.IsNullOrWhiteSpace(appDataDir) ? DefaultAppDataDir : appDataDir;
        string fullDataRoot = Path.GetFullPath(dataRoot);
        string dataRootPrefix = Path.TrimEndingDirectorySeparator(fullDataRoot) + Path.DirectorySeparatorChar;
        if (JournalEventHelpers.HasReparsePointInPath(fullDataRoot))
            return (false, Loc(configService, "bundleImportSymlinkDstMsg"), 0);
        Directory.CreateDirectory(fullDataRoot);

        string logbookRoot = !string.IsNullOrWhiteSpace(localDataDir)
            ? Path.Combine(localDataDir, "Logbook")
            : string.IsNullOrWhiteSpace(appDataDir)
                ? HttpClientHeaderDefaults.GetLocalDataPath("Logbook")
                : Path.Combine(fullDataRoot, "Logbook");
        string fullLogbookRoot = Path.GetFullPath(logbookRoot);
        string logbookRootParent = Path.GetFullPath(Path.GetDirectoryName(fullLogbookRoot) ?? fullDataRoot);
        string logbookParentPrefix = Path.TrimEndingDirectorySeparator(logbookRootParent) + Path.DirectorySeparatorChar;

        try
        {
            using var archive = ZipFile.OpenRead(sourceZipPath);
            if (archive.Entries.Count == 0 || archive.Entries.Count > MaxBundleEntries)
                return (false, LocFmt(configService, "bundleInvalidEntryCountFmt", archive.Entries.Count), 0);

            long totalBytes = 0;
            string? configJson = null;
            string? logbookEntriesJson = null;
            var companionPayloads = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var pluginPayloads = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                    continue; // directory entry

                string relPath = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (relPath.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(relPath))
                    return (false, LocFmt(configService, "bundleUnsafePathFmt", entry.FullName), 0);

                if (relPath.Equals("bundle-manifest.json", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool isConfig = relPath.Equals("config.portable.json", StringComparison.OrdinalIgnoreCase);
                bool isLogbookEntries = !isConfig && relPath.Equals("Logbook/logbook-entries.json", StringComparison.OrdinalIgnoreCase);
                bool isCompanion = !isConfig && !isLogbookEntries && CompanionFiles.Contains(relPath, StringComparer.OrdinalIgnoreCase);
                bool isPlugin = !isConfig && !isLogbookEntries && !isCompanion &&
                                relPath.StartsWith("Plugins/", StringComparison.OrdinalIgnoreCase) &&
                                relPath.EndsWith(".plugin.json", StringComparison.OrdinalIgnoreCase);

                if (!isConfig && !isLogbookEntries && !isCompanion && !isPlugin)
                    continue;

                string? pluginFileName = null;
                if (isPlugin)
                {
                    pluginFileName = Path.GetFileName(relPath);
                    if (!string.Equals("Plugins/" + pluginFileName, relPath, StringComparison.OrdinalIgnoreCase) ||
                        pluginFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    {
                        return (false, LocFmt(configService, "bundleInvalidPluginNameFmt", relPath), 0);
                    }
                }

                long limit = isPlugin ? MaxPluginFileBytes : MaxSingleFileBytes;
                string content = ReadBoundedEntryUtf8(entry, limit, ref totalBytes);

                if (isConfig)
                {
                    configJson = content;
                }
                else if (isLogbookEntries)
                {
                    using var doc = JsonDocument.Parse(content);
                    logbookEntriesJson = content;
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
                return (false, Loc(configService, "bundleMissingPortableConfigMsg"), 0);

            if (!configService.ApplyPortableConfigJson(configJson, out string applyMsg))
                return (false, applyMsg, 0);

            var pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            int imported = 1;
            foreach (var (name, content) in companionPayloads)
            {
                string target = Path.GetFullPath(Path.Combine(fullDataRoot, name));
                if (!target.StartsWith(dataRootPrefix, pathCmp) ||
                    JournalEventHelpers.HasReparsePointInPath(target))
                {
                    continue;
                }
                JournalEventHelpers.AtomicWriteUtf8File(target, content);
                imported++;
            }

            if (logbookEntriesJson is not null &&
                fullLogbookRoot.StartsWith(logbookParentPrefix, pathCmp) &&
                !JournalEventHelpers.HasReparsePointInPath(fullLogbookRoot))
            {
                if (!Directory.Exists(fullLogbookRoot))
                    Directory.CreateDirectory(fullLogbookRoot);

                string logbookPrefix = Path.TrimEndingDirectorySeparator(fullLogbookRoot) + Path.DirectorySeparatorChar;
                string target = Path.GetFullPath(Path.Combine(fullLogbookRoot, "logbook-entries.json"));
                if (target.StartsWith(logbookPrefix, pathCmp) &&
                    !JournalEventHelpers.HasReparsePointInPath(target))
                {
                    JournalEventHelpers.AtomicWriteUtf8File(target, logbookEntriesJson);
                    imported++;
                }
            }

            if (pluginPayloads.Count > 0)
            {
                string pluginsRoot = Path.GetFullPath(Path.Combine(fullDataRoot, "Plugins"));
                string pluginsPrefix = Path.TrimEndingDirectorySeparator(pluginsRoot) + Path.DirectorySeparatorChar;
                if (pluginsRoot.StartsWith(dataRootPrefix, pathCmp) &&
                    !JournalEventHelpers.HasReparsePointInPath(pluginsRoot))
                {
                    Directory.CreateDirectory(pluginsRoot);
                    foreach (var (name, content) in pluginPayloads)
                    {
                        string target = Path.GetFullPath(Path.Combine(pluginsRoot, name));
                        if (!target.StartsWith(pluginsPrefix, pathCmp) ||
                            JournalEventHelpers.HasReparsePointInPath(target))
                        {
                            continue;
                        }
                        JournalEventHelpers.AtomicWriteUtf8File(target, content);
                        imported++;
                    }
                }
            }

            return (true, LocFmt(configService, "bundleImportSuccessFmt", imported), imported);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        {
            return (false, LocFmt(configService, "bundleImportFailedFmt", AppDiagnosticsLogger.SanitizeText(ex.Message)), 0);
        }
    }

    private static string ReadBoundedEntryUtf8(ZipArchiveEntry entry, long maxFileBytes, ref long totalRunningBytes)
    {
        if (entry.Length < 0 || entry.Length > maxFileBytes)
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
        using var writer = new StreamWriter(entry.Open(), Utf8NoBom);
        writer.Write(content);
    }
}
