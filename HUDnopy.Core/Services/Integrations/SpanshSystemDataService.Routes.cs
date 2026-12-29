// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Integrations/SpanshSystemDataService.Routes.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Spansh neutron/galaxy/trade route plotting, CSV parsing, and local route-system intel lookup.
// -----------------------------------------------------------------------------

using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HUDnopy.Models;
using static HUDnopy.Services.JsonElementExtensions;

namespace HUDnopy.Services;

public sealed partial class SpanshSystemDataService
{
    public async Task<(bool Success, List<SpanshRouteWaypoint> Waypoints, string Message)> PlotSpanshRouteAsync(
        string mode,
        string fromSystem,
        string toSystem,
        double jumpRange,
        long carrierUsedMass = 0,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<SpanshRouteWaypoint>(), "Spansh service disposed.");
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshRouteWaypoint>(), "Spansh está desactivado en Ajustes -> Integraciones.");
        if (!HttpClientHeaderDefaults.IsValidSystemName(fromSystem))
            return (false, new List<SpanshRouteWaypoint>(), "Sistema de origen desconocido");

        string clampedRange = FiniteClamp(jumpRange, 10, 120, 40).ToString("0.0", CultureInfo.InvariantCulture);
        string endpoint;
        var form = new List<KeyValuePair<string, string>>();
        if (mode is not ("carrier" or "tourist" or "galaxy"))
            form.Add(new("from", fromSystem.Trim()));

        switch (mode)
        {
            case "neutron":
                if (!HttpClientHeaderDefaults.IsValidSystemName(toSystem))
                    return (false, new List<SpanshRouteWaypoint>(), "Introduce sistema de destino");
                endpoint = "https://spansh.co.uk/api/route";
                form.Add(new("to", toSystem.Trim()));
                form.Add(new("range", clampedRange));
                form.Add(new("efficiency", "60"));
                break;

            case "riches":
                endpoint = "https://spansh.co.uk/api/riches/route";
                if (HttpClientHeaderDefaults.IsValidSystemName(toSystem))
                    form.Add(new("to", toSystem.Trim()));
                form.Add(new("range", clampedRange));
                form.Add(new("radius", "30"));
                form.Add(new("max_results", "20"));
                form.Add(new("min_value", "300000"));
                form.Add(new("max_distance", "5000"));
                form.Add(new("loop", HttpClientHeaderDefaults.IsValidSystemName(toSystem) ? "0" : "1"));
                break;

            case "exomastery":
                endpoint = "https://spansh.co.uk/api/exomastery/route";
                if (HttpClientHeaderDefaults.IsValidSystemName(toSystem))
                    form.Add(new("to", toSystem.Trim()));
                form.Add(new("range", clampedRange));
                form.Add(new("radius", "30"));
                form.Add(new("max_results", "20"));
                form.Add(new("min_value", "1000000"));
                form.Add(new("max_distance", "5000"));
                form.Add(new("loop", HttpClientHeaderDefaults.IsValidSystemName(toSystem) ? "0" : "1"));
                break;

            case "carrier":
                if (!HttpClientHeaderDefaults.IsValidSystemName(toSystem))
                    return (false, new List<SpanshRouteWaypoint>(), "Introduce sistema de destino");
                endpoint = "https://spansh.co.uk/api/fleetcarrier/route";
                form.Add(new("source", fromSystem.Trim()));
                form.Add(new("destinations", toSystem.Trim()));
                form.Add(new("capacity_used", Math.Max(0, carrierUsedMass).ToString(CultureInfo.InvariantCulture)));
                break;

            case "ammonia":
                endpoint = "https://spansh.co.uk/api/ammonia/route";
                if (HttpClientHeaderDefaults.IsValidSystemName(toSystem))
                    form.Add(new("to", toSystem.Trim()));
                form.Add(new("range", clampedRange));
                form.Add(new("radius", "40"));
                form.Add(new("max_results", "20"));
                form.Add(new("max_distance", "5000"));
                form.Add(new("loop", HttpClientHeaderDefaults.IsValidSystemName(toSystem) ? "0" : "1"));
                break;

            case "tourist":
                endpoint = "https://spansh.co.uk/api/tourist/route";
                if (HttpClientHeaderDefaults.IsValidSystemName(toSystem))
                    form.Add(new("destination", toSystem.Trim()));
                form.Add(new("source", fromSystem.Trim()));
                form.Add(new("range", clampedRange));
                form.Add(new("loop", HttpClientHeaderDefaults.IsValidSystemName(toSystem) ? "0" : "1"));
                break;

            case "galaxy":
                if (!HttpClientHeaderDefaults.IsValidSystemName(toSystem))
                    return (false, new List<SpanshRouteWaypoint>(), "Introduce sistema de destino");
                endpoint = "https://spansh.co.uk/api/generic/route";
                form.Add(new("source", fromSystem.Trim()));
                form.Add(new("destination", toSystem.Trim()));
                form.Add(new("range", clampedRange));
                form.Add(new("supercharge_multiplier", "4"));
                break;

            default:
                return (false, new List<SpanshRouteWaypoint>(), "Modo de ruta desconocido");
        }

        if (Interlocked.Read(ref _rateLimitCooldownUntilTicks) > _timeProvider.GetUtcNow().UtcTicks)
            return (false, new List<SpanshRouteWaypoint>(), "Spansh en espera por límite de peticiones.");

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            using var content = new FormUrlEncodedContent(form);
            using var postResp = await _httpClient.PostHeadersReadAsync(endpoint, content, effectiveCt).ConfigureAwait(false);
            if (!postResp.IsSuccessStatusCode)
            {
                if (CommunitySyncHelpers.IsRetryableHttpStatus(postResp.StatusCode))
                    CommunitySyncHelpers.ApplyRetryAfterCooldown(postResp, ref _rateLimitCooldownUntilTicks, TimeSpan.FromSeconds(15));
                return (false, new List<SpanshRouteWaypoint>(), $"Spansh HTTP {(int)postResp.StatusCode}");
            }

            using var postDoc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(postResp.Content, 1024 * 1024, effectiveCt).ConfigureAwait(false);
            string? jobId = GetStr(postDoc.RootElement, "job");
            if (string.IsNullOrWhiteSpace(jobId))
                return (false, new List<SpanshRouteWaypoint>(), GetStr(postDoc.RootElement, "error") ?? "Spansh no devolvió job ID");

            var (resultDoc, pollError) = await PollSpanshJobAsync(jobId, effectiveCt).ConfigureAwait(false);
            if (resultDoc is null)
                return (false, new List<SpanshRouteWaypoint>(), pollError ?? "Tiempo de espera agotado en Spansh");

            using (resultDoc)
            {
                var waypoints = ParseSpanshRouteResult(resultDoc.RootElement);
                return (true, waypoints, $"Spansh: {waypoints.Count} paradas");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
            return (false, new List<SpanshRouteWaypoint>(), "Spansh service disposed.");
        }
        catch (ObjectDisposedException)
        {
            return (false, new List<SpanshRouteWaypoint>(), "Spansh service disposed.");
        }
        catch (Exception ex)
        {
            return (false, new List<SpanshRouteWaypoint>(), $"Spansh: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    public async Task<(bool Success, List<SpanshTradeHopItem> Hops, string Message)> PlotTradeRouteAsync(
        string fromSystem,
        string fromStation,
        int cargoCapacity,
        long maxBudget,
        double jumpRange,
        bool requireLargePad,
        CancellationToken ct = default,
        bool forceRefresh = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<SpanshTradeHopItem>(), "Spansh service disposed.");
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, new List<SpanshTradeHopItem>(), "Spansh está desactivado en Ajustes -> Integraciones.");
        if (!HttpClientHeaderDefaults.IsValidSystemName(fromSystem))
            return (false, new List<SpanshTradeHopItem>(), "Sistema actual desconocido");

        double clampedJump = FiniteClamp(jumpRange, 15, 80, 30);
        int clampedCargo = Math.Clamp(cargoCapacity > 0 ? cargoCapacity : 100, 1, 794);
        long clampedBudget = Math.Clamp(maxBudget > 0 ? maxBudget : 10_000_000, 10_000, 500_000_000);
        string cacheKey = $"trade|{fromSystem.Trim().ToUpperInvariant()}|{(fromStation ?? "").Trim().ToUpperInvariant()}|{clampedCargo}|{clampedBudget}|{clampedJump.ToString("0.0", CultureInfo.InvariantCulture)}|{(requireLargePad ? 1 : 0)}";
        int startGen = Volatile.Read(ref _cacheGeneration);
        if (TryGetCachedSearch<SpanshTradeHopItem>(cacheKey, forceRefresh, out var cachedList, out string cachedMsg))
            return (true, cachedList, cachedMsg);

        var form = new List<KeyValuePair<string, string>>
        {
            new("system", fromSystem.Trim()),
            new("max_hops", "4"),
            new("max_hop_distance", clampedJump.ToString("0.0", CultureInfo.InvariantCulture)),
            new("max_cargo", clampedCargo.ToString(CultureInfo.InvariantCulture)),
            new("max_price", clampedBudget.ToString(CultureInfo.InvariantCulture)),
            new("requires_large_pad", requireLargePad ? "1" : "0"),
            new("allow_planetary", "0"),
            new("allow_player_owned", "0"),
            new("unique", "0")
        };
        if (!string.IsNullOrWhiteSpace(fromStation))
            form.Add(new("station", fromStation.Trim()));

        if (Interlocked.Read(ref _rateLimitCooldownUntilTicks) > _timeProvider.GetUtcNow().UtcTicks)
            return (false, new List<SpanshTradeHopItem>(), "Spansh en espera por límite de peticiones.");

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            using var content = new FormUrlEncodedContent(form);
            using var postResp = await _httpClient.PostHeadersReadAsync("https://spansh.co.uk/api/trade/route", content, effectiveCt).ConfigureAwait(false);
            if (!postResp.IsSuccessStatusCode)
            {
                if (CommunitySyncHelpers.IsRetryableHttpStatus(postResp.StatusCode))
                    CommunitySyncHelpers.ApplyRetryAfterCooldown(postResp, ref _rateLimitCooldownUntilTicks, TimeSpan.FromSeconds(15));
                return (false, new List<SpanshTradeHopItem>(), $"Spansh HTTP {(int)postResp.StatusCode}");
            }

            using var postDoc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(postResp.Content, 1024 * 1024, effectiveCt).ConfigureAwait(false);
            string? jobId = GetStr(postDoc.RootElement, "job");
            if (string.IsNullOrWhiteSpace(jobId))
                return (false, new List<SpanshTradeHopItem>(), GetStr(postDoc.RootElement, "error") ?? "Spansh no devolvió job ID");

            var (resultDoc, pollError) = await PollSpanshJobAsync(jobId, effectiveCt).ConfigureAwait(false);
            if (resultDoc is null)
                return (false, new List<SpanshTradeHopItem>(), pollError ?? "Tiempo de espera agotado en Spansh");

            using (resultDoc)
            {
                var hops = ParseTradeRouteHops(resultDoc.RootElement);
                string msg = $"Spansh: {hops.Count} tramos";
                StoreCachedSearch(cacheKey, hops, msg, DynamicSearchCacheTtl, startGen);
                return (true, hops, msg);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
            return (false, new List<SpanshTradeHopItem>(), "Spansh service disposed.");
        }
        catch (ObjectDisposedException)
        {
            return (false, new List<SpanshTradeHopItem>(), "Spansh service disposed.");
        }
        catch (Exception ex)
        {
            return (false, new List<SpanshTradeHopItem>(), $"Spansh: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    internal static List<SpanshTradeHopItem> ParseTradeRouteHops(JsonElement root)
    {
        var hops = new List<SpanshTradeHopItem>();
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("result", out var resArr) ||
            resArr.ValueKind != JsonValueKind.Array)
            return hops;

        int idx = 1;
        foreach (var hop in resArr.EnumerateArray())
        {
            if (hop.ValueKind != JsonValueKind.Object)
                continue;
            string srcSys = GetStr(hop, "source", "system") ?? "";
            string srcSta = GetStr(hop, "source", "station") ?? "";
            string dstSys = GetStr(hop, "destination", "system") ?? "";
            string dstSta = GetStr(hop, "destination", "station") ?? "";
            double dist = Math.Round(Math.Max(0.0, GetDouble(hop, "distance") ?? 0), 1);
            long profit = GetLong(hop, "total_profit") ?? 0;

            string commSummary = "";
            if (hop.TryGetProperty("commodities", out var cArr) && cArr.ValueKind == JsonValueKind.Array)
            {
                commSummary = string.Join(", ", cArr.EnumerateArray().Select(static c =>
                {
                    if (c.ValueKind != JsonValueKind.Object)
                        return "";
                    string cn = GetStr(c, "name") ?? "";
                    int amt = GetInt(c, "amount") ?? 0;
                    return amt > 0 ? $"{cn} ×{amt}" : cn;
                }).Where(static x => !string.IsNullOrWhiteSpace(x)));
            }

            hops.Add(new SpanshTradeHopItem(idx++, srcSys, srcSta, dstSys, dstSta, commSummary, $"{profit:N0} CR", $"{dist:0.0} AL"));
        }

        return hops;
    }

    internal static bool IsSafeSpanshJobId(string? jobId)
    {
        if (string.IsNullOrEmpty(jobId) || jobId.Length > 128)
            return false;
        foreach (char c in jobId)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
                return false;
        }
        return true;
    }

    private async Task<(JsonDocument? Doc, string? Error)> PollSpanshJobAsync(string jobId, CancellationToken ct = default)
    {
        if (!IsSafeSpanshJobId(jobId))
            return (null, "Spansh devolvió un job ID inválido.");

        string url = $"https://spansh.co.uk/api/results/{Uri.EscapeDataString(jobId)}";
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadlineCts.CancelAfter(TimeSpan.FromSeconds(50));
        CancellationToken pollCt = deadlineCts.Token;

        try
        {
            for (int attempt = 0; attempt < 25; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1200), _timeProvider, pollCt).ConfigureAwait(false);
                if (!_configService.Current.EnableSpanshSystemData)
                    return (null, "Spansh está desactivado en Ajustes -> Integraciones.");
                HttpResponseMessage resp;
                try
                {
                    resp = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, pollCt).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && !deadlineCts.IsCancellationRequested)
                {
                    // Treat a single per-request HttpClient timeout as transient while the overall 50s job deadline remains.
                    continue;
                }

                using (resp)
                {
                    int code = (int)resp.StatusCode;
                    if (!resp.IsSuccessStatusCode)
                    {
                        if (code is >= 300 and < 400)
                            return (null, $"Spansh HTTP {code}");
                        if (code == 429)
                        {
                            TimeSpan wait = HttpClientHeaderDefaults.TryGetRetryAfterDelay(resp, TimeSpan.FromSeconds(15), _timeProvider)
                                ?? TimeSpan.FromSeconds(3);
                            await Task.Delay(wait, _timeProvider, pollCt).ConfigureAwait(false);
                            if (!_configService.Current.EnableSpanshSystemData)
                                return (null, "Spansh está desactivado en Ajustes -> Integraciones.");
                            continue;
                        }
                        if (code >= 400 && code < 500)
                        {
                            string? errText = null;
                            try
                            {
                                using var errDoc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 64 * 1024, pollCt).ConfigureAwait(false);
                                errText = GetStr(errDoc.RootElement, "error");
                            }
                            catch
                            {
                            }
                            return (null, !string.IsNullOrWhiteSpace(errText) ? $"Spansh: {errText}" : $"Spansh HTTP {code}");
                        }
                        continue;
                    }

                    JsonDocument? doc = null;
                    try
                    {
                        doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 4 * 1024 * 1024, pollCt).ConfigureAwait(false);
                        string? errProp = GetStr(doc.RootElement, "error");
                        if (!string.IsNullOrWhiteSpace(errProp))
                            return (null, $"Spansh: {errProp}");

                        string status = GetStr(doc.RootElement, "status") ?? "";
                        if (status.Equals("ok", StringComparison.OrdinalIgnoreCase))
                        {
                            var resultDoc = doc;
                            doc = null;
                            return (resultDoc, null);
                        }
                        if (status.Equals("error", StringComparison.OrdinalIgnoreCase) ||
                            status.Equals("failed", StringComparison.OrdinalIgnoreCase))
                        {
                            return (null, "Spansh devolvió error al calcular la ruta.");
                        }
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested && !deadlineCts.IsCancellationRequested)
                    {
                        // Retry on individual poll response read timeout while deadline remains.
                    }
                    finally
                    {
                        doc?.Dispose();
                    }
                }
            }
            return (null, "Tiempo de espera agotado en Spansh");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadlineCts.IsCancellationRequested)
        {
            return (null, "Tiempo de espera agotado en Spansh");
        }
    }

    internal static List<SpanshRouteWaypoint> ParseSpanshRouteResult(JsonElement root)
    {
        var list = new List<SpanshRouteWaypoint>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("result", out var res))
            return list;

        JsonElement jumpsArr;
        if (res.ValueKind == JsonValueKind.Array)
            jumpsArr = res;
        else if (res.ValueKind == JsonValueKind.Object &&
                 res.TryGetProperty("system_jumps", out var sj) &&
                 sj.ValueKind == JsonValueKind.Array)
            jumpsArr = sj;
        else if (res.ValueKind == JsonValueKind.Object &&
                 res.TryGetProperty("jumps", out var j) &&
                 j.ValueKind == JsonValueKind.Array)
            jumpsArr = j;
        else
            return list;

        int idx = 1;
        foreach (var item in jumpsArr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            string sys = GetStr(item, "system") ?? GetStr(item, "name") ?? "";
            if (string.IsNullOrWhiteSpace(sys))
                continue;

            double dist = GetDouble(item, "distance_jumped") ?? GetDouble(item, "distance") ?? 0;
            bool isNeutron = (item.TryGetProperty("neutron_star", out var nsp) && nsp.ValueKind == JsonValueKind.True) ||
                             (item.TryGetProperty("has_neutron", out var hnp) && hnp.ValueKind == JsonValueKind.True);
            double? wx = GetDouble(item, "x");
            double? wy = GetDouble(item, "y");
            double? wz = GetDouble(item, "z");
            string? starClass = GetStr(item, "star_class") ?? GetStr(item, "subtype");

            var detailParts = new List<string>();
            if (isNeutron) detailParts.Add("⚡ Neutrones");
            if (GetDouble(item, "fuel_used") is double fuelUsed)
                detailParts.Add($"Fuel: {fuelUsed.ToString("0.#", CultureInfo.InvariantCulture)} t");
            if (item.TryGetProperty("bodies", out var bArr) && bArr.ValueKind == JsonValueKind.Array && bArr.GetArrayLength() > 0)
            {
                var bodies = bArr.EnumerateArray()
                    .Select(static b => GetStr(b, "name") ?? "")
                    .Where(static n => !string.IsNullOrWhiteSpace(n))
                    .Take(3)
                    .ToList();
                if (bodies.Count > 0)
                    detailParts.Add(string.Join(", ", bodies));
            }

            list.Add(new SpanshRouteWaypoint(idx++, sys, dist > 0 ? $"{dist:0.0} AL" : "—", string.Join(" · ", detailParts), isNeutron, false, wx, wy, wz, starClass));
        }

        return list;
    }

    public static List<SpanshRouteWaypoint> ParseSpanshCsvRoute(string filePath)
    {
        var list = new List<SpanshRouteWaypoint>();
        if (string.IsNullOrWhiteSpace(filePath) || JournalEventHelpers.HasReparsePointInPath(filePath) || !File.Exists(filePath))
            return list;

        const int MaxCsvColumns = 128;
        const int MaxCsvLineLength = 64 * 1024;

        static int SplitCsvInto(string line, List<string> target, StringBuilder sb)
        {
            target.Clear();
            sb.Clear();
            bool inQuotes = false;
            int len = Math.Min(line.Length, MaxCsvLineLength);
            for (int i = 0; i < len; i++)
            {
                char c = line[i];
                if (c == '"')
                {
                    if (inQuotes && i + 1 < len && line[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = !inQuotes;
                    }
                    continue;
                }
                if (c == ',' && !inQuotes)
                {
                    if (target.Count >= MaxCsvColumns - 1)
                        break;
                    target.Add(sb.ToString().Trim());
                    sb.Clear();
                    continue;
                }
                sb.Append(c);
            }
            target.Add(sb.ToString().Trim());
            return target.Count;
        }

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length > 10 * 1024 * 1024)
            {
                AppDiagnosticsLogger.Warn("Spansh", $"Refused oversized CSV route file ({fs.Length} bytes).");
                return list;
            }
            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? headerLine = reader.ReadLine();
            if (headerLine is null)
                return list;

            var cols = new List<string>(32);
            var sb = new StringBuilder(256);
            SplitCsvInto(headerLine, cols, sb);
            string[] headers = cols.ToArray();
            int sysIdx = Array.FindIndex(headers, static h => h.Contains("System", StringComparison.OrdinalIgnoreCase));
            if (sysIdx < 0) sysIdx = 0;

            int distIdx = Array.FindIndex(headers, static h => h.Equals("Distance", StringComparison.OrdinalIgnoreCase));
            if (distIdx < 0)
                distIdx = Array.FindIndex(headers, static h => h.Contains("Distance To Jump", StringComparison.OrdinalIgnoreCase));
            bool distIsArrivalLs = false;
            if (distIdx < 0)
            {
                distIdx = Array.FindIndex(headers, static h =>
                    h.Contains("Distance To Arrival", StringComparison.OrdinalIgnoreCase));
                if (distIdx >= 0)
                    distIsArrivalLs = true;
            }
            if (distIdx < 0)
                distIdx = Array.FindIndex(headers, static h => h.Contains("Distance", StringComparison.OrdinalIgnoreCase));

            int bodyIdx = Array.FindIndex(headers, static h => h.Contains("Body", StringComparison.OrdinalIgnoreCase));

            int fuelIdx = Array.FindIndex(headers, static h => h.Contains("Tritium", StringComparison.OrdinalIgnoreCase));
            string fuelLabel = "Tritio";
            if (fuelIdx < 0)
            {
                fuelIdx = Array.FindIndex(headers, static h => h.Contains("Fuel Used", StringComparison.OrdinalIgnoreCase));
                fuelLabel = "Combustible";
            }
            if (fuelIdx < 0)
            {
                fuelIdx = Array.FindIndex(headers, static h => h.Contains("Fuel", StringComparison.OrdinalIgnoreCase));
                fuelLabel = "Combustible";
            }

            int neutronIdx = Array.FindIndex(headers, static h => h.Contains("Neutron", StringComparison.OrdinalIgnoreCase));

            int idx = 1;
            int rows = 0;
            string? line;
            while ((line = reader.ReadLine()) is not null && rows < 10_000)
            {
                rows++;
                if (string.IsNullOrWhiteSpace(line)) continue;
                int colCount = SplitCsvInto(line, cols, sb);
                if (sysIdx >= colCount || string.IsNullOrWhiteSpace(cols[sysIdx])) continue;

                string sys = cols[sysIdx];
                string dist = distIdx >= 0 && distIdx < colCount && !string.IsNullOrWhiteSpace(cols[distIdx])
                    ? $"{cols[distIdx]} {(distIsArrivalLs ? "LS" : "AL")}"
                    : "—";

                bool isNeutron = neutronIdx >= 0 && neutronIdx < colCount &&
                    (cols[neutronIdx].Equals("true", StringComparison.OrdinalIgnoreCase) ||
                     cols[neutronIdx].Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                     cols[neutronIdx].Equals("1", StringComparison.Ordinal));

                var details = new List<string>();
                if (isNeutron)
                    details.Add("⚡ Neutrones");
                if (bodyIdx >= 0 && bodyIdx < colCount && !string.IsNullOrWhiteSpace(cols[bodyIdx]))
                    details.Add(cols[bodyIdx]);
                if (fuelIdx >= 0 && fuelIdx < colCount && !string.IsNullOrWhiteSpace(cols[fuelIdx]))
                    details.Add($"{fuelLabel}: {cols[fuelIdx]} t");

                list.Add(new SpanshRouteWaypoint(idx++, sys, dist, string.Join(" · ", details), isNeutron, false));
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Spansh", $"Failed to read Spansh CSV route file '{filePath}': {ex.Message}");
        }

        return list;
    }

    private sealed record CachedRouteSpansh(RouteSystemSpanshSummary Summary, DateTimeOffset CachedAtUtc);
    private static readonly TimeSpan RouteSummaryCacheTtl = TimeSpan.FromMinutes(30);
    private readonly ConcurrentDictionary<string, CachedRouteSpansh> _routeSpanshCache =
        new(StringComparer.OrdinalIgnoreCase);
    private int _routeCachePruneLock;

    private async Task<RouteSystemSpanshSummary?> TryBuildRouteSummaryFromLocalCacheAsync(
        string systemName,
        DateTimeOffset now,
        int expectedCacheGen,
        CancellationToken ct)
    {
        SpanshSystemSnapshot? snap = null;
        var current = State.Snapshot;
        if (current is not null &&
            string.Equals(current.Name.Trim(), systemName, StringComparison.OrdinalIgnoreCase) &&
            now - current.FetchedAtUtc < CacheLifetime)
        {
            snap = current;
        }
        else
        {
            ulong cachedId64 = 0;
            lock (_cacheLock)
            {
                _systemNameToId64.TryGetValue(systemName, out cachedId64);
            }
            if (cachedId64 != 0)
            {
                var diskOrMem = await ReadCacheAsync(cachedId64, expectedCacheGen, ct).ConfigureAwait(false);
                if (diskOrMem is not null &&
                    string.Equals(diskOrMem.Name.Trim(), systemName, StringComparison.OrdinalIgnoreCase) &&
                    now - diskOrMem.FetchedAtUtc < CacheLifetime)
                {
                    snap = diskOrMem;
                }
            }
        }

        if (snap is null)
            return null;

        int stationCount = 0;
        var topStations = new List<string>(4);
        foreach (var st in snap.Stations)
        {
            if (st is null || IsFleetCarrierStationType(st.Type))
                continue;
            stationCount++;
            if (topStations.Count < 4 && !string.IsNullOrWhiteSpace(st.Name))
                topStations.Add(st.Name);
        }

        return new RouteSystemSpanshSummary(
            systemName,
            snap.BodyCount > 0 ? snap.BodyCount : snap.Bodies.Count,
            stationCount,
            string.Join(", ", topStations),
            snap.Allegiance,
            snap.Government,
            snap.Economy,
            snap.Security,
            snap.Population,
            snap.PowerInfo);
    }

    /// <summary>
    /// Side-effect-free, cached Spansh system lookup for a route jump (stations, bodies, economy, security, Powerplay).
    /// Respects AppConfig.EnableSpanshSystemData and never mutates the active system snapshot.
    /// </summary>
    public async Task<RouteSystemSpanshSummary?> LookupRouteSystemSpanshAsync(string systemName, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            !_configService.Current.EnableSpanshSystemData ||
            !HttpClientHeaderDefaults.IsValidSystemName(systemName))
            return null;

        string key = systemName.Trim();
        int startGen = Volatile.Read(ref _cacheGeneration);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (_routeSpanshCache.TryGetValue(key, out var cached) && now - cached.CachedAtUtc < RouteSummaryCacheTtl)
            return cached.Summary;

        if (await TryBuildRouteSummaryFromLocalCacheAsync(key, now, startGen, ct).ConfigureAwait(false) is { } localSummary)
        {
            if (IsEnabled && Volatile.Read(ref _cacheGeneration) == startGen)
                _routeSpanshCache[key] = new CachedRouteSpansh(localSummary, now);
            return localSummary;
        }
        if (_routeSpanshCache.Count >= 250 && Interlocked.CompareExchange(ref _routeCachePruneLock, 1, 0) == 0)
        {
            try
            {
                foreach (var kv in _routeSpanshCache)
                {
                    if (now - kv.Value.CachedAtUtc >= RouteSummaryCacheTtl)
                        _routeSpanshCache.TryRemove(kv);
                }
                if (_routeSpanshCache.Count >= 250)
                {
                    int removed = 0;
                    foreach (var kv in _routeSpanshCache)
                    {
                        if (removed >= 50)
                            break;
                        if (_routeSpanshCache.TryRemove(kv))
                            removed++;
                    }
                }
            }
            finally
            {
                Volatile.Write(ref _routeCachePruneLock, 0);
            }
        }

        if (Interlocked.Read(ref _rateLimitCooldownUntilTicks) > now.UtcTicks)
            return null;

        try
        {
            if (!IsEnabled)
                return null;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            var token = timeoutCts.Token;

            var payload = new
            {
                filters = new { name = new { value = key } },
                size = 1,
                page = 0
            };
            using var content = CreateJsonContent(payload);
            using var resp = await _httpClient.PostHeadersReadAsync("https://spansh.co.uk/api/systems/search", content, token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if (CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
                    CommunitySyncHelpers.ApplyRetryAfterCooldown(resp, ref _rateLimitCooldownUntilTicks, TimeSpan.FromSeconds(15));
                return null;
            }

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 2 * 1024 * 1024, token).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("results", out var results) ||
                results.ValueKind != JsonValueKind.Array ||
                results.GetArrayLength() == 0)
            {
                return null;
            }

            var sys = results[0];
            if (sys.ValueKind != JsonValueKind.Object)
                return null;
            string matchedName = GetStr(sys, "name") ?? "";
            if (!string.Equals(matchedName.Trim(), key, StringComparison.OrdinalIgnoreCase))
                return null;

            int bodyCount = Math.Max(0, GetInt(sys, "body_count") ?? 0);
            string allegiance = GetStr(sys, "allegiance") ?? "";
            string government = GetStr(sys, "government") ?? "";
            string economy = GetStr(sys, "primary_economy") ?? "";
            string security = GetStr(sys, "security") ?? "";
            long population = Math.Max(0L, GetLong(sys, "population") ?? 0L);

            string power = GetStr(sys, "controlling_power") ?? "";
            string powerState = GetStr(sys, "power_state") ?? "";
            string powerInfo = !string.IsNullOrWhiteSpace(power)
                ? (!string.IsNullOrWhiteSpace(powerState) ? $"{power} ({powerState})" : power)
                : "";

            int stationCount = 0;
            var topStations = new List<string>();
            if (sys.TryGetProperty("stations", out var stArr) && stArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var st in stArr.EnumerateArray())
                {
                    if (st.ValueKind != JsonValueKind.Object)
                        continue;
                    string stType = GetStr(st, "type") ?? "";
                    if (IsFleetCarrierStationType(stType))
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

            var summary = new RouteSystemSpanshSummary(
                key,
                bodyCount,
                stationCount,
                string.Join(", ", topStations),
                allegiance,
                government,
                economy,
                security,
                population,
                powerInfo);
            if (IsEnabled && Volatile.Read(ref _cacheGeneration) == startGen)
                _routeSpanshCache[key] = new CachedRouteSpansh(summary, now);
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
}
