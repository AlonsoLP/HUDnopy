// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Operations/FlightChecklistService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Interactive aviation-style Pre-Flight / Pre-Expedition checklists
//              with live telemetry auto-checks, custom persisted items, voice
//              progression, and Undocked safety warnings.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Evaluates interactive pre-flight checklists against live Cargo, Modules, Fuel, Hull,
/// and On-Foot telemetry with zero-LLM voice progression and Undocked safety checks.
/// </summary>
public sealed class FlightChecklistService : ICommanderScopedService, IDisposable
{
    private sealed class PersistedChecklistState
    {
        public string ActiveProfileId { get; set; } = "standard";
        public List<string> CustomItems { get; set; } = new();
        public List<string> ManualCheckedIds { get; set; } = new();
    }

    private sealed record ChecklistDefinition(
        string Id,
        string Label,
        string Keywords,
        bool IsAutoEvaluated);

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly JsonSerializerOptions StorageJsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly IReadOnlyDictionary<string, (string Name, ChecklistDefinition[] Items)> ProfileCatalog =
        new Dictionary<string, (string, ChecklistDefinition[])>(StringComparer.OrdinalIgnoreCase)
        {
            ["standard"] = ("Standard Departure", [
                new("fuel_full", "Fuel Tank >= 95%", "fuel,combustible,carburant,treibstoff", true),
                new("hull_ok", "Hull Integrity >= 95%", "hull,casco,coque,hulle", true),
                new("limpets_ok", "Limpets Loaded (Controller)", "limpet,limpets,dron,drones,дроны", true),
                new("rebuy_ok", "Rebuy Safety Margin (>= 2x)", "rebuy,seguro,insurance", true),
                new("route_set", "Nav Route / Target Checked", "route,ruta,destino,target", false)
            ]),
            ["mining"] = ("Mining Sortie", [
                new("fuel_full", "Fuel Tank >= 95%", "fuel,combustible,carburant", true),
                new("limpets_ok", "Limpets Loaded in Cargo", "limpet,limpets,dron,drones", true),
                new("mining_gear", "Refinery, Prospector & DSS Fitted", "refinery,refineria,prospector,dss,mining", true),
                new("mining_filter", "Prospector Filter / Ring Set", "filter,filtro,ring,anillo,hotspot", false)
            ]),
            ["exploration"] = ("Deep Space / Exobiology", [
                new("fuel_full", "Fuel Tank >= 95%", "fuel,combustible", true),
                new("fuel_scoop", "Fuel Scoop Fitted", "scoop,fuel scoop,colector", true),
                new("afmu_srv", "AFMU & SRV Hangar Fitted", "afmu,srv,hangar,repairer", true),
                new("artemis_suit", "Artemis Suit Equipped", "artemis,exobio,suit,traje", true),
                new("kgbfoam_filter", "KGBFOAM Star Filter Set", "kgbfoam,filter,filtro,route,ruta", false)
            ]),
            ["combat"] = ("Combat / Bounty Sortie", [
                new("hull_ok", "Hull Integrity >= 95%", "hull,casco", true),
                new("shields_ok", "Shield Generator Online", "shield,shields,escudo,escudos", true),
                new("weapons_ok", "Weapons / Hardpoints Fitted", "weapons,weapon,armas,hardpoint,anclajes", true),
                new("rebuy_ok", "Rebuy Safety Margin (>= 2x)", "rebuy,seguro,insurance", true),
                new("pips_ready", "Fire Groups & PIPs Ready", "pips,fire,armas,grupos", false)
            ])
        };

    private const long MaxFileBytes = 2L * 1024 * 1024;

    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Func<string>? _getLanguage;
    private string _filePath;
    private readonly Lock _sync = new();
    private readonly Lock _ioSync = new();

    private sealed record CachedChecklist(ChecklistFingerprint Fingerprint, FlightChecklistSnapshot Snapshot);

    private PersistedChecklistState _persisted;
    private long _persistedVersion;
    private long _saveVersion;
    private ChecklistFingerprint? _lastFingerprint;
    private CachedChecklist? _cachedChecklist;
    private FlightChecklistSnapshot _current = FlightChecklistSnapshot.Empty;
    private int _disposed;

    private readonly record struct ChecklistFingerprint(
        long PersistedVersion,
        string Language,
        double FuelMain,
        double FuelMax,
        double HullHealth,
        bool HasHullTelemetry,
        long Credits,
        long ShipRebuyCost,
        string ActiveSuit,
        bool HasShieldGenerator,
        bool ShieldsUp,
        bool HasShieldTelemetry,
        IReadOnlyList<ShipModuleItem> ModulesRef,
        int ModulesCount,
        IReadOnlyList<CargoItem> CargoRef,
        int CargoCount);

    public FlightChecklistSnapshot Current => Volatile.Read(ref _current);

    public event Action<FlightChecklistSnapshot>? SnapshotUpdated;
    public event Action<string>? UndockWarningRaised;

    public FlightChecklistService(
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents,
        string? storageDirectoryOverride = null,
        Func<string>? getLanguage = null)
    {
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _getLanguage = getLanguage;

        string storageDir = string.IsNullOrWhiteSpace(storageDirectoryOverride)
            ? HttpClientHeaderDefaults.GetLocalDataPath("Checklists")
            : storageDirectoryOverride.Trim();
        _filePath = Path.Combine(storageDir, "flight-checklist.json");
        _persisted = LoadFromDisk(_filePath);

        _fileWatcher.StateUpdated += OnShipStateUpdated;
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
        Reevaluate(_fileWatcher.State);
    }

    /// <summary>
    /// Isolates persisted checklists and custom items to a specific commander directory.
    /// </summary>
    public void SwitchCommanderDirectory(string? commanderDirectory, bool isInitialAdoption = false)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(commanderDirectory))
            return;

        string targetDir = Path.GetFullPath(commanderDirectory.Trim());
        string targetPath = Path.Combine(targetDir, "flight-checklist.json");

        lock (_sync)
        {
            if (string.Equals(_filePath, targetPath, PathComparison))
                return;
        }

        lock (_ioSync)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            bool exists = File.Exists(targetPath);
            PersistedChecklistState? loaded = exists ? LoadFromDisk(targetPath) : null;
            string? jsonToSave = null;

            lock (_sync)
            {
                if (string.Equals(_filePath, targetPath, PathComparison))
                    return;

                _filePath = targetPath;
                Interlocked.Increment(ref _persistedVersion);
                _saveVersion++;

                if (loaded is not null)
                {
                    _persisted = loaded;
                }
                else if (isInitialAdoption && !exists)
                {
                    jsonToSave = SerializeStateLocked();
                }
                else if (!isInitialAdoption)
                {
                    _persisted = new PersistedChecklistState();
                }
            }

            if (jsonToSave is not null)
            {
                try { JournalEventHelpers.AtomicWriteUtf8File(targetPath, jsonToSave); }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("FlightChecklist", $"Failed to save flight-checklist.json: {ex.Message}"); }
            }
        }

        Reevaluate(_fileWatcher.State);
    }

    public static string NormalizeProfileId(string? profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId))
            return "standard";
        string trimmed = profileId.Trim().ToLowerInvariant();
        return ProfileCatalog.ContainsKey(trimmed) ? trimmed : "standard";
    }

    public void SelectProfile(string? profileId)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        string norm = NormalizeProfileId(profileId);
        string path;
        string json;
        long version;
        lock (_sync)
        {
            _persisted.ActiveProfileId = norm;
            _persisted.ManualCheckedIds.Clear();
            Interlocked.Increment(ref _persistedVersion);
            version = ++_saveVersion;
            path = _filePath;
            json = SerializeStateLocked();
        }
        PersistJson(path, version, json);
        Reevaluate(_fileWatcher.State);
    }

    public void ToggleItem(string? itemId)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(itemId))
            return;

        string id = itemId.Trim();
        string path;
        string json;
        long version;
        lock (_sync)
        {
            int idx = _persisted.ManualCheckedIds.FindIndex(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
                _persisted.ManualCheckedIds.RemoveAt(idx);
            else
                _persisted.ManualCheckedIds.Add(id);
            Interlocked.Increment(ref _persistedVersion);
            version = ++_saveVersion;
            path = _filePath;
            json = SerializeStateLocked();
        }
        PersistJson(path, version, json);
        Reevaluate(_fileWatcher.State);
    }

    public void ResetChecks()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        string path;
        string json;
        long version;
        lock (_sync)
        {
            _persisted.ManualCheckedIds.Clear();
            Interlocked.Increment(ref _persistedVersion);
            version = ++_saveVersion;
            path = _filePath;
            json = SerializeStateLocked();
        }
        PersistJson(path, version, json);
        Reevaluate(_fileWatcher.State);
    }

    public bool AddCustomItem(string? label)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(label))
            return false;

        string clean = JournalEventHelpers.TruncateSafe(label, 80);

        string path;
        string json;
        long version;
        lock (_sync)
        {
            if (_persisted.CustomItems.Count >= 12 ||
                _persisted.CustomItems.Any(c => string.Equals(c, clean, StringComparison.OrdinalIgnoreCase)))
                return false;

            _persisted.CustomItems.Add(clean);
            Interlocked.Increment(ref _persistedVersion);
            version = ++_saveVersion;
            path = _filePath;
            json = SerializeStateLocked();
        }
        PersistJson(path, version, json);
        Reevaluate(_fileWatcher.State);
        return true;
    }

    public void ClearCustomItems()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        string path;
        string json;
        long version;
        lock (_sync)
        {
            _persisted.CustomItems.Clear();
            _persisted.ManualCheckedIds.RemoveAll(static id => id.StartsWith("custom_", StringComparison.OrdinalIgnoreCase));
            Interlocked.Increment(ref _persistedVersion);
            version = ++_saveVersion;
            path = _filePath;
            json = SerializeStateLocked();
        }
        PersistJson(path, version, json);
        Reevaluate(_fileWatcher.State);
    }

    public (string CheckedLabel, string NextPendingLabel, bool AllComplete) CheckNextPending()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return ("", "", false);

        FlightChecklistItemSnapshot? pending;
        string? path = null;
        string? json = null;
        long version = 0;
        lock (_sync)
        {
            pending = BuildSnapshotLocked(_fileWatcher.State).Items.FirstOrDefault(static i => !i.IsComplete);
            if (pending is null)
                return ("", "", true);

            if (!_persisted.ManualCheckedIds.Contains(pending.Id, StringComparer.OrdinalIgnoreCase))
            {
                _persisted.ManualCheckedIds.Add(pending.Id);
                Interlocked.Increment(ref _persistedVersion);
                version = ++_saveVersion;
                path = _filePath;
                json = SerializeStateLocked();
            }
        }

        if (json is not null && path is not null)
            PersistJson(path, version, json);

        var nextSnap = Reevaluate(_fileWatcher.State);
        return (pending.Label, nextSnap.NextPendingLabel, nextSnap.CompletedCount == nextSnap.TotalCount);
    }

    private string CurrentLanguage() => _getLanguage?.Invoke() ?? "en-GB";

    private IReadOnlyDictionary<string, string> Fl(string? lang = null) =>
        FlightTranslations.ForLanguage(string.IsNullOrWhiteSpace(lang) ? CurrentLanguage() : lang);

    /// <summary>Reevaluates the active checklist using the updated UI language.</summary>
    public void RefreshForLanguage()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        Reevaluate(_fileWatcher.State);
    }

    private static string LocalizeItemLabel(string profileId, string id, string fallback, IReadOnlyDictionary<string, string> fl) => (profileId, id) switch
    {
        (_, "fuel_full") => fl["chkLabelFuelFull"],
        (_, "hull_ok") => fl["chkLabelHullOk"],
        ("mining", "limpets_ok") => fl["chkLabelLimpetsCargo"],
        (_, "limpets_ok") => fl["chkLabelLimpetsCtrl"],
        (_, "rebuy_ok") => fl["chkLabelRebuyOk"],
        (_, "route_set") => fl["chkLabelRouteSet"],
        (_, "mining_gear") => fl["chkLabelMiningGear"],
        (_, "mining_filter") => fl["chkLabelMiningFilter"],
        (_, "fuel_scoop") => fl["chkLabelFuelScoop"],
        (_, "afmu_srv") => fl["chkLabelAfmuSrv"],
        (_, "artemis_suit") => fl["chkLabelArtemisSuit"],
        (_, "kgbfoam_filter") => fl["chkLabelKgbfoamFilter"],
        (_, "shields_ok") => fl["chkLabelShieldsOk"],
        (_, "weapons_ok") => fl["chkLabelWeaponsOk"],
        (_, "pips_ready") => fl["chkLabelPipsReady"],
        _ => fallback
    };

    private static string LocalizeProfileName(string profileId, string fallback, IReadOnlyDictionary<string, string> fl) => profileId switch
    {
        "standard" => fl["checklistProfileStandard"],
        "mining" => fl["checklistProfileMining"],
        "exploration" => fl["checklistProfileExploration"],
        "combat" => fl["checklistProfileCombat"],
        _ => fallback
    };

    public (bool Matched, string CheckedLabel, string NextPendingLabel, bool AllComplete) CheckByKeyword(string? spokenText)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(spokenText))
            return (false, "", "", false);

        string clean = spokenText.Trim().ToLowerInvariant();
        string profileId;
        List<string> customItems;
        lock (_sync)
        {
            profileId = _persisted.ActiveProfileId;
            customItems = _persisted.CustomItems.ToList();
        }

        var fl = Fl();
        var defs = GetActiveDefinitions(profileId, out _);
        string? matchedId = null;
        string? matchedLabel = null;
        foreach (var def in defs)
        {
            string localizedLabel = LocalizeItemLabel(profileId, def.Id, def.Label, fl);
            string[] kws = def.Keywords.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (kws.Any(k => clean.Contains(k, StringComparison.OrdinalIgnoreCase)) ||
                clean.Contains(def.Label, StringComparison.OrdinalIgnoreCase) ||
                clean.Contains(localizedLabel, StringComparison.OrdinalIgnoreCase))
            {
                matchedId = def.Id;
                matchedLabel = localizedLabel;
                break;
            }
        }

        if (matchedId is null)
        {
            for (int i = 0; i < customItems.Count; i++)
            {
                string customLabel = customItems[i];
                if (!string.IsNullOrWhiteSpace(customLabel) &&
                    (clean.Contains(customLabel, StringComparison.OrdinalIgnoreCase) ||
                     customLabel.Contains(clean, StringComparison.OrdinalIgnoreCase)))
                {
                    matchedId = $"custom_{i}_{ComputeDeterministicHash32(customLabel):X8}";
                    matchedLabel = customLabel;
                    break;
                }
            }
        }

        if (matchedId is null || matchedLabel is null)
        {
            var cur = Current;
            return (false, "", cur.NextPendingLabel, cur.CompletedCount == cur.TotalCount);
        }

        string? path = null;
        string? json = null;
        long version = 0;
        lock (_sync)
        {
            if (!_persisted.ManualCheckedIds.Contains(matchedId, StringComparer.OrdinalIgnoreCase))
            {
                _persisted.ManualCheckedIds.Add(matchedId);
                Interlocked.Increment(ref _persistedVersion);
                version = ++_saveVersion;
                path = _filePath;
                json = SerializeStateLocked();
            }
        }

        if (json is not null && path is not null)
            PersistJson(path, version, json);

        var nextSnap = Reevaluate(_fileWatcher.State);
        return (true, matchedLabel, nextSnap.NextPendingLabel, nextSnap.CompletedCount == nextSnap.TotalCount);
    }

    private void OnShipStateUpdated(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0 || state is null || _fileWatcher.IsReplayMode)
            return;
        Reevaluate(state);
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            ev.IsHistorical ||
            ev.IsReplay ||
            _fileWatcher.IsReplayMode)
        {
            return;
        }

        if (string.Equals(ev.EventType, "Undocked", StringComparison.OrdinalIgnoreCase))
        {
            var snap = Reevaluate(_fileWatcher.State);
            var failedAuto = snap.Items.Where(static i => i.IsAutoEvaluated && !i.AutoPassed && !i.ManualChecked).ToList();
            if (failedAuto.Count > 0)
            {
                var fl = Fl();
                string warning = string.Format(
                    CultureInfo.InvariantCulture,
                    fl["chkUndockWarningFmt"],
                    failedAuto.Count,
                    string.Join(", ", failedAuto.Select(static f => f.Label)));
                PublishUndockWarning(warning);
            }
        }
    }

    private FlightChecklistSnapshot Reevaluate(ShipState state)
    {
        string lang = CurrentLanguage();
        var fastFp = new ChecklistFingerprint(
            Interlocked.Read(ref _persistedVersion),
            lang,
            state.FuelMain,
            state.FuelMax,
            state.HullHealth,
            state.HasHullTelemetry,
            state.Credits,
            state.ShipRebuyCost,
            state.ActiveSuit ?? "",
            state.HasShieldGenerator,
            state.ShieldsUp,
            state.HasShieldTelemetry,
            state.ShipModules,
            state.ShipModules.Count,
            state.CargoInventory,
            state.CargoInventory.Count);
        var cached = Volatile.Read(ref _cachedChecklist);
        if (cached is not null && cached.Fingerprint == fastFp)
            return cached.Snapshot;

        FlightChecklistSnapshot next;
        bool changed;
        lock (_sync)
        {
            long currentVer = Interlocked.Read(ref _persistedVersion);
            var fp = currentVer == fastFp.PersistedVersion
                ? fastFp
                : fastFp with { PersistedVersion = currentVer };
            if (_lastFingerprint.HasValue && _lastFingerprint.Value == fp)
            {
                Volatile.Write(ref _cachedChecklist, new CachedChecklist(fp, _current));
                return _current;
            }

            _lastFingerprint = fp;
            next = BuildSnapshotLocked(state);
            changed = !SnapshotsEqual(_current, next);
            if (changed)
                Volatile.Write(ref _current, next);
            Volatile.Write(ref _cachedChecklist, new CachedChecklist(fp, _current));
        }

        if (changed)
            PublishSnapshot(next);
        return next;
    }

    private FlightChecklistSnapshot BuildSnapshotLocked(ShipState state)
    {
        string lang = CurrentLanguage();
        var fl = Fl(lang);
        string profileId = NormalizeProfileId(_persisted.ActiveProfileId);
        var defs = GetActiveDefinitions(profileId, out string fallbackProfileName);
        string profileName = LocalizeProfileName(profileId, fallbackProfileName, fl);
        HashSet<string>? manualSet = _persisted.ManualCheckedIds.Count > 0
            ? new HashSet<string>(_persisted.ManualCheckedIds, StringComparer.OrdinalIgnoreCase)
            : null;

        var items = new List<FlightChecklistItemSnapshot>(defs.Count + _persisted.CustomItems.Count);
        foreach (var def in defs)
        {
            string label = LocalizeItemLabel(profileId, def.Id, def.Label, fl);
            var (autoOk, detail) = def.IsAutoEvaluated
                ? EvaluateAutoCheck(def.Id, state, fl)
                : (false, fl["chkDetailManualVoice"]);
            bool manual = manualSet is not null && manualSet.Contains(def.Id);
            bool complete = def.IsAutoEvaluated ? (autoOk || manual) : manual;
            if (manual && !autoOk && def.IsAutoEvaluated)
                detail = $"{detail}{fl["chkDetailManualOverrideSuffix"]}";

            items.Add(new FlightChecklistItemSnapshot(
                def.Id,
                label,
                def.IsAutoEvaluated,
                autoOk,
                manual,
                complete,
                detail));
        }

        for (int i = 0; i < _persisted.CustomItems.Count; i++)
        {
            string customLabel = _persisted.CustomItems[i];
            string id = $"custom_{i}_{ComputeDeterministicHash32(customLabel):X8}";
            bool manual = manualSet is not null && manualSet.Contains(id);
            items.Add(new FlightChecklistItemSnapshot(
                id,
                customLabel,
                IsAutoEvaluated: false,
                AutoPassed: false,
                ManualChecked: manual,
                IsComplete: manual,
                StatusDetail: fl["chkDetailCustom"]));
        }

        int completed = items.Count(static x => x.IsComplete);
        int warnings = items.Count(static x => x.IsAutoEvaluated && !x.IsComplete);
        string nextPending = items.FirstOrDefault(static x => !x.IsComplete)?.Label ?? "";
        string summary = completed == items.Count
            ? string.Format(CultureInfo.InvariantCulture, fl["chkSummaryReadyFmt"], profileName, completed, items.Count)
            : string.Format(CultureInfo.InvariantCulture, fl["chkSummaryNextFmt"], profileName, completed, items.Count, nextPending);

        return new FlightChecklistSnapshot(
            profileId,
            profileName,
            completed,
            items.Count,
            warnings,
            nextPending,
            items,
            summary);
    }

    private static bool SnapshotsEqual(FlightChecklistSnapshot a, FlightChecklistSnapshot b)
    {
        if (!string.Equals(a.ProfileId, b.ProfileId, StringComparison.Ordinal) ||
            a.CompletedCount != b.CompletedCount ||
            a.TotalCount != b.TotalCount ||
            a.AutoWarningCount != b.AutoWarningCount ||
            !string.Equals(a.StatusSummary, b.StatusSummary, StringComparison.Ordinal) ||
            a.Items.Count != b.Items.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Items.Count; i++)
        {
            if (a.Items[i] != b.Items[i])
                return false;
        }

        return true;
    }

    private static uint ComputeDeterministicHash32(string value)
    {
        uint hash = 2166136261u;
        foreach (char ch in value)
        {
            char upper = char.ToUpperInvariant(ch);
            hash ^= (byte)(upper & 0xFF);
            hash *= 16777619u;
            hash ^= (byte)(upper >> 8);
            hash *= 16777619u;
        }
        return hash;
    }

    private static IReadOnlyList<ChecklistDefinition> GetActiveDefinitions(string profileId, out string profileName)
    {
        if (ProfileCatalog.TryGetValue(profileId, out var entry))
        {
            profileName = entry.Name;
            return entry.Items;
        }
        var def = ProfileCatalog["standard"];
        profileName = def.Name;
        return def.Items;
    }

    private static (bool Passed, string Detail) EvaluateAutoCheck(string id, ShipState s, IReadOnlyDictionary<string, string> fl)
    {
        switch (id)
        {
            case "fuel_full":
                if (s.FuelMax <= 0 || !double.IsFinite(s.FuelMax) || !double.IsFinite(s.FuelMain))
                    return (true, fl["chkDetailNoFuelTel"]);
                double fuelPct = Math.Clamp(s.FuelMain / s.FuelMax * 100.0, 0, 100);
                return (fuelPct >= 95.0, $"{fuelPct.ToString("0.#", CultureInfo.InvariantCulture)}% ({s.FuelMain.ToString("0.0", CultureInfo.InvariantCulture)}/{s.FuelMax.ToString("0.0", CultureInfo.InvariantCulture)}t)");

            case "hull_ok":
                if (!s.HasHullTelemetry || !double.IsFinite(s.HullHealth))
                    return (true, fl["chkDetailNoHullTel"]);
                return (s.HullHealth >= 95.0, $"{s.HullHealth.ToString("0.#", CultureInfo.InvariantCulture)}%");

            case "limpets_ok":
                {
                    if (s.ShipModules.Count == 0)
                        return (true, fl["chkDetailPendingLoadout"]);
                    bool hasController = s.ShipModules.Any(static m =>
                        m is not null && m.Item is not null &&
                        (m.Item.Contains("limpet", StringComparison.OrdinalIgnoreCase) ||
                         m.Item.Contains("dronecontrol", StringComparison.OrdinalIgnoreCase) ||
                         m.Item.Contains("drone", StringComparison.OrdinalIgnoreCase)));
                    long limpets = 0;
                    foreach (var c in s.CargoInventory)
                    {
                        if (c is not null &&
                            ((c.Name ?? "").Equals("drones", StringComparison.OrdinalIgnoreCase) ||
                             (c.DisplayName ?? "").Contains("limpet", StringComparison.OrdinalIgnoreCase)))
                        {
                            limpets += Math.Max(0, c.Count);
                        }
                    }
                    if (!hasController)
                        return (true, fl["chkDetailNoController"]);
                    return (limpets > 0, limpets > 0 ? string.Format(CultureInfo.InvariantCulture, fl["chkDetailLimpetsLoadedFmt"], limpets) : fl["chkDetailZeroLimpets"]);
                }

            case "rebuy_ok":
                if (s.ShipRebuyCost <= 0)
                    return (true, fl["chkDetailRebuyPending"]);
                bool ok = s.Credits >= 0 && (s.Credits / 2) >= s.ShipRebuyCost;
                double ratio = (double)s.Credits / s.ShipRebuyCost;
                return (ok, string.Format(CultureInfo.InvariantCulture, fl["chkDetailRebuyCoverageFmt"], ratio.ToString("0.0", CultureInfo.InvariantCulture)));

            case "mining_gear":
                {
                    if (s.ShipModules.Count == 0)
                        return (true, fl["chkDetailPendingLoadout"]);
                    bool hasRef = s.ShipModules.Any(static m => m is not null && (m.Item ?? "").Contains("refinery", StringComparison.OrdinalIgnoreCase));
                    bool hasPros = s.ShipModules.Any(static m =>
                        m is not null && m.Item is not null &&
                        (m.Item.Contains("prospector", StringComparison.OrdinalIgnoreCase) ||
                         m.Item.Contains("multidronecontrol_mining", StringComparison.OrdinalIgnoreCase) ||
                         m.Item.Contains("multidronecontrol_operations", StringComparison.OrdinalIgnoreCase) ||
                         m.Item.Contains("multidronecontrol_universal", StringComparison.OrdinalIgnoreCase)));
                    bool hasDss = s.ShipModules.Any(static m => m is not null && (m.Item ?? "").Contains("surfacescanner", StringComparison.OrdinalIgnoreCase));
                    var missing = new List<string>(3);
                    if (!hasRef) missing.Add("Refinery");
                    if (!hasPros) missing.Add("Prospector");
                    if (!hasDss) missing.Add("DSS");
                    return (missing.Count == 0, missing.Count == 0 ? fl["chkDetailAllFitted"] : string.Format(CultureInfo.InvariantCulture, fl["chkDetailMissingFmt"], string.Join(", ", missing)));
                }

            case "fuel_scoop":
                if (s.ShipModules.Count == 0)
                    return (true, fl["chkDetailPendingLoadout"]);
                bool scoop = s.ShipModules.Any(static m => m is not null && (m.Item ?? "").Contains("fuelscoop", StringComparison.OrdinalIgnoreCase));
                return (scoop, scoop ? fl["chkDetailFitted"] : fl["chkDetailNoFuelScoop"]);

            case "afmu_srv":
                if (s.ShipModules.Count == 0)
                    return (true, fl["chkDetailPendingLoadout"]);
                bool afmu = s.ShipModules.Any(static m => m is not null && (m.Item ?? "").Contains("repairer", StringComparison.OrdinalIgnoreCase));
                bool srv = s.ShipModules.Any(static m => m is not null && (m.Item ?? "").Contains("buggybay", StringComparison.OrdinalIgnoreCase));
                if (afmu && srv) return (true, fl["chkDetailAfmuSrvReady"]);
                if (!afmu && !srv) return (false, fl["chkDetailMissingAfmuSrv"]);
                return (false, !afmu ? fl["chkDetailMissingAfmu"] : fl["chkDetailMissingSrv"]);

            case "artemis_suit":
                if (string.IsNullOrWhiteSpace(s.ActiveSuit))
                    return (true, fl["chkDetailCheckArtemis"]);
                bool artemis = s.ActiveSuit.Contains("Artemis", StringComparison.OrdinalIgnoreCase) ||
                               s.ActiveSuit.Contains("Exploration", StringComparison.OrdinalIgnoreCase);
                return (artemis, artemis ? s.ActiveSuit : string.Format(CultureInfo.InvariantCulture, fl["chkDetailEquippedFmt"], s.ActiveSuit));

            case "shields_ok":
                if (s.ShipModules.Count == 0 && !s.HasShieldTelemetry)
                    return (true, fl["chkDetailPendingLoadout"]);
                bool shd = s.HasShieldGenerator || s.ShieldsUp;
                return (shd, shd ? fl["chkDetailShieldsReady"] : fl["chkDetailNoShield"]);

            case "weapons_ok":
                if (s.ShipModules.Count == 0)
                    return (true, fl["chkDetailPendingLoadout"]);
                bool wep = s.ShipModules.Any(static m =>
                    m is not null && m.Slot is not null &&
                    m.Slot.Contains("Hardpoint", StringComparison.OrdinalIgnoreCase) &&
                    !m.Slot.StartsWith("TinyHardpoint", StringComparison.OrdinalIgnoreCase));
                return (wep, wep ? fl["chkDetailHardpointsArmed"] : fl["chkDetailNoHardpoints"]);

            default:
                return (false, fl["chkDetailManualCheck"]);
        }
    }

    private PersistedChecklistState LoadFromDisk(string path)
    {
        try
        {
            if (File.Exists(path) && !JournalEventHelpers.HasReparsePointInPath(path))
            {
                var info = new FileInfo(path);
                if (info.Length > 0 && info.Length <= MaxFileBytes)
                {
                    string json = File.ReadAllText(path, Encoding.UTF8);
                    var parsed = JsonSerializer.Deserialize<PersistedChecklistState>(json, HttpClientHeaderDefaults.CaseInsensitiveJsonOptions);
                    if (parsed is not null)
                    {
                        parsed.ActiveProfileId = NormalizeProfileId(parsed.ActiveProfileId);
                        parsed.CustomItems = parsed.CustomItems is null
                            ? new List<string>()
                            : parsed.CustomItems
                                .Where(static s => !string.IsNullOrWhiteSpace(s))
                                .Select(static s => JournalEventHelpers.TruncateSafe(s, 80))
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .Take(12)
                                .ToList();
                        parsed.ManualCheckedIds = parsed.ManualCheckedIds is null
                            ? new List<string>()
                            : parsed.ManualCheckedIds
                                .Where(static s => !string.IsNullOrWhiteSpace(s))
                                .Select(static s => s.Trim())
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToList();
                        return parsed;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("FlightChecklist", $"Failed to load flight-checklist.json: {ex.Message}");
        }
        return new PersistedChecklistState();
    }

    private string SerializeStateLocked() =>
        JsonSerializer.Serialize(_persisted, StorageJsonOptions);

    private void PersistJson(string path, long version, string json)
    {
        try
        {
            lock (_ioSync)
            {
                lock (_sync)
                {
                    if (!string.Equals(_filePath, path, PathComparison) || version != _saveVersion)
                        return;
                }
                JournalEventHelpers.AtomicWriteUtf8File(path, json);
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("FlightChecklist", $"Failed to save flight-checklist.json: {ex.Message}");
        }
    }

    private void PublishSnapshot(FlightChecklistSnapshot snapshot)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(SnapshotUpdated))
        {
            try { handler(snapshot); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("FlightChecklist", $"Snapshot subscriber failed: {ex.Message}"); }
        }
    }

    private void PublishUndockWarning(string warning)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(UndockWarningRaised))
        {
            try { handler(warning); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("FlightChecklist", $"UndockWarning subscriber failed: {ex.Message}"); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
    }
}
