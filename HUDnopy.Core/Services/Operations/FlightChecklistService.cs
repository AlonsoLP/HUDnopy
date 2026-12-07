// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/FlightChecklistService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Interactive aviation-style Pre-Flight / Pre-Expedition checklists
//              with live telemetry auto-checks, custom persisted items, voice
//              progression, and Undocked safety warnings.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Evaluates interactive pre-flight checklists against live Cargo, Modules, Fuel, Hull,
/// and On-Foot telemetry with zero-LLM voice progression and Undocked safety checks.
/// </summary>
public sealed class FlightChecklistService : IDisposable
{
    public static readonly string[] ValidProfiles = ["standard", "mining", "exploration", "combat"];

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

    private static readonly JsonSerializerOptions StorageJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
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

    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private string _storageDir;
    private string _filePath;
    private readonly Lock _sync = new();

    private PersistedChecklistState _persisted;
    private FlightChecklistSnapshot _current = FlightChecklistSnapshot.Empty;
    private int _disposed;

    public FlightChecklistSnapshot Current => Volatile.Read(ref _current);

    public event Action<FlightChecklistSnapshot>? SnapshotUpdated;
    public event Action<string>? UndockWarningRaised;

    public FlightChecklistService(
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents,
        string? storageDirectoryOverride = null)
    {
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));

        _storageDir = string.IsNullOrWhiteSpace(storageDirectoryOverride)
            ? HttpClientHeaderDefaults.GetLocalDataPath("Checklists")
            : storageDirectoryOverride.Trim();
        _filePath = Path.Combine(_storageDir, "flight-checklist.json");
        _persisted = LoadFromDisk();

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

        string targetDir = commanderDirectory.Trim();
        string targetPath = Path.Combine(targetDir, "flight-checklist.json");

        lock (_sync)
        {
            if (string.Equals(_filePath, targetPath, StringComparison.OrdinalIgnoreCase))
                return;

            _storageDir = targetDir;
            _filePath = targetPath;

            if (File.Exists(targetPath))
            {
                _persisted = LoadFromDisk();
            }
            else if (isInitialAdoption)
            {
                PersistLocked();
            }
            else
            {
                _persisted = new PersistedChecklistState();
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
        lock (_sync)
        {
            _persisted.ActiveProfileId = norm;
            _persisted.ManualCheckedIds.Clear();
            PersistLocked();
        }
        Reevaluate(_fileWatcher.State);
    }

    public void ToggleItem(string? itemId)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(itemId))
            return;

        string id = itemId.Trim();
        lock (_sync)
        {
            int idx = _persisted.ManualCheckedIds.FindIndex(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
                _persisted.ManualCheckedIds.RemoveAt(idx);
            else
                _persisted.ManualCheckedIds.Add(id);
            PersistLocked();
        }
        Reevaluate(_fileWatcher.State);
    }

    public void ResetChecks()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_sync)
        {
            _persisted.ManualCheckedIds.Clear();
            PersistLocked();
        }
        Reevaluate(_fileWatcher.State);
    }

    public bool AddCustomItem(string? label)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(label))
            return false;

        string clean = label.Trim();
        if (clean.Length > 80) clean = clean[..80];

        lock (_sync)
        {
            if (_persisted.CustomItems.Count >= 12 ||
                _persisted.CustomItems.Any(c => string.Equals(c, clean, StringComparison.OrdinalIgnoreCase)))
                return false;

            _persisted.CustomItems.Add(clean);
            PersistLocked();
        }
        Reevaluate(_fileWatcher.State);
        return true;
    }

    public void ClearCustomItems()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_sync)
        {
            _persisted.CustomItems.Clear();
            _persisted.ManualCheckedIds.RemoveAll(static id => id.StartsWith("custom_", StringComparison.OrdinalIgnoreCase));
            PersistLocked();
        }
        Reevaluate(_fileWatcher.State);
    }

    public (string CheckedLabel, string NextPendingLabel, bool AllComplete) CheckNextPending()
    {
        var cur = Current;
        var pending = cur.Items.FirstOrDefault(static i => !i.IsComplete);
        if (pending is null)
            return ("", "", true);

        lock (_sync)
        {
            if (!_persisted.ManualCheckedIds.Contains(pending.Id, StringComparer.OrdinalIgnoreCase))
            {
                _persisted.ManualCheckedIds.Add(pending.Id);
                PersistLocked();
            }
        }

        var nextSnap = Reevaluate(_fileWatcher.State);
        return (pending.Label, nextSnap.NextPendingLabel, nextSnap.CompletedCount == nextSnap.TotalCount);
    }

    public (bool Matched, string CheckedLabel, string NextPendingLabel, bool AllComplete) CheckByKeyword(string? spokenText)
    {
        if (string.IsNullOrWhiteSpace(spokenText))
            return (false, "", "", false);

        string clean = spokenText.Trim().ToLowerInvariant();
        string profileId;
        lock (_sync)
            profileId = _persisted.ActiveProfileId;

        var defs = GetActiveDefinitions(profileId, out _);
        ChecklistDefinition? matched = null;
        foreach (var def in defs)
        {
            string[] kws = def.Keywords.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (kws.Any(k => clean.Contains(k, StringComparison.OrdinalIgnoreCase)) ||
                clean.Contains(def.Label, StringComparison.OrdinalIgnoreCase))
            {
                matched = def;
                break;
            }
        }

        if (matched is null)
            return (false, "", Current.NextPendingLabel, Current.CompletedCount == Current.TotalCount);

        lock (_sync)
        {
            if (!_persisted.ManualCheckedIds.Contains(matched.Id, StringComparer.OrdinalIgnoreCase))
            {
                _persisted.ManualCheckedIds.Add(matched.Id);
                PersistLocked();
            }
        }

        var nextSnap = Reevaluate(_fileWatcher.State);
        return (true, matched.Label, nextSnap.NextPendingLabel, nextSnap.CompletedCount == nextSnap.TotalCount);
    }

    private void OnShipStateUpdated(ShipState state)
    {
        if (Volatile.Read(ref _disposed) == 0)
            Reevaluate(state);
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (Volatile.Read(ref _disposed) != 0 || ev.IsHistorical)
            return;

        if (string.Equals(ev.EventType, "Undocked", StringComparison.OrdinalIgnoreCase))
        {
            var snap = Reevaluate(_fileWatcher.State);
            var failedAuto = snap.Items.Where(static i => i.IsAutoEvaluated && !i.AutoPassed && !i.ManualChecked).ToList();
            if (failedAuto.Count > 0)
            {
                string warning = $"Undocked with {failedAuto.Count} pre-flight warning(s): {string.Join(", ", failedAuto.Select(static f => f.Label))}.";
                UndockWarningRaised?.Invoke(warning);
            }
        }
    }

    private FlightChecklistSnapshot Reevaluate(ShipState state)
    {
        FlightChecklistSnapshot next;
        lock (_sync)
        {
            string profileId = NormalizeProfileId(_persisted.ActiveProfileId);
            var defs = GetActiveDefinitions(profileId, out string profileName);
            var manualSet = new HashSet<string>(_persisted.ManualCheckedIds, StringComparer.OrdinalIgnoreCase);

            var items = new List<FlightChecklistItemSnapshot>(defs.Count + _persisted.CustomItems.Count);
            foreach (var def in defs)
            {
                var (autoOk, detail) = def.IsAutoEvaluated
                    ? EvaluateAutoCheck(def.Id, state)
                    : (false, "Manual / Voice Check");
                bool manual = manualSet.Contains(def.Id);
                bool complete = def.IsAutoEvaluated ? (autoOk || manual) : manual;
                if (manual && !autoOk && def.IsAutoEvaluated)
                    detail = $"{detail} (Manual Override)";

                items.Add(new FlightChecklistItemSnapshot(
                    def.Id,
                    def.Label,
                    def.IsAutoEvaluated,
                    autoOk,
                    manual,
                    complete,
                    detail));
            }

            for (int i = 0; i < _persisted.CustomItems.Count; i++)
            {
                string customLabel = _persisted.CustomItems[i];
                string id = $"custom_{i}_{customLabel.GetHashCode(StringComparison.OrdinalIgnoreCase):X}";
                bool manual = manualSet.Contains(id);
                items.Add(new FlightChecklistItemSnapshot(
                    id,
                    customLabel,
                    IsAutoEvaluated: false,
                    AutoPassed: false,
                    ManualChecked: manual,
                    IsComplete: manual,
                    StatusDetail: "Custom Check"));
            }

            int completed = items.Count(static x => x.IsComplete);
            int warnings = items.Count(static x => x.IsAutoEvaluated && !x.IsComplete);
            string nextPending = items.FirstOrDefault(static x => !x.IsComplete)?.Label ?? "";
            string summary = completed == items.Count
                ? $"{profileName}: {completed}/{items.Count} Ready for launch"
                : $"{profileName}: {completed}/{items.Count} · Next: {nextPending}";

            next = new FlightChecklistSnapshot(
                profileId,
                profileName,
                completed,
                items.Count,
                warnings,
                nextPending,
                items,
                summary);

            Volatile.Write(ref _current, next);
        }

        SnapshotUpdated?.Invoke(next);
        return next;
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

    private static (bool Passed, string Detail) EvaluateAutoCheck(string id, ShipState s)
    {
        switch (id)
        {
            case "fuel_full":
                if (s.FuelMax <= 0)
                    return (true, "No fuel telemetry");
                double fuelPct = Math.Clamp(s.FuelMain / s.FuelMax * 100.0, 0, 100);
                return (fuelPct >= 95.0, $"{fuelPct:0.#}% ({s.FuelMain:0.0}/{s.FuelMax:0.0}t)");

            case "hull_ok":
                if (!s.HasHullTelemetry)
                    return (true, "No hull telemetry");
                return (s.HullHealth >= 95.0, $"{s.HullHealth:0.#}%");

            case "limpets_ok":
                {
                    bool hasController = s.ShipModules.Any(static m =>
                        m.Item.Contains("limpet", StringComparison.OrdinalIgnoreCase) ||
                        m.Item.Contains("drone", StringComparison.OrdinalIgnoreCase));
                    int limpets = s.CargoInventory
                        .Where(static c => c.Name.Equals("drones", StringComparison.OrdinalIgnoreCase) ||
                                           c.DisplayName.Contains("limpet", StringComparison.OrdinalIgnoreCase))
                        .Sum(static c => c.Count);
                    if (!hasController && s.ShipModules.Count > 0)
                        return (true, "No controller fitted");
                    return (limpets > 0, limpets > 0 ? $"{limpets} limpets loaded" : "⚠ 0 limpets in cargo!");
                }

            case "rebuy_ok":
                if (s.ShipRebuyCost <= 0)
                    return (true, "Rebuy pending Loadout");
                bool ok = s.Credits >= s.ShipRebuyCost * 2;
                return (ok, $"{(double)s.Credits / s.ShipRebuyCost:0.1}x coverage");

            case "mining_gear":
                {
                    bool hasRef = s.ShipModules.Any(static m => m.Item.Contains("refinery", StringComparison.OrdinalIgnoreCase));
                    bool hasPros = s.ShipModules.Any(static m => m.Item.Contains("prospector", StringComparison.OrdinalIgnoreCase));
                    bool hasDss = s.ShipModules.Any(static m => m.Item.Contains("surfacescanner", StringComparison.OrdinalIgnoreCase));
                    if (s.ShipModules.Count == 0)
                        return (true, "Pending Loadout");
                    var missing = new List<string>(3);
                    if (!hasRef) missing.Add("Refinery");
                    if (!hasPros) missing.Add("Prospector");
                    if (!hasDss) missing.Add("DSS");
                    return (missing.Count == 0, missing.Count == 0 ? "All fitted" : $"Missing: {string.Join(", ", missing)}");
                }

            case "fuel_scoop":
                if (s.ShipModules.Count == 0)
                    return (true, "Pending Loadout");
                bool scoop = s.ShipModules.Any(static m => m.Item.Contains("fuelscoop", StringComparison.OrdinalIgnoreCase));
                return (scoop, scoop ? "Fitted" : "⚠ No Fuel Scoop");

            case "afmu_srv":
                if (s.ShipModules.Count == 0)
                    return (true, "Pending Loadout");
                bool afmu = s.ShipModules.Any(static m => m.Item.Contains("repairer", StringComparison.OrdinalIgnoreCase));
                bool srv = s.ShipModules.Any(static m => m.Item.Contains("buggybay", StringComparison.OrdinalIgnoreCase));
                if (afmu && srv) return (true, "AFMU + SRV Ready");
                if (!afmu && !srv) return (false, "Missing AFMU & SRV");
                return (false, !afmu ? "Missing AFMU" : "Missing SRV Hangar");

            case "artemis_suit":
                if (string.IsNullOrWhiteSpace(s.ActiveSuit))
                    return (true, "Check Artemis on-foot");
                bool artemis = s.ActiveSuit.Contains("Artemis", StringComparison.OrdinalIgnoreCase) ||
                               s.ActiveSuit.Contains("Exploration", StringComparison.OrdinalIgnoreCase);
                return (artemis, artemis ? s.ActiveSuit : $"Equipped: {s.ActiveSuit}");

            case "shields_ok":
                if (s.ShipModules.Count == 0 && !s.HasShieldTelemetry)
                    return (true, "Pending Loadout");
                bool shd = s.HasShieldGenerator || s.ShieldsUp;
                return (shd, shd ? "Shields Ready" : "⚠ No Shield / Offline");

            case "weapons_ok":
                if (s.ShipModules.Count == 0)
                    return (true, "Pending Loadout");
                bool wep = s.ShipModules.Any(static m => m.Slot.Contains("Hardpoint", StringComparison.OrdinalIgnoreCase));
                return (wep, wep ? "Hardpoints armed" : "No hardpoints detected");

            default:
                return (false, "Manual Check");
        }
    }

    private PersistedChecklistState LoadFromDisk()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                string json = File.ReadAllText(_filePath, Encoding.UTF8);
                var parsed = JsonSerializer.Deserialize<PersistedChecklistState>(json, HttpClientHeaderDefaults.CaseInsensitiveJsonOptions);
                if (parsed is not null)
                {
                    parsed.ActiveProfileId = NormalizeProfileId(parsed.ActiveProfileId);
                    parsed.CustomItems ??= new List<string>();
                    parsed.ManualCheckedIds ??= new List<string>();
                    return parsed;
                }
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("FlightChecklist", $"Failed to load flight-checklist.json: {ex.Message}");
        }
        return new PersistedChecklistState();
    }

    private void PersistLocked()
    {
        try
        {
            Directory.CreateDirectory(_storageDir);
            string tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_persisted, StorageJsonOptions), Encoding.UTF8);
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("FlightChecklist", $"Failed to save flight-checklist.json: {ex.Message}");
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
