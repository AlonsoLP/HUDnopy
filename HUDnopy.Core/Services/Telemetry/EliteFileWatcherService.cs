// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Telemetry/EliteFileWatcherService.cs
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
    private readonly CancellationToken _pollLifetimeToken;
    private int _started;
    private string _currentJournalFile = "";
    private long _lastJournalPosition;
    private readonly Dictionary<string, (long Length, long LastWriteUtcTicks)> _snapshotFileStamps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Length, long LastWriteUtcTicks)> _pendingSnapshotStamps = new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _unhandledLock = new();
    private readonly Dictionary<string, UnhandledGameMessageItem> _unhandledGrouped = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<UnhandledGameMessageItem> _unhandledHistory = new();
    private readonly HashSet<string> _recordedUnhandledKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _recordedUnhandledKeyOrder = new();
    private const int MaxRecordedUnhandledKeys = 2000;
    private const long MaxUnhandledJsonFileBytes = 2 * 1024 * 1024;
    private readonly Dictionary<string, (long Length, long LastWriteUtcTicks)> _unhandledFileStamps = new(StringComparer.OrdinalIgnoreCase);

    [Flags]
    private enum WatcherDirtyFlags
    {
        None = 0,
        Status = 1,
        Journal = 2,
        Snapshots = 4,
        Unhandled = 8,
        All = Status | Journal | Snapshots | Unhandled
    }

    private sealed class PendingDispatchBatch
    {
        public ShipState? StateToPublish { get; set; }
        public List<GameJournalEvent>? JournalEvents { get; set; }
        public List<(string Name, JsonElement Root)>? SnapshotUpdates { get; set; }
        public List<string>? UnhandledLinesToWrite { get; set; }
        public bool NotifyUnhandled { get; set; }
        public List<(string Kind, string RawJson)>? RawCaptures { get; set; }
    }

    private bool _unhandledBatchDirty;
    private bool _loadedUnhandledFromDisk;
    private bool _hasCompletedInitialJournalLoad;
    private int _tailDrainRetryCount;
    private string _carrierHistoryRestoredFolder = "";
    private string _carrierHistoryRestoredFid = "";
    private string _cachedPathsFolder = "";
    private string _statusJsonPath = "";
    private string _navRouteJsonPath = "";
    private string _cargoJsonPath = "";
    private string _marketJsonPath = "";
    private string _outfittingJsonPath = "";
    private string _shipyardJsonPath = "";
    private string _modulesInfoJsonPath = "";
    private string _backpackJsonPath = "";
    private string _shipLockerJsonPath = "";
    private string _carrierMaterialsJsonPath = "";
    private int _journalDirectoryRescanNeeded = 1;
    private long _lastJournalDirScanTick;
    private DateTime _sessionStartUtc = DateTime.MinValue;
    private DateTime? _processMissingSinceUtc;
    private ShipState _publishedState = new();
    private PendingDispatchBatch? _activeBatch;
    private int _watcherRefreshPending;
    private int _pendingDirtyFlags;
    private string _watchedJournalFolder = "";
    private int _cachedGameProcessId;
    private long _lastProcessCheckTick;
    private long _lastProcessScanTick;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly HttpClient EdsmShipyardHttp = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(10), allowAutoRedirect: false);
    private string _lastEdsmShipyardLookupKey = "";
    private DateTime _lastHeartbeatPublishUtc = DateTime.MinValue;
    private int _isReplayMode;
    private int _disposed;
    private bool _hasAttemptedIdleCarrierRestore;

    public bool IsReplayMode => Volatile.Read(ref _isReplayMode) != 0;
    public ShipState State => Volatile.Read(ref _publishedState);
    public string UnhandledEventsFilePath => Path.Combine(HttpClientHeaderDefaults.LocalDataDirectory, "unhandled_events.jsonl");
    public event Action<ShipState>? StateUpdated;
    public event Action? UnhandledMessagesUpdated;
    public event Action<string, JsonElement>? SnapshotFileUpdated;
    public event Action<string, string>? RawSnapshotCaptured;

    public EliteFileWatcherService(
        ConfigService configService,
        InputSimulatorService inputSimulator,
        GameEventHub gameEvents,
        bool autoStart = true)
    {
        _configService = configService;
        _inputSimulator = inputSimulator;
        _gameEvents = gameEvents;
        _watchedJournalFolder = ReadConfig(static c => c.JournalFolderPath ?? "");
        _pollLifetimeToken = _pollCts.Token;
        _engine = new TelemetryStateEngine(
            configService,
            new TelemetryEngineCallbacks
            {
                SyncPublishedSnapshot = snapshot =>
                {
                    if (_activeBatch is null)
                        Volatile.Write(ref _publishedState, snapshot);
                },
                PublishJournalEvent = gameEvent =>
                {
                    if (_activeBatch is { } batch)
                    {
                        (batch.JournalEvents ??= new List<GameJournalEvent>()).Add(gameEvent);
                    }
                    else
                    {
                        _gameEvents.Publish(gameEvent);
                    }
                },
                PublishSnapshotFileUpdated = (name, root) =>
                {
                    if (_activeBatch is { } batch)
                    {
                        (batch.SnapshotUpdates ??= new List<(string, JsonElement)>()).Add((name, root));
                    }
                    else
                    {
                        InvokeSnapshotFileUpdated(name, root);
                    }
                },
                RecordUnhandledMessage = RecordUnhandledMessage,
                ClearSnapshotFileStamps = () =>
                {
                    _snapshotFileStamps.Clear();
                    _pendingSnapshotStamps.Clear();
                    _sessionStartUtc = DateTime.UtcNow;
                }
            });

        _configService.ConfigChanged += OnConfigChanged;
        _inputSimulator.CommandExecuted += OnCommandExecuted;

        LoadUnhandledEventsFromFile();

        _pollTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(1200));

        if (autoStart)
            Start();
    }

    /// <summary>
    /// Starts the directory watcher, runs the initial state scan/startup replay, and begins periodic polling.
    /// </summary>
    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _started, 1) != 0)
            return;

        lock (_refreshLock)
        {
            InitializeWatcher();
        }
        RefreshState(forcePublish: true);
        _ = Task.Run(RunPollLoopAsync);
    }

    private async Task RunPollLoopAsync()
    {
        try
        {
            while (await _pollTimer.WaitForNextTickAsync(_pollLifetimeToken).ConfigureAwait(false))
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
            // Disposed during shutdown
        }
    }

    private void OnConfigChanged(AppConfig cfg)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        bool purged = false;
        lock (_refreshLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            bool folderChanged = !string.Equals(_watchedJournalFolder, cfg.JournalFolderPath, pathComparison);
            if (folderChanged)
            {
                _currentJournalFile = "";
                _lastJournalPosition = 0;
                _hasCompletedInitialJournalLoad = false;
                _tailDrainRetryCount = 0;
                _carrierHistoryRestoredFolder = "";
                _carrierHistoryRestoredFid = "";
                _cachedPathsFolder = "";
                _lastJournalDirScanTick = 0;
                Volatile.Write(ref _journalDirectoryRescanNeeded, 1);
                _sessionStartUtc = DateTime.MinValue;
                _processMissingSinceUtc = null;
                _hasAttemptedIdleCarrierRestore = false;
                _lastEdsmShipyardLookupKey = "";
                _snapshotFileStamps.Clear();
                _pendingSnapshotStamps.Clear();
                lock (_unhandledLock)
                    _unhandledFileStamps.Clear();
                _engine.ResetOnFolderChanged();
                InitializeWatcher();
            }
            else if (_watcher is null)
            {
                InitializeWatcher();
            }

            _engine.InvalidateSystemNote();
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
    private bool PurgeDisabledExternalDataLocked(AppConfig cfg) =>
        _engine.PurgeDisabledExternalData(cfg);

    private T ReadConfig<T>(Func<AppConfig, T> selector)
    {
        lock (ConfigService.StateSyncRoot)
            return selector(_configService.Current);
    }

    private void InitializeWatcher()
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            if (_watcher is not null)
            {
                _watcher.Changed -= OnFileChanged;
                _watcher.Created -= OnFileChanged;
                _watcher.Error -= OnWatcherError;
                _watcher.Dispose();
                _watcher = null;
            }

            string path = ReadConfig(static c => c.JournalFolderPath);
            _watchedJournalFolder = path;
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path) || JournalEventHelpers.HasReparsePointInPath(path)) return;

            var watcher = new FileSystemWatcher(path)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                Filter = "*.*"
            };
            watcher.Changed += OnFileChanged;
            watcher.Created += OnFileChanged;
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
        }
        catch
        {
            // The polling timer will be used as fallback
        }
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            string message = e.GetException()?.Message ?? "unknown error";
            AppDiagnosticsLogger.Warn("FileWatcher", $"FileSystemWatcher error (scheduling full rescan): {message}");
            Volatile.Write(ref _journalDirectoryRescanNeeded, 1);
            ScheduleDirtyRefresh(WatcherDirtyFlags.All);
        }
        catch (ObjectDisposedException)
        {
            // Normal shutdown race.
        }
        catch (Exception ex) when (!AppDiagnosticsLogger.IsCorruptedStateException(ex))
        {
            AppDiagnosticsLogger.Warn("FileWatcher", $"FileSystemWatcher callback failed: {ex.Message}");
        }
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e)
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || e.Name == null)
                return;

            WatcherDirtyFlags flags = WatcherDirtyFlags.None;
            if (e.Name.Equals("Status.json", StringComparison.OrdinalIgnoreCase))
                flags = WatcherDirtyFlags.Status;
            else if (e.Name.StartsWith("Journal.", StringComparison.OrdinalIgnoreCase))
            {
                flags = WatcherDirtyFlags.Journal;
                if (!string.Equals(e.FullPath, _currentJournalFile, StringComparison.OrdinalIgnoreCase))
                    Volatile.Write(ref _journalDirectoryRescanNeeded, 1);
            }
            else if (IsHandledSnapshotFileName(e.Name))
                flags = WatcherDirtyFlags.Snapshots;
            else if (ReadConfig(static c => c.CaptureUnhandledEvents) && e.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                flags = WatcherDirtyFlags.Unhandled;

            if (flags == WatcherDirtyFlags.None)
                return;

            ScheduleDirtyRefresh(flags);
        }
        catch (ObjectDisposedException)
        {
            // Normal shutdown race.
        }
        catch (Exception ex) when (!AppDiagnosticsLogger.IsCorruptedStateException(ex))
        {
            AppDiagnosticsLogger.Warn("FileWatcher", $"FileSystemWatcher callback failed: {ex.Message}");
        }
    }

    private void ScheduleDirtyRefresh(WatcherDirtyFlags flags)
    {
        Interlocked.Or(ref _pendingDirtyFlags, (int)flags);
        if (Interlocked.Exchange(ref _watcherRefreshPending, 1) == 0)
        {
            _ = Task.Run(async () =>
            {
                bool exitedCleanly = false;
                try
                {
                    while (true)
                    {
                        var pending = (WatcherDirtyFlags)Interlocked.Exchange(ref _pendingDirtyFlags, 0);
                        if (pending != WatcherDirtyFlags.None)
                        {
                            await Task.Delay(40).ConfigureAwait(false);
                            if (Volatile.Read(ref _disposed) != 0)
                                break;
                            pending |= (WatcherDirtyFlags)Interlocked.Exchange(ref _pendingDirtyFlags, 0);
                            RefreshStateCore(forcePublish: false, pending);
                            continue;
                        }

                        Interlocked.Exchange(ref _watcherRefreshPending, 0);
                        if (Volatile.Read(ref _disposed) == 0 &&
                            Volatile.Read(ref _pendingDirtyFlags) != 0 &&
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

    internal void RefreshStateForTest()
    {
        lock (_refreshLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            _engine.JournalSessionActive = true;
        }
        RefreshState(forcePublish: true);
    }

    public void RefreshState(bool forcePublish = true) =>
        RefreshStateCore(forcePublish, WatcherDirtyFlags.All);

    private void RefreshStateCore(bool forcePublish, WatcherDirtyFlags dirtyFlags)
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _isReplayMode) != 0)
            return;

        PendingDispatchBatch? dispatch = null;
        lock (_refreshLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _isReplayMode) != 0)
                return;

            var batch = new PendingDispatchBatch();
            _activeBatch = batch;
            try
            {
                var (folder, activeConfigFid, accentHex, secondaryHex, exitGraceSec, captureUnhandled) = ReadConfig(static c =>
                    (c.JournalFolderPath, c.ActiveCommanderFid, c.ThemeAccentHex, c.ThemeSecondaryHex, c.GameProcessExitGraceSeconds, c.CaptureUnhandledEvents));
                _engine.SyncThemeFromConfig(accentHex, secondaryHex);
                EnsureCachedSnapshotPathsLocked(folder);
                bool folderSafe = !string.IsNullOrWhiteSpace(folder) && !JournalEventHelpers.HasReparsePointInPath(folder);
                if (!folderSafe)
                {
                    _snapshotFileStamps.Clear();
                    _pendingSnapshotStamps.Clear();
                }
                long prevJournalPos = _lastJournalPosition;
                string prevJournalFile = _currentJournalFile;
                bool prevGameDetected = _engine.RawState.IsGameDetected;
                bool isGameProcessRunning = IsEliteDangerousProcessRunning();
                activeConfigFid = CommanderProfileService.SanitizeFid(activeConfigFid);

                if (folderSafe && (dirtyFlags & WatcherDirtyFlags.Journal) != 0 &&
                    (isGameProcessRunning || _engine.JournalSessionActive == true))
                {
                    bool allowDirectoryRescan = forcePublish ||
                        _watcher is null ||
                        Interlocked.Exchange(ref _journalDirectoryRescanNeeded, 0) != 0 ||
                        Environment.TickCount64 - _lastJournalDirScanTick >= 5000;
                    ReadLatestJournal(folder, allowDirectoryRescan, folderAlreadyVerified: true);
                }
                else if (folderSafe && !_hasCompletedInitialJournalLoad &&
                         _engine.RawState.Carrier is null &&
                         (!_hasAttemptedIdleCarrierRestore ||
                          !string.Equals(_carrierHistoryRestoredFolder, folder, StringComparison.OrdinalIgnoreCase) ||
                          (!string.IsNullOrEmpty(activeConfigFid) &&
                           !string.Equals(_carrierHistoryRestoredFid, activeConfigFid, StringComparison.OrdinalIgnoreCase))))
                {
                    _hasAttemptedIdleCarrierRestore = true;
                    _carrierHistoryRestoredFolder = folder;
                    RestoreCarrierHistoryFromRecentJournals(folder, "", activeConfigFid);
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
                            TimeSpan.FromSeconds(Math.Clamp(exitGraceSec, 1, 300)))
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
                    if (folderSafe && (dirtyFlags & WatcherDirtyFlags.Status) != 0)
                        ReadStatusJson(_statusJsonPath, folderAlreadyVerified: true);

                    if ((dirtyFlags & WatcherDirtyFlags.Snapshots) != 0)
                    {
                        if (folderSafe)
                        {
                            ReadNavRouteJson(_navRouteJsonPath, folderAlreadyVerified: true);
                            ReadCargoJson(_cargoJsonPath, folderAlreadyVerified: true);
                            ReadMarketJson(_marketJsonPath, folderAlreadyVerified: true);
                        }
                        _engine.SyncMarketColonisationNeeds();
                        if (folderSafe)
                            ReadOutfittingJson(_outfittingJsonPath, folderAlreadyVerified: true);
                        _engine.RelocalizeModuleNames();
                        if (folderSafe)
                            ReadShipyardJson(_shipyardJsonPath, folderAlreadyVerified: true);
                        TryEnsureEdsmShipyardFallback();
                        if (folderSafe)
                        {
                            ReadModulesInfoJson(_modulesInfoJsonPath, folderAlreadyVerified: true);
                            ReadBackpackJson(_backpackJsonPath, folderAlreadyVerified: true);
                            ReadShipLockerJson(_shipLockerJsonPath, folderAlreadyVerified: true);
                            ReadCarrierMaterialsJson(_carrierMaterialsJsonPath, folderAlreadyVerified: true);
                        }
                    }

                    if (!string.Equals(_engine.RawState.StationName, _lastDockedStationForShipyard, StringComparison.OrdinalIgnoreCase))
                    {
                        _lastDockedStationForShipyard = _engine.RawState.StationName;
                        if (string.IsNullOrWhiteSpace(_lastDockedStationForShipyard))
                            _lastEdsmShipyardLookupKey = "";
                    }

                    _engine.SyncCurrentSystemNote();
                    _engine.SyncSessionStatsToState();
                    if (folderSafe && captureUnhandled && (dirtyFlags & WatcherDirtyFlags.Unhandled) != 0)
                        ReadUnhandledJsonFiles(folder, folderAlreadyVerified: true);
                }
                else
                {
                    _engine.ClearSessionActive();
                }

                CollectUnhandledBatchLocked(batch);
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
                    PreparePublishLocked(batch);
                }

                dispatch = batch;
            }
            finally
            {
                _activeBatch = null;
            }
        }

        if (dispatch is not null)
            DispatchPendingEvents(dispatch);
    }

    private string _lastDockedStationForShipyard = "";

    private void EnsureCachedSnapshotPathsLocked(string folder)
    {
        if (string.Equals(_cachedPathsFolder, folder, StringComparison.Ordinal))
            return;

        _cachedPathsFolder = folder;
        _statusJsonPath = Path.Combine(folder, "Status.json");
        _navRouteJsonPath = Path.Combine(folder, "NavRoute.json");
        _cargoJsonPath = Path.Combine(folder, "Cargo.json");
        _marketJsonPath = Path.Combine(folder, "Market.json");
        _outfittingJsonPath = Path.Combine(folder, "Outfitting.json");
        _shipyardJsonPath = Path.Combine(folder, "Shipyard.json");
        _modulesInfoJsonPath = Path.Combine(folder, "ModulesInfo.json");
        _backpackJsonPath = Path.Combine(folder, "Backpack.json");
        _shipLockerJsonPath = Path.Combine(folder, "ShipLocker.json");
        _carrierMaterialsJsonPath = Path.Combine(folder, "FCMaterials.json");
    }

    private void SyncPublishedStateSnapshot() =>
        Volatile.Write(ref _publishedState, _engine.CreateSnapshot());

    private void PreparePublishLocked(PendingDispatchBatch batch)
    {
        var snapshot = _engine.CreateSnapshot();
        Volatile.Write(ref _publishedState, snapshot);
        batch.StateToPublish = snapshot;
    }

    private void DispatchPendingEvents(PendingDispatchBatch batch)
    {
        if (batch.UnhandledLinesToWrite is { } unhandledLines)
            WriteUnhandledLinesAtomically(unhandledLines);

        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (batch.NotifyUnhandled)
            InvokeUnhandledMessagesUpdated();

        if (batch.SnapshotUpdates is { } snapshots)
        {
            foreach (var (name, root) in snapshots)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;
                InvokeSnapshotFileUpdated(name, root);
            }
        }

        if (batch.JournalEvents is { } journalEvents)
        {
            foreach (var gameEvent in journalEvents)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;
                _gameEvents.Publish(gameEvent);
            }
        }

        if (batch.StateToPublish is { } snapshot)
            InvokeStateUpdated(snapshot);

        if (batch.RawCaptures is { } rawCaptures)
        {
            foreach (var (kind, rawJson) in rawCaptures)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;
                foreach (var handler in Delegate.EnumerateInvocationList(RawSnapshotCaptured))
                {
                    try { handler(kind, rawJson); }
                    catch (Exception ex) { AppDiagnosticsLogger.Warn("FileWatcher", $"RawSnapshotCaptured failed: {ex.Message}"); }
                }
            }
        }
    }

    private void InvokeStateUpdated(ShipState snapshot)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(StateUpdated))
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                !ReferenceEquals(snapshot, Volatile.Read(ref _publishedState)))
            {
                break;
            }
            try
            {
                handler(snapshot);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("FileWatcher", $"StateUpdated subscriber failed: {ex.Message}");
            }
        }
    }

    private void InvokeSnapshotFileUpdated(string snapshotName, JsonElement root)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(SnapshotFileUpdated))
        {
            if (Volatile.Read(ref _disposed) != 0)
                break;
            try
            {
                handler(snapshotName, root);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("FileWatcher", $"SnapshotFileUpdated subscriber failed ({snapshotName}): {ex.Message}");
            }
        }
    }

    private void InvokeUnhandledMessagesUpdated()
    {
        foreach (var handler in Delegate.EnumerateInvocationList(UnhandledMessagesUpdated))
        {
            if (Volatile.Read(ref _disposed) != 0)
                break;
            try
            {
                handler();
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("FileWatcher", $"UnhandledMessagesUpdated subscriber failed: {ex.Message}");
            }
        }
    }

    internal static bool IsEliteProcessName(string processName) =>
        string.Equals(processName, "EliteDangerous64", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(processName, "EliteDangerous32", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(processName, "EliteDangerous", StringComparison.OrdinalIgnoreCase);

    private bool IsEliteDangerousProcessRunning()
    {
        long now = Environment.TickCount64;
        int cachedPid = Volatile.Read(ref _cachedGameProcessId);
        if (cachedPid != 0)
        {
            long lastCheck = Volatile.Read(ref _lastProcessCheckTick);
            if (lastCheck != 0 && now - lastCheck < 1500)
                return true;
            Volatile.Write(ref _lastProcessCheckTick, now);

            try
            {
                using var cachedProcess = Process.GetProcessById(cachedPid);
                // Verify ProcessName BEFORE HasExited so recycled PIDs belonging to elevated system processes
                // do not throw Win32Exception and lock in a permanent false positive.
                if (IsEliteProcessName(cachedProcess.ProcessName) ||
                    (OperatingSystem.IsLinux() && SystemHealthMonitorService.LinuxProcMatchesElite(cachedPid)))
                {
                    try
                    {
                        if (!cachedProcess.HasExited)
                            return true;
                    }
                    catch (System.ComponentModel.Win32Exception)
                    {
                        return true;
                    }
                }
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
                // Access denied checking ProcessName likely indicates PID was recycled to an elevated system process; clear cache and rescan.
            }

            Volatile.Write(ref _cachedGameProcessId, 0);
            Volatile.Write(ref _lastProcessScanTick, now);
        }
        else
        {
            long lastScan = Volatile.Read(ref _lastProcessScanTick);
            if (lastScan != 0 && now - lastScan < 2000)
                return false;
            Volatile.Write(ref _lastProcessScanTick, now);
        }

        // Targeted probe exclusively for Elite Dangerous process names (avoids enumerating all OS
        // processes and prevents false positives when unrelated elevated/PPL processes deny access).
        ReadOnlySpan<string> targetNames = ["EliteDangerous64", "EliteDangerous32", "EliteDangerous"];
        foreach (string targetName in targetNames)
        {
            Process[] matches;
            try
            {
                matches = Process.GetProcessesByName(targetName);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                continue;
            }

            if (matches.Length == 0)
                continue;

            bool active = false;
            foreach (var p in matches)
            {
                using (p)
                {
                    if (active)
                        continue;

                    try
                    {
                        if (!p.HasExited)
                        {
                            active = true;
                            Volatile.Write(ref _cachedGameProcessId, p.Id);
                            Volatile.Write(ref _lastProcessCheckTick, now);
                        }
                    }
                    catch (System.ComponentModel.Win32Exception)
                    {
                        // Name already matched an Elite process; access denial implies it is still running elevated.
                        active = true;
                        Volatile.Write(ref _cachedGameProcessId, p.Id);
                        Volatile.Write(ref _lastProcessCheckTick, now);
                    }
                    catch (InvalidOperationException)
                    {
                        // Process exited while inspecting.
                    }
                }
            }

            if (active)
                return true;
        }

        if (OperatingSystem.IsLinux())
        {
            Process[] truncatedMatches = [];
            try
            {
                truncatedMatches = Process.GetProcessesByName("EliteDangerous6");
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }

            bool linuxMatched = false;
            foreach (var p in truncatedMatches)
            {
                using (p)
                {
                    if (linuxMatched)
                        continue;

                    try
                    {
                        if (SystemHealthMonitorService.LinuxProcMatchesElite(p.Id) && !p.HasExited)
                        {
                            linuxMatched = true;
                            Volatile.Write(ref _cachedGameProcessId, p.Id);
                            Volatile.Write(ref _lastProcessCheckTick, now);
                        }
                    }
                    catch
                    {
                        // Ignore exiting or unreadable processes.
                    }
                }
            }

            if (linuxMatched)
                return true;

            if (SystemHealthMonitorService.TryFindLinuxEliteProcessByCmdline(out int linuxPid))
            {
                Volatile.Write(ref _cachedGameProcessId, linuxPid);
                Volatile.Write(ref _lastProcessCheckTick, now);
                return true;
            }
        }

        return false;
    }

    private void OnCommandExecuted(string actionId, string displayName)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        var batch = new PendingDispatchBatch();
        lock (_refreshLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_engine.RawState.IsGameDetected)
                return;

            _engine.AddCommandExecutedEntry(actionId, displayName);
            PreparePublishLocked(batch);
        }
        DispatchPendingEvents(batch);
    }

    public void SyncMaterialsWishlist()
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        var batch = new PendingDispatchBatch();
        lock (_refreshLock)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _engine.HasMaterialsChanged = true;
            _engine.SyncDeferredMaterialsIfNeeded();
            PreparePublishLocked(batch);
        }
        DispatchPendingEvents(batch);
    }

    public void ResetSessionStats()
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        var batch = new PendingDispatchBatch();
        lock (_refreshLock)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _engine.ResetSessionStats();
            PreparePublishLocked(batch);
        }
        DispatchPendingEvents(batch);
    }

    public void SyncCurrentSystemNote()
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        var batch = new PendingDispatchBatch();
        lock (_refreshLock)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (_engine.SyncCurrentSystemNote(force: true))
                PreparePublishLocked(batch);
        }
        DispatchPendingEvents(batch);
    }

    public void ApplyExternalColonisationSnapshot(ColonisationSnapshot incoming)
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _isReplayMode) != 0 || incoming is null) return;

        var batch = new PendingDispatchBatch();
        lock (_refreshLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _isReplayMode) != 0) return;
            _engine.ApplyExternalColonisationSnapshot(incoming);
            PreparePublishLocked(batch);
        }
        DispatchPendingEvents(batch);
    }

    public void ApplyCapiEnrichment(Action<ShipState> mutator)
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _isReplayMode) != 0) return;

        var batch = new PendingDispatchBatch();
        lock (_refreshLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _isReplayMode) != 0) return;
            _engine.ApplyExternalEnrichment(mutator);
            PreparePublishLocked(batch);
        }
        DispatchPendingEvents(batch);
    }

    public void SetReplayMode(bool active)
    {
        lock (_refreshLock)
        {
            Volatile.Write(ref _isReplayMode, active ? 1 : 0);
        }
        if (!active && Volatile.Read(ref _disposed) == 0)
            RefreshState(forcePublish: true);
    }

    public void InjectReplayFrame(string kind, string rawJson)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(rawJson))
            return;

        var batch = new PendingDispatchBatch();
        lock (_refreshLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            _activeBatch = batch;
            try
            {
                bool inReplay = Volatile.Read(ref _isReplayMode) != 0;
                _engine.MarkSessionActive();
                if (string.Equals(kind, "Journal", StringComparison.OrdinalIgnoreCase))
                {
                    _engine.ApplyJournalLine(rawJson, occurrenceKey: null, isHistorical: !inReplay, flushBatch: false, isReplay: inReplay);
                    _engine.FlushPendingJournalBatch();
                    if (batch.JournalEvents is { Count: > 0 } je)
                    {
                        for (int i = 0; i < je.Count; i++)
                            je[i] = je[i] with { IsReplay = true };
                    }
                }
                else
                {
                    using var doc = JsonDocument.Parse(rawJson);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        if (string.Equals(kind, "Status", StringComparison.OrdinalIgnoreCase))
                            _engine.ApplyStatusJson(doc.RootElement);
                        else if (string.Equals(kind, "Cargo", StringComparison.OrdinalIgnoreCase))
                            _engine.ApplyCargoJson(doc.RootElement);
                    }
                }
                PreparePublishLocked(batch);
            }
            catch (JsonException) { }
            finally
            {
                _activeBatch = null;
            }
        }
        DispatchPendingEvents(batch);
    }

    /// <summary>
    /// Merges Community Goals from an external source (Frontier cAPI or Inara) into ShipState
    /// without duplicating goals or wiping authoritative PlayerContribution data.
    /// </summary>
    public void MergeCommunityGoals(IReadOnlyList<CommunityGoalItem> incoming, bool isAuthoritative)
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _isReplayMode) != 0) return;

        var batch = new PendingDispatchBatch();
        lock (_refreshLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _isReplayMode) != 0) return;
            _engine.MergeCommunityGoals(incoming, isAuthoritative);
            PreparePublishLocked(batch);
        }
        DispatchPendingEvents(batch);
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
                if (_loadedUnhandledFromDisk && !_hasCompletedInitialJournalLoad)
                    return;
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

            _unhandledHistory.AddFirst(new UnhandledGameMessageItem
            {
                Timestamp = ts,
                Source = source,
                EventType = eventType,
                Count = 1,
                RawJson = normalizedJson
            });
            while (_unhandledHistory.Count > 500)
                _unhandledHistory.RemoveLast();

            _unhandledBatchDirty = true;
        }
    }

    private void CollectUnhandledBatchLocked(PendingDispatchBatch batch, bool notify = true)
    {
        lock (_unhandledLock)
        {
            if (!_unhandledBatchDirty)
                return;
            _unhandledBatchDirty = false;
            batch.NotifyUnhandled = notify;
            if (ReadConfig(static c => c.WriteUnhandledEventsToFile))
                batch.UnhandledLinesToWrite = SerializeUnhandledLinesLocked();
        }
    }

    private void FlushUnhandledBatchIfNeeded(bool notify = true)
    {
        var batch = new PendingDispatchBatch();
        CollectUnhandledBatchLocked(batch, notify);
        if (batch.UnhandledLinesToWrite is { } lines)
            WriteUnhandledLinesAtomically(lines);
        if (batch.NotifyUnhandled)
            InvokeUnhandledMessagesUpdated();
    }

    private void ReadUnhandledJsonFiles(string folder, bool folderAlreadyVerified = false)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) || (!folderAlreadyVerified && JournalEventHelpers.HasReparsePointInPath(folder)))
                return;

            foreach (var info in new DirectoryInfo(folder).EnumerateFiles("*.json"))
            {
                if (JournalEventHelpers.IsFileInfoReparsePoint(info))
                    continue;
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

                if (info.Length > MaxUnhandledJsonFileBytes)
                {
                    lock (_unhandledLock)
                    {
                        _unhandledFileStamps[info.FullName] = (info.Length, info.LastWriteTimeUtc.Ticks);
                    }
                    continue;
                }

                try
                {
                    using var fs = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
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
                    string compactJson = Encoding.UTF8.GetString(compactStream.GetBuffer(), 0, (int)compactStream.Length);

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
        string folder = ReadConfig(static c => c.JournalFolderPath);
        try
        {
            if (Directory.Exists(folder))
            {
                var latestJournal = FindLatestJournalFileInfo(folder);

                if (latestJournal != null)
                {
                    string journalFileName = latestJournal.Name;
                    using var fs = new FileStream(latestJournal.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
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
        string targetPath = UnhandledEventsFilePath;
        lock (_unhandledLock)
        {
            _unhandledGrouped.Clear();
            _unhandledHistory.Clear();
            _recordedUnhandledKeys.Clear();
            _recordedUnhandledKeyOrder.Clear();
            _unhandledFileStamps.Clear();
            _loadedUnhandledFromDisk = false;
            _unhandledBatchDirty = false;
        }

        try
        {
            if (File.Exists(targetPath) && !JournalEventHelpers.HasReparsePointInPath(targetPath))
                File.Delete(targetPath);
        }
        catch
        {
            // Ignore disk deletion error
        }

        InvokeUnhandledMessagesUpdated();
    }

    public void SaveUnhandledEventsToFile()
    {
        List<string> lines;
        lock (_unhandledLock)
        {
            lines = SerializeUnhandledLinesLocked();
        }
        WriteUnhandledLinesAtomically(lines);
    }

    private List<string> SerializeUnhandledLinesLocked() =>
        _unhandledGrouped.Values
            .OrderBy(static item => item.Source, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static item => item.EventType, StringComparer.OrdinalIgnoreCase)
            .Select(static item => JsonSerializer.Serialize(item))
            .ToList();

    private void WriteUnhandledLinesAtomically(List<string> lines)
    {
        try
        {
            string content = lines.Count > 0 ? string.Join('\n', lines) + "\n" : "";
            JournalEventHelpers.AtomicWriteUtf8File(UnhandledEventsFilePath, content);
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
            string path = UnhandledEventsFilePath;
            if (!File.Exists(path) || JournalEventHelpers.HasReparsePointInPath(path))
                return;
            if (new FileInfo(path).Length > MaxUnhandledJsonFileBytes)
                return;

            lock (_unhandledLock)
            {
                int linesRead = 0;
                foreach (string line in File.ReadLines(path, Encoding.UTF8))
                {
                    if (++linesRead > 2000)
                        break;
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
                            _unhandledHistory.AddLast(item.Snapshot());
                        _loadedUnhandledFromDisk = true;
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _configService.ConfigChanged -= OnConfigChanged;
        _inputSimulator.CommandExecuted -= OnCommandExecuted;
        try { _pollCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _pollTimer.Dispose(); } catch { }
        lock (_refreshLock)
        {
            if (_watcher is not null)
            {
                _watcher.Changed -= OnFileChanged;
                _watcher.Created -= OnFileChanged;
                _watcher.Error -= OnWatcherError;
                try { _watcher.Dispose(); } catch { }
                _watcher = null;
            }
        }
        try { _pollCts.Dispose(); } catch { }
    }
}
