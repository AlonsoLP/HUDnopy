// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/Telemetry/EliteFileWatcherService.Journal.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Disk Journal log tailing, rotation handling, and historical Journal file scanning.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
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
    private void ReadLatestJournal(string folder)
    {
        try
        {
            var latest = new DirectoryInfo(folder).EnumerateFiles("Journal.*.log")
                .OrderByDescending(static info => info.LastWriteTimeUtc)
                .ThenByDescending(static info => info.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault()?.FullName;

            if (latest == null) return;

            if (!string.Equals(latest, _currentJournalFile, StringComparison.OrdinalIgnoreCase))
            {
                bool isContinuationPart = IsJournalContinuationPart(_currentJournalFile, latest);
                if (isContinuationPart &&
                    string.Compare(Path.GetFileName(latest), Path.GetFileName(_currentJournalFile), StringComparison.OrdinalIgnoreCase) < 0)
                {
                    latest = _currentJournalFile;
                }
                else
                {
                    if (!string.IsNullOrEmpty(_currentJournalFile) && File.Exists(_currentJournalFile))
                    {
                        try
                        {
                            using var prevFs = new FileStream(_currentJournalFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                            if (prevFs.Length > _lastJournalPosition)
                            {
                                prevFs.Seek(_lastJournalPosition, SeekOrigin.Begin);
                                string prevName = Path.GetFileName(_currentJournalFile);
                                foreach (var (line, endPosition) in ReadCompleteJournalLines(prevFs))
                                {
                                    _engine.ApplyJournalLine(line, $"Journal:{prevName}:{endPosition}", isHistorical: false);
                                    _lastJournalPosition = endPosition;
                                }
                            }
                        }
                        catch
                        {
                            // Ignore tail-drain I/O races on rotated file
                        }
                    }

                    _currentJournalFile = latest;
                    _lastJournalPosition = 0;
                    _engine.OnJournalFileRotated(isContinuationPart);
                }
            }

            using var fs = new FileStream(latest, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < _lastJournalPosition) _lastJournalPosition = 0;
            fs.Seek(_lastJournalPosition, SeekOrigin.Begin);

            bool isInitialReplay = _lastJournalPosition == 0 && !_hasCompletedInitialJournalLoad;
            if (isInitialReplay)
                RestoreCarrierHistoryFromRecentJournals(folder, latest);
            string journalFileName = Path.GetFileName(latest);
            foreach (var (line, endPosition) in ReadCompleteJournalLines(fs))
            {
                _engine.ApplyJournalLine(line, $"Journal:{journalFileName}:{endPosition}", isInitialReplay);
                _lastJournalPosition = endPosition;
            }
            _hasCompletedInitialJournalLoad = true;

            if (_engine.FlushPendingJournalBatch() || !string.IsNullOrWhiteSpace(_engine.CurrentSystemAddress))
            {
                if (_engine.CurrentSystemAddress is { Length: > 0 } sysAddr)
                    RestoreExplorationBodyHistory(folder, sysAddr);
            }
        }
        catch
        {
            // Ignore concurrent file access errors
        }
    }

    /// <summary>
    /// Scans recent historical Journal files on initial startup so the commander's last known
    /// <c>CarrierStats</c> (name, callsign, tritium fuel, balance, reserve, capacity, docking access)
    /// is populated immediately even when the current session's Journal only contains <c>CarrierLocation</c>.
    /// </summary>
    private void RestoreCarrierHistoryFromRecentJournals(string folder, string latestJournalPath)
    {
        try
        {
            var recentJournals = new DirectoryInfo(folder)
                .EnumerateFiles("Journal.*.log")
                .Where(f => !string.Equals(f.FullName, latestJournalPath, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(static f => f.LastWriteTimeUtc)
                .Take(20)
                .OrderBy(static f => f.LastWriteTimeUtc)
                .ToList();

            foreach (var journalInfo in recentJournals)
            {
                try
                {
                    using var stream = new FileStream(journalInfo.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    foreach (var (line, _) in ReadCompleteJournalLines(stream))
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

    private static IEnumerable<(string Line, long EndPosition)> ReadCompleteJournalLines(FileStream stream)
    {
        using var pendingLine = new MemoryStream();
        var buffer = new byte[8192];
        long bufferStart = stream.Position;
        int bytesRead;
        while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            int start = 0;
            for (int i = 0; i < bytesRead; i++)
            {
                if (buffer[i] != (byte)'\n') continue;
                pendingLine.Write(buffer, start, i - start);
                string line = Encoding.UTF8.GetString(pendingLine.GetBuffer(), 0, (int)pendingLine.Length)
                    .TrimEnd('\r').TrimStart('\uFEFF');
                yield return (line, bufferStart + i + 1);
                pendingLine.SetLength(0);
                start = i + 1;
            }
            pendingLine.Write(buffer, start, bytesRead - start);
            bufferStart += bytesRead;
        }
        // The trailing incomplete line without a newline remains pending until the game finishes writing it.
    }

    private static bool IsJournalContinuationPart(string previousPath, string nextPath)
    {
        if (string.IsNullOrEmpty(previousPath) || string.IsNullOrEmpty(nextPath))
            return false;
        string prevName = Path.GetFileNameWithoutExtension(previousPath);
        string nextName = Path.GetFileNameWithoutExtension(nextPath);
        int prevDot = prevName.LastIndexOf('.');
        int nextDot = nextName.LastIndexOf('.');
        if (prevDot <= 0 || nextDot <= 0)
            return false;
        return string.Equals(prevName[..prevDot], nextName[..nextDot], StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsScoopableStarClass(string? starClass) =>
        TelemetryStateEngine.IsScoopableStarClass(starClass);

    public static bool IsHazardousStarClass(string? starClass) =>
        TelemetryStateEngine.IsHazardousStarClass(starClass);

    public static bool IsJournalEventHandled(string evt, JsonElement root) =>
        TelemetryStateEngine.IsJournalEventHandled(evt, root);

    public void ResetMiningSession()
    {
        lock (_refreshLock)
        {
            _engine.ResetMiningSession();
            PublishState();
        }
    }

    public void ResetCombatSession()
    {
        lock (_refreshLock)
        {
            _engine.ResetCombatSession();
            PublishState();
        }
    }

    public static List<JournalEntryItem> LoadHistoricalJournal(string filePath)
    {
        var entries = new List<JournalEntryItem>();
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return entries;

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            foreach (var (line, _) in ReadCompleteJournalLines(fs))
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

    private static string BuildGenericHistoricalSummary(string evt, JsonElement root)
    {
        string[] candidateKeys =
        {
            "StarSystem", "StationName", "BodyName", "Name_Localised", "Name",
            "Species_Localised", "Type_Localised", "Ship_Localised", "Ship",
            "Target_Localised", "Faction", "Message_Localised", "Message"
        };
        var parts = new List<string>();
        foreach (string key in candidateKeys)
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
