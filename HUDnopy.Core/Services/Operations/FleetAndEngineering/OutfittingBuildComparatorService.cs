// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Operations/FleetAndEngineering/OutfittingBuildComparatorService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Offline station Outfitting comparator matching live docked store
//              inventory against imported EDSY/Coriolis target builds and safe
//              non-engineered stock upgrade opportunities.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Cross-references station Outfitting inventory against imported EDSY/Coriolis builds
/// and safe unengineered stock module upgrades completely offline.
/// </summary>
public sealed partial class OutfittingBuildComparatorService : IDisposable
{
    private const int MaxDecompressedBytes = 256 * 1024;
    private const int MaxRawInputChars = 256 * 1024;

    private static readonly HashSet<string> SafeUpgradeFamilies = new(StringComparer.OrdinalIgnoreCase)
    {
        "hyperdrive",
        "hyperdrive_overcharge",
        "powerplant",
        "engine",
        "powerdistributor",
        "shieldgenerator",
        "shieldgenerator_fast",
        "fuelscoop"
    };

    [GeneratedRegex(@"_size(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex SizeRegex();

    [GeneratedRegex(@"_class(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex ClassRegex();

    [GeneratedRegex(@"Size(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex SlotSizeRegex();

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly Lock _syncLock = new();
    private readonly List<OutfittingTargetModule> _targetModules = new();

    private OutfittingComparatorSnapshot _current = OutfittingComparatorSnapshot.Empty;
    private string _targetBuildName = "";
    private string _targetShipType = "";
    private string _lastAlertSignature = "";
    private IReadOnlyList<ShipModuleItem>? _lastModulesRef;
    private int _lastModulesCount = -1;
    private IReadOnlyList<OutfittingItem>? _lastOutfittingItemsRef;
    private int _lastOutfittingCount = -1;
    private long? _lastMarketId;
    private string _lastStationName = "";
    private string _lastStarSystem = "";
    private string _lastLang = "";
    private int _targetVersion;
    private int _evaluatedTargetVersion = -1;
    private int _disposed;

    public OutfittingComparatorSnapshot Current => Volatile.Read(ref _current);

    public OutfittingComparatorSnapshot GetSnapshot(bool hideLocation)
    {
        var snap = Volatile.Read(ref _current);
        if (!hideLocation)
            return snap;
        return snap with
        {
            StationName = !string.IsNullOrWhiteSpace(snap.StationName) ? StreamerPrivacyService.RedactedTag : snap.StationName,
            StarSystem = !string.IsNullOrWhiteSpace(snap.StarSystem) ? StreamerPrivacyService.RedactedTag : snap.StarSystem
        };
    }

    /// <summary>
    /// Raised outside internal locks whenever comparison data updates.
    /// </summary>
    public event Action<OutfittingComparatorSnapshot>? SnapshotUpdated;

    /// <summary>
    /// Raised outside internal locks when a station sells previously unalerted target/upgrade matches.
    /// </summary>
    public event Action<OutfittingComparatorSnapshot>? MatchesFound;

    public OutfittingBuildComparatorService(ConfigService configService, EliteFileWatcherService fileWatcher)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));

        string targetSpec;
        string targetName;
        lock (ConfigService.StateSyncRoot)
        {
            targetSpec = _configService.Current.TargetBuildSpec ?? "";
            targetName = _configService.Current.TargetBuildName ?? "";
        }
        if (!string.IsNullOrWhiteSpace(targetSpec) &&
            TryImportTargetBuild(targetSpec, out string name, out string ship, out var mods, out _))
        {
            _targetBuildName = string.IsNullOrWhiteSpace(targetName) ? name : targetName;
            _targetShipType = ship;
            _targetModules.AddRange(mods);
        }

        _fileWatcher.StateUpdated += OnShipStateUpdated;
        Reevaluate(emitAlertOnNewMatches: false);
    }

    /// <summary>
    /// Normalizes a Frontier internal module string into a canonical lowercase token without <c>$</c> or <c>_name;</c>.
    /// </summary>
    public static string NormalizeModuleId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        string clean = raw.Trim();
        if (clean.StartsWith('$'))
            clean = clean[1..];
        if (clean.EndsWith(';'))
            clean = clean[..^1];
        if (clean.EndsWith("_name", StringComparison.OrdinalIgnoreCase))
            clean = clean[..^5];
        return clean.ToLowerInvariant();
    }

    /// <summary>
    /// Extracts module family stem, size (1..8), and class (1=E .. 5=A) from an internal Frontier module ID.
    /// </summary>
    public static bool TryParseModuleSpec(string? rawItem, out string family, out int size, out int classNum)
    {
        family = "";
        size = 0;
        classNum = 0;

        string norm = NormalizeModuleId(rawItem);
        if (string.IsNullOrWhiteSpace(norm))
            return false;

        var sizeMatch = SizeRegex().Match(norm);
        var classMatch = ClassRegex().Match(norm);
        if (!sizeMatch.Success || !classMatch.Success)
            return false;

        if (!int.TryParse(sizeMatch.Groups[1].Value, CultureInfo.InvariantCulture, out size) ||
            !int.TryParse(classMatch.Groups[1].Value, CultureInfo.InvariantCulture, out classNum))
        {
            return false;
        }

        string stem = SizeRegex().Replace(norm, "");
        stem = ClassRegex().Replace(stem, "");
        if (stem.StartsWith("int_", StringComparison.OrdinalIgnoreCase) ||
            stem.StartsWith("hpt_", StringComparison.OrdinalIgnoreCase))
        {
            stem = stem[4..];
        }
        family = stem.Trim('_');
        return !string.IsNullOrWhiteSpace(family) && size is >= 1 and <= 8 && classNum is >= 1 and <= 5;
    }

    /// <summary>
    /// Decodes an EDSY URL, Coriolis import URL, raw Loadout JSON, or module list completely offline.
    /// </summary>
    public static bool TryImportTargetBuild(
        string? rawInput,
        out string buildName,
        out string shipType,
        out List<OutfittingTargetModule> modules,
        out string error,
        string? language = null)
    {
        buildName = "";
        shipType = "";
        modules = new List<OutfittingTargetModule>();
        error = "";
        var ops = OperationsTranslations.ForLanguage(string.IsNullOrWhiteSpace(language) ? "en-GB" : language);

        if (string.IsNullOrWhiteSpace(rawInput))
        {
            error = ops["outfitInputEmptyMsg"];
            return false;
        }
        if (rawInput.Length > MaxRawInputChars)
        {
            error = ops["outfitInputTooLongMsg"];
            return false;
        }

        string trimmed = rawInput.Trim();
        string? jsonCandidate = null;
        string sourceKind = "Custom";

        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            jsonCandidate = trimmed;
            sourceKind = "JSON";
        }
        else if (TryExtractCompressedPayload(trimmed, out string? encodedPayload, out string urlKind))
        {
            sourceKind = urlKind;
            if (!TryDecompressGzipBase64(encodedPayload!, ops, out jsonCandidate, out string gzipErr))
            {
                error = gzipErr;
                return false;
            }
        }
        else if (TryDecompressGzipBase64(trimmed, ops, out string? rawDecompressed, out _))
        {
            jsonCandidate = rawDecompressed;
            sourceKind = "Encoded";
        }

        if (jsonCandidate is not null)
        {
            return TryParseBuildJson(jsonCandidate, sourceKind, ops, out buildName, out shipType, out modules, out error);
        }

        // Fallback: newline or comma separated internal module IDs (e.g. int_hyperdrive_size5_class5)
        string[] tokens = trimmed.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string tok in tokens)
        {
            string norm = NormalizeModuleId(tok);
            if (!norm.Contains('_', StringComparison.Ordinal))
                continue;
            modules.Add(new OutfittingTargetModule(
                norm,
                ModuleDisplayCatalog.Format(norm, string.IsNullOrWhiteSpace(language) ? "en-GB" : language),
                "",
                "List"));
        }

        if (modules.Count == 0)
        {
            error = ops["outfitUnrecognizedFormatMsg"];
            return false;
        }

        buildName = $"Custom ({modules.Count} modules)";
        return true;
    }

    private static bool TryExtractCompressedPayload(string input, out string? encoded, out string sourceKind)
    {
        encoded = null;
        sourceKind = "URL";
        int edsyIdx = input.IndexOf("#/I=", StringComparison.OrdinalIgnoreCase);
        if (edsyIdx >= 0)
        {
            string tail = input[(edsyIdx + 4)..];
            int endIdx = tail.IndexOfAny(['&', ' ', '\t', '\r', '\n']);
            encoded = endIdx >= 0 ? tail[..endIdx] : tail;
            sourceKind = "EDSY";
            return !string.IsNullOrWhiteSpace(encoded);
        }

        int dataIdx = input.IndexOf("data=", StringComparison.OrdinalIgnoreCase);
        if (dataIdx >= 0)
        {
            string tail = input[(dataIdx + 5)..];
            int endIdx = tail.IndexOfAny(['&', '#', ' ', '\t', '\r', '\n']);
            encoded = endIdx >= 0 ? tail[..endIdx] : tail;
            sourceKind = "Coriolis";
            return !string.IsNullOrWhiteSpace(encoded);
        }

        return false;
    }

    private static bool TryDecompressGzipBase64(string encoded, IReadOnlyDictionary<string, string> ops, out string? json, out string error)
    {
        json = null;
        error = "";
        try
        {
            string unescaped = Uri.UnescapeDataString(encoded.Trim());
            string normalizedB64 = unescaped.Replace('-', '+').Replace('_', '/');
            int mod = normalizedB64.Length % 4;
            if (mod == 2) normalizedB64 += "==";
            else if (mod == 3) normalizedB64 += "=";

            byte[] gzBytes = Convert.FromBase64String(normalizedB64);
            using var input = new MemoryStream(gzBytes);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buf = new byte[4096];
            int total = 0;
            int read;
            while ((read = gzip.Read(buf, 0, buf.Length)) > 0)
            {
                total += read;
                if (total > MaxDecompressedBytes)
                {
                    error = ops["outfitPayloadTooLargeMsg"];
                    return false;
                }
                output.Write(buf, 0, read);
            }

            json = output.TryGetBuffer(out var seg)
                ? Encoding.UTF8.GetString(seg.AsSpan())
                : Encoding.UTF8.GetString(output.ToArray());
            return !string.IsNullOrWhiteSpace(json);
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or UriFormatException)
        {
            error = ops["outfitDecodeFailedMsg"];
            return false;
        }
    }

    private static bool TryParseBuildJson(
        string json,
        string sourceKind,
        IReadOnlyDictionary<string, string> ops,
        out string buildName,
        out string shipType,
        out List<OutfittingTargetModule> modules,
        out string error)
    {
        buildName = "";
        shipType = "";
        modules = new List<OutfittingTargetModule>();
        error = "";

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
            {
                root = root[0];
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var innerData) &&
                    innerData.ValueKind == JsonValueKind.Object)
                {
                    root = innerData;
                }
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                error = ops["outfitJsonRootObjectMsg"];
                return false;
            }

            shipType = JsonElementExtensions.GetStr(root, "Ship_Localised")
                ?? JsonElementExtensions.GetStr(root, "Ship")
                ?? JsonElementExtensions.GetStr(root, "ship")
                ?? "";
            string customName = JsonElementExtensions.GetStr(root, "ShipName")
                ?? JsonElementExtensions.GetStr(root, "name")
                ?? "";
            buildName = !string.IsNullOrWhiteSpace(customName)
                ? customName
                : (!string.IsNullOrWhiteSpace(shipType) ? $"{shipType} ({sourceKind})" : $"{sourceKind} Build");

            if (!root.TryGetProperty("Modules", out var modsProp) && !root.TryGetProperty("modules", out modsProp))
            {
                error = ops["outfitJsonNoModulesMsg"];
                return false;
            }

            if (modsProp.ValueKind != JsonValueKind.Array)
            {
                error = ops["outfitJsonModulesArrayMsg"];
                return false;
            }

            foreach (var m in modsProp.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object)
                    continue;
                string slot = JsonElementExtensions.GetStr(m, "Slot") ?? JsonElementExtensions.GetStr(m, "slot") ?? "";
                if (ShipLoadoutExportService.IsCosmeticSlot(slot) ||
                    slot.StartsWith("CargoHatch", StringComparison.OrdinalIgnoreCase) ||
                    slot.StartsWith("PlanetaryApproachSuite", StringComparison.OrdinalIgnoreCase))
                    continue;

                string rawItem = JsonElementExtensions.GetStr(m, "Item") ?? JsonElementExtensions.GetStr(m, "item") ?? "";
                string norm = NormalizeModuleId(rawItem);
                if (string.IsNullOrWhiteSpace(norm))
                    continue;

                modules.Add(new OutfittingTargetModule(
                    norm,
                    ModuleDisplayCatalog.Format(norm, "en-GB"),
                    slot,
                    sourceKind));
            }

            if (modules.Count == 0)
            {
                error = ops["outfitNoModulesFoundMsg"];
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            error = ops["outfitJsonMalformedMsg"];
            return false;
        }
    }

    public bool ImportTargetBuild(string? rawInput, string? customName, out string message)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            message = "Outfitting comparator disposed.";
            return false;
        }
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;
        if (!TryImportTargetBuild(rawInput, out string buildName, out string shipType, out var mods, out string err, lang))
        {
            message = err;
            return false;
        }

        string effectiveName = string.IsNullOrWhiteSpace(customName) ? buildName : customName.Trim();
        lock (_syncLock)
        {
            _targetBuildName = effectiveName;
            _targetShipType = shipType;
            _targetModules.Clear();
            _targetModules.AddRange(mods);
            _lastAlertSignature = "";
            _targetVersion++;
        }

        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.TargetBuildName = effectiveName;
            _configService.Current.TargetBuildSpec = (rawInput ?? "").Trim();
        }
        _configService.Save();

        Reevaluate(emitAlertOnNewMatches: !_fileWatcher.IsReplayMode);
        message = $"Imported '{effectiveName}' ({mods.Count} modules).";
        return true;
    }

    public void ClearTargetBuild()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        lock (_syncLock)
        {
            _targetBuildName = "";
            _targetShipType = "";
            _targetModules.Clear();
            _lastAlertSignature = "";
            _targetVersion++;
        }

        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.TargetBuildName = "";
            _configService.Current.TargetBuildSpec = "";
        }
        _configService.Save();

        Reevaluate(emitAlertOnNewMatches: false);
    }

    public OutfittingComparatorSnapshot Reevaluate(bool emitAlertOnNewMatches = true) =>
        ReevaluateCore(emitAlertOnNewMatches, skipIfUnchanged: false);

    public void RefreshForLanguage()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        Reevaluate(emitAlertOnNewMatches: false);
    }

    private OutfittingComparatorSnapshot ReevaluateCore(bool emitAlertOnNewMatches, bool skipIfUnchanged)
    {
        var state = _fileWatcher.State;
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;

        OutfittingComparatorSnapshot snap;
        bool shouldEmitMatchAlert = false;

        lock (_syncLock)
        {
            string stationName = state.Outfitting.StationName ?? "";
            string starSystem = state.Outfitting.StarSystem ?? "";
            if (skipIfUnchanged &&
                _evaluatedTargetVersion == _targetVersion &&
                ReferenceEquals(state.ShipModules, _lastModulesRef) &&
                state.ShipModules.Count == _lastModulesCount &&
                ReferenceEquals(state.Outfitting.Items, _lastOutfittingItemsRef) &&
                state.Outfitting.Items.Count == _lastOutfittingCount &&
                state.Outfitting.MarketId == _lastMarketId &&
                string.Equals(stationName, _lastStationName, StringComparison.Ordinal) &&
                string.Equals(starSystem, _lastStarSystem, StringComparison.Ordinal) &&
                string.Equals(lang, _lastLang, StringComparison.Ordinal))
            {
                return _current;
            }

            _evaluatedTargetVersion = _targetVersion;
            _lastModulesRef = state.ShipModules;
            _lastModulesCount = state.ShipModules.Count;
            _lastOutfittingItemsRef = state.Outfitting.Items;
            _lastOutfittingCount = state.Outfitting.Items.Count;
            _lastMarketId = state.Outfitting.MarketId;
            _lastStationName = stationName;
            _lastStarSystem = starSystem;
            _lastLang = lang;

            snap = EvaluateLocked(state, lang);
            Volatile.Write(ref _current, snap);

            if (emitAlertOnNewMatches && snap.StationMatches.Count > 0 && !string.IsNullOrWhiteSpace(snap.StationName))
            {
                string sig = $"{snap.StationName}|{state.Outfitting.MarketId}|" +
                             string.Join(',', snap.StationMatches.Take(6).Select(static m => $"{m.MatchKind}:{m.ItemInternal}"));
                if (!string.Equals(sig, _lastAlertSignature, StringComparison.OrdinalIgnoreCase))
                {
                    _lastAlertSignature = sig;
                    shouldEmitMatchAlert = true;
                }
            }
        }

        if (Volatile.Read(ref _disposed) == 0)
        {
            foreach (var handler in Delegate.EnumerateInvocationList(SnapshotUpdated))
            {
                try { handler(snap); }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("OutfittingComparator", $"Snapshot subscriber failed: {ex.Message}"); }
            }
            if (shouldEmitMatchAlert)
            {
                foreach (var handler in Delegate.EnumerateInvocationList(MatchesFound))
                {
                    try { handler(snap); }
                    catch (Exception ex) { AppDiagnosticsLogger.Warn("OutfittingComparator", $"MatchesFound subscriber failed: {ex.Message}"); }
                }
            }
        }
        return snap;
    }

    private OutfittingComparatorSnapshot EvaluateLocked(ShipState state, string language)
    {
        var installedCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in state.ShipModules)
        {
            if (mod is null) continue;
            string norm = NormalizeModuleId(mod.Item);
            if (!string.IsNullOrWhiteSpace(norm))
                installedCounts[norm] = installedCounts.GetValueOrDefault(norm) + 1;
        }

        // Compute missing target modules honoring multiset counts
        var remainingInstalled = new Dictionary<string, int>(installedCounts, StringComparer.OrdinalIgnoreCase);
        var missingTargets = new List<OutfittingTargetModule>();
        foreach (var t in _targetModules)
        {
            int count = remainingInstalled.GetValueOrDefault(t.ItemInternal);
            if (count > 0)
            {
                remainingInstalled[t.ItemInternal] = count - 1;
            }
            else
            {
                missingTargets.Add(t with { DisplayName = ModuleDisplayCatalog.Format(t.ItemInternal, language) });
            }
        }

        var stationCatalog = new Dictionary<string, OutfittingItem>(StringComparer.OrdinalIgnoreCase);
        var stationByFamily = new Dictionary<string, List<(string Norm, int Size, int Class, OutfittingItem Offer)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var offer in state.Outfitting.Items)
        {
            if (offer is null) continue;
            string norm = NormalizeModuleId(offer.Name);
            if (string.IsNullOrWhiteSpace(norm) || !stationCatalog.TryAdd(norm, offer))
                continue;
            if (TryParseModuleSpec(norm, out string fam, out int sz, out int cls) && SafeUpgradeFamilies.Contains(fam))
            {
                if (!stationByFamily.TryGetValue(fam, out var list))
                    stationByFamily[fam] = list = new List<(string, int, int, OutfittingItem)>();
                list.Add((norm, sz, cls, offer));
            }
        }

        var matches = new List<OutfittingBuildMatch>();
        var seenMatchItems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Target build hits in station Outfitting
        foreach (var missing in missingTargets)
        {
            if (stationCatalog.TryGetValue(missing.ItemInternal, out var offer) &&
                seenMatchItems.Add("target:" + missing.ItemInternal))
            {
                matches.Add(new OutfittingBuildMatch(
                    offer.Id,
                    missing.ItemInternal,
                    ModuleDisplayCatalog.Format(missing.ItemInternal, language),
                    "target",
                    "—",
                    missing.SlotHint,
                    offer.BuyPrice,
                    offer.BuyPriceDisplay,
                    string.Format(CultureInfo.InvariantCulture, OperationsTranslations.ForLanguage(language)["outfitMatchesBuildFmt"], _targetBuildName)));
            }
        }

        // 2. Safe stock upgrades for UNENGINEERED modules in key flight/power families
        if (stationByFamily.Count > 0)
        {
            foreach (var inst in state.ShipModules)
            {
                if (inst is null || !string.IsNullOrWhiteSpace(inst.Engineering))
                    continue;

                if (!TryParseModuleSpec(inst.Item, out string instFamily, out int instSize, out int instClass))
                    continue;

                if (!stationByFamily.TryGetValue(instFamily, out var familyOffers))
                    continue;

                var slotSizeMatch = SlotSizeRegex().Match(inst.Slot ?? "");
                int maxSlotSize = slotSizeMatch.Success && int.TryParse(slotSizeMatch.Groups[1].Value, CultureInfo.InvariantCulture, out int parsedSlotSize)
                    ? parsedSlotSize
                    : instSize;

                string installedDisplay = string.IsNullOrWhiteSpace(inst.DisplayName)
                    ? ModuleDisplayCatalog.Format(inst.Item, language)
                    : inst.DisplayName;

                OutfittingItem? bestUpgrade = null;
                int bestClass = instClass;
                int bestSize = instSize;
                string bestNorm = "";

                foreach (var (offerNorm, offerSize, offerClass, offer) in familyOffers)
                {
                    bool betterSameSize = offerSize == bestSize && offerClass > bestClass;
                    bool betterLargerSize = offerSize > bestSize && offerSize <= maxSlotSize && offerClass >= instClass;
                    if (!betterSameSize && !betterLargerSize)
                        continue;

                    bestUpgrade = offer;
                    bestClass = offerClass;
                    bestSize = offerSize;
                    bestNorm = offerNorm;
                }

                if (bestUpgrade is not null && seenMatchItems.Add("upgrade:" + inst.Slot + ":" + bestNorm))
                {
                    char gradeChar = (char)('F' - Math.Clamp(bestClass, 1, 5));
                    matches.Add(new OutfittingBuildMatch(
                        bestUpgrade.Id,
                        bestNorm,
                        ModuleDisplayCatalog.Format(bestNorm, language),
                        "upgrade",
                        installedDisplay,
                        inst.Slot ?? "",
                        bestUpgrade.BuyPrice,
                        bestUpgrade.BuyPriceDisplay,
                        $"Stock upgrade -> {bestSize}{gradeChar}"));
                }
            }
        }

        var orderedMatches = matches
            .OrderBy(static m => m.MatchKind == "target" ? 0 : 1)
            .ThenBy(static m => m.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        return new OutfittingComparatorSnapshot(
            _targetBuildName,
            _targetShipType,
            _targetModules.Count,
            missingTargets.Count,
            state.Outfitting.StationName ?? "",
            state.Outfitting.StarSystem ?? "",
            orderedMatches,
            missingTargets,
            DateTimeOffset.UtcNow);
    }

    private void OnShipStateUpdated(ShipState _)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        ReevaluateCore(emitAlertOnNewMatches: !_fileWatcher.IsReplayMode, skipIfUnchanged: true);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _fileWatcher.StateUpdated -= OnShipStateUpdated;
    }
}
