// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/Integrations/ArdentMarketService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Queries the public Ardent Insight v2 open market API for live
//              nearest buy/sell commodity prices around the commander's system.
// -----------------------------------------------------------------------------

using System;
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

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly HttpClient _httpClient;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _lifetimeToken;
    private long _cooldownUntilTicks;
    private int _disposed;

    public string LastStatus { get; private set; } = "";

    public ArdentMarketService(ConfigService configService, EliteFileWatcherService fileWatcher)
    {
        _configService = configService;
        _fileWatcher = fileWatcher;

        _lifetimeToken = _disposeCts.Token;
        _httpClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(15), allowAutoRedirect: false);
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
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<ArdentMarketOfferItem>(), "Service disposed");

        if (!_configService.Current.EnableArdentMarketApi)
        {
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

        if (Interlocked.Read(ref _cooldownUntilTicks) > DateTimeOffset.UtcNow.UtcTicks)
        {
            LastStatus = "Ardent API rate-limited (cooldown active)";
            return (false, new List<ArdentMarketOfferItem>(), LastStatus);
        }

        bool isSellMode = !string.Equals(mode, "buy", StringComparison.OrdinalIgnoreCase);
        // "imports" = stations buying from commander (commander sells); "exports" = stations selling to commander (commander buys)
        string direction = isSellMode ? "imports" : "exports";
        string normalizedCommodity = cleanCommodity.ToLowerInvariant().Replace(" ", "");
        if (!IsSafePathToken(normalizedCommodity))
            return (false, new List<ArdentMarketOfferItem>(), "Enter a valid commodity name.");

        string url = $"{ArdentBaseUrl}/system/name/{Uri.EscapeDataString(system)}/commodity/name/{Uri.EscapeDataString(normalizedCommodity)}/{direction}?maxDistance=150&fleetCarriers={(includeCarriers ? "1" : "0")}";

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
                Interlocked.Exchange(ref _cooldownUntilTicks, DateTimeOffset.UtcNow.Add(retry).UtcTicks);
                LastStatus = $"Ardent API HTTP {(int)resp.StatusCode}";
                return (false, new List<ArdentMarketOfferItem>(), LastStatus);
            }

            if (resp.StatusCode == HttpStatusCode.NotFound &&
                !string.Equals(normalizedCommodity, cleanCommodity, StringComparison.OrdinalIgnoreCase))
            {
                // Retry with raw escaped commodity name only when whitespace stripping altered the token
                string fallbackUrl = $"{ArdentBaseUrl}/system/name/{Uri.EscapeDataString(system)}/commodity/name/{Uri.EscapeDataString(cleanCommodity)}/{direction}?maxDistance=150&fleetCarriers={(includeCarriers ? "1" : "0")}";
                using var retryResp = await _httpClient.GetAsync(fallbackUrl, HttpCompletionOption.ResponseHeadersRead, effectiveCt).ConfigureAwait(false);
                if (retryResp.StatusCode == HttpStatusCode.TooManyRequests ||
                    retryResp.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    TimeSpan retry = HttpClientHeaderDefaults.TryGetRetryAfterDelay(retryResp, TimeSpan.FromMinutes(2))
                        ?? TimeSpan.FromSeconds(10);
                    Interlocked.Exchange(ref _cooldownUntilTicks, DateTimeOffset.UtcNow.Add(retry).UtcTicks);
                }
                if (!retryResp.IsSuccessStatusCode)
                {
                    LastStatus = $"Ardent API HTTP {(int)retryResp.StatusCode}";
                    return (false, new List<ArdentMarketOfferItem>(), LastStatus);
                }
                using var retryDoc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(retryResp.Content, 2 * 1024 * 1024, effectiveCt).ConfigureAwait(false);
                return FinalizeOffers(cleanCommodity, isSellMode ? "sell" : "buy", retryDoc.RootElement);
            }

            if (!resp.IsSuccessStatusCode)
            {
                LastStatus = $"Ardent API HTTP {(int)resp.StatusCode}";
                return (false, new List<ArdentMarketOfferItem>(), LastStatus);
            }

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 2 * 1024 * 1024, effectiveCt).ConfigureAwait(false);
            return FinalizeOffers(cleanCommodity, isSellMode ? "sell" : "buy", doc.RootElement);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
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

    private (bool Success, List<ArdentMarketOfferItem> Offers, string Message) FinalizeOffers(string commodity, string mode, JsonElement root)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableArdentMarketApi)
            return (false, _fileWatcher.State.ArdentMarketOffers.ToList(), "Ardent Insight Market API is disabled.");

        if (!TryParseOffers(commodity, mode, root, out var offers))
        {
            LastStatus = $"Ardent API invalid response ({commodity})";
            return (false, _fileWatcher.State.ArdentMarketOffers.ToList(), LastStatus);
        }
        _fileWatcher.ApplyCapiEnrichment(state => state.ArdentMarketOffers = offers);
        LastStatus = $"Ardent: {offers.Count} offers ({commodity})";
        return (true, offers, LastStatus);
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
                long qty = isSell
                    ? (GetLong(item, "demand") ?? GetLong(item, "stock") ?? 0)
                    : (GetLong(item, "stock") ?? GetLong(item, "supply") ?? 0);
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

            offers = isSell
                ? list.OrderByDescending(static o => o.Price).ThenBy(static o => o.DistanceLy).Take(25).ToList()
                : list.OrderBy(static o => o.Price).ThenBy(static o => o.DistanceLy).Take(25).ToList();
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
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _disposeCts.Dispose(); } catch { }
        _httpClient.Dispose();
    }
}
