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
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(15);

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly HttpClient _httpClient;
    private readonly PeriodicTimer _timer;
    private readonly CancellationTokenSource _loopCts = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly HashSet<string> _notifiedConflicts = new(StringComparer.OrdinalIgnoreCase);

    private long _cooldownUntilTicks;
    private int _disposed;

    public string LastStatus { get; private set; } = "";
    public event Action<IReadOnlyList<EliteBgsFactionWatchItem>>? WatchlistUpdated;
    public event Action<EliteBgsFactionWatchItem>? ConflictDetected;

    public EliteBgsWatchlistService(ConfigService configService, EliteFileWatcherService fileWatcher)
    {
        _configService = configService;
        _fileWatcher = fileWatcher;

        _lifetimeToken = _loopCts.Token;
        _httpClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(15), allowAutoRedirect: false);
        _timer = new PeriodicTimer(RefreshInterval);
        _ = Task.Run(RunRefreshLoopAsync);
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
                LastStatus = hitRateLimit
                    ? "EliteBGS rate-limited (HTTP 429)"
                    : "EliteBGS fetch failed (keeping cached presences)";
                return (false, previousItems, LastStatus);
            }

            // Preserve cached presences for any individual faction whose query failed transiently
            foreach (var prevItem in previousItems)
            {
                if (!succeededFactions.Contains(prevItem.FactionName) &&
                    latestWatchlist.Contains(prevItem.FactionName))
                {
                    results.Add(prevItem);
                }
            }

            var ordered = results
                .Where(i => latestWatchlist.Contains(i.FactionName))
                .OrderBy(static i => i.FactionName, StringComparer.CurrentCultureIgnoreCase)
                .ThenByDescending(static i => i.InfluencePercent)
                .ToList();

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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try { _loopCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _timer.Dispose(); } catch { }
        try { _refreshLock.Dispose(); } catch { }
        try { _loopCts.Dispose(); } catch { }
        _httpClient.Dispose();
    }
}
