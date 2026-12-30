// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Exploration/RouteFeederService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Persistent external/clipboard route feeder (Road to Riches,
//              Billionaire's Boulevard, Spansh CSV, and system lists) with
//              automatic next-hop clipboard copy on FSDJump and voice callouts.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Manages persistent multi-hop exploration/trade routes (from Spansh, CSV, or pasted text lists),
/// advancing automatically on FSDJump and emitting clipboard copy & voice announcement events.
/// </summary>
public sealed partial class RouteFeederService : ICommanderScopedService, IDisposable
{
    public const int MaxRouteWaypoints = 2000;
    private const long MaxPersistedBytes = 8 * 1024 * 1024;

    [GeneratedRegex(@"^\d{1,3}(?:,\d{3})+$", RegexOptions.CultureInvariant)]
    private static partial Regex ThousandsCommaIntRegex();

    internal sealed class RouteFeederItemDto
    {
        public int Index { get; set; }
        public string SystemName { get; set; } = "";
        public double DistanceLy { get; set; }
        public string Details { get; set; } = "";
        public bool Completed { get; set; }
        public string TargetBodies { get; set; } = "";
        public bool IsNeutron { get; set; }
        public double? X { get; set; }
        public double? Y { get; set; }
        public double? Z { get; set; }
        public string? StarClass { get; set; }
    }

    internal sealed class RouteFeederPersistenceDto
    {
        public string SourceName { get; set; } = "";
        public string LastCopiedSystem { get; set; } = "";
        public List<RouteFeederItemDto> Items { get; set; } = new();
    }

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private string _persistencePath;
    private readonly Lock _sync = new();
    private readonly Lock _ioSync = new();

    private readonly List<RouteFeederItem> _items = new();
    private string _sourceName = "";
    private string _lastCopiedSystem = "";
    private string _statusMessage = "";
    private int _disposed;
    private volatile RouteFeederSnapshot _current = RouteFeederSnapshot.Empty;

    private IReadOnlyDictionary<string, string> Fl() =>
        FlightTranslations.ForLanguage(_configService.Current.InterfaceLanguage);

    public RouteFeederSnapshot Current => _current;

    public event Action<RouteFeederSnapshot>? SnapshotUpdated;
    public event Action<string>? ClipboardCopyRequested;
    public event Action<string>? VoiceAnnouncementRequested;

    public RouteFeederService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents,
        string? persistencePathOverride = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));

        if (!string.IsNullOrWhiteSpace(persistencePathOverride))
        {
            _persistencePath = Path.GetFullPath(persistencePathOverride);
        }
        else
        {
            string? configDir = Path.GetDirectoryName(configService.ConfigFilePath);
            _persistencePath = !string.IsNullOrWhiteSpace(configDir)
                ? Path.Combine(configDir, "route-feeder.json")
                : HttpClientHeaderDefaults.GetLocalDataPath("route-feeder.json");
        }

        LoadPersistedState();
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
    }

    public void SwitchCommanderDirectory(string? commanderDirectory, bool isInitialAdoption = false)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(commanderDirectory))
            return;

        string targetPath = Path.Combine(Path.GetFullPath(commanderDirectory.Trim()), "route-feeder.json");
        var pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        lock (_sync)
        {
            if (string.Equals(_persistencePath, targetPath, pathCmp))
                return;
        }

        var (autoCopy, voiceAnnounce, _) = GetConfigFlags();
        RouteFeederSnapshot snap;
        lock (_ioSync)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            lock (_sync)
            {
                if (string.Equals(_persistencePath, targetPath, pathCmp))
                    return;
            }

            bool exists = File.Exists(targetPath);
            RouteFeederPersistenceDto? dto = exists ? ReadPersistedDtoFromPath(targetPath) : null;
            string? adoptJson = null;
            lock (_sync)
            {
                _persistencePath = targetPath;
                if (dto is not null)
                {
                    ApplyLoadedDtoLocked(dto, autoCopy, voiceAnnounce);
                }
                else if (!exists && isInitialAdoption && _items.Count > 0)
                {
                    adoptJson = SerializePersistedStateLocked();
                }
                else
                {
                    _sourceName = "";
                    _lastCopiedSystem = "";
                    _items.Clear();
                    _statusMessage = Fl()["rfNoActiveRoute"];
                    _current = BuildSnapshotLocked(autoCopy, voiceAnnounce);
                }
                snap = _current;
            }

            if (adoptJson is not null)
                SavePersistedStateJsonLocked(targetPath, adoptJson);
        }

        PublishSnapshot(snap);
    }

    /// <summary>
    /// Parses pasted plain text, numbered/bulleted lists, or Spansh CSV exports into route waypoints.
    /// </summary>
    public static List<RouteFeederItem> ParseRouteText(string? rawText)
    {
        var items = new List<RouteFeederItem>();
        if (string.IsNullOrWhiteSpace(rawText))
            return items;

        string normalized = rawText.TrimStart('\uFEFF')
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        var lines = normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0)
            return items;

        char delimiter = DetectDelimiter(lines[0]);
        var firstCols = ParseDelimitedRow(lines[0], delimiter);
        int sysCol = FindColumnIndex(firstCols, "System Name", "System", "Star System", "StarSystem");

        if (sysCol >= 0 && lines.Length >= 2)
        {
            int distCol = FindColumnIndex(firstCols, "Distance", "Distance (Ly)", "Jump Distance", "Dist", "Distance Remaining");
            int bodyCol = FindColumnIndex(firstCols, "Body Name", "Body", "Planet");
            int subtypeCol = FindColumnIndex(firstCols, "Body Subtype", "Subtype", "Species", "Description", "Landmark");
            int valCol = FindColumnIndex(firstCols, "Estimated Scan Value", "Total Scan Value", "Value", "Scan Value");
            int refuelCol = FindColumnIndex(firstCols, "Refuel", "Scoopable");
            int neutronCol = FindColumnIndex(firstCols, "Neutron Star", "Neutron", "Is Neutron");

            var systemIndexMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var bodiesPerSystem = new List<List<string>>();

            for (int r = 1; r < lines.Length; r++)
            {
                var cols = ParseDelimitedRow(lines[r], delimiter);
                if (sysCol >= cols.Count)
                    continue;

                string sysName = cols[sysCol].Trim();
                if (string.IsNullOrWhiteSpace(sysName) || sysName.Length > 100)
                    continue;

                double dist = distCol >= 0 && distCol < cols.Count ? ParseDistanceLy(cols[distCol]) : 0;

                string body = bodyCol >= 0 && bodyCol < cols.Count ? cols[bodyCol].Trim() : "";
                string subtype = subtypeCol >= 0 && subtypeCol < cols.Count ? cols[subtypeCol].Trim() : "";
                string val = valCol >= 0 && valCol < cols.Count ? cols[valCol].Trim() : "";
                string refuel = refuelCol >= 0 && refuelCol < cols.Count ? cols[refuelCol].Trim() : "";
                string neutronRaw = neutronCol >= 0 && neutronCol < cols.Count ? cols[neutronCol].Trim() : "";
                bool isNeutron = neutronRaw.Equals("Yes", StringComparison.OrdinalIgnoreCase) ||
                                 neutronRaw.Equals("True", StringComparison.OrdinalIgnoreCase) ||
                                 neutronRaw.Equals("1", StringComparison.Ordinal);

                string shortBody = !string.IsNullOrWhiteSpace(body)
                    ? (body.StartsWith(sysName, StringComparison.OrdinalIgnoreCase) && body.Length > sysName.Length
                        ? body[sysName.Length..].Trim()
                        : body)
                    : "";

                string bodyNote = !string.IsNullOrWhiteSpace(shortBody) && !string.IsNullOrWhiteSpace(subtype)
                    ? $"{shortBody} {subtype}"
                    : (!string.IsNullOrWhiteSpace(shortBody) ? shortBody : subtype);
                if (string.IsNullOrWhiteSpace(bodyNote) && !string.IsNullOrWhiteSpace(val))
                    bodyNote = val;

                if (systemIndexMap.TryGetValue(sysName, out int existingIdx))
                {
                    if (!string.IsNullOrWhiteSpace(bodyNote) &&
                        !bodiesPerSystem[existingIdx].Contains(bodyNote, StringComparer.OrdinalIgnoreCase))
                    {
                        bodiesPerSystem[existingIdx].Add(bodyNote);
                    }
                    if (isNeutron && !items[existingIdx].IsNeutron)
                    {
                        items[existingIdx] = items[existingIdx] with { IsNeutron = true };
                        if (!bodiesPerSystem[existingIdx].Contains("Neutron", StringComparer.OrdinalIgnoreCase))
                            bodiesPerSystem[existingIdx].Add("Neutron");
                    }
                    continue;
                }

                if (items.Count >= MaxRouteWaypoints)
                    break;

                var bodyList = new List<string>();
                if (!string.IsNullOrWhiteSpace(bodyNote))
                    bodyList.Add(bodyNote);
                if (isNeutron)
                    bodyList.Add("Neutron");
                else if (!string.IsNullOrWhiteSpace(refuel) &&
                         (refuel.Equals("Yes", StringComparison.OrdinalIgnoreCase) || refuel.Equals("True", StringComparison.OrdinalIgnoreCase)))
                {
                    bodyList.Add("Refuel");
                }

                int idx = items.Count;
                systemIndexMap[sysName] = idx;
                bodiesPerSystem.Add(bodyList);
                items.Add(new RouteFeederItem(idx + 1, sysName, double.IsFinite(dist) && dist > 0 ? dist : 0, "", false, "", isNeutron));
            }

            for (int i = 0; i < items.Count; i++)
            {
                string targets = string.Join(", ", bodiesPerSystem[i].Take(5));
                items[i] = items[i] with { Details = targets, TargetBodies = targets };
            }
            return items;
        }

        // Plain text list: support numbered lists, markdown bullets, tabs/semicolons
        var seenSystems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawLine in lines)
        {
            if (items.Count >= MaxRouteWaypoints)
                break;
            string line = CleanPlainRouteLine(rawLine);
            if (string.IsNullOrWhiteSpace(line) || line.Length > 100)
                continue;
            if (!seenSystems.Add(line))
                continue;
            items.Add(new RouteFeederItem(items.Count + 1, line, 0, "", false, ""));
        }

        return items;
    }

    public (bool Success, string Message, RouteFeederSnapshot Snapshot) ImportRouteText(
        string? rawText,
        string sourceName = "Clipboard Route")
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Service disposed.", _current);

        var parsed = ParseRouteText(rawText);
        if (parsed.Count == 0)
            return (false, Fl()["rfNoValidSystems"], _current);

        return LoadItemsCore(parsed, string.IsNullOrWhiteSpace(sourceName) ? "Clipboard Route" : sourceName.Trim());
    }

    public RouteFeederSnapshot LoadSpanshWaypoints(
        IReadOnlyList<SpanshRouteWaypoint>? waypoints,
        string sourceName = "Spansh Route")
    {
        if (Volatile.Read(ref _disposed) != 0)
            return _current;

        if (waypoints is null || waypoints.Count == 0)
        {
            ClearRoute();
            return _current;
        }

        var items = new List<RouteFeederItem>(Math.Min(waypoints.Count, MaxRouteWaypoints));
        foreach (var wp in waypoints)
        {
            if (items.Count >= MaxRouteWaypoints)
                break;
            if (wp is null || string.IsNullOrWhiteSpace(wp.SystemName))
                continue;
            double dist = ParseDistanceLy(wp.DistanceDisplay);
            double? x = wp.X is double xv && double.IsFinite(xv) ? xv : null;
            double? y = wp.Y is double yv && double.IsFinite(yv) ? yv : null;
            double? z = wp.Z is double zv && double.IsFinite(zv) ? zv : null;
            items.Add(new RouteFeederItem(
                items.Count + 1,
                wp.SystemName.Trim(),
                double.IsFinite(dist) && dist > 0 ? dist : 0,
                wp.Details ?? "",
                wp.Completed,
                wp.Details ?? "",
                wp.IsNeutron,
                x,
                y,
                z,
                wp.StarClass));
        }

        var (_, _, snap) = LoadItemsCore(items, string.IsNullOrWhiteSpace(sourceName) ? "Spansh Route" : sourceName.Trim());
        return snap;
    }

    public (bool Changed, string? CopiedSystem) AdvanceForSystem(string? currentSystem, bool allowVoice = true)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(currentSystem))
            return (false, null);

        string cleanSys = currentSystem.Trim();
        var (autoCopy, rawVoice, hideTtsLocation) = GetConfigFlags();
        bool voiceEnabled = allowVoice && rawVoice;

        RouteFeederSnapshot published;
        string? toCopy = null;
        string? toSpeak = null;
        bool changed = false;

        lock (_ioSync)
        {
            string persistenceJson;
            lock (_sync)
            {
                if (_items.Count == 0)
                    return (false, null);

                int matchedIdx = -1;
                for (int i = 0; i < _items.Count; i++)
                {
                    if (string.Equals(_items[i].SystemName, cleanSys, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedIdx = i;
                        break;
                    }
                }

                if (matchedIdx >= 0)
                {
                    for (int i = 0; i <= matchedIdx; i++)
                    {
                        if (!_items[i].Completed)
                        {
                            _items[i] = _items[i] with { Completed = true };
                            changed = true;
                        }
                    }
                }

                var next = _items.FirstOrDefault(static item => !item.Completed);
                var fl = Fl();
                if (next is not null && autoCopy &&
                    !string.Equals(_lastCopiedSystem, next.SystemName, StringComparison.OrdinalIgnoreCase))
                {
                    _lastCopiedSystem = next.SystemName;
                    toCopy = next.SystemName;
                    changed = true;
                    _statusMessage = string.Format(CultureInfo.InvariantCulture, fl["rfNextHopCopiedFmt"], next.SystemName);
                    if (voiceEnabled)
                    {
                        if (hideTtsLocation)
                        {
                            toSpeak = fl["rfVoiceNextCopiedRedacted"];
                        }
                        else
                        {
                            toSpeak = string.IsNullOrWhiteSpace(next.TargetBodies)
                                ? string.Format(CultureInfo.InvariantCulture, fl["rfVoiceNextCopiedFmt"], next.SystemName)
                                : string.Format(CultureInfo.InvariantCulture, fl["rfVoiceNextCopiedTargetsFmt"], next.SystemName, next.TargetBodies);
                        }
                    }
                }
                else if (next is null && changed)
                {
                    _statusMessage = string.Format(CultureInfo.InvariantCulture, fl["rfRouteCompleteFmt"], _items.Count, _items.Count);
                    if (voiceEnabled)
                        toSpeak = fl["rfVoiceRouteComplete"];
                }

                if (!changed)
                    return (false, null);

                published = BuildSnapshotLocked(autoCopy, rawVoice);
                _current = published;
                persistenceJson = SerializePersistedStateLocked();
            }

            SavePersistedStateJsonLocked(_persistencePath, persistenceJson);
        }

        PublishSnapshot(published);
        if (!string.IsNullOrWhiteSpace(toCopy))
            PublishClipboardCopy(toCopy);
        if (!string.IsNullOrWhiteSpace(toSpeak))
            PublishVoiceAnnouncement(toSpeak);

        return (true, toCopy);
    }

    public RouteFeederSnapshot StepNext()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return _current;

        var (autoCopy, voiceAnnounce, _) = GetConfigFlags();
        RouteFeederSnapshot published;
        string? toCopy = null;

        lock (_ioSync)
        {
            string persistenceJson;
            lock (_sync)
            {
                if (_items.Count == 0)
                    return _current;

                int idx = _items.FindIndex(static i => !i.Completed);
                if (idx >= 0)
                    _items[idx] = _items[idx] with { Completed = true };

                var next = _items.FirstOrDefault(static i => !i.Completed);
                var fl = Fl();
                if (next is not null)
                {
                    _statusMessage = string.Format(CultureInfo.InvariantCulture, fl["rfSteppedToFmt"], next.SystemName);
                    if (autoCopy)
                    {
                        _lastCopiedSystem = next.SystemName;
                        toCopy = next.SystemName;
                    }
                }
                else
                {
                    _statusMessage = string.Format(CultureInfo.InvariantCulture, fl["rfRouteCompleteFmt"], _items.Count, _items.Count);
                }

                published = BuildSnapshotLocked(autoCopy, voiceAnnounce);
                _current = published;
                persistenceJson = SerializePersistedStateLocked();
            }

            SavePersistedStateJsonLocked(_persistencePath, persistenceJson);
        }

        PublishSnapshot(published);
        if (!string.IsNullOrWhiteSpace(toCopy))
            PublishClipboardCopy(toCopy);
        return published;
    }

    public RouteFeederSnapshot StepPrevious()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return _current;

        var (autoCopy, voiceAnnounce, _) = GetConfigFlags();
        RouteFeederSnapshot published;
        string? toCopy = null;

        lock (_ioSync)
        {
            string persistenceJson;
            lock (_sync)
            {
                if (_items.Count == 0)
                    return _current;

                int lastCompleted = -1;
                for (int i = _items.Count - 1; i >= 0; i--)
                {
                    if (_items[i].Completed)
                    {
                        lastCompleted = i;
                        break;
                    }
                }

                if (lastCompleted >= 0)
                    _items[lastCompleted] = _items[lastCompleted] with { Completed = false };

                var next = _items.FirstOrDefault(static i => !i.Completed);
                if (next is not null)
                {
                    _statusMessage = string.Format(CultureInfo.InvariantCulture, Fl()["rfRewoundToFmt"], next.SystemName);
                    if (autoCopy)
                    {
                        _lastCopiedSystem = next.SystemName;
                        toCopy = next.SystemName;
                    }
                }

                published = BuildSnapshotLocked(autoCopy, voiceAnnounce);
                _current = published;
                persistenceJson = SerializePersistedStateLocked();
            }

            SavePersistedStateJsonLocked(_persistencePath, persistenceJson);
        }

        PublishSnapshot(published);
        if (!string.IsNullOrWhiteSpace(toCopy))
            PublishClipboardCopy(toCopy);
        return published;
    }

    public (bool Copied, string SystemName) RequestCopyCurrent()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "");

        var (autoCopy, voiceAnnounce, _) = GetConfigFlags();
        RouteFeederSnapshot published;
        string? target;

        lock (_ioSync)
        {
            string persistenceJson;
            lock (_sync)
            {
                var next = _items.FirstOrDefault(static i => !i.Completed) ?? _items.LastOrDefault();
                target = next?.SystemName;
                if (string.IsNullOrWhiteSpace(target))
                    return (false, "");

                _lastCopiedSystem = target;
                _statusMessage = string.Format(CultureInfo.InvariantCulture, Fl()["rfCopiedNextFmt"], target);
                published = BuildSnapshotLocked(autoCopy, voiceAnnounce);
                _current = published;
                persistenceJson = SerializePersistedStateLocked();
            }

            SavePersistedStateJsonLocked(_persistencePath, persistenceJson);
        }

        PublishSnapshot(published);
        PublishClipboardCopy(target!);
        return (true, target!);
    }

    public void ClearRoute()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var (autoCopy, voiceAnnounce, _) = GetConfigFlags();
        RouteFeederSnapshot published;
        lock (_ioSync)
        {
            string persistenceJson;
            lock (_sync)
            {
                _items.Clear();
                _sourceName = "";
                _lastCopiedSystem = "";
                _statusMessage = Fl()["rfNoActiveRoute"];
                published = BuildSnapshotLocked(autoCopy, voiceAnnounce);
                _current = published;
                persistenceJson = SerializePersistedStateLocked();
            }

            SavePersistedStateJsonLocked(_persistencePath, persistenceJson);
        }

        PublishSnapshot(published);
    }

    public void RefreshConfig()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var (autoCopy, voiceAnnounce, _) = GetConfigFlags();
        RouteFeederSnapshot published;
        lock (_sync)
        {
            if (_items.Count == 0)
                _statusMessage = Fl()["rfNoActiveRoute"];
            published = BuildSnapshotLocked(autoCopy, voiceAnnounce);
            _current = published;
        }
        PublishSnapshot(published);
    }

    private (bool Success, string Message, RouteFeederSnapshot Snapshot) LoadItemsCore(
        List<RouteFeederItem> parsed,
        string sourceName)
    {
        var (autoCopy, voiceAnnounce, _) = GetConfigFlags();
        string liveSystem = _fileWatcher.State.CurrentSystem;
        bool hasLiveSystem = !string.IsNullOrWhiteSpace(liveSystem) && liveSystem != "---";

        RouteFeederSnapshot published;
        string? toCopy = null;

        lock (_ioSync)
        {
            string persistenceJson;
            lock (_sync)
            {
                _items.Clear();
                _items.AddRange(parsed);
                _sourceName = sourceName;
                _lastCopiedSystem = "";
                _statusMessage = string.Format(CultureInfo.InvariantCulture, Fl()["rfLoadedWaypointsFmt"], _items.Count, sourceName);

                if (hasLiveSystem)
                {
                    string cleanLive = liveSystem.Trim();
                    int matchedIdx = -1;
                    for (int i = 0; i < _items.Count; i++)
                    {
                        if (string.Equals(_items[i].SystemName, cleanLive, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedIdx = i;
                            break;
                        }
                    }

                    bool advanced = false;
                    if (matchedIdx >= 0)
                    {
                        for (int i = 0; i <= matchedIdx; i++)
                        {
                            if (!_items[i].Completed)
                            {
                                _items[i] = _items[i] with { Completed = true };
                                advanced = true;
                            }
                        }
                    }

                    var next = _items.FirstOrDefault(static item => !item.Completed);
                    var fl = Fl();
                    if (next is not null && autoCopy)
                    {
                        _lastCopiedSystem = next.SystemName;
                        toCopy = next.SystemName;
                        _statusMessage = string.Format(CultureInfo.InvariantCulture, fl["rfNextHopCopiedFmt"], next.SystemName);
                    }
                    else if (next is null && advanced)
                    {
                        _statusMessage = string.Format(CultureInfo.InvariantCulture, fl["rfRouteCompleteFmt"], _items.Count, _items.Count);
                    }
                }
                else if (autoCopy)
                {
                    var next = _items.FirstOrDefault(static i => !i.Completed) ?? _items.LastOrDefault();
                    if (next is not null && !string.IsNullOrWhiteSpace(next.SystemName))
                    {
                        _lastCopiedSystem = next.SystemName;
                        toCopy = next.SystemName;
                        _statusMessage = string.Format(CultureInfo.InvariantCulture, Fl()["rfCopiedNextFmt"], next.SystemName);
                    }
                }

                published = BuildSnapshotLocked(autoCopy, voiceAnnounce);
                _current = published;
                persistenceJson = SerializePersistedStateLocked();
            }

            SavePersistedStateJsonLocked(_persistencePath, persistenceJson);
        }

        PublishSnapshot(published);
        if (!string.IsNullOrWhiteSpace(toCopy))
            PublishClipboardCopy(toCopy);

        return (true, published.StatusMessage, published);
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (ev.IsHistorical ||
            ev.IsReplay ||
            _fileWatcher.IsReplayMode ||
            Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (!string.Equals(ev.EventType, "FSDJump", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ev.EventType, "CarrierJump", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ev.EventType, "Location", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string? sys = JsonElementExtensions.GetStr(ev.Data, "StarSystem");
        if (!string.IsNullOrWhiteSpace(sys))
        {
            bool allowVoice = string.Equals(ev.EventType, "FSDJump", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(ev.EventType, "CarrierJump", StringComparison.OrdinalIgnoreCase);
            AdvanceForSystem(sys, allowVoice: allowVoice);
        }
    }

    private RouteFeederSnapshot BuildSnapshotLocked(bool autoCopy, bool voiceAnnounce)
    {
        int total = _items.Count;
        int completed = _items.Count(static i => i.Completed);
        int remaining = total - completed;
        int nextIdx = _items.FindIndex(static i => !i.Completed);
        var nextItem = nextIdx >= 0 ? _items[nextIdx] : null;

        return new RouteFeederSnapshot(
            _sourceName,
            autoCopy,
            voiceAnnounce,
            total,
            completed,
            remaining,
            nextIdx >= 0 ? nextIdx + 1 : total,
            nextItem?.SystemName ?? "",
            nextItem?.Details ?? "",
            _lastCopiedSystem,
            string.IsNullOrWhiteSpace(_statusMessage) ? Fl()["routeFeederNoActiveRouteMsg"] : _statusMessage,
            _items.ToArray());
    }

    private (bool AutoCopy, bool VoiceAnnounce, bool HideTtsLocation) GetConfigFlags()
    {
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            var privacy = StreamerPrivacyService.CaptureSettings(cfg);
            bool hideTts = StreamerPrivacyService.ShouldRedact(privacy, "tts") && privacy.HideLocation;
            return (cfg.RouteFeederAutoCopy, cfg.RouteFeederVoiceAnnounce, hideTts);
        }
    }

    private void LoadPersistedState()
    {
        var (autoCopy, voiceAnnounce, _) = GetConfigFlags();
        RouteFeederPersistenceDto? dto;
        lock (_ioSync)
            dto = ReadPersistedDtoFromPath(_persistencePath);

        if (dto is null)
        {
            lock (_sync)
                _current = BuildSnapshotLocked(autoCopy, voiceAnnounce);
            return;
        }

        lock (_sync)
            ApplyLoadedDtoLocked(dto, autoCopy, voiceAnnounce);
    }

    private static RouteFeederPersistenceDto? ReadPersistedDtoFromPath(string path)
    {
        if (!File.Exists(path))
            return null;
        if (JournalEventHelpers.HasReparsePointInPath(path))
        {
            AppDiagnosticsLogger.Warn("RouteFeeder", $"Refusing to read reparse-point persisted route '{path}'.");
            return null;
        }
        try
        {
            var fi = new FileInfo(path);
            if (fi.Length > MaxPersistedBytes)
            {
                AppDiagnosticsLogger.Warn("RouteFeeder", $"Skipping oversized persisted route ({fi.Length} bytes).");
                return null;
            }
            string json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize(json, CoreJsonContext.Default.RouteFeederPersistenceDto);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("RouteFeeder", $"Failed to load persisted route: {ex.Message}");
            return null;
        }
    }

    private void ApplyLoadedDtoLocked(RouteFeederPersistenceDto dto, bool autoCopy, bool voiceAnnounce)
    {
        _sourceName = dto.SourceName ?? "";
        _lastCopiedSystem = dto.LastCopiedSystem ?? "";
        _items.Clear();
        if (dto.Items is not null)
        {
            foreach (var row in dto.Items)
            {
                if (_items.Count >= MaxRouteWaypoints)
                    break;
                if (row is null || string.IsNullOrWhiteSpace(row.SystemName))
                    continue;

                double? x = row.X is double xv && double.IsFinite(xv) ? xv : null;
                double? y = row.Y is double yv && double.IsFinite(yv) ? yv : null;
                double? z = row.Z is double zv && double.IsFinite(zv) ? zv : null;
                _items.Add(new RouteFeederItem(
                    row.Index > 0 ? row.Index : _items.Count + 1,
                    row.SystemName.Trim(),
                    double.IsFinite(row.DistanceLy) && row.DistanceLy > 0 ? row.DistanceLy : 0,
                    row.Details ?? "",
                    row.Completed,
                    row.TargetBodies ?? "",
                    row.IsNeutron,
                    x,
                    y,
                    z,
                    row.StarClass));
            }
        }
        _statusMessage = _items.Count > 0
            ? string.Format(CultureInfo.InvariantCulture, Fl()["routeFeederRestoredFmt"], _items.Count, _items.Count(static x => !x.Completed))
            : Fl()["routeFeederNoActiveRouteMsg"];
        _current = BuildSnapshotLocked(autoCopy, voiceAnnounce);
    }

    private string SerializePersistedStateLocked()
    {
        var dto = new RouteFeederPersistenceDto
        {
            SourceName = _sourceName,
            LastCopiedSystem = _lastCopiedSystem,
            Items = _items.Select(static i => new RouteFeederItemDto
            {
                Index = i.Index,
                SystemName = i.SystemName,
                DistanceLy = i.DistanceLy,
                Details = i.Details,
                Completed = i.Completed,
                TargetBodies = i.TargetBodies,
                IsNeutron = i.IsNeutron,
                X = i.X,
                Y = i.Y,
                Z = i.Z,
                StarClass = i.StarClass
            }).ToList()
        };

        return JsonSerializer.Serialize(dto, CoreJsonContext.Default.RouteFeederPersistenceDto);
    }

    private static void SavePersistedStateJsonLocked(string persistencePath, string json)
    {
        try
        {
            if (JournalEventHelpers.HasReparsePointInPath(persistencePath))
            {
                AppDiagnosticsLogger.Warn("RouteFeeder", $"Refusing to write reparse-point route file '{persistencePath}'.");
                return;
            }
            JournalEventHelpers.AtomicWriteUtf8File(persistencePath, json);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("RouteFeeder", $"Failed to save route state: {ex.Message}");
        }
    }

    private void PublishSnapshot(RouteFeederSnapshot snap)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(SnapshotUpdated))
        {
            try { handler(snap); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("RouteFeeder", $"SnapshotUpdated subscriber failed: {ex.Message}"); }
        }
    }

    private void PublishClipboardCopy(string sys)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(ClipboardCopyRequested))
        {
            try { handler(sys); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("RouteFeeder", $"ClipboardCopyRequested subscriber failed: {ex.Message}"); }
        }
    }

    private void PublishVoiceAnnouncement(string text)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(VoiceAnnouncementRequested))
        {
            try { handler(text); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("RouteFeeder", $"VoiceAnnouncementRequested subscriber failed: {ex.Message}"); }
        }
    }

    private static double ParseDistanceLy(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return 0;

        string s = raw.Trim();
        if (s.EndsWith("ly", StringComparison.OrdinalIgnoreCase))
            s = s[..^2].Trim();
        int lastComma = s.LastIndexOf(',');
        int lastDot = s.LastIndexOf('.');
        if (lastComma >= 0 && lastDot >= 0)
        {
            s = lastComma > lastDot
                ? s.Replace(".", "", StringComparison.Ordinal).Replace(',', '.')
                : s.Replace(",", "", StringComparison.Ordinal);
        }
        else if (lastComma >= 0)
        {
            s = ThousandsCommaIntRegex().IsMatch(s)
                ? s.Replace(",", "", StringComparison.Ordinal)
                : s.Replace(',', '.');
        }

        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double dist) &&
               double.IsFinite(dist) &&
               dist > 0
            ? dist
            : 0;
    }

    private static char DetectDelimiter(string headerLine)
    {
        if (headerLine.Contains('\t', StringComparison.Ordinal))
            return '\t';
        int semis = 0, commas = 0;
        bool inQuotes = false;
        foreach (char c in headerLine)
        {
            if (c == '"') inQuotes = !inQuotes;
            else if (!inQuotes)
            {
                if (c == ';') semis++;
                else if (c == ',') commas++;
            }
        }
        return semis > commas ? ';' : ',';
    }

    private static List<string> ParseDelimitedRow(string line, char delimiter)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (c == delimiter && !inQuotes)
            {
                result.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        result.Add(current.ToString());
        return result;
    }

    private static int FindColumnIndex(List<string> headers, params string[] candidates)
    {
        foreach (string c in candidates)
        {
            for (int i = 0; i < headers.Count; i++)
            {
                ReadOnlySpan<char> h = headers[i].AsSpan().Trim().TrimStart('\uFEFF').Trim('"').Trim();
                if (h.Equals(c, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }
        return -1;
    }

    private static string CleanPlainRouteLine(string rawLine)
    {
        string s = rawLine.Trim().Trim('\uFEFF', '"', '\'');
        if (s.StartsWith("- ", StringComparison.Ordinal) ||
            s.StartsWith("* ", StringComparison.Ordinal) ||
            s.StartsWith("• ", StringComparison.Ordinal))
        {
            s = s[2..].Trim();
        }

        // Strip leading "1. ", "12) ", "12 - "
        int pos = 0;
        while (pos < s.Length && char.IsDigit(s[pos]))
            pos++;
        if (pos > 0 && pos < s.Length && (s[pos] == '.' || s[pos] == ')'))
            s = s[(pos + 1)..].Trim();

        // If tab or arrow or pipe annotated ("Colonia -> Tir"), take first segment before metadata separators
        int arrow = s.IndexOf("->", StringComparison.Ordinal);
        if (arrow > 0)
            s = s[..arrow].Trim();
        int tab = s.IndexOf('\t');
        if (tab > 0)
            s = s[..tab].Trim();

        return s;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        lock (_ioSync) { }
    }
}
