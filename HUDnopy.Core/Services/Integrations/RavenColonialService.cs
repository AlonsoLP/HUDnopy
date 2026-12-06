// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/Integrations/RavenColonialService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Opt-in Raven Colonial (ravencolonial.com OpenAPI v1) client for
//              multi-commander colonisation tracking, carrier sync, and contributions.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;

namespace HUDnopy.Services.Integrations;

/// <summary>
/// Strictly opt-in REST client for Raven Colonial (<c>https://ravencolonial.com</c> OpenAPI v1),
/// supporting lightweight <c>/last</c> change polling, project sync, and live
/// <c>ColonisationContribution</c> uploads.
/// </summary>
public sealed partial class RavenColonialService : IDisposable
{
    private const string BaseUrl = "https://ravencolonial.com";

    [GeneratedRegex(@"^[A-Za-z0-9_-]{4,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex BuildIdRegex();

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly HttpClient _httpClient;
    private readonly CancellationTokenSource _disposeCts = new();
    private string _lastRemoteStamp = "";
    private string _lastStatus = "Raven Colonial idle (opt-in)";
    private int _disposed;

    public string LastStatus => Volatile.Read(ref _lastStatus);
    public event Action? StatusChanged;

    public RavenColonialService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _httpClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(15), allowAutoRedirect: false);
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
    }

    public static bool IsValidBuildId(string? buildId) =>
        !string.IsNullOrWhiteSpace(buildId) && BuildIdRegex().IsMatch(buildId.Trim());

    public async Task<(bool Success, string Message)> SyncProjectAsync(bool force = false, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Raven Colonial service disposed.");

        var cfg = _configService.Current;
        if (!cfg.EnableRavenColonial)
            return SetStatus(false, "Raven Colonial is disabled.");

        string buildId = (cfg.RavenColonialBuildId ?? "").Trim();
        if (!IsValidBuildId(buildId))
            return SetStatus(false, "Invalid Raven Colonial Build ID.");

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
            if (!force)
            {
                using var lastReq = CreateRequest(HttpMethod.Get, $"/api/project/{Uri.EscapeDataString(buildId)}/last", cfg.RavenColonialApiKey);
                using var lastResp = await _httpClient.SendAsync(lastReq, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
                if (lastResp.IsSuccessStatusCode)
                {
                    string stamp = (await HttpClientHeaderDefaults.ReadBoundedStringAsync(lastResp.Content, 4096, linked.Token).ConfigureAwait(false)).Trim();
                    if (!string.IsNullOrEmpty(stamp) && string.Equals(stamp, _lastRemoteStamp, StringComparison.Ordinal))
                        return SetStatus(true, "Raven Colonial up to date.");
                    _lastRemoteStamp = stamp;
                }
            }

            using var req = CreateRequest(HttpMethod.Get, $"/api/project/{Uri.EscapeDataString(buildId)}", cfg.RavenColonialApiKey);
            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return SetStatus(false, $"Raven Colonial HTTP {(int)resp.StatusCode}");

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 2 * 1024 * 1024, linked.Token).ConfigureAwait(false);
            var snapshot = ParseProjectSnapshot(doc.RootElement, buildId);
            if (snapshot is null)
                return SetStatus(false, "Could not parse Raven Colonial project response.");

            _fileWatcher.ApplyExternalColonisationSnapshot(snapshot);
            string label = string.IsNullOrWhiteSpace(snapshot.ProjectName) ? buildId : snapshot.ProjectName;
            return SetStatus(true, $"Raven synced: {label} ({snapshot.Resources.Count} items)");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or TaskCanceledException or JsonException)
        {
            return SetStatus(false, $"Raven Colonial error: {ex.Message}");
        }
    }

    public async Task<(bool Success, string Message)> LinkFleetCarrierAsync(long carrierMarketId, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Raven Colonial service disposed.");
        var cfg = _configService.Current;
        if (!cfg.EnableRavenColonial)
            return (false, "Raven Colonial is disabled.");
        string buildId = (cfg.RavenColonialBuildId ?? "").Trim();
        if (!IsValidBuildId(buildId) || carrierMarketId <= 0)
            return (false, "Build ID and Carrier MarketID are required.");

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
            using var req = CreateRequest(
                HttpMethod.Put,
                $"/api/project/{Uri.EscapeDataString(buildId)}/fc/{carrierMarketId.ToString(CultureInfo.InvariantCulture)}",
                cfg.RavenColonialApiKey);
            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            return resp.IsSuccessStatusCode
                ? SetStatus(true, $"Fleet Carrier #{carrierMarketId} linked to Raven project.")
                : SetStatus(false, $"Raven FC link HTTP {(int)resp.StatusCode}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or TaskCanceledException)
        {
            return SetStatus(false, $"Raven FC link error: {ex.Message}");
        }
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 || gameEvent.IsHistorical ||
            gameEvent.EventType != "ColonisationContribution")
            return;

        var cfg = _configService.Current;
        if (!cfg.EnableRavenColonial || !cfg.RavenColonialAutoContribute)
            return;

        string buildId = (cfg.RavenColonialBuildId ?? "").Trim();
        if (!IsValidBuildId(buildId))
            return;

        if (!gameEvent.Data.TryGetProperty("Contributions", out var contribs) ||
            contribs.ValueKind != JsonValueKind.Array)
            return;

        var dict = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in contribs.EnumerateArray())
        {
            string? name = JsonElementExtensions.GetStr(item, "Name");
            long amount = JsonElementExtensions.GetInt(item, "Amount") ?? 0;
            if (!string.IsNullOrWhiteSpace(name) && amount > 0)
            {
                string normKey = EliteFileWatcherService.NormalizeCommodityKey(name);
                if (!string.IsNullOrEmpty(normKey))
                    dict[normKey] = dict.GetValueOrDefault(normKey) + amount;
            }
        }
        if (dict.Count == 0)
            return;

        string cmdr = string.IsNullOrWhiteSpace(_fileWatcher.State.CommanderName) || _fileWatcher.State.CommanderName == "---"
            ? "Unknown"
            : _fileWatcher.State.CommanderName.Trim();
        _ = SendContributionAsync(buildId, cmdr, dict, cfg.RavenColonialApiKey);
    }

    private async Task SendContributionAsync(
        string buildId,
        string cmdr,
        Dictionary<string, long> cargo,
        string? apiKey)
    {
        try
        {
            using var req = CreateRequest(
                HttpMethod.Post,
                $"/api/project/{Uri.EscapeDataString(buildId)}/contribute/{Uri.EscapeDataString(cmdr.ToLowerInvariant())}",
                apiKey);
            req.Content = new StringContent(JsonSerializer.Serialize(cargo), Encoding.UTF8, "application/json");
            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, _disposeCts.Token).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                _lastRemoteStamp = "";
                SetStatus(true, $"Raven contribution sent ({cargo.Values.Sum():N0} t).");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException)
        {
            AppDiagnosticsLogger.Warn("RavenColonial", $"Failed sending contribution: {ex.Message}");
        }
    }

    internal static ColonisationSnapshot? ParseProjectSnapshot(JsonElement root, string buildId)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        string name = JsonElementExtensions.GetStr(root, "buildName")
            ?? JsonElementExtensions.GetStr(root, "name")
            ?? buildId;
        long? marketId = root.TryGetProperty("marketId", out var mProp) && mProp.ValueKind == JsonValueKind.Number && mProp.TryGetInt64(out long mid)
            ? mid
            : null;
        double? progress = JsonElementExtensions.GetDouble(root, "progress");
        bool? complete = root.TryGetProperty("complete", out var cp) && cp.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? cp.GetBoolean()
            : null;

        var resources = new List<ColonisationResourceItem>();
        if (root.TryGetProperty("commodities", out var comms) && comms.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in comms.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt64(out long rem) && rem > 0)
                {
                    resources.Add(new ColonisationResourceItem
                    {
                        Name = prop.Name,
                        DisplayName = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(prop.Name.Replace('_', ' ')),
                        RequiredAmount = rem,
                        ProvidedAmount = 0
                    });
                }
                else if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    long reqAmt = JsonElementExtensions.GetInt(prop.Value, "required") ?? JsonElementExtensions.GetInt(prop.Value, "need") ?? 0;
                    long provAmt = JsonElementExtensions.GetInt(prop.Value, "provided") ?? JsonElementExtensions.GetInt(prop.Value, "delivered") ?? 0;
                    if (reqAmt > 0 || provAmt > 0)
                    {
                        resources.Add(new ColonisationResourceItem
                        {
                            Name = prop.Name,
                            DisplayName = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(prop.Name.Replace('_', ' ')),
                            RequiredAmount = reqAmt,
                            ProvidedAmount = provAmt
                        });
                    }
                }
            }
        }
        else if (root.TryGetProperty("resources", out var resArr) && resArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in resArr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                string rName = JsonElementExtensions.GetStr(item, "name") ?? JsonElementExtensions.GetStr(item, "commodity") ?? "";
                if (string.IsNullOrWhiteSpace(rName))
                    continue;
                long reqAmt = JsonElementExtensions.GetInt(item, "requiredAmount") ?? JsonElementExtensions.GetInt(item, "required") ?? 0;
                long provAmt = JsonElementExtensions.GetInt(item, "providedAmount") ?? JsonElementExtensions.GetInt(item, "provided") ?? 0;
                resources.Add(new ColonisationResourceItem
                {
                    Name = rName,
                    DisplayName = JsonElementExtensions.GetStr(item, "displayName") ?? rName,
                    RequiredAmount = reqAmt,
                    ProvidedAmount = provAmt
                });
            }
        }

        if (resources.Count == 0 && !complete.HasValue && !progress.HasValue)
            return null;

        return new ColonisationSnapshot
        {
            MarketId = marketId,
            RavenBuildId = buildId,
            ProjectName = name,
            DataSource = "RavenColonial",
            ConstructionProgress = progress,
            ConstructionComplete = complete,
            Timestamp = DateTimeOffset.UtcNow,
            Resources = resources
        };
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string relativePath, string? apiKey)
    {
        var req = new HttpRequestMessage(method, BaseUrl + relativePath);
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.TryAddWithoutValidation("rcc-key", apiKey.Trim().Replace("\r", "").Replace("\n", ""));
        return req;
    }

    private (bool Success, string Message) SetStatus(bool ok, string message)
    {
        Volatile.Write(ref _lastStatus, message);
        try { StatusChanged?.Invoke(); } catch { }
        return (ok, message);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        try { _disposeCts.Cancel(); } catch { }
        try { _disposeCts.Dispose(); } catch { }
        try { _httpClient.Dispose(); } catch { }
    }
}
