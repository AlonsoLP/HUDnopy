// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/CommunitySync/CommunitySyncService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Facade and background flush coordinator for EDDN, EDSM, and Inara sync clients.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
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

    private int _disposed;
    private string _lastLiveFid = "";
    private volatile string _lastSyncStatus = "";
    private volatile string _lastEdsmStatus = "";
    private volatile string _lastInaraStatus = "";

    public int EddnUploadedCount => _eddn.UploadedCount;
    public int InaraUploadedCount => _inara.UploadedCount;
    public string LastSyncStatus => _lastSyncStatus;
    public string LastEdsmStatus => _lastEdsmStatus;
    public string LastInaraStatus => _lastInaraStatus;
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

        _eddn = new EddnSyncClient(_httpClient, isDisposed, UpdateStatus);
        _edsm = new EdsmSyncClient(_httpClient, _configService, _fileWatcher, isDisposed, getLifetimeToken, UpdateStatus);
        _inara = new InaraSyncClient(_httpClient, _configService, _fileWatcher, isDisposed, getLifetimeToken);

        _edsm.SystemIntelUpdated += RaiseSystemIntelUpdated;
        _edsm.DiscoveryUpdated += RaiseDiscoveryUpdated;

        _gameEvents.JournalEventReceived += OnJournalEventReceived;
        _fileWatcher.SnapshotFileUpdated += OnSnapshotFileUpdated;

        // Batched queue every 36 s using PeriodicTimer (non-overlapping ticks, complies with Inara 35 s cooldown)
        _flushTimer = new PeriodicTimer(TimeSpan.FromSeconds(36));
        _flushLoopTask = Task.Run(RunFlushLoopAsync);
    }

    public void ResetForCommanderSwitch()
    {
        _edsm.ResetForCommanderSwitch();
        _inara.ResetForCommanderSwitch();
        lock (_statusLock)
        {
            _lastSyncStatus = "";
            _lastEdsmStatus = "";
            _lastInaraStatus = "";
        }
        if (Volatile.Read(ref _disposed) == 0)
            RaiseSyncStatusChanged();
    }

    private async Task RunFlushLoopAsync()
    {
        try
        {
            while (await _flushTimer.WaitForNextTickAsync(_lifetimeToken).ConfigureAwait(false))
            {
                try
                {
                    await FlushQueuesAsync(_lifetimeToken).ConfigureAwait(false);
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

    private StreamerPrivacySettings CapturePrivacySettings()
    {
        lock (ConfigService.StateSyncRoot)
            return StreamerPrivacyService.CaptureSettings(_configService.Current);
    }

    private static bool IsGlobalPrivacyActive(StreamerPrivacySettings p) =>
        p.Enabled && !string.Equals(p.Scope, "obs-only", StringComparison.OrdinalIgnoreCase);

    private static bool ShouldPauseEddnOrEdsm(StreamerPrivacySettings p) =>
        IsGlobalPrivacyActive(p) && (p.HideLocation || p.HideCarrier || p.HideTargetsAndCmdr);

    private static bool ShouldPauseInara(StreamerPrivacySettings p) =>
        IsGlobalPrivacyActive(p) && (p.HideLocation || p.HideCarrier || p.HideTargetsAndCmdr || p.HideCredits);

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 || gameEvent.IsReplay || _fileWatcher.IsReplayMode)
            return;

        var cfgSnap = _configService.Current;
        if (gameEvent.IsHistorical)
        {
            if ((!cfgSnap.EnableEdsmSync && !cfgSnap.EnableInaraSync) ||
                gameEvent.EventType is not ("FSDJump" or "Location" or "CarrierJump" or "LoadGame"))
            {
                return;
            }
        }
        else if (!cfgSnap.EnableEdsmSync &&
                 !cfgSnap.EnableInaraSync &&
                 !cfgSnap.EnableEddnUpload &&
                 gameEvent.EventType is not ("LoadGame" or "Commander"))
        {
            return;
        }

        AppConfig cfg;
        StreamerPrivacySettings privacy;
        lock (ConfigService.StateSyncRoot)
        {
            cfg = _configService.Current;
            privacy = StreamerPrivacyService.CaptureSettings(cfg);
        }
        var state = _fileWatcher.State;

        if (!gameEvent.IsHistorical && gameEvent.EventType is "LoadGame" or "Commander")
        {
            string? fid = GetStr(gameEvent.Data, "FID");
            if (!string.IsNullOrWhiteSpace(fid))
            {
                bool switchedFid = false;
                lock (_statusLock)
                {
                    if (!string.IsNullOrEmpty(_lastLiveFid) &&
                        !string.Equals(_lastLiveFid, fid, StringComparison.OrdinalIgnoreCase))
                    {
                        switchedFid = true;
                    }
                    _lastLiveFid = fid;
                }
                if (switchedFid)
                {
                    ResetForCommanderSwitch();
                    state = _fileWatcher.State;
                }
            }
        }

        // Read-only startup intelligence (EDSM system discovery/factions/intel & Inara commander profile/CGs)
        // is allowed to trigger once during the initial Journal read when enabled.
        if (HttpClientHeaderDefaults.TestHttpHandlerFactory is null || !gameEvent.IsHistorical)
        {
            if (cfg.EnableEdsmSync && !ShouldPauseEddnOrEdsm(privacy) && gameEvent.EventType is "FSDJump" or "Location" or "CarrierJump")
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
                !ShouldPauseInara(privacy) &&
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
                        bool cgAttempted = false;
                        bool cgOk = false;
                        if (_fileWatcher.State.CommunityGoals.Count == 0)
                        {
                            cgAttempted = true;
                            (cgOk, _, _) = await FetchInaraCommunityGoalsAsync(_lifetimeToken).ConfigureAwait(false);
                        }
                        if (!profOk && (!cgAttempted || !cgOk))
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
            if (ShouldPauseEddnOrEdsm(privacy))
                UpdateStatus("EDDN paused (Streamer Privacy)");
            else if (state.IsLegacyGalaxy)
                UpdateStatus("EDDN omitido (galaxia Legacy)");
            else
                _ = Task.Run(() => _eddn.SendJournalEventAsync(gameEvent, schemaRef, state, _lifetimeToken));
        }

        bool isBeta = CommunitySyncHelpers.IsBetaVersion(state);

        if (cfg.EnableEdsmSync && !string.IsNullOrWhiteSpace(cfg.EdsmApiKey))
        {
            if (ShouldPauseEddnOrEdsm(privacy))
                UpdateStatus("EDSM paused (Streamer Privacy)");
            else if (state.IsLegacyGalaxy || isBeta)
                UpdateStatus("EDSM omitido (Legacy/Beta)");
            else
                _edsm.EnqueueEvent(gameEvent, state);
        }

        if (cfg.EnableInaraSync && !string.IsNullOrWhiteSpace(cfg.InaraApiKey))
        {
            if (ShouldPauseInara(privacy))
                UpdateStatus("Inara paused (Streamer Privacy)");
            else if (state.IsLegacyGalaxy || isBeta)
                UpdateStatus("Inara omitido (Legacy/Beta)");
            else
                _inara.EnqueueEvents(gameEvent, state);
        }
    }

    private void OnSnapshotFileUpdated(string snapshotName, JsonElement root)
    {
        if (Volatile.Read(ref _disposed) != 0 || _fileWatcher.IsReplayMode)
            return;

        if (!_configService.Current.EnableEddnUpload)
            return;

        AppConfig cfg;
        StreamerPrivacySettings privacy;
        lock (ConfigService.StateSyncRoot)
        {
            cfg = _configService.Current;
            privacy = StreamerPrivacyService.CaptureSettings(cfg);
        }
        var state = _fileWatcher.State;
        if (!cfg.EnableEddnUpload || state.IsLegacyGalaxy || ShouldPauseEddnOrEdsm(privacy))
            return;

        JsonElement rootClone = root.Clone();
        _ = Task.Run(() => _eddn.SendSnapshotAsync(snapshotName, rootClone, state, _lifetimeToken));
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

    public Task<bool> SetEdsmSystemCommentAsync(string systemName, string comment, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || _fileWatcher.IsReplayMode)
            return Task.FromResult(false);
        var privacy = CapturePrivacySettings();
        if (ShouldPauseEddnOrEdsm(privacy))
            return Task.FromResult(false);
        return _edsm.SetSystemCommentAsync(systemName, comment, ct);
    }

    public Task<EdsmSystemIntel?> FetchEdsmSystemIntelAsync(string systemName, CancellationToken ct = default)
    {
        string cleanSys = (systemName ?? "").Trim();
        if (ShouldPauseEddnOrEdsm(CapturePrivacySettings()) &&
            string.Equals(cleanSys, _fileWatcher.State.CurrentSystem, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult<EdsmSystemIntel?>(null);
        }
        return _edsm.FetchSystemIntelAsync(cleanSys, ct);
    }

    /// <summary>
    /// Queries EDSM system existence, known bodies, estimated scan value, and minor factions for a star system.
    /// Gated by AppConfig.EnableEdsmSync.
    /// </summary>
    public Task<EdsmSystemDiscoveryIntel?> FetchEdsmDiscoveryAndFactionsAsync(string systemName, CancellationToken ct = default)
    {
        string cleanSys = (systemName ?? "").Trim();
        if (ShouldPauseEddnOrEdsm(CapturePrivacySettings()) &&
            string.Equals(cleanSys, _fileWatcher.State.CurrentSystem, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult<EdsmSystemDiscoveryIntel?>(null);
        }
        return _edsm.FetchDiscoveryAndFactionsAsync(cleanSys, ct);
    }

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

    internal Task<string> QueryEdsmSystemSummaryAsync(string systemName, CancellationToken ct = default, bool hideLocation = false) =>
        _edsm.QuerySystemSummaryAsync(systemName, ct, hideLocation);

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
        CancellationToken ct = default)
    {
        var privacy = CapturePrivacySettings();
        if (string.IsNullOrWhiteSpace(commanderName) && ShouldPauseInara(privacy))
            return Task.FromResult<(bool, InaraCommanderProfile?, string)>((false, null, "Inara paused (Streamer Privacy)."));
        bool redactCmdr = IsGlobalPrivacyActive(privacy) && privacy.HideTargetsAndCmdr;
        return _inara.FetchCommanderProfileAsync(commanderName, ct, redactCmdr: redactCmdr);
    }

    /// <summary>
    /// Queries Inara Read API (getCommunityGoalsRecent) as an automatic fallback when Frontier cAPI is unavailable.
    /// Gated by AppConfig.EnableInaraSync.
    /// </summary>
    public Task<(bool Success, List<CommunityGoalItem> Goals, string Message)> FetchInaraCommunityGoalsAsync(CancellationToken ct = default) =>
        _inara.FetchCommunityGoalsAsync(ct);

    private string SyncLoc(string key)
    {
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;
        return SettingsTranslations.ForLanguage(lang)[key];
    }

    private string SyncLocFmt(string key, params object[] args)
    {
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;
        return string.Format(LanguageCatalog.GetCulture(lang), SettingsTranslations.ForLanguage(lang)[key], args);
    }

    public async Task<(bool Success, string Summary)> SyncCommanderAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "CommunitySync disposed.");
        if (_fileWatcher.IsReplayMode)
            return (false, SyncLoc("syncReplayPausedMsg"));

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            return await FlushQueuesAsync(linkedCts.Token, seedInaraIfEmpty: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, SyncLoc("syncCancelledMsg"));
        }
        catch (ObjectDisposedException)
        {
            return (false, "CommunitySync disposed.");
        }
    }

    public int GetInaraSyncCooldownSeconds() => _inara.GetUploadCooldownRemainingSeconds();
    public int GetInaraProfileCooldownSeconds() => _inara.GetProfileCooldownRemainingSeconds();
    public int GetInaraCgsCooldownSeconds() => _inara.GetCgCooldownRemainingSeconds();
    public int GetEdsmSyncCooldownSeconds() => _edsm.GetManualSyncCooldownRemainingSeconds();

    /// <summary>
    /// Manually flushes or verifies only the EDSM sync client without touching Inara or EDDN.
    /// </summary>
    public async Task<(bool Success, string Summary)> SyncEdsmAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "CommunitySync disposed.");
        if (_fileWatcher.IsReplayMode)
            return (false, SyncLoc("syncReplayPausedMsg"));

        AppConfig cfg;
        StreamerPrivacySettings privacy;
        lock (ConfigService.StateSyncRoot)
        {
            cfg = _configService.Current;
            privacy = StreamerPrivacyService.CaptureSettings(cfg);
        }
        if (!cfg.EnableEdsmSync)
            return (false, SyncLoc("edsmDisabledMsg"));
        if (ShouldPauseEddnOrEdsm(privacy))
            return (false, SyncLoc("edsmPrivacyPausedMsg"));

        int waitSeconds = GetEdsmSyncCooldownSeconds();
        if (waitSeconds > 0)
            return (false, SyncLocFmt("edsmWaitCooldownFmt", waitSeconds));

        var state = _fileWatcher.State;
        bool gateAcquired = false;
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            gateAcquired = await _flushGate.WaitAsync(0, linkedCts.Token).ConfigureAwait(false);
            if (!gateAcquired)
                return (false, SyncLoc("syncAlreadyRunningMsg"));

            if (await _edsm.FlushQueueAsync(cfg, state, linkedCts.Token).ConfigureAwait(false) is string edsmRes)
            {
                _edsm.MarkManualSyncAttempt();
                string stamped = $"{edsmRes} ({DateTime.Now:HH:mm:ss})";
                lock (_statusLock) _lastEdsmStatus = stamped;
                UpdateStatus(stamped);
                return (edsmRes.StartsWith("EDSM OK", StringComparison.Ordinal), stamped);
            }

            var (ok, verifyMsg) = await _edsm.VerifyPositionOrSystemAsync(cfg, state, linkedCts.Token).ConfigureAwait(false);
            string formatted = $"{verifyMsg} ({DateTime.Now:HH:mm:ss})";
            lock (_statusLock) _lastEdsmStatus = formatted;
            UpdateStatus(formatted);
            return (ok, formatted);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, SyncLoc("edsmCancelledMsg"));
        }
        catch (ObjectDisposedException)
        {
            return (false, "CommunitySync disposed.");
        }
        finally
        {
            if (gateAcquired)
                _flushGate.Release();
        }
    }

    /// <summary>
    /// Manually flushes only the Inara sync client without touching EDSM or EDDN.
    /// </summary>
    public async Task<(bool Success, string Summary)> SyncInaraAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "CommunitySync disposed.");
        if (_fileWatcher.IsReplayMode)
            return (false, SyncLoc("syncReplayPausedMsg"));

        AppConfig cfg;
        StreamerPrivacySettings privacy;
        lock (ConfigService.StateSyncRoot)
        {
            cfg = _configService.Current;
            privacy = StreamerPrivacyService.CaptureSettings(cfg);
        }
        if (!cfg.EnableInaraSync)
            return (false, SyncLoc("inaraDisabledMsg"));
        if (ShouldPauseInara(privacy))
            return (false, SyncLoc("inaraPrivacyPausedMsg"));
        if (string.IsNullOrWhiteSpace(cfg.InaraApiKey))
            return (false, SyncLoc("inaraMissingApiKeyMsg"));

        int waitSeconds = GetInaraSyncCooldownSeconds();
        if (waitSeconds > 0)
            return (false, SyncLocFmt("inaraWaitCooldownFmt", waitSeconds));

        var state = _fileWatcher.State;
        if (state.IsLegacyGalaxy || CommunitySyncHelpers.IsBetaVersion(state))
            return (false, SyncLoc("inaraLegacySkippedMsg"));
        if (string.IsNullOrWhiteSpace(CommunitySyncHelpers.CleanCommanderName(cfg.InaraCommanderName, state.CommanderName)))
            return (false, SyncLoc("inaraNoCmdrMsg"));

        bool gateAcquired = false;
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            gateAcquired = await _flushGate.WaitAsync(0, linkedCts.Token).ConfigureAwait(false);
            if (!gateAcquired)
                return (false, SyncLoc("syncAlreadyRunningMsg"));

            if (GetInaraSyncCooldownSeconds() == 0)
                _inara.EnsureManualSyncSeed(state);

            if (await _inara.FlushQueueAsync(cfg, state, linkedCts.Token, allowDuringDispose: false).ConfigureAwait(false) is string inaraRes)
            {
                string stamped = $"{inaraRes} ({DateTime.Now:HH:mm:ss})";
                lock (_statusLock) _lastInaraStatus = stamped;
                UpdateStatus(stamped);
                return (inaraRes.StartsWith("Inara OK", StringComparison.Ordinal), stamped);
            }

            int cooldownRemaining = GetInaraSyncCooldownSeconds();
            return (false, cooldownRemaining > 0
                ? SyncLocFmt("inaraWaitCooldownFmt", cooldownRemaining)
                : SyncLoc("inaraNoPendingEventsMsg"));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, SyncLoc("inaraCancelledMsg"));
        }
        catch (ObjectDisposedException)
        {
            return (false, "CommunitySync disposed.");
        }
        finally
        {
            if (gateAcquired)
                _flushGate.Release();
        }
    }

    private async Task<(bool Success, string Summary)> FlushQueuesAsync(CancellationToken ct, bool allowDuringDispose = false, bool seedInaraIfEmpty = false)
    {
        if (!allowDuringDispose && Volatile.Read(ref _disposed) != 0)
            return (false, LastSyncStatus);
        if (_fileWatcher.IsReplayMode)
            return (false, SyncLoc("syncReplayPausedMsg"));

        bool gateAcquired = false;
        try
        {
            gateAcquired = allowDuringDispose
                ? await _flushGate.WaitAsync(TimeSpan.FromMilliseconds(800), ct).ConfigureAwait(false)
                : await _flushGate.WaitAsync(0, ct).ConfigureAwait(false);
            if (!gateAcquired)
                return (false, SyncLoc("syncAlreadyRunningMsg"));

            AppConfig cfg;
            StreamerPrivacySettings privacy;
            lock (ConfigService.StateSyncRoot)
            {
                cfg = _configService.Current;
                privacy = StreamerPrivacyService.CaptureSettings(cfg);
            }
            bool pauseEdsm = ShouldPauseEddnOrEdsm(privacy);
            bool pauseInara = ShouldPauseInara(privacy);

            var state = _fileWatcher.State;
            if (seedInaraIfEmpty &&
                !pauseInara &&
                cfg.EnableInaraSync &&
                !string.IsNullOrWhiteSpace(cfg.InaraApiKey) &&
                !state.IsLegacyGalaxy &&
                !CommunitySyncHelpers.IsBetaVersion(state) &&
                GetInaraSyncCooldownSeconds() == 0 &&
                !string.IsNullOrWhiteSpace(CommunitySyncHelpers.CleanCommanderName(cfg.InaraCommanderName, state.CommanderName)))
            {
                _inara.EnsureManualSyncSeed(state);
            }

            var results = new List<string>();
            bool allOk = true;

            if (!pauseEdsm && await _edsm.FlushQueueAsync(cfg, state, ct).ConfigureAwait(false) is string edsmRes)
            {
                results.Add(edsmRes);
                if (!edsmRes.StartsWith("EDSM OK", StringComparison.Ordinal))
                    allOk = false;
                lock (_statusLock) _lastEdsmStatus = edsmRes;
            }
            if (!pauseInara && await _inara.FlushQueueAsync(cfg, state, ct, allowDuringDispose: allowDuringDispose).ConfigureAwait(false) is string inaraRes)
            {
                results.Add(inaraRes);
                if (!inaraRes.StartsWith("Inara OK", StringComparison.Ordinal))
                    allOk = false;
                lock (_statusLock) _lastInaraStatus = inaraRes;
            }

            if (results.Count == 0)
            {
                string idle = (pauseEdsm && pauseInara)
                    ? "Sync paused (Streamer Privacy)"
                    : (cfg.EnableEddnUpload ? "EDDN activo" : "Sin eventos pendientes");
                return (true, idle);
            }

            string joined = $"{string.Join(" · ", results)} ({DateTime.Now:HH:mm:ss})";
            UpdateStatus(joined);
            return (allOk, joined);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !allowDuringDispose)
        {
            throw;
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
                _flushGate.Release();
        }
    }

    private void UpdateStatus(string status)
    {
        lock (_statusLock)
        {
            if (string.Equals(_lastSyncStatus, status, StringComparison.Ordinal))
                return;
            _lastSyncStatus = status;
        }
        if (Volatile.Read(ref _disposed) == 0)
            RaiseSyncStatusChanged();
    }

    private void RaiseSyncStatusChanged()
    {
        foreach (var handler in Delegate.EnumerateInvocationList(SyncStatusChanged))
        {
            try { handler(); }
            catch (Exception ex) { AppDiagnosticsLogger.ExternalFailure("CommunitySync", "SyncStatusChanged subscriber failed", ex); }
        }
    }

    private void RaiseSystemIntelUpdated(EdsmSystemIntel intel)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(EdsmSystemIntelUpdated))
        {
            try { handler(intel); }
            catch (Exception ex) { AppDiagnosticsLogger.ExternalFailure("CommunitySync", "EdsmSystemIntelUpdated subscriber failed", ex); }
        }
    }

    private void RaiseDiscoveryUpdated(EdsmSystemDiscoveryIntel intel)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(EdsmDiscoveryUpdated))
        {
            try { handler(intel); }
            catch (Exception ex) { AppDiagnosticsLogger.ExternalFailure("CommunitySync", "EdsmDiscoveryUpdated subscriber failed", ex); }
        }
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
        CancellationTokenSource? shutdownCts = null;
        Task? flushTask = null;
        bool flushCompleted = true;
        try
        {
            shutdownCts = new CancellationTokenSource();
            shutdownCts.CancelAfter(TimeSpan.FromMilliseconds(1500));
            var token = shutdownCts.Token;
            flushTask = Task.Run(() => FlushQueuesAsync(token, allowDuringDispose: true));
            flushCompleted = flushTask.Wait(TimeSpan.FromMilliseconds(2200));
            if (!flushCompleted)
            {
                try { shutdownCts.Cancel(); } catch { }
            }
        }
        catch
        {
            // Ignore timeout on shutdown
        }
        finally
        {
            if (shutdownCts is not null)
            {
                if (flushTask is not null && !flushTask.IsCompleted)
                {
                    var ctsToDispose = shutdownCts;
                    _ = flushTask.ContinueWith(
                        static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                        ctsToDispose,
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
                else
                {
                    shutdownCts.Dispose();
                }
            }
        }
        _httpClient.Dispose();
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
