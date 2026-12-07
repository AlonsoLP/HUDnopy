// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/CommanderLogbookService.cs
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
using System.Text.Encodings.Web;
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
public sealed class CommanderLogbookService
{
    private const int MaxStoredEntries = 50;

    private static readonly SearchValues<string> MilestoneMarkers = SearchValues.Create(
        [
            "\"FSDJump\"", "\"Location\"", "\"CarrierJump\"", "\"LoadGame\"", "\"Scan\"",
            "\"ScanOrganic\"", "\"Disembark\"", "\"Touchdown\"", "\"Bounty\"",
            "\"Interdicted\"", "\"Died\"", "\"Promotion\"", "\"MissionCompleted\"", "\"ShipyardBuy\""
        ],
        StringComparison.Ordinal);

    private static readonly JsonSerializerOptions StorageJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly AiCopilotService? _aiCopilot;
    private readonly ScreenshotManagerService? _screenshotManager;
    private readonly string _storageDir;
    private readonly string _entriesFilePath;
    private readonly Lock _sync = new();
    private List<CommanderLogbookEntry>? _cachedEntries;

    public event Action? EntriesChanged;

    public string StorageDirectory => _storageDir;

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

    public IReadOnlyList<CommanderLogbookEntry> GetEntries()
    {
        lock (_sync)
            return EnsureLoadedLocked().ToList();
    }

    public bool DeleteEntry(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        bool removed;
        lock (_sync)
        {
            var list = EnsureLoadedLocked();
            int countBefore = list.Count;
            list.RemoveAll(e => string.Equals(e.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
            removed = list.Count != countBefore;
            if (removed)
                SaveEntriesLocked(list);
        }

        if (removed)
            EntriesChanged?.Invoke();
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
        var cfg = _configService.Current;
        string lang = string.IsNullOrWhiteSpace(cfg.InterfaceLanguage) ? "en-GB" : cfg.InterfaceLanguage;
        var ops = OperationsTranslations.ForLanguage(lang);

        if (useAiNarrative && (_aiCopilot is null || !cfg.EnableAiCopilot))
            return (false, null, ops["logbookAiDisabled"]);

        var summary = await Task.Run(() => ExtractMilestones(cfg, normalizedScope, ct), ct).ConfigureAwait(false);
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
            ? (string.IsNullOrWhiteSpace(_fileWatcher.State.CommanderName) ? "Unknown" : _fileWatcher.State.CommanderName)
            : summary.CommanderName;
        string period = summary.EarliestUtc.HasValue && summary.LatestUtc.HasValue
            ? $"{summary.EarliestUtc.Value:yyyy-MM-dd} → {summary.LatestUtc.Value:yyyy-MM-dd}"
            : DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        string narrativeText = "";
        bool aiUsed = false;
        if (useAiNarrative && _aiCopilot is not null)
        {
            string facts = BuildCompactAiFacts(commander, scopeLabel, period, summary);
            var (ok, aiText, aiErr) = await _aiCopilot.GenerateLogbookNarrativeAsync(facts, lang, ct).ConfigureAwait(false);
            if (!ok || string.IsNullOrWhiteSpace(aiText))
                return (false, null, string.Format(ops["logbookAiFailed"], string.IsNullOrWhiteSpace(aiErr) ? "Error" : aiErr));
            narrativeText = aiText.Trim();
            aiUsed = true;
        }

        string title = string.Format(ops["logbookEntryTitle"], commander, scopeLabel, summary.LatestUtc?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        string markdown = BuildMarkdown(title, commander, period, scopeLabel, aiUsed, narrativeText, summary, ops);
        string bbCode = BuildInaraBbCode(title, commander, period, scopeLabel, aiUsed, narrativeText, summary, ops);

        var entry = new CommanderLogbookEntry(
            Id: Guid.NewGuid().ToString("N")[..10],
            CreatedUtc: DateTimeOffset.UtcNow,
            Scope: normalizedScope,
            Title: title,
            Period: period,
            SystemsVisited: summary.UniqueSystems.Count,
            TotalJumps: summary.TotalJumps,
            TotalDistanceLy: Math.Round(summary.TotalDistanceLy, 1),
            IsAiNarrative: aiUsed,
            Markdown: markdown,
            InaraBbCode: bbCode);

        lock (_sync)
        {
            var list = EnsureLoadedLocked();
            list.Insert(0, entry);
            if (list.Count > MaxStoredEntries)
                list.RemoveRange(MaxStoredEntries, list.Count - MaxStoredEntries);
            SaveEntriesLocked(list);
        }

        EntriesChanged?.Invoke();
        return (true, entry, ops["logbookGeneratedOk"]);
    }

    public string ExportEntryToMarkdownFile(CommanderLogbookEntry entry, string? targetPath = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string dest = string.IsNullOrWhiteSpace(targetPath)
            ? Path.Combine(_storageDir, "Exports", $"Logbook_{entry.CreatedUtc:yyyy-MM-dd_HH-mm-ss}_{entry.Scope}.md")
            : targetPath;
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.WriteAllText(dest, entry.Markdown, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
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

    private MilestoneSummary ExtractMilestones(AppConfig cfg, string scope, CancellationToken ct)
    {
        var summary = new MilestoneSummary();
        string folder = cfg.JournalFolderPath;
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
            _ => 100
        };

        List<FileInfo> files;
        try
        {
            var query = new DirectoryInfo(folder)
                .EnumerateFiles("Journal.*.log")
                .OrderByDescending(static f => f.LastWriteTimeUtc)
                .AsEnumerable();

            if (scope is "7d" or "30d")
                query = query.Where(f => new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero) >= cutoff);

            files = query.Take(maxFiles).OrderBy(static f => f.LastWriteTimeUtc).ToList();
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Logbook", $"Failed to enumerate Journal files: {ex.Message}");
            return summary;
        }

        summary.JournalCount = files.Count;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                string? line;
                while ((line = sr.ReadLine()) is not null)
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(line) || line[0] != '{' || !line.AsSpan().ContainsAny(MilestoneMarkers))
                        continue;

                    ParseJournalLine(line, summary);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Skip unreadable log lines/files
            }
        }

        // Include player SystemNotes for systems visited in this scope
        if (cfg.SystemNotes is { Count: > 0 } && summary.UniqueSystems.Count > 0)
        {
            foreach (string sys in summary.UniqueSystems)
            {
                if (cfg.SystemNotes.TryGetValue(sys, out string? note) && !string.IsNullOrWhiteSpace(note))
                    summary.SystemNotes.Add((sys, note.Trim()));
            }
        }

        // Attach recent converted screenshots captured during the same window
        if (_screenshotManager is not null && summary.EarliestUtc.HasValue)
        {
            foreach (var shot in _screenshotManager.GetRecentScreenshots())
            {
                if (shot.TimestampUtc >= summary.EarliestUtc.Value &&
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
                    if (root.TryGetProperty("JumpDist", out var jd) && jd.ValueKind == JsonValueKind.Number && jd.TryGetDouble(out double d) && double.IsFinite(d) && d >= 0)
                        s.TotalDistanceLy += d;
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
                    bool wasDiscovered = root.TryGetProperty("WasDiscovered", out var wd) && wd.ValueKind == JsonValueKind.True;
                    bool hasDiscoveredProp = root.TryGetProperty("WasDiscovered", out var wdAny) && (wdAny.ValueKind is JsonValueKind.True or JsonValueKind.False);
                    if (hasDiscoveredProp && !wasDiscovered && !string.IsNullOrWhiteSpace(body))
                        s.FirstDiscoveries.Add(body);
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
                        s.BountyCredits += reward;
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
                    foreach (string rankProp in new[] { "Combat", "Trade", "Explore", "Exobiologist", "Soldier", "Mercenary", "CQC" })
                    {
                        if (root.TryGetProperty(rankProp, out var rk) && rk.ValueKind == JsonValueKind.Number && rk.TryGetInt32(out int level))
                            s.Promotions.Add($"{rankProp} #{level}");
                    }
                    break;

                case "ShipyardBuy":
                    string? bought = JsonElementExtensions.GetStr(root, "ShipType_Localised") ?? JsonElementExtensions.GetStr(root, "ShipType");
                    if (!string.IsNullOrWhiteSpace(bought))
                        s.ShipsBought.Add(bought);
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

    private static string BuildCompactAiFacts(string commander, string scopeLabel, string period, MilestoneSummary s)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Commander: {commander} | Scope: {scopeLabel} | Period (UTC): {period}");
        if (!string.IsNullOrWhiteSpace(s.StartSystem) || !string.IsNullOrWhiteSpace(s.EndSystem))
            sb.AppendLine($"Route: {s.StartSystem} -> {s.EndSystem}");
        if (s.ShipsFlown.Count > 0)
            sb.AppendLine($"Ships: {string.Join(", ", s.ShipsFlown.Take(4))}");
        sb.AppendLine($"Stats: {s.TotalJumps} jumps, {s.TotalDistanceLy:0.1} LY, {s.UniqueSystems.Count} unique systems, {s.CarrierJumps} carrier jumps, {s.MissionsCompleted} missions, {s.BountyKills} bounties ({s.BountyCredits:N0} CR), {s.Interdictions} interdictions, {s.Deaths} ship losses");
        if (s.FirstDiscoveries.Count > 0)
            sb.AppendLine($"First discoveries ({s.FirstDiscoveries.Count}): {string.Join(", ", s.FirstDiscoveries.Take(8))}");
        if (s.FirstFootfalls.Count > 0)
            sb.AppendLine($"First footfalls ({s.FirstFootfalls.Count}): {string.Join(", ", s.FirstFootfalls.Take(8))}");
        if (s.ElwBodies.Count + s.WaterWorlds.Count + s.AmmoniaWorlds.Count > 0)
            sb.AppendLine($"Valuable worlds: {s.ElwBodies.Count} ELW ({string.Join(", ", s.ElwBodies.Take(5))}), {s.WaterWorlds.Count} WW, {s.AmmoniaWorlds.Count} AW");
        if (s.OrganicsCount > 0)
            sb.AppendLine($"Exobiology analysed: {s.OrganicsCount} samples ({string.Join(", ", s.OrganicsSpecies.Take(6))})");
        if (s.Promotions.Count > 0)
            sb.AppendLine($"Promotions: {string.Join(", ", s.Promotions)}");
        if (s.SystemNotes.Count > 0)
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
        sb.AppendLine($"- **{ops["logbookStatNavigation"]}:** {s.TotalJumps:N0} jumps · {s.TotalDistanceLy.ToString("N1", CultureInfo.InvariantCulture)} LY · {s.UniqueSystems.Count:N0} systems{(s.CarrierJumps > 0 ? $" · {s.CarrierJumps} Carrier jumps" : "")}");
        sb.AppendLine($"- **{ops["logbookStatDiscovery"]}:** {s.FirstDiscoveries.Count:N0} first discoveries · {s.FirstFootfalls.Count:N0} first footfalls · {s.ElwBodies.Count} ELW / {s.WaterWorlds.Count} WW / {s.AmmoniaWorlds.Count} AW");
        if (s.OrganicsCount > 0)
            sb.AppendLine($"- **{ops["logbookStatExobiology"]}:** {s.OrganicsCount:N0} ({string.Join(", ", s.OrganicsSpecies.Take(6))})");
        if (s.BountyKills > 0 || s.Interdictions > 0 || s.Deaths > 0)
            sb.AppendLine($"- **{ops["logbookStatCombat"]}:** {s.BountyKills:N0} bounties ({s.BountyCredits:N0} CR) · {s.Interdictions:N0} interdictions · {s.Deaths:N0} losses");
        if (s.MissionsCompleted > 0 || s.Promotions.Count > 0)
            sb.AppendLine($"- **{ops["logbookStatCareer"]}:** {s.MissionsCompleted:N0} missions{(s.Promotions.Count > 0 ? $" · Promotions: {string.Join(", ", s.Promotions)}" : "")}");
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
        sb.AppendLine($"*HUDnopy v{HttpClientHeaderDefaults.ProductVersion} · {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC*");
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
        sb.AppendLine($"[*][b]{ops["logbookStatNavigation"]}:[/b] {s.TotalJumps:N0} jumps, {s.TotalDistanceLy.ToString("N1", CultureInfo.InvariantCulture)} LY, {s.UniqueSystems.Count:N0} systems");
        sb.AppendLine($"[*][b]{ops["logbookStatDiscovery"]}:[/b] {s.FirstDiscoveries.Count:N0} first discoveries, {s.FirstFootfalls.Count:N0} first footfalls, {s.ElwBodies.Count} ELW / {s.WaterWorlds.Count} WW / {s.AmmoniaWorlds.Count} AW");
        if (s.OrganicsCount > 0)
            sb.AppendLine($"[*][b]{ops["logbookStatExobiology"]}:[/b] {s.OrganicsCount:N0} ({string.Join(", ", s.OrganicsSpecies.Take(6))})");
        if (s.BountyKills > 0 || s.Interdictions > 0 || s.Deaths > 0)
            sb.AppendLine($"[*][b]{ops["logbookStatCombat"]}:[/b] {s.BountyKills:N0} bounties ({s.BountyCredits:N0} CR), {s.Interdictions:N0} interdictions, {s.Deaths:N0} losses");
        if (s.SystemNotes.Count > 0)
        {
            foreach (var (sys, note) in s.SystemNotes.Take(5))
                sb.AppendLine($"[*][b]{sys}:[/b] {note}");
        }
        sb.AppendLine("[/list]");
        sb.AppendLine($"[i]HUDnopy v{HttpClientHeaderDefaults.ProductVersion}[/i]");
        return sb.ToString();
    }

    private List<CommanderLogbookEntry> EnsureLoadedLocked()
    {
        if (_cachedEntries is not null)
            return _cachedEntries;

        try
        {
            if (File.Exists(_entriesFilePath))
            {
                string json = File.ReadAllText(_entriesFilePath, Encoding.UTF8);
                var parsed = JsonSerializer.Deserialize(json, CommanderLogbookJsonContext.Default.ListCommanderLogbookEntry);
                if (parsed is not null)
                {
                    _cachedEntries = parsed;
                    return _cachedEntries;
                }
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Logbook", $"Failed to load logbook entries: {ex.Message}");
        }

        _cachedEntries = new List<CommanderLogbookEntry>();
        return _cachedEntries;
    }

    private void SaveEntriesLocked(List<CommanderLogbookEntry> entries)
    {
        try
        {
            Directory.CreateDirectory(_storageDir);
            string json = JsonSerializer.Serialize(entries, CommanderLogbookJsonContext.Default.ListCommanderLogbookEntry);
            string tempPath = _entriesFilePath + ".tmp";
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, _entriesFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Logbook", $"Failed to save logbook entries: {ex.Message}");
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
        public readonly HashSet<string> ShipsBought = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<(string System, string Note)> SystemNotes = new();
        public readonly List<ProcessedScreenshotItem> RecentScreenshots = new();
    }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(List<CommanderLogbookEntry>))]
internal partial class CommanderLogbookJsonContext : JsonSerializerContext;
