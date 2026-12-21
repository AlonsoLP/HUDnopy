// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/WebServer/WebServerService.Snapshot.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: WebSocket /ws endpoint, real-time state snapshot builder, system map
//              projection, operations payload, and radio FFT spectrum broadcasts.
// -----------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using HUDnopy.Models;
using HUDnopy.Localization;
using HUDnopy.Services.Integrations;

namespace HUDnopy.Services;

public partial class WebServerService
{
    private void MapWebSocketEndpoint(WebApplication app, WebAccessControl? access)
    {
            app.Map("/ws/hardware", async context =>
            {
                if (!_configService.Current.EnableHardwareApi)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                if (!context.WebSockets.IsWebSocketRequest)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }
                string remoteIp = NormalizeRemoteIp(context.Connection.RemoteIpAddress);
                string? sessionToken = context.Request.Cookies["hudnopy-session"];
                DateTimeOffset? expiry = !IsLoopbackIp(remoteIp) ? access?.GetExpiry(sessionToken) : null;
                if (!IsLoopbackIp(remoteIp) && access is not null && expiry is null)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                CancellationTokenSource socketCts;
                try
                {
                    var serverCts = _cts;
                    if (serverCts is null || Volatile.Read(ref _disposed) != 0)
                    {
                        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        return;
                    }
                    socketCts = CancellationTokenSource.CreateLinkedTokenSource(serverCts.Token, context.RequestAborted);
                }
                catch (ObjectDisposedException)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    return;
                }

                bool hwSlotReserved = false;
                try
                {
                    if (expiry is not null)
                    {
                        TimeSpan remaining = expiry.Value - DateTimeOffset.UtcNow;
                        if (remaining <= TimeSpan.Zero)
                        {
                            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                            return;
                        }
                        socketCts.CancelAfter(remaining);
                    }

                    lock (_wsSlotLock)
                    {
                        if (_hwActiveCount >= 8)
                        {
                            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                            return;
                        }
                        _hwActiveCount++;
                        hwSlotReserved = true;
                    }

                    using var ws = await context.WebSockets.AcceptWebSocketAsync();
                    var id = Guid.NewGuid();
                    var client = new WebSocketClient(ws, remoteIp, "HardwareDeck", sessionToken);
                    _hardwareSockets[id] = client;

                    // Revalidate blocklist and session token after insertion to close TOCTOU races during handshake.
                    if (!IsLoopbackIp(remoteIp) &&
                        (_blockedIps.ContainsKey(remoteIp) || (access is not null && access.GetExpiry(sessionToken) is null)))
                    {
                        _hardwareSockets.TryRemove(id, out _);
                        client.CompleteOutbound();
                        await CloseReceivedWebSocketAsync(client, WebSocketCloseStatus.PolicyViolation, "Session revoked", CancellationToken.None).ConfigureAwait(false);
                        return;
                    }

                    Task? pumpTask = null;
                    try
                    {
                        var (hwPrivacySettings, hwPrivacyActive, _, _, _, _, _) = GetWebPrivacyFlags();
                        var hwState = hwPrivacyActive && _streamerPrivacy is not null
                            ? _streamerPrivacy.CreateSanitizedSnapshot(_fileWatcher.State, hwPrivacySettings, "web")
                            : _fileWatcher.State;
                        var dto = HardwareTelemetrySnapshotBuilder.Build(hwState, _configService.Current);
                        byte[] initialBytes = JsonSerializer.SerializeToUtf8Bytes(dto, CamelCaseJsonOptions);
                        await SendInitialBytesAsync(client, initialBytes, socketCts.Token).ConfigureAwait(false);
                        pumpTask = RunClientSendPumpAsync(id, client, socketCts.Token);

                        var buffer = new byte[512];
                        while (ws.State == WebSocketState.Open && !socketCts.IsCancellationRequested)
                        {
                            var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), socketCts.Token).ConfigureAwait(false);
                            if (result.MessageType == WebSocketMessageType.Close)
                            {
                                client.CompleteOutbound();
                                await CloseReceivedWebSocketAsync(client, WebSocketCloseStatus.NormalClosure, "Closed", CancellationToken.None).ConfigureAwait(false);
                                break;
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        client.CompleteOutbound();
                        if (pumpTask is not null)
                        {
                            try { await Task.WhenAny(pumpTask, Task.Delay(500)).ConfigureAwait(false); } catch { }
                        }
                        _hardwareSockets.TryRemove(id, out _);
                    }
                }
                finally
                {
                    if (hwSlotReserved)
                    {
                        lock (_wsSlotLock)
                            _hwActiveCount = Math.Max(0, _hwActiveCount - 1);
                    }
                    socketCts.Dispose();
                }
            });

            app.Map("/ws", async context =>
            {
                if (!context.WebSockets.IsWebSocketRequest)
                {
                    context.Response.StatusCode = 400;
                    return;
                }

                DateTimeOffset? expiry = access?.GetExpiry(context.Request.Cookies["hudnopy-session"]);
                if (access is not null && expiry is null)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                CancellationTokenSource socketCts;
                try
                {
                    var serverCts = _cts;
                    if (serverCts is null || Volatile.Read(ref _disposed) != 0)
                    {
                        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        return;
                    }
                    socketCts = CancellationTokenSource.CreateLinkedTokenSource(serverCts.Token, context.RequestAborted);
                }
                catch (ObjectDisposedException)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    return;
                }

                string remoteIp = NormalizeRemoteIp(context.Connection.RemoteIpAddress);
                bool slotReserved = false;
                try
                {
                    if (expiry is not null)
                    {
                        TimeSpan remaining = expiry.Value - DateTimeOffset.UtcNow;
                        if (remaining <= TimeSpan.Zero)
                        {
                            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                            return;
                        }
                        socketCts.CancelAfter(remaining);
                    }

                    lock (_wsSlotLock)
                    {
                        int ipCount = _wsCountByIp.TryGetValue(remoteIp, out int existing) ? existing : 0;
                        if (_wsActiveCount >= 32 || ipCount >= 8)
                        {
                            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                            return;
                        }
                        _wsActiveCount++;
                        _wsCountByIp[remoteIp] = ipCount + 1;
                        slotReserved = true;
                    }

                    using var ws = await context.WebSockets.AcceptWebSocketAsync();
                    var id = Guid.NewGuid();
                    string deviceLabel = ParseFriendlyDeviceLabel(context.Request.Headers.UserAgent.ToString());
                    string? sessionToken = context.Request.Cookies["hudnopy-session"];
                    var client = new WebSocketClient(ws, remoteIp, deviceLabel, sessionToken);
                    _sockets[id] = client;

                    // Revalidate blocklist and session token after insertion to eliminate TOCTOU races during handshake.
                    if ((!IsLoopbackIp(remoteIp) && _blockedIps.ContainsKey(remoteIp)) ||
                        (access is not null && access.GetExpiry(sessionToken) is null))
                    {
                        if (_sockets.TryRemove(id, out _))
                            RaiseServerStatusChanged();
                        client.CompleteOutbound();
                        await CloseReceivedWebSocketAsync(client, WebSocketCloseStatus.PolicyViolation, "Session revoked", CancellationToken.None).ConfigureAwait(false);
                        return;
                    }

                    Task? pumpTask = null;
                    try
                    {
                        ResumeRadioSpectrumTimerIfNeeded();
                        RaiseServerStatusChanged();
                        byte[]? cachedBytes = Volatile.Read(ref _lastBroadcastBytes);
                        byte[] initialBytes = cachedBytes is not null &&
                                              Volatile.Read(ref _lastBroadcastRevision) == Volatile.Read(ref _stateRevision)
                            ? cachedBytes
                            : JsonSerializer.SerializeToUtf8Bytes(BuildFullPayload());
                        await SendInitialBytesAsync(client, initialBytes, socketCts.Token).ConfigureAwait(false);
                        pumpTask = RunClientSendPumpAsync(id, client, socketCts.Token);

                        var buffer = new byte[1024];
                        while (ws.State == WebSocketState.Open && !socketCts.IsCancellationRequested)
                        {
                            var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), socketCts.Token).ConfigureAwait(false);
                            if (result.MessageType == WebSocketMessageType.Close)
                            {
                                client.CompleteOutbound();
                                await CloseReceivedWebSocketAsync(client, WebSocketCloseStatus.NormalClosure, "Closed", CancellationToken.None).ConfigureAwait(false);
                                break;
                            }
                            // Web HUD clients never transmit unsolicited WS data frames; close on violation.
                            client.CompleteOutbound();
                            await CloseReceivedWebSocketAsync(client, WebSocketCloseStatus.PolicyViolation, "Unsupported client frame", CancellationToken.None).ConfigureAwait(false);
                            break;
                        }
                    }
                    catch (OperationCanceledException) when (expiry is not null && expiry.Value <= DateTimeOffset.UtcNow)
                    {
                        client.CompleteOutbound();
                        await CloseReceivedWebSocketAsync(client, WebSocketCloseStatus.PolicyViolation, "Session expired", CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Client disconnected
                    }
                    finally
                    {
                        client.CompleteOutbound();
                        if (pumpTask is not null)
                        {
                            try { await Task.WhenAny(pumpTask, Task.Delay(500)).ConfigureAwait(false); } catch { }
                        }
                        if (_sockets.TryRemove(id, out _))
                        {
                            if (_sockets.IsEmpty)
                                PauseRadioSpectrumTimerIfIdle();
                            RaiseServerStatusChanged();
                        }
                    }
                }
                finally
                {
                    if (slotReserved)
                    {
                        lock (_wsSlotLock)
                        {
                            _wsActiveCount = Math.Max(0, _wsActiveCount - 1);
                            if (_wsCountByIp.TryGetValue(remoteIp, out int count))
                            {
                                if (count <= 1)
                                    _wsCountByIp.Remove(remoteIp);
                                else
                                    _wsCountByIp[remoteIp] = count - 1;
                            }
                        }
                    }
                    socketCts.Dispose();
                }
            });
    }

    private static async Task CloseReceivedWebSocketAsync(
        WebSocketClient client,
        WebSocketCloseStatus status,
        string reason,
        CancellationToken ct)
    {
        if (client.Socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
            return;
        bool locked = false;
        try
        {
            using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            closeCts.CancelAfter(TimeSpan.FromMilliseconds(400));
            locked = await client.SendLock.WaitAsync(TimeSpan.FromMilliseconds(250), closeCts.Token).ConfigureAwait(false);
            if (locked && client.Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await client.Socket.CloseOutputAsync(status, reason, closeCts.Token).ConfigureAwait(false);
            else if (client.Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                client.Socket.Abort();
        }
        catch
        {
            try { client.Socket.Abort(); } catch { }
        }
        finally
        {
            if (locked)
            {
                try { client.SendLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private object? GetCachedSystemMap(IReadOnlyList<ExplorationBodyItem> bodies, string currentSystem)
    {
        var cached = Volatile.Read(ref _cachedSystemMap);
        if (cached is not null &&
            ReferenceEquals(cached.Source, bodies) &&
            string.Equals(cached.System, currentSystem, StringComparison.Ordinal))
            return cached.View;

        object? view = BuildSystemMapWebView(bodies, currentSystem);
        Volatile.Write(ref _cachedSystemMap, new SystemMapCache(bodies, currentSystem, view));
        return view;
    }

    private object? GetCachedLoadoutLinks(string? loadoutJson)
    {
        if (string.IsNullOrWhiteSpace(loadoutJson))
            return null;

        var cached = Volatile.Read(ref _cachedLoadoutLinks);
        if (cached is not null && string.Equals(cached.LoadoutJson, loadoutJson, StringComparison.Ordinal))
            return cached.Links;

        var (edsyUrl, coriolisUrl) = ShipLoadoutExportService.BuildExportUrls(loadoutJson);
        object links = new
        {
            edsyUrl,
            coriolisUrl
        };
        Volatile.Write(ref _cachedLoadoutLinks, new LoadoutLinksCache(loadoutJson, links));
        return links;
    }

    private IReadOnlyList<WishlistMaterialRow> GetCachedEngineeringWishlist(IReadOnlyList<string> blueprints, ShipState state)
    {
        var cached = Volatile.Read(ref _cachedWishlist);
        if (cached is not null &&
            ReferenceEquals(cached.Mats, state.MaterialsInventory) &&
            ReferenceEquals(cached.Backpack, state.BackpackInventory) &&
            ReferenceEquals(cached.Locker, state.ShipLockerInventory) &&
            BlueprintsEqual(cached.Blueprints, blueprints))
            return cached.Rows;

        string[] blueprintCopy = blueprints.Count == 0 ? Array.Empty<string>() : blueprints.ToArray();
        var rows = EngineeringWishlistService.Evaluate(blueprintCopy, state);
        Volatile.Write(ref _cachedWishlist, new WishlistCache(state.MaterialsInventory, state.BackpackInventory, state.ShipLockerInventory, blueprintCopy, rows));
        return rows;
    }

    private static bool BlueprintsEqual(string[] cached, IReadOnlyList<string> current)
    {
        if (cached.Length != current.Count)
            return false;
        for (int i = 0; i < cached.Length; i++)
        {
            if (!string.Equals(cached[i], current[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private LanguageBundleCache GetCachedLanguageBundle(string language)
    {
        var cached = Volatile.Read(ref _cachedLanguageBundle);
        if (cached is not null && string.Equals(cached.Language, language, StringComparison.Ordinal))
            return cached;

        var bundle = new LanguageBundleCache(
            language,
            DeckTranslations.ForLanguage(language),
            SectionTranslations.ForLanguage(language),
            NavigationTranslations.ForLanguage(language),
            DashboardTranslations.ForLanguage(language),
            CoreAlertTranslations.ForLanguage(language),
            TableHeaderTranslations.ForLanguage(language),
            MaterialTranslations.ForLanguage(language),
            FlightTranslations.ForLanguage(language),
            OperationsTranslations.ForLanguage(language),
            ExplorationTranslations.ForLanguage(language),
            InputTranslations.ForLanguage(language),
            LanguageSettingsTranslations.ForLanguage(language),
            DetailPopupTranslations.ForLanguage(language),
            new { diagIssuesTitle = SettingsTranslations.ForLanguage(language)["diagIssuesTitle"] },
            SettingsTranslations.ForLanguage(language)["readyStatus"],
            DeckTranslations.ForLanguage(language)["defaultProfile"]);
        Volatile.Write(ref _cachedLanguageBundle, bundle);
        return bundle;
    }

    private static int ComputeDeckActiveMask(ShipState s)
    {
        int mask = 0;
        if (s.LandingGearDown) mask |= 1 << 0;
        if (s.CargoScoopDeployed) mask |= 1 << 1;
        if (s.LightsOn) mask |= 1 << 2;
        if (s.NightVision) mask |= 1 << 3;
        if (s.HardpointsDeployed) mask |= 1 << 4;
        if (s.SilentRunning) mask |= 1 << 5;
        if (s.FlightAssistOff) mask |= 1 << 6;
        if (s.SrvHandbrake) mask |= 1 << 7;
        if (s.SrvHighBeam) mask |= 1 << 8;
        if (s.SrvUsingTurretView) mask |= 1 << 9;
        if (s.AnalysisMode) mask |= 1 << 10;
        return mask;
    }

    private List<ResolvedDeckTab> GetCachedResolvedDeckTabs(AppConfig cfg, ShipState state, string language)
    {
        long rev = Volatile.Read(ref _deckConfigRevision);
        bool useCustom = cfg.UseCustomDeckLayout;
        bool hideUnassigned = cfg.HideUnassignedBindings;
        int activeMask = ComputeDeckActiveMask(state);
        int tabCount;
        lock (DeckLayoutService.DeckTabsSyncRoot)
            tabCount = cfg.DeckTabs?.Count ?? 0;

        var cached = Volatile.Read(ref _cachedResolvedDeck);
        if (cached is not null &&
            cached.Revision == rev &&
            cached.UseCustom == useCustom &&
            cached.HideUnassigned == hideUnassigned &&
            cached.ActiveMask == activeMask &&
            cached.TabCount == tabCount &&
            string.Equals(cached.Language, language, StringComparison.Ordinal))
        {
            return cached.Tabs;
        }

        var tabs = DeckLayoutService.BuildResolvedTabs(cfg, _bindingsService, state, language, hideUnassigned);
        Volatile.Write(ref _cachedResolvedDeck, new ResolvedDeckCache(rev, useCustom, hideUnassigned, language, activeMask, tabCount, tabs));
        return tabs;
    }

    private List<UnifiedFactionRow> GetCachedUnifiedFactions(ShipState state)
    {
        var cached = Volatile.Read(ref _cachedUnifiedFactions);
        string currentSystem = state.CurrentSystem ?? "";
        if (cached is not null &&
            ReferenceEquals(cached.Source, state.SystemFactions) &&
            ReferenceEquals(cached.Watchlist, state.WatchedBgsFactions) &&
            string.Equals(cached.CurrentSystem, currentSystem, StringComparison.Ordinal))
        {
            return cached.Rows;
        }

        var rows = UnifiedDataMerger.BuildUnifiedFactions(state, state.WatchedBgsFactions, includeRemoteWatchlist: true);
        Volatile.Write(ref _cachedUnifiedFactions, new UnifiedFactionsCache(state.SystemFactions, state.WatchedBgsFactions, currentSystem, rows));
        return rows;
    }

    private List<UnifiedStationRow> GetCachedUnifiedStations(ShipState state, SpanshSystemSnapshot? spanshSnapshot)
    {
        var cached = Volatile.Read(ref _cachedUnifiedStations);
        string currentSystem = state.CurrentSystem ?? "";
        string stationName = state.StationName ?? "";
        string assignedType = state.AssignedLandingStationType ?? "";
        string economy = state.Economy ?? "";
        string bodyName = state.BodyName ?? "";
        if (cached is not null &&
            ReferenceEquals(cached.Spansh, spanshSnapshot) &&
            string.Equals(cached.CurrentSystem, currentSystem, StringComparison.Ordinal) &&
            string.Equals(cached.StationName, stationName, StringComparison.Ordinal) &&
            cached.Docked == state.Docked &&
            string.Equals(cached.AssignedType, assignedType, StringComparison.Ordinal) &&
            string.Equals(cached.Economy, economy, StringComparison.Ordinal) &&
            string.Equals(cached.BodyName, bodyName, StringComparison.Ordinal) &&
            ReferenceEquals(cached.Market, state.Market) &&
            ReferenceEquals(cached.Outfitting, state.Outfitting) &&
            ReferenceEquals(cached.Shipyard, state.Shipyard))
        {
            return cached.Rows;
        }

        var rows = UnifiedDataMerger.BuildUnifiedStations(state, spanshSnapshot);
        Volatile.Write(ref _cachedUnifiedStations, new UnifiedStationsCache(
            spanshSnapshot, currentSystem, stationName, state.Docked, assignedType, economy, bodyName,
            state.Market, state.Outfitting, state.Shipyard, rows));
        return rows;
    }

    private List<UnifiedOnFootItem> GetCachedUnifiedOnFoot(ShipState state, IReadOnlyList<WishlistMaterialRow> wishlistRows)
    {
        var cached = Volatile.Read(ref _cachedUnifiedOnFoot);
        if (cached is not null &&
            ReferenceEquals(cached.Backpack, state.BackpackInventory) &&
            ReferenceEquals(cached.Locker, state.ShipLockerInventory) &&
            ReferenceEquals(cached.WishlistRows, wishlistRows))
        {
            return cached.Rows;
        }

        var missingWishlist = wishlistRows
            .Where(static r => r.Missing > 0)
            .Select(static r => r.MaterialName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var rows = UnifiedDataMerger.BuildUnifiedOnFootInventory(
            state.BackpackInventory,
            state.ShipLockerInventory,
            "all",
            missingWishlist);
        Volatile.Write(ref _cachedUnifiedOnFoot, new UnifiedOnFootCache(state.BackpackInventory, state.ShipLockerInventory, wishlistRows, rows));
        return rows;
    }

    private List<UnifiedCarrierItem> GetCachedUnifiedCarrier(ShipState state)
    {
        var cached = Volatile.Read(ref _cachedUnifiedCarrier);
        if (cached is not null &&
            ReferenceEquals(cached.Cargo, state.CarrierCargo) &&
            ReferenceEquals(cached.Orders, state.CarrierMarketOrders))
        {
            return cached.Rows;
        }

        var rows = UnifiedDataMerger.BuildUnifiedCarrierInventory(state.CarrierCargo, state.CarrierMarketOrders);
        Volatile.Write(ref _cachedUnifiedCarrier, new UnifiedCarrierCache(state.CarrierCargo, state.CarrierMarketOrders, rows));
        return rows;
    }

    private object BuildFullPayload()
    {
        var cfg = _configService.Current;
        string language = cfg.InterfaceLanguage;
        var lang = GetCachedLanguageBundle(language);
        var rawState = _fileWatcher.State;
        var privacy = _streamerPrivacy;
        var (privacySettings, privacyActiveWeb, privacyHideLocationWeb, privacyHideCarrierWeb, privacyHideTargetsWeb, privacyHideCreditsWeb, _) = GetWebPrivacyFlags();
        var state = privacy is not null ? privacy.CreateSanitizedSnapshot(rawState, privacySettings, "web") : rawState;
        var bulkSalesTax = BulkSalesTaxEvaluator.Evaluate(rawState, hideSensitiveLocation: privacyHideLocationWeb);
        long deckRev = Volatile.Read(ref _deckConfigRevision);
        string[] blueprints = SnapshotBlueprints(cfg.EngineeringWishlistBlueprints, deckRev);
        var wishlistRows = GetCachedEngineeringWishlist(blueprints, state);
        SurfaceBookmarkItem[] surfaceBookmarksSnapshot = privacyHideLocationWeb
            ? Array.Empty<SurfaceBookmarkItem>()
            : SnapshotSurfaceBookmarks(cfg.SurfaceBookmarks, deckRev);
        var radio = CockpitRadio;
        var radioStatus = radio?.GetStatus();
        string? radioNow = radioStatus is { IsPlaying: true } ? radioStatus.StationName : null;
        var resolvedDeckTabs = GetCachedResolvedDeckTabs(cfg, state, language);
        string autoContextDeckTabId = cfg.AutoContextDeck
            ? (DeckLayoutService.ResolveAutoContextTabId(resolvedDeckTabs, state) ?? "")
            : "";
        var spanshState = _spanshSystemDataService.State;
        var recentIssues = AppDiagnosticsLogger.GetRecentIssuesSnapshot();
        var diagnosticIssues = recentIssues.Count == 0
            ? Array.Empty<object>()
            : recentIssues.Select(i => (object)new
            {
                i.TimestampUtc,
                i.Level,
                i.Category,
                Message = privacyActiveWeb ? StreamerPrivacyService.RedactFreeText(i.Message, rawState, privacySettings, "web") : i.Message,
                Details = privacyActiveWeb ? StreamerPrivacyService.RedactFreeText(i.Details, rawState, privacySettings, "web") : i.Details,
                i.Occurrences
            }).ToArray();

        object desktopDashboardLayoutSnapshot;
        lock (ConfigService.StateSyncRoot)
        {
            desktopDashboardLayoutSnapshot = new
            {
                preset = cfg.DashboardLayoutPreset ?? "default",
                order = cfg.DashboardCardOrder?.ToArray() ?? Array.Empty<string>(),
                hidden = cfg.DashboardHiddenCards?.ToArray() ?? Array.Empty<string>(),
                wide = cfg.DashboardWideCards?.ToArray()
            };
        }

        return new
        {
            state,
            headerModules = HeaderTelemetry.Present(state, cfg, language, radioNow),
            deckTranslations = lang.DeckTranslations,
            hideNavigationMenuText = cfg.HideNavigationMenuText,
            navigationMenuPosition = cfg.NavigationMenuPosition,
            missionExpiryWarningHours = cfg.MissionExpiryWarningHours,
            missionExpiryCriticalHours = cfg.MissionExpiryCriticalHours,
            sectionLanguage = language,
            sectionTranslations = lang.SectionTranslations,
            navigationTranslations = lang.NavigationTranslations,
            dashboardTranslations = lang.DashboardTranslations,
            coreAlertTranslations = lang.CoreAlertTranslations,
            tableHeaders = lang.TableHeaders,
            materialTranslations = lang.MaterialTranslations,
            flightTranslations = lang.FlightTranslations,
            onFootStatus = FlightTranslations.OnFootStatus(state, language),
            operationsTranslations = lang.OperationsTranslations,
            explorationTranslations = lang.ExplorationTranslations,
            inputTranslations = lang.InputTranslations,
            operationsView = BuildOperationsView(state, language),
            spanshView = privacyHideLocationWeb
                ? SpanshTranslations.Present(new SpanshSystemDataState(SpanshSystemDataStatus.WaitingForSystem, null, false), language)
                : GetSpanshView(language),
            spanshEnabled = cfg.EnableSpanshSystemData,
            unifiedFactions = GetCachedUnifiedFactions(state),
            unifiedStations = GetCachedUnifiedStations(state, privacyHideLocationWeb ? null : spanshState.Snapshot),
            unifiedOnFoot = GetCachedUnifiedOnFoot(state, wishlistRows),
            unifiedCarrierInventory = GetCachedUnifiedCarrier(state),
            enabledIntegrations = new
            {
                frontierCapi = cfg.EnableFrontierCapi,
                eddn = cfg.EnableEddnUpload,
                edsm = cfg.EnableEdsmSync,
                inara = cfg.EnableInaraSync,
                spansh = cfg.EnableSpanshSystemData,
                spanshFactionsDump = cfg.EnableSpanshFactionsDump,
                eliteBgsWatchlist = cfg.EnableEliteBgsWatchlist,
                ardentMarketApi = cfg.EnableArdentMarketApi,
                edastroDssa = cfg.EnableEdastroDssa,
                galpedia = cfg.EnableGalpedia,
                canonnUpload = cfg.EnableCanonnUpload,
                discord = cfg.EnableDiscord
            },
            serviceHealth = ExternalServiceHealthEvaluator.Build(
                cfg,
                state,
                privacyHideLocationWeb ? null : _spanshSystemDataService,
                _communitySync,
                frontierCapi: _frontierCapi,
                eliteBgs: _eliteBgsWatchlist,
                ardent: _ardentMarket,
                edastroCanonn: _edastroCanonn,
                discord: _discord,
                galpedia: privacyHideLocationWeb ? null : Galpedia,
                language: language),
            statusBarText = !string.IsNullOrWhiteSpace(_statusBarMessage)
                ? (privacyActiveWeb ? StreamerPrivacyService.RedactFreeText(_statusBarMessage, rawState, privacySettings, "web") : _statusBarMessage)
                : lang.ReadyStatusText,
            diagnosticIssues,
            inaraSystemUrl = !privacyHideLocationWeb && cfg.EnableInaraSync && !string.IsNullOrWhiteSpace(state.CurrentSystem) && state.CurrentSystem != "---"
                ? CommunitySyncService.BuildInaraDeepLink("system", state.CurrentSystem)
                : "",
            surfaceBookmarks = surfaceBookmarksSnapshot,
            miningTargets = cfg.MiningTargetMinerals ?? "",
            miningMinPercent = cfg.MiningMinPercent,
            miningTargetCores = cfg.MiningTargetCores ?? "",
            prospectorEval = state.LastProspectedAsteroid is null ? null : MiningProspectorEvaluator.Evaluate(state.LastProspectedAsteroid, cfg),
            autoContextDeck = cfg.AutoContextDeck,
            autoContextDeckTabId,
            deckTabs = resolvedDeckTabs,
            radioStatus,
            radioStations = radio?.GetAllStations(),
            radioPresets = radio?.GetPresetStations(),
            radioOptions = new
            {
                autoDuck = cfg.RadioAutoDuckEnabled,
                squelch = cfg.RadioSquelchEnabled,
                combatDuck = cfg.RadioCombatDuckEnabled,
                witchspaceStatic = cfg.RadioWitchspaceStaticEnabled
            },
            audioMixer = new
            {
                masterVolume = cfg.AudioMasterVolumePercent,
                masterMuted = cfg.AudioMasterMuted,
                voiceVolume = cfg.AudioVoiceVolumePercent,
                voiceMuted = cfg.AudioVoiceMuted,
                alertsVolume = cfg.AlertSoundVolumePercent,
                alertsMuted = cfg.AudioAlertsMuted,
                radioVolume = cfg.RadioVolumePercent,
                radioMuted = cfg.AudioRadioMuted,
                voiceDspMode = AudioPlaybackHelper.NormalizeVoiceDspMode(cfg.AudioVoiceDspMode),
                rogerBeep = cfg.AudioRogerBeepEnabled,
                deckClick = cfg.AudioDeckClickEnabled
            },
            engineeringCatalog = StaticEngineeringCatalog,
            carrierView = GetCarrierView(state.Carrier, language),
            languageSettings = lang.LanguageSettings,
            detailPopup = lang.DetailPopup,
            uiTranslations = lang.UiTranslations,
            aiCopilotEnabled = cfg.EnableAiCopilot,
            aiHandsFreeActive = IsDesktopAiHandsFreeActive,
            aiAutoDisableWhenNoMic = cfg.AiAutoDisableWhenNoMic,
            aiRequireWakeWord = cfg.AiRequireWakeWord,
            aiWakeWord = string.IsNullOrWhiteSpace(cfg.AiWakeWord) ? "COVAS" : cfg.AiWakeWord.Trim(),
            aiWakeWordFollowUpEnabled = cfg.AiWakeWordFollowUpEnabled,
            aiWakeWordFollowUpSeconds = Math.Clamp(cfg.AiWakeWordFollowUpSeconds, 5, 60),
            pendingAiProposals = _aiCopilot.GetPendingConfigProposals(),
            presetName = _bindingsService.UsingDefaultBindings ? lang.DefaultProfileLabel : _bindingsService.ActivePresetName,
            alerts = MaskAlertsForWeb(_alertService.Alerts, rawState, privacySettings, privacyActiveWeb),
            activeAlerts = MaskAlertsForWeb(_alertService.ActiveAlerts, rawState, privacySettings, privacyActiveWeb),
            alertToastDurationSeconds = Math.Clamp(cfg.AlertToastDurationSeconds, 3, 15),
            bannerAlertIds = SnapshotBannerAlertIds(cfg.AlertPreferences, deckRev),
            galaxyStatus = _galaxyStatus.Current,
            landingPad = state.AssignedLandingPad is int pad && pad > 0
                ? BuildLandingPadWebView(pad, state.AssignedLandingStation, state.AssignedLandingStationType, state.CurrentSystem, language)
                : null,
            systemMap = GetCachedSystemMap(state.ExplorationBodies, state.CurrentSystem),
            exobiologyGuide = ResolveExobiologyGuideWebView(state),
            ravenColonial = new
            {
                enabled = cfg.EnableRavenColonial,
                buildId = privacyHideLocationWeb ? "" : (cfg.RavenColonialBuildId ?? ""),
                status = privacyActiveWeb
                    ? StreamerPrivacyService.RedactFreeText(_ravenColonial?.LastStatus ?? "", rawState, privacySettings, "web")
                    : (_ravenColonial?.LastStatus ?? "")
            },
            tacticalEncounters = _tacticalEncounters is null ? null : new
            {
                count = _tacticalEncounters.Count,
                activeLookup = string.IsNullOrWhiteSpace(rawState.CurrentTarget?.PilotName)
                    ? null
                    : _tacticalEncounters.Lookup(rawState.CurrentTarget.PilotName, privacyHideLocationWeb, privacyHideTargetsWeb),
                recent = _tacticalEncounters.GetRecent(20, privacyHideLocationWeb, privacyHideTargetsWeb)
            },
            sessionLedger = _sessionLedger?.GetSnapshot(privacyHideCreditsWeb),
            flightRecorder = _flightRecorder?.GetStatus() is { } recStatus
                ? MaskFlightRecorder(recStatus, rawState, privacySettings, privacyHideLocationWeb)
                : null,
            powerplayTactical = _powerplayTactical?.GetSnapshot(privacyHideLocationWeb),
            shipAutonomy = _shipAutonomy?.Current,
            rebuyAudit = _rebuyAudit?.GetSnapshot(privacyHideCreditsWeb),
            emergencyRescue = EmergencyRescueService.BuildSnapshot(state, _canopyBreach?.GetSnapshot(privacyHideLocationWeb)),
            canopyBreach = _canopyBreach?.GetSnapshot(privacyHideLocationWeb) ?? CanopyBreachSnapshot.Empty,
            groundCz = _groundCz?.GetSnapshot(privacyHideLocationWeb, privacyHideCreditsWeb) ?? GroundConflictZoneSnapshot.Empty,
            flightChecklist = MaskFlightChecklist(_flightChecklist?.Current ?? FlightChecklistSnapshot.Empty, privacyHideCreditsWeb),
            systemHealth = _systemHealth?.Current ?? ProcessNetworkHealthSnapshot.Empty,
            planetaryNav = privacyHideLocationWeb ? PlanetaryNavigationSnapshot.Empty : (_planetaryNav?.Current ?? PlanetaryNavigationSnapshot.Empty),
            routeFeeder = privacyHideLocationWeb ? RouteFeederSnapshot.Empty : (_routeFeeder?.Current ?? RouteFeederSnapshot.Empty),
            carrierUpkeep = _carrierAnalytics?.GetUpkeepForecast(privacyHideCreditsWeb, privacyHideCarrierWeb) ?? CarrierUpkeepForecastSnapshot.Empty,
            carrierMarketMonitor = privacyHideCarrierWeb
                ? CarrierMarketMonitorSnapshot.Empty
                : (_carrierAnalytics?.GetMarketMonitor(privacyHideLocationWeb, privacyHideCreditsWeb) ?? CarrierMarketMonitorSnapshot.Empty),
            antiXeno = MaskAntiXeno(_antiXenoTactical?.CurrentSnapshot ?? AntiXenoTacticalSnapshot.Empty, privacyHideCreditsWeb),
            smugglingProtocol = _smugglingAndRareGoods?.GetSmugglingSnapshot(privacyHideLocationWeb) ?? SmugglingProtocolSnapshot.Empty,
            rareGoods = _smugglingAndRareGoods?.GetRareGoodsSnapshot(privacyHideLocationWeb) ?? RareGoodsSnapshot.Empty,
            commanderProfiles = MaskCommanderProfiles(_commanderProfiles?.CurrentSnapshot ?? MultiCommanderSnapshot.Empty, privacyHideLocationWeb, privacyHideTargetsWeb),
            fieldNotes = (privacyHideLocationWeb || privacyHideTargetsWeb) ? FieldNotesSnapshot.Empty : (_fieldNotes?.CurrentSnapshot ?? FieldNotesSnapshot.Empty),
            galnetPlayer = _galnetPlayer?.CurrentSnapshot ?? GalnetPlayerSnapshot.Empty,
            cockpitSoundboard = _cockpitSoundboard?.CurrentSnapshot ?? SoundboardSnapshot.Empty,
            outfittingCompare = _outfittingComparator?.GetSnapshot(privacyHideLocationWeb),
            colorAccessibilityPalette = _configService.ResolveActiveColorPalette(),
            nightMode = NightModeEvaluator.Evaluate(cfg),
            desktopDashboardLayout = desktopDashboardLayoutSnapshot,
            headTracking = _headTracking?.CurrentState,
            missionBoardScan = (privacyHideLocationWeb || privacyHideCreditsWeb) ? null : _specializedVision?.LastMissionScan,
            pioneerFinds = _specializedVision is null || privacyHideLocationWeb || privacyHideCreditsWeb ? null : new
            {
                lastScan = _specializedVision.LastPioneerScan,
                items = _specializedVision.SavedPioneerFinds
            },
            bgsWatchlistDeltas = new
            {
                items = privacyHideLocationWeb ? new List<EliteBgsFactionWatchItem>() : state.WatchedBgsFactions,
                recentChanges = privacyHideLocationWeb ? Array.Empty<BgsWatchChangeEvent>() : (_eliteBgsWatchlist?.RecentChanges ?? Array.Empty<BgsWatchChangeEvent>())
            },
            wingSync = _wingSync?.GetSnapshot(privacyHideLocationWeb, privacyHideTargetsWeb),
            pluginWidgets = _declarativePlugins?.GetRenderedWidgets(state),
            activeSpanshRoute = privacyHideLocationWeb ? Array.Empty<SpanshRouteWaypoint>() : Volatile.Read(ref _activeSpanshRoute),
            boxelInfo = privacyHideLocationWeb ? null : BuildBoxelWebView(state),
            loadoutLinks = (privacyHideTargetsWeb || privacyHideCreditsWeb) ? null : GetCachedLoadoutLinks(state.LastLoadoutJson),
            engineeringWishlist = wishlistRows,
            galnetArticles = GetCachedGalnetArticles(),
            galpedia = Galpedia is null || privacyHideLocationWeb ? null : new
            {
                isLoading = Galpedia.IsLoading,
                entry = Galpedia.CurrentEntry
            },
            bulkSalesTax,
            storedModulesAnalysis = StoredModulesOptimizerService.Analyze(state, hideSensitiveLocation: privacyHideLocationWeb || privacyHideCarrierWeb),
            shipIntegrity = _shipIntegrity?.Current ?? ShipIntegritySnapshot.Empty,
            passengerAdvisor = PassengerAdvisorService.Evaluate(state),
            asteroidRespawns = BuildWebAsteroidRespawnsSnapshot(rawState, privacy, privacyHideLocationWeb, language),
            astrophotography = BuildWebAstrophotographySnapshot(rawState, privacy, privacyHideLocationWeb, language),
            commsHub = _commsHub?.GetSnapshot(privacyHideTargetsWeb, rawState, maskBody: privacyHideLocationWeb || privacyHideCarrierWeb) ?? CommsHubSnapshot.Empty,
            synthesisAdvisor = SynthesisAdvisorService.Evaluate(rawState, language),
            notorietyTracker = _notorietyTracker?.GetSnapshot(language) ?? NotorietySnapshot.Empty,
            slfCrew = _slfCrewTracker?.GetSnapshot(language, privacyHideCreditsWeb) ?? SlfCrewSnapshot.Empty,
            combatPostMortem = _combatPostMortem?.GetSnapshot(privacyHideLocationWeb, language, privacyHideTargetsWeb, privacyHideCreditsWeb) ?? CombatPostMortemSnapshot.Empty,
            buckyballTimer = _buckyballTimer?.GetSnapshot(privacyHideLocationWeb, language) ?? BuckyballTimerSnapshot.Empty,
            unlockRoadmap = UnlockRoadmapService.Evaluate(state, language),
            afkGuardian = _afkGuardian?.GetSnapshot(language) ?? AfkGuardianSnapshot.Empty,
            jumpSandbox = ShipAutonomyService.BuildJumpSandboxTelemetry(rawState),
            stationQuickFlip = StationQuickFlipEvaluator.Evaluate(state, language, privacyHideLocationWeb),
            padSizeGuard = PadSizeGuardEvaluator.Evaluate(rawState, language, spanshState.Snapshot, privacyHideLocationWeb),
            cadetTutor = _cadetTutor?.GetSnapshot(language) ?? CadetTutorSnapshot.Empty,
            cqcTracker = _cqcTracker?.GetSnapshot(language, privacyHideCreditsWeb) ?? CqcTrackerSnapshot.Empty,
            codexTracker = _codexTracker?.GetSnapshot(privacyHideLocationWeb, language) ?? CodexTrackerSnapshot.Empty,
            loreRadar = _loreRadar?.GetSnapshot(privacyHideLocationWeb, language) ?? LoreRadarSnapshot.Empty,
            hasLatestDiscoveryCard = ScreenshotManager?.HasLatestDiscoveryCard == true &&
                                     (!privacyActiveWeb || !(privacyHideLocationWeb || privacyHideTargetsWeb) || ScreenshotManager.LastDiscoveryCardHiddenSensitive),
            streamerPrivacy = new
            {
                enabled = privacySettings.Enabled,
                scope = privacySettings.Scope,
                hideLocation = privacySettings.HideLocation,
                hideCarrier = privacySettings.HideCarrier,
                hideTargetsAndCmdr = privacySettings.HideTargetsAndCmdr,
                hideCredits = privacySettings.HideCredits,
                redactAlertsAndTts = privacySettings.RedactAlertsAndTts,
                activeForWeb = privacyActiveWeb
            },
            aiMetrics = new
            {
                zeroTokenResponses = _aiCopilot.ZeroTokenResponses,
                llmTurns = _aiCopilot.LlmTurns
            },
            activeCovasProfile = _aiCopilot.GetActiveCovasProfile(),
            bindings = GetCachedBindingsProjection(deckRev),
            voiceMacros = SnapshotVoiceMacros(cfg.AiVoiceMacros, deckRev),
            isMacroRunning = _inputSimulator.IsMacroRunning,
            screenshotManager = new
            {
                enabled = cfg.EnableScreenshotManager,
                format = cfg.ScreenshotFormat,
                recent = (privacyHideLocationWeb || privacyHideTargetsWeb)
                    ? Array.Empty<ProcessedScreenshotItem>()
                    : (ScreenshotManager?.GetRecentScreenshots().Take(10).ToArray() ?? Array.Empty<ProcessedScreenshotItem>())
            },
            logbookEntries = (privacyHideLocationWeb || privacyHideTargetsWeb || privacyHideCreditsWeb)
                ? Array.Empty<CommanderLogbookEntry>()
                : (CommanderLogbook?.GetEntries().Take(15).ToArray() ?? Array.Empty<CommanderLogbookEntry>()),
            appVersion = HttpClientHeaderDefaults.ProductVersion
        };
    }

    private object[] GetCachedBindingsProjection(long deckRevision)
    {
        var source = _bindingsService.Bindings;
        var cached = Volatile.Read(ref _cachedBindingsProjection);
        if (cached is not null && cached.Revision == deckRevision && ReferenceEquals(cached.Source, source))
            return cached.Items;

        object[] items = source.Count == 0
            ? Array.Empty<object>()
            : source.Select(static b => (object)new { b.ActionId, b.DisplayName }).ToArray();
        Volatile.Write(ref _cachedBindingsProjection, new BindingsProjectionCache(source, deckRevision, items));
        return items;
    }

    private VoiceMacroDefinition[] SnapshotVoiceMacros(List<VoiceMacroDefinition>? macros, long deckRevision)
    {
        if (macros is null)
            return Array.Empty<VoiceMacroDefinition>();
        lock (ConfigService.StateSyncRoot)
        {
            int count = macros.Count;
            if (count == 0)
                return Array.Empty<VoiceMacroDefinition>();
            var cached = Volatile.Read(ref _cachedVoiceMacros);
            if (cached is not null && cached.Revision == deckRevision && cached.Count == count)
                return cached.Macros;

            var snapshot = macros.Where(static m => m is not null).Select(static m => new VoiceMacroDefinition
            {
                TriggerPhrase = m.TriggerPhrase ?? "",
                Steps = m.Steps ?? "",
                SpokenConfirmation = m.SpokenConfirmation ?? ""
            }).ToArray();
            Volatile.Write(ref _cachedVoiceMacros, new VoiceMacrosCache(deckRevision, count, snapshot));
            return snapshot;
        }
    }

    private string[] SnapshotBlueprints(List<string>? source, long deckRevision)
    {
        if (source is null)
            return Array.Empty<string>();
        lock (ConfigService.StateSyncRoot)
        {
            int count = source.Count;
            if (count == 0)
                return Array.Empty<string>();
            var cached = Volatile.Read(ref _cachedBlueprints);
            if (cached is not null && cached.Revision == deckRevision && cached.Count == count)
                return cached.Items;

            string[] items = source.ToArray();
            Volatile.Write(ref _cachedBlueprints, new BlueprintsCache(deckRevision, count, items));
            return items;
        }
    }

    private SurfaceBookmarkItem[] SnapshotSurfaceBookmarks(List<SurfaceBookmarkItem>? source, long deckRevision)
    {
        if (source is null)
            return Array.Empty<SurfaceBookmarkItem>();
        lock (ConfigService.StateSyncRoot)
        {
            int count = source.Count;
            if (count == 0)
                return Array.Empty<SurfaceBookmarkItem>();
            var cached = Volatile.Read(ref _cachedSurfaceBookmarks);
            if (cached is not null && cached.Revision == deckRevision && cached.Count == count)
                return cached.Items;

            SurfaceBookmarkItem[] items = source.ToArray();
            Volatile.Write(ref _cachedSurfaceBookmarks, new SurfaceBookmarksCache(deckRevision, count, items));
            return items;
        }
    }

    private string[] SnapshotBannerAlertIds(Dictionary<string, AlertChannelPreferences>? preferences, long deckRevision)
    {
        if (preferences is null)
            return Array.Empty<string>();
        lock (ConfigService.StateSyncRoot)
        {
            int count = preferences.Count;
            if (count == 0)
                return Array.Empty<string>();
            var cached = Volatile.Read(ref _cachedBannerAlertIds);
            if (cached is not null && cached.Revision == deckRevision && cached.Count == count)
                return cached.Ids;

            var ids = preferences
                .Where(static kv => kv.Value is not null &&
                                    kv.Value.VisualEnabled &&
                                    string.Equals(AlertChannelPreferences.NormalizeVisualStyle(kv.Value.VisualStyle), "banner", StringComparison.Ordinal))
                .Select(static kv => kv.Key)
                .ToArray();
            Volatile.Write(ref _cachedBannerAlertIds, new BannerAlertIdsCache(deckRevision, count, ids));
            return ids;
        }
    }

    private object[] GetCachedGalnetArticles()
    {
        var source = _galnetService.Articles;
        var cached = Volatile.Read(ref _cachedGalnetArticles);
        if (cached is not null && ReferenceEquals(cached.Source, source))
            return cached.Views;

        var views = source.Take(15).Select(static a => (object)new
        {
            a.Title,
            Date = a.DateDisplay,
            a.Body
        }).ToArray();
        Volatile.Write(ref _cachedGalnetArticles, new GalnetArticlesCache(source, views));
        return views;
    }

    private static object BuildLandingPadWebView(int pad, string station, string stationType, string currentSystem, string language)
    {
        var info = LandingPadLocatorService.Resolve(pad, stationType);
        return new
        {
            padNumber = pad,
            station = string.IsNullOrWhiteSpace(station) ? currentSystem : station,
            guidance = info.FormatGuidance(language),
            bayIndicator = info.BuildBayIndicator()
        };
    }

    private static object? BuildSystemMapWebView(IReadOnlyList<ExplorationBodyItem> bodies, string currentSystem)
    {
        if (bodies is null || bodies.Count == 0)
            return null;

        var layout = SystemMapLayoutBuilder.Build(bodies, currentSystem);
        return new
        {
            width = layout.CanvasWidth,
            height = layout.CanvasHeight,
            spineLines = layout.SafeSpineLines.Select(static s => new
            {
                x1 = s.X1,
                y1 = s.Y1,
                x2 = s.X2,
                y2 = s.Y2
            }).ToArray(),
            brackets = layout.Brackets.Select(static b => new
            {
                x1 = b.X1,
                x2 = b.X2,
                topY = b.TopY,
                anchorY1 = b.AnchorY1,
                anchorY2 = b.AnchorY2
            }).ToArray(),
            moonBrackets = layout.SafeMoonBrackets.Select(static mb => new
            {
                leftX = mb.LeftX,
                anchorX1 = mb.AnchorX1,
                y1 = mb.Y1,
                anchorX2 = mb.AnchorX2,
                y2 = mb.Y2
            }).ToArray(),
            nodes = layout.Nodes.Select(static n => new
            {
                x = n.X,
                y = n.Y,
                radiusPx = n.RadiusPx,
                fillHex = n.FillHex,
                strokeHex = n.StrokeHex,
                atmosphereHaloHex = n.AtmosphereHaloHex,
                isEarthLike = n.IsEarthLike,
                isStar = n.IsStar,
                isRootStar = n.IsRootStar,
                isBarycentre = n.IsBarycentre,
                isAsteroidBelt = n.IsAsteroidBelt,
                stationCount = n.StationCount,
                stationsSummary = n.StationsSummary,
                hasRings = n.HasRings,
                hasBioHalo = n.HasBioHalo,
                isHighGravity = n.IsHighGravity,
                isLandable = n.IsLandable,
                isSpanshOnly = n.IsSpanshOnly,
                isTerraformable = n.IsTerraformable,
                hasGeoSignals = n.HasGeoSignals,
                isPristineRing = n.IsPristineRing,
                isFirstDiscoveryCandidate = n.IsFirstDiscoveryCandidate,
                semiMajorAxisMeters = n.SemiMajorAxisMeters,
                eccentricity = n.Eccentricity,
                orbitalPeriodSeconds = n.OrbitalPeriodSeconds,
                periapsisDeg = n.PeriapsisDeg,
                shortLabel = n.ShortLabel,
                starType = n.Body.StarType,
                parentIndex = n.ParentIndex,
                starBandIndex = n.StarBandIndex,
                indentLevel = n.IndentLevel,
                bodyName = n.Body.BodyName,
                bodyType = n.Body.BodyType,
                distanceLs = n.Body.DistanceFromArrivalLs,
                gravityG = n.Body.SurfaceGravity.HasValue ? Math.Round(n.Body.SurfaceGravity.Value / 9.80665, 2) : (double?)null,
                bioSignals = n.Body.BiologicalSignalCount,
                geoSignals = n.Body.GeologicalSignalCount,
                estimatedValue = n.Body.EstimatedCredits ?? 0,
                dataSource = n.Body.DataSource
            }).ToArray()
        };
    }

    private static object? ResolveExobiologyGuideWebView(ShipState state)
    {
        string? target = !string.IsNullOrWhiteSpace(state.ExobiologyTracker?.Species)
            ? state.ExobiologyTracker.Species
            : state.ExobiologyTracker?.Genus;
        if (string.IsNullOrWhiteSpace(target))
        {
            var bioBody = state.ExplorationBodies.FirstOrDefault(static b => b.BiologicalSignalCount > 0 && b.Genuses.Count > 0);
            target = bioBody?.Genuses.FirstOrDefault() ?? bioBody?.PredictedExobiology;
        }
        var guide = ExobiologyVisualGuideCatalog.Resolve(target);
        if (guide is null)
            return null;
        return new
        {
            genus = guide.DisplayName,
            minDistanceMeters = guide.MinDistanceMeters,
            terrainKey = guide.TerrainKey,
            tipKey = guide.SearchTipKey,
            svgPath = guide.SvgPathData,
            referenceUrl = guide.ReferenceUrl
        };
    }

    private object? BuildBoxelWebView(ShipState state)
    {
        string currentSystem = state.CurrentSystem ?? "";
        bool heliumRich = state.CurrentBoxelHeliumRich;
        int recentCount = state.RecentVisitedSystems.Count;
        var cached = Volatile.Read(ref _cachedBoxelView);
        if (cached is not null &&
            string.Equals(cached.System, currentSystem, StringComparison.OrdinalIgnoreCase) &&
            cached.HeliumRich == heliumRich &&
            cached.RecentCount == recentCount)
        {
            return cached.View;
        }

        if (!BoxelSurveyService.TryParseProceduralSystem(currentSystem, out var info) || info is null)
        {
            Volatile.Write(ref _cachedBoxelView, new BoxelViewCache(currentSystem, heliumRich, recentCount, null));
            return null;
        }

        // Compute an immediate in-memory preview first and refresh full journal history asynchronously
        // so WebSocket state broadcasts never perform synchronous disk scans.
        var (quickCandidates, quickNext) = BoxelSurveyService.BuildCandidates(info, System.Collections.Frozen.FrozenSet<string>.Empty, count: 12);
        object immediateView = BuildBoxelViewModel(info, heliumRich, 0, quickCandidates, quickNext);

        if (Interlocked.CompareExchange(ref _boxelScanInFlight, 1, 0) == 0)
        {
            Volatile.Write(ref _pendingBoxelSystem, currentSystem);
            string journalFolder = _configService.Current.JournalFolderPath;
            _ = Task.Run(() => RunBoxelScanLoop(journalFolder, currentSystem, info, heliumRich, recentCount));
        }
        else
        {
            Volatile.Write(ref _pendingBoxelSystem, currentSystem);
        }

        return cached is not null && string.Equals(cached.System, currentSystem, StringComparison.OrdinalIgnoreCase)
            ? cached.View
            : immediateView;
    }

    private void RunBoxelScanLoop(
        string journalFolder,
        string initialSystem,
        BoxelInfo initialInfo,
        bool heliumRich,
        int recentCount)
    {
        string targetSystem = initialSystem;
        BoxelInfo targetInfo = initialInfo;
        while (true)
        {
            try
            {
                var currentState = _fileWatcher.State;
                bool currentHeliumRich = currentState.CurrentBoxelHeliumRich;
                int currentRecentCount = currentState.RecentVisitedSystems.Count;
                var visited = BoxelSurveyService.CollectVisitedSystemsInBoxel(journalFolder, targetInfo.BoxelPrefix, currentState);
                var (candidates, next) = BoxelSurveyService.BuildCandidates(targetInfo, visited, count: 12);
                object fullView = BuildBoxelViewModel(targetInfo, currentHeliumRich, visited.Count, candidates, next);
                Volatile.Write(ref _cachedBoxelView, new BoxelViewCache(targetSystem, currentHeliumRich, currentRecentCount, fullView));
                if (Volatile.Read(ref _disposed) == 0 && IsRunning && !_sockets.IsEmpty)
                    OnBroadcastRequested();
            }
            catch { }

            string pending = Volatile.Read(ref _pendingBoxelSystem);
            if (!string.Equals(pending, targetSystem, StringComparison.OrdinalIgnoreCase) &&
                Volatile.Read(ref _disposed) == 0 &&
                BoxelSurveyService.TryParseProceduralSystem(pending, out var nextInfo) &&
                nextInfo is not null)
            {
                targetSystem = pending;
                targetInfo = nextInfo;
                continue;
            }
            Interlocked.Exchange(ref _boxelScanInFlight, 0);
            string recheck = Volatile.Read(ref _pendingBoxelSystem);
            if (!string.Equals(recheck, targetSystem, StringComparison.OrdinalIgnoreCase) &&
                Volatile.Read(ref _disposed) == 0 &&
                BoxelSurveyService.TryParseProceduralSystem(recheck, out var recheckInfo) &&
                recheckInfo is not null &&
                Interlocked.CompareExchange(ref _boxelScanInFlight, 1, 0) == 0)
            {
                targetSystem = recheck;
                targetInfo = recheckInfo;
                continue;
            }
            break;
        }
    }

    private static object BuildBoxelViewModel(
        BoxelInfo info,
        bool heliumRich,
        int visitedCount,
        IReadOnlyList<BoxelCandidateItem> candidates,
        string? nextCandidate) =>
        new
        {
            sectorName = info.SectorName,
            boxelPrefix = info.BoxelPrefix,
            massCode = info.MassCode.ToString().ToUpperInvariant(),
            cubeSizeLy = info.CubeSizeLy,
            currentIndex = info.CurrentIndex,
            expectedProfileKey = info.ExpectedProfileKey,
            heliumRich,
            visitedCount,
            nextCandidate,
            candidates = candidates.Select(static c => new
            {
                systemName = c.SystemName,
                index = c.Index,
                isCurrent = c.IsCurrent,
                visitedLocally = c.VisitedLocally,
                knownExternally = c.KnownExternally,
                statusBadge = c.StatusBadge
            }).ToArray()
        };

    private object BuildOperationsView(ShipState state, string language)
    {

        var marketFlagsCache = Volatile.Read(ref _cachedMarketFlags);
        if (marketFlagsCache is null ||
            !ReferenceEquals(marketFlagsCache.Source, state.Market.Items) ||
            !string.Equals(marketFlagsCache.Language, language, StringComparison.Ordinal))
        {
            marketFlagsCache = new MarketFlagsCache(state.Market.Items, language,
                state.Market.Items.Select(item => OperationsTranslations.MarketFlags(item, language)).ToArray());
            Volatile.Write(ref _cachedMarketFlags, marketFlagsCache);
        }

        var explorationCache = Volatile.Read(ref _cachedExplorationBodies);
        if (explorationCache is null ||
            !ReferenceEquals(explorationCache.Source, state.ExplorationBodies) ||
            !string.Equals(explorationCache.Language, language, StringComparison.Ordinal))
        {
            explorationCache = new ExplorationBodiesCache(state.ExplorationBodies, language,
                state.ExplorationBodies.Select(body => ExplorationTranslations.Present(body, language)).ToArray());
            Volatile.Write(ref _cachedExplorationBodies, explorationCache);
        }

        var profileCache = Volatile.Read(ref _cachedProfile);
        if (profileCache is null ||
            !ReferenceEquals(profileCache.Source, state.CommanderProfile) ||
            !string.Equals(profileCache.Language, language, StringComparison.Ordinal))
        {
            profileCache = new ProfileCache(state.CommanderProfile, language,
                state.CommanderProfile.Select(item => ProfileTranslations.Present(item, language)).ToArray());
            Volatile.Write(ref _cachedProfile, profileCache);
        }

        var journalCache = Volatile.Read(ref _cachedJournalEvents);
        if (journalCache is null ||
            !ReferenceEquals(journalCache.Source, state.RecentEvents) ||
            !string.Equals(journalCache.Language, language, StringComparison.Ordinal))
        {
            journalCache = new JournalEventsCache(state.RecentEvents, language,
                state.RecentEvents.Select(entry => JournalTranslations.Present(entry, language)).ToArray());
            Volatile.Write(ref _cachedJournalEvents, journalCache);
        }

        var cargoCache = Volatile.Read(ref _cachedCargoStates);
        if (cargoCache is null ||
            !ReferenceEquals(cargoCache.Source, state.CargoInventory) ||
            !string.Equals(cargoCache.Language, language, StringComparison.Ordinal))
        {
            cargoCache = new CargoStatesCache(state.CargoInventory, language,
                state.CargoInventory.Select(item => OperationsTranslations.CargoState(item, language)).ToArray());
            Volatile.Write(ref _cachedCargoStates, cargoCache);
        }

        long currentMinute = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
        var missionsCache = Volatile.Read(ref _cachedMissionsView);
        if (missionsCache is null ||
            !ReferenceEquals(missionsCache.Source, state.ActiveMissions) ||
            !string.Equals(missionsCache.Language, language, StringComparison.Ordinal) ||
            (state.ActiveMissions.Count > 0 && missionsCache.MinuteEpoch != currentMinute))
        {
            missionsCache = new MissionsViewCache(state.ActiveMissions, language, currentMinute,
                state.ActiveMissions.Select(item => (object)new
                {
                    name = OperationsTranslations.MissionName(item, language),
                    expiry = OperationsTranslations.Expiry(item.Expiry, language),
                    remaining = OperationsTranslations.Remaining(item.Expiry, language)
                }).ToArray());
            Volatile.Write(ref _cachedMissionsView, missionsCache);
        }

        var passengersCache = Volatile.Read(ref _cachedPassengersView);
        if (passengersCache is null ||
            !ReferenceEquals(passengersCache.Source, state.PassengerManifest) ||
            !string.Equals(passengersCache.Language, language, StringComparison.Ordinal))
        {
            passengersCache = new PassengersViewCache(state.PassengerManifest, language,
                state.PassengerManifest.Select(item => OperationsTranslations.Expiry(item.Expiry, language)).ToArray(),
                state.PassengerManifest.Select(item => OperationsTranslations.PassengerType(item, language)).ToArray());
            Volatile.Write(ref _cachedPassengersView, passengersCache);
        }

        var backpackCache = Volatile.Read(ref _cachedBackpackTypes);
        if (backpackCache is null ||
            !ReferenceEquals(backpackCache.Source, state.BackpackInventory) ||
            !string.Equals(backpackCache.Language, language, StringComparison.Ordinal))
        {
            backpackCache = new BackpackTypesCache(state.BackpackInventory, language,
                state.BackpackInventory.Select(item => OperationsTranslations.BackpackType(item, language)).ToArray());
            Volatile.Write(ref _cachedBackpackTypes, backpackCache);
        }

        var snapStatuses = Volatile.Read(ref _cachedSnapshotStatuses);
        if (snapStatuses is null ||
            !ReferenceEquals(snapStatuses.Market, state.Market) ||
            !ReferenceEquals(snapStatuses.Outfitting, state.Outfitting) ||
            !ReferenceEquals(snapStatuses.Shipyard, state.Shipyard) ||
            !ReferenceEquals(snapStatuses.Colonisation, state.Colonisation) ||
            !string.Equals(snapStatuses.Language, language, StringComparison.Ordinal))
        {
            var culture = System.Globalization.CultureInfo.GetCultureInfo(language);
            string progress = state.Colonisation.ConstructionProgress.HasValue
                ? $"{(state.Colonisation.ConstructionProgress.Value * 100).ToString("0.#", culture)}%"
                : "---";
            snapStatuses = new SnapshotStatusesCache(
                state.Market,
                state.Outfitting,
                state.Shipyard,
                state.Colonisation,
                language,
                OperationsTranslations.Snapshot(state.Market.Timestamp, state.Market.StationName, state.Market.StarSystem, "marketUnavailable", language),
                OperationsTranslations.Snapshot(state.Outfitting.Timestamp, state.Outfitting.StationName, state.Outfitting.StarSystem, "outfittingUnavailable", language),
                OperationsTranslations.Snapshot(state.Shipyard.Timestamp, state.Shipyard.StationName, state.Shipyard.StarSystem, "shipyardUnavailable", language),
                OperationsTranslations.Construction(state.Colonisation, language),
                string.Format(OperationsTranslations.ForLanguage(language)["progress"], progress));
            Volatile.Write(ref _cachedSnapshotStatuses, snapStatuses);
        }

        return new
        {
            cargoStates = cargoCache.States,
            missions = missionsCache.Views,
            passengerExpiries = passengersCache.Expiries,
            passengerTypes = passengersCache.Types,
            backpackTypes = backpackCache.Types,
            marketFlags = marketFlagsCache.Flags,
            marketStatus = snapStatuses.MarketStatus,
            outfittingStatus = snapStatuses.OutfittingStatus,
            shipyardStatus = snapStatuses.ShipyardStatus,
            constructionStatus = snapStatuses.ConstructionStatus,
            constructionProgress = snapStatuses.ConstructionProgress,
            explorationBodies = explorationCache.Views,
            profile = profileCache.Views,
            journalEvents = journalCache.Views
        };
    }

    private readonly ArrayBufferWriter<byte> _stateBufferWriter = new(16384);

    private static MultiCommanderSnapshot MaskCommanderProfiles(MultiCommanderSnapshot snap, bool hideLocation, bool hideTargetsAndCmdr)
    {
        if (!hideLocation && !hideTargetsAndCmdr)
            return snap;
        var profiles = new List<CommanderProfileEntry>(snap.Profiles.Count);
        foreach (var p in snap.Profiles)
        {
            profiles.Add(p with
            {
                Fid = hideTargetsAndCmdr && !string.IsNullOrWhiteSpace(p.Fid) ? StreamerPrivacyService.RedactedTag : p.Fid,
                CommanderName = hideTargetsAndCmdr ? StreamerPrivacyService.MaskedCmdr : p.CommanderName,
                LastSystem = hideLocation && !string.IsNullOrWhiteSpace(p.LastSystem) ? StreamerPrivacyService.RedactedTag : p.LastSystem
            });
        }
        return snap with
        {
            ActiveFid = hideTargetsAndCmdr && !string.IsNullOrWhiteSpace(snap.ActiveFid) ? StreamerPrivacyService.RedactedTag : snap.ActiveFid,
            ActiveCommanderName = hideTargetsAndCmdr ? StreamerPrivacyService.MaskedCmdr : snap.ActiveCommanderName,
            SummaryText = StreamerPrivacyService.RedactedTag,
            Profiles = profiles
        };
    }

    public Task BroadcastStateAsync()
    {
        if (!IsRunning || (_sockets.IsEmpty && _hardwareSockets.IsEmpty))
            return Task.CompletedTask;

        Interlocked.Exchange(ref _broadcastRequested, 1);
        if (Interlocked.CompareExchange(ref _broadcastRunning, 1, 0) != 0)
            return Task.CompletedTask;

        return Task.Run(DrainBroadcastQueue);
    }

    private void DrainBroadcastQueue()
    {
        while (true)
        {
            try
            {
                while (Interlocked.Exchange(ref _broadcastRequested, 0) == 1)
                {
                    if (!IsRunning || (_sockets.IsEmpty && _hardwareSockets.IsEmpty)) break;

                    if (!_sockets.IsEmpty)
                    {
                        long rev = Volatile.Read(ref _stateRevision);
                        _stateBufferWriter.Clear();
                        using (var writer = new Utf8JsonWriter(_stateBufferWriter))
                            JsonSerializer.Serialize(writer, BuildFullPayload());
                        var span = _stateBufferWriter.WrittenSpan;
                        var prevBytes = Volatile.Read(ref _lastBroadcastBytes);
                        if (prevBytes is null || !span.SequenceEqual(prevBytes))
                        {
                            byte[] bytes = span.ToArray();
                            Volatile.Write(ref _lastBroadcastBytes, bytes);
                            Volatile.Write(ref _lastBroadcastRevision, rev);
                            foreach (var (_, client) in _sockets)
                                client.EnqueueState(bytes);
                        }
                        else
                        {
                            Volatile.Write(ref _lastBroadcastRevision, rev);
                        }
                    }

                    if (!_hardwareSockets.IsEmpty && _configService.Current.EnableHardwareApi)
                    {
                        var (hwPrivacySettings, hwPrivacyActive, _, _, _, _, _) = GetWebPrivacyFlags();
                        var hwState = hwPrivacyActive && _streamerPrivacy is not null
                            ? _streamerPrivacy.CreateSanitizedSnapshot(_fileWatcher.State, hwPrivacySettings, "web")
                            : _fileWatcher.State;
                        var hwDto = HardwareTelemetrySnapshotBuilder.Build(hwState, _configService.Current);
                        byte[] hwBytes = JsonSerializer.SerializeToUtf8Bytes(hwDto, CamelCaseJsonOptions);
                        var prevHw = Volatile.Read(ref _lastHardwareBroadcastBytes);
                        if (prevHw is null || !hwBytes.AsSpan().SequenceEqual(prevHw))
                        {
                            Volatile.Write(ref _lastHardwareBroadcastBytes, hwBytes);
                            foreach (var (_, hwClient) in _hardwareSockets)
                                hwClient.EnqueueState(hwBytes);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppDiagnosticsLogger.Warn("WebServer", $"WebSocket broadcast failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _broadcastRunning, 0);
            }

            if (Volatile.Read(ref _broadcastRequested) == 1 &&
                IsRunning &&
                (!_sockets.IsEmpty || !_hardwareSockets.IsEmpty) &&
                Interlocked.CompareExchange(ref _broadcastRunning, 1, 0) == 0)
            {
                continue;
            }
            break;
        }
    }

    private void OnRadioStatusChanged(RadioStatusSnapshot status) => OnBroadcastRequested();

    private void StartRadioSpectrumTimer()
    {
        lock (_radioEventLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            _radioTimerActive = true;
            if (CockpitRadio is not null && !_radioSubscribed)
            {
                _radioSubscribed = true;
                CockpitRadio.StatusChanged += OnRadioStatusChanged;
            }
            _radioSpectrumTimer?.Dispose();
            TimeSpan due = _sockets.IsEmpty ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(250);
            _radioSpectrumTimer = new System.Threading.Timer(
                _ => BroadcastRadioSpectrumFrame(),
                null,
                due,
                TimeSpan.FromMilliseconds(85));
        }
    }

    private void ResumeRadioSpectrumTimerIfNeeded()
    {
        lock (_radioEventLock)
        {
            if (_radioTimerActive && _radioSpectrumTimer is not null && Volatile.Read(ref _disposed) == 0)
                _radioSpectrumTimer.Change(TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(85));
        }
    }

    private void PauseRadioSpectrumTimerIfIdle()
    {
        lock (_radioEventLock)
        {
            if (_radioSpectrumTimer is not null && _sockets.IsEmpty)
                _radioSpectrumTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private void StopRadioSpectrumTimer()
    {
        lock (_radioEventLock)
        {
            _radioTimerActive = false;
            if (CockpitRadio is not null && _radioSubscribed)
            {
                _radioSubscribed = false;
                CockpitRadio.StatusChanged -= OnRadioStatusChanged;
            }
            _radioSpectrumTimer?.Dispose();
            _radioSpectrumTimer = null;
        }
    }

    private readonly ArrayBufferWriter<byte> _spectrumWriterBuffer = new(256);

    private byte[] SerializeSpectrumFrame(string type, float[] bands)
    {
        _spectrumWriterBuffer.Clear();
        using var writer = new Utf8JsonWriter(_spectrumWriterBuffer);
        writer.WriteStartObject();
        writer.WriteString("type", type);
        writer.WriteStartArray("bands");
        int count = Math.Min(bands.Length, 48);
        for (int i = 0; i < count; i++)
            writer.WriteNumberValue(float.IsFinite(bands[i]) ? Math.Clamp((int)Math.Round(bands[i] * 100f), 0, 100) : 0);
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        return _spectrumWriterBuffer.WrittenSpan.ToArray();
    }

    private void BroadcastRadioSpectrumFrame()
    {
        if (!IsRunning || _sockets.IsEmpty)
            return;
        float[]? radioBands = CockpitRadio?.GetSpectrumBands();
        float[]? aiBands = _alertSpeech?.GetVoiceSpectrumBands();
        if ((radioBands is null || radioBands.Length == 0) && (aiBands is null || aiBands.Length == 0))
            return;
        if (Interlocked.CompareExchange(ref _spectrumBroadcastBusy, 1, 0) != 0)
            return;
        try
        {
            if (radioBands is { Length: > 0 })
            {
                byte[] bytes = SerializeSpectrumFrame("radio_spectrum", radioBands);
                foreach (var (_, client) in _sockets)
                    client.EnqueueRadioSpectrum(bytes);
            }

            if (aiBands is { Length: > 0 })
            {
                byte[] bytes = SerializeSpectrumFrame("ai_spectrum", aiBands);
                foreach (var (_, client) in _sockets)
                    client.EnqueueAiSpectrum(bytes);
            }
        }
        catch { /* non-fatal visualizer tick */ }
        finally
        {
            Interlocked.Exchange(ref _spectrumBroadcastBusy, 0);
        }
    }

    private async Task RunClientSendPumpAsync(Guid id, WebSocketClient client, CancellationToken ct)
    {
        try
        {
            while (!client.IsOutboundCompleted && !ct.IsCancellationRequested)
            {
                byte[]? next = client.TakeNextOutbound();
                if (next is not null)
                {
                    if (!await SendBytesToClientAsync(id, client, next, ct).ConfigureAwait(false))
                        break;
                    continue;
                }

                client.PrepareToWait();
                next = client.TakeNextOutbound();
                if (next is not null)
                {
                    if (!await SendBytesToClientAsync(id, client, next, ct).ConfigureAwait(false))
                        break;
                    continue;
                }

                if (client.IsOutboundCompleted)
                    break;
                await client.WaitForOutboundAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task<bool> SendBytesToClientAsync(Guid id, WebSocketClient client, byte[] bytes, CancellationToken clientCt)
    {
        var state = client.Socket.State;
        if (state != WebSocketState.Open)
        {
            // Never call Abort() during CloseReceived/CloseSent/Closed so CloseReceivedWebSocketAsync can complete the RFC 6455 close handshake.
            if (state is not (WebSocketState.CloseReceived or WebSocketState.CloseSent or WebSocketState.Closed))
            {
                bool removedWebSocket = _sockets.TryRemove(id, out _);
                bool removedHardware = !removedWebSocket && _hardwareSockets.TryRemove(id, out _);
                if (removedWebSocket || removedHardware)
                {
                    try { client.Socket.Abort(); } catch { }
                    if (removedWebSocket)
                        RaiseServerStatusChanged();
                }
            }
            return false;
        }

        using var sendTimeout = CancellationTokenSource.CreateLinkedTokenSource(clientCt);
        sendTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        bool locked = false;
        bool removeClient = false;
        try
        {
            await client.SendLock.WaitAsync(sendTimeout.Token).ConfigureAwait(false);
            locked = true;
            if (client.Socket.State != WebSocketState.Open)
                return false;
            await client.Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, sendTimeout.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            removeClient = client.Socket.State == WebSocketState.Open || clientCt.IsCancellationRequested || sendTimeout.IsCancellationRequested;
            return false;
        }
        finally
        {
            if (locked)
            {
                try { client.SendLock.Release(); } catch (ObjectDisposedException) { }
            }
            if (removeClient)
            {
                bool removedWebSocket = _sockets.TryRemove(id, out _);
                bool removedHardware = !removedWebSocket && _hardwareSockets.TryRemove(id, out _);
                if (removedWebSocket || removedHardware)
                {
                    client.CompleteOutbound();
                    if (client.Socket.State == WebSocketState.Open)
                    {
                        try { client.Socket.Abort(); } catch { }
                    }
                    if (removedWebSocket)
                        RaiseServerStatusChanged();
                }
            }
        }
    }

    private static async Task SendInitialBytesAsync(WebSocketClient client, byte[] bytes, CancellationToken clientCt)
    {
        if (client.Socket.State != WebSocketState.Open) return;
        using var sendTimeout = CancellationTokenSource.CreateLinkedTokenSource(clientCt);
        sendTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        await client.SendLock.WaitAsync(sendTimeout.Token).ConfigureAwait(false);
        try
        {
            if (client.Socket.State != WebSocketState.Open) return;
            await client.Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, sendTimeout.Token).ConfigureAwait(false);
        }
        finally
        {
            try { client.SendLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private AsteroidRespawnSnapshot BuildWebAsteroidRespawnsSnapshot(
        ShipState rawState,
        StreamerPrivacyService? privacy,
        bool hideLocation,
        string language)
    {
        var snap = _asteroidRespawns?.GetSnapshot(language: language, hideSensitiveLocation: hideLocation) ?? AsteroidRespawnSnapshot.Empty;
        if (!hideLocation || privacy is null)
            return snap;

        return snap with
        {
            Summary = privacy.RedactFreeText(snap.Summary, rawState, "web")
        };
    }

    private static IReadOnlyList<AlertNotification> MaskAlertsForWeb(
        IReadOnlyList<AlertNotification> alerts,
        ShipState rawState,
        StreamerPrivacySettings settings,
        bool privacyActive)
    {
        if (!privacyActive || alerts.Count == 0)
            return alerts;

        var masked = new AlertNotification[alerts.Count];
        for (int i = 0; i < alerts.Count; i++)
        {
            var a = alerts[i];
            masked[i] = a with
            {
                Title = StreamerPrivacyService.RedactFreeText(a.Title, rawState, settings, "web"),
                Message = StreamerPrivacyService.RedactFreeText(a.Message, rawState, settings, "web")
            };
        }
        return masked;
    }

    private static FlightChecklistSnapshot MaskFlightChecklist(FlightChecklistSnapshot snap, bool hideCredits)
    {
        if (!hideCredits || snap.Items.Count == 0)
            return snap;

        bool changed = false;
        var items = new List<FlightChecklistItemSnapshot>(snap.Items.Count);
        foreach (var item in snap.Items)
        {
            if (string.Equals(item.Id, "rebuy_ok", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(item.StatusDetail) &&
                !string.Equals(item.StatusDetail, "Rebuy pending Loadout", StringComparison.OrdinalIgnoreCase))
            {
                items.Add(item with { StatusDetail = StreamerPrivacyService.RedactedTag });
                changed = true;
            }
            else
            {
                items.Add(item);
            }
        }
        return changed ? snap with { Items = items } : snap;
    }

    private static AstrophotographySnapshot BuildWebAstrophotographySnapshot(
        ShipState rawState,
        StreamerPrivacyService? privacy,
        bool hideLocation,
        string language)
    {
        var snap = AstrophotographyService.Evaluate(rawState, language: language);
        if (!hideLocation || privacy is null || snap.OpportunityCount == 0)
            return snap;

        string maskedTopSummary = snap.Summary;
        var maskedOps = snap.Opportunities
            .Select(o =>
            {
                string maskedSummary = o.Summary;
                if (!string.IsNullOrWhiteSpace(o.PrimaryBody))
                {
                    maskedSummary = maskedSummary.Replace(o.PrimaryBody, StreamerPrivacyService.RedactedTag, StringComparison.OrdinalIgnoreCase);
                    maskedTopSummary = maskedTopSummary.Replace(o.PrimaryBody, StreamerPrivacyService.RedactedTag, StringComparison.OrdinalIgnoreCase);
                }
                if (!string.IsNullOrWhiteSpace(o.SecondaryBody))
                {
                    maskedSummary = maskedSummary.Replace(o.SecondaryBody, StreamerPrivacyService.RedactedTag, StringComparison.OrdinalIgnoreCase);
                    maskedTopSummary = maskedTopSummary.Replace(o.SecondaryBody, StreamerPrivacyService.RedactedTag, StringComparison.OrdinalIgnoreCase);
                }
                return o with
                {
                    PrimaryBody = StreamerPrivacyService.RedactedTag,
                    SecondaryBody = StreamerPrivacyService.RedactedTag,
                    Summary = privacy.RedactFreeText(maskedSummary, rawState, "web")
                };
            })
            .ToList();

        return snap with
        {
            Summary = privacy.RedactFreeText(maskedTopSummary, rawState, "web"),
            Opportunities = maskedOps
        };
    }

}
