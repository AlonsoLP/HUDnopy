// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/CommunitySync/EdsmSyncClient.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Dedicated EDSM journal uploader, comments, discovery, traffic, and route lookup client.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;
using static HUDnopy.Services.JsonElementExtensions;

namespace HUDnopy.Services;

/// <summary>
/// Dedicated EDSM journal uploader, comments, discovery, traffic, and route lookup client.
/// </summary>
internal sealed class EdsmSyncClient
{
    private const string EdsmJournalEndpoint = "https://www.edsm.net/api-journal-v1";
    private const string EdsmDiscardEndpoint = "https://www.edsm.net/api-journal-v1/discard";
    private const string EdsmGetPositionEndpoint = "https://www.edsm.net/api-logs-v1/get-position";
    private const string EdsmSetCommentEndpoint = "https://www.edsm.net/api-logs-v1/set-comment";
    private const string EdsmGetCommentEndpoint = "https://www.edsm.net/api-logs-v1/get-comment";
    private const string EdsmTrafficEndpoint = "https://www.edsm.net/api-system-v1/traffic";
    private const string EdsmDeathsEndpoint = "https://www.edsm.net/api-system-v1/deaths";

    private static readonly FrozenSet<string> DefaultDiscardEvents = new[]
    {
        "Fileheader", "Music", "ReceiveText", "SendText", "FuelScoop", "HeatWarning",
        "HeatDamage", "ShieldState", "HullDamage", "UnderAttack", "Scanned", "ShipTargeted",
        "SupercruiseEntry", "SupercruiseExit", "ApproachBody", "LeaveBody", "Touchdown",
        "Liftoff", "Shutdown", "StartJump", "ReservoirReplenished"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private sealed record CachedRouteEdsm(RouteSystemEdsmSummary Summary, DateTimeOffset CachedAtUtc);
    private static readonly TimeSpan RouteCacheTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ManualSyncCooldown = TimeSpan.FromSeconds(15);
    private const int MaxQueueSize = 250;
    private const int MaxBatchChunkSize = 100;

    private readonly HttpClient _httpClient;
    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly Func<bool> _isDisposed;
    private readonly Func<CancellationToken> _getLifetimeToken;
    private readonly Action<string> _reportStatus;
    private readonly Lock _queueLock = new();
    private readonly Lock _autoSystemLock = new();
    private readonly List<Dictionary<string, object?>> _queue = new();
    private readonly ConcurrentDictionary<string, CachedRouteEdsm> _routeCache = new(StringComparer.OrdinalIgnoreCase);

    private volatile FrozenSet<string> _discardEvents = DefaultDiscardEvents;
    private int _discardLoaded;
    private int _routeCachePruneLock;
    private int _consecutiveFailures;
    private long _commanderEpoch;
    private long _cooldownUntilTicks;
    private long _lastManualSyncTicks;
    private string _lastAutoSystem = "";

    public event Action<EdsmSystemIntel>? SystemIntelUpdated;
    public event Action<EdsmSystemDiscoveryIntel>? DiscoveryUpdated;

    public EdsmSyncClient(
        HttpClient httpClient,
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        Func<bool> isDisposed,
        Func<CancellationToken> getLifetimeToken,
        Action<string> reportStatus)
    {
        _httpClient = httpClient;
        _configService = configService;
        _fileWatcher = fileWatcher;
        _isDisposed = isDisposed;
        _getLifetimeToken = getLifetimeToken;
        _reportStatus = reportStatus;
    }

    private string EdsmLang()
    {
        lock (ConfigService.StateSyncRoot)
            return _configService.Current.InterfaceLanguage;
    }

    private string EdsmLoc(string key) => SettingsTranslations.ForLanguage(EdsmLang())[key];

    public bool TryBeginAutoFetch(string systemName)
    {
        if (!HttpClientHeaderDefaults.IsValidSystemName(systemName))
            return false;
        lock (_autoSystemLock)
        {
            if (string.Equals(_lastAutoSystem, systemName, StringComparison.OrdinalIgnoreCase))
                return false;
            _lastAutoSystem = systemName;
            return true;
        }
    }

    public void ClearAutoFetchIfMatch(string systemName)
    {
        lock (_autoSystemLock)
        {
            if (string.Equals(_lastAutoSystem, systemName, StringComparison.OrdinalIgnoreCase))
                _lastAutoSystem = "";
        }
    }

    public int GetManualSyncCooldownRemainingSeconds() =>
        HttpClientHeaderDefaults.GetCooldownRemainingSeconds(
            Interlocked.Read(ref _lastManualSyncTicks),
            ManualSyncCooldown,
            Interlocked.Read(ref _cooldownUntilTicks));

    public void MarkManualSyncAttempt() =>
        Interlocked.Exchange(ref _lastManualSyncTicks, DateTimeOffset.UtcNow.UtcTicks);

    public void ResetForCommanderSwitch()
    {
        lock (_queueLock)
        {
            _commanderEpoch++;
            _queue.Clear();
        }
        lock (_autoSystemLock)
            _lastAutoSystem = "";
        Interlocked.Exchange(ref _consecutiveFailures, 0);
        Interlocked.Exchange(ref _lastManualSyncTicks, 0);
    }

    private static readonly string[] SystemPropertyNames = ["StarSystem", "System", "SystemName"];

    public void EnqueueEvent(GameJournalEvent gameEvent, ShipState state)
    {
        if (_discardEvents.Contains(gameEvent.EventType))
            return;

        var payload = CommunitySyncHelpers.SanitizeElementToDictionary(gameEvent.Data, stripEddnForbidden: false);
        bool hasValidSystem = HttpClientHeaderDefaults.IsValidSystemName(state.CurrentSystem);
        bool systemMismatch = false;
        if (payload.TryGetValue("SystemAddress", out object? rawAddr) &&
            rawAddr is long msgAddr &&
            long.TryParse(state.SystemAddress, NumberStyles.Integer, CultureInfo.InvariantCulture, out long stateAddr) &&
            msgAddr != stateAddr)
        {
            systemMismatch = true;
        }
        if (!systemMismatch && hasValidSystem)
        {
            foreach (string sysKey in SystemPropertyNames)
            {
                if (payload.TryGetValue(sysKey, out object? rawSys) &&
                    rawSys is string msgSys &&
                    !string.IsNullOrWhiteSpace(msgSys) &&
                    !string.Equals(msgSys.Trim(), state.CurrentSystem, StringComparison.OrdinalIgnoreCase))
                {
                    systemMismatch = true;
                    break;
                }
            }
        }

        if (!systemMismatch)
        {
            if (hasValidSystem)
                payload["_systemName"] = state.CurrentSystem;
            if (CommunitySyncHelpers.HasFiniteStarPos(state.StarPos))
                payload["_systemCoordinates"] = state.StarPos;
            if (state.Docked && !string.IsNullOrWhiteSpace(state.StationName))
                payload["_stationName"] = state.StationName;
        }
        if (state.ShipId.HasValue)
            payload["_shipId"] = state.ShipId.Value;

        lock (_queueLock)
        {
            _queue.Add(payload);
            if (_queue.Count > MaxQueueSize)
                _queue.RemoveRange(0, _queue.Count - MaxQueueSize);
        }
    }

    public async Task<string?> FlushQueueAsync(AppConfig cfg, ShipState state, CancellationToken ct)
    {
        if (!cfg.EnableEdsmSync || string.IsNullOrWhiteSpace(cfg.EdsmApiKey) ||
            state.IsLegacyGalaxy || CommunitySyncHelpers.IsBetaVersion(state))
            return null;

        if (Interlocked.Read(ref _cooldownUntilTicks) > DateTimeOffset.UtcNow.UtcTicks)
            return null;

        string cmdr = CommunitySyncHelpers.CleanCommanderName(cfg.EdsmCommanderName, state.CommanderName);
        if (string.IsNullOrWhiteSpace(cmdr))
            return null;

        List<Dictionary<string, object?>> batch;
        long flushEpoch;
        lock (_queueLock)
        {
            if (_queue.Count == 0)
                return null;
            flushEpoch = _commanderEpoch;
            batch = new List<Dictionary<string, object?>>(_queue);
            _queue.Clear();
        }

        string apiKey = cfg.EdsmApiKey.Trim();
        int totalUploaded = 0;
        bool anySystemCreated = false;
        int offset = 0;

        try
        {
            await EnsureDiscardListLoadedAsync(ct).ConfigureAwait(false);

            long postDiscardCooldown = Interlocked.Read(ref _cooldownUntilTicks);
            long postDiscardRem = postDiscardCooldown - DateTimeOffset.UtcNow.UtcTicks;
            if (postDiscardRem > 0)
            {
                RequeueBatch(batch, flushEpoch);
                return $"EDSM cooldown ({(int)Math.Ceiling(TimeSpan.FromTicks(postDiscardRem).TotalSeconds)}s)";
            }

            var discardSet = _discardEvents;
            batch.RemoveAll(ev => ev.TryGetValue("event", out object? evObj) && evObj is string evName && discardSet.Contains(evName));
            if (batch.Count == 0)
                return null;

            foreach (var chunk in batch.Chunk(MaxBatchChunkSize))
            {
                ct.ThrowIfCancellationRequested();
                string messageJson = JsonSerializer.Serialize(chunk);
                using var form = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("commanderName", cmdr),
                    new KeyValuePair<string, string>("apiKey", apiKey),
                    new KeyValuePair<string, string>("fromSoftware", CommunitySyncHelpers.SoftwareName),
                    new KeyValuePair<string, string>("fromSoftwareVersion", CommunitySyncHelpers.SoftwareVersion),
                    new KeyValuePair<string, string>("message", messageJson)
                });

                using var resp = await _httpClient.PostHeadersReadAsync(EdsmJournalEndpoint, form, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    int code = (int)resp.StatusCode;
                    if (CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
                    {
                        CommunitySyncHelpers.ApplyRetryAfterCooldown(resp, ref _cooldownUntilTicks, TimeSpan.FromSeconds(30));
                        RequeueBatch(batch.GetRange(offset, batch.Count - offset), flushEpoch);
                    }
                    else if (code >= 500)
                    {
                        ApplyBackoffCooldown();
                        RequeueBatch(batch.GetRange(offset, batch.Count - offset), flushEpoch);
                    }
                    return totalUploaded > 0
                        ? $"EDSM HTTP {code} ({string.Format(LanguageCatalog.GetCulture(EdsmLang()), EdsmLoc("edsmPartialEventsFmt"), totalUploaded)})"
                        : $"EDSM HTTP {code}";
                }

                using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 4 * 1024 * 1024, ct).ConfigureAwait(false);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return EdsmLoc("edsmInvalidResponseMsg");

                int msgNum = GetInt(doc.RootElement, "msgnum") ?? 0;
                if (doc.RootElement.TryGetProperty("events", out var evArr) && evArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var ev in evArr.EnumerateArray())
                    {
                        if (ev.ValueKind == JsonValueKind.Object &&
                            ev.TryGetProperty("systemCreated", out var sc) &&
                            sc.ValueKind == JsonValueKind.True)
                            anySystemCreated = true;
                    }
                }

                if (msgNum == 100)
                {
                    Interlocked.Exchange(ref _consecutiveFailures, 0);
                    totalUploaded += chunk.Length;
                    offset += chunk.Length;
                    continue;
                }

                if (msgNum == 205 || msgNum >= 500)
                {
                    ApplyBackoffCooldown();
                    RequeueBatch(batch.GetRange(offset, batch.Count - offset), flushEpoch);
                }

                string errMsg = GetStr(doc.RootElement, "msg") ?? $"msgnum {msgNum}";
                return $"EDSM: {errMsg}";
            }

            return anySystemCreated ? $"EDSM OK ({totalUploaded} ev · {EdsmLoc("edsmNewSystemBadge")})" : $"EDSM OK ({totalUploaded} ev)";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (offset < batch.Count)
                RequeueBatch(batch.GetRange(offset, batch.Count - offset), flushEpoch);
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            ApplyBackoffCooldown();
            if (offset < batch.Count)
                RequeueBatch(batch.GetRange(offset, batch.Count - offset), flushEpoch);
            return $"EDSM: {AppDiagnosticsLogger.SanitizeText(ex.Message)}";
        }
        catch (Exception ex)
        {
            // Never requeue poison batches that failed serialization or response JSON parsing
            string safeErr = AppDiagnosticsLogger.SanitizeText(ex.Message);
            AppDiagnosticsLogger.Warn("CommunitySync.EDSM", $"Dropped unprocessable EDSM batch ({batch.Count - offset}): {safeErr}");
            return $"EDSM: {safeErr}";
        }
    }

    public async Task<(bool Success, string Summary)> VerifyPositionOrSystemAsync(AppConfig cfg, ShipState state, CancellationToken ct)
    {
        if (_isDisposed())
            return (false, "EDSM disposed.");
        if (!cfg.EnableEdsmSync)
            return (false, EdsmLoc("edsmDisabledMsg"));
        if (Interlocked.Read(ref _cooldownUntilTicks) > DateTimeOffset.UtcNow.UtcTicks)
            return (false, EdsmLoc("edsmRateLimitedMsg"));

        if (!string.IsNullOrWhiteSpace(cfg.EdsmApiKey))
        {
            string cmdr = CommunitySyncHelpers.CleanCommanderName(cfg.EdsmCommanderName, state.CommanderName);
            if (string.IsNullOrWhiteSpace(cmdr))
                return (false, EdsmLoc("edsmNoCmdrMsg"));

            MarkManualSyncAttempt();
            try
            {
                using var form = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("commanderName", cmdr),
                    new KeyValuePair<string, string>("apiKey", cfg.EdsmApiKey.Trim())
                });
                using var resp = await _httpClient.PostHeadersReadAsync(EdsmGetPositionEndpoint, form, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    if (CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
                        CommunitySyncHelpers.ApplyRetryAfterCooldown(resp, ref _cooldownUntilTicks, TimeSpan.FromSeconds(30));
                    return (false, $"EDSM HTTP {(int)resp.StatusCode}");
                }

                using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 256 * 1024, ct).ConfigureAwait(false);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return (false, EdsmLoc("edsmInvalidResponseMsg"));

                int msgNum = GetInt(doc.RootElement, "msgnum") ?? 0;
                if (msgNum == 100)
                {
                    Interlocked.Exchange(ref _consecutiveFailures, 0);
                    string? sys = GetStr(doc.RootElement, "system");
                    string okSummary = string.IsNullOrWhiteSpace(sys) ? "EDSM OK" : $"EDSM OK ({sys})";
                    return (true, okSummary);
                }

                string errMsg = GetStr(doc.RootElement, "msg") ?? $"msgnum {msgNum}";
                return (false, $"EDSM: {errMsg}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                ApplyBackoffCooldown();
                return (false, $"EDSM: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
            }
            catch (Exception ex)
            {
                return (false, $"EDSM: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
            }
        }

        if (HttpClientHeaderDefaults.IsValidSystemName(state.CurrentSystem))
        {
            MarkManualSyncAttempt();
            var disc = await FetchDiscoveryAndFactionsAsync(state.CurrentSystem, ct).ConfigureAwait(false);
            if (disc is not null)
                return (true, $"EDSM OK ({state.CurrentSystem})");
        }

        return (false, EdsmLoc("edsmMissingApiKeyReadOnlyMsg"));
    }

    public async Task<bool> SetSystemCommentAsync(string systemName, string comment, CancellationToken ct = default)
    {
        if (_isDisposed() || Interlocked.Read(ref _cooldownUntilTicks) > DateTimeOffset.UtcNow.UtcTicks)
            return false;

        bool enableEdsm;
        string rawApiKey;
        string configuredCmdr;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            enableEdsm = cfg.EnableEdsmSync;
            rawApiKey = cfg.EdsmApiKey;
            configuredCmdr = cfg.EdsmCommanderName;
        }
        string cleanSys = (systemName ?? "").Trim();
        if (!enableEdsm || string.IsNullOrWhiteSpace(rawApiKey) || !HttpClientHeaderDefaults.IsValidSystemName(cleanSys))
            return false;

        string cmdr = CommunitySyncHelpers.CleanCommanderName(configuredCmdr, _fileWatcher.State.CommanderName);
        if (string.IsNullOrWhiteSpace(cmdr))
            return false;

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _getLifetimeToken());
            using var form = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("commanderName", cmdr),
                new KeyValuePair<string, string>("apiKey", rawApiKey.Trim()),
                new KeyValuePair<string, string>("systemName", cleanSys),
                new KeyValuePair<string, string>("comment", comment ?? "")
            });
            using var resp = await _httpClient.PostHeadersReadAsync(EdsmSetCommentEndpoint, form, linkedCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if (CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
                    CommunitySyncHelpers.ApplyRetryAfterCooldown(resp, ref _cooldownUntilTicks, TimeSpan.FromSeconds(30));
                return false;
            }

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 256 * 1024, linkedCts.Token).ConfigureAwait(false);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && (GetInt(doc.RootElement, "msgnum") ?? 0) == 100)
            {
                _reportStatus($"EDSM nota sincronizada ({cleanSys})");
                return true;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Ignore transient network failures
        }
        return false;
    }

    public async Task<EdsmSystemIntel?> FetchSystemIntelAsync(string systemName, CancellationToken ct = default)
    {
        bool enableEdsm;
        string rawApiKey;
        string configuredCmdr;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            enableEdsm = cfg.EnableEdsmSync;
            rawApiKey = cfg.EdsmApiKey;
            configuredCmdr = cfg.EdsmCommanderName;
        }
        if (_isDisposed() ||
            !enableEdsm ||
            !HttpClientHeaderDefaults.IsValidSystemName(systemName) ||
            Interlocked.Read(ref _cooldownUntilTicks) > DateTimeOffset.UtcNow.UtcTicks)
            return null;

        string cleanSys = systemName.Trim();
        int trafficDay = 0, trafficWeek = 0, deathsDay = 0, deathsWeek = 0;
        string remoteComment = "";
        long startEpoch;
        lock (_queueLock)
            startEpoch = _commanderEpoch;

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _getLifetimeToken());
            CancellationToken effectiveCt = linkedCts.Token;

            string encSys = Uri.EscapeDataString(cleanSys);
            var trafficTask = _httpClient.GetAsync($"{EdsmTrafficEndpoint}?systemName={encSys}", HttpCompletionOption.ResponseHeadersRead, effectiveCt);
            var deathsTask = _httpClient.GetAsync($"{EdsmDeathsEndpoint}?systemName={encSys}", HttpCompletionOption.ResponseHeadersRead, effectiveCt);

            Task<HttpResponseMessage>? commentTask = null;
            var (hideLoc, _, hideCmdr, _) = CommunitySyncHelpers.CaptureGlobalPrivacyFlags(_configService);
            if (!hideLoc && !hideCmdr && enableEdsm && !string.IsNullOrWhiteSpace(rawApiKey))
            {
                string cmdr = CommunitySyncHelpers.CleanCommanderName(configuredCmdr, _fileWatcher.State.CommanderName);
                if (!string.IsNullOrWhiteSpace(cmdr))
                {
                    var form = new FormUrlEncodedContent(new[]
                    {
                        new KeyValuePair<string, string>("commanderName", cmdr),
                        new KeyValuePair<string, string>("apiKey", rawApiKey.Trim()),
                        new KeyValuePair<string, string>("systemName", cleanSys)
                    });
                    commentTask = PostAndDisposeFormAsync(EdsmGetCommentEndpoint, form, effectiveCt);
                }
            }

            Task<HttpResponseMessage>[] pending = commentTask is not null
                ? [trafficTask, deathsTask, commentTask]
                : [trafficTask, deathsTask];

            await AwaitAllOrDisposeResponsesAsync(pending).ConfigureAwait(false);

            using var tResp = await trafficTask.ConfigureAwait(false);
            using var dResp = await deathsTask.ConfigureAwait(false);
            using var cResp = commentTask is not null ? await commentTask.ConfigureAwait(false) : null;

            ApplyRetryableCooldowns(tResp, dResp, cResp);

            if (!tResp.IsSuccessStatusCode && !dResp.IsSuccessStatusCode && cResp is not { IsSuccessStatusCode: true })
                return null;

            if (tResp.IsSuccessStatusCode)
            {
                using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(tResp.Content, 1024 * 1024, effectiveCt).ConfigureAwait(false);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("traffic", out var tr) &&
                    tr.ValueKind == JsonValueKind.Object)
                {
                    trafficDay = GetInt(tr, "day") ?? 0;
                    trafficWeek = GetInt(tr, "week") ?? 0;
                }
            }

            if (dResp.IsSuccessStatusCode)
            {
                using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(dResp.Content, 1024 * 1024, effectiveCt).ConfigureAwait(false);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("deaths", out var dt) &&
                    dt.ValueKind == JsonValueKind.Object)
                {
                    deathsDay = GetInt(dt, "day") ?? 0;
                    deathsWeek = GetInt(dt, "week") ?? 0;
                }
            }

            if (cResp is { IsSuccessStatusCode: true })
            {
                long currentEpoch;
                lock (_queueLock)
                    currentEpoch = _commanderEpoch;
                if (currentEpoch == startEpoch)
                {
                    using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(cResp.Content, 1024 * 1024, effectiveCt).ConfigureAwait(false);
                    remoteComment = GetStr(doc.RootElement, "comment") ?? "";
                }
            }

            if (_isDisposed() || !_configService.Current.EnableEdsmSync || _fileWatcher.IsReplayMode)
                return null;

            var intel = new EdsmSystemIntel(cleanSys, trafficDay, trafficWeek, deathsDay, deathsWeek, remoteComment);
            RaiseSystemIntelUpdated(intel);
            return intel;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.ExternalFailure("CommunitySync.EDSM", $"EDSM system intel query failed for '{systemName}'", ex);
            return null;
        }
    }

    public async Task<EdsmSystemDiscoveryIntel?> FetchDiscoveryAndFactionsAsync(string systemName, CancellationToken ct = default)
    {
        bool enableEdsm;
        lock (ConfigService.StateSyncRoot)
            enableEdsm = _configService.Current.EnableEdsmSync;
        if (_isDisposed() ||
            !enableEdsm ||
            !HttpClientHeaderDefaults.IsValidSystemName(systemName) ||
            Interlocked.Read(ref _cooldownUntilTicks) > DateTimeOffset.UtcNow.UtcTicks)
            return null;

        string cleanSys = systemName.Trim();
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _getLifetimeToken());
            CancellationToken effectiveCt = linkedCts.Token;

            string encSys = Uri.EscapeDataString(cleanSys);
            var sysTask = _httpClient.GetAsync($"https://www.edsm.net/api-v1/system?systemName={encSys}&showInformation=1", HttpCompletionOption.ResponseHeadersRead, effectiveCt);
            var bodiesTask = _httpClient.GetAsync($"https://www.edsm.net/api-system-v1/bodies?systemName={encSys}", HttpCompletionOption.ResponseHeadersRead, effectiveCt);
            var factionsTask = _httpClient.GetAsync($"https://www.edsm.net/api-system-v1/factions?systemName={encSys}", HttpCompletionOption.ResponseHeadersRead, effectiveCt);

            Task<HttpResponseMessage>[] pending = [sysTask, bodiesTask, factionsTask];
            await AwaitAllOrDisposeResponsesAsync(pending).ConfigureAwait(false);

            using var sResp = await sysTask.ConfigureAwait(false);
            using var bResp = await bodiesTask.ConfigureAwait(false);
            using var fResp = await factionsTask.ConfigureAwait(false);

            ApplyRetryableCooldowns(sResp, bResp, fResp);

            if (!sResp.IsSuccessStatusCode)
                return null;

            bool isKnown = false;
            string controllingFaction = "";
            {
                using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(sResp.Content, 2 * 1024 * 1024, effectiveCt).ConfigureAwait(false);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("name", out var np) &&
                    np.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(np.GetString()))
                {
                    isKnown = true;
                    if (doc.RootElement.TryGetProperty("information", out var info) && info.ValueKind == JsonValueKind.Object)
                        controllingFaction = GetStr(info, "faction") ?? "";
                }
            }

            int knownBodies = 0;
            long estValue = 0;
            var edsmBodies = new List<SpanshBodySummary>();
            if (bResp.IsSuccessStatusCode)
            {
                using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(bResp.Content, 4 * 1024 * 1024, effectiveCt).ConfigureAwait(false);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("bodies", out var bArr) &&
                    bArr.ValueKind == JsonValueKind.Array)
                {
                    knownBodies = bArr.GetArrayLength();
                    foreach (var b in bArr.EnumerateArray())
                    {
                        if (b.ValueKind != JsonValueKind.Object)
                            continue;
                        string bName = GetStr(b, "name") ?? "";
                        string subType = GetStr(b, "subType") ?? GetStr(b, "type") ?? "";
                        string terra = GetStr(b, "terraformingState") ?? "";
                        bool isTerraformable = terra.Contains("Terraformable", StringComparison.OrdinalIgnoreCase);
                        estValue += EstimateBodyValue(subType, isTerraformable);
                        if (!string.IsNullOrWhiteSpace(bName))
                        {
                            double? gravG = GetDouble(b, "gravity");
                            bool? landable = b.TryGetProperty("isLandable", out var lp) && lp.ValueKind is JsonValueKind.True or JsonValueKind.False
                                ? lp.GetBoolean()
                                : null;
                            bool hasRings = b.TryGetProperty("rings", out var rp) && rp.ValueKind == JsonValueKind.Array && rp.GetArrayLength() > 0;
                            edsmBodies.Add(new SpanshBodySummary(
                                bName,
                                subType,
                                GetDouble(b, "distanceToArrival"),
                                landable,
                                GetInt(b, "bodyId"),
                                gravG.HasValue ? gravG.Value * JournalEventHelpers.StandardGravityMs2 : null,
                                GetDouble(b, "surfaceTemperature"),
                                GetStr(b, "atmosphereType"),
                                HasRings: hasRings));
                        }
                    }
                }
            }

            var factions = new List<SystemFactionItem>();
            if (fResp.IsSuccessStatusCode)
            {
                using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(fResp.Content, 2 * 1024 * 1024, effectiveCt).ConfigureAwait(false);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (string.IsNullOrWhiteSpace(controllingFaction) &&
                        doc.RootElement.TryGetProperty("controllingFaction", out var cf) &&
                        cf.ValueKind == JsonValueKind.Object)
                    {
                        controllingFaction = GetStr(cf, "name") ?? "";
                    }

                    if (doc.RootElement.TryGetProperty("factions", out var fArr) && fArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var f in fArr.EnumerateArray())
                        {
                            if (f.ValueKind != JsonValueKind.Object)
                                continue;
                            string fName = GetStr(f, "name") ?? "";
                            if (string.IsNullOrWhiteSpace(fName)) continue;
                            double inf = Math.Round(Math.Clamp((GetDouble(f, "influence") ?? 0) * 100.0, 0.0, 100.0), 1);
                            factions.Add(new SystemFactionItem
                            {
                                Name = fName,
                                InfluencePercent = inf,
                                FactionState = GetStr(f, "state") ?? "None",
                                Government = GetStr(f, "government") ?? "",
                                Allegiance = GetStr(f, "allegiance") ?? "",
                                DataSource = "EDSM"
                            });
                        }
                    }
                }
            }

            if (_isDisposed() || !_configService.Current.EnableEdsmSync || _fileWatcher.IsReplayMode)
                return null;

            var intel = new EdsmSystemDiscoveryIntel
            {
                SystemName = cleanSys,
                IsKnownInEdsm = isKnown,
                KnownBodiesCount = knownBodies,
                EstimatedScanValue = estValue,
                ControllingFaction = controllingFaction,
                Factions = factions.OrderByDescending(static f => f.InfluencePercent).ToList(),
                FetchedAtUtc = DateTimeOffset.UtcNow
            };

            if (!_fileWatcher.IsReplayMode)
            {
                _fileWatcher.ApplyCapiEnrichment(state =>
                {
                    if (!_fileWatcher.IsReplayMode &&
                        string.Equals(state.CurrentSystem, cleanSys, StringComparison.OrdinalIgnoreCase))
                    {
                        state.EdsmDiscoveryIntel = intel;
                        if (state.SystemFactions.Count == 0 && intel.Factions.Count > 0)
                            state.SystemFactions = intel.Factions.Select(static f => f.Snapshot()).ToList();
                    }
                });
                var currentState = _fileWatcher.State;
                if (!_fileWatcher.IsReplayMode &&
                    edsmBodies.Count > 0 &&
                    string.Equals(currentState.CurrentSystem, cleanSys, StringComparison.OrdinalIgnoreCase))
                {
                    _fileWatcher.SyncEdsmSystemBodies(cleanSys, currentState.SystemAddress, edsmBodies);
                }
            }

            if (!_isDisposed() && _configService.Current.EnableEdsmSync)
                RaiseDiscoveryUpdated(intel);
            return intel;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public async Task<RouteSystemEdsmSummary?> LookupRouteSystemAsync(string systemName, CancellationToken ct = default)
    {
        bool enableEdsm;
        lock (ConfigService.StateSyncRoot)
            enableEdsm = _configService.Current.EnableEdsmSync;
        if (_isDisposed() ||
            !enableEdsm ||
            !HttpClientHeaderDefaults.IsValidSystemName(systemName) ||
            Interlocked.Read(ref _cooldownUntilTicks) > DateTimeOffset.UtcNow.UtcTicks)
            return null;

        string key = systemName.Trim();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (_routeCache.TryGetValue(key, out var cached) && now - cached.CachedAtUtc < RouteCacheTtl)
            return cached.Summary;
        if (_routeCache.Count >= 250 && Interlocked.CompareExchange(ref _routeCachePruneLock, 1, 0) == 0)
        {
            try
            {
                foreach (var kv in _routeCache)
                {
                    if (now - kv.Value.CachedAtUtc >= RouteCacheTtl)
                        _routeCache.TryRemove(kv);
                }
                if (_routeCache.Count >= 250)
                {
                    int removed = 0;
                    foreach (var kv in _routeCache)
                    {
                        if (removed >= 50)
                            break;
                        if (_routeCache.TryRemove(kv))
                            removed++;
                    }
                }
            }
            finally
            {
                Volatile.Write(ref _routeCachePruneLock, 0);
            }
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _getLifetimeToken());
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            var token = timeoutCts.Token;

            string encSys = Uri.EscapeDataString(key);
            var sysTask = _httpClient.GetAsync($"https://www.edsm.net/api-v1/system?systemName={encSys}&showInformation=1", HttpCompletionOption.ResponseHeadersRead, token);
            var bodiesTask = _httpClient.GetAsync($"https://www.edsm.net/api-system-v1/bodies?systemName={encSys}", HttpCompletionOption.ResponseHeadersRead, token);
            var stationsTask = _httpClient.GetAsync($"https://www.edsm.net/api-system-v1/stations?systemName={encSys}", HttpCompletionOption.ResponseHeadersRead, token);
            Task<HttpResponseMessage>[] pending = [sysTask, bodiesTask, stationsTask];
            await AwaitAllOrDisposeResponsesAsync(pending).ConfigureAwait(false);

            using var sResp = await sysTask.ConfigureAwait(false);
            using var bResp = await bodiesTask.ConfigureAwait(false);
            using var stResp = await stationsTask.ConfigureAwait(false);

            ApplyRetryableCooldowns(sResp, bResp, stResp);

            if (!sResp.IsSuccessStatusCode)
                return null;

            bool isKnown = false;
            string allegiance = "", government = "", economy = "", security = "", faction = "";
            long population = 0;

            {
                using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(sResp.Content, 2 * 1024 * 1024, token).ConfigureAwait(false);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("name", out var np) &&
                    np.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(np.GetString()))
                {
                    isKnown = true;
                    if (doc.RootElement.TryGetProperty("information", out var info) && info.ValueKind == JsonValueKind.Object)
                    {
                        allegiance = GetStr(info, "allegiance") ?? "";
                        government = GetStr(info, "government") ?? "";
                        economy = GetStr(info, "economy") ?? "";
                        security = GetStr(info, "security") ?? "";
                        faction = GetStr(info, "faction") ?? "";
                        population = GetLong(info, "population") ?? 0;
                    }
                }
            }

            int bodyCount = 0;
            var notables = new List<string>();
            if (bResp.IsSuccessStatusCode)
            {
                using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(bResp.Content, 4 * 1024 * 1024, token).ConfigureAwait(false);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("bodies", out var bArr) &&
                    bArr.ValueKind == JsonValueKind.Array)
                {
                    bodyCount = bArr.GetArrayLength();
                    foreach (var b in bArr.EnumerateArray())
                    {
                        if (b.ValueKind != JsonValueKind.Object)
                            continue;
                        string sub = GetStr(b, "subType") ?? "";
                        if (sub.Contains("Earth-like", StringComparison.OrdinalIgnoreCase) ||
                            sub.Contains("Water world", StringComparison.OrdinalIgnoreCase) ||
                            sub.Contains("Ammonia world", StringComparison.OrdinalIgnoreCase))
                        {
                            string bn = GetStr(b, "name") ?? "";
                            if (!string.IsNullOrWhiteSpace(bn))
                                notables.Add($"{bn} ({sub})");
                        }
                    }
                }
            }

            int stationCount = 0;
            var topStations = new List<string>();
            if (stResp.IsSuccessStatusCode)
            {
                using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(stResp.Content, 2 * 1024 * 1024, token).ConfigureAwait(false);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("stations", out var stArr) &&
                    stArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var st in stArr.EnumerateArray())
                    {
                        if (st.ValueKind != JsonValueKind.Object)
                            continue;
                        string stType = GetStr(st, "type") ?? "";
                        if (stType.Contains("Fleet Carrier", StringComparison.OrdinalIgnoreCase))
                            continue;
                        stationCount++;
                        if (topStations.Count < 4)
                        {
                            string sn = GetStr(st, "name") ?? "";
                            if (!string.IsNullOrWhiteSpace(sn))
                                topStations.Add(sn);
                        }
                    }
                }
            }

            var summary = new RouteSystemEdsmSummary(
                key,
                isKnown,
                allegiance,
                government,
                economy,
                security,
                population,
                faction,
                bodyCount,
                stationCount,
                string.Join(", ", topStations),
                string.Join(", ", notables.Take(4)));
            if (bResp.IsSuccessStatusCode && stResp.IsSuccessStatusCode)
                _routeCache[key] = new CachedRouteEdsm(summary, now);
            return summary;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public async Task<string> QueryStationsSummaryAsync(string systemName, CancellationToken ct = default)
    {
        if (_isDisposed())
            return "CommunitySync disposed.";
        bool enableEdsm;
        lock (ConfigService.StateSyncRoot)
            enableEdsm = _configService.Current.EnableEdsmSync;
        if (!enableEdsm)
            return "EDSM integration is disabled in Settings -> Integrations.";
        if (Interlocked.Read(ref _cooldownUntilTicks) > DateTimeOffset.UtcNow.UtcTicks)
            return "EDSM is temporarily cooling down due to rate limits.";

        string sys = (string.IsNullOrWhiteSpace(systemName) ? _fileWatcher.State.CurrentSystem : systemName).Trim();
        if (!HttpClientHeaderDefaults.IsValidSystemName(sys))
            return "Current star system is unavailable.";

        try
        {
            string url = $"https://www.edsm.net/api-system-v1/stations?systemName={Uri.EscapeDataString(sys)}";
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _getLifetimeToken());
            using var resp = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token).ConfigureAwait(false);
            if (CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
                CommunitySyncHelpers.ApplyRetryAfterCooldown(resp, ref _cooldownUntilTicks, TimeSpan.FromSeconds(30));
            if (!resp.IsSuccessStatusCode)
                return $"EDSM stations HTTP {(int)resp.StatusCode} for {sys}.";

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 2 * 1024 * 1024, linkedCts.Token).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("stations", out var arr) ||
                arr.ValueKind != JsonValueKind.Array ||
                arr.GetArrayLength() == 0)
                return $"No stations recorded in EDSM for {sys}.";

            var list = new List<string>();
            foreach (var st in arr.EnumerateArray())
            {
                if (list.Count >= 12) break;
                if (st.ValueKind != JsonValueKind.Object) continue;
                string name = GetStr(st, "name") ?? "";
                if (string.IsNullOrWhiteSpace(name)) continue;
                string type = GetStr(st, "type") ?? "";
                double dist = GetDouble(st, "distanceToArrival") ?? 0;
                bool hasShipyard = st.TryGetProperty("haveShipyard", out var hs) && hs.ValueKind == JsonValueKind.True;
                bool hasOutfitting = st.TryGetProperty("haveOutfitting", out var ho) && ho.ValueKind == JsonValueKind.True;
                bool hasMarket = st.TryGetProperty("haveMarket", out var hm) && hm.ValueKind == JsonValueKind.True;
                var tags = new List<string>();
                if (hasMarket) tags.Add("Market");
                if (hasShipyard) tags.Add("Shipyard");
                if (hasOutfitting) tags.Add("Outfitting");
                list.Add($"{name} ({type}, {dist:0} ls{(tags.Count > 0 ? ", " + string.Join("/", tags) : "")})");
            }
            return $"EDSM stations in {sys} ({arr.GetArrayLength()} total): {string.Join(" | ", list)}";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return "EDSM query cancelled.";
        }
        catch (ObjectDisposedException)
        {
            return "CommunitySync disposed.";
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.ExternalFailure("CommunitySync.EDSM", $"EDSM stations query failed for '{sys}'", ex);
            return $"EDSM stations error for {sys}: {AppDiagnosticsLogger.SanitizeText(ex.Message)}";
        }
    }

    public async Task<string> QueryNearbySystemsSummaryAsync(string param, CancellationToken ct = default)
    {
        if (_isDisposed())
            return "CommunitySync disposed.";
        bool enableEdsm;
        lock (ConfigService.StateSyncRoot)
            enableEdsm = _configService.Current.EnableEdsmSync;
        if (!enableEdsm)
            return "EDSM integration is disabled in Settings -> Integrations.";
        if (Interlocked.Read(ref _cooldownUntilTicks) > DateTimeOffset.UtcNow.UtcTicks)
            return "EDSM is temporarily cooling down due to rate limits.";

        string[] parts = (param ?? "").Split(['|', ':'], 2, StringSplitOptions.TrimEntries);
        string sys = (parts.Length >= 1 && !string.IsNullOrWhiteSpace(parts[0]) ? parts[0] : _fileWatcher.State.CurrentSystem).Trim();
        if (!HttpClientHeaderDefaults.IsValidSystemName(sys))
            return "Current star system is unavailable.";

        double radius = parts.Length == 2 &&
                        double.TryParse(parts[1].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double r) &&
                        double.IsFinite(r)
            ? Math.Clamp(r, 5, 100)
            : 20;

        try
        {
            string url = $"https://www.edsm.net/api-v1/sphere-systems?systemName={Uri.EscapeDataString(sys)}&radius={radius.ToString("0", CultureInfo.InvariantCulture)}&showInformation=1";
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _getLifetimeToken());
            using var resp = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token).ConfigureAwait(false);
            if (CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
                CommunitySyncHelpers.ApplyRetryAfterCooldown(resp, ref _cooldownUntilTicks, TimeSpan.FromSeconds(30));
            if (!resp.IsSuccessStatusCode)
                return $"EDSM sphere-systems HTTP {(int)resp.StatusCode} for {sys}.";

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 4 * 1024 * 1024, linkedCts.Token).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return $"No nearby systems found in EDSM within {radius:0} LY of {sys}.";

            var nearby = new List<(string Name, double Dist, string Eco)>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string name = GetStr(item, "name") ?? "";
                double dist = GetDouble(item, "distance") ?? 0;
                if (string.IsNullOrWhiteSpace(name) || string.Equals(name, sys, StringComparison.OrdinalIgnoreCase))
                    continue;
                string eco = item.TryGetProperty("information", out var info) && info.ValueKind == JsonValueKind.Object
                    ? (GetStr(info, "economy") ?? "")
                    : "";
                nearby.Add((name, dist, eco));
            }

            var top = nearby.OrderBy(static x => x.Dist).Take(12)
                .Select(static x => $"{x.Name} ({x.Dist:0.0} LY{(string.IsNullOrWhiteSpace(x.Eco) ? "" : ", " + x.Eco)})");
            return $"EDSM systems within {radius:0} LY of {sys} ({nearby.Count} found): {string.Join(" | ", top)}";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return "EDSM query cancelled.";
        }
        catch (ObjectDisposedException)
        {
            return "CommunitySync disposed.";
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.ExternalFailure("CommunitySync.EDSM", $"EDSM nearby systems query failed for '{sys}'", ex);
            return $"EDSM sphere-systems error for {sys}: {AppDiagnosticsLogger.SanitizeText(ex.Message)}";
        }
    }

    public async Task<(double X, double Y, double Z)?> FetchSystemCoordinatesAsync(string systemName, CancellationToken ct = default)
    {
        bool enableEdsm;
        lock (ConfigService.StateSyncRoot)
            enableEdsm = _configService.Current.EnableEdsmSync;
        if (_isDisposed() || !enableEdsm || !HttpClientHeaderDefaults.IsValidSystemName(systemName))
            return null;

        string cleanSys = systemName.Trim();
        var curState = _fileWatcher.State;
        if (string.Equals(cleanSys, curState.CurrentSystem, StringComparison.OrdinalIgnoreCase) &&
            CommunitySyncHelpers.HasFiniteStarPos(curState.StarPos))
        {
            var sp = curState.StarPos!;
            return (sp[0], sp[1], sp[2]);
        }

        if (Interlocked.Read(ref _cooldownUntilTicks) > DateTimeOffset.UtcNow.UtcTicks)
            return null;

        try
        {
            string url = $"https://www.edsm.net/api-v1/system?systemName={Uri.EscapeDataString(cleanSys)}&showCoordinates=1";
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _getLifetimeToken());
            using var resp = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token).ConfigureAwait(false);
            if (CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
                CommunitySyncHelpers.ApplyRetryAfterCooldown(resp, ref _cooldownUntilTicks, TimeSpan.FromSeconds(30));
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 1024 * 1024, linkedCts.Token).ConfigureAwait(false);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("coords", out var c) &&
                c.ValueKind == JsonValueKind.Object &&
                c.TryGetProperty("x", out var xp) && xp.ValueKind == JsonValueKind.Number && xp.TryGetDouble(out double x) && double.IsFinite(x) &&
                c.TryGetProperty("y", out var yp) && yp.ValueKind == JsonValueKind.Number && yp.TryGetDouble(out double y) && double.IsFinite(y) &&
                c.TryGetProperty("z", out var zp) && zp.ValueKind == JsonValueKind.Number && zp.TryGetDouble(out double z) && double.IsFinite(z))
            {
                return (x, y, z);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
        }
        return null;
    }

    public async Task<string> QuerySystemSummaryAsync(string systemName, CancellationToken ct = default, bool hideLocation = false)
    {
        if (_isDisposed())
            return "CommunitySync disposed.";
        bool enableEdsm;
        lock (ConfigService.StateSyncRoot)
            enableEdsm = _configService.Current.EnableEdsmSync;
        if (!enableEdsm)
            return "EDSM integration is disabled in Settings -> Integrations.";
        if (Interlocked.Read(ref _cooldownUntilTicks) > DateTimeOffset.UtcNow.UtcTicks)
            return "EDSM is temporarily cooling down due to rate limits.";
        string cleanSys = (systemName ?? "").Trim();
        if (!HttpClientHeaderDefaults.IsValidSystemName(cleanSys))
            return EdsmLoc("edsmEmptySystemMsg");

        try
        {
            string encoded = Uri.EscapeDataString(cleanSys);
            string sysUrl = $"https://www.edsm.net/api-v1/system?systemName={encoded}&showInformation=1&showCoordinates=1&showPrimaryStar=1";
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _getLifetimeToken());
            using var resp = await _httpClient.GetAsync(sysUrl, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token).ConfigureAwait(false);
            if (CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
                CommunitySyncHelpers.ApplyRetryAfterCooldown(resp, ref _cooldownUntilTicks, TimeSpan.FromSeconds(30));
            if (!resp.IsSuccessStatusCode)
                return string.Format(LanguageCatalog.GetCulture(EdsmLang()), EdsmLoc("edsmHttpStatusFmt"), (int)resp.StatusCode, cleanSys);

            using var doc = await HttpClientHeaderDefaults.TryReadBoundedJsonAsync(resp.Content, 1024 * 1024, linkedCts.Token).ConfigureAwait(false);
            if (doc is null ||
                doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("name", out var np) ||
                np.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(np.GetString()))
            {
                return string.Format(LanguageCatalog.GetCulture(EdsmLang()), EdsmLoc("edsmSystemNotFoundFmt"), cleanSys);
            }
            var root = doc.RootElement;
            string name = np.GetString() ?? cleanSys;

            string distText = "";
            var curState = _fileWatcher.State;
            if (!hideLocation &&
                root.TryGetProperty("coords", out var c) && c.ValueKind == JsonValueKind.Object &&
                CommunitySyncHelpers.HasFiniteStarPos(curState.StarPos) &&
                c.TryGetProperty("x", out var xp) && xp.ValueKind == JsonValueKind.Number && xp.TryGetDouble(out double cx) && double.IsFinite(cx) &&
                c.TryGetProperty("y", out var yp) && yp.ValueKind == JsonValueKind.Number && yp.TryGetDouble(out double cy) && double.IsFinite(cy) &&
                c.TryGetProperty("z", out var zp) && zp.ValueKind == JsonValueKind.Number && zp.TryGetDouble(out double cz) && double.IsFinite(cz))
            {
                var curPos = curState.StarPos!;
                double dx = cx - curPos[0];
                double dy = cy - curPos[1];
                double dz = cz - curPos[2];
                double ly = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                if (double.IsFinite(ly))
                {
                    string edsmLangDist = EdsmLang();
                    var cultDist = LanguageCatalog.GetCulture(edsmLangDist);
                    distText = string.Format(cultDist, SettingsTranslations.ForLanguage(edsmLangDist)["edsmDistanceFromFmt"], curState.CurrentSystem, ly.ToString("0.0", cultDist));
                }
            }

            var parts = new List<string> { $"Sistema: {name}" };
            if (!string.IsNullOrWhiteSpace(distText)) parts.Add(distText);

            if (root.TryGetProperty("primaryStar", out var star) && star.ValueKind == JsonValueKind.Object)
            {
                string sType = star.TryGetProperty("type", out var st) && st.ValueKind == JsonValueKind.String
                    ? st.GetString() ?? ""
                    : "";
                bool scoop = star.TryGetProperty("isScoopable", out var sc) && sc.ValueKind == JsonValueKind.True;
                if (!string.IsNullOrWhiteSpace(sType))
                {
                    string scoopText = EdsmLoc(scoop ? "edsmScoopableLabel" : "edsmNonScoopableLabel");
                    parts.Add(string.Format(LanguageCatalog.GetCulture(EdsmLang()), EdsmLoc("edsmPrimaryStarFmt"), sType, scoopText));
                }
            }

            if (root.TryGetProperty("information", out var info) && info.ValueKind == JsonValueKind.Object)
            {
                string edsmLang = EdsmLang();
                var expT = ExplorationTranslations.ForLanguage(edsmLang);
                var cult = LanguageCatalog.GetCulture(edsmLang);
                if (info.TryGetProperty("allegiance", out var al) && al.ValueKind == JsonValueKind.String) parts.Add($"{expT["routeFieldAllegiance"]}: {al.GetString()}");
                if (info.TryGetProperty("government", out var gv) && gv.ValueKind == JsonValueKind.String) parts.Add($"{expT["routeFieldGovernment"]}: {gv.GetString()}");
                if (info.TryGetProperty("economy", out var ec) && ec.ValueKind == JsonValueKind.String) parts.Add($"{expT["routeFieldEconomy"]}: {ec.GetString()}");
                if (info.TryGetProperty("security", out var se) && se.ValueKind == JsonValueKind.String) parts.Add($"{expT["routeFieldSecurity"]}: {se.GetString()}");
                if (info.TryGetProperty("population", out var po) && po.ValueKind == JsonValueKind.Number && po.TryGetInt64(out long pop) && pop > 0) parts.Add($"{expT["routeFieldPopulation"]}: {pop.ToString("N0", cult)}");
                if (info.TryGetProperty("faction", out var fa) && fa.ValueKind == JsonValueKind.String) parts.Add($"{expT["routeFieldControllingFaction"]}: {fa.GetString()}");
            }

            return string.Join(" | ", parts);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return "EDSM query cancelled.";
        }
        catch (ObjectDisposedException)
        {
            return "CommunitySync disposed.";
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.ExternalFailure("CommunitySync.EDSM", $"EDSM system summary query failed for '{cleanSys}'", ex);
            return $"EDSM error for {cleanSys}: {AppDiagnosticsLogger.SanitizeText(ex.Message)}";
        }
    }

    private void RaiseSystemIntelUpdated(EdsmSystemIntel intel)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(SystemIntelUpdated))
        {
            try { handler(intel); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("CommunitySync.EDSM", $"SystemIntelUpdated subscriber failed: {ex.Message}"); }
        }
    }

    private void RaiseDiscoveryUpdated(EdsmSystemDiscoveryIntel intel)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(DiscoveryUpdated))
        {
            try { handler(intel); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("CommunitySync.EDSM", $"DiscoveryUpdated subscriber failed: {ex.Message}"); }
        }
    }

    private void ApplyBackoffCooldown()
    {
        int failures = Interlocked.Increment(ref _consecutiveFailures);
        int delaySeconds = Math.Min(120, 5 << Math.Min(failures - 1, 4));
        CommunitySyncHelpers.ExtendCooldownUntil(ref _cooldownUntilTicks, DateTimeOffset.UtcNow.AddSeconds(delaySeconds).UtcTicks);
    }

    private async Task EnsureDiscardListLoadedAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _discardLoaded) != 0)
            return;
        try
        {
            using var resp = await _httpClient.GetAsync(EdsmDiscardEndpoint, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
                CommunitySyncHelpers.ApplyRetryAfterCooldown(resp, ref _cooldownUntilTicks, TimeSpan.FromSeconds(30));
            if (!resp.IsSuccessStatusCode)
                return;
            var list = await HttpClientHeaderDefaults.ReadBoundedDeserializeAsync<List<string>>(
                resp.Content, 1024 * 1024, JsonSerializerOptions.Default, ct).ConfigureAwait(false);
            if (list is { Count: > 0 })
            {
                _discardEvents = list.Where(static s => !string.IsNullOrWhiteSpace(s))
                    .ToFrozenSet(StringComparer.OrdinalIgnoreCase);
                Volatile.Write(ref _discardLoaded, 1);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Keep local fallback discard list and retry on next flush
        }
    }

    private void ApplyRetryableCooldowns(HttpResponseMessage? r1, HttpResponseMessage? r2, HttpResponseMessage? r3)
    {
        if (r1 is not null && CommunitySyncHelpers.IsRetryableHttpStatus(r1.StatusCode))
            CommunitySyncHelpers.ApplyRetryAfterCooldown(r1, ref _cooldownUntilTicks, TimeSpan.FromSeconds(30));
        if (r2 is not null && CommunitySyncHelpers.IsRetryableHttpStatus(r2.StatusCode))
            CommunitySyncHelpers.ApplyRetryAfterCooldown(r2, ref _cooldownUntilTicks, TimeSpan.FromSeconds(30));
        if (r3 is not null && CommunitySyncHelpers.IsRetryableHttpStatus(r3.StatusCode))
            CommunitySyncHelpers.ApplyRetryAfterCooldown(r3, ref _cooldownUntilTicks, TimeSpan.FromSeconds(30));
    }

    private void RequeueBatch(List<Dictionary<string, object?>> batch, long expectedEpoch)
    {
        lock (_queueLock)
        {
            if (_commanderEpoch != expectedEpoch)
                return;
            _queue.InsertRange(0, batch);
            if (_queue.Count > MaxQueueSize)
                _queue.RemoveRange(0, _queue.Count - MaxQueueSize);
        }
    }

    private async Task<HttpResponseMessage> PostAndDisposeFormAsync(string url, FormUrlEncodedContent form, CancellationToken ct)
    {
        using (form)
            return await _httpClient.PostHeadersReadAsync(url, form, ct).ConfigureAwait(false);
    }

    private static async Task AwaitAllOrDisposeResponsesAsync(Task<HttpResponseMessage>[] pending)
    {
        try
        {
            await Task.WhenAll(pending).ConfigureAwait(false);
        }
        catch
        {
            foreach (var task in pending)
            {
                if (task.IsCompletedSuccessfully)
                    task.Result.Dispose();
            }
            throw;
        }
    }

    private static long EstimateBodyValue(string subType, bool terraformable)
    {
        if (subType.Contains("Earth-like", StringComparison.OrdinalIgnoreCase)) return 1_126_000;
        if (subType.Contains("Ammonia world", StringComparison.OrdinalIgnoreCase)) return 597_000;
        if (subType.Contains("Water world", StringComparison.OrdinalIgnoreCase)) return terraformable ? 1_119_000 : 415_000;
        if (subType.Contains("High metal content", StringComparison.OrdinalIgnoreCase)) return terraformable ? 683_000 : 14_000;
        if (subType.Contains("Rocky body", StringComparison.OrdinalIgnoreCase) && terraformable) return 540_000;
        if (subType.Contains("Class II gas giant", StringComparison.OrdinalIgnoreCase)) return 28_000;
        return 1_500;
    }
}
