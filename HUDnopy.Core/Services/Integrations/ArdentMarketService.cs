// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Integrations/ArdentMarketService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Queries the public Ardent Insight v2 open market API for live
//              nearest buy/sell commodity prices around the commander's system.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;
using static HUDnopy.Services.JsonElementExtensions;

namespace HUDnopy.Services.Integrations;

/// <summary>
/// Queries the Ardent Insight v2 open market API for live nearest buy/sell offers.
/// </summary>
public sealed class ArdentMarketService : IDisposable
{
    private const string ArdentBaseUrl = "https://api.ardent-insight.com/v2";
    private static readonly TimeSpan OfferCacheTtl = TimeSpan.FromMinutes(2);
    private const int MaxOfferCacheEntries = 64;

    private sealed record CachedArdentOffers(List<ArdentMarketOfferItem> Offers, DateTimeOffset CachedAtUtc);

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly HttpClient _httpClient;
    private readonly ConcurrentDictionary<string, CachedArdentOffers> _offerCache = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _lifetimeToken;
    private long _cooldownUntilTicks;
    private long _shipStateUpdateSeq;
    private int _disposed;
    private volatile string _lastStatus = "";

    public string LastStatus
    {
        get => _lastStatus;
        private set => _lastStatus = value;
    }

    public ArdentMarketService(ConfigService configService, EliteFileWatcherService fileWatcher)
    {
        _configService = configService;
        _fileWatcher = fileWatcher;

        _lifetimeToken = _disposeCts.Token;
        _httpClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(15), allowAutoRedirect: false);
        _configService.ConfigChanged += OnConfigChanged;
    }

    private void OnConfigChanged(AppConfig cfg)
    {
        if (Volatile.Read(ref _disposed) != 0 || cfg.EnableArdentMarketApi)
            return;

        _offerCache.Clear();
        Interlocked.Increment(ref _shipStateUpdateSeq);
        if (!_fileWatcher.IsReplayMode)
        {
            _fileWatcher.ApplyCapiEnrichment(s =>
            {
                if (!_fileWatcher.IsReplayMode && !_configService.Current.EnableArdentMarketApi)
                    s.ArdentMarketOffers = new List<ArdentMarketOfferItem>();
            });
        }
    }

    internal static bool IsSafePathToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token) ||
            token.Contains('/') ||
            token.Contains('\\') ||
            token.Any(char.IsControl))
            return false;

        string compact = string.Concat(token.Where(static c => !char.IsWhiteSpace(c)));
        return !string.IsNullOrEmpty(compact) && compact != "." && compact != "..";
    }

    /// <summary>
    /// Searches nearby stations buying ("sell" = station imports) or selling ("buy" = station exports) a commodity.
    /// </summary>
    public async Task<(bool Success, List<ArdentMarketOfferItem> Offers, string Message)> SearchCommodityAsync(
        string commodityName,
        string mode = "sell",
        string? referenceSystem = null,
        bool includeCarriers = false,
        CancellationToken ct = default,
        bool updateShipState = true,
        bool forceRefresh = false,
        int minDemand = 0)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<ArdentMarketOfferItem>(), "Service disposed");

        if (!_configService.Current.EnableArdentMarketApi)
        {
            _offerCache.Clear();
            LastStatus = "Ardent Insight Market API is disabled.";
            return (false, new List<ArdentMarketOfferItem>(), LastStatus);
        }

        string cleanCommodity = (commodityName ?? "").Trim();
        if (!IsSafePathToken(cleanCommodity))
            return (false, new List<ArdentMarketOfferItem>(), "Enter a valid commodity name.");

        string system = string.IsNullOrWhiteSpace(referenceSystem)
            ? _fileWatcher.State.CurrentSystem
            : referenceSystem.Trim();
        if (!HttpClientHeaderDefaults.IsValidSystemName(system) || !IsSafePathToken(system))
            system = "Sol";

        bool isSellMode = !string.Equals(mode, "buy", StringComparison.OrdinalIgnoreCase);
        string modeNorm = isSellMode ? "sell" : "buy";
        string normalizedCommodity = cleanCommodity.ToLowerInvariant().Replace(" ", "");
        if (!IsSafePathToken(normalizedCommodity))
            return (false, new List<ArdentMarketOfferItem>(), "Enter a valid commodity name.");

        string cacheKey = $"{normalizedCommodity}|{modeNorm}|{system.ToUpperInvariant()}|{(includeCarriers ? 1 : 0)}";
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (!forceRefresh && _offerCache.TryGetValue(cacheKey, out var cached) && now - cached.CachedAtUtc < OfferCacheTtl)
        {
            var filteredCached = FilterOffersByMinDemand(cached.Offers, isSellMode, minDemand);
            long cachedSeq = updateShipState ? Interlocked.Increment(ref _shipStateUpdateSeq) : 0;
            if (updateShipState && cachedSeq > 0 && !_fileWatcher.IsReplayMode)
            {
                var copyForState = new List<ArdentMarketOfferItem>(filteredCached);
                _fileWatcher.ApplyCapiEnrichment(s =>
                {
                    if (Volatile.Read(ref _disposed) == 0 &&
                        !_fileWatcher.IsReplayMode &&
                        _configService.Current.EnableArdentMarketApi &&
                        Interlocked.Read(ref _shipStateUpdateSeq) == cachedSeq)
                    {
                        s.ArdentMarketOffers = copyForState;
                    }
                });
            }
            LastStatus = $"Ardent: {filteredCached.Count} offers ({cleanCommodity})";
            return (true, filteredCached, LastStatus);
        }

        if (Interlocked.Read(ref _cooldownUntilTicks) > now.UtcTicks)
        {
            LastStatus = "Ardent API rate-limited (cooldown active)";
            return (false, new List<ArdentMarketOfferItem>(), LastStatus);
        }

        // "imports" = stations buying from commander (commander sells); "exports" = stations selling to commander (commander buys)
        string direction = isSellMode ? "imports" : "exports";
        string url = $"{ArdentBaseUrl}/system/name/{Uri.EscapeDataString(system)}/commodity/name/{Uri.EscapeDataString(normalizedCommodity)}/{direction}?maxDistance=150&fleetCarriers={(includeCarriers ? "1" : "0")}";
        long requestSeq = updateShipState ? Interlocked.Increment(ref _shipStateUpdateSeq) : 0;

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            using var resp = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, effectiveCt).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.TooManyRequests ||
                resp.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                TimeSpan retry = HttpClientHeaderDefaults.TryGetRetryAfterDelay(resp, TimeSpan.FromMinutes(2))
                    ?? TimeSpan.FromSeconds(10);
                CommunitySyncHelpers.ExtendCooldownUntil(ref _cooldownUntilTicks, DateTimeOffset.UtcNow.Add(retry).UtcTicks);
                LastStatus = $"Ardent API HTTP {(int)resp.StatusCode}";
                return (false, new List<ArdentMarketOfferItem>(), LastStatus);
            }

            if (resp.StatusCode == HttpStatusCode.NotFound &&
                !string.Equals(normalizedCommodity, cleanCommodity, StringComparison.OrdinalIgnoreCase))
            {
                if (Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableArdentMarketApi)
                {
                    LastStatus = "Ardent Insight Market API is disabled.";
                    return (false, new List<ArdentMarketOfferItem>(), LastStatus);
                }

                // Retry with raw escaped commodity name only when whitespace stripping altered the token
                string fallbackUrl = $"{ArdentBaseUrl}/system/name/{Uri.EscapeDataString(system)}/commodity/name/{Uri.EscapeDataString(cleanCommodity)}/{direction}?maxDistance=150&fleetCarriers={(includeCarriers ? "1" : "0")}";
                using var retryResp = await _httpClient.GetAsync(fallbackUrl, HttpCompletionOption.ResponseHeadersRead, effectiveCt).ConfigureAwait(false);
                if (retryResp.StatusCode == HttpStatusCode.TooManyRequests ||
                    retryResp.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    TimeSpan retry = HttpClientHeaderDefaults.TryGetRetryAfterDelay(retryResp, TimeSpan.FromMinutes(2))
                        ?? TimeSpan.FromSeconds(10);
                    CommunitySyncHelpers.ExtendCooldownUntil(ref _cooldownUntilTicks, DateTimeOffset.UtcNow.Add(retry).UtcTicks);
                }
                if (!retryResp.IsSuccessStatusCode)
                {
                    LastStatus = $"Ardent API HTTP {(int)retryResp.StatusCode}";
                    return (false, new List<ArdentMarketOfferItem>(), LastStatus);
                }
                using var retryDoc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(retryResp.Content, 2 * 1024 * 1024, effectiveCt).ConfigureAwait(false);
                return FinalizeOffers(cacheKey, cleanCommodity, modeNorm, retryDoc.RootElement, updateShipState, requestSeq, minDemand);
            }

            if (!resp.IsSuccessStatusCode)
            {
                LastStatus = $"Ardent API HTTP {(int)resp.StatusCode}";
                return (false, new List<ArdentMarketOfferItem>(), LastStatus);
            }

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 2 * 1024 * 1024, effectiveCt).ConfigureAwait(false);
            return FinalizeOffers(cacheKey, cleanCommodity, modeNorm, doc.RootElement, updateShipState, requestSeq, minDemand);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (!_lifetimeToken.IsCancellationRequested)
        {
            LastStatus = "Ardent API timed out.";
            AppDiagnosticsLogger.Warn("Ardent", LastStatus);
            return (false, new List<ArdentMarketOfferItem>(), LastStatus);
        }
        catch (OperationCanceledException)
        {
            return (false, new List<ArdentMarketOfferItem>(), "Ardent API cancelled.");
        }
        catch (ObjectDisposedException)
        {
            return (false, new List<ArdentMarketOfferItem>(), "Ardent API disposed.");
        }
        catch (Exception ex)
        {
            LastStatus = $"Ardent API error: {AppDiagnosticsLogger.SanitizeText(ex.Message)}";
            AppDiagnosticsLogger.Warn("Ardent", LastStatus);
            return (false, new List<ArdentMarketOfferItem>(), LastStatus);
        }
    }

    private (bool Success, List<ArdentMarketOfferItem> Offers, string Message) FinalizeOffers(
        string cacheKey,
        string commodity,
        string mode,
        JsonElement root,
        bool updateShipState,
        long requestSeq,
        int minDemand)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableArdentMarketApi)
        {
            _offerCache.Clear();
            LastStatus = "Ardent Insight Market API is disabled.";
            return (false, new List<ArdentMarketOfferItem>(), LastStatus);
        }

        if (!TryParseOffers(commodity, mode, root, out var offers))
        {
            LastStatus = $"Ardent API invalid response ({commodity})";
            return (false, new List<ArdentMarketOfferItem>(), LastStatus);
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (_offerCache.Count >= MaxOfferCacheEntries)
        {
            foreach (var kv in _offerCache)
            {
                if (now - kv.Value.CachedAtUtc >= OfferCacheTtl)
                    _offerCache.TryRemove(kv);
            }
            if (_offerCache.Count >= MaxOfferCacheEntries)
            {
                string? oldestKey = null;
                DateTimeOffset oldestTs = DateTimeOffset.MaxValue;
                foreach (var kv in _offerCache)
                {
                    if (kv.Value.CachedAtUtc < oldestTs)
                    {
                        oldestTs = kv.Value.CachedAtUtc;
                        oldestKey = kv.Key;
                    }
                }
                if (oldestKey is not null)
                    _offerCache.TryRemove(oldestKey, out _);
            }
        }
        _offerCache[cacheKey] = new CachedArdentOffers(new List<ArdentMarketOfferItem>(offers), now);

        bool isSellMode = !string.Equals(mode, "buy", StringComparison.OrdinalIgnoreCase);
        var filteredOffers = FilterOffersByMinDemand(offers, isSellMode, minDemand);

        if (updateShipState && requestSeq > 0 && !_fileWatcher.IsReplayMode)
        {
            var copyForState = new List<ArdentMarketOfferItem>(filteredOffers);
            _fileWatcher.ApplyCapiEnrichment(state =>
            {
                if (Volatile.Read(ref _disposed) == 0 &&
                    !_fileWatcher.IsReplayMode &&
                    _configService.Current.EnableArdentMarketApi &&
                    Interlocked.Read(ref _shipStateUpdateSeq) == requestSeq)
                {
                    state.ArdentMarketOffers = copyForState;
                }
            });
        }
        LastStatus = $"Ardent: {filteredOffers.Count} offers ({commodity})";
        return (true, filteredOffers, LastStatus);
    }

    private static List<ArdentMarketOfferItem> FilterOffersByMinDemand(
        List<ArdentMarketOfferItem> offers,
        bool isSellMode,
        int minDemand)
    {
        if (offers.Count == 0)
            return new List<ArdentMarketOfferItem>(0);
        IEnumerable<ArdentMarketOfferItem> query = isSellMode && minDemand > 0
            ? offers.Where(o => o.Quantity >= minDemand)
            : offers;
        return query.Take(25).ToList();
    }

    internal static List<ArdentMarketOfferItem> ParseOffers(string commodity, string mode, string json) =>
        TryParseOffers(commodity, mode, json, out var list) ? list : new List<ArdentMarketOfferItem>();

    internal static bool TryParseOffers(string commodity, string mode, string json, out List<ArdentMarketOfferItem> offers)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return TryParseOffers(commodity, mode, doc.RootElement, out offers);
        }
        catch
        {
            offers = new List<ArdentMarketOfferItem>();
            return false;
        }
    }

    internal static bool TryParseOffers(string commodity, string mode, JsonElement root, out List<ArdentMarketOfferItem> offers)
    {
        var list = new List<ArdentMarketOfferItem>();
        try
        {
            if (root.ValueKind != JsonValueKind.Array)
            {
                offers = list;
                return false;
            }

            bool isSell = string.Equals(mode, "sell", StringComparison.OrdinalIgnoreCase);

            foreach (var item in root.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                string systemName = GetStr(item, "systemName") ?? GetStr(item, "system") ?? "";
                string stationName = GetStr(item, "stationName") ?? GetStr(item, "station") ?? "";
                if (string.IsNullOrWhiteSpace(stationName))
                    continue;

                double rawDist = GetDouble(item, "distance") ?? GetDouble(item, "distanceToSystem") ?? 0;
                double safeDist = double.IsFinite(rawDist) && rawDist >= 0 ? Math.Round(rawDist, 1) : 0;
                long price = isSell
                    ? (GetLong(item, "sellPrice") ?? GetLong(item, "price") ?? 0)
                    : (GetLong(item, "buyPrice") ?? GetLong(item, "price") ?? 0);
                long qty = Math.Max(0L, isSell
                    ? (GetLong(item, "demand") ?? GetLong(item, "stock") ?? 0)
                    : (GetLong(item, "stock") ?? GetLong(item, "supply") ?? 0));
                string pad = GetStr(item, "maxLandingPadSize") ?? GetStr(item, "landingPad") ?? "—";
                string updatedRaw = GetStr(item, "updatedAt") ?? "";
                string updatedDisp = DateTimeOffset.TryParse(updatedRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
                    ? dt.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.CurrentCulture)
                    : "—";

                if (price <= 0)
                    continue;

                list.Add(new ArdentMarketOfferItem(
                    commodity,
                    mode,
                    systemName,
                    stationName,
                    safeDist,
                    price,
                    qty,
                    pad,
                    updatedDisp));
            }

            list.Sort(isSell
                ? static (a, b) =>
                {
                    int priceCmp = b.Price.CompareTo(a.Price);
                    return priceCmp != 0 ? priceCmp : a.DistanceLy.CompareTo(b.DistanceLy);
                }
                : static (a, b) =>
                {
                    int priceCmp = a.Price.CompareTo(b.Price);
                    return priceCmp != 0 ? priceCmp : a.DistanceLy.CompareTo(b.DistanceLy);
                });
            if (list.Count > 250)
                list.RemoveRange(250, list.Count - 250);
            offers = list;
            return true;
        }
        catch
        {
            offers = list;
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _configService.ConfigChanged -= OnConfigChanged;
        _offerCache.Clear();
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _disposeCts.Dispose(); } catch { }
        _httpClient.Dispose();
    }
}
