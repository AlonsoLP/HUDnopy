// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/AiCopilot/SpecializedVisionService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Specialized Screen Vision analyzers for Mission Board stacking/material
//              matching and Odyssey Pioneer Supplies / Bartender pre-engineered finds.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;
using HUDnopy.Services.AiCopilot;
using HUDnopy.Services.Integrations;

namespace HUDnopy.Services;

/// <summary>
/// Orchestrates structured Screen Vision passes for Mission Board evaluation
/// (engineering materials, non-overlapping massacre stacking, BGS factions)
/// and Pioneer Supplies / Bartender G2/G3 finds with persistent storage and opt-in sharing.
/// </summary>
public sealed class SpecializedVisionService : ICommanderScopedService
{
    private const string FindsFileName = "pioneer-finds.json";
    private const int MaxStoredFinds = 100;

    private static readonly string[] HighValueMaterials =
    [
        "Exquisite Focus Crystals",
        "Biotech Conductors",
        "Modified Embedded Firmware",
        "Pharmaceutical Isolators",
        "Imperial Shielding",
        "Core Dynamics Composites",
        "Proto Heat Radiators",
        "Improvised Components",
        "Military Grade Alloys",
        "Datamined Wake Exceptions"
    ];

    private static readonly JsonDocumentOptions LenientJsonDocOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    private static readonly JsonSerializerOptions StorageJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly AiCopilotService _aiCopilot;
    private readonly DiscordIntegrationService? _discord;
    private readonly AlertSpeechService? _alertSpeech;
    private string _storageDir;
    private string _findsFilePath;
    private readonly Lock _sync = new();
    private readonly Lock _ioLock = new();
    private long _directoryGeneration;

    private MissionBoardScanResult? _lastMissionScan;
    private PioneerShopScanResult? _lastPioneerScan;
    private IReadOnlyList<PioneerShopItem> _savedPioneerFinds;

    public StreamerPrivacyService? StreamerPrivacy { get; set; }
    public MissionBoardScanResult? LastMissionScan => Volatile.Read(ref _lastMissionScan);
    public PioneerShopScanResult? LastPioneerScan => Volatile.Read(ref _lastPioneerScan);
    public IReadOnlyList<PioneerShopItem> SavedPioneerFinds => Volatile.Read(ref _savedPioneerFinds);

    public event Action? StateChanged;

    public SpecializedVisionService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        AiCopilotService aiCopilot,
        DiscordIntegrationService? discord = null,
        AlertSpeechService? alertSpeech = null,
        string? storageDirectoryOverride = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _aiCopilot = aiCopilot ?? throw new ArgumentNullException(nameof(aiCopilot));
        _discord = discord;
        _alertSpeech = alertSpeech;

        _storageDir = string.IsNullOrWhiteSpace(storageDirectoryOverride)
            ? HttpClientHeaderDefaults.GetLocalDataPath("Vision")
            : storageDirectoryOverride.Trim();
        _findsFilePath = Path.Combine(_storageDir, FindsFileName);
        _savedPioneerFinds = LoadFindsFromDiskUnsafe(_findsFilePath);
    }

    public void SwitchCommanderDirectory(string? commanderDirectory, bool isInitialAdoption = false)
    {
        if (string.IsNullOrWhiteSpace(commanderDirectory))
            return;

        string targetDir = Path.GetFullPath(commanderDirectory.Trim());
        string targetPath = Path.Combine(targetDir, FindsFileName);
        lock (_ioLock)
        {
            string currentPath;
            lock (_sync)
                currentPath = _findsFilePath;
            var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (string.Equals(currentPath, targetPath, pathComparison))
                return;

            IReadOnlyList<PioneerShopItem>? adoptItems = null;
            bool exists = File.Exists(targetPath);
            IReadOnlyList<PioneerShopItem> loaded = exists
                ? LoadFindsFromDiskUnsafe(targetPath)
                : Array.Empty<PioneerShopItem>();

            lock (_sync)
            {
                _directoryGeneration++;
                _storageDir = targetDir;
                _findsFilePath = targetPath;
                if (!isInitialAdoption)
                {
                    Volatile.Write(ref _lastMissionScan, null);
                    Volatile.Write(ref _lastPioneerScan, null);
                }

                if (exists)
                {
                    Volatile.Write(ref _savedPioneerFinds, loaded);
                }
                else if (isInitialAdoption && _savedPioneerFinds.Count > 0)
                {
                    adoptItems = _savedPioneerFinds;
                }
                else
                {
                    Volatile.Write(ref _savedPioneerFinds, Array.Empty<PioneerShopItem>());
                }
            }

            if (adoptItems is not null)
                WriteFindsUnsafe(targetDir, targetPath, adoptItems);
        }

        InvokeStateChangedSafe();
    }

    /// <summary>
    /// Captures the cockpit screen and evaluates visible Mission Board offers against the active
    /// Engineering Wishlist, Massacre stacks, and BGS watchlist.
    /// </summary>
    public async Task<(bool Success, string Summary, MissionBoardScanResult? Result)> ScanMissionBoardAsync(
        bool speakSummary = false,
        CancellationToken ct = default)
    {
        bool aiEnabled;
        bool speakReplies;
        string interfaceLanguage;
        List<string> wishlistSnapshot;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            aiEnabled = cfg.EnableAiCopilot;
            speakReplies = cfg.AiSpeakReplies;
            interfaceLanguage = cfg.InterfaceLanguage;
            wishlistSnapshot = cfg.EngineeringWishlistBlueprints is { Count: > 0 }
                ? new List<string>(cfg.EngineeringWishlistBlueprints)
                : new List<string>();
        }
        if (!aiEnabled)
            return (false, "COVAS AI is disabled in Settings.", null);

        long scanGeneration;
        lock (_sync)
            scanGeneration = _directoryGeneration;
        var state = GetEffectiveState(out _, out _);

        var missingWishlist = EngineeringWishlistService
            .Evaluate(wishlistSnapshot, state)
            .Where(static r => r.Missing > 0)
            .Select(static r => r.MaterialName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var activeMassacres = state.MassacreStacks
            .Select(m => $"{m.IssuingFaction} -> {m.TargetFaction} ({m.RequiredKills})")
            .ToList();

        var watchedFactions = state.WatchedBgsFactions
            .Select(static f => f.FactionName)
            .Where(static n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        string contextBlock =
            $"Commander system: {state.CurrentSystem}; station: {state.StationName}.\n" +
            $"Missing engineering wishlist materials: {(missingWishlist.Count > 0 ? string.Join(", ", missingWishlist) : "None")}.\n" +
            $"Active massacre missions (issuing -> target): {(activeMassacres.Count > 0 ? string.Join(" | ", activeMassacres) : "None")}.\n" +
            $"Watched BGS factions: {(watchedFactions.Count > 0 ? string.Join(", ", watchedFactions) : "None")}.";

        string systemPrompt =
            "You are an Elite Dangerous Mission Board optical parser. Respond ONLY with valid JSON (no markdown commentary) with schema:\n" +
            "{\"summary\":\"short 1-2 sentence recommendation\",\"missions\":[{\"faction\":\"string\",\"targetFaction\":\"string\",\"title\":\"string\",\"rewardType\":\"string\",\"engineeringMaterials\":\"comma separated materials or empty\",\"rewardCredits\":0,\"distanceLy\":0.0,\"note\":\"short note\"}]}.";

        string userPrompt =
            $"Extract every visible mission on the Elite Dangerous Mission Board screenshot using exact names/numbers.\n{contextBlock}";

        var (ok, rawReply) = await _aiCopilot
            .RunStructuredVisionPromptAsync(systemPrompt, userPrompt, maxWidth: 1600, jpegQuality: 85, externalCt: ct, maxTokensOverride: 1600)
            .ConfigureAwait(false);

        if (!ok)
            return (false, string.IsNullOrWhiteSpace(rawReply) ? "Mission Board scan failed." : rawReply, null);

        var parsed = ParseMissionBoardResponse(rawReply, state, missingWishlist, watchedFactions);
        parsed = RedactMissionScanIfPrivacyActive(parsed);
        bool staleDir;
        lock (_sync)
            staleDir = _directoryGeneration != scanGeneration;
        if (staleDir)
            return (false, "Commander profile changed during scan; result discarded.", null);
        Volatile.Write(ref _lastMissionScan, parsed);
        InvokeStateChangedSafe();

        if (speakSummary && speakReplies && _alertSpeech is not null && !string.IsNullOrWhiteSpace(parsed.Summary))
            SpeakVisionSummaryIfAllowed(parsed.Summary, interfaceLanguage);

        return (true, parsed.Summary, parsed);
    }

    /// <summary>
    /// Captures Pioneer Supplies or Bartender UI screens and persists spotted G2/G3 gear & mods locally.
    /// </summary>
    public async Task<(bool Success, string Summary, PioneerShopScanResult? Result)> ScanPioneerOrBartenderAsync(
        bool speakSummary = false,
        CancellationToken ct = default)
    {
        bool aiEnabled;
        bool speakReplies;
        string interfaceLanguage;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            aiEnabled = cfg.EnableAiCopilot;
            speakReplies = cfg.AiSpeakReplies;
            interfaceLanguage = cfg.InterfaceLanguage;
        }
        if (!aiEnabled)
            return (false, "COVAS AI is disabled in Settings.", null);

        long scanGeneration;
        lock (_sync)
            scanGeneration = _directoryGeneration;
        var state = GetEffectiveState(out bool hideLocation, out bool hideCredits);

        string systemPrompt =
            "You are an Elite Dangerous Odyssey Pioneer Supplies / Bartender optical parser. Respond ONLY with valid JSON (no markdown) with schema:\n" +
            "{\"shopKind\":\"pioneer or bartender\",\"summary\":\"short 1-2 sentence summary\",\"items\":[{\"itemName\":\"string\",\"grade\":3,\"modifications\":\"comma separated pre-engineered mods or stock details\",\"priceCredits\":0}]}.";

        string userPrompt =
            $"System: {state.CurrentSystem}; Station: {state.StationName}. " +
            "Extract every visible suit, weapon, or Odyssey material/good offer with its exact Grade (1/2/3 or 0), pre-engineered modifications, and CR price.";

        var (ok, rawReply) = await _aiCopilot
            .RunStructuredVisionPromptAsync(systemPrompt, userPrompt, maxWidth: 1600, jpegQuality: 85, externalCt: ct, maxTokensOverride: 1600)
            .ConfigureAwait(false);

        if (!ok)
            return (false, string.IsNullOrWhiteSpace(rawReply) ? "Pioneer / Bartender scan failed." : rawReply, null);

        var parsed = ParsePioneerResponse(rawReply, state);
        parsed = RedactPioneerScanIfPrivacyActive(parsed);
        if (!RecordPioneerScanResult(parsed, scanGeneration, persistFinds: !_fileWatcher.IsReplayMode && !hideLocation && !hideCredits))
            return (false, "Commander profile changed during scan; result discarded.", null);
        InvokeStateChangedSafe();

        if (speakSummary && speakReplies && _alertSpeech is not null && !string.IsNullOrWhiteSpace(parsed.Summary))
            SpeakVisionSummaryIfAllowed(parsed.Summary, interfaceLanguage);

        return (true, parsed.Summary, parsed);
    }

    private ShipState GetEffectiveState(out bool hideLocation, out bool hideCredits)
    {
        var raw = _fileWatcher.State;
        if (StreamerPrivacy is { } sp)
        {
            var ps = sp.GetSettingsSnapshot();
            if (StreamerPrivacyService.ShouldRedact(ps, "desktop"))
            {
                hideLocation = ps.HideLocation;
                hideCredits = ps.HideCredits;
                return sp.CreateSanitizedSnapshot(raw, ps, "desktop");
            }
        }
        hideLocation = false;
        hideCredits = false;
        return raw;
    }

    private void SpeakVisionSummaryIfAllowed(string summary, string interfaceLanguage)
    {
        if (_alertSpeech is null)
            return;

        if (StreamerPrivacy?.GetSettingsSnapshot() is { } privacy &&
            StreamerPrivacyService.ShouldRedact(privacy, "tts"))
        {
            if (privacy.HideLocation || privacy.HideCredits)
                return;
            string redacted = StreamerPrivacyService.RedactFreeText(summary, _fileWatcher.State, privacy, "tts");
            string normRedacted = AiTextUtilities.NormalizeTextForSpeech(redacted, interfaceLanguage);
            if (!string.IsNullOrWhiteSpace(normRedacted))
                _alertSpeech.SpeakCustomText(normRedacted);
            return;
        }

        string norm = AiTextUtilities.NormalizeTextForSpeech(summary, interfaceLanguage);
        if (!string.IsNullOrWhiteSpace(norm))
            _alertSpeech.SpeakCustomText(norm);
    }

    /// <summary>
    /// Formats a community-ready "Sharing is Caring" summary for clipboard export.
    /// </summary>
    public static string FormatSharingIsCaringText(PioneerShopItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        string gradeTag = item.Grade > 0 ? $"G{item.Grade} " : "";
        string modsTag = string.IsNullOrWhiteSpace(item.Modifications) ? "" : $" ({item.Modifications.Trim()})";
        string priceTag = item.PriceCredits > 0
            ? $" · {item.PriceCredits.ToString("N0", CultureInfo.InvariantCulture)} CR"
            : "";
        string loc = string.IsNullOrWhiteSpace(item.StationName)
            ? item.StarSystem
            : $"{item.StarSystem} — {item.StationName}";
        return $"[{loc}] {gradeTag}{item.ItemName}{modsTag}{priceTag} · Spotted via HUDnopy";
    }

    /// <summary>
    /// Explicitly shares one saved Pioneer/Bartender find to Discord only when triggered by the user.
    /// </summary>
    public Task<(bool Success, string Message)> SharePioneerFindToDiscordAsync(
        string? itemId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(itemId))
            return Task.FromResult((false, "Missing item identifier."));

        if (StreamerPrivacy?.GetSettingsSnapshot() is { } ps &&
            StreamerPrivacyService.ShouldRedact(ps, "desktop") &&
            (ps.HideLocation || ps.HideCredits || ps.HideCarrier))
        {
            return Task.FromResult((false, "Discord share blocked while Streamer Privacy is active."));
        }

        if (_discord is null)
            return Task.FromResult((false, "Discord service unavailable."));

        bool discordEnabled;
        bool hasWebhook;
        lock (ConfigService.StateSyncRoot)
        {
            discordEnabled = _configService.Current.EnableDiscord;
            hasWebhook = !string.IsNullOrWhiteSpace(_configService.Current.DiscordWebhookUrl);
        }
        if (!discordEnabled || !hasWebhook)
            return Task.FromResult((false, "Discord integration is disabled or Webhook URL is empty."));

        var found = SavedPioneerFinds.FirstOrDefault(i => string.Equals(i.Id, itemId.Trim(), StringComparison.OrdinalIgnoreCase));
        if (found is null)
            return Task.FromResult((false, "Saved Pioneer/Bartender find not found."));

        string title = $"🛒 Odyssey {found.ShopKind.ToUpperInvariant()} Find · {found.StarSystem}";
        string desc = FormatSharingIsCaringText(found);
        return _discord.SendWebhookAsync(title, desc, colorHex: 0x00E676, ct);
    }

    public void ClearSavedPioneerFinds()
    {
        IReadOnlyList<PioneerShopItem> empty = Array.Empty<PioneerShopItem>();
        lock (_sync)
        {
            Volatile.Write(ref _savedPioneerFinds, empty);
            Volatile.Write(ref _lastPioneerScan, null);
        }
        PersistLatestFinds();
        InvokeStateChangedSafe();
    }

    private const int MaxParsedVisionEntries = 40;

    private static string TruncateField(string? value, int maxLen) =>
        string.IsNullOrEmpty(value) ? "" : (value.Length <= maxLen ? value : value[..maxLen]);

    private MissionBoardScanResult RedactMissionScanIfPrivacyActive(MissionBoardScanResult parsed)
    {
        if (StreamerPrivacy?.GetSettingsSnapshot() is not { } ps ||
            !StreamerPrivacyService.ShouldRedact(ps, "desktop"))
        {
            return parsed;
        }
        var raw = _fileWatcher.State;
        string summary = StreamerPrivacyService.RedactFreeText(parsed.Summary, raw, ps, "desktop");
        var missions = parsed.Missions
            .Select(m => m with
            {
                Faction = StreamerPrivacyService.RedactFreeText(m.Faction, raw, ps, "desktop"),
                TargetFaction = StreamerPrivacyService.RedactFreeText(m.TargetFaction, raw, ps, "desktop"),
                Title = StreamerPrivacyService.RedactFreeText(m.Title, raw, ps, "desktop"),
                RecommendationNote = StreamerPrivacyService.RedactFreeText(m.RecommendationNote, raw, ps, "desktop"),
                RewardCredits = ps.HideCredits ? 0 : m.RewardCredits
            })
            .ToList();
        return parsed with { Summary = summary, Missions = missions };
    }

    private PioneerShopScanResult RedactPioneerScanIfPrivacyActive(PioneerShopScanResult parsed)
    {
        if (StreamerPrivacy?.GetSettingsSnapshot() is not { } ps ||
            !StreamerPrivacyService.ShouldRedact(ps, "desktop"))
        {
            return parsed;
        }
        var raw = _fileWatcher.State;
        string summary = StreamerPrivacyService.RedactFreeText(parsed.Summary, raw, ps, "desktop");
        var items = parsed.Items
            .Select(i => i with
            {
                StarSystem = ps.HideLocation ? StreamerPrivacyService.RedactedTag : StreamerPrivacyService.RedactFreeText(i.StarSystem, raw, ps, "desktop"),
                StationName = ps.HideLocation ? StreamerPrivacyService.RedactedTag : StreamerPrivacyService.RedactFreeText(i.StationName, raw, ps, "desktop"),
                PriceCredits = ps.HideCredits ? 0 : i.PriceCredits
            })
            .ToList();
        return parsed with { Summary = summary, Items = items };
    }

    internal static MissionBoardScanResult ParseMissionBoardResponse(
        string rawReply,
        ShipState state,
        IReadOnlyList<string> missingWishlistMaterials,
        IReadOnlyList<string> watchedBgsFactions)
    {
        var rawEntries = new List<(string Faction, string TargetFaction, string Title, string RewardType, string Materials, long Credits, double DistanceLy, string Note)>();
        string summary = "";

        if (TryExtractJsonObject(rawReply, out var doc))
        {
            using (doc)
            {
                var root = doc.RootElement;
                summary = TruncateField(ReadString(root, "summary"), 500);
                if (root.TryGetProperty("missions", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        if (rawEntries.Count >= MaxParsedVisionEntries) break;
                        if (el.ValueKind != JsonValueKind.Object) continue;
                        rawEntries.Add((
                            TruncateField(ReadString(el, "faction"), 120),
                            TruncateField(ReadString(el, "targetFaction"), 120),
                            TruncateField(ReadString(el, "title"), 160),
                            TruncateField(ReadString(el, "rewardType"), 80),
                            TruncateField(ReadString(el, "engineeringMaterials"), 240),
                            ReadLong(el, "rewardCredits"),
                            ReadDouble(el, "distanceLy"),
                            TruncateField(ReadString(el, "note"), 240)));
                    }
                }
            }
        }

        var activeTargets = state.MassacreStacks
            .Where(static m => !string.IsNullOrWhiteSpace(m.TargetFaction))
            .Select(static m => m.TargetFaction.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Also treat duplicate targetFaction offers from distinct issuing factions within the scan as stackable.
        var scanTargetFactionCounts = rawEntries
            .Where(static e => !string.IsNullOrWhiteSpace(e.TargetFaction))
            .GroupBy(static e => e.TargetFaction.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                static g => g.Key,
                static g => g.Select(x => x.Faction.Trim()).Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                StringComparer.OrdinalIgnoreCase);

        var evaluated = new List<MissionBoardEntry>(rawEntries.Count);
        foreach (var raw in rawEntries)
        {
            string mats = raw.Materials;
            bool wishlistHit = missingWishlistMaterials.Any(m => mats.Contains(m, StringComparison.OrdinalIgnoreCase)) ||
                               HighValueMaterials.Any(h => mats.Contains(h, StringComparison.OrdinalIgnoreCase));

            bool isMassacre = raw.Title.Contains("massacre", StringComparison.OrdinalIgnoreCase) ||
                              raw.Title.Contains("pirat", StringComparison.OrdinalIgnoreCase) ||
                              raw.Title.Contains("masacre", StringComparison.OrdinalIgnoreCase) ||
                              !string.IsNullOrWhiteSpace(raw.TargetFaction);

            bool overlapsActive = isMassacre &&
                                  !string.IsNullOrWhiteSpace(raw.Faction) &&
                                  !string.IsNullOrWhiteSpace(raw.TargetFaction) &&
                                  state.MassacreStacks.Any(s =>
                                      string.Equals(s.IssuingFaction, raw.Faction, StringComparison.OrdinalIgnoreCase) &&
                                      string.Equals(s.TargetFaction, raw.TargetFaction, StringComparison.OrdinalIgnoreCase));

            bool sharesTargetWithActiveOtherFaction =
                isMassacre &&
                !overlapsActive &&
                !string.IsNullOrWhiteSpace(raw.TargetFaction) &&
                activeTargets.Contains(raw.TargetFaction.Trim());

            bool sharesTargetWithinBoardOtherFaction =
                isMassacre &&
                !overlapsActive &&
                !string.IsNullOrWhiteSpace(raw.TargetFaction) &&
                scanTargetFactionCounts.TryGetValue(raw.TargetFaction.Trim(), out int distinctIssuers) &&
                distinctIssuers > 1;

            bool validStack = sharesTargetWithActiveOtherFaction || sharesTargetWithinBoardOtherFaction;

            bool watchedBgs = !string.IsNullOrWhiteSpace(raw.Faction) &&
                              watchedBgsFactions.Any(w => w.Contains(raw.Faction, StringComparison.OrdinalIgnoreCase) ||
                                                          raw.Faction.Contains(w, StringComparison.OrdinalIgnoreCase));

            string note = raw.Note;
            if (string.IsNullOrWhiteSpace(note))
            {
                if (overlapsActive)
                    note = "Overlaps active massacre faction (does not double-count kills).";
                else if (validStack)
                    note = "Clean massacre stack from distinct issuing faction.";
                else if (wishlistHit)
                    note = "High-value / wishlist engineering materials.";
                else if (watchedBgs)
                    note = "Watched BGS faction offer.";
            }

            evaluated.Add(new MissionBoardEntry(
                raw.Faction,
                raw.TargetFaction,
                raw.Title,
                raw.RewardType,
                mats,
                Math.Max(0, raw.Credits),
                Math.Round(Math.Max(0, raw.DistanceLy), 2),
                wishlistHit,
                validStack,
                overlapsActive,
                watchedBgs,
                note));
        }

        var ordered = evaluated
            .OrderByDescending(static m => m.IsWishlistMaterialMatch ? 1 : 0)
            .ThenByDescending(static m => m.IsValidMassacreStack ? 1 : 0)
            .ThenByDescending(static m => m.IsWatchedBgsFaction ? 1 : 0)
            .ThenBy(static m => m.OverlapsActiveMassacre ? 1 : 0)
            .ThenByDescending(static m => m.DistanceLy > 0.1 ? m.RewardCredits / m.DistanceLy : m.RewardCredits)
            .ToList();

        if (string.IsNullOrWhiteSpace(summary))
        {
            int matHits = ordered.Count(static m => m.IsWishlistMaterialMatch);
            int stackHits = ordered.Count(static m => m.IsValidMassacreStack);
            if (ordered.Count > 0)
            {
                summary = $"Analyzed {ordered.Count} mission(s): {matHits} material match(es), {stackHits} clean massacre stack(s).";
            }
            else
            {
                string sanitized = AiTextUtilities.StripInternalTags(rawReply);
                summary = !string.IsNullOrWhiteSpace(sanitized) && !sanitized.TrimStart().StartsWith('{')
                    ? sanitized
                    : "No valid mission entries detected in the scan.";
            }
        }

        return new MissionBoardScanResult(
            state.CurrentSystem,
            state.StationName,
            summary,
            ordered,
            DateTimeOffset.UtcNow);
    }

    internal static PioneerShopScanResult ParsePioneerResponse(string rawReply, ShipState state)
    {
        string shopKind = "pioneer";
        string summary = "";
        var items = new List<PioneerShopItem>();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        if (TryExtractJsonObject(rawReply, out var doc))
        {
            using (doc)
            {
                var root = doc.RootElement;
                string rawKind = ReadString(root, "shopKind");
                if (rawKind.Contains("bartender", StringComparison.OrdinalIgnoreCase))
                    shopKind = "bartender";
                summary = TruncateField(ReadString(root, "summary"), 500);

                if (root.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        if (items.Count >= MaxParsedVisionEntries) break;
                        if (el.ValueKind != JsonValueKind.Object) continue;
                        string name = TruncateField(ReadString(el, "itemName"), 120);
                        if (string.IsNullOrWhiteSpace(name)) continue;

                        int grade = ReadGrade(el, "grade");
                        string mods = TruncateField(ReadString(el, "modifications"), 240);
                        long price = Math.Max(0, ReadLong(el, "priceCredits"));

                        items.Add(new PioneerShopItem(
                            Id: Guid.NewGuid().ToString("N")[..10],
                            ShopKind: shopKind,
                            ItemName: name,
                            Grade: grade,
                            Modifications: mods,
                            PriceCredits: price,
                            StarSystem: state.CurrentSystem,
                            StationName: state.StationName,
                            DiscoveredAtUtc: now));
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(summary))
        {
            int g3Count = items.Count(static i => i.Grade >= 2);
            if (items.Count > 0)
            {
                summary = $"Spotted {items.Count} item(s) at {state.StationName} ({g3Count} G2/G3 pre-engineered).";
            }
            else
            {
                string sanitized = AiTextUtilities.StripInternalTags(rawReply);
                summary = !string.IsNullOrWhiteSpace(sanitized) && !sanitized.TrimStart().StartsWith('{')
                    ? sanitized
                    : "No valid Pioneer or Bartender items detected in the scan.";
            }
        }

        return new PioneerShopScanResult(
            state.CurrentSystem,
            state.StationName,
            shopKind,
            summary,
            items,
            now);
    }

    private bool RecordPioneerScanResult(PioneerShopScanResult parsed, long expectedGeneration, bool persistFinds = true)
    {
        IReadOnlyList<PioneerShopItem>? toPersist = null;
        lock (_sync)
        {
            if (_directoryGeneration != expectedGeneration)
                return false;
            if (persistFinds && parsed.Items.Count > 0)
            {
                var merged = new List<PioneerShopItem>(_savedPioneerFinds);
                foreach (var item in parsed.Items)
                {
                    bool duplicate = merged.Any(existing =>
                        string.Equals(existing.StarSystem, item.StarSystem, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(existing.StationName, item.StationName, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(existing.ItemName, item.ItemName, StringComparison.OrdinalIgnoreCase) &&
                        existing.Grade == item.Grade &&
                        string.Equals(existing.Modifications, item.Modifications, StringComparison.OrdinalIgnoreCase));
                    if (!duplicate)
                        merged.Insert(0, item);
                }

                if (merged.Count > MaxStoredFinds)
                    merged.RemoveRange(MaxStoredFinds, merged.Count - MaxStoredFinds);

                Volatile.Write(ref _savedPioneerFinds, merged);
                toPersist = merged;
            }

            Volatile.Write(ref _lastPioneerScan, parsed);
        }

        if (toPersist is not null)
            PersistLatestFinds();
        return true;
    }

    private static IReadOnlyList<PioneerShopItem> LoadFindsFromDiskUnsafe(string findsPath)
    {
        try
        {
            if (!File.Exists(findsPath))
                return Array.Empty<PioneerShopItem>();
            var fi = new FileInfo(findsPath);
            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                AppDiagnosticsLogger.Warn("SpecializedVision", "Refusing to read reparse-point pioneer-finds.json.");
                return Array.Empty<PioneerShopItem>();
            }
            string? dir = Path.GetDirectoryName(findsPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir) && (new DirectoryInfo(dir).Attributes & FileAttributes.ReparsePoint) != 0)
            {
                AppDiagnosticsLogger.Warn("SpecializedVision", "Refusing to read pioneer-finds.json from reparse-point directory.");
                return Array.Empty<PioneerShopItem>();
            }

            const long maxFindsFileBytes = 2L * 1024 * 1024;
            if (fi.Length > maxFindsFileBytes)
            {
                AppDiagnosticsLogger.Warn("SpecializedVision", "pioneer-finds.json exceeded 2 MiB safety limit; skipping load.");
                return Array.Empty<PioneerShopItem>();
            }

            string json = File.ReadAllText(findsPath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<List<PioneerShopItem?>>(json, HttpClientHeaderDefaults.CaseInsensitiveJsonOptions);
            if (parsed is not { Count: > 0 })
                return Array.Empty<PioneerShopItem>();

            var clean = new List<PioneerShopItem>(Math.Min(parsed.Count, MaxStoredFinds));
            foreach (var raw in parsed)
            {
                if (raw is null)
                    continue;
                clean.Add(new PioneerShopItem(
                    string.IsNullOrWhiteSpace(raw.Id) ? Guid.NewGuid().ToString("N")[..12] : raw.Id,
                    string.IsNullOrWhiteSpace(raw.ShopKind) ? "pioneer" : raw.ShopKind,
                    raw.ItemName ?? "",
                    Math.Clamp(raw.Grade, 0, 5),
                    raw.Modifications ?? "",
                    Math.Max(0, raw.PriceCredits),
                    raw.StarSystem ?? "",
                    raw.StationName ?? "",
                    raw.DiscoveredAtUtc));
                if (clean.Count >= MaxStoredFinds)
                    break;
            }
            return clean.Count > 0 ? clean : Array.Empty<PioneerShopItem>();
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("SpecializedVision", $"Failed to load pioneer-finds.json: {ex.Message}");
            return Array.Empty<PioneerShopItem>();
        }
    }

    private void PersistLatestFinds()
    {
        lock (_ioLock)
        {
            string dir;
            string path;
            IReadOnlyList<PioneerShopItem> items;
            lock (_sync)
            {
                dir = _storageDir;
                path = _findsFilePath;
                items = Volatile.Read(ref _savedPioneerFinds);
            }
            WriteFindsUnsafe(dir, path, items);
        }
    }

    private static void WriteFindsUnsafe(string dir, string path, IReadOnlyList<PioneerShopItem> items)
    {
        string json;
        try
        {
            json = JsonSerializer.Serialize(items, StorageJsonOptions);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("SpecializedVision", $"Failed to serialize pioneer-finds.json: {ex.Message}");
            return;
        }

        try
        {
            if (Directory.Exists(dir) && (new DirectoryInfo(dir).Attributes & FileAttributes.ReparsePoint) != 0)
            {
                AppDiagnosticsLogger.Warn("SpecializedVision", "Refusing to write pioneer-finds.json into reparse-point directory.");
                return;
            }
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                AppDiagnosticsLogger.Warn("SpecializedVision", "Refusing to overwrite reparse-point pioneer-finds.json.");
                return;
            }
            Directory.CreateDirectory(dir);
            JournalEventHelpers.AtomicWriteUtf8File(path, json);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("SpecializedVision", $"Failed to save pioneer-finds.json: {ex.Message}");
        }
    }

    private void InvokeStateChangedSafe()
    {
        var handler = StateChanged;
        if (handler is null)
            return;
        foreach (var sub in Delegate.EnumerateInvocationList(handler))
        {
            try { sub(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("SpecializedVision", $"StateChanged subscriber failed: {ex.Message}"); }
        }
    }

    private static bool TryExtractJsonObject(string raw, out JsonDocument doc)
    {
        doc = null!;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        // Strip reasoning blocks and internal tags before locating JSON braces.
        string cleaned = AiTextUtilities.StripInternalTags(raw);
        if (string.IsNullOrWhiteSpace(cleaned))
            return false;

        int searchFrom = 0;
        while (searchFrom < cleaned.Length)
        {
            int start = cleaned.IndexOf('{', searchFrom);
            if (start < 0)
                return false;

            int end = FindMatchingBraceEnd(cleaned, start);
            if (end > start)
            {
                string candidate = cleaned[start..(end + 1)];
                try
                {
                    var parsed = JsonDocument.Parse(candidate, LenientJsonDocOptions);
                    if (parsed.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        doc = parsed;
                        return true;
                    }
                    parsed.Dispose();
                }
                catch (JsonException)
                {
                    // Try the next balanced '{' candidate in case prose had an earlier '{'.
                }
            }

            searchFrom = start + 1;
        }

        return false;
    }

    private static int FindMatchingBraceEnd(string text, int startIndex)
    {
        int depth = 0;
        bool inString = false;
        bool escaped = false;

        for (int i = startIndex; i < text.Length; i++)
        {
            char ch = text[i];
            if (inString)
            {
                if (escaped)
                    escaped = false;
                else if (ch == '\\')
                    escaped = true;
                else if (ch == '"')
                    inString = false;
                continue;
            }

            if (ch == '"')
                inString = true;
            else if (ch == '{')
                depth++;
            else if (ch == '}')
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }

        return -1;
    }

    private static string ReadString(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el))
            return "";

        if (el.ValueKind == JsonValueKind.String)
            return (el.GetString() ?? "").Trim();

        if (el.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var item in el.EnumerateArray())
            {
                string s = item.ValueKind == JsonValueKind.String
                    ? (item.GetString() ?? "").Trim()
                    : item.ValueKind == JsonValueKind.Number
                        ? item.GetRawText().Trim()
                        : "";
                if (!string.IsNullOrWhiteSpace(s))
                    parts.Add(s);
            }
            return string.Join(", ", parts);
        }

        return "";
    }

    private static int ReadGrade(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el))
            return 0;

        if (el.ValueKind == JsonValueKind.Number)
            return (int)Math.Clamp(ReadLong(obj, prop), 0L, 5L);

        if (el.ValueKind == JsonValueKind.String)
        {
            string s = (el.GetString() ?? "").Trim();
            if (string.IsNullOrEmpty(s))
                return 0;

            foreach (char ch in s)
            {
                if (ch is >= '0' and <= '5')
                    return ch - '0';
            }
        }

        return 0;
    }

    private static long ReadLong(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el))
            return 0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long val))
            return val;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d) && double.IsFinite(d))
        {
            double rounded = Math.Round(d);
            if (rounded >= long.MinValue && rounded <= long.MaxValue)
                return (long)rounded;
        }
        if (el.ValueKind == JsonValueKind.String)
        {
            string raw = (el.GetString() ?? "").Trim();
            if (raw.EndsWith("CREDITS", StringComparison.OrdinalIgnoreCase))
                raw = raw[..^7].Trim();
            else if (raw.EndsWith("CR", StringComparison.OrdinalIgnoreCase))
                raw = raw[..^2].Trim();

            raw = raw.Replace(",", "").Replace(" ", "");
            if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
                return parsed;
        }
        return 0;
    }

    private static double ReadDouble(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el))
            return 0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double val) && double.IsFinite(val))
            return val;
        if (el.ValueKind == JsonValueKind.String)
        {
            string raw = (el.GetString() ?? "").Trim();
            if (raw.EndsWith("LY", StringComparison.OrdinalIgnoreCase))
                raw = raw[..^2].Trim();

            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
                double.IsFinite(parsed))
                return parsed;
        }
        return 0;
    }
}
