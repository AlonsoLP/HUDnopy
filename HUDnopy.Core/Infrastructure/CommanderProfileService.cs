// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/CommanderProfileService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Multi-Commander (Alt-CMDR) detector and strict storage isolator keyed
//              by Frontier FID from Journal events (Commander / LoadGame).
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Discovers multiple Elite Dangerous accounts via <c>FID</c> in Journal logs and cleanly isolates
/// non-secret commander configuration, wishlists, bookmarks, notes, COVAS memory, and local files
/// per commander profile without mixing history or exposing DPAPI secrets.
/// </summary>
public sealed class CommanderProfileService : IDisposable
{
    private const long MaxProfileFileBytes = 2L * 1024 * 1024;
    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _watcher;
    private readonly IGameEventSource _eventHub;
    private readonly string _vaultRoot;
    private readonly string _registryPath;
    private readonly Lock _sync = new();
    private readonly Lock _switchLock = new();
    private readonly Lock _registryWriteLock = new();

    private readonly Dictionary<string, CommanderRegistryItemDto> _profiles = new(StringComparer.OrdinalIgnoreCase);
    private string _activeFid = "";
    private MultiCommanderSnapshot _currentSnapshot = MultiCommanderSnapshot.Empty;
    private int _disposed;

    /// <summary>Raised outside locks whenever discovered/active commander profiles change.</summary>
    public event Action<MultiCommanderSnapshot>? SnapshotUpdated;

    /// <summary>
    /// Raised outside locks when switching to a commander profile:
    /// <c>(fid, commanderDirectoryPath, isInitialAdoption)</c>.
    /// </summary>
    public event Action<string, string, bool>? ActiveCommanderChanged;

    /// <summary>Latest immutable Multi-CMDR snapshot.</summary>
    public MultiCommanderSnapshot CurrentSnapshot => Volatile.Read(ref _currentSnapshot);

    /// <summary>Currently active sanitized Frontier FID (or empty if no FID has been adopted yet).</summary>
    public string ActiveFid => Volatile.Read(ref _currentSnapshot).ActiveFid;

    /// <summary>
    /// Initializes the Multi-CMDR profile manager and loads any existing commander registry.
    /// </summary>
    public CommanderProfileService(
        ConfigService configService,
        EliteFileWatcherService watcher,
        IGameEventSource eventHub,
        string? vaultRootOverride = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _watcher = watcher ?? throw new ArgumentNullException(nameof(watcher));
        _eventHub = eventHub ?? throw new ArgumentNullException(nameof(eventHub));

        _vaultRoot = ResolveVaultRoot(configService, vaultRootOverride);
        _registryPath = Path.Combine(_vaultRoot, "registry.json");

        LoadRegistry();
        _eventHub.JournalEventReceived += OnJournalEventReceived;
    }

    /// <summary>
    /// Sanitizes a Frontier FID string to safe ASCII filename characters to prevent path traversal.
    /// </summary>
    public static string SanitizeFid(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";

        var sb = new StringBuilder(Math.Min(raw.Length, 32));
        foreach (char ch in raw.Trim())
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch == '_' || ch == '-')
            {
                sb.Append(char.ToUpperInvariant(ch));
                if (sb.Length >= 32)
                    break;
            }
        }
        string sanitized = sb.ToString();
        if (IsReservedWindowsDeviceName(sanitized))
            return "";
        return sanitized;
    }

    private static bool IsReservedWindowsDeviceName(string name) => name switch
    {
        "CON" or "PRN" or "AUX" or "NUL" or
        "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9" or
        "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9" => true,
        _ => false
    };

    /// <summary>
    /// Fast-reads the opening lines of a Journal log to identify its <c>FID</c>, commander name, ship, and star system.
    /// </summary>
    public static bool TryReadJournalHeader(
        string journalPath,
        out string fid,
        out string commanderName,
        out string ship,
        out string starSystem)
    {
        fid = "";
        commanderName = "";
        ship = "";
        starSystem = "";

        if (string.IsNullOrWhiteSpace(journalPath) || !File.Exists(journalPath))
            return false;

        try
        {
            using var fs = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);

            for (int i = 0; i < 40; i++)
            {
                string? line = sr.ReadLine();
                if (line is null)
                    break;
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                if (!line.Contains("\"Commander\"", StringComparison.Ordinal) &&
                    !line.Contains("\"LoadGame\"", StringComparison.Ordinal) &&
                    !line.Contains("\"Location\"", StringComparison.Ordinal) &&
                    !line.Contains("\"FSDJump\"", StringComparison.Ordinal))
                    continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    string evt = JsonElementExtensions.GetStr(root, "event") ?? "";

                    if (string.Equals(evt, "Commander", StringComparison.Ordinal))
                    {
                        string f = SanitizeFid(JsonElementExtensions.GetStr(root, "FID"));
                        if (!string.IsNullOrEmpty(f)) fid = f;
                        string n = JsonElementExtensions.GetStr(root, "Name") ?? "";
                        if (!string.IsNullOrEmpty(n)) commanderName = n;
                    }
                    else if (string.Equals(evt, "LoadGame", StringComparison.Ordinal))
                    {
                        string f = SanitizeFid(JsonElementExtensions.GetStr(root, "FID"));
                        if (!string.IsNullOrEmpty(f)) fid = f;
                        string c = JsonElementExtensions.GetStr(root, "Commander") ?? "";
                        if (!string.IsNullOrEmpty(c)) commanderName = c;
                        string s = JsonElementExtensions.GetStr(root, "Ship_Localised") ?? "";
                        if (string.IsNullOrEmpty(s)) s = JsonElementExtensions.GetStr(root, "Ship") ?? "";
                        if (!string.IsNullOrEmpty(s)) ship = s;
                    }
                    else if (evt is "Location" or "FSDJump")
                    {
                        string sys = JsonElementExtensions.GetStr(root, "StarSystem") ?? "";
                        if (!string.IsNullOrEmpty(sys) && string.IsNullOrEmpty(starSystem))
                            starSystem = sys;
                    }

                    if (!string.IsNullOrEmpty(fid) && !string.IsNullOrEmpty(commanderName) &&
                        !string.IsNullOrEmpty(ship) && !string.IsNullOrEmpty(starSystem))
                    {
                        break;
                    }
                }
                catch (JsonException) { }
            }
        }
        catch
        {
            return false;
        }

        return !string.IsNullOrEmpty(fid);
    }

    /// <summary>Returns the canonical isolated storage directory for the given FID.</summary>
    public string GetCommanderDirectory(string fid)
    {
        string safe = SanitizeFid(fid);
        if (string.IsNullOrEmpty(safe))
            return _vaultRoot;
        return Path.Combine(_vaultRoot, safe);
    }

    /// <summary>
    /// Scans the configured Journal folder to discover all commander FID accounts and updates the registry.
    /// </summary>
    public MultiCommanderSnapshot ScanJournalFolder(int maxFiles = 200)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return CurrentSnapshot;

        string folder;
        bool autoSwitch;
        lock (ConfigService.StateSyncRoot)
        {
            folder = _configService.Current.JournalFolderPath;
            autoSwitch = _configService.Current.AutoSwitchCommanderProfile;
        }

        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return CurrentSnapshot;

        List<FileInfo> files;
        try
        {
            files = new DirectoryInfo(folder)
                .EnumerateFiles("Journal.*.log")
                .OrderByDescending(static f => f.LastWriteTimeUtc)
                .Take(Math.Clamp(maxFiles, 1, 500))
                .ToList();
        }
        catch
        {
            return CurrentSnapshot;
        }

        var countsByFid = new Dictionary<string, (string Name, string Ship, string Sys, int Count, DateTimeOffset LastSeen)>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            if (!TryReadJournalHeader(file.FullName, out string fid, out string name, out string ship, out string sys))
                continue;

            var lastWrite = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero);
            if (!countsByFid.TryGetValue(fid, out var existing))
            {
                countsByFid[fid] = (name, ship, sys, 1, lastWrite);
            }
            else
            {
                countsByFid[fid] = (
                    !string.IsNullOrWhiteSpace(existing.Name) ? existing.Name : name,
                    !string.IsNullOrWhiteSpace(existing.Ship) ? existing.Ship : ship,
                    !string.IsNullOrWhiteSpace(existing.Sys) ? existing.Sys : sys,
                    existing.Count + 1,
                    lastWrite > existing.LastSeen ? lastWrite : existing.LastSeen);
            }
        }

        MultiCommanderSnapshot snap;
        CommanderRegistryDto regDto;
        lock (_sync)
        {
            foreach (var kv in countsByFid)
            {
                if (!_profiles.TryGetValue(kv.Key, out var entry))
                {
                    entry = new CommanderRegistryItemDto { Fid = kv.Key };
                    _profiles[kv.Key] = entry;
                }

                if (!string.IsNullOrWhiteSpace(kv.Value.Name)) entry.CommanderName = kv.Value.Name;
                if (!string.IsNullOrWhiteSpace(kv.Value.Ship)) entry.LastShip = kv.Value.Ship;
                if (!string.IsNullOrWhiteSpace(kv.Value.Sys)) entry.LastSystem = kv.Value.Sys;
                entry.JournalCount = kv.Value.Count;
                if (kv.Value.LastSeen > entry.LastSeenUtc) entry.LastSeenUtc = kv.Value.LastSeen;
            }

            regDto = SnapshotRegistryLocked();
            snap = BuildSnapshotLocked(autoSwitch);
            Volatile.Write(ref _currentSnapshot, snap);
        }

        SaveRegistry(regDto);
        PublishSnapshot(snap);
        return snap;
    }

    /// <summary>
    /// Switches the active commander profile cleanly: persists the outgoing profile's non-secret
    /// commander settings, loads (or cleanly initializes) the target profile's settings, and notifies
    /// downstream services to swap their per-CMDR storage directories.
    /// </summary>
    public (bool Ok, string Message) SwitchCommander(string targetFid)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Service disposed.");

        string safeTarget = SanitizeFid(targetFid);
        if (string.IsNullOrEmpty(safeTarget))
            return (false, "Invalid Frontier FID.");

        string targetDir = GetCommanderDirectory(safeTarget);
        bool isInitialAdoption;
        CommanderRegistryDto regDto;
        MultiCommanderSnapshot snap;

        lock (_switchLock)
        {
            bool autoSwitch;
            lock (ConfigService.StateSyncRoot)
                autoSwitch = _configService.Current.AutoSwitchCommanderProfile;

            string oldFid;
            bool shouldPersistAndPublishEarly = false;
            lock (_sync)
            {
                oldFid = _activeFid;
                isInitialAdoption = string.IsNullOrEmpty(oldFid);

                if (!isInitialAdoption && string.Equals(oldFid, safeTarget, StringComparison.OrdinalIgnoreCase))
                {
                    if (!_profiles.ContainsKey(safeTarget))
                    {
                        _profiles[safeTarget] = new CommanderRegistryItemDto { Fid = safeTarget, LastSeenUtc = DateTimeOffset.UtcNow };
                        shouldPersistAndPublishEarly = true;
                    }
                    regDto = shouldPersistAndPublishEarly ? SnapshotRegistryLocked() : new CommanderRegistryDto();
                    snap = BuildSnapshotLocked(autoSwitch);
                    Volatile.Write(ref _currentSnapshot, snap);
                    if (!shouldPersistAndPublishEarly)
                        return (true, $"Commander {safeTarget} is already active.");
                }
                else
                {
                    regDto = new CommanderRegistryDto();
                    snap = MultiCommanderSnapshot.Empty;
                }
            }

            if (shouldPersistAndPublishEarly)
            {
                SaveRegistry(regDto);
                PublishSnapshot(snap);
                return (true, $"Commander {safeTarget} is already active.");
            }

            // Perform file I/O and config capture/apply outside _sync to avoid lock contention or lock-order inversion.
            if (isInitialAdoption)
            {
                if (!File.Exists(Path.Combine(targetDir, "profile.json")))
                {
                    var currentPayload = CaptureConfigPayload();
                    SaveProfilePayload(targetDir, currentPayload);
                }
                else
                {
                    var existingPayload = LoadProfilePayload(targetDir);
                    ApplyConfigPayload(existingPayload);
                }
            }
            else
            {
                var outgoingPayload = CaptureConfigPayload();
                SaveProfilePayload(GetCommanderDirectory(oldFid), outgoingPayload);

                var incomingPayload = LoadProfilePayload(targetDir);
                ApplyConfigPayload(incomingPayload);
            }

            lock (ConfigService.StateSyncRoot)
            {
                _configService.Current.ActiveCommanderFid = safeTarget;
                autoSwitch = _configService.Current.AutoSwitchCommanderProfile;
            }

            lock (_sync)
            {
                if (!_profiles.ContainsKey(safeTarget))
                {
                    _profiles[safeTarget] = new CommanderRegistryItemDto
                    {
                        Fid = safeTarget,
                        LastSeenUtc = DateTimeOffset.UtcNow
                    };
                }

                _activeFid = safeTarget;
                regDto = SnapshotRegistryLocked();
                snap = BuildSnapshotLocked(autoSwitch);
                Volatile.Write(ref _currentSnapshot, snap);
            }

            _configService.Save();
            SaveRegistry(regDto);
        }

        PublishSnapshot(snap);
        PublishActiveCommanderChanged(safeTarget, targetDir, isInitialAdoption);

        string display = string.IsNullOrWhiteSpace(snap.ActiveCommanderName) ? safeTarget : $"{snap.ActiveCommanderName} ({safeTarget})";
        return (true, $"Switched active profile to {display}.");
    }

    /// <summary>Builds a concise status summary for COVAS zero-LLM voice queries.</summary>
    public string BuildVoiceSummary()
    {
        var snap = CurrentSnapshot;
        if (snap.DiscoveredCount == 0 && string.IsNullOrEmpty(snap.ActiveFid))
            return "No commander FID profiles detected yet. Load into game or scan journals.";

        string active = string.IsNullOrWhiteSpace(snap.ActiveCommanderName)
            ? (string.IsNullOrEmpty(snap.ActiveFid) ? "Default" : snap.ActiveFid)
            : $"{snap.ActiveCommanderName} ({snap.ActiveFid})";
        return $"Active commander profile: {active}. {snap.DiscoveredCount} commander account(s) registered in vault.";
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 || gameEvent.IsReplay || _watcher.IsReplayMode)
            return;

        bool autoSwitch;
        lock (ConfigService.StateSyncRoot)
            autoSwitch = _configService.Current.AutoSwitchCommanderProfile;

        if (gameEvent.EventType is "Location" or "FSDJump")
        {
            if (gameEvent.IsHistorical)
                return;

            string arrivedSys = JsonElementExtensions.GetStr(gameEvent.Data, "StarSystem") ?? "";
            if (string.IsNullOrWhiteSpace(arrivedSys) || arrivedSys == "---")
                return;

            string stateFid = SanitizeFid(_watcher.State?.CommanderFid);
            CommanderRegistryDto? sysRegDto = null;
            MultiCommanderSnapshot? sysSnap = null;
            lock (_sync)
            {
                string targetFid = !string.IsNullOrEmpty(stateFid) ? stateFid : _activeFid;
                if (!string.IsNullOrEmpty(targetFid) && _profiles.TryGetValue(targetFid, out var activeEntry))
                {
                    if (!string.Equals(activeEntry.LastSystem, arrivedSys, StringComparison.Ordinal))
                    {
                        activeEntry.LastSystem = arrivedSys;
                        activeEntry.LastSeenUtc = gameEvent.Timestamp == default ? DateTimeOffset.UtcNow : gameEvent.Timestamp;
                        sysRegDto = SnapshotRegistryLocked();
                        sysSnap = BuildSnapshotLocked(autoSwitch);
                        Volatile.Write(ref _currentSnapshot, sysSnap);
                    }
                }
            }

            if (sysRegDto is not null && sysSnap is not null)
            {
                SaveRegistry(sysRegDto);
                PublishSnapshot(sysSnap);
            }
            return;
        }

        if (gameEvent.EventType is not ("Commander" or "LoadGame"))
            return;

        string rawFid = JsonElementExtensions.GetStr(gameEvent.Data, "FID") ?? "";
        string safeFid = SanitizeFid(rawFid);
        if (string.IsNullOrEmpty(safeFid))
            return;

        string name = gameEvent.EventType == "Commander"
            ? (JsonElementExtensions.GetStr(gameEvent.Data, "Name") ?? "")
            : (JsonElementExtensions.GetStr(gameEvent.Data, "Commander") ?? "");
        string ship = gameEvent.EventType == "LoadGame"
            ? (JsonElementExtensions.GetStr(gameEvent.Data, "Ship_Localised") ?? JsonElementExtensions.GetStr(gameEvent.Data, "Ship") ?? "")
            : "";

        bool shouldSwitch = false;
        MultiCommanderSnapshot snap;
        CommanderRegistryDto regDto;

        lock (_sync)
        {
            if (!_profiles.TryGetValue(safeFid, out var entry))
            {
                entry = new CommanderRegistryItemDto { Fid = safeFid };
                _profiles[safeFid] = entry;
            }

            if (!string.IsNullOrWhiteSpace(name))
                entry.CommanderName = name;
            if (!string.IsNullOrWhiteSpace(ship))
                entry.LastShip = ship;
            var currentState = _watcher.State;
            var liveSys = currentState?.CurrentSystem;
            if (!string.IsNullOrWhiteSpace(liveSys) &&
                liveSys != "---" &&
                string.Equals(SanitizeFid(currentState?.CommanderFid), safeFid, StringComparison.OrdinalIgnoreCase))
            {
                entry.LastSystem = liveSys;
            }
            entry.LastSeenUtc = gameEvent.Timestamp == default ? DateTimeOffset.UtcNow : gameEvent.Timestamp;

            bool isLive = !gameEvent.IsHistorical;
            bool isDifferent = !string.Equals(_activeFid, safeFid, StringComparison.OrdinalIgnoreCase);

            if (isDifferent && (string.IsNullOrEmpty(_activeFid) || (isLive && autoSwitch)))
                shouldSwitch = true;

            regDto = SnapshotRegistryLocked();
            snap = BuildSnapshotLocked(autoSwitch);
            Volatile.Write(ref _currentSnapshot, snap);
        }

        if (shouldSwitch)
            SwitchCommander(safeFid);
        else
        {
            SaveRegistry(regDto);
            PublishSnapshot(snap);
        }
    }

    private CommanderProfilePayloadDto CaptureConfigPayload()
    {
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            return new CommanderProfilePayloadDto
            {
                MaterialWishlist = new Dictionary<string, int>(cfg.MaterialWishlist, StringComparer.OrdinalIgnoreCase),
                EngineeringWishlistBlueprints = cfg.EngineeringWishlistBlueprints.ToList(),
                SurfaceBookmarks = cfg.SurfaceBookmarks.Select(b => new SurfaceBookmarkItem
                {
                    SystemName = b.SystemName,
                    BodyName = b.BodyName,
                    Label = b.Label,
                    Latitude = b.Latitude,
                    Longitude = b.Longitude,
                    CreatedAt = b.CreatedAt
                }).ToList(),
                SystemNotes = new Dictionary<string, string>(cfg.SystemNotes, StringComparer.OrdinalIgnoreCase),
                ShipRoleCovasProfiles = cfg.ShipRoleCovasProfiles.ToDictionary(
                    kv => kv.Key,
                    kv => new ShipCovasProfile
                    {
                        Personality = kv.Value.Personality,
                        CustomPrompt = kv.Value.CustomPrompt,
                        Verbosity = kv.Value.Verbosity,
                        VoiceDspMode = kv.Value.VoiceDspMode,
                        PiperVoiceId = kv.Value.PiperVoiceId
                    },
                    StringComparer.OrdinalIgnoreCase),
                ShipSpecificCovasProfiles = cfg.ShipSpecificCovasProfiles.ToDictionary(
                    kv => kv.Key,
                    kv => new ShipCovasProfile
                    {
                        Personality = kv.Value.Personality,
                        CustomPrompt = kv.Value.CustomPrompt,
                        Verbosity = kv.Value.Verbosity,
                        VoiceDspMode = kv.Value.VoiceDspMode,
                        PiperVoiceId = kv.Value.PiperVoiceId
                    },
                    StringComparer.OrdinalIgnoreCase),
                AiCommanderMemory = cfg.AiCommanderMemory.ToList(),
                EliteBgsWatchedFactions = cfg.EliteBgsWatchedFactions ?? "",
                EdsmCommanderName = cfg.EdsmCommanderName ?? "",
                InaraCommanderName = cfg.InaraCommanderName ?? ""
            };
        }
    }

    private void ApplyConfigPayload(CommanderProfilePayloadDto payload)
    {
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            cfg.MaterialWishlist = new Dictionary<string, int>(payload.MaterialWishlist ?? new(), StringComparer.OrdinalIgnoreCase);
            cfg.EngineeringWishlistBlueprints = payload.EngineeringWishlistBlueprints?.Where(static x => !string.IsNullOrWhiteSpace(x)).ToList() ?? new();
            cfg.SurfaceBookmarks = payload.SurfaceBookmarks?.Where(static b => b is not null).ToList() ?? new();
            cfg.SystemNotes = new Dictionary<string, string>(payload.SystemNotes ?? new(), StringComparer.OrdinalIgnoreCase);
            cfg.ShipRoleCovasProfiles = payload.ShipRoleCovasProfiles is { Count: > 0 }
                ? payload.ShipRoleCovasProfiles
                    .Where(static kv => kv.Value is not null)
                    .ToDictionary(static kv => kv.Key, static kv => kv.Value, StringComparer.OrdinalIgnoreCase)
                : ShipCovasProfile.CreateDefaultRoleProfiles();
            cfg.ShipSpecificCovasProfiles = payload.ShipSpecificCovasProfiles is { Count: > 0 }
                ? payload.ShipSpecificCovasProfiles
                    .Where(static kv => kv.Value is not null)
                    .ToDictionary(static kv => kv.Key, static kv => kv.Value, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, ShipCovasProfile>(StringComparer.OrdinalIgnoreCase);
            cfg.AiCommanderMemory = payload.AiCommanderMemory?.Where(static m => !string.IsNullOrWhiteSpace(m)).ToList() ?? new();
            cfg.EliteBgsWatchedFactions = payload.EliteBgsWatchedFactions ?? "";
            cfg.EdsmCommanderName = payload.EdsmCommanderName ?? "";
            cfg.InaraCommanderName = payload.InaraCommanderName ?? "";
        }
    }

    private MultiCommanderSnapshot BuildSnapshotLocked(bool autoSwitch)
    {
        var list = _profiles.Values
            .OrderByDescending(static p => p.LastSeenUtc)
            .ThenBy(static p => p.CommanderName, StringComparer.OrdinalIgnoreCase)
            .Select(p => new CommanderProfileEntry(
                Fid: p.Fid,
                CommanderName: string.IsNullOrWhiteSpace(p.CommanderName) ? p.Fid : p.CommanderName,
                LastShip: p.LastShip,
                LastSystem: p.LastSystem,
                JournalCount: p.JournalCount,
                LastSeenUtc: p.LastSeenUtc,
                IsActive: string.Equals(p.Fid, _activeFid, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        string activeName = list.FirstOrDefault(p => p.IsActive)?.CommanderName ?? "";
        string summary = list.Count == 0
            ? "No commander FID profiles discovered yet."
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{list.Count} CMDR profile(s) · Active: {(string.IsNullOrWhiteSpace(activeName) ? "Default" : $"{activeName} ({_activeFid})")}");

        return new MultiCommanderSnapshot(
            ActiveFid: _activeFid,
            ActiveCommanderName: activeName,
            AutoSwitchOnJournal: autoSwitch,
            DiscoveredCount: list.Count,
            SummaryText: summary,
            Profiles: list);
    }

    private CommanderRegistryDto SnapshotRegistryLocked() => new()
    {
        ActiveFid = _activeFid,
        Profiles = _profiles.Values.Select(p => new CommanderRegistryItemDto
        {
            Fid = p.Fid,
            CommanderName = p.CommanderName,
            LastShip = p.LastShip,
            LastSystem = p.LastSystem,
            JournalCount = p.JournalCount,
            LastSeenUtc = p.LastSeenUtc
        }).ToList()
    };

    private void LoadRegistry()
    {
        string cfgActiveFid;
        bool autoSwitch;
        lock (ConfigService.StateSyncRoot)
        {
            cfgActiveFid = _configService.Current.ActiveCommanderFid;
            autoSwitch = _configService.Current.AutoSwitchCommanderProfile;
        }

        try
        {
            if (File.Exists(_registryPath) && new FileInfo(_registryPath).Length <= MaxProfileFileBytes)
            {
                string json = File.ReadAllText(_registryPath, Encoding.UTF8);
                var dto = JsonSerializer.Deserialize(json, CoreJsonContext.Default.CommanderRegistryDto);
                if (dto is not null)
                {
                    lock (_sync)
                    {
                        _activeFid = SanitizeFid(string.IsNullOrWhiteSpace(cfgActiveFid) ? dto.ActiveFid : cfgActiveFid);
                        _profiles.Clear();
                        if (dto.Profiles is not null)
                        {
                            foreach (var p in dto.Profiles)
                            {
                                string f = SanitizeFid(p?.Fid);
                                if (!string.IsNullOrEmpty(f) && p is not null)
                                {
                                    p.Fid = f;
                                    _profiles[f] = p;
                                }
                            }
                        }

                        var snap = BuildSnapshotLocked(autoSwitch);
                        Volatile.Write(ref _currentSnapshot, snap);
                    }
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("CommanderProfileService", $"Failed to load registry: {ex.Message}");
        }

        lock (_sync)
        {
            _activeFid = SanitizeFid(cfgActiveFid);
            var snap = BuildSnapshotLocked(autoSwitch);
            Volatile.Write(ref _currentSnapshot, snap);
        }
    }

    private void SaveRegistry(CommanderRegistryDto dto)
    {
        lock (_registryWriteLock)
        {
            try
            {
                JournalEventHelpers.AtomicWriteUtf8File(
                    _registryPath,
                    JsonSerializer.Serialize(dto, CoreJsonContext.Default.CommanderRegistryDto));
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("CommanderProfileService", $"Failed to save registry: {ex.Message}");
            }
        }
    }

    private static CommanderProfilePayloadDto LoadProfilePayload(string commanderDir)
    {
        string path = Path.Combine(commanderDir, "profile.json");
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length <= MaxProfileFileBytes)
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                var dto = JsonSerializer.Deserialize(json, CoreJsonContext.Default.CommanderProfilePayloadDto);
                if (dto is not null)
                    return dto;
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("CommanderProfileService", $"Failed to load commander profile '{path}': {ex.Message}");
        }

        return new CommanderProfilePayloadDto();
    }

    private static void SaveProfilePayload(string commanderDir, CommanderProfilePayloadDto payload)
    {
        string path = Path.Combine(commanderDir, "profile.json");
        try
        {
            JournalEventHelpers.AtomicWriteUtf8File(
                path,
                JsonSerializer.Serialize(payload, CoreJsonContext.Default.CommanderProfilePayloadDto));
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("CommanderProfileService", $"Failed to save commander profile: {ex.Message}");
        }
    }

    private static string ResolveVaultRoot(ConfigService configService, string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
            return overridePath.Trim();

        string? cfgDir = Path.GetDirectoryName(configService.ConfigFilePath);
        if (!string.IsNullOrWhiteSpace(cfgDir))
            return Path.Combine(cfgDir, "Commanders");

        return HttpClientHeaderDefaults.GetLocalDataPath("Commanders");
    }

    private void PublishSnapshot(MultiCommanderSnapshot snap)
    {
        foreach (var h in Delegate.EnumerateInvocationList(SnapshotUpdated))
        {
            try { h(snap); }
            catch (Exception ex) { AppDiagnosticsLogger.Error("CommanderProfileService", "Snapshot subscriber failed.", ex); }
        }
    }

    private void PublishActiveCommanderChanged(string fid, string dir, bool isInitialAdoption)
    {
        foreach (var h in Delegate.EnumerateInvocationList(ActiveCommanderChanged))
        {
            try { h(fid, dir, isInitialAdoption); }
            catch (Exception ex) { AppDiagnosticsLogger.Error("CommanderProfileService", "ActiveCommanderChanged subscriber failed.", ex); }
        }
    }

    /// <summary>Unsubscribes cleanly from telemetry feeds; safe against double-dispose.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _eventHub.JournalEventReceived -= OnJournalEventReceived;
    }
}
