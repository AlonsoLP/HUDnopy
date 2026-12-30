// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Infrastructure/JournalArchiverService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Opt-in monthly ZIP archiver and transparent historical reader for
//              old Elite Dangerous Journal.*.log files (with dry-run and restore).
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
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Compresses old <c>Journal.*.log</c> files into monthly ZIP archives under <c>Archive/</c>
/// while allowing all historical HUDnopy scanners and telemetry restorers to read archived logs transparently.
/// </summary>
public sealed partial class JournalArchiverService : IDisposable
{
    public const string ArchiveSubfolderName = "Archive";
    public const string ArchiveFilePrefix = "HUDnopy-Journals-";
    public const long MaxArchiveEntryDecompressedBytes = 64L * 1024 * 1024;
    private const int MaxArchiveZipFiles = 240;
    private const int MaxEntriesPerArchive = 2000;
    private const int MaxTotalArchiveEntries = 10000;

    internal static string ResolveSessionCommanderFid(
        string stem,
        Dictionary<string, string> sessionFidCache,
        Func<string?> readFid)
    {
        if (string.IsNullOrEmpty(stem))
            return "";
        if (sessionFidCache.TryGetValue(stem, out string? cached))
            return cached;
        string resolved = readFid()?.Trim() ?? "";
        sessionFidCache[stem] = resolved;
        return resolved;
    }

    internal static string GetJournalSessionPrefix(string fileName)
    {
        int dotIdx = fileName.LastIndexOf('.');
        if (dotIdx <= 0)
            return fileName;
        int prevDot = fileName.LastIndexOf('.', dotIdx - 1);
        return prevDot > 0 ? fileName[..prevDot] : fileName;
    }

    [GeneratedRegex(@"^Journal\.(\d{4})-(\d{2})-\d{2}T", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ModernJournalMonthRegex();

    [GeneratedRegex(@"^Journal\.(\d{2})(\d{2})\d{2}\d{6}\.", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex LegacyJournalMonthRegex();

    private readonly ConfigService _configService;

    private string Loc(string key)
    {
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;
        return SettingsTranslations.ForLanguage(lang)[key];
    }

    private string LocFmt(string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, Loc(key), args);
    private readonly SemaphoreSlim _archiveLock = new(1, 1);
    private int _disposed;

    public JournalArchiverService(ConfigService configService)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        bool acquired = false;
        try
        {
            acquired = _archiveLock.Wait(250);
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            if (acquired)
            {
                try { _archiveLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
        try { _archiveLock.Dispose(); } catch { }
    }

    /// <summary>
    /// Validates that <paramref name="fileName"/> is a flat, traversal-free <c>Journal.*.log</c> name.
    /// </summary>
    public static bool IsSafeFlatJournalFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;
        if (!string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
            return false;
        if (fileName.Contains("..", StringComparison.Ordinal) ||
            fileName.Contains(':', StringComparison.Ordinal) ||
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return false;
        }
        return fileName.StartsWith("Journal.", StringComparison.OrdinalIgnoreCase) &&
               fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Enumerates uncompressed and optionally archived <c>Journal.*.log</c> entries ordered newest-first.
    /// Live uncompressed files always take precedence over duplicate archived entries.
    /// </summary>
    public static IReadOnlyList<JournalSourceEntry> EnumerateAllJournals(string? journalFolder, bool includeArchives = true)
    {
        if (string.IsNullOrWhiteSpace(journalFolder) || !Directory.Exists(journalFolder) ||
            JournalEventHelpers.HasReparsePointInPath(journalFolder))
            return Array.Empty<JournalSourceEntry>();

        var entries = new List<JournalSourceEntry>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var dirInfo = new DirectoryInfo(journalFolder);
            foreach (var file in dirInfo.EnumerateFiles("Journal.*.log"))
            {
                if (JournalEventHelpers.HasReparsePointInPath(file.FullName))
                    continue;
                if (!IsSafeFlatJournalFileName(file.Name))
                    continue;
                if (!seenNames.Add(file.Name))
                    continue;

                entries.Add(new JournalSourceEntry(
                    file.Name,
                    new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero),
                    file.Length,
                    file.FullName,
                    null,
                    null));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppDiagnosticsLogger.Warn("JournalArchiver", $"Failed enumerating journal folder '{journalFolder}': {ex.Message}");
        }

        if (includeArchives)
        {
            string archiveDir = Path.Combine(journalFolder, ArchiveSubfolderName);
            if (Directory.Exists(archiveDir))
            {
                try
                {
                    var archiveDirInfo = new DirectoryInfo(archiveDir);
                    if (!JournalEventHelpers.HasReparsePointInPath(archiveDir))
                    {
                        var zipFiles = archiveDirInfo
                            .EnumerateFiles("*.zip")
                            .OrderByDescending(static z => z.Name, StringComparer.OrdinalIgnoreCase)
                            .Take(MaxArchiveZipFiles);

                        int totalArchiveEntries = 0;
                        foreach (var zipInfo in zipFiles)
                        {
                            if (totalArchiveEntries >= MaxTotalArchiveEntries)
                                break;
                            if (JournalEventHelpers.HasReparsePointInPath(zipInfo.FullName))
                                continue;

                            try
                            {
                                using var fs = new FileStream(zipInfo.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
                                using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
                                int archiveEntriesSeen = 0;
                                foreach (var zipEntry in archive.Entries)
                                {
                                    if (++archiveEntriesSeen > MaxEntriesPerArchive || ++totalArchiveEntries > MaxTotalArchiveEntries)
                                        break;
                                    if (!string.Equals(zipEntry.FullName, zipEntry.Name, StringComparison.Ordinal) ||
                                        zipEntry.FullName.Contains('/') ||
                                        zipEntry.FullName.Contains('\\'))
                                    {
                                        continue;
                                    }

                                    if (!IsSafeFlatJournalFileName(zipEntry.Name) ||
                                        zipEntry.Length < 0 ||
                                        zipEntry.Length > MaxArchiveEntryDecompressedBytes)
                                    {
                                        continue;
                                    }

                                    if (!seenNames.Add(zipEntry.Name))
                                        continue;

                                    entries.Add(new JournalSourceEntry(
                                        zipEntry.Name,
                                        zipEntry.LastWriteTime.ToUniversalTime(),
                                        zipEntry.Length,
                                        null,
                                        zipInfo.FullName,
                                        zipEntry.FullName));
                                }
                            }
                            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                            {
                                AppDiagnosticsLogger.Warn("JournalArchiver", $"Skipping unreadable archive '{zipInfo.Name}': {ex.Message}");
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AppDiagnosticsLogger.Warn("JournalArchiver", $"Failed enumerating journal archives: {ex.Message}");
                }
            }
        }

        entries.Sort(static (a, b) =>
        {
            int cmp = b.LastWriteUtc.CompareTo(a.LastWriteUtc);
            if (cmp != 0)
                return cmp;
            int recency = EliteFileWatcherService.CompareJournalFileRecency(b.FileName, a.FileName);
            return recency != 0 ? recency : string.Compare(b.FileName, a.FileName, StringComparison.OrdinalIgnoreCase);
        });

        return entries;
    }

    /// <summary>
    /// Locates a specific <c>Journal.*.log</c> either directly on disk or inside <c>Archive/</c>.
    /// </summary>
    public static JournalSourceEntry? TryFindJournalByName(string? journalFolder, string? fileName, bool includeArchives = true)
    {
        if (string.IsNullOrWhiteSpace(journalFolder) || !IsSafeFlatJournalFileName(fileName))
            return null;

        string folderFull = Path.GetFullPath(journalFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string directPath = Path.GetFullPath(Path.Combine(folderFull, fileName!));
        if (IsPathInside(directPath, folderFull) && File.Exists(directPath))
        {
            var fi = new FileInfo(directPath);
            if (!JournalEventHelpers.HasReparsePointInPath(directPath))
            {
                return new JournalSourceEntry(
                    fi.Name,
                    new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero),
                    fi.Length,
                    fi.FullName,
                    null,
                    null);
            }
        }

        if (!includeArchives)
            return null;

        string archiveDir = Path.Combine(folderFull, ArchiveSubfolderName);
        if (!Directory.Exists(archiveDir))
            return null;

        try
        {
            var archiveDirInfo = new DirectoryInfo(archiveDir);
            if (JournalEventHelpers.HasReparsePointInPath(archiveDir))
                return null;

            // Short-circuit on first match rather than opening/sorting every ZIP in Archive/.
            var zipFiles = archiveDirInfo
                .EnumerateFiles("*.zip")
                .OrderByDescending(static z => z.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaxArchiveZipFiles);

            foreach (var zipInfo in zipFiles)
            {
                if (JournalEventHelpers.HasReparsePointInPath(zipInfo.FullName))
                    continue;

                try
                {
                    using var fs = new FileStream(zipInfo.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
                    int archiveEntriesSeen = 0;
                    foreach (var zipEntry in archive.Entries)
                    {
                        if (++archiveEntriesSeen > MaxEntriesPerArchive)
                            break;
                        if (!string.Equals(zipEntry.Name, fileName, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!string.Equals(zipEntry.FullName, zipEntry.Name, StringComparison.Ordinal) ||
                            zipEntry.FullName.Contains('/') ||
                            zipEntry.FullName.Contains('\\'))
                        {
                            continue;
                        }
                        if (!IsSafeFlatJournalFileName(zipEntry.Name) ||
                            zipEntry.Length < 0 ||
                            zipEntry.Length > MaxArchiveEntryDecompressedBytes)
                        {
                            continue;
                        }

                        return new JournalSourceEntry(
                            zipEntry.Name,
                            zipEntry.LastWriteTime.ToUniversalTime(),
                            zipEntry.Length,
                            null,
                            zipInfo.FullName,
                            zipEntry.FullName);
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    AppDiagnosticsLogger.Warn("JournalArchiver", $"Skipping unreadable archive '{zipInfo.Name}': {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppDiagnosticsLogger.Warn("JournalArchiver", $"Failed searching journal archives: {ex.Message}");
        }

        return null;
    }

    /// <summary>
    /// Streams complete lines from either an uncompressed <c>.log</c> file or a compressed archive entry.
    /// </summary>
    public static IEnumerable<string> ReadJournalLines(JournalSourceEntry? entry, CancellationToken ct = default)
    {
        if (entry is null)
            yield break;

        if (!TryOpenJournalReader(entry, out var reader, out var archive))
            yield break;

        try
        {
            string? line;
            while ((line = reader!.ReadLine()) is not null)
            {
                ct.ThrowIfCancellationRequested();
                yield return line;
            }
        }
        finally
        {
            reader?.Dispose();
            archive?.Dispose();
        }
    }

    /// <summary>
    /// Reads the Commander FID, name, ship, and starting system from the header lines of any journal source entry.
    /// </summary>
    public static bool TryReadJournalHeader(
        JournalSourceEntry? entry,
        out string fid,
        out string commanderName,
        out string ship,
        out string starSystem)
    {
        fid = "";
        commanderName = "";
        ship = "";
        starSystem = "";

        if (entry is null)
            return false;

        try
        {
            int scanned = 0;
            foreach (string line in ReadJournalLines(entry))
            {
                if (++scanned > 40)
                    break;
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                if (!line.Contains("\"Commander\"", StringComparison.Ordinal) &&
                    !line.Contains("\"LoadGame\"", StringComparison.Ordinal) &&
                    !line.Contains("\"Location\"", StringComparison.Ordinal) &&
                    !line.Contains("\"FSDJump\"", StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    string evt = JsonElementExtensions.GetStr(root, "event") ?? "";

                    if (string.Equals(evt, "Commander", StringComparison.Ordinal))
                    {
                        string f = CommanderProfileService.SanitizeFid(JsonElementExtensions.GetStr(root, "FID"));
                        if (!string.IsNullOrEmpty(f)) fid = f;
                        string n = JsonElementExtensions.GetStr(root, "Name") ?? "";
                        if (!string.IsNullOrEmpty(n)) commanderName = n;
                    }
                    else if (string.Equals(evt, "LoadGame", StringComparison.Ordinal))
                    {
                        string f = CommanderProfileService.SanitizeFid(JsonElementExtensions.GetStr(root, "FID"));
                        if (!string.IsNullOrEmpty(f)) fid = f;
                        string c = JsonElementExtensions.GetStr(root, "Commander") ?? "";
                        if (!string.IsNullOrEmpty(c)) commanderName = c;
                        string s = JsonElementExtensions.GetStr(root, "Ship_Localised") ?? "";
                        if (string.IsNullOrEmpty(s)) s = JsonElementExtensions.GetStr(root, "Ship") ?? "";
                        if (!string.IsNullOrEmpty(s)) ship = s;
                    }
                    else if (evt is "Location" or "FSDJump")
                    {
                        string sys = JsonElementExtensions.GetStr(root, "StarSystem") ?? "";
                        if (!string.IsNullOrEmpty(sys) && string.IsNullOrEmpty(starSystem))
                            starSystem = sys;
                    }

                    if (!string.IsNullOrEmpty(fid) && !string.IsNullOrEmpty(commanderName) &&
                        !string.IsNullOrEmpty(ship) && !string.IsNullOrEmpty(starSystem))
                    {
                        break;
                    }
                }
                catch (JsonException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }

        return !string.IsNullOrEmpty(fid);
    }

    /// <summary>
    /// Computes a dry-run preview of old journal files eligible for monthly compression without altering disk state.
    /// </summary>
    public JournalArchivePreview PreviewArchive(
        string? journalFolderOverride = null,
        int? retainDaysOverride = null,
        int? retainMinFilesOverride = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return JournalArchivePreview.Empty;

        var (folder, retainDays, retainMinFiles) = ResolveParameters(journalFolderOverride, retainDaysOverride, retainMinFilesOverride);
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return JournalArchivePreview.Empty;

        var (candidates, retainedCount) = SelectArchiveCandidates(folder, retainDays, retainMinFiles);
        var archives = ListExistingArchives(folder);
        long rawBytes = candidates.Sum(static f => f.Length);
        int months = candidates.Select(static f => ExtractMonthKey(f.Name, f.LastWriteTimeUtc)).Distinct(StringComparer.Ordinal).Count();
        long existingArchiveBytes = archives.Sum(static a => a.CompressedBytes);

        return new JournalArchivePreview(
            CandidateFileCount: candidates.Count,
            TotalRawBytes: rawBytes,
            EstimatedCompressedBytes: rawBytes == 0 ? 0 : Math.Max(1024, (long)(rawBytes * 0.18)),
            MonthBucketCount: months,
            ExistingArchiveCount: archives.Count,
            ExistingArchiveBytes: existingArchiveBytes,
            RetainedRecentFiles: retainedCount,
            ArchiveDirectory: Path.Combine(folder, ArchiveSubfolderName),
            Archives: archives);
    }

    /// <summary>
    /// Compresses eligible old <c>Journal.*.log</c> files into verified monthly ZIP archives under <c>Archive/</c>
    /// and removes each original file only after verifying the ZIP contents.
    /// </summary>
    public async Task<JournalArchiveResult> ArchiveOldJournalsAsync(
        string? journalFolderOverride = null,
        int? retainDaysOverride = null,
        int? retainMinFilesOverride = null,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return new JournalArchiveResult(false, 0, 0, 0, 0, "Service disposed.");

        try
        {
            await _archiveLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return new JournalArchiveResult(false, 0, 0, 0, 0, "Service disposed.");
        }

        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return new JournalArchiveResult(false, 0, 0, 0, 0, "Service disposed.");

            var (folder, retainDays, retainMinFiles) = ResolveParameters(journalFolderOverride, retainDaysOverride, retainMinFilesOverride);
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                return new JournalArchiveResult(false, 0, 0, 0, 0, Loc("archiverFolderMissingMsg"));

            var (candidates, _) = SelectArchiveCandidates(folder, retainDays, retainMinFiles);
            if (candidates.Count == 0)
                return new JournalArchiveResult(true, 0, 0, 0, 0, Loc("archiverNoEligibleFilesMsg"));

            string archiveDir = Path.Combine(folder, ArchiveSubfolderName);
            if (JournalEventHelpers.HasReparsePointInPath(archiveDir))
            {
                return new JournalArchiveResult(false, 0, 0, 0, 0, Loc("archiverSymlinkBlockedMsg"));
            }
            Directory.CreateDirectory(archiveDir);
            string archiveDirFull = Path.GetFullPath(archiveDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            var groups = candidates
                .GroupBy(static f => ExtractMonthKey(f.Name, f.LastWriteTimeUtc), StringComparer.Ordinal)
                .OrderBy(static g => g.Key, StringComparer.Ordinal);

            int archivedCount = 0;
            int touchedArchives = 0;
            long bytesBefore = 0;
            long bytesAfter = 0;

            foreach (var group in groups)
            {
                ct.ThrowIfCancellationRequested();

                string zipName = $"{ArchiveFilePrefix}{group.Key}.zip";
                string targetZip = Path.GetFullPath(Path.Combine(archiveDirFull, zipName));
                if (!IsPathInside(targetZip, archiveDirFull))
                    continue;
                if (JournalEventHelpers.HasReparsePointInPath(targetZip))
                    continue;

                string tempZip = Path.GetFullPath(Path.Combine(archiveDirFull, $"{ArchiveFilePrefix}{group.Key}.{Guid.NewGuid():N}.tmp"));
                var addedFiles = new List<(FileInfo File, long ExpectedLength)>();

                try
                {
                    var addedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    using (var tempFs = new FileStream(tempZip, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                    using (var tempZipArchive = new ZipArchive(tempFs, ZipArchiveMode.Create, leaveOpen: true))
                    {
                        foreach (var srcFile in group)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (!IsSafeFlatJournalFileName(srcFile.Name) || IsFileLocked(srcFile.FullName))
                                continue;

                            long srcLen = srcFile.Length;
                            if (srcLen > MaxArchiveEntryDecompressedBytes)
                                continue;

                            var entry = tempZipArchive.CreateEntry(srcFile.Name, CompressionLevel.Optimal);
                            entry.LastWriteTime = ToArchiveDosTimestamp(srcFile.LastWriteTimeUtc);
                            using (var inStream = new FileStream(srcFile.FullName, FileMode.Open, FileAccess.Read, FileShare.Read))
                            using (var outStream = entry.Open())
                            {
                                await inStream.CopyToAsync(outStream, ct).ConfigureAwait(false);
                            }

                            addedNames.Add(srcFile.Name);
                            addedFiles.Add((srcFile, srcLen));
                        }

                        if (File.Exists(targetZip))
                        {
                            using var existingFs = new FileStream(targetZip, FileMode.Open, FileAccess.Read, FileShare.Read);
                            using var existingZip = new ZipArchive(existingFs, ZipArchiveMode.Read, leaveOpen: false);
                            foreach (var existingEntry in existingZip.Entries)
                            {
                                if (!string.Equals(existingEntry.FullName, existingEntry.Name, StringComparison.Ordinal) ||
                                    !IsSafeFlatJournalFileName(existingEntry.Name) ||
                                    existingEntry.Length < 0 ||
                                    existingEntry.Length > MaxArchiveEntryDecompressedBytes)
                                {
                                    continue;
                                }

                                if (!addedNames.Add(existingEntry.Name))
                                    continue;

                                var cloned = tempZipArchive.CreateEntry(existingEntry.Name, CompressionLevel.Optimal);
                                cloned.LastWriteTime = existingEntry.LastWriteTime;
                                using var inStream = existingEntry.Open();
                                using var bounded = new BoundedReadStream(inStream, MaxArchiveEntryDecompressedBytes);
                                using var outStream = cloned.Open();
                                await bounded.CopyToAsync(outStream, ct).ConfigureAwait(false);
                            }
                        }
                    }

                    if (addedFiles.Count == 0)
                        continue;

                    // Verify every newly archived entry inside the temp ZIP before replacing or deleting anything.
                    using (var verifyFs = new FileStream(tempZip, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var verifyZip = new ZipArchive(verifyFs, ZipArchiveMode.Read, leaveOpen: false))
                    {
                        foreach (var (srcFile, expectedLen) in addedFiles)
                        {
                            var verifyEntry = verifyZip.GetEntry(srcFile.Name);
                            if (verifyEntry is null || verifyEntry.Length != expectedLen)
                                throw new InvalidDataException($"Archive verification failed for '{srcFile.Name}'.");
                        }
                    }

                    long existingSize = File.Exists(targetZip) ? new FileInfo(targetZip).Length : 0;
                    File.Move(tempZip, targetZip, overwrite: true);
                    long finalSize = new FileInfo(targetZip).Length;
                    touchedArchives++;
                    bytesAfter += Math.Max(0, finalSize - existingSize);

                    foreach (var (srcFile, expectedLen) in addedFiles)
                    {
                        try
                        {
                            File.Delete(srcFile.FullName);
                            archivedCount++;
                            bytesBefore += expectedLen;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            AppDiagnosticsLogger.Warn("JournalArchiver", $"Archived '{srcFile.Name}' but kept source due to lock: {ex.Message}");
                        }
                    }
                }
                finally
                {
                    TryDeleteSilent(tempZip);
                }
            }

            string summary = archivedCount > 0
                ? LocFmt("archiverSuccessFmt", archivedCount, touchedArchives, (bytesBefore / 1024.0).ToString("0.0", CultureInfo.InvariantCulture), (bytesAfter / 1024.0).ToString("0.0", CultureInfo.InvariantCulture))
                : Loc("archiverNoUnlockedDeletedMsg");
            return new JournalArchiveResult(true, archivedCount, touchedArchives, bytesBefore, bytesAfter, summary);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Error("JournalArchiver", "Journal archival failed.", ex);
            return new JournalArchiveResult(false, 0, 0, 0, 0, LocFmt("archiverFailedFmt", AppDiagnosticsLogger.SanitizeText(ex.Message)));
        }
        finally
        {
            try { _archiveLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// Extracts all valid <c>Journal.*.log</c> entries from a monthly archive ZIP back into the journal folder
    /// without overwriting existing uncompressed files.
    /// </summary>
    public async Task<JournalArchiveResult> RestoreArchiveMonthAsync(
        string archiveFileName,
        string? journalFolderOverride = null,
        bool deleteArchiveAfterRestore = false,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return new JournalArchiveResult(false, 0, 0, 0, 0, "Service disposed.");

        if (string.IsNullOrWhiteSpace(archiveFileName) ||
            !string.Equals(Path.GetFileName(archiveFileName), archiveFileName, StringComparison.Ordinal) ||
            archiveFileName.Contains("..", StringComparison.Ordinal) ||
            !archiveFileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return new JournalArchiveResult(false, 0, 0, 0, 0, Loc("archiverInvalidFilenameMsg"));
        }

        try
        {
            await _archiveLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return new JournalArchiveResult(false, 0, 0, 0, 0, "Service disposed.");
        }

        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return new JournalArchiveResult(false, 0, 0, 0, 0, "Service disposed.");

            var (folder, _, _) = ResolveParameters(journalFolderOverride, null, null);
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                return new JournalArchiveResult(false, 0, 0, 0, 0, Loc("archiverFolderMissingMsg"));

            string folderFull = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string archiveDirFull = Path.GetFullPath(Path.Combine(folderFull, ArchiveSubfolderName))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string zipPath = Path.GetFullPath(Path.Combine(archiveDirFull, archiveFileName));

            if (!IsPathInside(zipPath, archiveDirFull) || !File.Exists(zipPath))
                return new JournalArchiveResult(false, 0, 0, 0, 0, Loc("archiverFileNotFoundMsg"));

            if (JournalEventHelpers.HasReparsePointInPath(zipPath))
            {
                return new JournalArchiveResult(false, 0, 0, 0, 0, Loc("archiverSymlinkBlockedMsg"));
            }

            int restored = 0;
            long totalBytes = 0;
            long zipSize = new FileInfo(zipPath).Length;

            using (var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false))
            {
                foreach (var entry in archive.Entries)
                {
                    ct.ThrowIfCancellationRequested();

                    if (!string.Equals(entry.FullName, entry.Name, StringComparison.Ordinal) ||
                        entry.FullName.Contains('/') ||
                        entry.FullName.Contains('\\') ||
                        !IsSafeFlatJournalFileName(entry.Name))
                    {
                        throw new InvalidDataException($"Rejected unsafe archive entry '{entry.FullName}'.");
                    }

                    if (entry.Length < 0 || entry.Length > MaxArchiveEntryDecompressedBytes)
                        throw new InvalidDataException($"Archive entry '{entry.Name}' exceeds size safety bounds.");

                    string destPath = Path.GetFullPath(Path.Combine(folderFull, entry.Name));
                    if (!IsPathInside(destPath, folderFull))
                        throw new InvalidDataException($"Rejected destination traversal for '{entry.Name}'.");

                    if (File.Exists(destPath))
                        continue;

                    string tempOut = destPath + $".{Guid.NewGuid():N}.tmp";
                    try
                    {
                        using (var inStream = entry.Open())
                        using (var bounded = new BoundedReadStream(inStream, MaxArchiveEntryDecompressedBytes))
                        using (var outStream = new FileStream(tempOut, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            await bounded.CopyToAsync(outStream, ct).ConfigureAwait(false);
                            totalBytes += bounded.BytesRead;
                        }

                        File.Move(tempOut, destPath, overwrite: false);
                        if (entry.LastWriteTime > DateTimeOffset.MinValue)
                            File.SetLastWriteTimeUtc(destPath, entry.LastWriteTime.UtcDateTime);
                        restored++;
                    }
                    finally
                    {
                        TryDeleteSilent(tempOut);
                    }
                }
            }

            if (deleteArchiveAfterRestore)
                TryDeleteSilent(zipPath);

            return new JournalArchiveResult(
                true,
                restored,
                1,
                zipSize,
                totalBytes,
                LocFmt("archiverRestoreSuccessFmt", restored, archiveFileName));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("JournalArchiver", $"Failed restoring archive '{archiveFileName}': {ex.Message}");
            return new JournalArchiveResult(false, 0, 0, 0, 0, LocFmt("archiverRestoreFailedFmt", AppDiagnosticsLogger.SanitizeText(ex.Message)));
        }
        finally
        {
            try { _archiveLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    internal static DateTimeOffset ToArchiveDosTimestamp(DateTime utcTime)
    {
        DateTime utc = utcTime.Kind == DateTimeKind.Utc
            ? utcTime
            : DateTime.SpecifyKind(utcTime, DateTimeKind.Utc);
        DateTime local = utc.ToLocalTime();
        if (local.Year < 1980)
            return new DateTimeOffset(new DateTime(1980, 1, 1, 0, 0, 0, DateTimeKind.Local));
        if (local.Year > 2107)
            return new DateTimeOffset(new DateTime(2107, 12, 31, 23, 59, 58, DateTimeKind.Local));
        return new DateTimeOffset(local);
    }

    private (string Folder, int RetainDays, int RetainMinFiles) ResolveParameters(
        string? folderOverride,
        int? retainDaysOverride,
        int? retainMinFilesOverride)
    {
        string folder;
        int cfgDays;
        int cfgMinFiles;
        lock (ConfigService.StateSyncRoot)
        {
            folder = string.IsNullOrWhiteSpace(folderOverride)
                ? _configService.Current.JournalFolderPath
                : folderOverride;
            cfgDays = _configService.Current.JournalArchiveRetainDays;
            cfgMinFiles = _configService.Current.JournalArchiveRetainMinFiles;
        }

        int days = Math.Clamp(retainDaysOverride ?? cfgDays, 1, 3650);
        int minFiles = Math.Clamp(retainMinFilesOverride ?? cfgMinFiles, 1, 500);
        return (folder.Trim(), days, minFiles);
    }

    private static (List<FileInfo> Candidates, int RetainedCount) SelectArchiveCandidates(
        string folder,
        int retainDays,
        int retainMinFiles)
    {
        if (JournalEventHelpers.HasReparsePointInPath(folder))
            return (new List<FileInfo>(), 0);

        var allLogs = new DirectoryInfo(folder)
            .EnumerateFiles("Journal.*.log")
            .Where(static f => IsSafeFlatJournalFileName(f.Name) && !JournalEventHelpers.HasReparsePointInPath(f.FullName))
            .OrderByDescending(static f => f.LastWriteTimeUtc)
            .ThenByDescending(static f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (allLogs.Count <= retainMinFiles)
            return (new List<FileInfo>(), allLogs.Count);

        DateTime cutoffUtc = DateTime.UtcNow.AddDays(-retainDays);
        var candidates = new List<FileInfo>();
        int retained = 0;

        for (int i = 0; i < allLogs.Count; i++)
        {
            var file = allLogs[i];
            if (i < retainMinFiles || file.LastWriteTimeUtc >= cutoffUtc)
            {
                retained++;
                continue;
            }
            candidates.Add(file);
        }

        return (candidates, retained);
    }

    private static List<JournalArchiveMonthSummary> ListExistingArchives(string folder)
    {
        string archiveDir = Path.Combine(folder, ArchiveSubfolderName);
        if (!Directory.Exists(archiveDir))
            return new List<JournalArchiveMonthSummary>();

        var result = new List<JournalArchiveMonthSummary>();
        try
        {
            var dirInfo = new DirectoryInfo(archiveDir);
            if (JournalEventHelpers.HasReparsePointInPath(archiveDir))
                return result;

            foreach (var zip in dirInfo.EnumerateFiles("*.zip")
                .Where(static z => !JournalEventHelpers.HasReparsePointInPath(z.FullName))
                .OrderByDescending(static z => z.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaxArchiveZipFiles))
            {
                try
                {
                    using var fs = new FileStream(zip.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
                    int entryCount = 0;
                    long rawTotal = 0;
                    foreach (var entry in archive.Entries)
                    {
                        if (string.Equals(entry.FullName, entry.Name, StringComparison.Ordinal) &&
                            IsSafeFlatJournalFileName(entry.Name) &&
                            entry.Length >= 0)
                        {
                            entryCount++;
                            rawTotal += entry.Length;
                        }
                    }

                    string monthKey = zip.Name.StartsWith(ArchiveFilePrefix, StringComparison.OrdinalIgnoreCase)
                        ? Path.GetFileNameWithoutExtension(zip.Name)[ArchiveFilePrefix.Length..]
                        : Path.GetFileNameWithoutExtension(zip.Name);

                    result.Add(new JournalArchiveMonthSummary(
                        zip.Name,
                        monthKey,
                        entryCount,
                        zip.Length,
                        rawTotal,
                        new DateTimeOffset(zip.LastWriteTimeUtc, TimeSpan.Zero)));
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return result;
    }

    internal static string ExtractMonthKey(string fileName, DateTime lastWriteUtc)
    {
        var modern = ModernJournalMonthRegex().Match(fileName ?? "");
        if (modern.Success)
            return $"{modern.Groups[1].Value}-{modern.Groups[2].Value}";

        var legacy = LegacyJournalMonthRegex().Match(fileName ?? "");
        if (legacy.Success)
            return $"20{legacy.Groups[1].Value}-{legacy.Groups[2].Value}";

        return lastWriteUtc.ToString("yyyy-MM", CultureInfo.InvariantCulture);
    }

    private static bool TryOpenJournalReader(
        JournalSourceEntry entry,
        out StreamReader? reader,
        out ZipArchive? archive)
    {
        reader = null;
        archive = null;

        try
        {
            if (!entry.IsArchived)
            {
                if (string.IsNullOrWhiteSpace(entry.DiskPath) || !File.Exists(entry.DiskPath))
                    return false;
                if (JournalEventHelpers.HasReparsePointInPath(entry.DiskPath))
                    return false;

                var fs = new FileStream(entry.DiskPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: false);
                return true;
            }

            if (string.IsNullOrWhiteSpace(entry.ArchiveZipPath) ||
                string.IsNullOrWhiteSpace(entry.ArchiveEntryName) ||
                !File.Exists(entry.ArchiveZipPath))
            {
                return false;
            }
            if (JournalEventHelpers.HasReparsePointInPath(entry.ArchiveZipPath))
                return false;

            var zipFs = new FileStream(entry.ArchiveZipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            ZipArchive? openedArchive = null;
            try
            {
                openedArchive = new ZipArchive(zipFs, ZipArchiveMode.Read, leaveOpen: false);
                var zipEntry = openedArchive.GetEntry(entry.ArchiveEntryName);
                if (zipEntry is null ||
                    !string.Equals(zipEntry.FullName, zipEntry.Name, StringComparison.Ordinal) ||
                    !IsSafeFlatJournalFileName(zipEntry.Name) ||
                    zipEntry.Length < 0 ||
                    zipEntry.Length > MaxArchiveEntryDecompressedBytes)
                {
                    openedArchive.Dispose();
                    return false;
                }

                var rawEntryStream = zipEntry.Open();
                var bounded = new BoundedReadStream(rawEntryStream, MaxArchiveEntryDecompressedBytes);
                reader = new StreamReader(bounded, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: false);
                archive = openedArchive;
                return true;
            }
            catch
            {
                openedArchive?.Dispose();
                zipFs.Dispose();
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            archive?.Dispose();
            reader?.Dispose();
            archive = null;
            reader = null;
            return false;
        }
    }

    private static bool IsFileLocked(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool IsPathInside(string candidateFullPath, string parentFullPath)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return candidateFullPath.StartsWith(parentFullPath + Path.DirectorySeparatorChar, cmp);
    }

    private static void TryDeleteSilent(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    private sealed class BoundedReadStream(Stream inner, long maxBytes) : Stream
    {
        private readonly Stream _inner = inner;
        private readonly long _maxBytes = maxBytes;
        private long _bytesRead;

        public long BytesRead => _bytesRead;
        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _bytesRead; set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = _inner.Read(buffer, offset, count);
            if (n > 0)
            {
                _bytesRead += n;
                if (_bytesRead > _maxBytes)
                    throw new InvalidDataException("Archive journal entry exceeds maximum decompressed size.");
            }
            return n;
        }

        public override int Read(Span<byte> buffer)
        {
            int n = _inner.Read(buffer);
            if (n > 0)
            {
                _bytesRead += n;
                if (_bytesRead > _maxBytes)
                    throw new InvalidDataException("Archive journal entry exceeds maximum decompressed size.");
            }
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int n = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (n > 0)
            {
                _bytesRead += n;
                if (_bytesRead > _maxBytes)
                    throw new InvalidDataException("Archive journal entry exceeds maximum decompressed size.");
            }
            return n;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
