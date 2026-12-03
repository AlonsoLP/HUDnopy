// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/Telemetry/EliteFileWatcherService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Core Elite Dangerous directory watcher, process detector, and live state publisher.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Core Elite Dangerous directory watcher, process detector, and live state publisher.
/// </summary>
public partial class EliteFileWatcherService : IDisposable
{
    private readonly ConfigService _configService;
    private readonly GameEventHub _gameEvents;
    private readonly InputSimulatorService _inputSimulator;
    private readonly Lock _refreshLock = new();
    private readonly TelemetryStateEngine _engine;

    private FileSystemWatcher? _watcher;
    private readonly PeriodicTimer _pollTimer;
    private readonly CancellationTokenSource _pollCts = new();
    private string _currentJournalFile = "";
    private long _lastJournalPosition;
    private readonly Dictionary<string, (long Length, long LastWriteUtcTicks)> _snapshotFileStamps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Length, long LastWriteUtcTicks)> _pendingSnapshotStamps = new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _unhandledLock = new();
    private readonly Dictionary<string, UnhandledGameMessageItem> _unhandledGrouped = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<UnhandledGameMessageItem> _unhandledHistory = new();
    private readonly HashSet<string> _recordedUnhandledKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _recordedUnhandledKeyOrder = new();
    private const int MaxRecordedUnhandledKeys = 2000;
    private readonly Dictionary<string, (long Length, long LastWriteUtcTicks)> _unhandledFileStamps = new(StringComparer.OrdinalIgnoreCase);

    private bool _unhandledBatchDirty;
    private bool _hasCompletedInitialJournalLoad;
    private DateTime? _processMissingSinceUtc;
    private ShipState _publishedState = new();
    private int _watcherRefreshPending;
    private int _watcherRefreshRequested;
    private string _watchedJournalFolder = "";
    private static int? _cachedGameProcessId;
    private static long _lastProcessScanTick;
    private static readonly HttpClient EdsmShipyardHttp = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(10));
    private string _lastEdsmShipyardLookupKey = "";
    private DateTime _lastHeartbeatPublishUtc = DateTime.MinValue;
    private volatile bool _disposed;
    private bool _hasAttemptedIdleCarrierRestore;

    public ShipState State => Volatile.Read(ref _publishedState);
    public string UnhandledEventsFilePath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "unhandled_events.jsonl");
    public event Action<ShipState>? StateUpdated;
    public event Action? UnhandledMessagesUpdated;
    public event Action<string, JsonElement>? SnapshotFileUpdated;

    public EliteFileWatcherService(
        ConfigService configService,
        InputSimulatorService inputSimulator,
        GameEventHub gameEvents)
    {
        _configService = configService;
        _inputSimulator = inputSimulator;
        _gameEvents = gameEvents;
        _engine = new TelemetryStateEngine(
            configService,
            new TelemetryEngineCallbacks
            {
                SyncPublishedSnapshot = snapshot => Volatile.Write(ref _publishedState, snapshot),
                PublishJournalEvent = gameEvent => _gameEvents.Publish(gameEvent),
                PublishSnapshotFileUpdated = (name, root) => SnapshotFileUpdated?.Invoke(name, root),
                RecordUnhandledMessage = RecordUnhandledMessage,
                ClearSnapshotFileStamps = () => _snapshotFileStamps.Clear()
            });

        _configService.ConfigChanged += OnConfigChanged;
        _inputSimulator.CommandExecuted += OnCommandExecuted;

        LoadUnhandledEventsFromFile();
        if (_configService.Current.CaptureUnhandledEvents)
            ScanCurrentFolderForUnhandledMessages(notify: false);

        _pollTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(1200));

        InitializeWatcher();
        RefreshState(forcePublish: true);
        _ = RunPollLoopAsync();
    }

    private async Task RunPollLoopAsync()
    {
        try
        {
            while (await _pollTimer.WaitForNextTickAsync(_pollCts.Token))
            {
                try
                {
                    RefreshState(forcePublish: false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppDiagnosticsLogger.Warn("FileWatcher", $"Poll loop iteration failed: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown
        }
        catch (ObjectDisposedException)
        {
            // Clean shutdown
        }
        finally
        {
            try { _pollCts.Dispose(); } catch { }
        }
    }

    private void OnConfigChanged(AppConfig cfg)
    {
        bool purged = false;
        lock (_refreshLock)
        {
            if (!string.Equals(_watchedJournalFolder, cfg.JournalFolderPath, StringComparison.OrdinalIgnoreCase))
            {
                _currentJournalFile = "";
                _lastJournalPosition = 0;
                _hasCompletedInitialJournalLoad = false;
                _processMissingSinceUtc = null;
                _snapshotFileStamps.Clear();
                _engine.ResetOnFolderChanged();
            }
            InitializeWatcher();
            if (_engine.HasMaterialsInventory)
                _engine.HasMaterialsChanged = true;
            purged = PurgeDisabledExternalDataLocked(cfg);
        }
        RefreshState(forcePublish: purged);
    }

    /// <summary>
    /// Removes external API data from ShipState whenever its integration toggle is disabled,
    /// while preserving 100% of local in-game Journal telemetry.
    /// </summary>
    internal bool PurgeDisabledExternalDataLocked(AppConfig cfg) =>
        _engine.PurgeDisabledExternalData(cfg);

    private void InitializeWatcher()
    {
        try
        {
            if (_disposed)
                return;

            _watcher?.Dispose();
            _watcher = null;

            string path = _configService.Current.JournalFolderPath;
            _watchedJournalFolder = path;
            if (!Directory.Exists(path)) return;

            _watcher = new FileSystemWatcher(path)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                Filter = "*.*",
                EnableRaisingEvents = true
            };

            _watcher.Changed += OnFileChanged;
            _watcher.Created += OnFileChanged;
        }
        catch
        {
            // The polling timer will be used as fallback
        }
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e)
    {
        if (_disposed || e.Name == null) return;
        if (IsHandledSnapshotFileName(e.Name) ||
            e.Name.StartsWith("Journal.", StringComparison.OrdinalIgnoreCase) ||
            (_configService.Current.CaptureUnhandledEvents && e.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
        {
            Interlocked.Exchange(ref _watcherRefreshRequested, 1);
            if (Interlocked.Exchange(ref _watcherRefreshPending, 1) == 0)
            {
                _ = Task.Run(async () =>
                {
                    bool exitedCleanly = false;
                    try
                    {
                        while (true)
                        {
                            if (Interlocked.Exchange(ref _watcherRefreshRequested, 0) == 1)
                            {
                                await Task.Delay(40).ConfigureAwait(false);
                                if (_disposed)
                                    break;
                                RefreshState(forcePublish: false);
                                continue;
                            }

                            Interlocked.Exchange(ref _watcherRefreshPending, 0);
                            if (!_disposed &&
                                Volatile.Read(ref _watcherRefreshRequested) == 1 &&
                                Interlocked.Exchange(ref _watcherRefreshPending, 1) == 0)
                            {
                                continue;
                            }

                            exitedCleanly = true;
                            break;
                        }
                    }
                    catch (Exception ex)
                    {
                        AppDiagnosticsLogger.Warn("FileWatcher", $"Error during debounced file refresh: {ex.Message}");
                    }
                    finally
                    {
                        if (!exitedCleanly)
                            Interlocked.Exchange(ref _watcherRefreshPending, 0);
                    }
                });
            }
        }
    }

    internal void RefreshStateForTest()
    {
        lock (_refreshLock)
        {
            _engine.JournalSessionActive = true;
        }
        RefreshState(forcePublish: true);
    }

    public void RefreshState(bool forcePublish = true)
    {
        lock (_refreshLock)
        {
            var cfg = _configService.Current;
            _engine.SyncThemeFromConfig(cfg);

            string folder = cfg.JournalFolderPath;
            long prevJournalPos = _lastJournalPosition;
            string prevJournalFile = _currentJournalFile;
            bool prevGameDetected = _engine.RawState.IsGameDetected;
            bool isGameProcessRunning = IsEliteDangerousProcessRunning();

            if (isGameProcessRunning || _engine.JournalSessionActive == true)
            {
                ReadLatestJournal(folder);
            }
            else if (!_hasCompletedInitialJournalLoad && !_hasAttemptedIdleCarrierRestore && _engine.RawState.Carrier is null)
            {
                _hasAttemptedIdleCarrierRestore = true;
                RestoreCarrierHistoryFromRecentJournals(folder, "");
            }

            if (_lastJournalPosition != prevJournalPos || !string.Equals(_currentJournalFile, prevJournalFile, StringComparison.OrdinalIgnoreCase))
                _engine.StateDirty = true;
            _engine.SyncDeferredMaterialsIfNeeded();

            if (_engine.JournalSessionActive == true)
            {
                if (isGameProcessRunning)
                {
                    _processMissingSinceUtc = null;
                }
                else
                {
                    _processMissingSinceUtc ??= DateTime.UtcNow;
                    if (DateTime.UtcNow - _processMissingSinceUtc.Value >=
                        TimeSpan.FromSeconds(Math.Clamp(cfg.GameProcessExitGraceSeconds, 1, 300)))
                    {
                        _engine.JournalSessionActive = false;
                    }
                }
            }
            else
            {
                _processMissingSinceUtc = null;
            }

            bool isGameSessionActive = _engine.JournalSessionActive == true;
            if (isGameSessionActive)
            {
                _engine.MarkSessionActive();
                ReadStatusJson(Path.Combine(folder, "Status.json"));
                ReadNavRouteJson(Path.Combine(folder, "NavRoute.json"));
                ReadCargoJson(Path.Combine(folder, "Cargo.json"));
                ReadMarketJson(Path.Combine(folder, "Market.json"));
                _engine.SyncMarketColonisationNeeds();
                ReadOutfittingJson(Path.Combine(folder, "Outfitting.json"));
                _engine.RelocalizeModuleNames();
                ReadShipyardJson(Path.Combine(folder, "Shipyard.json"));
                TryEnsureEdsmShipyardFallback();
                ReadModulesInfoJson(Path.Combine(folder, "ModulesInfo.json"));
                ReadBackpackJson(Path.Combine(folder, "Backpack.json"));
                ReadShipLockerJson(Path.Combine(folder, "ShipLocker.json"));
                ReadCarrierMaterialsJson(Path.Combine(folder, "FCMaterials.json"));
                _engine.SyncCurrentSystemNote();
                _engine.SyncSessionStatsToState();
                if (cfg.CaptureUnhandledEvents)
                    ReadUnhandledJsonFiles(folder);
            }
            else
            {
                _engine.ClearSessionActive();
            }

            FlushUnhandledBatchIfNeeded();
            if (_engine.RawState.IsGameDetected != prevGameDetected)
                _engine.StateDirty = true;

            DateTime nowUtc = DateTime.UtcNow;
            bool carrierCountdownActive = _engine.ApplyCarrierExpiryTick(nowUtc);
            bool heartbeatDue = isGameSessionActive && (nowUtc - _lastHeartbeatPublishUtc).TotalSeconds >= 15;

            if (forcePublish || _engine.StateDirty || carrierCountdownActive || heartbeatDue)
            {
                _engine.StateDirty = false;
                _lastHeartbeatPublishUtc = nowUtc;
                _engine.RawState.LastUpdated = nowUtc;
                PublishState();
            }
        }
    }

    private void SyncPublishedStateSnapshot() =>
        Volatile.Write(ref _publishedState, _engine.CreateSnapshot());

    private void PublishState()
    {
        var snapshot = _engine.CreateSnapshot();
        Volatile.Write(ref _publishedState, snapshot);
        StateUpdated?.Invoke(snapshot);
    }

    internal static bool IsEliteProcessName(string processName) =>
        processName.Contains("EliteDangerous", StringComparison.OrdinalIgnoreCase) ||
        (processName.Contains("Elite", StringComparison.OrdinalIgnoreCase) &&
         processName.Contains("Dangerous", StringComparison.OrdinalIgnoreCase));

    private static bool IsEliteDangerousProcessRunning()
    {
        if (_cachedGameProcessId is int cachedPid)
        {
            try
            {
                using var cachedProcess = Process.GetProcessById(cachedPid);
                if (!cachedProcess.HasExited && IsEliteProcessName(cachedProcess.ProcessName))
                    return true;
            }
            catch (ArgumentException)
            {
                // Process has already exited.
            }
            catch (InvalidOperationException)
            {
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return true;
            }

            _cachedGameProcessId = null;
        }
        else
        {
            long now = Environment.TickCount64;
            long lastScan = Volatile.Read(ref _lastProcessScanTick);
            if (lastScan != 0 && now - lastScan < 2000)
                return false;
            Volatile.Write(ref _lastProcessScanTick, now);
        }

        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return true;
        }

        bool processFound = false;
        bool scanIncomplete = false;
        foreach (var process in processes)
        {
            using (process)
            {
                try
                {
                    if (!processFound && IsEliteProcessName(process.ProcessName))
                    {
                        processFound = true;
                        _cachedGameProcessId = process.Id;
                    }
                }
                catch (InvalidOperationException)
                {
                    // Process exited while enumerating.
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    scanIncomplete = true;
                }
            }
        }

        return processFound || scanIncomplete;
    }

    private void OnCommandExecuted(string actionId, string displayName)
    {
        lock (_refreshLock)
        {
            if (!_engine.RawState.IsGameDetected) return;

            _engine.AddCommandExecutedEntry(actionId, displayName);
            PublishState();
        }
    }

    public void ResetSessionStats()
    {
        lock (_refreshLock)
        {
            _engine.ResetSessionStats();
            PublishState();
        }
    }

    public void SyncCurrentSystemNote()
    {
        lock (_refreshLock)
        {
            if (_engine.SyncCurrentSystemNote())
                PublishState();
        }
    }

    public void ApplyCapiEnrichment(Action<ShipState> mutator)
    {
        lock (_refreshLock)
        {
            _engine.ApplyExternalEnrichment(mutator);
            PublishState();
        }
    }

    /// <summary>
    /// Merges Community Goals from an external source (Frontier cAPI or Inara) into ShipState
    /// without duplicating goals or wiping authoritative PlayerContribution data.
    /// </summary>
    public void MergeCommunityGoals(IReadOnlyList<CommunityGoalItem> incoming, bool isAuthoritative)
    {
        lock (_refreshLock)
        {
            _engine.MergeCommunityGoals(incoming, isAuthoritative);
            PublishState();
        }
    }

    private void RecordUnhandledMessage(
        string source,
        string eventType,
        string timestamp,
        string rawJson,
        string? occurrenceKey = null)
    {
        if (string.IsNullOrWhiteSpace(eventType))
            return;

        string normalizedJson = rawJson.Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();
        string ts = string.IsNullOrWhiteSpace(timestamp)
            ? DateTime.Now.ToString("HH:mm:ss")
            : timestamp;

        lock (_unhandledLock)
        {
            if (!string.IsNullOrEmpty(occurrenceKey))
            {
                if (!_recordedUnhandledKeys.Add(occurrenceKey))
                    return;
                _recordedUnhandledKeyOrder.Enqueue(occurrenceKey);
                while (_recordedUnhandledKeyOrder.Count > MaxRecordedUnhandledKeys)
                    _recordedUnhandledKeys.Remove(_recordedUnhandledKeyOrder.Dequeue());
            }

            string groupKey = $"{source}:{eventType}";
            if (_unhandledGrouped.TryGetValue(groupKey, out var existing))
            {
                existing.Count++;
                existing.Timestamp = ts;
                existing.RawJson = normalizedJson;
            }
            else
            {
                _unhandledGrouped[groupKey] = new UnhandledGameMessageItem
                {
                    Timestamp = ts,
                    Source = source,
                    EventType = eventType,
                    Count = 1,
                    RawJson = normalizedJson
                };
            }

            _unhandledHistory.Insert(0, new UnhandledGameMessageItem
            {
                Timestamp = ts,
                Source = source,
                EventType = eventType,
                Count = 1,
                RawJson = normalizedJson
            });
            if (_unhandledHistory.Count > 500)
                _unhandledHistory.RemoveAt(_unhandledHistory.Count - 1);

            _unhandledBatchDirty = true;
        }
    }

    private void FlushUnhandledBatchIfNeeded(bool notify = true)
    {
        bool shouldNotify = false;
        lock (_unhandledLock)
        {
            if (_unhandledBatchDirty)
            {
                _unhandledBatchDirty = false;
                shouldNotify = true;
                if (_configService.Current.WriteUnhandledEventsToFile)
                    SaveUnhandledEventsToFileCore();
            }
        }

        if (notify && shouldNotify)
            UnhandledMessagesUpdated?.Invoke();
    }

    private void ReadUnhandledJsonFiles(string folder)
    {
        try
        {
            if (!Directory.Exists(folder))
                return;

            foreach (var info in new DirectoryInfo(folder).EnumerateFiles("*.json"))
            {
                if (IsHandledSnapshotFileName(info.Name))
                    continue;

                lock (_unhandledLock)
                {
                    if (_unhandledFileStamps.TryGetValue(info.FullName, out var stamp) &&
                        stamp.Length == info.Length &&
                        stamp.LastWriteUtcTicks == info.LastWriteTimeUtc.Ticks)
                    {
                        continue;
                    }
                }

                try
                {
                    using var fs = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var reader = new StreamReader(fs, Encoding.UTF8);
                    string rawContent = reader.ReadToEnd();
                    if (string.IsNullOrWhiteSpace(rawContent))
                        continue;

                    using var doc = JsonDocument.Parse(rawContent);
                    var root = doc.RootElement;
                    string evt = TelemetryStateEngine.ReadJsonString(root, "event", Path.GetFileNameWithoutExtension(info.Name));
                    string ts = TelemetryStateEngine.ReadJsonTimestamp(root, "timestamp")?.ToLocalTime().ToString("HH:mm:ss")
                        ?? info.LastWriteTime.ToString("HH:mm:ss");

                    using var compactStream = new MemoryStream();
                    using (var writer = new Utf8JsonWriter(compactStream))
                    {
                        root.WriteTo(writer);
                    }
                    string compactJson = Encoding.UTF8.GetString(compactStream.ToArray());

                    lock (_unhandledLock)
                    {
                        _unhandledFileStamps[info.FullName] = (info.Length, info.LastWriteTimeUtc.Ticks);
                    }
                    RecordUnhandledMessage(
                        info.Name,
                        evt,
                        ts,
                        compactJson,
                        $"File:{info.Name}:{info.LastWriteTimeUtc.Ticks}:{info.Length}");
                }
                catch
                {
                    // Ignore partial or concurrently written files
                }
            }
        }
        catch
        {
            // Ignore directory access errors
        }
    }

    public int ScanCurrentFolderForUnhandledMessages(bool notify = true)
    {
        string folder = _configService.Current.JournalFolderPath;
        try
        {
            if (Directory.Exists(folder))
            {
                var latestJournal = new DirectoryInfo(folder).EnumerateFiles("Journal.*.log")
                    .OrderByDescending(static info => info.LastWriteTimeUtc)
                    .ThenByDescending(static info => info.Name, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();

                if (latestJournal != null)
                {
                    string journalFileName = latestJournal.Name;
                    using var fs = new FileStream(latestJournal.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    foreach (var (line, endPosition) in ReadCompleteJournalLines(fs))
                    {
                        if (string.IsNullOrWhiteSpace(line))
                            continue;
                        try
                        {
                            using var doc = JsonDocument.Parse(line);
                            var root = doc.RootElement;
                            if (!root.TryGetProperty("event", out var evtProp))
                                continue;
                            string evt = evtProp.GetString() ?? "";
                            if (IsJournalEventHandled(evt, root))
                                continue;
                            string ts = TelemetryStateEngine.ReadJsonTimestamp(root, "timestamp")?.ToLocalTime().ToString("HH:mm:ss")
                                ?? latestJournal.LastWriteTime.ToString("HH:mm:ss");
                            RecordUnhandledMessage("Journal", evt, ts, line, $"Journal:{journalFileName}:{endPosition}");
                        }
                        catch
                        {
                            // Ignore malformed line
                        }
                    }
                }

                ReadUnhandledJsonFiles(folder);
            }
        }
        catch
        {
            // Ignore concurrent read errors
        }

        FlushUnhandledBatchIfNeeded(notify);
        lock (_unhandledLock)
        {
            return _unhandledGrouped.Count;
        }
    }

    public (IReadOnlyList<UnhandledGameMessageItem> Items, int DistinctCount, int TotalCount) GetUnhandledMessagesSnapshot(bool grouped)
    {
        lock (_unhandledLock)
        {
            int distinctCount = _unhandledGrouped.Count;
            int totalCount = _unhandledGrouped.Values.Sum(static item => item.Count);
            List<UnhandledGameMessageItem> items = grouped
                ? _unhandledGrouped.Values
                    .OrderByDescending(static item => item.Count)
                    .ThenBy(static item => item.Source, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(static item => item.EventType, StringComparer.CurrentCultureIgnoreCase)
                    .Select(static item => item.Snapshot())
                    .ToList()
                : _unhandledHistory
                    .Select(static item => item.Snapshot())
                    .ToList();
            return (items, distinctCount, totalCount);
        }
    }

    public void ClearUnhandledMessages()
    {
        lock (_unhandledLock)
        {
            _unhandledGrouped.Clear();
            _unhandledHistory.Clear();
            _recordedUnhandledKeys.Clear();
            _recordedUnhandledKeyOrder.Clear();
            _unhandledFileStamps.Clear();
            _unhandledBatchDirty = false;
            try
            {
                if (File.Exists(UnhandledEventsFilePath))
                    File.Delete(UnhandledEventsFilePath);
            }
            catch
            {
                // Ignore disk deletion error
            }
        }

        UnhandledMessagesUpdated?.Invoke();
    }

    public void SaveUnhandledEventsToFile()
    {
        lock (_unhandledLock)
        {
            SaveUnhandledEventsToFileCore();
        }
    }

    private void SaveUnhandledEventsToFileCore()
    {
        try
        {
            var lines = _unhandledGrouped.Values
                .OrderBy(static item => item.Source, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static item => item.EventType, StringComparer.OrdinalIgnoreCase)
                .Select(static item => JsonSerializer.Serialize(item));
            File.WriteAllLines(UnhandledEventsFilePath, lines, Encoding.UTF8);
        }
        catch
        {
            // Ignore disk write errors
        }
    }

    private void LoadUnhandledEventsFromFile()
    {
        try
        {
            if (!File.Exists(UnhandledEventsFilePath))
                return;

            lock (_unhandledLock)
            {
                foreach (string line in File.ReadLines(UnhandledEventsFilePath, Encoding.UTF8))
                {
                    if (string.IsNullOrWhiteSpace(line))
                        continue;
                    try
                    {
                        var item = JsonSerializer.Deserialize<UnhandledGameMessageItem>(line);
                        if (item == null || string.IsNullOrWhiteSpace(item.EventType))
                            continue;
                        string source = string.IsNullOrWhiteSpace(item.Source) ? "Journal" : item.Source;
                        item.Source = source;
                        item.Count = Math.Max(1, item.Count);
                        _unhandledGrouped[$"{source}:{item.EventType}"] = item;
                        if (_unhandledHistory.Count < 500)
                            _unhandledHistory.Add(item.Snapshot());
                    }
                    catch
                    {
                        // Ignore invalid line
                    }
                }
            }
        }
        catch
        {
            // Ignore initial read errors
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _configService.ConfigChanged -= OnConfigChanged;
        _inputSimulator.CommandExecuted -= OnCommandExecuted;
        try { _pollCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _pollTimer.Dispose(); } catch { }
        lock (_refreshLock)
        {
            try { _watcher?.Dispose(); } catch { }
            _watcher = null;
        }
    }
}
