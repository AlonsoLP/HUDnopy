// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Exploration/CommanderLogbookService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Extracts structured career/session/expedition milestones from Elite Dangerous
//              Journal logs and builds Commander Logbook entries in Markdown & Inara BBCode
//              using either zero-LLM templates or an optional single-turn COVAS AI narrative.
// -----------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Manages persistent Commander Logbook generation (zero-token structured & optional AI narrative),
/// Markdown export, and Inara Logbook BBCode formatting.
/// </summary>
public sealed class CommanderLogbookService : ICommanderScopedService
{
    private const int MaxStoredEntries = 50;

    private static readonly SearchValues<string> MilestoneMarkers = SearchValues.Create(
        [
            "\"FSDJump\"", "\"Location\"", "\"CarrierJump\"", "\"LoadGame\"", "\"Scan\"",
            "\"ScanOrganic\"", "\"Disembark\"", "\"Touchdown\"", "\"Bounty\"",
            "\"Interdicted\"", "\"Died\"", "\"Promotion\"", "\"MissionCompleted\""
        ],
        StringComparison.Ordinal);

    private static readonly string[] PromotionRankKeys =
        ["Combat", "Trade", "Explore", "Exobiologist", "Soldier", "Mercenary", "CQC"];

    private const long MaxEntriesFileBytes = 8 * 1024 * 1024;

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly AiCopilotService? _aiCopilot;
    private readonly ScreenshotManagerService? _screenshotManager;
    private string _storageDir;
    private string _entriesFilePath;
    private readonly Lock _sync = new();
    private readonly Lock _ioSync = new();
    private List<CommanderLogbookEntry>? _cachedEntries;
    private long _directoryGeneration;

    public event Action? EntriesChanged;

    public CommanderLogbookService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        AiCopilotService? aiCopilot = null,
        ScreenshotManagerService? screenshotManager = null,
        string? storageDirectoryOverride = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _aiCopilot = aiCopilot;
        _screenshotManager = screenshotManager;
        _storageDir = string.IsNullOrWhiteSpace(storageDirectoryOverride)
            ? HttpClientHeaderDefaults.GetLocalDataPath("Logbook")
            : storageDirectoryOverride.Trim();
        _entriesFilePath = Path.Combine(_storageDir, "logbook-entries.json");
    }

    public void SwitchCommanderDirectory(string? commanderDirectory, bool isInitialAdoption = false)
    {
        if (string.IsNullOrWhiteSpace(commanderDirectory))
            return;

        string targetDir = Path.GetFullPath(commanderDirectory.Trim());
        string targetPath = Path.Combine(targetDir, "logbook-entries.json");
        var pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        lock (_sync)
        {
            if (string.Equals(_entriesFilePath, targetPath, pathCmp))
                return;
        }

        string? jsonToAdopt = null;
        lock (_ioSync)
        {
            lock (_sync)
            {
                if (string.Equals(_entriesFilePath, targetPath, pathCmp))
                    return;
            }

            bool exists = File.Exists(targetPath);
            var loaded = exists ? ReadEntriesFromPathLocked(targetPath) : null;
            lock (_sync)
            {
                _directoryGeneration++;
                _storageDir = targetDir;
                _entriesFilePath = targetPath;
                if (loaded is not null)
                {
                    _cachedEntries = loaded;
                }
                else if (!exists && isInitialAdoption && _cachedEntries is { Count: > 0 } existing)
                {
                    jsonToAdopt = SerializeEntriesLocked(existing);
                }
                else
                {
                    _cachedEntries = new List<CommanderLogbookEntry>();
                }
            }

            if (jsonToAdopt is not null)
                SaveEntriesJsonLocked(targetPath, jsonToAdopt);
        }

        PublishEntriesChanged();
    }

    public IReadOnlyList<CommanderLogbookEntry> GetEntries()
    {
        EnsureLoaded();
        lock (_sync)
            return (_cachedEntries ?? new List<CommanderLogbookEntry>()).ToList();
    }

    /// <summary>
    /// Invalidates the in-memory cache and reloads entries from disk (e.g. after importing a profile bundle).
    /// </summary>
    public void ReloadFromDisk()
    {
        lock (_ioSync)
        {
            var reloaded = ReadEntriesFromDiskLocked();
            lock (_sync)
                _cachedEntries = reloaded;
        }
        PublishEntriesChanged();
    }

    public bool DeleteEntry(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        bool removed;
        string trimmedId = id.Trim();
        lock (_ioSync)
        {
            EnsureLoadedUnderIoLock();
            string? jsonToSave = null;
            lock (_sync)
            {
                var list = _cachedEntries!;
                int countBefore = list.Count;
                list.RemoveAll(e => string.Equals(e.Id, trimmedId, StringComparison.OrdinalIgnoreCase));
                removed = list.Count != countBefore;
                if (removed)
                    jsonToSave = SerializeEntriesLocked(list);
            }

            if (jsonToSave is not null)
                SaveEntriesJsonLocked(_entriesFilePath, jsonToSave);
        }

        if (removed)
            PublishEntriesChanged();
        return removed;
    }

    /// <summary>
    /// Extracts Journal milestones for the requested scope ("session", "7d", "30d", or "expedition")
    /// and generates a Markdown + Inara BBCode Commander Logbook entry.
    /// </summary>
    public async Task<(bool Success, CommanderLogbookEntry? Entry, string Message)> GenerateEntryAsync(
        string? scope = "session",
        bool useAiNarrative = false,
        CancellationToken ct = default)
    {
        string normalizedScope = NormalizeScope(scope);
        string journalFolder;
        string lang;
        bool enableAi;
        StreamerPrivacySettings privacySettings;
        Dictionary<string, string>? notesSnapshot = null;

        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            journalFolder = cfg.JournalFolderPath;
            lang = string.IsNullOrWhiteSpace(cfg.InterfaceLanguage) ? "en-GB" : cfg.InterfaceLanguage;
            enableAi = cfg.EnableAiCopilot;
            privacySettings = StreamerPrivacyService.CaptureSettings(cfg);
            if (cfg.SystemNotes is { Count: > 0 })
                notesSnapshot = new Dictionary<string, string>(cfg.SystemNotes, StringComparer.OrdinalIgnoreCase);
        }

        long startGeneration;
        lock (_sync)
            startGeneration = _directoryGeneration;

        var ops = OperationsTranslations.ForLanguage(lang);

        if (useAiNarrative && (_aiCopilot is null || !enableAi))
            return (false, null, ops["logbookAiDisabled"]);

        ShipState state = _fileWatcher.State;
        string activeFid = CommanderProfileService.SanitizeFid(state.CommanderFid);
        var summary = await Task.Run(
            () => ExtractMilestones(journalFolder, notesSnapshot, activeFid, normalizedScope, ct),
            ct).ConfigureAwait(false);
        if (summary.JournalCount == 0)
            return (false, null, ops["logbookNoJournals"]);

        string scopeLabel = normalizedScope switch
        {
            "7d" => ops["logbookScope7d"],
            "30d" => ops["logbookScope30d"],
            "expedition" => ops["logbookScopeExpedition"],
            _ => ops["logbookScopeSession"]
        };

        string commander = string.IsNullOrWhiteSpace(summary.CommanderName)
            ? (string.IsNullOrWhiteSpace(state.CommanderName) ? "Unknown" : state.CommanderName)
            : summary.CommanderName;
        string period = summary.EarliestUtc.HasValue && summary.LatestUtc.HasValue
            ? $"{summary.EarliestUtc.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} → {summary.LatestUtc.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
            : DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        string narrativeText = "";
        bool aiUsed = false;
        if (useAiNarrative && _aiCopilot is not null)
        {
            string facts = BuildCompactAiFacts(commander, scopeLabel, period, summary, privacySettings);
            var (ok, aiText, aiErr) = await _aiCopilot.GenerateLogbookNarrativeAsync(facts, lang, ct).ConfigureAwait(false);
            if (!ok || string.IsNullOrWhiteSpace(aiText))
                return (false, null, string.Format(CultureInfo.InvariantCulture, ops["logbookAiFailed"], string.IsNullOrWhiteSpace(aiErr) ? "Error" : aiErr));
            narrativeText = aiText.Trim();
            aiUsed = true;
        }

        lock (_sync)
        {
            if (_directoryGeneration != startGeneration)
                return (false, null, ops["logbookNoJournals"]);
        }

        string title = string.Format(
            CultureInfo.InvariantCulture,
            ops["logbookEntryTitle"],
            commander,
            scopeLabel,
            summary.LatestUtc?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        string markdown = BuildMarkdown(title, commander, period, scopeLabel, aiUsed, narrativeText, summary, ops);
        string bbCode = BuildInaraBbCode(title, commander, period, scopeLabel, aiUsed, narrativeText, summary, ops);

        double totalDist = double.IsFinite(summary.TotalDistanceLy) ? Math.Round(summary.TotalDistanceLy, 1) : 0.0;
        var entry = new CommanderLogbookEntry(
            Id: Guid.NewGuid().ToString("N")[..10],
            CreatedUtc: DateTimeOffset.UtcNow,
            Scope: normalizedScope,
            Title: title,
            Period: period,
            SystemsVisited: summary.UniqueSystems.Count,
            TotalJumps: summary.TotalJumps,
            TotalDistanceLy: totalDist,
            IsAiNarrative: aiUsed,
            Markdown: markdown,
            InaraBbCode: bbCode);

        lock (_ioSync)
        {
            EnsureLoadedUnderIoLock();
            List<CommanderLogbookEntry> candidate;
            lock (_sync)
            {
                if (_directoryGeneration != startGeneration)
                    return (false, null, ops["logbookNoJournals"]);
                var list = _cachedEntries!;
                candidate = new List<CommanderLogbookEntry>(Math.Min(list.Count + 1, MaxStoredEntries)) { entry };
                int takeExisting = Math.Min(list.Count, MaxStoredEntries - 1);
                for (int i = 0; i < takeExisting; i++)
                    candidate.Add(list[i]);
            }

            string entriesJson = SerializeEntriesLocked(candidate);
            lock (_sync)
            {
                if (_directoryGeneration != startGeneration)
                    return (false, null, ops["logbookNoJournals"]);
                _cachedEntries = candidate;
            }

            SaveEntriesJsonLocked(_entriesFilePath, entriesJson);
        }

        PublishEntriesChanged();
        return (true, entry, ops["logbookGeneratedOk"]);
    }

    public string ExportEntryToMarkdownFile(CommanderLogbookEntry entry, string? targetPath = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string safeScope = NormalizeScope(entry.Scope);
        string storageDir;
        lock (_sync)
            storageDir = _storageDir;
        string dest = Path.GetFullPath(string.IsNullOrWhiteSpace(targetPath)
            ? Path.Combine(storageDir, "Exports", $"Logbook_{entry.CreatedUtc.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture)}_{safeScope}.md")
            : targetPath.Trim());
        if (JournalEventHelpers.HasReparsePointInPath(dest))
            throw new IOException($"Refusing to write logbook export to reparse-point path '{dest}'.");
        lock (_ioSync)
            JournalEventHelpers.AtomicWriteUtf8File(dest, entry.Markdown);
        return dest;
    }

    private static string NormalizeScope(string? scope) =>
        (scope ?? "session").Trim().ToLowerInvariant() switch
        {
            "7d" or "week" or "7days" => "7d",
            "30d" or "month" or "30days" => "30d",
            "expedition" or "all" or "career" => "expedition",
            _ => "session"
        };

    private MilestoneSummary ExtractMilestones(
        string folder,
        IReadOnlyDictionary<string, string>? systemNotes,
        string? activeFid,
        string scope,
        CancellationToken ct)
    {
        var summary = new MilestoneSummary();
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return summary;

        DateTimeOffset cutoff = scope switch
        {
            "7d" => DateTimeOffset.UtcNow.AddDays(-7),
            "30d" => DateTimeOffset.UtcNow.AddDays(-30),
            _ => DateTimeOffset.MinValue
        };
        int maxFiles = scope switch
        {
            "session" => 1,
            "7d" => 60,
            "30d" => 150,
            _ => 250
        };

        List<JournalSourceEntry> files;
        try
        {
            var allJournals = JournalArchiverService.EnumerateAllJournals(folder, includeArchives: true);
            var sessionFidCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            files = new List<JournalSourceEntry>(Math.Min(maxFiles, 64));

            foreach (var f in allJournals)
            {
                ct.ThrowIfCancellationRequested();
                if (files.Count >= maxFiles)
                    break;
                if (scope is "7d" or "30d" && f.LastWriteUtc < cutoff)
                    continue;

                if (!string.IsNullOrEmpty(activeFid))
                {
                    int partIdx = f.FileName.LastIndexOf('.');
                    int secondDot = partIdx > 0 ? f.FileName.LastIndexOf('.', partIdx - 1) : -1;
                    string sessionStem = secondDot > 0 ? f.FileName[..secondDot] : f.FileName;
                    string fileFid = JournalArchiverService.ResolveSessionCommanderFid(
                        sessionStem,
                        sessionFidCache,
                        () => EliteFileWatcherService.TryResolveJournalSessionFid(folder, f, allJournals, out string rf) ? rf : null);

                    if (string.IsNullOrEmpty(fileFid) || !string.Equals(fileFid, activeFid, StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                files.Add(f);
            }

            // EnumerateAllJournals returns newest-first; reversing preserves chronological order with deterministic tie-breaking.
            files.Reverse();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Logbook", $"Failed to enumerate Journal files: {ex.Message}");
            return summary;
        }

        foreach (var entry in files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                bool readAny = false;
                foreach (string line in JournalArchiverService.ReadJournalLines(entry, ct))
                {
                    readAny = true;
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(line) || line[0] != '{' || !line.AsSpan().ContainsAny(MilestoneMarkers))
                        continue;

                    ParseJournalLine(line, summary);
                }
                if (readAny || entry.Length == 0)
                    summary.JournalCount++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("Logbook", $"Skipping unreadable journal '{entry.FileName}': {ex.Message}");
            }
        }

        // Include player SystemNotes for systems visited in this scope
        if (systemNotes is { Count: > 0 } && summary.UniqueSystems.Count > 0)
        {
            foreach (string sys in summary.UniqueSystems)
            {
                if (systemNotes.TryGetValue(sys, out string? note) && !string.IsNullOrWhiteSpace(note))
                    summary.SystemNotes.Add((sys, note.Trim()));
            }
        }

        // Attach recent converted screenshots captured during the same window
        if (_screenshotManager is not null && summary.EarliestUtc.HasValue)
        {
            DateTimeOffset latestUtc = summary.LatestUtc ?? DateTimeOffset.UtcNow;
            DateTimeOffset upperBound = latestUtc <= DateTimeOffset.MaxValue.AddMinutes(-5)
                ? latestUtc.AddMinutes(5)
                : DateTimeOffset.MaxValue;
            foreach (var shot in _screenshotManager.GetRecentScreenshots())
            {
                if (shot.TimestampUtc >= summary.EarliestUtc.Value &&
                    shot.TimestampUtc <= upperBound &&
                    summary.RecentScreenshots.Count < 8)
                {
                    summary.RecentScreenshots.Add(shot);
                }
            }
        }

        return summary;
    }

    private static void ParseJournalLine(string line, MilestoneSummary s)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;
            string evt = JsonElementExtensions.GetStr(root, "event") ?? "";
            if (string.IsNullOrEmpty(evt))
                return;

            if (root.TryGetProperty("timestamp", out var tsProp) &&
                tsProp.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(tsProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ts))
            {
                var utc = ts.ToUniversalTime();
                if (!s.EarliestUtc.HasValue || utc < s.EarliestUtc.Value) s.EarliestUtc = utc;
                if (!s.LatestUtc.HasValue || utc > s.LatestUtc.Value) s.LatestUtc = utc;
            }

            switch (evt)
            {
                case "LoadGame":
                    string? cmdr = JsonElementExtensions.GetStr(root, "Commander");
                    if (!string.IsNullOrWhiteSpace(cmdr))
                        s.CommanderName = cmdr.Trim();
                    string? shipName = JsonElementExtensions.GetStr(root, "ShipName");
                    string? shipType = JsonElementExtensions.GetStr(root, "Ship_Localised") ?? JsonElementExtensions.GetStr(root, "Ship");
                    if (!string.IsNullOrWhiteSpace(shipType))
                    {
                        string label = string.IsNullOrWhiteSpace(shipName) ? shipType : $"{shipName} ({shipType})";
                        s.ShipsFlown.Add(label);
                    }
                    break;

                case "FSDJump":
                    s.TotalJumps++;
                    if (root.TryGetProperty("JumpDist", out var jd) &&
                        jd.ValueKind == JsonValueKind.Number &&
                        jd.TryGetDouble(out double d) &&
                        double.IsFinite(d) && d >= 0 &&
                        double.IsFinite(s.TotalDistanceLy + d))
                    {
                        s.TotalDistanceLy += d;
                    }
                    RecordSystemVisit(s, JsonElementExtensions.GetStr(root, "StarSystem"));
                    break;

                case "Location":
                case "CarrierJump":
                    if (evt == "CarrierJump")
                        s.CarrierJumps++;
                    RecordSystemVisit(s, JsonElementExtensions.GetStr(root, "StarSystem"));
                    break;

                case "Scan":
                    string? body = JsonElementExtensions.GetStr(root, "BodyName");
                    string? pClass = JsonElementExtensions.GetStr(root, "PlanetClass");
                    if (root.TryGetProperty("WasDiscovered", out var wd) &&
                        wd.ValueKind == JsonValueKind.False &&
                        !string.IsNullOrWhiteSpace(body))
                    {
                        s.FirstDiscoveries.Add(body);
                    }
                    if (!string.IsNullOrWhiteSpace(pClass) && !string.IsNullOrWhiteSpace(body))
                    {
                        if (pClass.Equals("Earthlike body", StringComparison.OrdinalIgnoreCase)) s.ElwBodies.Add(body);
                        else if (pClass.Equals("Water world", StringComparison.OrdinalIgnoreCase)) s.WaterWorlds.Add(body);
                        else if (pClass.Equals("Ammonia world", StringComparison.OrdinalIgnoreCase)) s.AmmoniaWorlds.Add(body);
                    }
                    break;

                case "ScanOrganic":
                    string? scanType = JsonElementExtensions.GetStr(root, "ScanType");
                    if (string.Equals(scanType, "Analyse", StringComparison.OrdinalIgnoreCase))
                    {
                        s.OrganicsCount++;
                        string? sp = JsonElementExtensions.GetStr(root, "Species_Localised") ?? JsonElementExtensions.GetStr(root, "Species");
                        if (!string.IsNullOrWhiteSpace(sp))
                            s.OrganicsSpecies.Add(sp);
                    }
                    break;

                case "Touchdown":
                case "Disembark":
                    if (root.TryGetProperty("FirstFootfall", out var ff) && ff.ValueKind == JsonValueKind.True)
                    {
                        string footBody = JsonElementExtensions.GetStr(root, "Body")
                            ?? JsonElementExtensions.GetStr(root, "StarSystem")
                            ?? "";
                        if (!string.IsNullOrWhiteSpace(footBody))
                            s.FirstFootfalls.Add(footBody);
                    }
                    break;

                case "Bounty":
                    s.BountyKills++;
                    if (root.TryGetProperty("TotalReward", out var tr) && tr.ValueKind == JsonValueKind.Number && tr.TryGetInt64(out long reward) && reward > 0)
                        s.BountyCredits = JournalEventHelpers.SaturatingAdd(s.BountyCredits, reward, 0, 0);
                    break;

                case "Interdicted":
                    s.Interdictions++;
                    break;

                case "Died":
                    s.Deaths++;
                    break;

                case "MissionCompleted":
                    s.MissionsCompleted++;
                    break;

                case "Promotion":
                    foreach (string rankProp in PromotionRankKeys)
                    {
                        if (root.TryGetProperty(rankProp, out var rk) && rk.ValueKind == JsonValueKind.Number && rk.TryGetInt32(out int level))
                            s.Promotions.Add($"{rankProp} #{level}");
                    }
                    break;
            }
        }
        catch
        {
            // Ignore malformed JSON lines
        }
    }

    private static void RecordSystemVisit(MilestoneSummary s, string? system)
    {
        if (string.IsNullOrWhiteSpace(system))
            return;
        string clean = system.Trim();
        if (string.IsNullOrEmpty(s.StartSystem))
            s.StartSystem = clean;
        s.EndSystem = clean;
        s.UniqueSystems.Add(clean);
    }

    private static string BuildCompactAiFacts(string commander, string scopeLabel, string period, MilestoneSummary s, StreamerPrivacySettings privacy = default)
    {
        bool redact = StreamerPrivacyService.ShouldRedact(privacy, "desktop");
        bool hideLoc = redact && privacy.HideLocation;
        bool hideCmdr = redact && privacy.HideTargetsAndCmdr;
        bool hideCredits = redact && privacy.HideCredits;

        string safeCmdr = hideCmdr ? StreamerPrivacyService.RedactedTag : commander;
        string safeStart = hideLoc ? StreamerPrivacyService.RedactedTag : s.StartSystem;
        string safeEnd = hideLoc ? StreamerPrivacyService.RedactedTag : s.EndSystem;
        string safeBounties = hideCredits ? StreamerPrivacyService.RedactedTag : $"{s.BountyCredits:N0} CR";

        var sb = new StringBuilder();
        sb.AppendLine($"Commander: {safeCmdr} | Scope: {scopeLabel} | Period (UTC): {period}");
        if (!string.IsNullOrWhiteSpace(s.StartSystem) || !string.IsNullOrWhiteSpace(s.EndSystem))
            sb.AppendLine($"Route: {safeStart} -> {safeEnd}");
        if (s.ShipsFlown.Count > 0)
            sb.AppendLine($"Ships: {(hideCmdr ? StreamerPrivacyService.RedactedTag : string.Join(", ", s.ShipsFlown.Take(4)))}");
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"Stats: {s.TotalJumps} jumps, {s.TotalDistanceLy:0.0} LY, {s.UniqueSystems.Count} unique systems, {s.CarrierJumps} carrier jumps, {s.MissionsCompleted} missions, {s.BountyKills} bounties ({safeBounties}), {s.Interdictions} interdictions, {s.Deaths} ship losses"));
        if (s.FirstDiscoveries.Count > 0)
            sb.AppendLine($"First discoveries ({s.FirstDiscoveries.Count}): {(hideLoc ? StreamerPrivacyService.RedactedTag : string.Join(", ", s.FirstDiscoveries.Take(8)))}");
        if (s.FirstFootfalls.Count > 0)
            sb.AppendLine($"First footfalls ({s.FirstFootfalls.Count}): {(hideLoc ? StreamerPrivacyService.RedactedTag : string.Join(", ", s.FirstFootfalls.Take(8)))}");
        if (s.ElwBodies.Count + s.WaterWorlds.Count + s.AmmoniaWorlds.Count > 0)
            sb.AppendLine($"Valuable worlds: {s.ElwBodies.Count} ELW ({(hideLoc ? StreamerPrivacyService.RedactedTag : string.Join(", ", s.ElwBodies.Take(5)))}), {s.WaterWorlds.Count} WW, {s.AmmoniaWorlds.Count} AW");
        if (s.OrganicsCount > 0)
            sb.AppendLine($"Exobiology analysed: {s.OrganicsCount} samples ({string.Join(", ", s.OrganicsSpecies.Take(6))})");
        if (s.Promotions.Count > 0)
            sb.AppendLine($"Promotions: {string.Join(", ", s.Promotions)}");
        if (s.SystemNotes.Count > 0 && !hideLoc && !hideCmdr)
            sb.AppendLine($"Commander notes: {string.Join("; ", s.SystemNotes.Take(5).Select(n => $"{n.System}: {n.Note}"))}");
        return sb.ToString();
    }

    private static string BuildMarkdown(
        string title,
        string commander,
        string period,
        string scopeLabel,
        bool aiUsed,
        string narrative,
        MilestoneSummary s,
        IReadOnlyDictionary<string, string> ops)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {title}");
        sb.AppendLine();
        sb.AppendLine($"- **CMDR:** {commander}");
        sb.AppendLine($"- **{ops["logbookFieldScope"]}:** {scopeLabel}");
        sb.AppendLine($"- **{ops["logbookFieldPeriod"]}:** {period} UTC");
        if (!string.IsNullOrWhiteSpace(s.StartSystem))
            sb.AppendLine($"- **{ops["logbookFieldRoute"]}:** {s.StartSystem} → {s.EndSystem}");
        if (s.ShipsFlown.Count > 0)
            sb.AppendLine($"- **{ops["logbookFieldShips"]}:** {string.Join(", ", s.ShipsFlown.Take(5))}");
        sb.AppendLine();

        if (aiUsed && !string.IsNullOrWhiteSpace(narrative))
        {
            sb.AppendLine($"## {ops["logbookSectionNarrative"]}");
            sb.AppendLine();
            sb.AppendLine(narrative);
            sb.AppendLine();
        }

        sb.AppendLine($"## {ops["logbookSectionMilestones"]}");
        sb.AppendLine();
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- **{ops["logbookStatNavigation"]}:** {s.TotalJumps:N0} jumps · {s.TotalDistanceLy:N1} LY · {s.UniqueSystems.Count:N0} systems{(s.CarrierJumps > 0 ? $" · {s.CarrierJumps} Carrier jumps" : "")}"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- **{ops["logbookStatDiscovery"]}:** {s.FirstDiscoveries.Count:N0} first discoveries · {s.FirstFootfalls.Count:N0} first footfalls · {s.ElwBodies.Count} ELW / {s.WaterWorlds.Count} WW / {s.AmmoniaWorlds.Count} AW"));
        if (s.OrganicsCount > 0)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- **{ops["logbookStatExobiology"]}:** {s.OrganicsCount:N0} ({string.Join(", ", s.OrganicsSpecies.Take(6))})"));
        if (s.BountyKills > 0 || s.Interdictions > 0 || s.Deaths > 0)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- **{ops["logbookStatCombat"]}:** {s.BountyKills:N0} bounties ({s.BountyCredits:N0} CR) · {s.Interdictions:N0} interdictions · {s.Deaths:N0} losses"));
        if (s.MissionsCompleted > 0 || s.Promotions.Count > 0)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- **{ops["logbookStatCareer"]}:** {s.MissionsCompleted:N0} missions{(s.Promotions.Count > 0 ? $" · Promotions: {string.Join(", ", s.Promotions)}" : "")}"));
        if (s.FirstFootfalls.Count > 0)
            sb.AppendLine($"- **First Footfalls:** {string.Join(", ", s.FirstFootfalls.Take(8))}");
        if (s.ElwBodies.Count > 0)
            sb.AppendLine($"- **ELW:** {string.Join(", ", s.ElwBodies.Take(6))}");
        if (s.SystemNotes.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"### {ops["logbookSectionNotes"]}");
            foreach (var (sys, note) in s.SystemNotes.Take(8))
                sb.AppendLine($"- **{sys}:** {note}");
        }
        if (s.RecentScreenshots.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"### {ops["logbookSectionCaptures"]}");
            foreach (var shot in s.RecentScreenshots)
                sb.AppendLine($"- `{shot.OutputFileName}` — {shot.SystemName}{(string.IsNullOrWhiteSpace(shot.BodyName) ? "" : $" / {shot.BodyName}")}");
        }
        sb.AppendLine();
        sb.AppendLine($"*HUDnopy v{HttpClientHeaderDefaults.ProductVersion} · {DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC*");
        return sb.ToString();
    }

    private static string BuildInaraBbCode(
        string title,
        string commander,
        string period,
        string scopeLabel,
        bool aiUsed,
        string narrative,
        MilestoneSummary s,
        IReadOnlyDictionary<string, string> ops)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[b]{title}[/b]");
        sb.AppendLine($"[i]CMDR {commander} · {scopeLabel} · {period} UTC[/i]");
        if (!string.IsNullOrWhiteSpace(s.StartSystem))
            sb.AppendLine($"[b]{ops["logbookFieldRoute"]}:[/b] {s.StartSystem} -> {s.EndSystem}");
        sb.AppendLine();

        if (aiUsed && !string.IsNullOrWhiteSpace(narrative))
        {
            sb.AppendLine("[quote]" + narrative + "[/quote]");
            sb.AppendLine();
        }

        sb.AppendLine($"[b]{ops["logbookSectionMilestones"]}[/b]");
        sb.AppendLine("[list]");
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"[*][b]{ops["logbookStatNavigation"]}:[/b] {s.TotalJumps:N0} jumps, {s.TotalDistanceLy:N1} LY, {s.UniqueSystems.Count:N0} systems"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"[*][b]{ops["logbookStatDiscovery"]}:[/b] {s.FirstDiscoveries.Count:N0} first discoveries, {s.FirstFootfalls.Count:N0} first footfalls, {s.ElwBodies.Count} ELW / {s.WaterWorlds.Count} WW / {s.AmmoniaWorlds.Count} AW"));
        if (s.OrganicsCount > 0)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"[*][b]{ops["logbookStatExobiology"]}:[/b] {s.OrganicsCount:N0} ({string.Join(", ", s.OrganicsSpecies.Take(6))})"));
        if (s.BountyKills > 0 || s.Interdictions > 0 || s.Deaths > 0)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"[*][b]{ops["logbookStatCombat"]}:[/b] {s.BountyKills:N0} bounties ({s.BountyCredits:N0} CR), {s.Interdictions:N0} interdictions, {s.Deaths:N0} losses"));
        if (s.SystemNotes.Count > 0)
        {
            foreach (var (sys, note) in s.SystemNotes.Take(5))
                sb.AppendLine($"[*][b]{sys}:[/b] {note}");
        }
        sb.AppendLine("[/list]");
        sb.AppendLine($"[i]HUDnopy v{HttpClientHeaderDefaults.ProductVersion}[/i]");
        return sb.ToString();
    }

    private void EnsureLoaded()
    {
        lock (_sync)
        {
            if (_cachedEntries is not null)
                return;
        }

        lock (_ioSync)
            EnsureLoadedUnderIoLock();
    }

    private void EnsureLoadedUnderIoLock()
    {
        lock (_sync)
        {
            if (_cachedEntries is not null)
                return;
        }

        var loaded = ReadEntriesFromDiskLocked();
        lock (_sync)
        {
            _cachedEntries ??= loaded;
        }
    }

    private List<CommanderLogbookEntry> ReadEntriesFromDiskLocked() =>
        ReadEntriesFromPathLocked(_entriesFilePath) ?? new List<CommanderLogbookEntry>();

    private static List<CommanderLogbookEntry>? ReadEntriesFromPathLocked(string path)
    {
        try
        {
            if (JournalEventHelpers.HasReparsePointInPath(path))
            {
                AppDiagnosticsLogger.Warn("Logbook", $"Refusing to read reparse-point logbook file '{path}'.");
                return null;
            }
            var fileInfo = new FileInfo(path);
            if (!fileInfo.Exists)
                return null;
            if (fileInfo.Length > MaxEntriesFileBytes)
            {
                AppDiagnosticsLogger.Warn("Logbook", $"Skipping oversized logbook-entries.json ({fileInfo.Length} bytes).");
                return null;
            }
            string json = File.ReadAllText(path, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize(json, CommanderLogbookJsonContext.Default.ListCommanderLogbookEntry);
            if (parsed is not null)
            {
                var normalized = new List<CommanderLogbookEntry>(Math.Min(parsed.Count, MaxStoredEntries));
                foreach (var e in parsed)
                {
                    if (normalized.Count >= MaxStoredEntries)
                        break;
                    if (e is null || string.IsNullOrWhiteSpace(e.Id))
                        continue;
                    normalized.Add(e with
                    {
                        Id = e.Id.Trim(),
                        Scope = NormalizeScope(e.Scope),
                        Title = e.Title ?? "",
                        Period = e.Period ?? "",
                        TotalDistanceLy = double.IsFinite(e.TotalDistanceLy) && e.TotalDistanceLy >= 0 ? e.TotalDistanceLy : 0.0,
                        Markdown = e.Markdown ?? "",
                        InaraBbCode = e.InaraBbCode ?? ""
                    });
                }
                return normalized;
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Logbook", $"Failed to load logbook entries: {ex.Message}");
        }

        return null;
    }

    private static string SerializeEntriesLocked(List<CommanderLogbookEntry> entries) =>
        JsonSerializer.Serialize(entries, CommanderLogbookJsonContext.Default.ListCommanderLogbookEntry);

    private static void SaveEntriesJsonLocked(string path, string json)
    {
        try
        {
            if (JournalEventHelpers.HasReparsePointInPath(path))
            {
                AppDiagnosticsLogger.Warn("Logbook", $"Refusing to write reparse-point logbook file '{path}'.");
                return;
            }
            JournalEventHelpers.AtomicWriteUtf8File(path, json);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Logbook", $"Failed to save logbook entries: {ex.Message}");
        }
    }

    private void PublishEntriesChanged()
    {
        foreach (var handler in Delegate.EnumerateInvocationList(EntriesChanged))
        {
            try { handler(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("Logbook", $"EntriesChanged subscriber failed: {ex.Message}"); }
        }
    }

    private sealed class MilestoneSummary
    {
        public int JournalCount;
        public string CommanderName = "";
        public string StartSystem = "";
        public string EndSystem = "";
        public DateTimeOffset? EarliestUtc;
        public DateTimeOffset? LatestUtc;
        public int TotalJumps;
        public double TotalDistanceLy;
        public int CarrierJumps;
        public int OrganicsCount;
        public int BountyKills;
        public long BountyCredits;
        public int Interdictions;
        public int Deaths;
        public int MissionsCompleted;
        public readonly HashSet<string> UniqueSystems = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> ShipsFlown = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> FirstDiscoveries = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> FirstFootfalls = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> ElwBodies = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> WaterWorlds = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> AmmoniaWorlds = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> OrganicsSpecies = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Promotions = new();
        public readonly List<(string System, string Note)> SystemNotes = new();
        public readonly List<ProcessedScreenshotItem> RecentScreenshots = new();
    }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(List<CommanderLogbookEntry>))]
internal partial class CommanderLogbookJsonContext : JsonSerializerContext;
