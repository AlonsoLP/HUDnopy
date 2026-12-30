// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/CommunitySync/InaraSyncClient.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Dedicated Inara API v1 client handling commander profile, community goals, and batched telemetry uploads.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;
using static HUDnopy.Services.JsonElementExtensions;

namespace HUDnopy.Services;

/// <summary>
/// Dedicated Inara API v1 client handling commander profile, community goals, and batched telemetry uploads.
/// </summary>
internal sealed class InaraSyncClient
{
    private const string InaraEndpoint = "https://inara.cz/inapi/v1/";
    private const int MaxQueueSize = 250;
    private static readonly TimeSpan ManualUploadCooldown = TimeSpan.FromSeconds(35);
    private static readonly TimeSpan ProfileFetchCooldown = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CgFetchCooldown = TimeSpan.FromSeconds(60);

    private static readonly (string Prop, string InaraName)[] InaraRankMappings =
    [
        ("Combat", "combat"), ("Trade", "trade"), ("Explore", "explore"),
        ("Soldier", "soldier"), ("Exobiologist", "exobiologist"),
        ("Empire", "empire"), ("Federation", "federation"), ("CQC", "cqc")
    ];

    private static readonly (string Prop, string MajorName)[] InaraReputationMappings =
    [
        ("Empire", "empire"), ("Federation", "federation"), ("Alliance", "alliance"), ("Independent", "independent")
    ];

    private static readonly string[] MaterialCategories = ["Raw", "Manufactured", "Encoded"];

    private sealed record QueuedInaraEntry(
        Dictionary<string, object> Event,
        string? MaterialsFingerprint = null,
        string? LoadoutFingerprint = null);

    private readonly HttpClient _httpClient;
    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly Func<bool> _isDisposed;
    private readonly Func<CancellationToken> _getLifetimeToken;
    private readonly Lock _stateLock = new();
    private readonly List<QueuedInaraEntry> _queue = new();

    private long _lastFlushTicks;
    private long _lastProfileFetchTicks;
    private long _lastCgFetchTicks;
    private long _cooldownUntilTicks;
    private long _commanderEpoch;
    private string _lastMaterialsFingerprint = "";
    private string _lastLoadoutFingerprint = "";
    private string _stagedMaterialsFingerprint = "";
    private string _stagedLoadoutFingerprint = "";
    private int _consecutiveFailures;
    private int _startupLoaded;
    private int _uploadedCount;

    public InaraSyncClient(
        HttpClient httpClient,
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        Func<bool> isDisposed,
        Func<CancellationToken> getLifetimeToken)
    {
        _httpClient = httpClient;
        _configService = configService;
        _fileWatcher = fileWatcher;
        _isDisposed = isDisposed;
        _getLifetimeToken = getLifetimeToken;
    }

    private string InaraLocFmt(string key, params object[] args)
    {
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;
        return string.Format(LanguageCatalog.GetCulture(lang), SettingsTranslations.ForLanguage(lang)[key], args);
    }

    public int UploadedCount => Volatile.Read(ref _uploadedCount);

    public int GetUploadCooldownRemainingSeconds() =>
        HttpClientHeaderDefaults.GetCooldownRemainingSeconds(
            Interlocked.Read(ref _lastFlushTicks),
            ManualUploadCooldown,
            Interlocked.Read(ref _cooldownUntilTicks));

    public int GetProfileCooldownRemainingSeconds() =>
        HttpClientHeaderDefaults.GetCooldownRemainingSeconds(
            Interlocked.Read(ref _lastProfileFetchTicks),
            ProfileFetchCooldown,
            Interlocked.Read(ref _cooldownUntilTicks));

    public int GetCgCooldownRemainingSeconds() =>
        HttpClientHeaderDefaults.GetCooldownRemainingSeconds(
            Interlocked.Read(ref _lastCgFetchTicks),
            CgFetchCooldown,
            Interlocked.Read(ref _cooldownUntilTicks));

    public bool TryClaimStartupLoad() =>
        Interlocked.CompareExchange(ref _startupLoaded, 1, 0) == 0;

    public void ResetStartupLoad() =>
        Interlocked.Exchange(ref _startupLoaded, 0);

    public void ResetForCommanderSwitch()
    {
        lock (_stateLock)
        {
            _commanderEpoch++;
            _queue.Clear();
            _lastMaterialsFingerprint = "";
            _lastLoadoutFingerprint = "";
            _stagedMaterialsFingerprint = "";
            _stagedLoadoutFingerprint = "";
        }
        Interlocked.Exchange(ref _startupLoaded, 0);
        Interlocked.Exchange(ref _consecutiveFailures, 0);
        Interlocked.Exchange(ref _lastFlushTicks, 0);
        Interlocked.Exchange(ref _lastProfileFetchTicks, 0);
        Interlocked.Exchange(ref _lastCgFetchTicks, 0);
    }

    private bool TryClaimInterval(
        ref long lastTicksField,
        TimeSpan minInterval,
        out int waitSeconds,
        out long previousTicks,
        out long claimedTicks)
    {
        while (true)
        {
            long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
            long cooldownTicks = Interlocked.Read(ref _cooldownUntilTicks);
            long lastTicks = Interlocked.Read(ref lastTicksField);
            long remaining = Math.Max(cooldownTicks - nowTicks, (lastTicks + minInterval.Ticks) - nowTicks);
            if (remaining > 0)
            {
                waitSeconds = (int)Math.Ceiling(TimeSpan.FromTicks(remaining).TotalSeconds);
                previousTicks = lastTicks;
                claimedTicks = 0;
                return false;
            }
            if (Interlocked.CompareExchange(ref lastTicksField, nowTicks, lastTicks) == lastTicks)
            {
                waitSeconds = 0;
                previousTicks = lastTicks;
                claimedTicks = nowTicks;
                return true;
            }
        }
    }

    private static void RestoreIntervalIfUnchanged(ref long lastTicksField, long claimedTicks, long previousTicks)
    {
        if (claimedTicks > 0)
            Interlocked.CompareExchange(ref lastTicksField, previousTicks, claimedTicks);
    }

    public static string BuildDeepLink(string? kind, string? target)
    {
        string clean = Uri.EscapeDataString((target ?? "").Trim());
        return (kind ?? "").ToLowerInvariant() switch
        {
            "system" => $"https://inara.cz/elite/starsystem/?search={clean}",
            "station" => $"https://inara.cz/elite/station/?search={clean}",
            "commodity" => $"https://inara.cz/elite/commodity/?search={clean}",
            "commander" => $"https://inara.cz/elite/cmdr/?search={clean}",
            _ => $"https://inara.cz/elite/search/?search={clean}"
        };
    }

    public static string SanitizeProfileUrl(string? rawUrl, string targetCmdr)
    {
        string clean = (rawUrl ?? "").Trim();
        if (Uri.TryCreate(clean, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps &&
            uri.IsDefaultPort &&
            string.IsNullOrEmpty(uri.UserInfo) &&
            (uri.Host.Equals("inara.cz", StringComparison.OrdinalIgnoreCase) ||
             uri.Host.Equals("www.inara.cz", StringComparison.OrdinalIgnoreCase)))
        {
            return uri.AbsoluteUri;
        }
        return BuildDeepLink("commander", targetCmdr);
    }

    public async Task<(bool Success, InaraCommanderProfile? Profile, string Message)> FetchCommanderProfileAsync(
        string? commanderName = null,
        CancellationToken ct = default,
        bool redactCmdr = false)
    {
        if (_isDisposed())
            return (false, null, "CommunitySync disposed.");

        bool enableInara;
        string configuredCmdr;
        string rawApiKey;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            enableInara = cfg.EnableInaraSync;
            configuredCmdr = cfg.InaraCommanderName;
            rawApiKey = cfg.InaraApiKey;
        }
        if (!enableInara)
            return (false, null, "Inara integration is disabled.");

        string activeCmdr = CommunitySyncHelpers.CleanCommanderName(configuredCmdr, _fileWatcher.State.CommanderName);
        string targetCmdr = !string.IsNullOrWhiteSpace(commanderName)
            ? HttpClientHeaderDefaults.CleanCommanderName(commanderName)
            : activeCmdr;
        if (!HttpClientHeaderDefaults.IsValidCommanderName(targetCmdr))
            return (false, null, "Commander name is required.");

        if (!TryClaimInterval(ref _lastProfileFetchTicks, ProfileFetchCooldown, out int waitSeconds, out long prevTicks, out long claimedTicks))
            return (false, null, InaraLocFmt("inaraWaitProfileCooldownFmt", waitSeconds));

        string authCmdr = string.IsNullOrWhiteSpace(activeCmdr) ? targetCmdr : activeCmdr;
        string apiKey = string.IsNullOrWhiteSpace(rawApiKey) ? "anonymous" : rawApiKey.Trim();
        var payload = new
        {
            header = new
            {
                appName = CommunitySyncHelpers.SoftwareName,
                appVersion = CommunitySyncHelpers.SoftwareVersion,
                isBeingDeveloped = false,
                APIkey = apiKey,
                commanderName = authCmdr
            },
            events = new[]
            {
                new
                {
                    eventName = "getCommanderProfile",
                    eventTimestamp = DateTimeOffset.UtcNow.ToString("O"),
                    eventData = new { searchName = targetCmdr }
                }
            }
        };

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _getLifetimeToken());
            CancellationToken effectiveCt = linkedCts.Token;

            using var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var resp = await _httpClient.PostHeadersReadAsync(InaraEndpoint, content, effectiveCt).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if (CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
                    CommunitySyncHelpers.ApplyRetryAfterCooldown(resp, ref _cooldownUntilTicks, TimeSpan.FromSeconds(45));
                return (false, null, $"Inara HTTP {(int)resp.StatusCode}");
            }

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 1024 * 1024, effectiveCt).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (false, null, "Inara returned invalid response.");

            if (TryReadInaraStatusFailure(doc.RootElement, out int headerStatus, out string statusErr))
            {
                if (headerStatus == 429)
                    CommunitySyncHelpers.ExtendCooldownUntil(ref _cooldownUntilTicks, DateTimeOffset.UtcNow.AddSeconds(45).UtcTicks);
                return (false, null, statusErr);
            }

            if (!doc.RootElement.TryGetProperty("events", out var evArr) ||
                evArr.ValueKind != JsonValueKind.Array ||
                evArr.GetArrayLength() == 0)
                return (false, null, "Inara returned no profile data.");

            var ev0 = evArr[0];
            if (ev0.ValueKind != JsonValueKind.Object)
                return (false, null, "Commander not found on Inara.");

            int ev0Status = GetInt(ev0, "eventStatus") ?? 200;
            if (ev0Status is not (200 or 202 or 204))
            {
                if (ev0Status == 429)
                    CommunitySyncHelpers.ExtendCooldownUntil(ref _cooldownUntilTicks, DateTimeOffset.UtcNow.AddSeconds(45).UtcTicks);
                return (false, null, GetStr(ev0, "eventStatusText") ?? $"Inara eventStatus {ev0Status}");
            }

            if (!ev0.TryGetProperty("eventData", out var ed) || ed.ValueKind != JsonValueKind.Object)
                return (false, null, "Commander not found on Inara.");

            string sqName = "";
            string sqRank = "";
            if (ed.TryGetProperty("commanderSquadron", out var sq) && sq.ValueKind == JsonValueKind.Object)
            {
                sqName = GetStr(sq, "squadronName") ?? "";
                sqRank = GetStr(sq, "squadronMemberRank") ?? "";
            }

            var profile = new InaraCommanderProfile
            {
                CommanderName = GetStr(ed, "commanderName") ?? targetCmdr,
                SquadronName = sqName,
                SquadronRank = sqRank,
                PreferredAllegiance = GetStr(ed, "preferredAllegianceName") ?? "",
                InaraUrl = SanitizeProfileUrl(GetStr(ed, "inaraURL"), targetCmdr),
                FetchedAtUtc = DateTimeOffset.UtcNow
            };

            string currentActiveCmdr = CommunitySyncHelpers.CleanCommanderName(_configService.Current.InaraCommanderName, _fileWatcher.State.CommanderName);
            if (!_isDisposed() &&
                !_fileWatcher.IsReplayMode &&
                _configService.Current.EnableInaraSync &&
                string.Equals(targetCmdr, currentActiveCmdr, StringComparison.OrdinalIgnoreCase))
            {
                _fileWatcher.ApplyCapiEnrichment(state =>
                {
                    if (!_fileWatcher.IsReplayMode)
                        state.InaraProfile = profile;
                });
            }
            string displayCmdr = redactCmdr ? StreamerPrivacyService.RedactedTag : profile.CommanderName;
            return (true, profile, $"Inara profile loaded: {displayCmdr}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            RestoreIntervalIfUnchanged(ref _lastProfileFetchTicks, claimedTicks, prevTicks);
            throw;
        }
        catch (OperationCanceledException)
        {
            RestoreIntervalIfUnchanged(ref _lastProfileFetchTicks, claimedTicks, prevTicks);
            return (false, null, "CommunitySync cancelled.");
        }
        catch (ObjectDisposedException)
        {
            return (false, null, "CommunitySync disposed.");
        }
        catch (Exception ex)
        {
            return (false, null, $"Inara error: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    public async Task<(bool Success, List<CommunityGoalItem> Goals, string Message)> FetchCommunityGoalsAsync(CancellationToken ct = default)
    {
        if (_isDisposed())
            return (false, new List<CommunityGoalItem>(), "CommunitySync disposed.");

        bool enableInara;
        string configuredCmdr;
        string rawApiKey;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            enableInara = cfg.EnableInaraSync;
            configuredCmdr = cfg.InaraCommanderName;
            rawApiKey = cfg.InaraApiKey;
        }
        if (!enableInara)
            return (false, new List<CommunityGoalItem>(), "Inara integration is disabled.");

        if (!TryClaimInterval(ref _lastCgFetchTicks, CgFetchCooldown, out int waitSeconds, out long prevTicks, out long claimedTicks))
            return (false, new List<CommunityGoalItem>(), InaraLocFmt("inaraWaitCgCooldownFmt", waitSeconds));

        string cmdr = CommunitySyncHelpers.CleanCommanderName(configuredCmdr, _fileWatcher.State.CommanderName);
        string apiKey = string.IsNullOrWhiteSpace(rawApiKey) ? "anonymous" : rawApiKey.Trim();

        var payload = new
        {
            header = new
            {
                appName = CommunitySyncHelpers.SoftwareName,
                appVersion = CommunitySyncHelpers.SoftwareVersion,
                isBeingDeveloped = false,
                APIkey = apiKey,
                commanderName = string.IsNullOrWhiteSpace(cmdr) ? "Commander" : cmdr
            },
            events = new[]
            {
                new
                {
                    eventName = "getCommunityGoalsRecent",
                    eventTimestamp = DateTimeOffset.UtcNow.ToString("O"),
                    eventData = new { }
                }
            }
        };

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _getLifetimeToken());
            CancellationToken effectiveCt = linkedCts.Token;

            using var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var resp = await _httpClient.PostHeadersReadAsync(InaraEndpoint, content, effectiveCt).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if (CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
                    CommunitySyncHelpers.ApplyRetryAfterCooldown(resp, ref _cooldownUntilTicks, TimeSpan.FromSeconds(45));
                return (false, new List<CommunityGoalItem>(), $"Inara CG HTTP {(int)resp.StatusCode}");
            }

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 2 * 1024 * 1024, effectiveCt).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (false, new List<CommunityGoalItem>(), "Inara CG invalid response.");

            if (TryReadInaraStatusFailure(doc.RootElement, out int headerStatus, out string statusErr))
            {
                if (headerStatus == 429)
                    CommunitySyncHelpers.ExtendCooldownUntil(ref _cooldownUntilTicks, DateTimeOffset.UtcNow.AddSeconds(45).UtcTicks);
                return (false, new List<CommunityGoalItem>(), statusErr);
            }

            var goals = new List<CommunityGoalItem>();
            if (doc.RootElement.TryGetProperty("events", out var evArr) &&
                evArr.ValueKind == JsonValueKind.Array &&
                evArr.GetArrayLength() > 0 &&
                evArr[0].ValueKind == JsonValueKind.Object)
            {
                var ev0 = evArr[0];
                int ev0Status = GetInt(ev0, "eventStatus") ?? 200;
                if (ev0Status is not (200 or 202 or 204))
                {
                    if (ev0Status == 429)
                        CommunitySyncHelpers.ExtendCooldownUntil(ref _cooldownUntilTicks, DateTimeOffset.UtcNow.AddSeconds(45).UtcTicks);
                    return (false, new List<CommunityGoalItem>(), GetStr(ev0, "eventStatusText") ?? $"Inara CG eventStatus {ev0Status}");
                }

                if (ev0.TryGetProperty("eventData", out var cgArr) && cgArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var g in cgArr.EnumerateArray())
                    {
                        if (g.ValueKind != JsonValueKind.Object) continue;
                        bool isCompleted = g.TryGetProperty("isCompleted", out var ic) && ic.ValueKind == JsonValueKind.True;
                        if (isCompleted) continue;
                        string title = GetStr(g, "communitygoalName") ?? "";
                        if (string.IsNullOrWhiteSpace(title)) continue;
                        string expRaw = GetStr(g, "goalExpiry") ?? "";
                        string expDisp = DateTimeOffset.TryParse(expRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
                            ? dt.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.CurrentCulture)
                            : expRaw;

                        goals.Add(new CommunityGoalItem
                        {
                            Id = GetLong(g, "communitygoalGameID") ?? 0,
                            Title = title,
                            StarSystem = GetStr(g, "starsystemName") ?? "",
                            StationName = GetStr(g, "stationName") ?? "",
                            ExpiryDisplay = expDisp,
                            CurrentTotal = GetLong(g, "contributionsTotal") ?? 0,
                            PlayerContribution = 0
                        });
                    }
                }
            }

            if (goals.Count > 0 && !_isDisposed() && !_fileWatcher.IsReplayMode && _configService.Current.EnableInaraSync)
                _fileWatcher.MergeCommunityGoals(goals, isAuthoritative: false);

            return (true, goals, $"Inara CGs: {goals.Count}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            RestoreIntervalIfUnchanged(ref _lastCgFetchTicks, claimedTicks, prevTicks);
            throw;
        }
        catch (OperationCanceledException)
        {
            RestoreIntervalIfUnchanged(ref _lastCgFetchTicks, claimedTicks, prevTicks);
            return (false, new List<CommunityGoalItem>(), "CommunitySync cancelled.");
        }
        catch (ObjectDisposedException)
        {
            return (false, new List<CommunityGoalItem>(), "CommunitySync disposed.");
        }
        catch (Exception ex)
        {
            return (false, new List<CommunityGoalItem>(), $"Inara CG error: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    public void EnqueueEvents(GameJournalEvent gameEvent, ShipState state)
    {
        var mapped = MapJournalToInaraEvents(gameEvent, state);
        if (mapped is null || mapped.Count == 0)
            return;

        var prepared = new List<QueuedInaraEntry>(mapped.Count);
        foreach (var ev in mapped)
        {
            string name = ev["eventName"] as string ?? "";
            if (name == "setCommanderInventoryMaterials")
            {
                string fp = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(ev["eventData"])));
                prepared.Add(new QueuedInaraEntry(ev, MaterialsFingerprint: fp));
            }
            else if (name == "setCommanderShipLoadout")
            {
                string fp = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(ev["eventData"])));
                prepared.Add(new QueuedInaraEntry(ev, LoadoutFingerprint: fp));
            }
            else
            {
                prepared.Add(new QueuedInaraEntry(ev));
            }
        }

        lock (_stateLock)
        {
            // Commit dirty-tracking fingerprints only after confirmed upload; stage here for in-queue deduplication.
            string effectiveMatsFp = !string.IsNullOrEmpty(_stagedMaterialsFingerprint) ? _stagedMaterialsFingerprint : _lastMaterialsFingerprint;
            string effectiveLoadoutFp = !string.IsNullOrEmpty(_stagedLoadoutFingerprint) ? _stagedLoadoutFingerprint : _lastLoadoutFingerprint;

            var filtered = new List<QueuedInaraEntry>(prepared.Count);
            foreach (var entry in prepared)
            {
                if (!string.IsNullOrEmpty(entry.MaterialsFingerprint))
                {
                    if (entry.MaterialsFingerprint == effectiveMatsFp) continue;
                    _stagedMaterialsFingerprint = entry.MaterialsFingerprint;
                    effectiveMatsFp = entry.MaterialsFingerprint;
                    filtered.Add(entry);
                }
                else if (!string.IsNullOrEmpty(entry.LoadoutFingerprint))
                {
                    if (entry.LoadoutFingerprint == effectiveLoadoutFp) continue;
                    _stagedLoadoutFingerprint = entry.LoadoutFingerprint;
                    effectiveLoadoutFp = entry.LoadoutFingerprint;
                    filtered.Add(entry);
                }
                else
                {
                    filtered.Add(entry);
                }
            }

            if (filtered.Count == 0)
                return;

            _queue.AddRange(filtered);
            TrimQueueLocked();
        }
    }

    public void EnsureManualSyncSeed(ShipState state)
    {
        lock (_stateLock)
        {
            if (_queue.Count != 0)
                return;

            string ts = DateTimeOffset.UtcNow.ToString("O");
            if (state.Credits > 0 || state.IsGameDetected)
            {
                _queue.Add(new QueuedInaraEntry(new Dictionary<string, object>
                {
                    ["eventName"] = "setCommanderCredits",
                    ["eventTimestamp"] = ts,
                    ["eventData"] = new { commanderCredits = state.Credits }
                }));
            }
            if (HttpClientHeaderDefaults.IsValidSystemName(state.CurrentSystem))
            {
                var loc = new Dictionary<string, object> { ["starsystemName"] = state.CurrentSystem };
                if (CommunitySyncHelpers.HasFiniteStarPos(state.StarPos))
                    loc["starsystemCoords"] = state.StarPos!;
                _queue.Add(new QueuedInaraEntry(new Dictionary<string, object>
                {
                    ["eventName"] = "setCommanderTravelLocation",
                    ["eventTimestamp"] = ts,
                    ["eventData"] = loc
                }));
            }
        }
    }

    public async Task<string?> FlushQueueAsync(AppConfig cfg, ShipState state, CancellationToken ct, bool allowDuringDispose = false)
    {
        if (!cfg.EnableInaraSync || string.IsNullOrWhiteSpace(cfg.InaraApiKey) ||
            state.IsLegacyGalaxy || CommunitySyncHelpers.IsBetaVersion(state))
            return null;

        long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        if (Interlocked.Read(ref _cooldownUntilTicks) > nowTicks)
            return null;

        if (!allowDuringDispose && nowTicks - Interlocked.Read(ref _lastFlushTicks) < ManualUploadCooldown.Ticks)
            return null;

        string cmdr = CommunitySyncHelpers.CleanCommanderName(cfg.InaraCommanderName, state.CommanderName);
        if (string.IsNullOrWhiteSpace(cmdr))
            return null;

        List<QueuedInaraEntry> batch;
        long flushEpoch;
        lock (_stateLock)
        {
            if (_queue.Count == 0)
                return null;
            flushEpoch = _commanderEpoch;
            batch = new List<QueuedInaraEntry>(_queue);
            _queue.Clear();
        }

        try
        {
            var payload = new
            {
                header = new
                {
                    appName = CommunitySyncHelpers.SoftwareName,
                    appVersion = CommunitySyncHelpers.SoftwareVersion,
                    isBeingDeveloped = false,
                    APIkey = cfg.InaraApiKey.Trim(),
                    commanderName = cmdr
                },
                events = batch.Select(static e => e.Event).ToList()
            };

            byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
            using var content = new ByteArrayContent(jsonBytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var resp = await _httpClient.PostHeadersReadAsync(InaraEndpoint, content, ct).ConfigureAwait(false);
            Interlocked.Exchange(ref _lastFlushTicks, DateTimeOffset.UtcNow.UtcTicks);
            if (!resp.IsSuccessStatusCode)
            {
                int code = (int)resp.StatusCode;
                if (CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
                    CommunitySyncHelpers.ApplyRetryAfterCooldown(resp, ref _cooldownUntilTicks, TimeSpan.FromSeconds(45));
                else if (code >= 500)
                    ApplyBackoffCooldown();
                if (code >= 500 || CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
                    RequeueBatch(batch, flushEpoch);
                else
                    ResetStagedFingerprints(batch, flushEpoch);
                return $"Inara HTTP {code}";
            }

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 4 * 1024 * 1024, ct).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                ResetStagedFingerprints(batch, flushEpoch);
                string lang;
                lock (ConfigService.StateSyncRoot)
                    lang = _configService.Current.InterfaceLanguage;
                return SettingsTranslations.ForLanguage(lang)["inaraInvalidResponseMsg"];
            }

            if (TryReadInaraStatusFailure(doc.RootElement, out int headerStatus, out string statusText))
            {
                if (headerStatus == 429)
                {
                    CommunitySyncHelpers.ExtendCooldownUntil(ref _cooldownUntilTicks, DateTimeOffset.UtcNow.AddSeconds(45).UtcTicks);
                    RequeueBatch(batch, flushEpoch);
                }
                else if (headerStatus >= 500)
                {
                    ApplyBackoffCooldown();
                    RequeueBatch(batch, flushEpoch);
                }
                else
                {
                    // Sticky cooldown on auth/header errors (e.g. HTTP 200 + eventStatus 400 invalid API key)
                    if (headerStatus == 400)
                        CommunitySyncHelpers.ExtendCooldownUntil(ref _cooldownUntilTicks, DateTimeOffset.UtcNow.AddMinutes(5).UtcTicks);
                    ResetStagedFingerprints(batch, flushEpoch);
                }
                return $"Inara: {statusText}";
            }

            int acceptedCount = batch.Count;
            bool anyServerError = false;
            if (doc.RootElement.TryGetProperty("events", out var evRespArr) && evRespArr.ValueKind == JsonValueKind.Array)
            {
                int idx = 0;
                int okCount = 0;
                var toCommit = new List<QueuedInaraEntry>(batch.Count);
                var toClearStaged = new List<QueuedInaraEntry>();
                var toRequeue = new List<QueuedInaraEntry>();
                foreach (var evResp in evRespArr.EnumerateArray())
                {
                    if (idx >= batch.Count)
                        break;
                    int evStatus = evResp.ValueKind == JsonValueKind.Object ? (GetInt(evResp, "eventStatus") ?? 200) : 200;
                    bool accepted = evStatus is 200 or 202 or 204;
                    if (accepted)
                    {
                        okCount++;
                        toCommit.Add(batch[idx]);
                    }
                    else if (evStatus == 429 || evStatus >= 500)
                    {
                        if (evStatus == 429)
                            CommunitySyncHelpers.ExtendCooldownUntil(ref _cooldownUntilTicks, DateTimeOffset.UtcNow.AddSeconds(45).UtcTicks);
                        else
                            anyServerError = true;
                        string evName = batch[idx].Event.TryGetValue("eventName", out object? nObj) ? nObj as string ?? "" : "";
                        AppDiagnosticsLogger.Warn("CommunitySync.Inara", $"Requeueing retryable event '{evName}' after eventStatus {evStatus}: {GetStr(evResp, "eventStatusText") ?? ""}");
                        toRequeue.Add(batch[idx]);
                    }
                    else
                    {
                        string evName = batch[idx].Event.TryGetValue("eventName", out object? nObj) ? nObj as string ?? "" : "";
                        AppDiagnosticsLogger.Warn("CommunitySync.Inara", $"Inara rejected event '{evName}' with eventStatus {evStatus}: {GetStr(evResp, "eventStatusText") ?? ""}");
                        toClearStaged.Add(batch[idx]);
                    }
                    idx++;
                }
                for (; idx < batch.Count; idx++)
                {
                    okCount++;
                    toCommit.Add(batch[idx]);
                }
                ApplyBatchFingerprints(toCommit, toClearStaged, flushEpoch);
                if (toRequeue.Count > 0)
                    RequeueBatch(toRequeue, flushEpoch);
                acceptedCount = okCount;
            }
            else
            {
                ApplyBatchFingerprints(batch, Array.Empty<QueuedInaraEntry>(), flushEpoch);
            }

            if (anyServerError)
                ApplyBackoffCooldown();
            else
                Interlocked.Exchange(ref _consecutiveFailures, 0);

            if (acceptedCount > 0)
            {
                lock (_stateLock)
                {
                    if (_commanderEpoch == flushEpoch)
                        _uploadedCount += acceptedCount;
                }
                return $"Inara OK ({acceptedCount} ev)";
            }

            return $"Inara: rechazados ({batch.Count} ev)";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            RequeueBatch(batch, flushEpoch);
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            ApplyBackoffCooldown();
            RequeueBatch(batch, flushEpoch);
            return $"Inara: {AppDiagnosticsLogger.SanitizeText(ex.Message)}";
        }
        catch (Exception ex)
        {
            // Never requeue poison batches that failed serialization or response JSON parsing
            ResetStagedFingerprints(batch, flushEpoch);
            string safeErr = AppDiagnosticsLogger.SanitizeText(ex.Message);
            AppDiagnosticsLogger.Warn("CommunitySync.Inara", $"Dropped unprocessable Inara batch ({batch.Count}): {safeErr}");
            return $"Inara: {safeErr}";
        }
    }

    private static bool TryReadInaraStatusFailure(JsonElement root, out int headerStatus, out string statusText)
    {
        headerStatus = 200;
        statusText = "";
        if (root.TryGetProperty("header", out var hdr) && hdr.ValueKind == JsonValueKind.Object)
        {
            headerStatus = GetInt(hdr, "eventStatus") ?? 200;
            if (headerStatus is not (200 or 202 or 204))
            {
                statusText = GetStr(hdr, "eventStatusText") ?? $"status {headerStatus}";
                return true;
            }
        }
        return false;
    }

    private void ApplyBatchFingerprints(IReadOnlyList<QueuedInaraEntry> toCommit, IReadOnlyList<QueuedInaraEntry> toClearStaged, long expectedEpoch)
    {
        if (toCommit.Count == 0 && toClearStaged.Count == 0)
            return;

        lock (_stateLock)
        {
            if (_commanderEpoch != expectedEpoch)
                return;
            foreach (var entry in toCommit)
            {
                if (!string.IsNullOrEmpty(entry.MaterialsFingerprint))
                {
                    _lastMaterialsFingerprint = entry.MaterialsFingerprint;
                    if (_stagedMaterialsFingerprint == entry.MaterialsFingerprint)
                        _stagedMaterialsFingerprint = "";
                }
                if (!string.IsNullOrEmpty(entry.LoadoutFingerprint))
                {
                    _lastLoadoutFingerprint = entry.LoadoutFingerprint;
                    if (_stagedLoadoutFingerprint == entry.LoadoutFingerprint)
                        _stagedLoadoutFingerprint = "";
                }
            }

            foreach (var entry in toClearStaged)
            {
                if (!string.IsNullOrEmpty(entry.MaterialsFingerprint) && _stagedMaterialsFingerprint == entry.MaterialsFingerprint)
                    _stagedMaterialsFingerprint = "";
                if (!string.IsNullOrEmpty(entry.LoadoutFingerprint) && _stagedLoadoutFingerprint == entry.LoadoutFingerprint)
                    _stagedLoadoutFingerprint = "";
            }
        }
    }

    private void ResetStagedFingerprints(IEnumerable<QueuedInaraEntry> batch, long expectedEpoch)
    {
        lock (_stateLock)
        {
            if (_commanderEpoch != expectedEpoch)
                return;
            foreach (var entry in batch)
            {
                if (!string.IsNullOrEmpty(entry.MaterialsFingerprint) && _stagedMaterialsFingerprint == entry.MaterialsFingerprint)
                    _stagedMaterialsFingerprint = "";
                if (!string.IsNullOrEmpty(entry.LoadoutFingerprint) && _stagedLoadoutFingerprint == entry.LoadoutFingerprint)
                    _stagedLoadoutFingerprint = "";
            }
        }
    }

    private void ApplyBackoffCooldown()
    {
        int failures = Interlocked.Increment(ref _consecutiveFailures);
        int delaySeconds = Math.Min(180, 10 << Math.Min(failures - 1, 4));
        CommunitySyncHelpers.ExtendCooldownUntil(ref _cooldownUntilTicks, DateTimeOffset.UtcNow.AddSeconds(delaySeconds).UtcTicks);
    }

    private void RequeueBatch(List<QueuedInaraEntry> batch, long expectedEpoch)
    {
        lock (_stateLock)
        {
            if (_commanderEpoch != expectedEpoch)
                return;
            _queue.InsertRange(0, batch);
            TrimQueueLocked();
        }
    }

    private void TrimQueueLocked()
    {
        int excess = _queue.Count - MaxQueueSize;
        if (excess <= 0)
            return;

        for (int i = 0; i < excess; i++)
        {
            var evicted = _queue[i];
            if (!string.IsNullOrEmpty(evicted.MaterialsFingerprint) &&
                _stagedMaterialsFingerprint == evicted.MaterialsFingerprint)
            {
                _stagedMaterialsFingerprint = "";
            }
            if (!string.IsNullOrEmpty(evicted.LoadoutFingerprint) &&
                _stagedLoadoutFingerprint == evicted.LoadoutFingerprint)
            {
                _stagedLoadoutFingerprint = "";
            }
        }
        _queue.RemoveRange(0, excess);
    }

    private static double[]? TryReadFiniteStarPos(JsonElement data, string eventSystem, ShipState fallbackState)
    {
        if (data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("StarPos", out var arr) &&
            arr.ValueKind == JsonValueKind.Array &&
            arr.GetArrayLength() == 3)
        {
            var coords = new double[3];
            int i = 0;
            bool valid = true;
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Number || !el.TryGetDouble(out double d) || !double.IsFinite(d))
                {
                    valid = false;
                    break;
                }
                coords[i++] = d;
            }
            if (valid)
                return coords;
        }
        return string.Equals(eventSystem, fallbackState.CurrentSystem, StringComparison.OrdinalIgnoreCase) &&
               CommunitySyncHelpers.HasFiniteStarPos(fallbackState.StarPos)
            ? fallbackState.StarPos
            : null;
    }

    private static List<Dictionary<string, object>>? MapJournalToInaraEvents(GameJournalEvent gameEvent, ShipState state)
    {
        List<Dictionary<string, object>>? list = null;
        var data = gameEvent.Data;
        string? ts = null;

        void Add(string eventName, object eventData)
        {
            list ??= new List<Dictionary<string, object>>();
            ts ??= gameEvent.Timestamp.ToUniversalTime().ToString("O");
            list.Add(new Dictionary<string, object>
            {
                ["eventName"] = eventName,
                ["eventTimestamp"] = ts,
                ["eventData"] = eventData
            });
        }

        switch (gameEvent.EventType)
        {
            case "LoadGame":
                if (GetLong(data, "Credits") is long lgCreds)
                    Add("setCommanderCredits", new { commanderCredits = lgCreds });
                break;

            case "Location":
                {
                    string sys = GetStr(data, "StarSystem") ?? state.CurrentSystem;
                    if (HttpClientHeaderDefaults.IsValidSystemName(sys))
                    {
                        var ev = new Dictionary<string, object> { ["starsystemName"] = sys };
                        if (TryReadFiniteStarPos(data, sys, state) is { } sp) ev["starsystemCoords"] = sp;
                        if (GetStr(data, "StationName") is string st && !string.IsNullOrWhiteSpace(st))
                            ev["stationName"] = st;
                        if (GetLong(data, "MarketID") is long mid) ev["marketID"] = mid;
                        Add("setCommanderTravelLocation", ev);
                    }
                }
                break;

            case "FSDJump":
                {
                    string sys = GetStr(data, "StarSystem") ?? state.CurrentSystem;
                    if (HttpClientHeaderDefaults.IsValidSystemName(sys))
                    {
                        var ev = new Dictionary<string, object> { ["starsystemName"] = sys };
                        if (TryReadFiniteStarPos(data, sys, state) is { } sp) ev["starsystemCoords"] = sp;
                        if (GetDouble(data, "JumpDist") is double dist) ev["jumpDistance"] = dist;
                        if (state.ShipTypeInternal.Length > 0) ev["shipType"] = state.ShipTypeInternal;
                        if (state.ShipId.HasValue) ev["shipGameID"] = state.ShipId.Value;
                        Add("addCommanderTravelFSDJump", ev);
                    }
                }
                break;

            case "Docked":
                {
                    string sys = GetStr(data, "StarSystem") ?? state.CurrentSystem;
                    string st = GetStr(data, "StationName") ?? state.StationName;
                    if (HttpClientHeaderDefaults.IsValidSystemName(sys) && !string.IsNullOrWhiteSpace(st))
                    {
                        var ev = new Dictionary<string, object>
                        {
                            ["starsystemName"] = sys,
                            ["stationName"] = st
                        };
                        if (GetLong(data, "MarketID") is long mid) ev["marketID"] = mid;
                        if (state.ShipTypeInternal.Length > 0) ev["shipType"] = state.ShipTypeInternal;
                        if (state.ShipId.HasValue) ev["shipGameID"] = state.ShipId.Value;
                        Add("addCommanderTravelDock", ev);
                    }
                }
                break;

            case "CarrierJump":
                {
                    string sys = GetStr(data, "StarSystem") ?? state.CurrentSystem;
                    if (HttpClientHeaderDefaults.IsValidSystemName(sys))
                    {
                        var ev = new Dictionary<string, object> { ["starsystemName"] = sys };
                        if (TryReadFiniteStarPos(data, sys, state) is { } sp) ev["starsystemCoords"] = sp;
                        if (GetStr(data, "StationName") is string st && !string.IsNullOrWhiteSpace(st)) ev["stationName"] = st;
                        if (GetLong(data, "MarketID") is long mid) ev["marketID"] = mid;
                        Add("addCommanderTravelCarrierJump", ev);
                    }
                }
                break;

            case "Rank":
                foreach (var (prop, inaraName) in InaraRankMappings)
                {
                    if (GetInt(data, prop) is int rankVal)
                        Add("setCommanderRankPilot", new { rankName = inaraName, rankValue = rankVal });
                }
                break;

            case "Reputation":
                foreach (var (prop, majorName) in InaraReputationMappings)
                {
                    if (GetDouble(data, prop) is double repVal)
                        Add("setCommanderReputationMajorFaction", new { majorfactionName = majorName, majorfactionReputation = Math.Round(repVal / 100.0, 4) });
                }
                break;

            case "EngineerProgress":
                {
                    static Dictionary<string, object>? BuildEngineerEntry(JsonElement eng)
                    {
                        string? name = GetStr(eng, "Engineer");
                        string? stage = GetStr(eng, "Progress");
                        int? rk = GetInt(eng, "Rank");
                        if (string.IsNullOrWhiteSpace(name) || (string.IsNullOrWhiteSpace(stage) && !rk.HasValue))
                            return null;
                        var item = new Dictionary<string, object> { ["engineerName"] = name };
                        if (!string.IsNullOrWhiteSpace(stage)) item["rankStage"] = stage;
                        if (rk.HasValue) item["rankValue"] = rk.Value;
                        return item;
                    }

                    if (data.TryGetProperty("Engineers", out var engArr) && engArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var eng in engArr.EnumerateArray())
                        {
                            if (BuildEngineerEntry(eng) is { } entry)
                                Add("setCommanderRankEngineer", entry);
                        }
                    }
                    else if (BuildEngineerEntry(data) is { } liveEntry)
                    {
                        Add("setCommanderRankEngineer", liveEntry);
                    }
                }
                break;

            case "Materials":
                {
                    var mats = new List<object>();
                    foreach (string cat in MaterialCategories)
                    {
                        if (data.TryGetProperty(cat, out var arr) && arr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var m in arr.EnumerateArray())
                            {
                                string? name = GetStr(m, "Name");
                                int? count = GetInt(m, "Count");
                                if (!string.IsNullOrWhiteSpace(name) && count.HasValue)
                                    mats.Add(new { itemName = name, itemCount = count.Value });
                            }
                        }
                    }
                    if (mats.Count > 0)
                        Add("setCommanderInventoryMaterials", mats);
                }
                break;

            case "Cargo":
                {
                    string? vessel = GetStr(data, "Vessel");
                    if (!string.IsNullOrWhiteSpace(vessel) && !string.Equals(vessel, "Ship", StringComparison.OrdinalIgnoreCase))
                        break;
                    if (data.TryGetProperty("Inventory", out var invArr) && invArr.ValueKind == JsonValueKind.Array)
                    {
                        var cargo = new List<object>();
                        foreach (var c in invArr.EnumerateArray())
                        {
                            string? name = GetStr(c, "Name");
                            int? count = GetInt(c, "Count");
                            if (!string.IsNullOrWhiteSpace(name) && count.HasValue)
                                cargo.Add(new { itemName = name, itemCount = count.Value, isStolen = (GetInt(c, "Stolen") ?? 0) > 0 });
                        }
                        Add("setCommanderInventoryCargo", cargo);
                    }
                }
                break;

            case "Loadout":
                {
                    string? shipType = GetStr(data, "Ship");
                    long? shipId = GetLong(data, "ShipID");
                    if (!string.IsNullOrWhiteSpace(shipType) && shipId.HasValue)
                    {
                        var shipInfo = new Dictionary<string, object>
                        {
                            ["shipType"] = shipType,
                            ["shipGameID"] = shipId.Value,
                            ["isCurrentShip"] = true
                        };
                        if (GetStr(data, "ShipName") is string sn && !string.IsNullOrWhiteSpace(sn))
                            shipInfo["shipName"] = sn;
                        if (GetStr(data, "ShipIdent") is string si && !string.IsNullOrWhiteSpace(si))
                            shipInfo["shipIdent"] = si;
                        Add("setCommanderShip", shipInfo);

                        if (data.TryGetProperty("Modules", out var mods) && mods.ValueKind == JsonValueKind.Array)
                        {
                            var loadout = new List<object>();
                            foreach (var mod in mods.EnumerateArray())
                            {
                                string? slot = GetStr(mod, "Slot");
                                string? item = GetStr(mod, "Item");
                                if (string.IsNullOrWhiteSpace(slot) || string.IsNullOrWhiteSpace(item))
                                    continue;
                                var mObj = new Dictionary<string, object>
                                {
                                    ["slotName"] = slot,
                                    ["itemName"] = item,
                                    ["isOn"] = !mod.TryGetProperty("On", out var onP) || onP.ValueKind != JsonValueKind.False
                                };
                                if (GetInt(mod, "Priority") is int pr) mObj["itemPriority"] = pr;
                                if (GetDouble(mod, "Health") is double hl) mObj["itemHealth"] = hl;
                                loadout.Add(mObj);
                            }
                            if (loadout.Count > 0)
                                Add("setCommanderShipLoadout", new { shipType, shipGameID = shipId.Value, shipLoadout = loadout });
                        }
                    }
                }
                break;

            case "MissionAccepted":
                if (GetLong(data, "MissionID") is long accId && GetStr(data, "Name") is string accName)
                {
                    var m = new Dictionary<string, object>
                    {
                        ["missionName"] = accName,
                        ["missionGameID"] = accId
                    };
                    if (HttpClientHeaderDefaults.IsValidSystemName(state.CurrentSystem))
                        m["starsystemNameOrigin"] = state.CurrentSystem;
                    if (GetStr(data, "DestinationSystem") is string dst && HttpClientHeaderDefaults.IsValidSystemName(dst))
                        m["starsystemNameTarget"] = dst;
                    if (GetStr(data, "Faction") is string fac && !string.IsNullOrWhiteSpace(fac)) m["minorfactionNameOrigin"] = fac;
                    Add("addCommanderMission", m);
                }
                break;

            case "MissionCompleted":
                if (GetLong(data, "MissionID") is long cmpId)
                {
                    var m = new Dictionary<string, object> { ["missionGameID"] = cmpId };
                    if (GetLong(data, "Reward") is long rw) m["rewardCredits"] = rw;
                    Add("setCommanderMissionCompleted", m);
                }
                break;

            case "MissionAbandoned":
                if (GetLong(data, "MissionID") is long abId)
                    Add("setCommanderMissionAbandoned", new { missionGameID = abId });
                break;

            case "MissionFailed":
                if (GetLong(data, "MissionID") is long flId)
                    Add("setCommanderMissionFailed", new { missionGameID = flId });
                break;

            case "PVPKill":
                if (GetStr(data, "Victim") is string victim && !string.IsNullOrWhiteSpace(victim))
                {
                    var k = new Dictionary<string, object> { ["opponentName"] = victim };
                    if (HttpClientHeaderDefaults.IsValidSystemName(state.CurrentSystem))
                        k["starsystemName"] = state.CurrentSystem;
                    Add("addCommanderCombatKill", k);
                }
                break;

            case "Died":
                if (HttpClientHeaderDefaults.IsValidSystemName(state.CurrentSystem))
                    Add("addCommanderCombatDeath", new { starsystemName = state.CurrentSystem });
                break;
        }

        return list;
    }
}
