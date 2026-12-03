// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/Telemetry/EliteFileWatcherService.Exploration.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Disk history restoration and external exploration body synchronization facade.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Disk history restoration and external exploration body synchronization facade.
/// </summary>
public partial class EliteFileWatcherService
{
    /// <summary>
    /// Merges EDSM system bodies into the canonical ExplorationBodies list as a fallback when Spansh
    /// is disabled or missing a body, without ever duplicating or overwriting Local or Spansh rows.
    /// </summary>
    public void SyncEdsmSystemBodies(string systemName, string? systemAddress, IReadOnlyList<SpanshBodySummary> bodies)
    {
        if (string.IsNullOrWhiteSpace(systemName) || bodies.Count == 0)
            return;

        lock (_refreshLock)
        {
            if (_engine.SyncEdsmSystemBodies(systemName, systemAddress, bodies))
                PublishState();
        }
    }

    /// <summary>
    /// Merges Spansh system dump bodies into the canonical ExplorationBodies list without duplicating
    /// locally scanned bodies. Passing null (e.g. when Spansh is disabled) purges Spansh-only rows
    /// while preserving all local Journal scans intact.
    /// </summary>
    public void SyncSpanshSystemBodies(SpanshSystemSnapshot? snapshot)
    {
        lock (_refreshLock)
        {
            if (_engine.SyncSpanshSystemBodies(snapshot))
                PublishState();
        }
    }

    private void RestoreExplorationBodyHistory(string folder, string systemAddress)
    {
        if (!_engine.TryMarkExplorationHistoryRequested(systemAddress))
            return;

        string excludedJournalFile = _currentJournalFile;
        _ = Task.Run(() => RestoreExplorationBodyHistoryAsync(folder, systemAddress, excludedJournalFile));
    }

    private void RestoreExplorationBodyHistoryAsync(string folder, string systemAddress, string excludedJournalFile)
    {
        if (_disposed)
            return;

        FileInfo[] journals;
        try
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                return;

            journals = new DirectoryInfo(folder).EnumerateFiles("Journal.*.log")
                .Where(info => !string.Equals(info.FullName, excludedJournalFile, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(static info => info.LastWriteTimeUtc)
                .ThenByDescending(static info => info.Name, StringComparer.OrdinalIgnoreCase)
                .Take(40)
                .OrderBy(static info => info.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("FileWatcher.Exploration", $"Could not enumerate journals in '{folder}' for exploration restore: {ex.Message}");
            return;
        }

        if (journals.Length == 0)
            return;

        var restoredEvents = new List<(string EventType, JsonElement Data)>();
        foreach (var journalInfo in journals)
        {
            if (_disposed)
                return;

            string journalFile = journalInfo.FullName;
            try
            {
                using var stream = new FileStream(journalFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                foreach (var (line, _) in ReadCompleteJournalLines(stream))
                {
                    if (_disposed)
                        return;
                    if (string.IsNullOrWhiteSpace(line) ||
                        !line.Contains("SystemAddress", StringComparison.Ordinal) ||
                        !line.Contains(systemAddress, StringComparison.Ordinal))
                        continue;
                    try
                    {
                        using var document = JsonDocument.Parse(line);
                        var data = document.RootElement;
                        if (!data.TryGetProperty("event", out var eventProperty) ||
                            eventProperty.ValueKind != JsonValueKind.String ||
                            !string.Equals(GetJournalIdentifier(data, "SystemAddress"), systemAddress, StringComparison.Ordinal))
                            continue;

                        string eventType = eventProperty.GetString() ?? "";
                        if (eventType is "Scan" or "FSSBodySignals" or "SAASignalsFound" or
                            "SAAScanComplete" or "ScanOrganic" or "Location" or "Docked" or "SupercruiseExit")
                        {
                            restoredEvents.Add((eventType, data.Clone()));
                        }
                    }
                    catch (JsonException)
                    {
                        Debug.WriteLine($"Could not parse exploration history line: {journalFile}");
                    }
                }
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("FileWatcher.Exploration", $"Could not read historical Journal for exploration restore ({Path.GetFileName(journalFile)}): {ex.Message}");
            }
        }

        if (restoredEvents.Count == 0 || _disposed)
            return;

        lock (_refreshLock)
        {
            if (_disposed)
                return;

            if (_engine.CompleteExplorationHistoryRestore(systemAddress, restoredEvents))
                PublishState();
        }
    }

    private static string? GetJournalIdentifier(JsonElement data, params string[] propertyNames)
    {
        foreach (string propertyName in propertyNames)
        {
            if (!data.TryGetProperty(propertyName, out var value))
                continue;
            if (value.ValueKind == JsonValueKind.String)
                return value.GetString();
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long id))
                return id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return null;
    }
}
