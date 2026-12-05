// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/CommunitySyncService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Facade and background flush coordinator for EDDN, EDSM, and Inara sync clients.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;
using static HUDnopy.Services.JsonElementExtensions;

namespace HUDnopy.Services;

/// <summary>
/// Facade and background flush coordinator for EDDN, EDSM, and Inara sync clients.
/// </summary>
public sealed class CommunitySyncService : IDisposable
{
    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly HttpClient _httpClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(15), allowAutoRedirect: false);
    private readonly Lock _statusLock = new();
    private readonly PeriodicTimer _flushTimer;
    private readonly CancellationTokenSource _flushLoopCts = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly Task _flushLoopTask;

    private readonly EddnSyncClient _eddn;
    private readonly EdsmSyncClient _edsm;
    private readonly InaraSyncClient _inara;

    private int _syncedEventsCount;
    private int _disposed;
    private string _lastSyncStatus = "";
    private string _lastEdsmStatus = "";
    private string _lastInaraStatus = "";

    public int SyncedEventsCount { get { lock (_statusLock) return _syncedEventsCount; } }
    public int EddnUploadedCount => _eddn.UploadedCount;
    public int InaraUploadedCount => _inara.UploadedCount;
    public string LastSyncStatus { get { lock (_statusLock) return _lastSyncStatus; } }
    public string LastEdsmStatus { get { lock (_statusLock) return _lastEdsmStatus; } }
    public string LastInaraStatus { get { lock (_statusLock) return _lastInaraStatus; } }
    public string LastEddnStatus => _eddn.LastStatus;

    public event Action? SyncStatusChanged;
    public event Action<EdsmSystemIntel>? EdsmSystemIntelUpdated;
    public event Action<EdsmSystemDiscoveryIntel>? EdsmDiscoveryUpdated;

    public CommunitySyncService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents)
    {
        _configService = configService;
        _fileWatcher = fileWatcher;
        _gameEvents = gameEvents;
        _lifetimeToken = _flushLoopCts.Token;

        Func<bool> isDisposed = () => Volatile.Read(ref _disposed) != 0;
        Func<CancellationToken> getLifetimeToken = () => _lifetimeToken;

        _eddn = new EddnSyncClient(_httpClient, _fileWatcher, isDisposed, UpdateStatus);
        _edsm = new EdsmSyncClient(_httpClient, _configService, _fileWatcher, isDisposed, getLifetimeToken, UpdateStatus);
        _inara = new InaraSyncClient(_httpClient, _configService, _fileWatcher, isDisposed, getLifetimeToken, UpdateStatus);

        _edsm.SystemIntelUpdated += intel => EdsmSystemIntelUpdated?.Invoke(intel);
        _edsm.DiscoveryUpdated += intel => EdsmDiscoveryUpdated?.Invoke(intel);

        _gameEvents.JournalEventReceived += OnJournalEventReceived;
        _fileWatcher.SnapshotFileUpdated += OnSnapshotFileUpdated;

        // Batched queue every 35 s using PeriodicTimer (non-overlapping ticks, complies with Inara rate limit)
        _flushTimer = new PeriodicTimer(TimeSpan.FromSeconds(35));
        _flushLoopTask = Task.Run(RunFlushLoopAsync);
    }

    private async Task RunFlushLoopAsync()
    {
        try
        {
            while (await _flushTimer.WaitForNextTickAsync(_lifetimeToken).ConfigureAwait(false))
            {
                try
                {
                    await FlushQueuesAsync(forceInara: false, _lifetimeToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && ex is not ObjectDisposedException)
                {
                    AppDiagnosticsLogger.ExternalFailure("CommunitySync", "Flush loop iteration failed", ex);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Clean shutdown
        }
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var cfg = _configService.Current;
        var state = _fileWatcher.State;

        // Read-only startup intelligence (EDSM system discovery/factions/intel & Inara commander profile/CGs)
        // is allowed to trigger once during the initial Journal read when enabled.
        if (HttpClientHeaderDefaults.TestHttpHandlerFactory is null || !gameEvent.IsHistorical)
        {
            if (cfg.EnableEdsmSync && gameEvent.EventType is "FSDJump" or "Location")
            {
                string arrivedSys = GetStr(gameEvent.Data, "StarSystem") ?? state.CurrentSystem;
                if (_edsm.TryBeginAutoFetch(arrivedSys))
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (Volatile.Read(ref _disposed) != 0)
                                return;

                            var disc = await FetchEdsmDiscoveryAndFactionsAsync(arrivedSys, _lifetimeToken).ConfigureAwait(false);
                            await FetchEdsmSystemIntelAsync(arrivedSys, _lifetimeToken).ConfigureAwait(false);
                            if (disc is null)
                                _edsm.ClearAutoFetchIfMatch(arrivedSys);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException && ex is not ObjectDisposedException)
                        {
                            AppDiagnosticsLogger.ExternalFailure("CommunitySync.EDSM", $"Background EDSM auto-fetch failed for '{arrivedSys}'", ex);
                        }
                    });
                }
            }

            if (cfg.EnableInaraSync &&
                gameEvent.EventType is "LoadGame" or "Location" &&
                _inara.TryClaimStartupLoad())
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (Volatile.Read(ref _disposed) != 0)
                            return;

                        var (profOk, _, _) = await FetchInaraCommanderProfileAsync(ct: _lifetimeToken).ConfigureAwait(false);
                        bool cgOk = true;
                        if (state.CommunityGoals.Count == 0)
                            (cgOk, _, _) = await FetchInaraCommunityGoalsAsync(_lifetimeToken).ConfigureAwait(false);
                        if (!profOk && !cgOk)
                            _inara.ResetStartupLoad();
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException && ex is not ObjectDisposedException)
                    {
                        _inara.ResetStartupLoad();
                        AppDiagnosticsLogger.ExternalFailure("CommunitySync.Inara", "Background Inara startup fetch failed", ex);
                    }
                });
            }
        }

        // Priority 1: never re-upload historical journal events loaded on startup to EDDN, EDSM, or Inara
        if (gameEvent.IsHistorical)
            return;

        if (cfg.EnableEddnUpload && EddnSyncClient.TryGetJournalSchema(gameEvent.EventType, out string? schemaRef) && schemaRef is not null)
        {
            if (state.IsLegacyGalaxy)
                UpdateStatus("EDDN omitido (galaxia Legacy)", increment: false);
            else
                _ = _eddn.SendJournalEventAsync(gameEvent, schemaRef, state, _lifetimeToken);
        }

        bool isBeta = CommunitySyncHelpers.IsBetaVersion(state);

        if (cfg.EnableEdsmSync && !string.IsNullOrWhiteSpace(cfg.EdsmApiKey))
        {
            if (state.IsLegacyGalaxy || isBeta)
                UpdateStatus("EDSM omitido (Legacy/Beta)", increment: false);
            else
                _edsm.EnqueueEvent(gameEvent, state);
        }

        if (cfg.EnableInaraSync && !string.IsNullOrWhiteSpace(cfg.InaraApiKey))
        {
            if (state.IsLegacyGalaxy || isBeta)
                UpdateStatus("Inara omitido (Legacy/Beta)", increment: false);
            else
                _inara.EnqueueEvents(gameEvent, state);
        }
    }

    private void OnSnapshotFileUpdated(string snapshotName, JsonElement root)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var cfg = _configService.Current;
        var state = _fileWatcher.State;
        if (!cfg.EnableEddnUpload || state.IsLegacyGalaxy)
            return;

        _ = _eddn.SendSnapshotAsync(snapshotName, root, state, _lifetimeToken);
    }

    internal static void AugmentEddnJournalMessage(
        Dictionary<string, object?> message,
        string schemaRef,
        ShipState state) =>
        EddnSyncClient.AugmentJournalMessage(message, schemaRef, state);

    internal static Dictionary<string, object?> SanitizeElementToDictionary(
        JsonElement obj,
        bool preserveLatLon = false,
        bool stripEddnForbidden = true) =>
        CommunitySyncHelpers.SanitizeElementToDictionary(obj, preserveLatLon, stripEddnForbidden);

    public Task<bool> SetEdsmSystemCommentAsync(string systemName, string comment, CancellationToken ct = default) =>
        _edsm.SetSystemCommentAsync(systemName, comment, ct);

    public Task<EdsmSystemIntel?> FetchEdsmSystemIntelAsync(string systemName, CancellationToken ct = default) =>
        _edsm.FetchSystemIntelAsync(systemName, ct);

    /// <summary>
    /// Queries EDSM system existence, known bodies, estimated scan value, and minor factions for a star system.
    /// Gated by AppConfig.EnableEdsmSync.
    /// </summary>
    public Task<EdsmSystemDiscoveryIntel?> FetchEdsmDiscoveryAndFactionsAsync(string systemName, CancellationToken ct = default) =>
        _edsm.FetchDiscoveryAndFactionsAsync(systemName, ct);

    /// <summary>
    /// Side-effect-free, cached EDSM lookup for a route jump system (discovery status, bodies, stations, economy, security).
    /// Respects AppConfig.EnableEdsmSync and never mutates current-system ShipState.
    /// </summary>
    public Task<RouteSystemEdsmSummary?> LookupRouteSystemEdsmAsync(string systemName, CancellationToken ct = default) =>
        _edsm.LookupRouteSystemAsync(systemName, ct);

    internal Task<string> QueryEdsmStationsSummaryAsync(string systemName, CancellationToken ct = default) =>
        _edsm.QueryStationsSummaryAsync(systemName, ct);

    internal Task<string> QueryEdsmNearbySystemsSummaryAsync(string param, CancellationToken ct = default) =>
        _edsm.QueryNearbySystemsSummaryAsync(param, ct);

    internal Task<(double X, double Y, double Z)?> FetchEdsmCoordinatesAsync(string systemName, CancellationToken ct = default) =>
        _edsm.FetchSystemCoordinatesAsync(systemName, ct);

    internal Task<string> QueryEdsmSystemSummaryAsync(string systemName, CancellationToken ct = default) =>
        _edsm.QuerySystemSummaryAsync(systemName, ct);

    /// <summary>
    /// Builds a direct Inara web deep-link URL for a system, station, commodity, or commander.
    /// </summary>
    public static string BuildInaraDeepLink(string kind, string target) =>
        InaraSyncClient.BuildDeepLink(kind, target);

    internal static string SanitizeInaraProfileUrl(string? rawUrl, string targetCmdr) =>
        InaraSyncClient.SanitizeProfileUrl(rawUrl, targetCmdr);

    /// <summary>
    /// Queries Inara Read API (getCommanderProfile) for the active or specified commander.
    /// Gated by AppConfig.EnableInaraSync.
    /// </summary>
    public Task<(bool Success, InaraCommanderProfile? Profile, string Message)> FetchInaraCommanderProfileAsync(
        string? commanderName = null,
        CancellationToken ct = default) =>
        _inara.FetchCommanderProfileAsync(commanderName, ct);

    /// <summary>
    /// Queries Inara Read API (getCommunityGoalsRecent) as an automatic fallback when Frontier cAPI is unavailable.
    /// Gated by AppConfig.EnableInaraSync.
    /// </summary>
    public Task<(bool Success, List<CommunityGoalItem> Goals, string Message)> FetchInaraCommunityGoalsAsync(CancellationToken ct = default) =>
        _inara.FetchCommunityGoalsAsync(ct);

    public async Task<(bool Success, string Summary)> SyncCommanderAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "CommunitySync disposed.");

        var cfg = _configService.Current;
        var state = _fileWatcher.State;
        bool isBeta = CommunitySyncHelpers.IsBetaVersion(state);

        // If the user clicks "Sync Now" and the Inara queue is empty, enqueue current location/credits
        if (cfg.EnableInaraSync && !string.IsNullOrWhiteSpace(cfg.InaraApiKey) && !state.IsLegacyGalaxy && !isBeta)
            _inara.EnsureManualSyncSeed(state);

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            return await FlushQueuesAsync(forceInara: true, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, "CommunitySync cancelled.");
        }
        catch (ObjectDisposedException)
        {
            return (false, "CommunitySync disposed.");
        }
    }

    private async Task<(bool Success, string Summary)> FlushQueuesAsync(bool forceInara, CancellationToken ct, bool allowDuringDispose = false)
    {
        if (!allowDuringDispose && Volatile.Read(ref _disposed) != 0)
            return (false, LastSyncStatus);

        bool gateAcquired = false;
        try
        {
            gateAcquired = allowDuringDispose
                ? await _flushGate.WaitAsync(TimeSpan.FromMilliseconds(800), ct).ConfigureAwait(false)
                : await _flushGate.WaitAsync(0, ct).ConfigureAwait(false);
            if (!gateAcquired)
                return (true, LastSyncStatus);

            var cfg = _configService.Current;
            var state = _fileWatcher.State;
            var results = new List<string>();

            if (await _edsm.FlushQueueAsync(cfg, state, ct).ConfigureAwait(false) is string edsmRes)
            {
                results.Add(edsmRes);
                lock (_statusLock) _lastEdsmStatus = edsmRes;
            }
            if (await _inara.FlushQueueAsync(cfg, state, forceInara, ct).ConfigureAwait(false) is string inaraRes)
            {
                results.Add(inaraRes);
                lock (_statusLock) _lastInaraStatus = inaraRes;
            }

            if (results.Count == 0)
            {
                string idle = cfg.EnableEddnUpload ? "EDDN activo" : "Sin eventos pendientes";
                return (true, idle);
            }

            string joined = $"{string.Join(" · ", results)} ({DateTime.Now:HH:mm:ss})";
            bool ok = results.Any(static r => r.Contains("OK", StringComparison.Ordinal));
            UpdateStatus(joined, increment: false);
            return (ok, joined);
        }
        catch (OperationCanceledException)
        {
            return (false, LastSyncStatus);
        }
        catch (ObjectDisposedException)
        {
            return (false, LastSyncStatus);
        }
        finally
        {
            if (gateAcquired)
            {
                try { _flushGate.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private void UpdateStatus(string status, bool increment)
    {
        lock (_statusLock)
        {
            if (increment)
                _syncedEventsCount++;
            _lastSyncStatus = status;
        }
        if (Volatile.Read(ref _disposed) == 0)
            SyncStatusChanged?.Invoke();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        _fileWatcher.SnapshotFileUpdated -= OnSnapshotFileUpdated;
        try { _flushLoopCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _flushTimer.Dispose(); } catch { }
        try { _flushLoopTask.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        bool shutdownFlushFinished = false;
        try
        {
            using var shutdownCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            shutdownFlushFinished = Task.Run(() => FlushQueuesAsync(forceInara: true, shutdownCts.Token, allowDuringDispose: true)).Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore timeout on shutdown
        }
        _httpClient.Dispose();
        if (shutdownFlushFinished && _flushLoopTask.IsCompleted)
        {
            try { _flushGate.Dispose(); } catch { }
        }
        try { _flushLoopCts.Dispose(); } catch { }
    }
}

public sealed record EdsmSystemIntel(
    string SystemName,
    int TrafficDay,
    int TrafficWeek,
    int DeathsDay,
    int DeathsWeek,
    string RemoteComment);
