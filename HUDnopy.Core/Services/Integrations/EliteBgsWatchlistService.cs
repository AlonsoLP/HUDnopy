// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Integrations/EliteBgsWatchlistService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Polls EliteBGS v5 for user-watched minor factions (influence,
//              active/pending states, and conflict alerts).
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services.Integrations;

/// <summary>
/// Polls EliteBGS v5 API for user-configured minor factions and raises conflict notifications.
/// </summary>
public sealed class EliteBgsWatchlistService : IDisposable
{
    private const string EliteBgsFactionsUrl = "https://elitebgs.app/api/ebgs/v5/factions";
    private const int MaxRecentChanges = 25;
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ManualRefreshCooldown = TimeSpan.FromSeconds(30);
    private static readonly string[] NotableBgsStates =
    [
        "War", "CivilWar", "Election", "Boom", "Bust", "Famine", "Outbreak",
        "CivilUnrest", "Lockdown", "InfrastructureFailure", "Expansion", "Retreat",
        "PublicHoliday", "Blight", "NaturalDisaster", "PirateAttack", "Drought"
    ];

    private sealed class BgsPresenceBaseline
    {
        public string FactionName { get; set; } = "";
        public string SystemName { get; set; } = "";
        public double InfluencePercent { get; set; }
        public string State { get; set; } = "";
        public string ActiveStates { get; set; } = "";
        public string PendingStates { get; set; } = "";
        public bool HadConflict { get; set; }
        public DateTimeOffset UpdatedAtUtc { get; set; }
    }

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly SpanshFactionsDumpService? _spanshFactionsDump;
    private readonly GalaxyStatusService? _galaxyStatus;
    private readonly string _historyFilePath;
    private readonly HttpClient _httpClient;
    private readonly PeriodicTimer? _timer;
    private readonly CancellationTokenSource _loopCts = new();
    private readonly CancellationToken _lifetimeToken;

    private string Loc(string key)
    {
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;
        return SettingsTranslations.ForLanguage(lang)[key];
    }

    private string LocFmt(string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, Loc(key), args);
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly Lock _historyLock = new();
    private readonly HashSet<string> _notifiedConflicts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, BgsPresenceBaseline> _baselines = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<BgsWatchChangeEvent> _changeLog = new();

    private IReadOnlyList<BgsWatchChangeEvent> _recentChanges = Array.Empty<BgsWatchChangeEvent>();
    private DateTimeOffset? _lastSeenTickUtc;
    private long _cooldownUntilTicks;
    private long _lastManualRefreshTicks;
    private int _pendingTickRefresh;
    private int _disposed;

    public string LastStatus { get => _lastStatus; private set => _lastStatus = value; }
    private volatile string _lastStatus = "";
    public IReadOnlyList<BgsWatchChangeEvent> RecentChanges => Volatile.Read(ref _recentChanges);
    public event Action<IReadOnlyList<EliteBgsFactionWatchItem>>? WatchlistUpdated;
    public event Action<EliteBgsFactionWatchItem>? ConflictDetected;
    public event Action<BgsWatchChangeEvent>? ChangeDetected;

    public int GetRefreshCooldownSeconds() =>
        HttpClientHeaderDefaults.GetCooldownRemainingSeconds(
            Interlocked.Read(ref _lastManualRefreshTicks),
            ManualRefreshCooldown,
            Interlocked.Read(ref _cooldownUntilTicks));

    public EliteBgsWatchlistService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        SpanshFactionsDumpService? spanshFactionsDump = null,
        GalaxyStatusService? galaxyStatus = null,
        string? historyFilePath = null,
        bool autoStart = true)
    {
        _configService = configService;
        _fileWatcher = fileWatcher;
        _spanshFactionsDump = spanshFactionsDump;
        _galaxyStatus = galaxyStatus;
        _historyFilePath = string.IsNullOrWhiteSpace(historyFilePath)
            ? HttpClientHeaderDefaults.GetRoamingDataPath("bgs-watchlist-history.json")
            : historyFilePath;

        LoadBaselinesFromDisk();
        if (_galaxyStatus is not null)
        {
            _lastSeenTickUtc = _galaxyStatus.Current.LastBgsTickUtc;
            _galaxyStatus.StatusUpdated += OnGalaxyStatusUpdated;
        }

        _lifetimeToken = _loopCts.Token;
        _httpClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(15), allowAutoRedirect: false);
        _configService.ConfigChanged += OnConfigChanged;
        if (autoStart)
        {
            _timer = new PeriodicTimer(RefreshInterval);
            _ = Task.Run(RunRefreshLoopAsync);
        }
    }

    private void OnConfigChanged(AppConfig cfg)
    {
        if (Volatile.Read(ref _disposed) != 0 || cfg.EnableEliteBgsWatchlist)
            return;

        lock (_historyLock)
        {
            _notifiedConflicts.Clear();
            _changeLog.Clear();
            Volatile.Write(ref _recentChanges, Array.Empty<BgsWatchChangeEvent>());
        }
        LastStatus = "Disabled";
        bool hadItems = _fileWatcher.State.WatchedBgsFactions.Count > 0;
        if (hadItems && !_fileWatcher.IsReplayMode)
        {
            _fileWatcher.ApplyCapiEnrichment(s =>
            {
                if (!_fileWatcher.IsReplayMode && !_configService.Current.EnableEliteBgsWatchlist)
                    s.WatchedBgsFactions = new List<EliteBgsFactionWatchItem>();
            });
            RaiseWatchlistUpdated(Array.Empty<EliteBgsFactionWatchItem>());
        }
    }

    private void OnGalaxyStatusUpdated(GalaxyStatusSnapshot snapshot)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableEliteBgsWatchlist || _fileWatcher.IsReplayMode)
            return;

        if (snapshot.LastBgsTickUtc is not { } tick)
            return;

        bool isNewTick;
        lock (_historyLock)
        {
            isNewTick = !_lastSeenTickUtc.HasValue || tick > _lastSeenTickUtc.Value;
            if (isNewTick)
                _lastSeenTickUtc = tick;
        }

        if (isNewTick)
        {
            Volatile.Write(ref _pendingTickRefresh, 1);
            _ = Task.Run(async () =>
            {
                try
                {
                    if (Volatile.Read(ref _disposed) == 0)
                        await RefreshAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && ex is not ObjectDisposedException)
                {
                    AppDiagnosticsLogger.Warn("EliteBGS", $"Post-tick refresh failed: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
                }
            });
        }
    }

    private async Task RunRefreshLoopAsync()
    {
        try
        {
            await Task.Delay(2000, _lifetimeToken).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) == 0 && _configService.Current.EnableEliteBgsWatchlist && !_fileWatcher.IsReplayMode)
            {
                try
                {
                    await RefreshAsync(_lifetimeToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppDiagnosticsLogger.Warn("EliteBGS", $"Initial BGS watchlist refresh failed: {ex.Message}");
                }
            }

            while (_timer is not null && await _timer.WaitForNextTickAsync(_lifetimeToken).ConfigureAwait(false))
            {
                if (_fileWatcher.IsReplayMode)
                    continue;
                try
                {
                    await RefreshAsync(_lifetimeToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppDiagnosticsLogger.Warn("EliteBGS", $"BGS watchlist loop iteration failed: {ex.Message}");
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

    /// <summary>
    /// Parses the comma/semicolon-separated watched faction names from configuration.
    /// </summary>
    public static List<string> ParseWatchedFactionNames(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new List<string>();

        return raw.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToList();
    }

    /// <summary>
    /// Fetches live presence, influence, and state data for all watched factions from EliteBGS v5.
    /// </summary>
    public async Task<(bool Success, List<EliteBgsFactionWatchItem> Items, string Message)> RefreshAsync(CancellationToken ct = default, bool enforceManualCooldown = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<EliteBgsFactionWatchItem>(), "Service disposed");
        if (_fileWatcher.IsReplayMode)
            return (false, new List<EliteBgsFactionWatchItem>(), "EliteBGS Watchlist paused during Replay Mode.");

        var cfg = _configService.Current;
        if (!cfg.EnableEliteBgsWatchlist)
        {
            LastStatus = "Disabled";
            lock (_historyLock)
                _notifiedConflicts.Clear();
            IReadOnlyList<EliteBgsFactionWatchItem>? clearedList = null;
            if (_fileWatcher.State.WatchedBgsFactions.Count > 0)
            {
                _fileWatcher.ApplyCapiEnrichment(static s => s.WatchedBgsFactions = new List<EliteBgsFactionWatchItem>());
                clearedList = Array.Empty<EliteBgsFactionWatchItem>();
            }
            if (clearedList is not null && Volatile.Read(ref _disposed) == 0)
                RaiseWatchlistUpdated(clearedList);
            return (false, new List<EliteBgsFactionWatchItem>(), Loc("eliteBgsDisabledMsg"));
        }

        var factions = ParseWatchedFactionNames(cfg.EliteBgsWatchedFactions);
        if (factions.Count == 0)
        {
            LastStatus = Loc("eliteBgsNoFactionsMsg");
            lock (_historyLock)
                _notifiedConflicts.Clear();
            _fileWatcher.ApplyCapiEnrichment(static s => s.WatchedBgsFactions = new List<EliteBgsFactionWatchItem>());
            if (Volatile.Read(ref _disposed) == 0)
                RaiseWatchlistUpdated(Array.Empty<EliteBgsFactionWatchItem>());
            return (true, new List<EliteBgsFactionWatchItem>(), LastStatus);
        }

        CancellationTokenSource? linkedCts = null;
        bool acquired = false;
        IReadOnlyList<EliteBgsFactionWatchItem>? notifyWatchlist = null;
        List<EliteBgsFactionWatchItem>? pendingConflicts = null;
        List<BgsWatchChangeEvent>? pendingChanges = null;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            acquired = await _refreshLock.WaitAsync(0, effectiveCt).ConfigureAwait(false);
            if (!acquired)
                return (true, _fileWatcher.State.WatchedBgsFactions.ToList(), LastStatus);

            bool enforceCooldownThisPass = enforceManualCooldown;
            do
            {
                Volatile.Write(ref _pendingTickRefresh, 0);

                if (Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableEliteBgsWatchlist)
                    return (false, new List<EliteBgsFactionWatchItem>(), Loc("eliteBgsDisabledMsg"));
                if (_fileWatcher.IsReplayMode)
                    return (false, new List<EliteBgsFactionWatchItem>(), Loc("eliteBgsReplayPausedMsg"));

                if (enforceCooldownThisPass)
                {
                    int waitSeconds = GetRefreshCooldownSeconds();
                    if (waitSeconds > 0)
                    {
                        return (false, _fileWatcher.State.WatchedBgsFactions.ToList(),
                            LocFmt("eliteBgsWaitCooldownFmt", waitSeconds));
                    }
                }

                var currentFactions = ParseWatchedFactionNames(_configService.Current.EliteBgsWatchedFactions);
                long cooldownTicks = Interlocked.Read(ref _cooldownUntilTicks);
                if (cooldownTicks > DateTimeOffset.UtcNow.UtcTicks)
                {
                    var prev = _fileWatcher.State.WatchedBgsFactions.ToList();
                    if (prev.Count == 0)
                    {
                        var fallback = TryGetSpanshFallbackItems(currentFactions);
                        if (fallback.Count > 0)
                        {
                            var orderedFallback = OrderWatchItems(fallback, currentFactions.ToHashSet(StringComparer.OrdinalIgnoreCase));
                            _fileWatcher.ApplyCapiEnrichment(state =>
                            {
                                if (_fileWatcher.IsReplayMode) return;
                                state.WatchedBgsFactions = orderedFallback;
                            });
                            LastStatus = LocFmt("eliteBgsRateLimitSpanshFmt", orderedFallback.Count);
                            notifyWatchlist = orderedFallback;
                            return (true, orderedFallback, LastStatus);
                        }
                    }
                    LastStatus = Loc("eliteBgsRateLimitCooldownMsg");
                    return (false, prev, LastStatus);
                }

                if (enforceCooldownThisPass)
                    Interlocked.Exchange(ref _lastManualRefreshTicks, DateTimeOffset.UtcNow.UtcTicks);

                var results = new List<EliteBgsFactionWatchItem>();
                var succeededFactions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool hitRateLimit = false;

                for (int fIdx = 0; fIdx < currentFactions.Count; fIdx++)
                {
                    effectiveCt.ThrowIfCancellationRequested();
                    if (fIdx > 0 && HttpClientHeaderDefaults.TestHttpHandlerFactory is null)
                        await Task.Delay(250, effectiveCt).ConfigureAwait(false);

                    string factionName = currentFactions[fIdx];
                    string url = $"{EliteBgsFactionsUrl}?name={Uri.EscapeDataString(factionName)}";
                    try
                    {
                        using var resp = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, effectiveCt).ConfigureAwait(false);
                        if (CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
                        {
                            CommunitySyncHelpers.ApplyRetryAfterCooldown(resp, ref _cooldownUntilTicks, TimeSpan.FromSeconds(30));
                            hitRateLimit = resp.StatusCode == HttpStatusCode.TooManyRequests;
                            break;
                        }
                        if (!resp.IsSuccessStatusCode)
                            continue;

                        using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 2 * 1024 * 1024, effectiveCt).ConfigureAwait(false);
                        results.AddRange(ParseFactionResponse(doc.RootElement));
                        succeededFactions.Add(factionName);
                    }
                    catch (OperationCanceledException) when (effectiveCt.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // Skip transient failure for individual faction query.
                    }
                }

                effectiveCt.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableEliteBgsWatchlist)
                    return (false, new List<EliteBgsFactionWatchItem>(), Loc("eliteBgsDisabledMsg"));
                if (_fileWatcher.IsReplayMode)
                    return (false, new List<EliteBgsFactionWatchItem>(), Loc("eliteBgsReplayPausedMsg"));

                var latestWatchlist = ParseWatchedFactionNames(_configService.Current.EliteBgsWatchedFactions)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var previousItems = _fileWatcher.State.WatchedBgsFactions.ToList();
                if (succeededFactions.Count == 0)
                {
                    var fallback = TryGetSpanshFallbackItems(latestWatchlist);
                    if (fallback.Count > 0 && previousItems.Count == 0)
                    {
                        var orderedFallback = OrderWatchItems(fallback, latestWatchlist);
                        _fileWatcher.ApplyCapiEnrichment(state =>
                        {
                            if (_fileWatcher.IsReplayMode) return;
                            state.WatchedBgsFactions = orderedFallback;
                        });
                        LastStatus = hitRateLimit
                            ? LocFmt("eliteBgsRateLimitSpanshFmt", orderedFallback.Count)
                            : LocFmt("eliteBgsUnavailableSpanshFmt", orderedFallback.Count);
                        notifyWatchlist = orderedFallback;
                        return (true, orderedFallback, LastStatus);
                    }
                    LastStatus = hitRateLimit
                        ? Loc("eliteBgsRateLimit429Msg")
                        : Loc("eliteBgsFetchFailedMsg");
                    return (false, previousItems, LastStatus);
                }

                // Preserve cached presences for any individual faction whose query failed transiently
                var coveredFactions = new HashSet<string>(succeededFactions, StringComparer.OrdinalIgnoreCase);
                foreach (var prevItem in previousItems)
                {
                    if (!succeededFactions.Contains(prevItem.FactionName) &&
                        latestWatchlist.Contains(prevItem.FactionName))
                    {
                        results.Add(prevItem);
                        coveredFactions.Add(prevItem.FactionName);
                    }
                }

                var missingFactions = latestWatchlist.Where(f => !coveredFactions.Contains(f)).ToList();
                if (missingFactions.Count > 0)
                    results.AddRange(TryGetSpanshFallbackItems(missingFactions));

                var ordered = OrderWatchItems(results, latestWatchlist);
                if (Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableEliteBgsWatchlist)
                    return (false, new List<EliteBgsFactionWatchItem>(), Loc("eliteBgsDisabledMsg"));
                if (_fileWatcher.IsReplayMode)
                    return (false, new List<EliteBgsFactionWatchItem>(), Loc("eliteBgsReplayPausedMsg"));

                var roundChanges = ProcessBaselinesAndDeltas(ordered, succeededFactions, latestWatchlist, _configService.Current.EliteBgsInfluenceAlertThreshold);
                if (roundChanges.Count > 0)
                {
                    pendingChanges ??= new List<BgsWatchChangeEvent>(roundChanges.Count);
                    pendingChanges.AddRange(roundChanges);
                }

                _fileWatcher.ApplyCapiEnrichment(state =>
                {
                    if (_fileWatcher.IsReplayMode) return;
                    state.WatchedBgsFactions = ordered;
                });

                var activeConflictKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                pendingConflicts ??= new List<EliteBgsFactionWatchItem>();
                lock (_historyLock)
                {
                    foreach (var item in ordered)
                    {
                        if (!item.HasConflict)
                            continue;
                        string key = BuildConflictKey(item);
                        activeConflictKeys.Add(key);
                        if (succeededFactions.Contains(item.FactionName) && _notifiedConflicts.Add(key))
                            pendingConflicts.Add(item);
                    }
                    _notifiedConflicts.RemoveWhere(k =>
                    {
                        int sep = k.IndexOf('|');
                        string fac = sep > 0 ? k[..sep] : k;
                        return !latestWatchlist.Contains(fac) ||
                               (succeededFactions.Contains(fac) && !activeConflictKeys.Contains(k));
                    });
                }

                LastStatus = $"EliteBGS: {ordered.Count} presences ({DateTime.Now:HH:mm:ss})";
                notifyWatchlist = ordered;

                if (Volatile.Read(ref _pendingTickRefresh) == 0 || Volatile.Read(ref _disposed) != 0)
                    return (true, ordered, LastStatus);
                // Follow-up post-tick refresh bypasses the manual cooldown gate so a new tick isn't dropped.
                enforceCooldownThisPass = false;
            }
            while (true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, _fileWatcher.State.WatchedBgsFactions.ToList(), "EliteBGS cancelled.");
        }
        catch (ObjectDisposedException)
        {
            return (false, new List<EliteBgsFactionWatchItem>(), "Service disposed");
        }
        catch (Exception ex)
        {
            LastStatus = $"EliteBGS error: {AppDiagnosticsLogger.SanitizeText(ex.Message)}";
            AppDiagnosticsLogger.Warn("EliteBGS", LastStatus);
            return (false, _fileWatcher.State.WatchedBgsFactions.ToList(), LastStatus);
        }
        finally
        {
            if (acquired)
            {
                try { _refreshLock.Release(); } catch (ObjectDisposedException) { }
            }
            linkedCts?.Dispose();

            if (Volatile.Read(ref _disposed) == 0 && _configService.Current.EnableEliteBgsWatchlist && !_fileWatcher.IsReplayMode)
            {
                if (pendingConflicts is { Count: > 0 })
                {
                    foreach (var item in pendingConflicts)
                        RaiseConflictDetected(item);
                }
                if (pendingChanges is { Count: > 0 })
                {
                    foreach (var change in pendingChanges)
                        RaiseChangeDetected(change);
                }
                if (notifyWatchlist is not null)
                    RaiseWatchlistUpdated(notifyWatchlist);
            }
        }
    }

    private void RaiseWatchlistUpdated(IReadOnlyList<EliteBgsFactionWatchItem> items)
    {
        foreach (var h in Delegate.EnumerateInvocationList(WatchlistUpdated))
        {
            try { h.Invoke(items); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("EliteBGS", $"WatchlistUpdated handler failed: {AppDiagnosticsLogger.SanitizeText(ex.Message)}"); }
        }
    }

    private void RaiseConflictDetected(EliteBgsFactionWatchItem item)
    {
        foreach (var h in Delegate.EnumerateInvocationList(ConflictDetected))
        {
            try { h.Invoke(item); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("EliteBGS", $"ConflictDetected handler failed: {AppDiagnosticsLogger.SanitizeText(ex.Message)}"); }
        }
    }

    private void RaiseChangeDetected(BgsWatchChangeEvent ev)
    {
        foreach (var h in Delegate.EnumerateInvocationList(ChangeDetected))
        {
            try { h.Invoke(ev); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("EliteBGS", $"ChangeDetected handler failed: {AppDiagnosticsLogger.SanitizeText(ex.Message)}"); }
        }
    }

    internal static List<EliteBgsFactionWatchItem> ParseFactionResponse(JsonElement root)
    {
        var list = new List<EliteBgsFactionWatchItem>();
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("docs", out var docs) ||
            docs.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var factionDoc in docs.EnumerateArray())
        {
            if (factionDoc.ValueKind != JsonValueKind.Object)
                continue;

            string factionName = factionDoc.TryGetProperty("name", out var np) && np.ValueKind == JsonValueKind.String
                ? np.GetString() ?? ""
                : "";
            if (string.IsNullOrWhiteSpace(factionName))
                continue;

            if (!factionDoc.TryGetProperty("faction_presence", out var presArr) || presArr.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var p in presArr.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Object)
                    continue;

                string sysName = p.TryGetProperty("system_name", out var sp) && sp.ValueKind == JsonValueKind.String
                    ? sp.GetString() ?? ""
                    : "";
                if (string.IsNullOrWhiteSpace(sysName))
                    continue;

                double inf = p.TryGetProperty("influence", out var ip) &&
                             ip.ValueKind == JsonValueKind.Number &&
                             ip.TryGetDouble(out double rawInf) &&
                             double.IsFinite(rawInf)
                    ? Math.Round(Math.Clamp(rawInf * 100.0, 0.0, 100.0), 1)
                    : 0.0;
                string state = p.TryGetProperty("state", out var stp) && stp.ValueKind == JsonValueKind.String
                    ? stp.GetString() ?? "None"
                    : "None";

                string activeStates = ReadStateArray(p, "active_states");
                string pendingStates = ReadStateArray(p, "pending_states");

                DateTimeOffset updatedAt = DateTimeOffset.UtcNow;
                if (p.TryGetProperty("updated_at", out var up) && up.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(up.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                {
                    updatedAt = dt.ToUniversalTime();
                }

                list.Add(new EliteBgsFactionWatchItem
                {
                    FactionName = factionName,
                    SystemName = sysName,
                    InfluencePercent = inf,
                    State = state,
                    ActiveStates = activeStates,
                    PendingStates = pendingStates,
                    UpdatedAtUtc = updatedAt
                });
            }
        }

        return list;
    }

    private static string ReadStateArray(JsonElement parent, string propName)
    {
        if (!parent.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return "";

        var names = new List<string>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("state", out var s) &&
                s.ValueKind == JsonValueKind.String)
            {
                string val = s.GetString() ?? "";
                if (!string.IsNullOrWhiteSpace(val))
                    names.Add(val);
            }
            else if (item.ValueKind == JsonValueKind.String)
            {
                string val = item.GetString() ?? "";
                if (!string.IsNullOrWhiteSpace(val))
                    names.Add(val);
            }
        }

        return string.Join(", ", names.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    internal static string BuildConflictKey(EliteBgsFactionWatchItem item)
    {
        var conflictStates = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectConflictTokens(item.State, conflictStates);
        CollectConflictTokens(item.ActiveStates, conflictStates);
        CollectConflictTokens(item.PendingStates, conflictStates);
        return $"{item.FactionName}|{item.SystemName}|{string.Join(',', conflictStates)}";
    }

    private static void CollectConflictTokens(string? raw, SortedSet<string> target)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return;

        foreach (string token in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (token.Contains("war", StringComparison.OrdinalIgnoreCase) ||
                token.Contains("election", StringComparison.OrdinalIgnoreCase))
            {
                target.Add(token);
            }
        }
    }

    private List<EliteBgsFactionWatchItem> TryGetSpanshFallbackItems(IReadOnlyCollection<string> factionNames)
    {
        if (_spanshFactionsDump is null || !_configService.Current.EnableSpanshFactionsDump || factionNames.Count == 0)
            return new List<EliteBgsFactionWatchItem>();
        return _spanshFactionsDump.BuildWatchlistFallbackItems(factionNames);
    }

    private static List<EliteBgsFactionWatchItem> OrderWatchItems(
        IEnumerable<EliteBgsFactionWatchItem> items,
        HashSet<string> latestWatchlist) =>
        items
            .Where(i => latestWatchlist.Contains(i.FactionName))
            .OrderBy(static i => i.FactionName, StringComparer.CurrentCultureIgnoreCase)
            .ThenByDescending(static i => i.InfluencePercent)
            .ToList();

    private List<BgsWatchChangeEvent> ProcessBaselinesAndDeltas(
        IReadOnlyList<EliteBgsFactionWatchItem> items,
        HashSet<string> succeededFactions,
        HashSet<string> latestWatchlist,
        double thresholdPercent)
    {
        var emitted = new List<BgsWatchChangeEvent>();
        bool baselinesDirty = false;
        double safeThreshold = double.IsFinite(thresholdPercent) ? Math.Clamp(thresholdPercent, 0.1, 25.0) : 1.5;

        lock (_historyLock)
        {
            foreach (var item in items)
            {
                string key = $"{item.FactionName}|{item.SystemName}";
                bool isLiveSuccess = succeededFactions.Contains(item.FactionName);

                if (_baselines.TryGetValue(key, out var prev))
                {
                    item.PreviousInfluencePercent = prev.InfluencePercent;
                    item.PreviousState = prev.State;

                    if (isLiveSuccess)
                    {
                        double delta = Math.Round(item.InfluencePercent - prev.InfluencePercent, 1);
                        bool becameConflict = item.HasConflict && !prev.HadConflict;
                        bool stateChanged = !string.Equals(item.State, prev.State, StringComparison.OrdinalIgnoreCase) ||
                                            HasNewNotableState(prev.ActiveStates, prev.PendingStates, item.ActiveStates, item.PendingStates);
                        bool influenceChanged = Math.Abs(delta) >= safeThreshold;

                        string? changeKind = becameConflict
                            ? "conflict"
                            : (stateChanged ? "state" : (influenceChanged ? "influence" : null));

                        if (changeKind is not null)
                        {
                            var ev = new BgsWatchChangeEvent(
                                item.FactionName,
                                item.SystemName,
                                changeKind,
                                prev.InfluencePercent,
                                item.InfluencePercent,
                                delta,
                                prev.State,
                                item.State,
                                item.ActiveStates,
                                item.PendingStates,
                                DateTimeOffset.UtcNow);
                            emitted.Add(ev);
                            _changeLog.Insert(0, ev);
                            if (_changeLog.Count > MaxRecentChanges)
                                _changeLog.RemoveRange(MaxRecentChanges, _changeLog.Count - MaxRecentChanges);
                        }
                    }
                }

                if (isLiveSuccess)
                {
                    bool changed = prev is null ||
                        Math.Abs(prev.InfluencePercent - item.InfluencePercent) > 0.0001 ||
                        !string.Equals(prev.State, item.State, StringComparison.Ordinal) ||
                        !string.Equals(prev.ActiveStates, item.ActiveStates, StringComparison.Ordinal) ||
                        !string.Equals(prev.PendingStates, item.PendingStates, StringComparison.Ordinal) ||
                        prev.HadConflict != item.HasConflict ||
                        prev.UpdatedAtUtc != item.UpdatedAtUtc;
                    if (changed)
                    {
                        _baselines[key] = new BgsPresenceBaseline
                        {
                            FactionName = item.FactionName,
                            SystemName = item.SystemName,
                            InfluencePercent = item.InfluencePercent,
                            State = item.State,
                            ActiveStates = item.ActiveStates,
                            PendingStates = item.PendingStates,
                            HadConflict = item.HasConflict,
                            UpdatedAtUtc = item.UpdatedAtUtc
                        };
                        baselinesDirty = true;
                    }
                }
            }

            // Prune baselines for factions no longer watched (keeping size bounded).
            if (_baselines.Count > 0)
            {
                var toRemove = new List<string>();
                foreach (var kv in _baselines)
                {
                    if (!latestWatchlist.Contains(kv.Value.FactionName))
                        toRemove.Add(kv.Key);
                }
                foreach (string k in toRemove)
                {
                    _baselines.Remove(k);
                    baselinesDirty = true;
                }
            }

            if (emitted.Count > 0)
                Volatile.Write(ref _recentChanges, _changeLog.ToArray());
        }

        if (baselinesDirty)
            SaveBaselinesToDisk();

        return emitted;
    }

    private static readonly char[] StateSeparators = [',', ';'];

    internal static bool HasNewNotableState(
        string prevActive,
        string prevPending,
        string currActive,
        string currPending)
    {
        if (string.Equals(prevActive, currActive, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(prevPending, currPending, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        static HashSet<string> ParseStateTokens(string a, string b)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddTokens(set, a);
            AddTokens(set, b);
            return set;
        }

        static void AddTokens(HashSet<string> set, string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return;
            foreach (string tok in raw.Split(StateSeparators, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                set.Add(tok);
        }

        var prevTokens = ParseStateTokens(prevActive, prevPending);
        var currTokens = ParseStateTokens(currActive, currPending);
        foreach (string notable in NotableBgsStates)
        {
            if (currTokens.Contains(notable) && !prevTokens.Contains(notable))
                return true;
        }
        return false;
    }

    private void LoadBaselinesFromDisk()
    {
        try
        {
            if (JournalEventHelpers.HasReparsePointInPath(_historyFilePath))
                return;
            var info = new FileInfo(_historyFilePath);
            if (!info.Exists || info.Length == 0 || info.Length > 2 * 1024 * 1024)
                return;
            string json = File.ReadAllText(_historyFilePath);
            var list = JsonSerializer.Deserialize<List<BgsPresenceBaseline>>(json, HttpClientHeaderDefaults.CaseInsensitiveJsonOptions);
            if (list is null)
                return;

            lock (_historyLock)
            {
                foreach (var b in list.Take(2000))
                {
                    if (b is not null &&
                        !string.IsNullOrWhiteSpace(b.FactionName) &&
                        !string.IsNullOrWhiteSpace(b.SystemName))
                    {
                        _baselines[$"{b.FactionName}|{b.SystemName}"] = b;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("EliteBGS", $"Could not read BGS baseline history: {ex.Message}");
        }
    }

    private void SaveBaselinesToDisk()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_historyFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                if (JournalEventHelpers.HasReparsePointInPath(dir))
                    return;
                Directory.CreateDirectory(dir);
            }
            if (JournalEventHelpers.HasReparsePointInPath(_historyFilePath))
                return;

            List<BgsPresenceBaseline> snapshot;
            lock (_historyLock)
                snapshot = _baselines.Values.ToList();

            string json = JsonSerializer.Serialize(snapshot, HttpClientHeaderDefaults.IndentedJsonOptions);
            JournalEventHelpers.AtomicWriteUtf8File(_historyFilePath, json);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("EliteBGS", $"Could not save BGS baseline history: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _configService.ConfigChanged -= OnConfigChanged;
        if (_galaxyStatus is not null)
            _galaxyStatus.StatusUpdated -= OnGalaxyStatusUpdated;
        try { _loopCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _timer?.Dispose(); } catch { }
        try { _loopCts.Dispose(); } catch { }
        _httpClient.Dispose();
    }
}
