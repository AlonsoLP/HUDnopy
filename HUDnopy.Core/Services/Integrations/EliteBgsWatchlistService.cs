// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/Integrations/EliteBgsWatchlistService.cs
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
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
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
    private readonly PeriodicTimer _timer;
    private readonly CancellationTokenSource _loopCts = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly Lock _historyLock = new();
    private readonly HashSet<string> _notifiedConflicts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, BgsPresenceBaseline> _baselines = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<BgsWatchChangeEvent> _changeLog = new();

    private IReadOnlyList<BgsWatchChangeEvent> _recentChanges = Array.Empty<BgsWatchChangeEvent>();
    private DateTimeOffset? _lastSeenTickUtc;
    private long _cooldownUntilTicks;
    private int _disposed;

    public string LastStatus { get; private set; } = "";
    public IReadOnlyList<BgsWatchChangeEvent> RecentChanges => Volatile.Read(ref _recentChanges);
    public DateTimeOffset? LastSeenTickUtc { get { lock (_historyLock) return _lastSeenTickUtc; } }
    public event Action<IReadOnlyList<EliteBgsFactionWatchItem>>? WatchlistUpdated;
    public event Action<EliteBgsFactionWatchItem>? ConflictDetected;
    public event Action<BgsWatchChangeEvent>? ChangeDetected;

    public EliteBgsWatchlistService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        SpanshFactionsDumpService? spanshFactionsDump = null,
        GalaxyStatusService? galaxyStatus = null,
        string? historyFilePath = null)
    {
        _configService = configService;
        _fileWatcher = fileWatcher;
        _spanshFactionsDump = spanshFactionsDump;
        _galaxyStatus = galaxyStatus;
        _historyFilePath = string.IsNullOrWhiteSpace(historyFilePath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "HUDnopy",
                "bgs-watchlist-history.json")
            : historyFilePath;

        LoadBaselinesFromDisk();
        if (_galaxyStatus is not null)
        {
            _lastSeenTickUtc = _galaxyStatus.Current.LastBgsTickUtc;
            _galaxyStatus.StatusUpdated += OnGalaxyStatusUpdated;
        }

        _lifetimeToken = _loopCts.Token;
        _httpClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(15), allowAutoRedirect: false);
        _timer = new PeriodicTimer(RefreshInterval);
        _ = Task.Run(RunRefreshLoopAsync);
    }

    private void OnGalaxyStatusUpdated(GalaxyStatusSnapshot snapshot)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableEliteBgsWatchlist)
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
            _ = RefreshAsync(_lifetimeToken);
    }

    private async Task RunRefreshLoopAsync()
    {
        try
        {
            await Task.Delay(2000, _lifetimeToken).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) == 0 && _configService.Current.EnableEliteBgsWatchlist)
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

            while (await _timer.WaitForNextTickAsync(_lifetimeToken).ConfigureAwait(false))
            {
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
    public async Task<(bool Success, List<EliteBgsFactionWatchItem> Items, string Message)> RefreshAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<EliteBgsFactionWatchItem>(), "Service disposed");

        var cfg = _configService.Current;
        if (!cfg.EnableEliteBgsWatchlist)
        {
            LastStatus = "Disabled";
            _notifiedConflicts.Clear();
            if (_fileWatcher.State.WatchedBgsFactions.Count > 0)
            {
                _fileWatcher.ApplyCapiEnrichment(static s => s.WatchedBgsFactions = new List<EliteBgsFactionWatchItem>());
                WatchlistUpdated?.Invoke(Array.Empty<EliteBgsFactionWatchItem>());
            }
            return (false, new List<EliteBgsFactionWatchItem>(), "EliteBGS Watchlist is disabled.");
        }

        var factions = ParseWatchedFactionNames(cfg.EliteBgsWatchedFactions);
        if (factions.Count == 0)
        {
            LastStatus = "No watched factions configured";
            _notifiedConflicts.Clear();
            _fileWatcher.ApplyCapiEnrichment(static s => s.WatchedBgsFactions = new List<EliteBgsFactionWatchItem>());
            WatchlistUpdated?.Invoke(Array.Empty<EliteBgsFactionWatchItem>());
            return (true, new List<EliteBgsFactionWatchItem>(), LastStatus);
        }

        CancellationTokenSource? linkedCts = null;
        bool acquired = false;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            acquired = await _refreshLock.WaitAsync(0, effectiveCt).ConfigureAwait(false);
            if (!acquired)
                return (true, _fileWatcher.State.WatchedBgsFactions.ToList(), LastStatus);

            if (Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableEliteBgsWatchlist)
                return (false, new List<EliteBgsFactionWatchItem>(), "EliteBGS Watchlist is disabled.");

            long cooldownTicks = Interlocked.Read(ref _cooldownUntilTicks);
            if (cooldownTicks > DateTimeOffset.UtcNow.UtcTicks)
            {
                var prev = _fileWatcher.State.WatchedBgsFactions.ToList();
                if (prev.Count == 0)
                {
                    var fallback = TryGetSpanshFallbackItems(factions);
                    if (fallback.Count > 0)
                    {
                        var orderedFallback = OrderWatchItems(fallback, factions.ToHashSet(StringComparer.OrdinalIgnoreCase));
                        _fileWatcher.ApplyCapiEnrichment(state => state.WatchedBgsFactions = orderedFallback);
                        LastStatus = $"EliteBGS rate-limited · Spansh dump fallback ({orderedFallback.Count})";
                        if (Volatile.Read(ref _disposed) == 0)
                            WatchlistUpdated?.Invoke(orderedFallback);
                        return (true, orderedFallback, LastStatus);
                    }
                }
                LastStatus = "EliteBGS rate-limited (cooldown active)";
                return (false, prev, LastStatus);
            }

            var results = new List<EliteBgsFactionWatchItem>();
            var succeededFactions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool hitRateLimit = false;

            for (int fIdx = 0; fIdx < factions.Count; fIdx++)
            {
                effectiveCt.ThrowIfCancellationRequested();
                if (fIdx > 0 && HttpClientHeaderDefaults.TestHttpHandlerFactory is null)
                    await Task.Delay(250, effectiveCt).ConfigureAwait(false);

                string factionName = factions[fIdx];
                string url = $"{EliteBgsFactionsUrl}?name={Uri.EscapeDataString(factionName)}";
                try
                {
                    using var resp = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, effectiveCt).ConfigureAwait(false);
                    if (resp.StatusCode == HttpStatusCode.TooManyRequests ||
                        resp.StatusCode == HttpStatusCode.ServiceUnavailable)
                    {
                        TimeSpan retry = HttpClientHeaderDefaults.TryGetRetryAfterDelay(resp, TimeSpan.FromMinutes(2))
                            ?? TimeSpan.FromSeconds(30);
                        Interlocked.Exchange(ref _cooldownUntilTicks, DateTimeOffset.UtcNow.Add(retry).UtcTicks);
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
                return (false, new List<EliteBgsFactionWatchItem>(), "EliteBGS Watchlist is disabled.");

            var latestWatchlist = ParseWatchedFactionNames(_configService.Current.EliteBgsWatchedFactions)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var previousItems = _fileWatcher.State.WatchedBgsFactions.ToList();
            if (succeededFactions.Count == 0)
            {
                var fallback = TryGetSpanshFallbackItems(latestWatchlist);
                if (fallback.Count > 0 && previousItems.Count == 0)
                {
                    var orderedFallback = OrderWatchItems(fallback, latestWatchlist);
                    _fileWatcher.ApplyCapiEnrichment(state => state.WatchedBgsFactions = orderedFallback);
                    LastStatus = hitRateLimit
                        ? $"EliteBGS rate-limited · Spansh dump fallback ({orderedFallback.Count})"
                        : $"EliteBGS unavailable · Spansh dump fallback ({orderedFallback.Count})";
                    if (Volatile.Read(ref _disposed) == 0)
                        WatchlistUpdated?.Invoke(orderedFallback);
                    return (true, orderedFallback, LastStatus);
                }
                LastStatus = hitRateLimit
                    ? "EliteBGS rate-limited (HTTP 429)"
                    : "EliteBGS fetch failed (keeping cached presences)";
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
            var detectedChanges = ProcessBaselinesAndDeltas(ordered, succeededFactions, _configService.Current.EliteBgsInfluenceAlertThreshold);

            _fileWatcher.ApplyCapiEnrichment(state => state.WatchedBgsFactions = ordered);

            var activeConflictKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in ordered.Where(static i => i.HasConflict))
            {
                string key = BuildConflictKey(item);
                activeConflictKeys.Add(key);
                if (succeededFactions.Contains(item.FactionName) && _notifiedConflicts.Add(key))
                    ConflictDetected?.Invoke(item);
            }
            _notifiedConflicts.RemoveWhere(k =>
            {
                int sep = k.IndexOf('|');
                string fac = sep > 0 ? k[..sep] : k;
                return !latestWatchlist.Contains(fac) ||
                       (succeededFactions.Contains(fac) && !activeConflictKeys.Contains(k));
            });

            foreach (var change in detectedChanges)
            {
                if (Volatile.Read(ref _disposed) == 0)
                    ChangeDetected?.Invoke(change);
            }

            LastStatus = $"EliteBGS: {ordered.Count} presences ({DateTime.Now:HH:mm:ss})";
            if (Volatile.Read(ref _disposed) == 0)
                WatchlistUpdated?.Invoke(ordered);
            return (true, ordered, LastStatus);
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
        }
    }

    internal static List<EliteBgsFactionWatchItem> ParseFactionResponse(JsonElement root)
    {
        var list = new List<EliteBgsFactionWatchItem>();
        if (!root.TryGetProperty("docs", out var docs) || docs.ValueKind != JsonValueKind.Array)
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

            if (emitted.Count > 0)
                Volatile.Write(ref _recentChanges, _changeLog.ToArray());
        }

        if (baselinesDirty)
            SaveBaselinesToDisk();

        return emitted;
    }

    private static bool HasNewNotableState(
        string prevActive,
        string prevPending,
        string currActive,
        string currPending)
    {
        string prevCombined = $"{prevActive},{prevPending}";
        string currCombined = $"{currActive},{currPending}";
        foreach (string notable in NotableBgsStates)
        {
            if (currCombined.Contains(notable, StringComparison.OrdinalIgnoreCase) &&
                !prevCombined.Contains(notable, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private void LoadBaselinesFromDisk()
    {
        try
        {
            if (!File.Exists(_historyFilePath))
                return;
            string json = File.ReadAllText(_historyFilePath);
            var list = JsonSerializer.Deserialize<List<BgsPresenceBaseline>>(json, HttpClientHeaderDefaults.CaseInsensitiveJsonOptions);
            if (list is null)
                return;

            lock (_historyLock)
            {
                foreach (var b in list)
                {
                    if (!string.IsNullOrWhiteSpace(b.FactionName) && !string.IsNullOrWhiteSpace(b.SystemName))
                        _baselines[$"{b.FactionName}|{b.SystemName}"] = b;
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
                Directory.CreateDirectory(dir);

            List<BgsPresenceBaseline> snapshot;
            lock (_historyLock)
                snapshot = _baselines.Values.ToList();

            string json = JsonSerializer.Serialize(snapshot, HttpClientHeaderDefaults.IndentedJsonOptions);
            string tempPath = $"{_historyFilePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, _historyFilePath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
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
        if (_galaxyStatus is not null)
            _galaxyStatus.StatusUpdated -= OnGalaxyStatusUpdated;
        try { _loopCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _timer.Dispose(); } catch { }
        try { _refreshLock.Dispose(); } catch { }
        try { _loopCts.Dispose(); } catch { }
        _httpClient.Dispose();
    }
}
