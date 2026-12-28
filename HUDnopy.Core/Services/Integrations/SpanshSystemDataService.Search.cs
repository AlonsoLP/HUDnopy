// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Integrations/SpanshSystemDataService.Search.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Spansh API system/station/body/mining/fleet-carrier search queries and shared search cache.
// -----------------------------------------------------------------------------

using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HUDnopy.Models;
using static HUDnopy.Services.JsonElementExtensions;

namespace HUDnopy.Services;

public sealed partial class SpanshSystemDataService
{
    private static readonly object[] DistanceAscSort =
        [new Dictionary<string, object> { ["distance"] = new { direction = "asc" } }];

    private static readonly string[] KnownBodySubtypeTerms =
        ["world", "body", "giant", "dwarf", "star", "black hole", "neutron"];

    private static ByteArrayContent CreateJsonContent(object payload)
    {
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    private static double FiniteClamp(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static object? TryBuildReferenceCoords(double[]? coords) =>
        coords is { Length: >= 3 } &&
        double.IsFinite(coords[0]) &&
        double.IsFinite(coords[1]) &&
        double.IsFinite(coords[2])
            ? new { x = coords[0], y = coords[1], z = coords[2] }
            : null;

    private static void SetReferenceLocation(Dictionary<string, object> payload, string referenceSystem, double[]? coords)
    {
        if (TryBuildReferenceCoords(coords) is { } refCoords)
            payload["reference_coords"] = refCoords;
        else if (HttpClientHeaderDefaults.IsValidSystemName(referenceSystem))
            payload["reference_system"] = referenceSystem.Trim();
        else
            payload["reference_system"] = "Sol";
    }

    private static string BuildSearchCacheKey(string kind, string param, string referenceSystem, double[]? coords)
    {
        string locKey;
        if (TryBuildReferenceCoords(coords) is not null)
        {
            double rx = (Math.Round(coords![0] / 2.0) * 2) + 0.0;
            double ry = (Math.Round(coords[1] / 2.0) * 2) + 0.0;
            double rz = (Math.Round(coords[2] / 2.0) * 2) + 0.0;
            locKey = $"pos:{rx.ToString("0", CultureInfo.InvariantCulture)},{ry.ToString("0", CultureInfo.InvariantCulture)},{rz.ToString("0", CultureInfo.InvariantCulture)}";
        }
        else
        {
            locKey = HttpClientHeaderDefaults.IsValidSystemName(referenceSystem)
                ? $"sys:{referenceSystem.Trim().ToUpperInvariant()}"
                : "sys:SOL";
        }
        return $"{kind}|{param.Trim().ToUpperInvariant()}|{locKey}";
    }

    private bool TryGetCachedSearch<T>(string key, bool forceRefresh, out List<T> results, out string message)
    {
        if (!forceRefresh && _searchCache.TryGetValue(key, out var entry))
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (now < entry.ExpiresAtUtc && entry.Payload is List<T> typed)
            {
                results = new List<T>(typed);
                message = entry.Message;
                return true;
            }
            if (now >= entry.ExpiresAtUtc)
                _searchCache.TryRemove(KeyValuePair.Create(key, entry));
        }
        results = default!;
        message = "";
        return false;
    }

    private void StoreCachedSearch<T>(string key, List<T> results, string message, TimeSpan ttl, int expectedCacheGen)
    {
        if (!IsEnabled || Volatile.Read(ref _cacheGeneration) != expectedCacheGen)
            return;

        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (_searchCache.Count >= MaxSearchCacheEntries &&
            Interlocked.CompareExchange(ref _searchCachePruneLock, 1, 0) == 0)
        {
            try
            {
                foreach (var kv in _searchCache)
                {
                    if (now >= kv.Value.ExpiresAtUtc)
                        _searchCache.TryRemove(kv);
                }
                if (_searchCache.Count >= MaxSearchCacheEntries)
                {
                    int removed = 0;
                    foreach (var kv in _searchCache)
                    {
                        if (removed >= 32)
                            break;
                        if (_searchCache.TryRemove(kv))
                            removed++;
                    }
                }
            }
            finally
            {
                Volatile.Write(ref _searchCachePruneLock, 0);
            }
        }
        if (IsEnabled && Volatile.Read(ref _cacheGeneration) == expectedCacheGen)
            _searchCache[key] = new CachedSearchEntry(new List<T>(results), message, now + ttl);
    }

    public async Task<(bool Success, List<SpanshServiceStationItem> Results, string Message)> SearchNearestServicesAsync(
        string serviceKey,
        string referenceSystem,
        double[]? referenceCoords,
        CancellationToken ct = default,
        bool forceRefresh = false,
        bool requireLargePad = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<SpanshServiceStationItem>(), "Spansh service disposed.");
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshServiceStationItem>(), "Spansh está desactivado en Ajustes -> Integraciones.");
        var filters = new Dictionary<string, object>();
        switch (serviceKey)
        {
            case "material_trader":
                filters["services"] = new { value = new[] { "Material Trader" } };
                break;
            case "material_trader_raw":
                filters["services"] = new { value = new[] { "Material Trader" } };
                filters["primary_economy"] = new { value = new[] { "Extraction", "Refinery" } };
                break;
            case "material_trader_manufactured":
                filters["services"] = new { value = new[] { "Material Trader" } };
                filters["primary_economy"] = new { value = new[] { "Industrial" } };
                break;
            case "material_trader_encoded":
                filters["services"] = new { value = new[] { "Material Trader" } };
                filters["primary_economy"] = new { value = new[] { "High Tech", "Military" } };
                break;
            case "tech_broker":
                filters["services"] = new { value = new[] { "Technology Broker" } };
                break;
            case "interstellar_factors":
                filters["services"] = new { value = new[] { "Interstellar Factors Contact" } };
                break;
            case "repair":
                filters["services"] = new { value = new[] { "Repair" } };
                break;
            case "search_and_rescue":
                filters["services"] = new { value = new[] { "Search and Rescue" } };
                break;
            case "tritium":
                filters["market"] = new object[]
                {
                    new { name = "Tritium", supply = new { comparison = "<=>", value = new[] { 100, 10000000 } } }
                };
                break;
            default:
                return (false, new List<SpanshServiceStationItem>(), "Servicio desconocido");
        }
        if (requireLargePad)
            filters["has_large_pad"] = new { value = true };

        int startGen = Volatile.Read(ref _cacheGeneration);
        string cacheKey = BuildSearchCacheKey("svc", $"{serviceKey}|{(requireLargePad ? "L" : "ANY")}", referenceSystem, referenceCoords);
        if (TryGetCachedSearch<SpanshServiceStationItem>(cacheKey, forceRefresh, out var cachedList, out string cachedMsg))
            return (true, cachedList, cachedMsg);

        var res = await ExecuteStationSearchAsync(filters, referenceSystem, referenceCoords, ct).ConfigureAwait(false);
        if (res.Success)
        {
            TimeSpan ttl = serviceKey == "tritium" ? DynamicSearchCacheTtl : StaticSearchCacheTtl;
            StoreCachedSearch(cacheKey, res.Results, res.Message, ttl, startGen);
        }
        return res;
    }

    public async Task<(bool Success, List<SpanshServiceStationItem> Results, string Message)> SearchCommoditySupplierAsync(
        string commodityName,
        long minSupply,
        bool requireLargePad,
        string referenceSystem,
        double[]? referenceCoords,
        CancellationToken ct = default,
        bool forceRefresh = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<SpanshServiceStationItem>(), "Spansh service disposed.");
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshServiceStationItem>(), "Spansh está desactivado en Ajustes -> Integraciones.");
        if (string.IsNullOrWhiteSpace(commodityName))
            return (false, new List<SpanshServiceStationItem>(), "Mercancía vacía");

        int startGen = Volatile.Read(ref _cacheGeneration);
        long clampedSupply = Math.Clamp(minSupply, 1, 10_000_000);
        string cacheKey = BuildSearchCacheKey("comm", $"{commodityName.Trim()}|{clampedSupply}|{(requireLargePad ? 1 : 0)}", referenceSystem, referenceCoords);
        if (TryGetCachedSearch<SpanshServiceStationItem>(cacheKey, forceRefresh, out var cachedList, out string cachedMsg))
            return (true, cachedList, cachedMsg);

        var filters = new Dictionary<string, object>
        {
            ["market"] = new object[]
            {
                new { name = commodityName.Trim(), supply = new { comparison = "<=>", value = new[] { clampedSupply, 10000000L } } }
            }
        };
        if (requireLargePad)
            filters["has_large_pad"] = new { value = true };

        var res = await ExecuteStationSearchAsync(filters, referenceSystem, referenceCoords, ct).ConfigureAwait(false);
        if (res.Success)
            StoreCachedSearch(cacheKey, res.Results, res.Message, DynamicSearchCacheTtl, startGen);
        return res;
    }

    public async Task<(bool Success, List<SpanshServiceStationItem> Results, string Message)> SearchShipOrModuleAsync(
        string query,
        bool isShip,
        bool liYongRuiDiscount,
        string referenceSystem,
        double[]? referenceCoords,
        CancellationToken ct = default,
        bool forceRefresh = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<SpanshServiceStationItem>(), "Spansh service disposed.");
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshServiceStationItem>(), "Spansh está desactivado en Ajustes -> Integraciones.");
        if (string.IsNullOrWhiteSpace(query))
            return (false, new List<SpanshServiceStationItem>(), "Introduce un nombre de nave o módulo");

        int startGen = Volatile.Read(ref _cacheGeneration);
        string cacheKey = BuildSearchCacheKey("item", $"{(isShip ? "S" : "M")}|{query.Trim()}|{(liYongRuiDiscount ? 1 : 0)}", referenceSystem, referenceCoords);
        if (TryGetCachedSearch<SpanshServiceStationItem>(cacheKey, forceRefresh, out var cachedList, out string cachedMsg))
            return (true, cachedList, cachedMsg);

        var filters = new Dictionary<string, object>();
        if (isShip)
            filters["ships"] = new object[] { new { name = new[] { query.Trim() } } };
        else
            filters["modules"] = new object[] { new { name = new[] { query.Trim() } } };

        if (liYongRuiDiscount)
            filters["controlling_power"] = new { value = new[] { "Li Yong-Rui" } };

        var res = await ExecuteStationSearchAsync(filters, referenceSystem, referenceCoords, ct).ConfigureAwait(false);
        if (res.Success)
            StoreCachedSearch(cacheKey, res.Results, res.Message, DynamicSearchCacheTtl, startGen);
        return res;
    }

    private async Task<(bool Success, List<SpanshServiceStationItem> Results, string Message)> ExecuteStationSearchAsync(
        Dictionary<string, object> filters,
        string referenceSystem,
        double[]? referenceCoords,
        CancellationToken ct)
    {
        var payload = new Dictionary<string, object>
        {
            ["filters"] = filters,
            ["sort"] = DistanceAscSort,
            ["size"] = 8,
            ["page"] = 0
        };
        SetReferenceLocation(payload, referenceSystem, referenceCoords);

        if (Interlocked.Read(ref _rateLimitCooldownUntilTicks) > _timeProvider.GetUtcNow().UtcTicks)
            return (false, new List<SpanshServiceStationItem>(), "Spansh en espera por límite de peticiones.");

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            using var content = CreateJsonContent(payload);
            using var resp = await _httpClient.PostHeadersReadAsync("https://spansh.co.uk/api/stations/search", content, effectiveCt).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if (CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
                    CommunitySyncHelpers.ApplyRetryAfterCooldown(resp, ref _rateLimitCooldownUntilTicks, TimeSpan.FromSeconds(15));
                return (false, new List<SpanshServiceStationItem>(), $"Spansh HTTP {(int)resp.StatusCode}");
            }

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 4 * 1024 * 1024, effectiveCt).ConfigureAwait(false);
            var results = ParseStationSearchResults(doc.RootElement);
            return (true, results, $"Spansh: {results.Count}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
            return (false, new List<SpanshServiceStationItem>(), "Spansh service disposed.");
        }
        catch (ObjectDisposedException)
        {
            return (false, new List<SpanshServiceStationItem>(), "Spansh service disposed.");
        }
        catch (Exception ex)
        {
            return (false, new List<SpanshServiceStationItem>(), $"Spansh: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    internal static List<SpanshServiceStationItem> ParseStationSearchResults(JsonElement root)
    {
        var results = new List<SpanshServiceStationItem>();
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("results", out var arr) ||
            arr.ValueKind != JsonValueKind.Array)
            return results;

        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            string sys = GetStr(item, "system_name") ?? "";
            string sta = GetStr(item, "name") ?? "";
            double distLy = Math.Round(Math.Max(0.0, GetDouble(item, "distance") ?? 0), 1);
            double distLs = Math.Round(Math.Max(0.0, GetDouble(item, "distance_to_arrival") ?? 0), 0);
            bool hasLarge = item.TryGetProperty("has_large_pad", out var lp) && lp.ValueKind == JsonValueKind.True;
            string pad = hasLarge ? "L" : "M/S";
            string type = GetStr(item, "type") ?? "";
            double? sx = GetDouble(item, "system_x") ?? GetDouble(item, "x");
            double? sy = GetDouble(item, "system_y") ?? GetDouble(item, "y");
            double? sz = GetDouble(item, "system_z") ?? GetDouble(item, "z");
            if (!string.IsNullOrWhiteSpace(sys) && !string.IsNullOrWhiteSpace(sta))
            {
                results.Add(new SpanshServiceStationItem(
                    sys,
                    sta,
                    $"{distLy:0.0} AL",
                    pad,
                    string.IsNullOrWhiteSpace(type) ? $"{distLs:N0} LS" : $"{type} · {distLs:N0} LS",
                    sx, sy, sz));
            }
        }
        return results;
    }

    public async Task<(bool Success, List<SpanshMiningRingItem> Results, string Message)> SearchMiningRingsAsync(
        string mineralName,
        string referenceSystem,
        double[]? referenceCoords,
        CancellationToken ct = default,
        bool forceRefresh = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<SpanshMiningRingItem>(), "Spansh service disposed.");
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshMiningRingItem>(), "Spansh está desactivado en Ajustes -> Integraciones.");
        if (string.IsNullOrWhiteSpace(mineralName))
            return (false, new List<SpanshMiningRingItem>(), "Mineral vacío");

        int startGen = Volatile.Read(ref _cacheGeneration);
        string cleanMineral = mineralName.Trim();
        string cacheKey = BuildSearchCacheKey("mining", cleanMineral, referenceSystem, referenceCoords);
        if (TryGetCachedSearch<SpanshMiningRingItem>(cacheKey, forceRefresh, out var cachedList, out string cachedMsg))
            return (true, cachedList, cachedMsg);

        var filters = new Dictionary<string, object>
        {
            ["reserve_level"] = new { value = new[] { "Pristine" } },
            ["rings"] = new object[]
            {
                new
                {
                    signals = new object[]
                    {
                        new { name = new[] { cleanMineral }, count = new { comparison = "<=>", value = new[] { 1, 20 } } }
                    }
                }
            }
        };

        var payload = new Dictionary<string, object>
        {
            ["filters"] = filters,
            ["sort"] = DistanceAscSort,
            ["size"] = 8,
            ["page"] = 0
        };
        SetReferenceLocation(payload, referenceSystem, referenceCoords);

        if (Interlocked.Read(ref _rateLimitCooldownUntilTicks) > _timeProvider.GetUtcNow().UtcTicks)
            return (false, new List<SpanshMiningRingItem>(), "Spansh en espera por límite de peticiones.");

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            using var content = CreateJsonContent(payload);
            using var resp = await _httpClient.PostHeadersReadAsync("https://spansh.co.uk/api/bodies/search", content, effectiveCt).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if (CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
                    CommunitySyncHelpers.ApplyRetryAfterCooldown(resp, ref _rateLimitCooldownUntilTicks, TimeSpan.FromSeconds(15));
                return (false, new List<SpanshMiningRingItem>(), $"Spansh HTTP {(int)resp.StatusCode}");
            }

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 4 * 1024 * 1024, effectiveCt).ConfigureAwait(false);
            var list = new List<SpanshMiningRingItem>();
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("results", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;
                    string sys = GetStr(item, "system_name") ?? "";
                    string bName = GetStr(item, "name") ?? "";
                    double distLy = Math.Round(Math.Max(0.0, GetDouble(item, "distance") ?? 0), 1);

                    string ringName = bName;
                    string ringType = "";
                    string signalsText = cleanMineral;
                    if (item.TryGetProperty("rings", out var rings) && rings.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var r in rings.EnumerateArray())
                        {
                            if (r.ValueKind == JsonValueKind.Object &&
                                r.TryGetProperty("signals", out var sigs) &&
                                sigs.ValueKind == JsonValueKind.Array)
                            {
                                var matched = new List<string>();
                                foreach (var s in sigs.EnumerateArray())
                                {
                                    if (s.ValueKind != JsonValueKind.Object)
                                        continue;
                                    string sn = GetStr(s, "name") ?? "";
                                    int cnt = GetInt(s, "count") ?? 0;
                                    if (sn.Equals(cleanMineral, StringComparison.OrdinalIgnoreCase) && cnt > 0)
                                        matched.Add($"{sn} ×{cnt}");
                                }
                                if (matched.Count > 0)
                                {
                                    ringName = GetStr(r, "name") ?? bName;
                                    ringType = GetStr(r, "type") ?? "";
                                    signalsText = string.Join(", ", matched);
                                    break;
                                }
                            }
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(sys))
                        list.Add(new SpanshMiningRingItem(sys, bName, ringName, ringType, $"{distLy:0.0} AL", signalsText));
                }
            }
            string msg = $"Spansh: {list.Count}";
            StoreCachedSearch(cacheKey, list, msg, StaticSearchCacheTtl, startGen);
            return (true, list, msg);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
            return (false, new List<SpanshMiningRingItem>(), "Spansh service disposed.");
        }
        catch (ObjectDisposedException)
        {
            return (false, new List<SpanshMiningRingItem>(), "Spansh service disposed.");
        }
        catch (Exception ex)
        {
            return (false, new List<SpanshMiningRingItem>(), $"Spansh: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    /// <summary>
    /// Searches nearby landable planetary bodies containing a target raw material or matching a subtype via Spansh /api/bodies/search.
    /// </summary>
    public async Task<(bool Success, List<SpanshBodySearchItem> Results, string Message)> SearchBodiesAsync(
        string query,
        string referenceSystem,
        double[]? starPos,
        double maxDistanceLy = 100,
        CancellationToken ct = default,
        bool forceRefresh = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<SpanshBodySearchItem>(), "Spansh service disposed.");
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshBodySearchItem>(), "Spansh API is disabled.");

        string cleanQuery = (query ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanQuery))
            return (false, new List<SpanshBodySearchItem>(), "Enter a material or body type.");

        int startGen = Volatile.Read(ref _cacheGeneration);
        double clampedDist = FiniteClamp(maxDistanceLy, 10, 500, 100);
        string cacheKey = BuildSearchCacheKey("bodies", $"{cleanQuery}|{clampedDist.ToString("0", CultureInfo.InvariantCulture)}", referenceSystem, starPos);
        if (TryGetCachedSearch<SpanshBodySearchItem>(cacheKey, forceRefresh, out var cachedList, out string cachedMsg))
            return (true, cachedList, cachedMsg);

        var filters = new Dictionary<string, object>
        {
            ["is_landable"] = new { value = true },
            ["distance"] = new { min = "0", max = clampedDist.ToString("0", CultureInfo.InvariantCulture) }
        };
        bool isSubtypeQuery = KnownBodySubtypeTerms.Any(t => cleanQuery.Contains(t, StringComparison.OrdinalIgnoreCase));
        if (isSubtypeQuery)
            filters["subtype"] = new { value = new[] { cleanQuery } };
        else
            filters["materials"] = new[] { new { name = cleanQuery, comparison = "<=>", value = new[] { 1.0, 100.0 } } };

        var payload = new Dictionary<string, object>
        {
            ["filters"] = filters,
            ["sort"] = DistanceAscSort,
            ["size"] = 20,
            ["page"] = 0
        };
        SetReferenceLocation(payload, referenceSystem, starPos);

        if (Interlocked.Read(ref _rateLimitCooldownUntilTicks) > _timeProvider.GetUtcNow().UtcTicks)
            return (false, new List<SpanshBodySearchItem>(), "Spansh en espera por límite de peticiones.");

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            using var content = CreateJsonContent(payload);
            using var resp = await _httpClient.PostHeadersReadAsync("https://spansh.co.uk/api/bodies/search", content, effectiveCt).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if (CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
                    CommunitySyncHelpers.ApplyRetryAfterCooldown(resp, ref _rateLimitCooldownUntilTicks, TimeSpan.FromSeconds(15));
                return (false, new List<SpanshBodySearchItem>(), $"Spansh HTTP {(int)resp.StatusCode}");
            }

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 4 * 1024 * 1024, effectiveCt).ConfigureAwait(false);
            var list = new List<SpanshBodySearchItem>();
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("results", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var b in arr.EnumerateArray())
                {
                    if (b.ValueKind != JsonValueKind.Object)
                        continue;
                    string sys = GetStr(b, "system_name") ?? "";
                    string name = GetStr(b, "name") ?? "";
                    string subType = GetStr(b, "subtype") ?? "";
                    double dist = Math.Round(Math.Max(0.0, GetDouble(b, "distance") ?? 0), 1);
                    double? grav = GetDouble(b, "gravity") is double g && double.IsFinite(g) && g >= 0 ? Math.Round(g, 2) : null;
                    bool landable = b.TryGetProperty("is_landable", out var lp) && lp.ValueKind == JsonValueKind.True;

                    string mats = "";
                    if (b.TryGetProperty("materials", out var mArr) && mArr.ValueKind == JsonValueKind.Array)
                    {
                        mats = string.Join(", ", mArr.EnumerateArray().Select(static m =>
                        {
                            if (m.ValueKind != JsonValueKind.Object)
                                return "";
                            string mn = GetStr(m, "name") ?? "";
                            double pct = Math.Max(0.0, GetDouble(m, "share") ?? 0);
                            return !string.IsNullOrWhiteSpace(mn) ? $"{mn} {pct:0.0}%" : "";
                        }).Where(static s => !string.IsNullOrWhiteSpace(s)).Take(4));
                    }

                    if (!string.IsNullOrWhiteSpace(name))
                        list.Add(new SpanshBodySearchItem(sys, name, subType, dist, grav, landable, mats));
                }
            }

            string msg = $"Spansh Bodies: {list.Count}";
            StoreCachedSearch(cacheKey, list, msg, StaticSearchCacheTtl, startGen);
            return (true, list, msg);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
            return (false, new List<SpanshBodySearchItem>(), "Spansh service disposed.");
        }
        catch (ObjectDisposedException)
        {
            return (false, new List<SpanshBodySearchItem>(), "Spansh service disposed.");
        }
        catch (Exception ex)
        {
            return (false, new List<SpanshBodySearchItem>(), $"Spansh: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    /// <summary>
    /// Searches nearby Fleet Carriers offering a specific service (e.g., Vista Genomics, Repair, Shipyard) via Spansh /api/stations/search.
    /// </summary>
    public async Task<(bool Success, List<SpanshCarrierSearchItem> Results, string Message)> SearchFleetCarriersAsync(
        string requiredService,
        string referenceSystem,
        double[]? starPos,
        double maxDistanceLy = 500,
        CancellationToken ct = default,
        bool forceRefresh = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<SpanshCarrierSearchItem>(), "Spansh service disposed.");
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshCarrierSearchItem>(), "Spansh API is disabled.");

        int startGen = Volatile.Read(ref _cacheGeneration);
        double clampedDist = FiniteClamp(maxDistanceLy, 25, 2500, 500);
        string cacheKey = BuildSearchCacheKey("carriers", $"{(requiredService ?? "").Trim()}|{clampedDist.ToString("0", CultureInfo.InvariantCulture)}", referenceSystem, starPos);
        if (TryGetCachedSearch<SpanshCarrierSearchItem>(cacheKey, forceRefresh, out var cachedList, out string cachedMsg))
            return (true, cachedList, cachedMsg);

        var filters = new Dictionary<string, object>
        {
            ["type"] = new { value = new[] { "Drake-Class Carrier" } },
            ["distance"] = new { min = "0", max = clampedDist.ToString("0", CultureInfo.InvariantCulture) }
        };
        if (!string.IsNullOrWhiteSpace(requiredService))
            filters["services"] = new { value = new[] { requiredService.Trim() } };

        var payload = new Dictionary<string, object>
        {
            ["filters"] = filters,
            ["sort"] = DistanceAscSort,
            ["size"] = 20,
            ["page"] = 0
        };
        SetReferenceLocation(payload, referenceSystem, starPos);

        if (Interlocked.Read(ref _rateLimitCooldownUntilTicks) > _timeProvider.GetUtcNow().UtcTicks)
            return (false, new List<SpanshCarrierSearchItem>(), "Spansh en espera por límite de peticiones.");

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            using var content = CreateJsonContent(payload);
            using var resp = await _httpClient.PostHeadersReadAsync("https://spansh.co.uk/api/stations/search", content, effectiveCt).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if (CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
                    CommunitySyncHelpers.ApplyRetryAfterCooldown(resp, ref _rateLimitCooldownUntilTicks, TimeSpan.FromSeconds(15));
                return (false, new List<SpanshCarrierSearchItem>(), $"Spansh HTTP {(int)resp.StatusCode}");
            }

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 4 * 1024 * 1024, effectiveCt).ConfigureAwait(false);
            var list = ParseCarrierSearchResults(doc.RootElement);
            string msg = $"Spansh Carriers: {list.Count}";
            StoreCachedSearch(cacheKey, list, msg, DynamicSearchCacheTtl, startGen);
            return (true, list, msg);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
            return (false, new List<SpanshCarrierSearchItem>(), "Spansh service disposed.");
        }
        catch (ObjectDisposedException)
        {
            return (false, new List<SpanshCarrierSearchItem>(), "Spansh service disposed.");
        }
        catch (Exception ex)
        {
            return (false, new List<SpanshCarrierSearchItem>(), $"Spansh: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    internal static List<SpanshCarrierSearchItem> ParseCarrierSearchResults(JsonElement root)
    {
        var list = new List<SpanshCarrierSearchItem>();
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("results", out var arr) ||
            arr.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var st in arr.EnumerateArray())
        {
            if (st.ValueKind != JsonValueKind.Object)
                continue;
            string callsign = GetStr(st, "name") ?? "";
            string sys = GetStr(st, "system_name") ?? "";
            double dist = Math.Round(Math.Max(0.0, GetDouble(st, "distance") ?? 0), 1);
            string updatedRaw = GetStr(st, "updated_at") ?? "";
            string updatedDisp = DateTimeOffset.TryParse(updatedRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
                ? dt.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.CurrentCulture)
                : "—";

            string servicesSummary = "";
            if (st.TryGetProperty("services", out var svArr) && svArr.ValueKind == JsonValueKind.Array)
            {
                servicesSummary = string.Join(", ", svArr.EnumerateArray()
                    .Select(static s => s.ValueKind switch
                    {
                        JsonValueKind.Object => GetStr(s, "name") ?? "",
                        JsonValueKind.String => s.GetString() ?? "",
                        _ => ""
                    })
                    .Where(static x => !string.IsNullOrWhiteSpace(x))
                    .Take(5));
            }

            if (!string.IsNullOrWhiteSpace(callsign))
                list.Add(new SpanshCarrierSearchItem(callsign, sys, dist, servicesSummary, updatedDisp));
        }

        return list;
    }

}
