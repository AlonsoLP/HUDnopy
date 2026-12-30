// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Integrations/RavenColonialService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Opt-in Raven Colonial (ravencolonial.com OpenAPI v1) client for
//              multi-commander colonisation tracking, carrier sync, and contributions.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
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
    private static readonly TimeSpan ForcedSyncCooldown = TimeSpan.FromSeconds(15);

    [GeneratedRegex(@"^[A-Za-z0-9_-]{4,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex BuildIdRegex();

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _syncGate = new(1, 1);

    private string Loc(string key) =>
        SettingsTranslations.ForLanguage(_configService.Current.InterfaceLanguage)[key];

    private string LocFmt(string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, Loc(key), args);
    private readonly SemaphoreSlim _contribGate = new(2, 2);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _lifetimeToken;
    private string _lastRemoteStamp = "";
    private string _lastStatus = "Raven Colonial idle (opt-in)";
    private long _lastForcedSyncTicks;
    private long _cooldownUntilTicks;
    private long _contribEpoch;
    private int _contribPendingCount;
    private int _disposed;

    public string LastStatus => Volatile.Read(ref _lastStatus);
    public event Action? StatusChanged;

    public int GetSyncCooldownSeconds() =>
        HttpClientHeaderDefaults.GetCooldownRemainingSeconds(
            Interlocked.Read(ref _lastForcedSyncTicks),
            ForcedSyncCooldown,
            Interlocked.Read(ref _cooldownUntilTicks));

    public RavenColonialService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _httpClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(15), allowAutoRedirect: false);
        _lifetimeToken = _disposeCts.Token;
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
        _configService.ConfigChanged += OnConfigChanged;
    }

    private void OnConfigChanged(AppConfig cfg)
    {
        if (Volatile.Read(ref _disposed) != 0 || cfg.EnableRavenColonial)
            return;

        Volatile.Write(ref _lastRemoteStamp, "");
        if (!_fileWatcher.IsReplayMode &&
            string.Equals(_fileWatcher.State.Colonisation?.DataSource, "RavenColonial", StringComparison.OrdinalIgnoreCase))
        {
            _fileWatcher.ApplyCapiEnrichment(s =>
            {
                if (!_fileWatcher.IsReplayMode &&
                    !_configService.Current.EnableRavenColonial &&
                    string.Equals(s.Colonisation?.DataSource, "RavenColonial", StringComparison.OrdinalIgnoreCase))
                {
                    s.Colonisation = new ColonisationSnapshot();
                }
            });
        }
    }

    public static bool IsValidBuildId(string? buildId) =>
        !string.IsNullOrWhiteSpace(buildId) && BuildIdRegex().IsMatch(buildId.Trim());

    public async Task<(bool Success, string Message)> SyncProjectAsync(bool force = false, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Raven Colonial service disposed.");

        if (_fileWatcher.IsReplayMode)
            return SetStatus(false, Loc("ravenReplayPausedMsg"));

        bool enabled;
        string buildId;
        string apiKey;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            enabled = cfg.EnableRavenColonial;
            buildId = (cfg.RavenColonialBuildId ?? "").Trim();
            apiKey = cfg.RavenColonialApiKey ?? "";
        }
        if (!enabled)
            return SetStatus(false, Loc("ravenDisabledMsg"));

        if (!IsValidBuildId(buildId))
            return SetStatus(false, Loc("ravenInvalidBuildIdMsg"));

        CancellationTokenSource? linked = null;
        bool gateAcquired = false;
        (bool Success, string Message) outcome;
        try
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            await _syncGate.WaitAsync(linked.Token).ConfigureAwait(false);
            gateAcquired = true;

            if (Volatile.Read(ref _disposed) != 0)
                return (false, "Raven Colonial service disposed.");

            if (_fileWatcher.IsReplayMode)
            {
                outcome = StoreStatus(false, Loc("ravenReplayPausedMsg"));
            }
            else
            {
                lock (ConfigService.StateSyncRoot)
                {
                    var cfg = _configService.Current;
                    enabled = cfg.EnableRavenColonial;
                    buildId = (cfg.RavenColonialBuildId ?? "").Trim();
                    apiKey = cfg.RavenColonialApiKey ?? "";
                }
                if (!enabled)
                {
                    outcome = StoreStatus(false, Loc("ravenDisabledMsg"));
                }
                else if (!IsValidBuildId(buildId))
                {
                    outcome = StoreStatus(false, Loc("ravenInvalidBuildIdMsg"));
                }
                else if (force && GetSyncCooldownSeconds() is int waitSeconds && waitSeconds > 0)
                {
                    outcome = StoreStatus(false, LocFmt("ravenWaitCooldownFmt", waitSeconds));
                }
                else if (!force && Interlocked.Read(ref _cooldownUntilTicks) > DateTimeOffset.UtcNow.UtcTicks)
                {
                    outcome = StoreStatus(false, Loc("ravenRateLimitedMsg"));
                }
                else
                {
                    if (force)
                        Interlocked.Exchange(ref _lastForcedSyncTicks, DateTimeOffset.UtcNow.UtcTicks);

                    string? pendingStamp = null;
                    long startContribEpoch = Interlocked.Read(ref _contribEpoch);
                    bool alreadyUpToDate = false;
                    if (!force)
                    {
                        using var lastReq = CreateRequest(HttpMethod.Get, $"/api/project/{Uri.EscapeDataString(buildId)}/last", apiKey);
                        using var lastResp = await _httpClient.SendAsync(lastReq, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
                        if (CommunitySyncHelpers.IsRetryableHttpStatus(lastResp.StatusCode))
                        {
                            CommunitySyncHelpers.ApplyRetryAfterCooldown(lastResp, ref _cooldownUntilTicks, TimeSpan.FromSeconds(20));
                            outcome = StoreStatus(false, $"Raven Colonial HTTP {(int)lastResp.StatusCode}");
                            goto NotifyAndReturn;
                        }
                        if (lastResp.IsSuccessStatusCode)
                        {
                            string stamp = (await HttpClientHeaderDefaults.ReadBoundedStringAsync(lastResp.Content, 4096, linked.Token).ConfigureAwait(false)).Trim();
                            string compositeStamp = $"{buildId}|{stamp}";
                            if (!string.IsNullOrEmpty(stamp) && string.Equals(compositeStamp, Volatile.Read(ref _lastRemoteStamp), StringComparison.Ordinal))
                            {
                                alreadyUpToDate = true;
                            }
                            else if (!string.IsNullOrEmpty(stamp))
                            {
                                pendingStamp = compositeStamp;
                            }
                        }
                    }

                    if (alreadyUpToDate)
                    {
                        outcome = StoreStatus(true, Loc("ravenUpToDateMsg"));
                    }
                    else
                    {
                        using var req = CreateRequest(HttpMethod.Get, $"/api/project/{Uri.EscapeDataString(buildId)}", apiKey);
                        using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
                        if (CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
                            CommunitySyncHelpers.ApplyRetryAfterCooldown(resp, ref _cooldownUntilTicks, TimeSpan.FromSeconds(20));
                        if (!resp.IsSuccessStatusCode)
                        {
                            outcome = StoreStatus(false, $"Raven Colonial HTTP {(int)resp.StatusCode}");
                        }
                        else
                        {
                            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 2 * 1024 * 1024, linked.Token).ConfigureAwait(false);
                            var snapshot = ParseProjectSnapshot(doc.RootElement, buildId);
                            if (snapshot is null)
                            {
                                outcome = StoreStatus(false, Loc("ravenParseErrorMsg"));
                            }
                            else if (Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableRavenColonial)
                            {
                                outcome = StoreStatus(false, Loc("ravenDisabledMsg"));
                            }
                            else if (_fileWatcher.IsReplayMode)
                            {
                                outcome = StoreStatus(false, Loc("ravenReplayPausedMsg"));
                            }
                            else if (!string.Equals((_configService.Current.RavenColonialBuildId ?? "").Trim(), buildId, StringComparison.Ordinal))
                            {
                                outcome = StoreStatus(false, Loc("ravenBuildChangedMsg"));
                            }
                            else
                            {
                                _fileWatcher.ApplyExternalColonisationSnapshot(snapshot);
                                if (Interlocked.Read(ref _contribEpoch) == startContribEpoch)
                                {
                                    if (pendingStamp is not null)
                                        Volatile.Write(ref _lastRemoteStamp, pendingStamp);
                                    else if (force)
                                        Volatile.Write(ref _lastRemoteStamp, "");
                                }
                                string label = string.IsNullOrWhiteSpace(snapshot.ProjectName) ? buildId : snapshot.ProjectName;
                                outcome = StoreStatus(true, LocFmt("ravenSyncedFmt", label, snapshot.Resources.Count));
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (!_lifetimeToken.IsCancellationRequested)
        {
            outcome = StoreStatus(false, Loc("ravenTimedOutMsg"));
        }
        catch (OperationCanceledException)
        {
            return (false, "Raven Colonial service disposed.");
        }
        catch (ObjectDisposedException)
        {
            return (false, "Raven Colonial service disposed.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or JsonException or InvalidDataException)
        {
            outcome = StoreStatus(false, $"Raven Colonial error: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
        finally
        {
            if (gateAcquired)
            {
                try { _syncGate.Release(); } catch (ObjectDisposedException) { }
            }
            linked?.Dispose();
        }

        NotifyAndReturn:
        RaiseStatusChanged();
        return outcome;
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            gameEvent.IsHistorical ||
            gameEvent.IsReplay ||
            _fileWatcher.IsReplayMode ||
            gameEvent.EventType != "ColonisationContribution")
            return;

        var state = _fileWatcher.State;
        if (state.IsLegacyGalaxy || CommunitySyncHelpers.IsBetaVersion(state))
            return;

        bool enabled;
        bool autoContribute;
        bool privacyBlocked;
        string buildId;
        string? apiKey;
        lock (ConfigService.StateSyncRoot)
        {
            var cur = _configService.Current;
            enabled = cur.EnableRavenColonial;
            autoContribute = cur.RavenColonialAutoContribute;
            buildId = (cur.RavenColonialBuildId ?? "").Trim();
            apiKey = cur.RavenColonialApiKey;
        }
        var (hideLoc, _, hideCmdr, _) = CommunitySyncHelpers.CaptureGlobalPrivacyFlags(_configService);
        privacyBlocked = hideLoc || hideCmdr;
        if (!enabled || !autoContribute || privacyBlocked || !IsValidBuildId(buildId))
            return;

        if (!gameEvent.Data.TryGetProperty("Contributions", out var contribs) ||
            contribs.ValueKind != JsonValueKind.Array)
            return;

        var dict = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in contribs.EnumerateArray())
        {
            string? name = JsonElementExtensions.GetStr(item, "Name");
            long amount = JsonElementExtensions.GetLong(item, "Amount") ?? 0;
            if (!string.IsNullOrWhiteSpace(name) && amount > 0)
            {
                string normKey = EliteFileWatcherService.NormalizeCommodityKey(name);
                if (!string.IsNullOrEmpty(normKey))
                {
                    ref long currentAmt = ref CollectionsMarshal.GetValueRefOrAddDefault(dict, normKey, out _);
                    currentAmt = JournalEventHelpers.SaturatingAdd(currentAmt, amount, 0, 0);
                }
            }
        }
        if (dict.Count == 0)
            return;

        string cleanCmdr = HttpClientHeaderDefaults.CleanCommanderName(state.CommanderName);
        if (!HttpClientHeaderDefaults.IsValidCommanderName(cleanCmdr))
            return;

        if (Interlocked.Increment(ref _contribPendingCount) > 20)
        {
            Interlocked.Decrement(ref _contribPendingCount);
            return;
        }

        _ = Task.Run(() => SendContributionAsync(buildId, cleanCmdr, dict, apiKey));
    }

    private async Task SendContributionAsync(
        string buildId,
        string cmdr,
        Dictionary<string, long> cargo,
        string? apiKey)
    {
        bool gateAcquired = false;
        try
        {
            await _contribGate.WaitAsync(_lifetimeToken).ConfigureAwait(false);
            gateAcquired = true;

            bool enabled;
            lock (ConfigService.StateSyncRoot)
            {
                var cur = _configService.Current;
                enabled = cur.EnableRavenColonial && cur.RavenColonialAutoContribute;
            }
            var (hideLoc, _, hideCmdr, _) = CommunitySyncHelpers.CaptureGlobalPrivacyFlags(_configService);
            bool privacyBlocked = hideLoc || hideCmdr;
            if (Volatile.Read(ref _disposed) != 0 ||
                !enabled ||
                privacyBlocked ||
                _fileWatcher.IsReplayMode ||
                Interlocked.Read(ref _cooldownUntilTicks) > DateTimeOffset.UtcNow.UtcTicks)
                return;

            using var req = CreateRequest(
                HttpMethod.Post,
                $"/api/project/{Uri.EscapeDataString(buildId)}/contribute/{Uri.EscapeDataString(cmdr.ToLowerInvariant())}",
                apiKey);
            req.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(cargo));
            req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, _lifetimeToken).ConfigureAwait(false);
            if (CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
                CommunitySyncHelpers.ApplyRetryAfterCooldown(resp, ref _cooldownUntilTicks, TimeSpan.FromSeconds(20));
            if (resp.IsSuccessStatusCode)
            {
                Interlocked.Increment(ref _contribEpoch);
                Volatile.Write(ref _lastRemoteStamp, "");
                long totalTons = 0;
                foreach (long v in cargo.Values)
                    totalTons = JournalEventHelpers.SaturatingAdd(totalTons, Math.Max(0L, v), 0, 0);
                SetStatus(true, LocFmt("ravenContributionSentFmt", totalTons.ToString("N0", CultureInfo.InvariantCulture)));
            }
            else
            {
                AppDiagnosticsLogger.Warn("RavenColonial", $"Contribution upload returned HTTP {(int)resp.StatusCode}");
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("RavenColonial", $"Failed sending contribution: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
        finally
        {
            if (gateAcquired)
            {
                try { _contribGate.Release(); } catch (ObjectDisposedException) { }
            }
            Interlocked.Decrement(ref _contribPendingCount);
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
                    long reqAmt = Math.Max(0, JsonElementExtensions.GetLong(prop.Value, "required") ?? JsonElementExtensions.GetLong(prop.Value, "need") ?? 0);
                    long provAmt = Math.Max(0, JsonElementExtensions.GetLong(prop.Value, "provided") ?? JsonElementExtensions.GetLong(prop.Value, "delivered") ?? 0);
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
                long reqAmt = Math.Max(0, JsonElementExtensions.GetLong(item, "requiredAmount") ?? JsonElementExtensions.GetLong(item, "required") ?? 0);
                long provAmt = Math.Max(0, JsonElementExtensions.GetLong(item, "providedAmount") ?? JsonElementExtensions.GetLong(item, "provided") ?? 0);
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
        {
            string trimmed = apiKey.Trim();
            bool validAscii = true;
            for (int i = 0; i < trimmed.Length; i++)
            {
                if (trimmed[i] < 0x21 || trimmed[i] > 0x7E)
                {
                    validAscii = false;
                    break;
                }
            }
            if (validAscii)
                req.Headers.TryAddWithoutValidation("rcc-key", trimmed);
        }
        return req;
    }

    private (bool Success, string Message) StoreStatus(bool ok, string message)
    {
        Volatile.Write(ref _lastStatus, message);
        return (ok, message);
    }

    private (bool Success, string Message) SetStatus(bool ok, string message)
    {
        StoreStatus(ok, message);
        RaiseStatusChanged();
        return (ok, message);
    }

    private void RaiseStatusChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        foreach (var handler in Delegate.EnumerateInvocationList(StatusChanged))
        {
            try { handler.Invoke(); }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("RavenColonial", $"StatusChanged handler failed: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        _configService.ConfigChanged -= OnConfigChanged;
        try { _disposeCts.Cancel(); } catch { }
        try { _disposeCts.Dispose(); } catch { }
        try { _httpClient.Dispose(); } catch { }
    }
}
