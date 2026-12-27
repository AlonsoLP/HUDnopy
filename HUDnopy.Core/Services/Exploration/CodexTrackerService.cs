// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Exploration/CodexTrackerService.cs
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
    private const long MaxPersistedBytes = 4 * 1024 * 1024;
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
    private int _mutationVersion;
    private (int Version, string Region, bool HideLoc, string Lang, CodexTrackerSnapshot Snapshot)? _cachedSnapshot;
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
        StringComparison pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(currentPath, targetPath, pathCmp))
            return;

        string? jsonToAdopt = null;
        lock (_ioLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            lock (_syncLock)
            {
                if (string.Equals(_storagePath, targetPath, pathCmp))
                    return;
            }

            bool targetExists = File.Exists(targetPath);
            var loaded = targetExists ? ReadFromDiskLocked(targetPath) : null;
            List<CodexDiscoveredEntry>? adoptEntries = null;
            string adoptRegion = "Inner Orion Spur";
            int adoptScanned = 0;
            lock (_syncLock)
            {
                _storagePath = targetPath;
                _mutationVersion++;
                _cachedSnapshot = null;
                if (loaded is not null)
                {
                    ApplyPersistedLocked(loaded);
                }
                else if (!targetExists && isInitialAdoption && _entries.Count > 0)
                {
                    adoptEntries = _entries.Values.ToList();
                    adoptRegion = _lastRegion;
                    adoptScanned = _historicalFilesScanned;
                }
                else
                {
                    // Never overwrite an existing corrupt/oversized file; start clean in-memory.
                    _entries.Clear();
                    _lastRegion = "Inner Orion Spur";
                    _historicalFilesScanned = 0;
                }
            }

            if (adoptEntries is not null)
                jsonToAdopt = JsonSerializer.Serialize(new CodexPersistedState(adoptRegion, adoptScanned, adoptEntries), JsonOptions);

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

        string fidNorm = CommanderProfileService.SanitizeFid(commanderFid);
        var scannedEntries = new List<CodexDiscoveredEntry>();
        string latestRegion = "";
        DateTimeOffset latestTs = DateTimeOffset.MinValue;
        int filesScanned = 0;

        await Task.Run(() =>
        {
            var refs = JournalArchiverService.EnumerateAllJournals(journalFolderPath);
            refs.Reverse(); // EnumerateAllJournals returns newest-first; reverse for chronological O(N) order.
            DateTimeOffset fallbackNow = DateTimeOffset.UtcNow;
            var sessionFidCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var jref in refs)
            {
                ct.ThrowIfCancellationRequested();
                bool matchFid = string.IsNullOrEmpty(fidNorm);
                if (!matchFid)
                {
                    int partIdx = jref.FileName.LastIndexOf('.');
                    int secondDot = partIdx > 0 ? jref.FileName.LastIndexOf('.', partIdx - 1) : -1;
                    string sessionStem = secondDot > 0 ? jref.FileName[..secondDot] : jref.FileName;
                    string fileFid = JournalArchiverService.ResolveSessionCommanderFid(
                        sessionStem,
                        sessionFidCache,
                        () => EliteFileWatcherService.TryResolveJournalSessionFid(journalFolderPath, jref, refs, out string rf) ? rf : null);
                    if (!string.IsNullOrEmpty(fileFid) && string.Equals(fileFid, fidNorm, StringComparison.OrdinalIgnoreCase))
                        matchFid = true;
                }
                if (!matchFid)
                    continue;

                try
                {
                    bool readAny = false;
                    foreach (string line in JournalArchiverService.ReadJournalLines(jref, ct))
                    {
                        readAny = true;
                        ct.ThrowIfCancellationRequested();
                        if (string.IsNullOrWhiteSpace(line) || line[0] != '{' || !line.Contains("\"CodexEntry\"", StringComparison.Ordinal))
                            continue;

                        try
                        {
                            using var doc = JsonDocument.Parse(line);
                            var root = doc.RootElement;
                            if (root.ValueKind != JsonValueKind.Object ||
                                !string.Equals(JsonElementExtensions.GetStr(root, "event"), "CodexEntry", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            var parsed = TryParseCodexEntry(root, fallbackNow);
                            if (parsed is not null)
                            {
                                scannedEntries.Add(parsed);
                                if (parsed.TimestampUtc >= latestTs)
                                {
                                    latestTs = parsed.TimestampUtc;
                                    latestRegion = parsed.Region;
                                }
                            }
                        }
                        catch (JsonException)
                        {
                            // Ignore malformed line
                        }
                    }

                    if (readAny || jref.Length == 0)
                        filesScanned++;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    AppDiagnosticsLogger.Warn("CodexTracker", $"Skipping unreadable journal '{jref.FileName}': {ex.Message}");
                }
            }
        }, ct).ConfigureAwait(false);

        bool aborted = false;
        lock (_ioLock)
        {
            string path = "";
            List<CodexDiscoveredEntry>? snapshotEntries = null;
            string snapshotRegion = "";
            int snapshotScanned = 0;
            lock (_syncLock)
            {
                StringComparison pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (Volatile.Read(ref _disposed) != 0 ||
                    !string.Equals(_storagePath, expectedStoragePath, pathCmp))
                {
                    aborted = true;
                }
                else
                {
                    _historicalFilesScanned = Math.Max(_historicalFilesScanned, filesScanned);
                    DateTimeOffset existingMaxTs = DateTimeOffset.MinValue;
                    foreach (var existingEntry in _entries.Values)
                    {
                        if (existingEntry.TimestampUtc > existingMaxTs)
                            existingMaxTs = existingEntry.TimestampUtc;
                    }

                    foreach (var e in scannedEntries)
                    {
                        string key = $"{e.Region}|{e.Name}";
                        if (!_entries.TryGetValue(key, out var existing) || e.TimestampUtc >= existing.TimestampUtc)
                            _entries[key] = e;
                    }

                    if (!string.IsNullOrWhiteSpace(latestRegion) && latestTs >= existingMaxTs)
                        _lastRegion = latestRegion;
                    _mutationVersion++;
                    _cachedSnapshot = null;
                    path = _storagePath;
                    snapshotEntries = _entries.Values.ToList();
                    snapshotRegion = _lastRegion;
                    snapshotScanned = _historicalFilesScanned;
                }
            }

            if (!aborted && snapshotEntries is not null)
            {
                string json = JsonSerializer.Serialize(new CodexPersistedState(snapshotRegion, snapshotScanned, snapshotEntries), JsonOptions);
                WriteToDiskLocked(path, json);
            }
        }

        if (!aborted)
            PublishChanged();
        return GetSnapshot();
    }

    public CodexTrackerSnapshot GetSnapshot(bool hideSensitiveLocation = false, string? language = null)
    {
        string lang = !string.IsNullOrWhiteSpace(language) ? language : (_getLanguage?.Invoke() ?? "en-GB");
        ShipState state = _fileWatcher.State;

        string lastReg;
        int filesScanned;
        int version;
        List<CodexDiscoveredEntry> entriesCopy;
        string currentRegion;
        lock (_syncLock)
        {
            lastReg = _lastRegion;
            version = _mutationVersion;
            currentRegion = GalacticCodexCatalog.InferRegionFromStarPos(state, lastReg);
            if (_cachedSnapshot is { } cached &&
                cached.Version == version &&
                cached.HideLoc == hideSensitiveLocation &&
                string.Equals(cached.Region, currentRegion, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(cached.Lang, lang, StringComparison.OrdinalIgnoreCase))
            {
                return cached.Snapshot;
            }
            filesScanned = _historicalFilesScanned;
            entriesCopy = _entries.Values.ToList();
        }
        var flight = FlightTranslations.ForLanguage(lang);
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
                bool hit = false;
                if (list is not null)
                {
                    foreach (var e in list)
                    {
                        foreach (string kw in bucket.Keywords)
                        {
                            if (e.Category.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                                e.Name.Contains(kw, StringComparison.OrdinalIgnoreCase))
                            {
                                hit = true;
                                break;
                            }
                        }
                        if (hit)
                            break;
                    }
                }
                if (hit) bucketsHit++;
                else missing.Add(bucket.Label);
            }

            int totalBuckets = GalacticCodexCatalog.CoreChecklist.Length;
            double pct = Math.Round((double)bucketsHit / totalBuckets * 100.0, 0);
            bool isCur = !hideSensitiveLocation && string.Equals(reg, currentRegion, StringComparison.OrdinalIgnoreCase);
            rows.Add(new CodexRegionProgressRow(
                RegionName: reg,
                DiscoveredCount: count,
                TargetChecklistCount: totalBuckets,
                CompletionPercent: pct,
                MissingHighlights: missing.Count == 0 ? "✓ Core complete" : string.Join(", ", missing),
                IsCurrentRegion: isCur));
        }

        // Order current region first (unless masked for privacy), then discovered regions descending, then canonical alphabetical
        var ordered = rows
            .OrderByDescending(static r => r.IsCurrentRegion)
            .ThenByDescending(static r => r.DiscoveredCount)
            .ThenBy(static r => r.RegionName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        string displayRegion = hideSensitiveLocation ? StreamerPrivacyService.RedactedTag : currentRegion;
        string curMissing;
        if (hideSensitiveLocation)
        {
            curMissing = StreamerPrivacyService.RedactedTag;
        }
        else
        {
            var curRow = ordered.FirstOrDefault(static r => r.IsCurrentRegion);
            curMissing = curRow?.MissingHighlights ?? "—";
        }

        string fmt = flight.TryGetValue("codexSummaryFmt", out var sf)
            ? sf
            : "{0} · {1} discoveries across {2}/42 regions · Missing here: {3}";
        string summary = string.Format(
            CultureInfo.InvariantCulture,
            fmt,
            displayRegion,
            entriesCopy.Count,
            visitedRegions,
            curMissing);

        var snapshot = new CodexTrackerSnapshot(
            CurrentRegion: displayRegion,
            TotalDiscoveredEntries: entriesCopy.Count,
            RegionsVisitedCount: visitedRegions,
            TotalRegions: GalacticCodexCatalog.All42Regions.Length,
            HistoricalFilesScanned: filesScanned,
            CurrentRegionMissingSummary: curMissing,
            Summary: summary,
            Regions: ordered);
        lock (_syncLock)
        {
            if (_mutationVersion == version)
                _cachedSnapshot = (version, currentRegion, hideSensitiveLocation, lang, snapshot);
        }
        return snapshot;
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
            if (Volatile.Read(ref _disposed) != 0)
                return;
            string path;
            List<CodexDiscoveredEntry> snapshotEntries;
            string snapshotRegion;
            int snapshotScanned;
            lock (_syncLock)
            {
                _entries[$"{parsed.Region}|{parsed.Name}"] = parsed;
                _lastRegion = parsed.Region;
                _mutationVersion++;
                _cachedSnapshot = null;
                path = _storagePath;
                snapshotEntries = _entries.Values.ToList();
                snapshotRegion = _lastRegion;
                snapshotScanned = _historicalFilesScanned;
            }

            string json = JsonSerializer.Serialize(new CodexPersistedState(snapshotRegion, snapshotScanned, snapshotEntries), JsonOptions);
            WriteToDiskLocked(path, json);
        }

        PublishChanged();
    }

    private static CodexDiscoveredEntry? TryParseCodexEntry(JsonElement root, DateTimeOffset fallbackTs)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;
        // Prefer raw "$Codex_RegionName_N;" key so non-English clients resolve to the canonical 42 region names.
        string rawReg = JsonElementExtensions.GetStr(root, "Region") ?? JsonElementExtensions.GetStr(root, "Region_Localised") ?? "";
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
        _lastRegion = GalacticCodexCatalog.NormalizeRegionName(s.LastRegion);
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
                    Region = GalacticCodexCatalog.NormalizeRegionName(e.Region),
                    Category = string.IsNullOrWhiteSpace(e.Category) ? "Phenomena" : e.Category.Trim(),
                    Name = e.Name.Trim(),
                    SystemName = e.SystemName ?? "—"
                };
                string key = $"{normalized.Region}|{normalized.Name}";
                if (!_entries.TryGetValue(key, out var existing) || normalized.TimestampUtc >= existing.TimestampUtc)
                    _entries[key] = normalized;
            }
        }
    }

    private void LoadFromDisk()
    {
        lock (_ioLock)
        {
            string path;
            lock (_syncLock) path = _storagePath;
            var loaded = ReadFromDiskLocked(path);
            if (loaded is null) return;
            lock (_syncLock) ApplyPersistedLocked(loaded);
        }
    }

    private static CodexPersistedState? ReadFromDiskLocked(string path)
    {
        try
        {
            if (!File.Exists(path) || JournalEventHelpers.IsReparsePointPath(path)) return null;
            var fi = new FileInfo(path);
            if (fi.Length > MaxPersistedBytes)
            {
                AppDiagnosticsLogger.Warn("CodexTracker", $"Skipping oversized codex file '{path}' ({fi.Length} bytes).");
                return null;
            }
            return JsonSerializer.Deserialize<CodexPersistedState>(File.ReadAllText(path), JsonOptions);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("CodexTracker", $"Failed reading '{path}': {ex.Message}");
            return null;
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
        lock (_ioLock) { }
    }
}
