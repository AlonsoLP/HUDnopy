// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Telemetry/EliteFileWatcherService.Exploration.cs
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
using System.Threading;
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
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _isReplayMode) != 0 || string.IsNullOrWhiteSpace(systemName) || bodies.Count == 0)
            return;

        PendingDispatchBatch? batch = null;
        lock (_refreshLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _isReplayMode) != 0)
                return;
            if (_engine.SyncEdsmSystemBodies(systemName, systemAddress, bodies))
            {
                batch = new PendingDispatchBatch();
                PreparePublishLocked(batch);
            }
        }
        if (batch is not null)
            DispatchPendingEvents(batch);
    }

    /// <summary>
    /// Merges Spansh system dump bodies into the canonical ExplorationBodies list without duplicating
    /// locally scanned bodies. Passing null (e.g. when Spansh is disabled) purges Spansh-only rows
    /// while preserving all local Journal scans intact.
    /// </summary>
    public void SyncSpanshSystemBodies(SpanshSystemSnapshot? snapshot)
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _isReplayMode) != 0)
            return;

        PendingDispatchBatch? batch = null;
        lock (_refreshLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _isReplayMode) != 0)
                return;
            if (_engine.SyncSpanshSystemBodies(snapshot))
            {
                batch = new PendingDispatchBatch();
                PreparePublishLocked(batch);
            }
        }
        if (batch is not null)
            DispatchPendingEvents(batch);
    }

    private void RestoreExplorationBodyHistory(string folder, string systemAddress)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            Volatile.Read(ref _isReplayMode) != 0 ||
            !_engine.TryMarkExplorationHistoryRequested(systemAddress))
        {
            return;
        }

        string excludedJournalFile = _currentJournalFile;
        string activeFid = ResolveCommanderFidFromJournalOrConfig(folder, excludedJournalFile);
        _ = Task.Run(() => RestoreExplorationBodyHistoryAsync(folder, systemAddress, excludedJournalFile, activeFid));
    }

    private void RestoreExplorationBodyHistoryAsync(string folder, string systemAddress, string excludedJournalFile, string activeFid)
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _isReplayMode) != 0)
        {
            lock (_refreshLock)
                _engine.ClearExplorationHistoryRequested(systemAddress);
            return;
        }

        IReadOnlyList<JournalSourceEntry> allEntries;
        JournalSourceEntry[] journals;
        try
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                return;

            string excludedName = string.IsNullOrWhiteSpace(excludedJournalFile) ? "" : Path.GetFileName(excludedJournalFile);
            allEntries = JournalArchiverService.EnumerateAllJournals(folder, includeArchives: true);
            journals = allEntries
                .Where(e => string.IsNullOrEmpty(excludedName) || !string.Equals(e.FileName, excludedName, StringComparison.OrdinalIgnoreCase))
                .Take(40)
                .Reverse()
                .ToArray();
        }
        catch (Exception ex)
        {
            lock (_refreshLock)
                _engine.ClearExplorationHistoryRequested(systemAddress);
            AppDiagnosticsLogger.Warn("FileWatcher.Exploration", $"Could not enumerate journals in '{folder}' for exploration restore: {ex.Message}");
            return;
        }

        if (journals.Length == 0)
            return;

        bool hadReadError = false;
        var restoredEvents = new List<(string EventType, JsonElement Data)>();
        foreach (var journalEntry in journals)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _isReplayMode) != 0)
            {
                lock (_refreshLock)
                    _engine.ClearExplorationHistoryRequested(systemAddress);
                return;
            }

            if (!string.IsNullOrEmpty(activeFid) &&
                TryResolveJournalSessionFid(folder, journalEntry, allEntries, out string journalFid) &&
                !string.IsNullOrEmpty(journalFid) &&
                !string.Equals(journalFid, activeFid, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                foreach (string line in JournalArchiverService.ReadJournalLines(journalEntry))
                {
                    if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _isReplayMode) != 0)
                    {
                        lock (_refreshLock)
                            _engine.ClearExplorationHistoryRequested(systemAddress);
                        return;
                    }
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
                        Debug.WriteLine($"Could not parse exploration history line: {journalEntry.FileName}");
                    }
                }
            }
            catch (Exception ex)
            {
                hadReadError = true;
                AppDiagnosticsLogger.Warn("FileWatcher.Exploration", $"Could not read historical Journal for exploration restore ({journalEntry.FileName}): {ex.Message}");
            }
        }

        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _isReplayMode) != 0)
        {
            lock (_refreshLock)
                _engine.ClearExplorationHistoryRequested(systemAddress);
            return;
        }

        if (restoredEvents.Count == 0)
        {
            if (hadReadError)
            {
                lock (_refreshLock)
                    _engine.ClearExplorationHistoryRequested(systemAddress);
            }
            return;
        }

        PendingDispatchBatch? batch = null;
        lock (_refreshLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _isReplayMode) != 0)
            {
                _engine.ClearExplorationHistoryRequested(systemAddress);
                return;
            }

            if (_engine.CompleteExplorationHistoryRestore(systemAddress, restoredEvents))
            {
                batch = new PendingDispatchBatch();
                PreparePublishLocked(batch);
            }
        }
        if (batch is not null)
            DispatchPendingEvents(batch);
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
