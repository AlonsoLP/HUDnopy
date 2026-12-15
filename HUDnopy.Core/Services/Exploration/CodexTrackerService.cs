// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/Exploration/CodexTrackerService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Tracks CodexEntry discoveries across all 42 Galactic Regions
//              with historical ZIP journal scanning and per-CMDR FID storage.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Aggregates Codex discoveries per galactic sector (all 42 regions), highlighting unlogged
/// phenomenon/biology categories in the commander's current sector.
/// </summary>
public sealed class CodexTrackerService : ICommanderScopedService, IDisposable
{
    public const string FileName = "codex-tracker.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private sealed record CodexPersistedState(
        string LastRegion,
        int HistoricalFilesScanned,
        List<CodexDiscoveredEntry> Entries);

    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Func<string>? _getLanguage;
    private readonly Lock _syncLock = new();
    private readonly Lock _ioLock = new();

    private readonly Dictionary<string, CodexDiscoveredEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private string _storagePath;
    private string _lastRegion = "Inner Orion Spur";
    private int _historicalFilesScanned;
    private int _disposed;

    public event Action? Changed;

    public CodexTrackerService(
        string? storageDirectory,
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents,
        Func<string>? getLanguage = null)
    {
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _getLanguage = getLanguage;
        _storagePath = string.IsNullOrWhiteSpace(storageDirectory)
            ? HttpClientHeaderDefaults.GetRoamingDataPath(FileName)
            : Path.Combine(Path.GetFullPath(storageDirectory.Trim()), FileName);

        LoadFromDisk();
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
    }

    public void SwitchCommanderDirectory(string? commanderDirectory, bool isInitialAdoption = false)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(commanderDirectory))
            return;

        string targetPath = Path.Combine(Path.GetFullPath(commanderDirectory.Trim()), FileName);
        string currentPath;
        lock (_syncLock) currentPath = _storagePath;
        if (string.Equals(currentPath, targetPath, StringComparison.OrdinalIgnoreCase))
            return;

        string? jsonToAdopt = null;
        lock (_ioLock)
        {
            var loaded = File.Exists(targetPath) ? ReadFromDisk(targetPath) : null;
            lock (_syncLock)
            {
                _storagePath = targetPath;
                if (loaded is not null)
                {
                    ApplyPersistedLocked(loaded);
                }
                else if (isInitialAdoption && _entries.Count > 0)
                {
                    jsonToAdopt = SerializeLocked();
                }
                else if (!isInitialAdoption)
                {
                    _entries.Clear();
                    _lastRegion = "Inner Orion Spur";
                    _historicalFilesScanned = 0;
                }
            }

            if (jsonToAdopt is not null)
            {
                try { JournalEventHelpers.AtomicWriteUtf8File(targetPath, jsonToAdopt); }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("CodexTracker", $"Failed adopting codex: {ex.Message}"); }
            }
        }

        PublishChanged();
    }

    public async Task<CodexTrackerSnapshot> ScanHistoricalCodexAsync(string? journalFolderPath, string? commanderFid, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(journalFolderPath))
            return GetSnapshot();

        string expectedStoragePath;
        lock (_syncLock) expectedStoragePath = _storagePath;

        var refs = JournalArchiverService.EnumerateAllJournals(journalFolderPath);
        string fidNorm = (commanderFid ?? "").Trim();
        var scannedEntries = new List<CodexDiscoveredEntry>();
        string latestRegion = "";
        int filesScanned = 0;

        await Task.Run(() =>
        {
            DateTimeOffset fallbackNow = DateTimeOffset.UtcNow;
            foreach (var jref in refs.OrderBy(static r => r.LastWriteUtc))
            {
                ct.ThrowIfCancellationRequested();
                bool matchFid = string.IsNullOrEmpty(fidNorm);
                if (!matchFid &&
                    EliteFileWatcherService.TryResolveJournalSessionFid(journalFolderPath, jref, refs, out string fileFid) &&
                    string.Equals(fileFid, fidNorm, StringComparison.OrdinalIgnoreCase))
                {
                    matchFid = true;
                }
                if (!matchFid)
                    continue;

                filesScanned++;
                foreach (string line in JournalArchiverService.ReadJournalLines(jref, ct))
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(line) || line[0] != '{' || !line.Contains("\"CodexEntry\"", StringComparison.Ordinal))
                        continue;

                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var parsed = TryParseCodexEntry(doc.RootElement, fallbackNow);
                        if (parsed is not null)
                        {
                            scannedEntries.Add(parsed);
                            latestRegion = parsed.Region;
                        }
                    }
                    catch (JsonException)
                    {
                        // Ignore malformed line
                    }
                }
            }
        }, ct).ConfigureAwait(false);

        lock (_ioLock)
        {
            string path;
            string json;
            lock (_syncLock)
            {
                if (Volatile.Read(ref _disposed) != 0 ||
                    !string.Equals(_storagePath, expectedStoragePath, StringComparison.OrdinalIgnoreCase))
                {
                    return GetSnapshot();
                }

                _historicalFilesScanned = Math.Max(_historicalFilesScanned, filesScanned);
                foreach (var e in scannedEntries)
                    _entries[$"{e.Region}|{e.Name}"] = e;
                if (!string.IsNullOrWhiteSpace(latestRegion))
                    _lastRegion = latestRegion;
                path = _storagePath;
                json = SerializeLocked();
            }

            WriteToDiskLocked(path, json);
        }

        PublishChanged();
        return GetSnapshot();
    }

    public CodexTrackerSnapshot GetSnapshot(bool hideSensitiveLocation = false, string? language = null)
    {
        string lang = !string.IsNullOrWhiteSpace(language) ? language : (_getLanguage?.Invoke() ?? "en-GB");
        var flight = FlightTranslations.ForLanguage(lang);
        ShipState state = _fileWatcher.State;

        string lastReg;
        int filesScanned;
        List<CodexDiscoveredEntry> entriesCopy;
        lock (_syncLock)
        {
            lastReg = _lastRegion;
            filesScanned = _historicalFilesScanned;
            entriesCopy = _entries.Values.ToList();
        }

        string currentRegion = GalacticCodexCatalog.InferRegionFromStarPos(state, lastReg);
        var byRegion = entriesCopy
            .GroupBy(static e => e.Region, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var rows = new List<CodexRegionProgressRow>(GalacticCodexCatalog.All42Regions.Length);
        int visitedRegions = 0;

        foreach (string reg in GalacticCodexCatalog.All42Regions)
        {
            byRegion.TryGetValue(reg, out var list);
            int count = list?.Count ?? 0;
            if (count > 0)
                visitedRegions++;

            int bucketsHit = 0;
            var missing = new List<string>();
            foreach (var bucket in GalacticCodexCatalog.CoreChecklist)
            {
                bool hit = list is not null && list.Any(e =>
                    bucket.Keywords.Any(kw =>
                        e.Category.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                        e.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)));
                if (hit) bucketsHit++;
                else missing.Add(bucket.Label);
            }

            int totalBuckets = GalacticCodexCatalog.CoreChecklist.Length;
            double pct = Math.Round((double)bucketsHit / totalBuckets * 100.0, 0);
            bool isCur = string.Equals(reg, currentRegion, StringComparison.OrdinalIgnoreCase);
            rows.Add(new CodexRegionProgressRow(
                RegionName: reg,
                DiscoveredCount: count,
                TargetChecklistCount: totalBuckets,
                CompletionPercent: pct,
                MissingHighlights: missing.Count == 0 ? "✓ Core complete" : string.Join(", ", missing),
                IsCurrentRegion: isCur));
        }

        // Order current region first, then discovered regions descending, then canonical alphabetical
        var ordered = rows
            .OrderByDescending(static r => r.IsCurrentRegion)
            .ThenByDescending(static r => r.DiscoveredCount)
            .ThenBy(static r => r.RegionName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var curRow = ordered.FirstOrDefault(static r => r.IsCurrentRegion);
        string curMissing = curRow?.MissingHighlights ?? "—";

        string fmt = flight.TryGetValue("codexSummaryFmt", out var sf)
            ? sf
            : "{0} · {1} discoveries across {2}/42 regions · Missing here: {3}";
        string summary = string.Format(
            CultureInfo.InvariantCulture,
            fmt,
            currentRegion,
            entriesCopy.Count,
            visitedRegions,
            curMissing);

        return new CodexTrackerSnapshot(
            CurrentRegion: currentRegion,
            TotalDiscoveredEntries: entriesCopy.Count,
            RegionsVisitedCount: visitedRegions,
            TotalRegions: GalacticCodexCatalog.All42Regions.Length,
            HistoricalFilesScanned: filesScanned,
            CurrentRegionMissingSummary: curMissing,
            Summary: summary,
            Regions: ordered);
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (Volatile.Read(ref _disposed) != 0 || ev.IsHistorical || ev.IsReplay || _fileWatcher.IsReplayMode)
            return;

        if (!string.Equals(ev.EventType, "CodexEntry", StringComparison.OrdinalIgnoreCase))
            return;

        var parsed = TryParseCodexEntry(ev.Data, ev.Timestamp);
        if (parsed is null)
            return;

        lock (_ioLock)
        {
            string path;
            string json;
            lock (_syncLock)
            {
                _entries[$"{parsed.Region}|{parsed.Name}"] = parsed;
                _lastRegion = parsed.Region;
                path = _storagePath;
                json = SerializeLocked();
            }

            WriteToDiskLocked(path, json);
        }

        PublishChanged();
    }

    private static CodexDiscoveredEntry? TryParseCodexEntry(JsonElement root, DateTimeOffset fallbackTs)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;
        string rawReg = JsonElementExtensions.GetStr(root, "Region_Localised") ?? JsonElementExtensions.GetStr(root, "Region") ?? "";
        string name = JsonElementExtensions.GetStr(root, "Name_Localised") ?? JsonElementExtensions.GetStr(root, "Name") ?? "";
        if (string.IsNullOrWhiteSpace(name))
            return null;

        string region = GalacticCodexCatalog.NormalizeRegionName(rawReg);
        string cat = JsonElementExtensions.GetStr(root, "Category_Localised") ?? JsonElementExtensions.GetStr(root, "Category") ?? "Phenomena";
        string sys = JsonElementExtensions.GetStr(root, "System") ?? "—";
        DateTimeOffset ts = root.TryGetProperty("timestamp", out var tsEl) &&
                            tsEl.ValueKind == JsonValueKind.String &&
                            DateTimeOffset.TryParse(tsEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedTs)
            ? parsedTs
            : fallbackTs;

        return new CodexDiscoveredEntry(region, cat, name, sys, ts);
    }

    private string SerializeLocked() => JsonSerializer.Serialize(
        new CodexPersistedState(_lastRegion, _historicalFilesScanned, _entries.Values.ToList()),
        JsonOptions);

    private void ApplyPersistedLocked(CodexPersistedState s)
    {
        _lastRegion = !string.IsNullOrWhiteSpace(s.LastRegion) ? s.LastRegion.Trim() : "Inner Orion Spur";
        _historicalFilesScanned = Math.Max(0, s.HistoricalFilesScanned);
        _entries.Clear();
        if (s.Entries is not null)
        {
            foreach (var e in s.Entries)
            {
                if (e is null || string.IsNullOrWhiteSpace(e.Name))
                    continue;

                var normalized = e with
                {
                    Region = string.IsNullOrWhiteSpace(e.Region) ? "Inner Orion Spur" : e.Region.Trim(),
                    Category = string.IsNullOrWhiteSpace(e.Category) ? "Phenomena" : e.Category.Trim(),
                    Name = e.Name.Trim(),
                    SystemName = e.SystemName ?? "—"
                };
                _entries[$"{normalized.Region}|{normalized.Name}"] = normalized;
            }
        }
    }

    private void LoadFromDisk()
    {
        string path;
        lock (_syncLock) path = _storagePath;
        var loaded = ReadFromDisk(path);
        if (loaded is null) return;
        lock (_syncLock) ApplyPersistedLocked(loaded);
    }

    private CodexPersistedState? ReadFromDisk(string path)
    {
        lock (_ioLock)
        {
            try
            {
                if (!File.Exists(path)) return null;
                return JsonSerializer.Deserialize<CodexPersistedState>(File.ReadAllText(path), JsonOptions);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("CodexTracker", $"Failed reading '{path}': {ex.Message}");
                return null;
            }
        }
    }

    private static void WriteToDiskLocked(string path, string json)
    {
        try { JournalEventHelpers.AtomicWriteUtf8File(path, json); }
        catch (Exception ex) { AppDiagnosticsLogger.Warn("CodexTracker", $"Failed saving '{path}': {ex.Message}"); }
    }

    private void PublishChanged()
    {
        foreach (var handler in Delegate.EnumerateInvocationList(Changed))
        {
            try { handler(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("CodexTracker", $"Changed subscriber failed: {ex.Message}"); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
    }
}
