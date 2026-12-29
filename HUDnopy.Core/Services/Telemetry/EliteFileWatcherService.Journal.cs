// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Telemetry/EliteFileWatcherService.Journal.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Disk Journal log tailing, rotation handling, and historical Journal file scanning.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Disk Journal log tailing, rotation handling, and historical Journal file scanning.
/// </summary>
public partial class EliteFileWatcherService
{
    private void ReadLatestJournal(string folder, bool allowDirectoryRescan = true, bool folderAlreadyVerified = false)
    {
        bool appliedAnyLines = false;
        try
        {
            if (string.IsNullOrWhiteSpace(folder) || (!folderAlreadyVerified && JournalEventHelpers.HasReparsePointInPath(folder)))
                return;

            FileInfo? latestInfo;
            if (!allowDirectoryRescan &&
                _hasCompletedInitialJournalLoad &&
                !string.IsNullOrEmpty(_currentJournalFile))
            {
                latestInfo = new FileInfo(_currentJournalFile);
                if (!latestInfo.Exists)
                {
                    latestInfo = FindLatestJournalFileInfo(folder, folderAlreadyVerified: true);
                    _lastJournalDirScanTick = Environment.TickCount64;
                }
                else
                {
                    bool isReparse = folderAlreadyVerified
                        ? JournalEventHelpers.IsFileInfoReparsePoint(latestInfo)
                        : JournalEventHelpers.HasReparsePointInPath(_currentJournalFile);
                    if (isReparse)
                        return;
                }
            }
            else
            {
                latestInfo = FindLatestJournalFileInfo(folder, folderAlreadyVerified: true);
                _lastJournalDirScanTick = Environment.TickCount64;
            }
            if (latestInfo == null) return;
            string latest = latestInfo.FullName;

            if (_hasCompletedInitialJournalLoad &&
                string.Equals(latest, _currentJournalFile, StringComparison.OrdinalIgnoreCase) &&
                latestInfo.Length == _lastJournalPosition)
            {
                return;
            }

            if (!string.Equals(latest, _currentJournalFile, StringComparison.OrdinalIgnoreCase))
            {
                bool isContinuationPart = IsJournalContinuationPart(_currentJournalFile, latest);
                if (isContinuationPart &&
                    TryParseJournalContinuationPart(_currentJournalFile, out _, out int curPart) &&
                    TryParseJournalContinuationPart(latest, out _, out int nextPart) &&
                    nextPart < curPart)
                {
                    latest = _currentJournalFile;
                }
                else
                {
                    if (!string.IsNullOrEmpty(_currentJournalFile) &&
                        File.Exists(_currentJournalFile) &&
                        !JournalEventHelpers.HasReparsePointInPath(_currentJournalFile))
                    {
                        try
                        {
                            using var prevFs = new FileStream(_currentJournalFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                            if (prevFs.Length > _lastJournalPosition)
                            {
                                prevFs.Seek(_lastJournalPosition, SeekOrigin.Begin);
                                string prevName = Path.GetFileName(_currentJournalFile);
                                foreach (var (line, endPosition) in ReadCompleteJournalLines(prevFs))
                                {
                                    _engine.ApplyJournalLine(line, $"Journal:{prevName}:{endPosition}", isHistorical: false, deferLiveFlush: _activeBatch is not null);
                                    appliedAnyLines = true;
                                    _lastJournalPosition = endPosition;
                                }
                            }
                            _tailDrainRetryCount = 0;
                        }
                        catch (IOException) when (_tailDrainRetryCount < 3)
                        {
                            // Flush any drained lines before retrying rotated file on next tick.
                            _engine.FlushPendingJournalBatch();
                            appliedAnyLines = false;
                            _tailDrainRetryCount++;
                            return;
                        }
                        catch
                        {
                            _tailDrainRetryCount = 0;
                        }
                    }

                    _currentJournalFile = latest;
                    _lastJournalPosition = 0;
                    _tailDrainRetryCount = 0;
                    _engine.OnJournalFileRotated(isContinuationPart);
                }
            }

            bool isInitialReplay = !_hasCompletedInitialJournalLoad;
            if (isInitialReplay)
            {
                if (!string.Equals(_carrierHistoryRestoredFolder, folder, StringComparison.OrdinalIgnoreCase))
                {
                    _hasAttemptedIdleCarrierRestore = true;
                    _carrierHistoryRestoredFolder = folder;
                    RestoreCarrierHistoryFromRecentJournals(folder, latest);
                }

                // If HUDnopy launched mid-session after Elite rotated to .02.log+, replay earlier parts of the
                // same session first so LoadGame, Loadout, Materials, and Missions initialize properly.
                if (_lastJournalPosition == 0 &&
                    TryParseJournalContinuationPart(latest, out string sessionPrefix, out int latestPart) &&
                    latestPart > 1)
                {
                    var priorParts = FindPriorContinuationParts(folder, sessionPrefix, latestPart, folderAlreadyVerified: true);
                    foreach (var partInfo in priorParts)
                    {
                        using var partFs = new FileStream(partInfo.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        string partName = partInfo.Name;
                        foreach (var (partLine, partEnd) in ReadCompleteJournalLines(partFs))
                        {
                            _engine.ApplyJournalLine(partLine, $"Journal:{partName}:{partEnd}", isHistorical: true);
                            appliedAnyLines = true;
                        }
                    }
                }
            }

            using var fs = new FileStream(latest, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < _lastJournalPosition) _lastJournalPosition = 0;
            fs.Seek(_lastJournalPosition, SeekOrigin.Begin);

            string journalFileName = Path.GetFileName(latest);
            foreach (var (line, endPosition) in ReadCompleteJournalLines(fs))
            {
                _engine.ApplyJournalLine(line, $"Journal:{journalFileName}:{endPosition}", isInitialReplay, deferLiveFlush: _activeBatch is not null);
                appliedAnyLines = true;
                _lastJournalPosition = endPosition;
            }
            _hasCompletedInitialJournalLoad = true;
            if (_sessionStartUtc == DateTime.MinValue)
                _sessionStartUtc = DateTime.UtcNow;

            _engine.FlushPendingJournalBatch();
            appliedAnyLines = false;
            _engine.SyncDeferredMaterialsIfNeeded();
            if (isInitialReplay)
            {
                SyncPublishedStateSnapshot();
                var (lg, sysEvt) = _engine.ConsumeDeferredStartupEvents();
                if (_activeBatch is { } batch)
                {
                    if (lg is not null) (batch.JournalEvents ??= new List<GameJournalEvent>()).Add(lg);
                    if (sysEvt is not null) (batch.JournalEvents ??= new List<GameJournalEvent>()).Add(sysEvt);
                }
                else
                {
                    if (lg is not null) _gameEvents.Publish(lg);
                    if (sysEvt is not null) _gameEvents.Publish(sysEvt);
                }
            }

            if (_engine.CurrentSystemAddress is { Length: > 0 } sysAddr)
                RestoreExplorationBodyHistory(folder, sysAddr);
        }
        catch
        {
            // Ignore concurrent file access errors
        }
        finally
        {
            if (appliedAnyLines)
                _engine.FlushPendingJournalBatch();
        }
    }

    /// <summary>
    /// Scans recent historical Journal files on initial startup so the commander's last known
    /// <c>CarrierStats</c> (name, callsign, tritium fuel, balance, reserve, capacity, docking access)
    /// is populated immediately even when the current session's Journal only contains <c>CarrierLocation</c>.
    /// </summary>
    private void RestoreCarrierHistoryFromRecentJournals(string folder, string latestJournalPath, string? preferredConfigFid = null)
    {
        try
        {
            string probePath = !string.IsNullOrWhiteSpace(latestJournalPath)
                ? latestJournalPath
                : (FindLatestJournalFileInfo(folder)?.FullName ?? "");
            string activeFid = string.IsNullOrWhiteSpace(latestJournalPath) && !string.IsNullOrEmpty(preferredConfigFid)
                ? CommanderProfileService.SanitizeFid(preferredConfigFid)
                : ResolveCommanderFidFromJournalOrConfig(folder, probePath);
            _carrierHistoryRestoredFid = activeFid;

            string latestName = string.IsNullOrWhiteSpace(latestJournalPath) ? "" : Path.GetFileName(latestJournalPath);
            var allEntries = JournalArchiverService.EnumerateAllJournals(folder, includeArchives: true);
            var selected = allEntries
                .Where(e => string.IsNullOrEmpty(latestName) || !string.Equals(e.FileName, latestName, StringComparison.OrdinalIgnoreCase))
                .Take(20)
                .Reverse()
                .ToList();

            foreach (var entry in selected)
            {
                if (!string.IsNullOrEmpty(activeFid) &&
                    TryResolveJournalSessionFid(folder, entry, allEntries, out string journalFid) &&
                    !string.IsNullOrEmpty(journalFid) &&
                    !string.Equals(journalFid, activeFid, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    foreach (string line in JournalArchiverService.ReadJournalLines(entry))
                    {
                        if (string.IsNullOrWhiteSpace(line))
                            continue;
                        bool isCarrierLine = line.Contains("\"Carrier", StringComparison.Ordinal);
                        bool isEngineerLine = !isCarrierLine && line.Contains("\"EngineerProgress\"", StringComparison.Ordinal);
                        if (!isCarrierLine && !isEngineerLine)
                            continue;
                        try
                        {
                            using var doc = JsonDocument.Parse(line);
                            var root = doc.RootElement;
                            if (!root.TryGetProperty("event", out var evtProp) || evtProp.ValueKind != JsonValueKind.String)
                                continue;
                            string evt = evtProp.GetString() ?? "";
                            if ((isEngineerLine && string.Equals(evt, "EngineerProgress", StringComparison.Ordinal)) || isCarrierLine)
                                _engine.ApplyHistoricalRestoreLine(evt, root);
                        }
                        catch (JsonException)
                        {
                        }
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    private static string DecodeTrimmedJournalLine(ReadOnlySpan<byte> span)
    {
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            span = span[3..];
        if (span.Length > 0 && span[^1] == (byte)'\r')
            span = span[..^1];
        if (span.IsEmpty)
            return "";
        string line = Encoding.UTF8.GetString(span);
        return line.Length > 0 && line[0] == '\uFEFF' ? line.TrimStart('\uFEFF') : line;
    }

    private const int MaxJournalLineBytes = 4 * 1024 * 1024;

    private static IEnumerable<(string Line, long EndPosition)> ReadCompleteJournalLines(FileStream stream)
    {
        MemoryStream? pendingLine = null;
        bool discardingOverflowLine = false;
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            long bufferStart = stream.Position;
            int bytesRead;
            while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                int start = 0;
                for (int i = 0; i < bytesRead; i++)
                {
                    if (buffer[i] != (byte)'\n') continue;
                    if (discardingOverflowLine)
                    {
                        discardingOverflowLine = false;
                        pendingLine?.SetLength(0);
                        yield return ("", bufferStart + i + 1);
                        start = i + 1;
                        continue;
                    }
                    string line;
                    if (pendingLine is not null && pendingLine.Length > 0)
                    {
                        int segmentLen = i - start;
                        if (pendingLine.Length + segmentLen > MaxJournalLineBytes)
                        {
                            pendingLine.SetLength(0);
                            yield return ("", bufferStart + i + 1);
                            start = i + 1;
                            continue;
                        }
                        pendingLine.Write(buffer, start, segmentLen);
                        line = DecodeTrimmedJournalLine(pendingLine.GetBuffer().AsSpan(0, (int)pendingLine.Length));
                        pendingLine.SetLength(0);
                    }
                    else
                    {
                        int segmentLen = i - start;
                        if (segmentLen > MaxJournalLineBytes)
                        {
                            yield return ("", bufferStart + i + 1);
                            start = i + 1;
                            continue;
                        }
                        line = DecodeTrimmedJournalLine(buffer.AsSpan(start, segmentLen));
                    }
                    yield return (line, bufferStart + i + 1);
                    start = i + 1;
                }
                if (start < bytesRead && !discardingOverflowLine)
                {
                    int remaining = bytesRead - start;
                    pendingLine ??= new MemoryStream();
                    if (pendingLine.Length + remaining > MaxJournalLineBytes)
                    {
                        discardingOverflowLine = true;
                        pendingLine.SetLength(0);
                    }
                    else
                    {
                        pendingLine.Write(buffer, start, remaining);
                    }
                }
                bufferStart += bytesRead;
            }
            // The trailing incomplete line without a newline remains pending until the game finishes writing it.
        }
        finally
        {
            pendingLine?.Dispose();
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static FileInfo? FindLatestJournalFileInfo(string folder, bool folderAlreadyVerified = false)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) || (!folderAlreadyVerified && JournalEventHelpers.HasReparsePointInPath(folder)))
            return null;

        FileInfo? best = null;
        foreach (var info in new DirectoryInfo(folder).EnumerateFiles("Journal.*.log"))
        {
            if (JournalEventHelpers.IsFileInfoReparsePoint(info))
                continue;
            if (best is null ||
                info.LastWriteTimeUtc > best.LastWriteTimeUtc ||
                (info.LastWriteTimeUtc == best.LastWriteTimeUtc &&
                 CompareJournalFileRecency(info.FullName, best.FullName) > 0))
            {
                best = info;
            }
        }
        return best;
    }

    private string ResolveCommanderFidFromJournalOrConfig(string folder, string journalPath)
    {
        if (!string.IsNullOrEmpty(journalPath) &&
            TryResolveJournalSessionFid(folder, journalPath, out string fid) &&
            !string.IsNullOrEmpty(fid))
        {
            return fid;
        }

        string stateFid = CommanderProfileService.SanitizeFid(_engine.RawState.CommanderFid);
        if (!string.IsNullOrEmpty(stateFid))
            return stateFid;

        return CommanderProfileService.SanitizeFid(ReadConfig(static c => c.ActiveCommanderFid));
    }

    internal static bool TryResolveJournalSessionFid(string folder, string journalPath, out string fid)
    {
        fid = "";
        if (string.IsNullOrWhiteSpace(journalPath))
            return false;

        if (CommanderProfileService.TryReadJournalHeader(journalPath, out fid, out _, out _, out _) &&
            !string.IsNullOrEmpty(fid))
        {
            return true;
        }

        // Continuation logs (.02.log+) start with a Continued header without FID; fall back to .01.log of the same session.
        if (TryParseJournalContinuationPart(journalPath, out string sessionPrefix, out int part) && part > 1)
        {
            string partOnePath = Path.Combine(folder, $"{sessionPrefix}.01.log");
            if (File.Exists(partOnePath) &&
                CommanderProfileService.TryReadJournalHeader(partOnePath, out fid, out _, out _, out _) &&
                !string.IsNullOrEmpty(fid))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool TryResolveJournalSessionFid(
        string folder,
        JournalSourceEntry entry,
        IReadOnlyList<JournalSourceEntry>? cachedEntries,
        out string fid)
    {
        fid = "";
        if (entry is null)
            return false;

        if (JournalArchiverService.TryReadJournalHeader(entry, out fid, out _, out _, out _) &&
            !string.IsNullOrEmpty(fid))
        {
            return true;
        }

        if (TryParseJournalContinuationPart(entry.FileName, out string sessionPrefix, out int part) && part > 1)
        {
            string partOneName = $"{sessionPrefix}.01.log";
            JournalSourceEntry? partOne = cachedEntries?.FirstOrDefault(e =>
                    string.Equals(e.FileName, partOneName, StringComparison.OrdinalIgnoreCase))
                ?? JournalArchiverService.TryFindJournalByName(folder, partOneName, includeArchives: true);

            if (partOne is not null &&
                JournalArchiverService.TryReadJournalHeader(partOne, out fid, out _, out _, out _) &&
                !string.IsNullOrEmpty(fid))
            {
                return true;
            }
        }

        return false;
    }

    internal static int CompareJournalFileRecency(string pathA, string pathB)
    {
        if (TryParseJournalContinuationPart(pathA, out string prefA, out int partA) &&
            TryParseJournalContinuationPart(pathB, out string prefB, out int partB) &&
            string.Equals(prefA, prefB, StringComparison.OrdinalIgnoreCase))
        {
            return partA.CompareTo(partB);
        }
        return string.Compare(Path.GetFileName(pathA), Path.GetFileName(pathB), StringComparison.OrdinalIgnoreCase);
    }

    private static List<FileInfo> FindPriorContinuationParts(string folder, string sessionPrefix, int maxPartExclusive, bool folderAlreadyVerified = false)
    {
        var list = new List<(int Part, FileInfo Info)>();
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) || (!folderAlreadyVerified && JournalEventHelpers.HasReparsePointInPath(folder)))
            return new List<FileInfo>();
        foreach (var info in new DirectoryInfo(folder).EnumerateFiles("Journal.*.log"))
        {
            if (JournalEventHelpers.IsFileInfoReparsePoint(info))
                continue;
            if (TryParseJournalContinuationPart(info.FullName, out string prefix, out int part) &&
                part < maxPartExclusive &&
                string.Equals(prefix, sessionPrefix, StringComparison.OrdinalIgnoreCase))
            {
                list.Add((part, info));
            }
        }
        list.Sort(static (a, b) => a.Part.CompareTo(b.Part));
        return list.Select(static x => x.Info).ToList();
    }

    internal static bool TryParseJournalContinuationPart(string path, out string sessionPrefix, out int partNumber)
    {
        sessionPrefix = "";
        partNumber = 0;
        if (string.IsNullOrEmpty(path))
            return false;
        string stem = Path.GetFileNameWithoutExtension(path);
        int dot = stem.LastIndexOf('.');
        if (dot <= 0 || dot + 1 >= stem.Length)
            return false;
        if (!int.TryParse(stem.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out partNumber) || partNumber < 0)
            return false;
        sessionPrefix = stem[..dot];
        return true;
    }

    private static bool IsJournalContinuationPart(string previousPath, string nextPath) =>
        TryParseJournalContinuationPart(previousPath, out string prevPrefix, out _) &&
        TryParseJournalContinuationPart(nextPath, out string nextPrefix, out _) &&
        string.Equals(prevPrefix, nextPrefix, StringComparison.OrdinalIgnoreCase);

    public static bool IsScoopableStarClass(string? starClass) =>
        TelemetryStateEngine.IsScoopableStarClass(starClass);

    public static bool IsHazardousStarClass(string? starClass) =>
        TelemetryStateEngine.IsHazardousStarClass(starClass);

    public static bool IsJournalEventHandled(string evt, JsonElement root) =>
        TelemetryStateEngine.IsJournalEventHandled(evt, root);

    public void ResetMiningSession()
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        var batch = new PendingDispatchBatch();
        lock (_refreshLock)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _engine.ResetMiningSession();
            PreparePublishLocked(batch);
        }
        DispatchPendingEvents(batch);
    }

    public void ResetCombatSession()
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        var batch = new PendingDispatchBatch();
        lock (_refreshLock)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _engine.ResetCombatSession();
            PreparePublishLocked(batch);
        }
        DispatchPendingEvents(batch);
    }

    public static List<JournalEntryItem> LoadHistoricalJournal(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new List<JournalEntryItem>();

        var fi = new FileInfo(filePath);
        return LoadHistoricalJournal(new JournalSourceEntry(
            fi.Name,
            new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero),
            fi.Length,
            fi.FullName,
            null,
            null));
    }

    public static List<JournalEntryItem> LoadHistoricalJournal(JournalSourceEntry? entry)
    {
        var entries = new List<JournalEntryItem>();
        if (entry is null)
            return entries;

        try
        {
            foreach (string line in JournalArchiverService.ReadJournalLines(entry))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    string evt = TelemetryStateEngine.ReadJsonString(root, "event");
                    if (string.IsNullOrWhiteSpace(evt))
                        continue;
                    string ts = TelemetryStateEngine.ReadJsonTimestamp(root, "timestamp")?.ToLocalTime().ToString("HH:mm:ss") ?? "";
                    string summary = BuildGenericHistoricalSummary(evt, root);
                    entries.Add(new JournalEntryItem
                    {
                        Timestamp = ts,
                        EventType = evt,
                        Summary = summary
                    });
                }
                catch
                {
                    // Ignore malformed line
                }
            }
        }
        catch
        {
            // Ignore access errors
        }

        entries.Reverse();
        return entries;
    }

    private static readonly string[] GenericHistoricalCandidateKeys =
    {
        "StarSystem", "StationName", "BodyName", "Name_Localised", "Name",
        "Species_Localised", "Type_Localised", "Ship_Localised", "Ship",
        "Target_Localised", "Faction", "Message_Localised", "Message"
    };

    private static string BuildGenericHistoricalSummary(string evt, JsonElement root)
    {
        var parts = new List<string>();
        foreach (string key in GenericHistoricalCandidateKeys)
        {
            string val = TelemetryStateEngine.ReadJsonString(root, key);
            if (!string.IsNullOrWhiteSpace(val) && !parts.Contains(val, StringComparer.OrdinalIgnoreCase))
            {
                parts.Add(val);
                if (parts.Count >= 3)
                    break;
            }
        }

        if (JsonElementExtensions.GetLong(root, "TotalReward") is long tr && tr > 0)
            parts.Add($"{tr:N0} CR");
        else if (JsonElementExtensions.GetLong(root, "Reward") is long rw && rw > 0)
            parts.Add($"{rw:N0} CR");
        else if (JsonElementExtensions.GetLong(root, "TotalEarnings") is long te && te > 0)
            parts.Add($"{te:N0} CR");

        return parts.Count > 0 ? string.Join(" · ", parts) : evt;
    }
}
