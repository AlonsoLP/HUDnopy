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
                bool hwEnabledInit;
                lock (ConfigService.StateSyncRoot)
                    hwEnabledInit = _configService.Current.EnableHardwareApi;
                if (!hwEnabledInit)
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

                    bool isLoopbackHw = IsLoopbackIp(remoteIp);
                    lock (_wsSlotLock)
                    {
                        if (_hwActiveCount >= 8)
                        {
                            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                            return;
                        }
                        if (!isLoopbackHw)
                        {
                            int currentIpCount = _hwCountByIp.GetValueOrDefault(remoteIp, 0);
                            if (currentIpCount >= 4)
                            {
                                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                                return;
                            }
                            _hwCountByIp[remoteIp] = currentIpCount + 1;
                        }
                        _hwActiveCount++;
                        hwSlotReserved = true;
                    }

                    using var ws = await context.WebSockets.AcceptWebSocketAsync();
                    var id = Guid.NewGuid();
                    var client = new WebSocketClient(ws, remoteIp, "HardwareDeck", sessionToken);
                    using var clientLoopCts = CancellationTokenSource.CreateLinkedTokenSource(socketCts.Token, client.DisconnectCts.Token);
                    var clientCt = clientLoopCts.Token;
                    _hardwareSockets[id] = client;

                    bool hwStillEnabled;
                    lock (ConfigService.StateSyncRoot)
                        hwStillEnabled = _configService.Current.EnableHardwareApi;
                    // Revalidate enable flag, blocklist, and session token after insertion to close TOCTOU races.
                    if (!hwStillEnabled ||
                        (!IsLoopbackIp(remoteIp) &&
                         (_blockedIps.ContainsKey(remoteIp) || (access is not null && access.GetExpiry(sessionToken) is null))))
                    {
                        _hardwareSockets.TryRemove(id, out _);
                        client.CompleteOutbound();
                        await CloseReceivedWebSocketAsync(client, WebSocketCloseStatus.PolicyViolation, hwStillEnabled ? "Session revoked" : "Hardware API disabled", CancellationToken.None).ConfigureAwait(false);
                        return;
                    }

                    RaiseServerStatusChanged();
                    Task? pumpTask = null;
                    try
                    {
                        var (_, hwAccentHex, hwPrivacySettings, hwPrivacyActive) = ReadHardwareConfigAndPrivacy();
                        var hwState = hwPrivacyActive && _streamerPrivacy is not null
                            ? _streamerPrivacy.CreateSanitizedSnapshot(_fileWatcher.State, hwPrivacySettings, "web")
                            : _fileWatcher.State;
                        var dto = HardwareTelemetrySnapshotBuilder.Build(hwState, hwAccentHex, BuildHardwareLiveContext(hwState));
                        byte[] initialBytes = JsonSerializer.SerializeToUtf8Bytes(dto, CoreJsonContext.Default.HardwareTelemetrySnapshot);
                        Volatile.Write(ref _lastHardwareBroadcastBytes, null);
                        await SendInitialBytesAsync(client, initialBytes, clientCt).ConfigureAwait(false);
                        pumpTask = RunClientSendPumpAsync(id, client, clientCt);

                        var buffer = new byte[512];
                        while (ws.State == WebSocketState.Open && !clientCt.IsCancellationRequested)
                        {
                            var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), clientCt).ConfigureAwait(false);
                            if (result.MessageType == WebSocketMessageType.Close)
                            {
                                client.CompleteOutbound();
                                await CloseReceivedWebSocketAsync(client, WebSocketCloseStatus.NormalClosure, "Closed", CancellationToken.None).ConfigureAwait(false);
                                break;
                            }
                            if (result.MessageType is WebSocketMessageType.Text or WebSocketMessageType.Binary)
                            {
                                client.CompleteOutbound();
                                await CloseReceivedWebSocketAsync(client, WebSocketCloseStatus.PolicyViolation, "Read-only socket", CancellationToken.None).ConfigureAwait(false);
                                break;
                            }
                        }
                    }
                    catch (OperationCanceledException) when (expiry is not null && !context.RequestAborted.IsCancellationRequested && !client.DisconnectCts.IsCancellationRequested && _cts is { IsCancellationRequested: false })
                    {
                        client.CompleteOutbound();
                        await CloseReceivedWebSocketAsync(client, WebSocketCloseStatus.PolicyViolation, "Session expired", CancellationToken.None).ConfigureAwait(false);
                    }
                    catch { }
                    finally
                    {
                        client.CompleteOutbound();
                        if (pumpTask is not null)
                        {
                            try { await Task.WhenAny(pumpTask, Task.Delay(500)).ConfigureAwait(false); } catch { }
                        }
                        if (_hardwareSockets.TryRemove(id, out _))
                        {
                            if (_hardwareSockets.IsEmpty)
                                Volatile.Write(ref _lastHardwareBroadcastBytes, null);
                            RaiseServerStatusChanged();
                        }
                    }
                }
                finally
                {
                    if (hwSlotReserved)
                    {
                        lock (_wsSlotLock)
                        {
                            _hwActiveCount = Math.Max(0, _hwActiveCount - 1);
                            if (!IsLoopbackIp(remoteIp) && _hwCountByIp.TryGetValue(remoteIp, out int ipCnt))
                            {
                                if (ipCnt <= 1) _hwCountByIp.Remove(remoteIp);
                                else _hwCountByIp[remoteIp] = ipCnt - 1;
                            }
                        }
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
                    using var clientLoopCts = CancellationTokenSource.CreateLinkedTokenSource(socketCts.Token, client.DisconnectCts.Token);
                    var clientCt = clientLoopCts.Token;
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
                            : JsonSerializer.SerializeToUtf8Bytes(BuildFullPayload(), WebSnapshotJsonContext.Default.WebFullStatePayload);
                        await SendInitialBytesAsync(client, initialBytes, clientCt).ConfigureAwait(false);
                        pumpTask = RunClientSendPumpAsync(id, client, clientCt);

                        var buffer = new byte[1024];
                        while (ws.State == WebSocketState.Open && !clientCt.IsCancellationRequested)
                        {
                            var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), clientCt).ConfigureAwait(false);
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
                    catch (OperationCanceledException) when (expiry is not null && expiry.Value <= DateTimeOffset.UtcNow && !client.DisconnectCts.IsCancellationRequested)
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
                            RaiseServerStatusChanged();
                        if (_sockets.IsEmpty)
                            PauseRadioSpectrumTimerIfIdle();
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

    private PreSerializedJson? GetCachedSystemMap(IReadOnlyList<ExplorationBodyItem> bodies, string currentSystem)
    {
        var cached = Volatile.Read(ref _cachedSystemMap);
        if (cached is not null &&
            ReferenceEquals(cached.Source, bodies) &&
            string.Equals(cached.System, currentSystem, StringComparison.Ordinal))
            return cached.SerializedView;

        WebSystemMapDto? view = BuildSystemMapWebView(bodies, currentSystem);
        PreSerializedJson? serialized = view is null
            ? null
            : PreSerializedJson.From(view, WebSnapshotJsonContext.Default.WebSystemMapDto);
        Volatile.Write(ref _cachedSystemMap, new SystemMapCache(bodies, currentSystem, serialized));
        return serialized;
    }

    private PreSerializedJson? GetCachedLoadoutLinks(string? loadoutJson)
    {
        if (string.IsNullOrWhiteSpace(loadoutJson))
            return null;

        var cached = Volatile.Read(ref _cachedLoadoutLinks);
        if (cached is not null && string.Equals(cached.LoadoutJson, loadoutJson, StringComparison.Ordinal))
            return cached.SerializedLinks;

        var (edsyUrl, coriolisUrl) = ShipLoadoutExportService.BuildExportUrls(loadoutJson);
        var links = new WebLoadoutLinksDto
        {
            EdsyUrl = edsyUrl,
            CoriolisUrl = coriolisUrl
        };
        PreSerializedJson serialized = PreSerializedJson.From(links, WebSnapshotJsonContext.Default.WebLoadoutLinksDto);
        Volatile.Write(ref _cachedLoadoutLinks, new LoadoutLinksCache(loadoutJson, serialized));
        return serialized;
    }

    private WishlistCache GetCachedEngineeringWishlist(IReadOnlyList<string> blueprints, ShipState state)
    {
        var cached = Volatile.Read(ref _cachedWishlist);
        if (cached is not null &&
            ReferenceEquals(cached.Mats, state.MaterialsInventory) &&
            ReferenceEquals(cached.Backpack, state.BackpackInventory) &&
            ReferenceEquals(cached.Locker, state.ShipLockerInventory) &&
            BlueprintsEqual(cached.Blueprints, blueprints))
            return cached;

        string[] blueprintCopy = blueprints.Count == 0 ? Array.Empty<string>() : blueprints.ToArray();
        var rows = EngineeringWishlistService.Evaluate(blueprintCopy, state);
        var serialized = rows.Count == 0
            ? PreSerializedJson.EmptyArray
            : PreSerializedJson.From<IReadOnlyList<WishlistMaterialRow>>(rows, WebSnapshotJsonContext.Default.IReadOnlyListWishlistMaterialRow);
        var entry = new WishlistCache(state.MaterialsInventory, state.BackpackInventory, state.ShipLockerInventory, blueprintCopy, rows, serialized);
        Volatile.Write(ref _cachedWishlist, entry);
        return entry;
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

        var dictType = WebSnapshotJsonContext.Default.IReadOnlyDictionaryStringString;
        var settings = SettingsTranslations.ForLanguage(language);
        var deck = DeckTranslations.ForLanguage(language);
        var bundle = new LanguageBundleCache(
            language,
            PreSerializedJson.From(deck, dictType),
            PreSerializedJson.From(SectionTranslations.ForLanguage(language), dictType),
            PreSerializedJson.From(NavigationTranslations.ForLanguage(language), WebSnapshotJsonContext.Default.IReadOnlyDictionaryStringNavigationText),
            PreSerializedJson.From(DashboardTranslations.ForLanguage(language), dictType),
            PreSerializedJson.From(CoreAlertTranslations.ForLanguage(language), dictType),
            PreSerializedJson.From(TableHeaderTranslations.ForLanguage(language), dictType),
            PreSerializedJson.From(MaterialTranslations.ForLanguage(language), dictType),
            PreSerializedJson.From(FlightTranslations.ForLanguage(language), dictType),
            PreSerializedJson.From(OperationsTranslations.ForLanguage(language), dictType),
            PreSerializedJson.From(ExplorationTranslations.ForLanguage(language), dictType),
            PreSerializedJson.From(InputTranslations.ForLanguage(language), dictType),
            PreSerializedJson.From(LanguageSettingsTranslations.ForLanguage(language), WebSnapshotJsonContext.Default.LanguageSettingsText),
            PreSerializedJson.From(DetailPopupTranslations.ForLanguage(language), dictType),
            PreSerializedJson.From(new WebUiTranslationsDto { DiagIssuesTitle = settings["diagIssuesTitle"] }, WebSnapshotJsonContext.Default.WebUiTranslationsDto),
            settings["readyStatus"],
            deck["defaultProfile"]);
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

    private ResolvedDeckCache GetCachedResolvedDeckTabs(
        AppConfig cfg,
        ShipState state,
        string language,
        long rev,
        bool useCustom,
        bool hideUnassigned)
    {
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
            return cached;
        }

        var tabs = DeckLayoutService.BuildResolvedTabs(cfg, _bindingsService, state, language, hideUnassigned);
        var serialized = tabs.Count == 0
            ? PreSerializedJson.EmptyArray
            : PreSerializedJson.From(tabs, WebSnapshotJsonContext.Default.ListResolvedDeckTab);
        var entry = new ResolvedDeckCache(rev, useCustom, hideUnassigned, language, activeMask, tabCount, tabs, serialized);
        Volatile.Write(ref _cachedResolvedDeck, entry);
        return entry;
    }

    private PreSerializedJson GetCachedUnifiedFactions(ShipState state)
    {
        var cached = Volatile.Read(ref _cachedUnifiedFactions);
        string currentSystem = state.CurrentSystem ?? "";
        if (cached is not null &&
            ReferenceEquals(cached.Source, state.SystemFactions) &&
            ReferenceEquals(cached.Watchlist, state.WatchedBgsFactions) &&
            string.Equals(cached.CurrentSystem, currentSystem, StringComparison.Ordinal))
        {
            return cached.SerializedRows;
        }

        var rows = UnifiedDataMerger.BuildUnifiedFactions(state, state.WatchedBgsFactions, includeRemoteWatchlist: true);
        var serialized = rows.Count == 0
            ? PreSerializedJson.EmptyArray
            : PreSerializedJson.From(rows, WebSnapshotJsonContext.Default.ListUnifiedFactionRow);
        Volatile.Write(ref _cachedUnifiedFactions, new UnifiedFactionsCache(state.SystemFactions, state.WatchedBgsFactions, currentSystem, serialized));
        return serialized;
    }

    private PreSerializedJson GetCachedUnifiedStations(ShipState state, SpanshSystemSnapshot? spanshSnapshot)
    {
        var cached = Volatile.Read(ref _cachedUnifiedStations);
        string currentSystem = state.CurrentSystem ?? "";
        string stationName = state.StationName ?? "";
        string dockedStationType = state.DockedStationType ?? "";
        string dockedStationEconomy = state.DockedStationEconomy ?? "";
        string assignedType = state.AssignedLandingStationType ?? "";
        string economy = state.Economy ?? "";
        string bodyName = state.BodyName ?? "";
        if (cached is not null &&
            ReferenceEquals(cached.Spansh, spanshSnapshot) &&
            string.Equals(cached.CurrentSystem, currentSystem, StringComparison.Ordinal) &&
            string.Equals(cached.StationName, stationName, StringComparison.Ordinal) &&
            cached.Docked == state.Docked &&
            string.Equals(cached.DockedStationType, dockedStationType, StringComparison.Ordinal) &&
            string.Equals(cached.DockedStationEconomy, dockedStationEconomy, StringComparison.Ordinal) &&
            string.Equals(cached.AssignedType, assignedType, StringComparison.Ordinal) &&
            string.Equals(cached.Economy, economy, StringComparison.Ordinal) &&
            string.Equals(cached.BodyName, bodyName, StringComparison.Ordinal) &&
            ReferenceEquals(cached.Market, state.Market) &&
            ReferenceEquals(cached.Outfitting, state.Outfitting) &&
            ReferenceEquals(cached.Shipyard, state.Shipyard))
        {
            return cached.SerializedRows;
        }

        var rows = UnifiedDataMerger.BuildUnifiedStations(state, spanshSnapshot);
        var serialized = rows.Count == 0
            ? PreSerializedJson.EmptyArray
            : PreSerializedJson.From(rows, WebSnapshotJsonContext.Default.ListUnifiedStationRow);
        Volatile.Write(ref _cachedUnifiedStations, new UnifiedStationsCache(
            spanshSnapshot, currentSystem, stationName, state.Docked, dockedStationType, dockedStationEconomy,
            assignedType, economy, bodyName, state.Market, state.Outfitting, state.Shipyard, serialized));
        return serialized;
    }

    private PreSerializedJson GetCachedUnifiedOnFoot(ShipState state, IReadOnlyList<WishlistMaterialRow> wishlistRows)
    {
        var cached = Volatile.Read(ref _cachedUnifiedOnFoot);
        if (cached is not null &&
            ReferenceEquals(cached.Backpack, state.BackpackInventory) &&
            ReferenceEquals(cached.Locker, state.ShipLockerInventory) &&
            ReferenceEquals(cached.WishlistRows, wishlistRows))
        {
            return cached.SerializedRows;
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
        var serialized = rows.Count == 0
            ? PreSerializedJson.EmptyArray
            : PreSerializedJson.From(rows, WebSnapshotJsonContext.Default.ListUnifiedOnFootItem);
        Volatile.Write(ref _cachedUnifiedOnFoot, new UnifiedOnFootCache(state.BackpackInventory, state.ShipLockerInventory, wishlistRows, serialized));
        return serialized;
    }

    private PreSerializedJson GetCachedUnifiedCarrier(ShipState state)
    {
        var cached = Volatile.Read(ref _cachedUnifiedCarrier);
        if (cached is not null &&
            ReferenceEquals(cached.Cargo, state.CarrierCargo) &&
            ReferenceEquals(cached.Orders, state.CarrierMarketOrders))
        {
            return cached.SerializedRows;
        }

        var rows = UnifiedDataMerger.BuildUnifiedCarrierInventory(state.CarrierCargo, state.CarrierMarketOrders);
        var serialized = rows.Count == 0
            ? PreSerializedJson.EmptyArray
            : PreSerializedJson.From(rows, WebSnapshotJsonContext.Default.ListUnifiedCarrierItem);
        Volatile.Write(ref _cachedUnifiedCarrier, new UnifiedCarrierCache(state.CarrierCargo, state.CarrierMarketOrders, serialized));
        return serialized;
    }

    private (PreSerializedJson? Stations, PreSerializedJson? Presets) GetCachedRadioStationListsLocked(CockpitRadioService? radio, AppConfig cfg, long deckRevision)
    {
        if (radio is null)
            return (null, null);

        var custom = cfg.CustomRadioStations;
        var favs = cfg.RadioFavoriteIds;
        int customCount = custom?.Count ?? 0;
        int favCount = favs?.Count ?? 0;
        var cached = Volatile.Read(ref _cachedRadioStationLists);
        if (cached is not null &&
            ReferenceEquals(cached.Radio, radio) &&
            cached.Revision == deckRevision &&
            cached.CustomCount == customCount &&
            cached.FavCount == favCount)
        {
            return (cached.SerializedStations, cached.SerializedPresets);
        }

        string signature;
        if (customCount == 0 && favCount == 0)
        {
            signature = "";
        }
        else
        {
            var sb = new System.Text.StringBuilder();
            if (custom is not null)
            {
                foreach (var st in custom)
                {
                    if (st is not null)
                        sb.Append(st.Id).Append('\u001F').Append(st.Name).Append('\u001F').Append(st.StreamUrl).Append('\u001F').Append(st.Genre).Append('\u001E');
                }
            }
            sb.Append('\u001D');
            if (favs is not null)
            {
                foreach (var id in favs)
                    sb.Append(id).Append('\u001F');
            }
            signature = sb.ToString();
        }

        if (cached is not null &&
            ReferenceEquals(cached.Radio, radio) &&
            string.Equals(cached.Signature, signature, StringComparison.Ordinal))
        {
            Volatile.Write(ref _cachedRadioStationLists, cached with { Revision = deckRevision, CustomCount = customCount, FavCount = favCount });
            return (cached.SerializedStations, cached.SerializedPresets);
        }

        var listType = WebSnapshotJsonContext.Default.IReadOnlyListRadioStationItem;
        var stations = radio.GetAllStations();
        var presets = radio.GetPresetStations();
        var serStations = stations.Count == 0 ? PreSerializedJson.EmptyArray : PreSerializedJson.From(stations, listType);
        var serPresets = presets.Count == 0 ? PreSerializedJson.EmptyArray : PreSerializedJson.From(presets, listType);
        Volatile.Write(ref _cachedRadioStationLists, new RadioStationListsCache(radio, deckRevision, customCount, favCount, signature, serStations, serPresets));
        return (serStations, serPresets);
    }

    private PreSerializedJson GetCachedActiveSpanshRoute(bool hideLocation)
    {
        if (hideLocation)
            return PreSerializedJson.EmptyArray;

        var source = Volatile.Read(ref _activeSpanshRoute);
        if (source.Length == 0)
            return PreSerializedJson.EmptyArray;

        var cached = Volatile.Read(ref _cachedActiveSpanshRoute);
        if (cached is not null && ReferenceEquals(cached.Source, source))
            return cached.Serialized;

        var serialized = PreSerializedJson.From(source, WebSnapshotJsonContext.Default.SpanshRouteWaypointArray);
        Volatile.Write(ref _cachedActiveSpanshRoute, new ActiveSpanshRouteCache(source, serialized));
        return serialized;
    }

    private PreSerializedJson GetCachedUnlockRoadmap(ShipState state, string language)
    {
        bool hasCredits500k = state.Credits >= 500_000;
        bool hasBounty100k = state.CombatSession.PendingCredits >= 100_000;
        var cached = Volatile.Read(ref _cachedUnlockRoadmap);
        if (cached is not null &&
            ReferenceEquals(cached.Mats, state.MaterialsInventory) &&
            ReferenceEquals(cached.Cargo, state.CargoInventory) &&
            ReferenceEquals(cached.Locker, state.ShipLockerInventory) &&
            ReferenceEquals(cached.Backpack, state.BackpackInventory) &&
            ReferenceEquals(cached.Engineers, state.Engineers) &&
            cached.HasCredits500k == hasCredits500k &&
            cached.HasBounty100k == hasBounty100k &&
            string.Equals(cached.Language, language, StringComparison.Ordinal))
        {
            return cached.Serialized;
        }

        var snapshot = UnlockRoadmapService.Evaluate(state, language);
        var serialized = PreSerializedJson.From(snapshot, WebSnapshotJsonContext.Default.UnlockRoadmapSnapshot);
        Volatile.Write(ref _cachedUnlockRoadmap, new UnlockRoadmapCache(
            state.MaterialsInventory, state.CargoInventory, state.ShipLockerInventory, state.BackpackInventory,
            state.Engineers, hasCredits500k, hasBounty100k, language, serialized));
        return serialized;
    }

    private PreSerializedJson GetCachedSynthesisAdvisor(ShipState state, string language)
    {
        bool isLowDensityOrEdge = false;
        if (state.StarPos is { Length: >= 3 } pos &&
            double.IsFinite(pos[0]) && double.IsFinite(pos[1]) && double.IsFinite(pos[2]))
        {
            double dist = Math.Sqrt(pos[0] * pos[0] + pos[1] * pos[1] + pos[2] * pos[2]);
            isLowDensityOrEdge = (double.IsFinite(dist) && dist >= 10000.0) || Math.Abs(pos[1]) >= 1200.0;
        }
        var cached = Volatile.Read(ref _cachedSynthesisAdvisor);
        if (cached is not null &&
            ReferenceEquals(cached.Mats, state.MaterialsInventory) &&
            cached.IsLowDensityOrEdge == isLowDensityOrEdge &&
            string.Equals(cached.Language, language, StringComparison.Ordinal))
        {
            return cached.Serialized;
        }

        var snapshot = SynthesisAdvisorService.Evaluate(state, language);
        var serialized = PreSerializedJson.From(snapshot, WebSnapshotJsonContext.Default.SynthesisAdvisorSnapshot);
        Volatile.Write(ref _cachedSynthesisAdvisor, new SynthesisAdvisorCache(state.MaterialsInventory, isLowDensityOrEdge, language, serialized));
        return serialized;
    }

    private PreSerializedJson GetCachedStoredModulesAnalysis(ShipState state, bool hideSensitiveLocation, string language)
    {
        string currentSystem = state.CurrentSystem ?? "";
        string stationName = state.StationName ?? "";
        string? carrierCallsign = state.Carrier?.Callsign;
        var cached = Volatile.Read(ref _cachedStoredModulesAnalysis);
        if (cached is not null &&
            ReferenceEquals(cached.Modules, state.StoredModules) &&
            string.Equals(cached.System, currentSystem, StringComparison.Ordinal) &&
            string.Equals(cached.Station, stationName, StringComparison.Ordinal) &&
            cached.Docked == state.Docked &&
            string.Equals(cached.CarrierCallsign, carrierCallsign, StringComparison.Ordinal) &&
            cached.HideLocation == hideSensitiveLocation &&
            string.Equals(cached.Language, language, StringComparison.Ordinal))
        {
            return cached.Serialized;
        }

        var snapshot = StoredModulesOptimizerService.Analyze(state, hideSensitiveLocation: hideSensitiveLocation, language: language);
        var serialized = PreSerializedJson.From(snapshot, WebSnapshotJsonContext.Default.StoredModulesAnalysisSnapshot);
        Volatile.Write(ref _cachedStoredModulesAnalysis, new StoredModulesAnalysisCache(
            state.StoredModules, currentSystem, stationName, state.Docked, carrierCallsign, hideSensitiveLocation, language, serialized));
        return serialized;
    }

    private PreSerializedJson GetCachedPassengerAdvisor(ShipState state, bool hideLocation, string language)
    {
        long minuteEpoch = state.PassengerManifest.Count == 0 ? 0 : DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
        var cached = Volatile.Read(ref _cachedPassengerAdvisor);
        if (cached is not null &&
            ReferenceEquals(cached.ShipModules, state.ShipModules) &&
            ReferenceEquals(cached.Manifest, state.PassengerManifest) &&
            ReferenceEquals(cached.StarPos, state.StarPos) &&
            ReferenceEquals(cached.NavRoute, state.NavRoute) &&
            cached.MinuteEpoch == minuteEpoch &&
            cached.HideLocation == hideLocation &&
            string.Equals(cached.Language, language, StringComparison.Ordinal))
        {
            return cached.Serialized;
        }

        var snapshot = PassengerAdvisorService.Evaluate(state, hideSensitiveLocation: hideLocation, language: language);
        var serialized = PreSerializedJson.From(snapshot, WebSnapshotJsonContext.Default.PassengerMissionAdvisorSnapshot);
        Volatile.Write(ref _cachedPassengerAdvisor, new PassengerAdvisorCache(
            state.ShipModules, state.PassengerManifest, state.StarPos, state.NavRoute, minuteEpoch, hideLocation, language, serialized));
        return serialized;
    }

    private (bool Enabled, string AccentHex, StreamerPrivacySettings PrivacySettings, bool PrivacyActive) ReadHardwareConfigAndPrivacy()
    {
        bool enabled;
        string accentHex;
        StreamerPrivacySettings privacySettings;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            enabled = cfg.EnableHardwareApi;
            accentHex = cfg.ThemeAccentHex;
            privacySettings = _streamerPrivacy is not null
                ? StreamerPrivacyService.CaptureSettings(cfg)
                : new StreamerPrivacySettings(false, "global", true, true, true, false, true);
        }
        bool privacyActive = _streamerPrivacy is not null && StreamerPrivacyService.ShouldRedact(privacySettings, "web");
        return (enabled, accentHex, privacySettings, privacyActive);
    }

    private string GetConfigInterfaceLanguage()
    {
        lock (ConfigService.StateSyncRoot)
            return _configService.Current.InterfaceLanguage;
    }

    private string GetConfigJournalFolderPath()
    {
        lock (ConfigService.StateSyncRoot)
            return _configService.Current.JournalFolderPath;
    }

    private T ReadConfigLocked<T>(Func<AppConfig, T> selector)
    {
        lock (ConfigService.StateSyncRoot)
            return selector(_configService.Current);
    }

    private static double? SanitizeFiniteNullable(double? value) =>
        value is double v && double.IsFinite(v) ? v : null;

    internal static int QuantizeSpectrumBand(float value) =>
        float.IsFinite(value) ? (int)Math.Round(Math.Clamp(value, 0f, 1f) * 100f) : 0;

    private ProcessedScreenshotItem[] GetCachedRecentScreenshots()
    {
        var mgr = ScreenshotManager;
        if (mgr is null)
            return Array.Empty<ProcessedScreenshotItem>();
        long ver = mgr.HistoryVersion;
        var cached = Volatile.Read(ref _cachedScreenshots);
        if (cached is not null && ReferenceEquals(cached.Source, mgr) && cached.Version == ver)
            return cached.Items;
        var items = mgr.GetRecentScreenshots().Take(10).ToArray();
        Volatile.Write(ref _cachedScreenshots, new ScreenshotsSnapshotCache(mgr, ver, items));
        return items;
    }

    private CommanderLogbookEntry[] GetCachedLogbookEntries()
    {
        var lb = CommanderLogbook;
        if (lb is null)
            return Array.Empty<CommanderLogbookEntry>();
        long ver = Volatile.Read(ref _logbookVersion);
        var cached = Volatile.Read(ref _cachedLogbook);
        if (cached is not null && ReferenceEquals(cached.Source, lb) && cached.Version == ver)
            return cached.Items;
        var items = lb.GetEntries().Take(15).ToArray();
        Volatile.Write(ref _cachedLogbook, new LogbookSnapshotCache(lb, ver, items));
        return items;
    }

    private BulkSalesTaxSnapshot GetCachedBulkSalesTax(ShipState rawState, bool hideLocation)
    {
        string stationType = rawState.DockedStationType ?? "";
        string stationName = rawState.StationName ?? "";
        var cached = Volatile.Read(ref _cachedBulkSalesTax);
        if (cached is not null &&
            cached.Docked == rawState.Docked &&
            cached.HideLocation == hideLocation &&
            ReferenceEquals(cached.Market, rawState.Market) &&
            ReferenceEquals(cached.Cargo, rawState.CargoInventory) &&
            string.Equals(cached.DockedStationType, stationType, StringComparison.Ordinal) &&
            string.Equals(cached.StationName, stationName, StringComparison.Ordinal))
        {
            return cached.Snapshot;
        }
        var snap = BulkSalesTaxEvaluator.Evaluate(rawState, hideSensitiveLocation: hideLocation);
        Volatile.Write(ref _cachedBulkSalesTax, new BulkSalesTaxCache(rawState.Docked, stationType, stationName, rawState.Market, rawState.CargoInventory, hideLocation, snap));
        return snap;
    }

    private AstrophotographySnapshot GetCachedAstrophotography(ShipState rawState, StreamerPrivacyService? privacy, bool hideLocation, string language)
    {
        bool effectiveHide = hideLocation && privacy is not null;
        string sys = rawState.CurrentSystem ?? "";
        long minuteEpoch = rawState.ExplorationBodies.Count == 0 ? 0 : DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
        var cached = Volatile.Read(ref _cachedAstrophotography);
        if (cached is not null &&
            ReferenceEquals(cached.Bodies, rawState.ExplorationBodies) &&
            cached.MinuteEpoch == minuteEpoch &&
            cached.HideLocation == effectiveHide &&
            string.Equals(cached.CurrentSystem, sys, StringComparison.Ordinal) &&
            string.Equals(cached.Language, language, StringComparison.Ordinal))
        {
            return cached.Snapshot;
        }
        var snap = AstrophotographyService.Evaluate(rawState, language: language, hideLocation: effectiveHide);
        Volatile.Write(ref _cachedAstrophotography, new AstrophotographyCache(rawState.ExplorationBodies, sys, minuteEpoch, language, effectiveHide, snap));
        return snap;
    }

    private StationQuickFlipSnapshot GetCachedStationQuickFlip(ShipState state, string language, bool hideLocation)
    {
        string stationName = state.StationName ?? "";
        var cached = Volatile.Read(ref _cachedStationQuickFlip);
        if (cached is not null &&
            ReferenceEquals(cached.Market, state.Market) &&
            ReferenceEquals(cached.ShipModules, state.ShipModules) &&
            cached.CargoCapacity == state.CargoCapacity &&
            cached.CargoUsed == state.CargoUsed &&
            cached.HideLocation == hideLocation &&
            string.Equals(cached.StationName, stationName, StringComparison.Ordinal) &&
            string.Equals(cached.Language, language, StringComparison.Ordinal))
        {
            return cached.Snapshot;
        }
        var snap = StationQuickFlipEvaluator.Evaluate(state, language, hideLocation);
        Volatile.Write(ref _cachedStationQuickFlip, new StationQuickFlipCache(state.Market, state.ShipModules, state.CargoCapacity, state.CargoUsed, stationName, language, hideLocation, snap));
        return snap;
    }

    private PadSizeGuardSnapshot GetCachedPadSizeGuard(ShipState rawState, string language, SpanshSystemSnapshot? spansh, bool hideLocation)
    {
        string shipType = rawState.ShipType ?? "";
        string shipTypeInt = rawState.ShipTypeInternal ?? "";
        string destName = rawState.DestinationName ?? "";
        string destSys = rawState.DestinationSystem ?? "";
        string assignedSt = rawState.AssignedLandingStation ?? "";
        string assignedType = rawState.AssignedLandingStationType ?? "";
        string curSys = rawState.CurrentSystem ?? "";
        var cached = Volatile.Read(ref _cachedPadSizeGuard);
        if (cached is not null &&
            ReferenceEquals(cached.Missions, rawState.ActiveMissions) &&
            ReferenceEquals(cached.Spansh, spansh) &&
            cached.HideLocation == hideLocation &&
            string.Equals(cached.ShipType, shipType, StringComparison.Ordinal) &&
            string.Equals(cached.ShipTypeInternal, shipTypeInt, StringComparison.Ordinal) &&
            string.Equals(cached.DestinationName, destName, StringComparison.Ordinal) &&
            string.Equals(cached.DestinationSystem, destSys, StringComparison.Ordinal) &&
            string.Equals(cached.AssignedStation, assignedSt, StringComparison.Ordinal) &&
            string.Equals(cached.AssignedType, assignedType, StringComparison.Ordinal) &&
            string.Equals(cached.CurrentSystem, curSys, StringComparison.Ordinal) &&
            string.Equals(cached.Language, language, StringComparison.Ordinal))
        {
            return cached.Snapshot;
        }
        var snap = PadSizeGuardEvaluator.Evaluate(rawState, language, spansh, hideLocation);
        Volatile.Write(ref _cachedPadSizeGuard, new PadSizeGuardCache(
            shipType, shipTypeInt, destName, destSys, assignedSt, assignedType, curSys,
            rawState.ActiveMissions, spansh, language, hideLocation, snap));
        return snap;
    }

    private WebExobiologyGuideDto? GetCachedExobiologyGuide(ShipState state)
    {
        string? species = state.ExobiologyTracker?.Species;
        string? genus = state.ExobiologyTracker?.Genus;
        var cached = Volatile.Read(ref _cachedExobiologyGuide);
        if (cached is not null &&
            ReferenceEquals(cached.Bodies, state.ExplorationBodies) &&
            string.Equals(cached.Species, species, StringComparison.Ordinal) &&
            string.Equals(cached.Genus, genus, StringComparison.Ordinal))
        {
            return cached.View;
        }
        var view = ResolveExobiologyGuideWebView(state);
        Volatile.Write(ref _cachedExobiologyGuide, new ExobiologyGuideCache(species, genus, state.ExplorationBodies, view));
        return view;
    }

    internal WebFullStatePayload BuildFullPayload()
    {
        var cfg = _configService.Current;
        long deckRev = Volatile.Read(ref _deckConfigRevision);
        var radio = CockpitRadio;
        var privacy = _streamerPrivacy;
        string language;
        bool hideNavigationMenuText;
        string navigationMenuPosition;
        int missionExpiryWarningHours;
        int missionExpiryCriticalHours;
        bool enableSpanshSystemData;
        bool enableFrontierCapi;
        bool enableEddnUpload;
        bool enableEdsmSync;
        bool enableInaraSync;
        bool enableSpanshFactionsDump;
        bool enableEliteBgsWatchlist;
        bool enableArdentMarketApi;
        bool enableEdastroDssa;
        bool enableGalpedia;
        bool enableCanonnUpload;
        bool enableDiscord;
        string miningTargetMinerals;
        int miningMinPercent;
        string miningTargetCores;
        bool autoContextDeck;
        bool useCustomDeck;
        bool hideUnassignedBindings;
        bool radioAutoDuckEnabled;
        bool radioSquelchEnabled;
        bool radioCombatDuckEnabled;
        bool radioWitchspaceStaticEnabled;
        bool radioAutoContextEnabled;
        int audioMasterVolumePercent;
        bool audioMasterMuted;
        int audioVoiceVolumePercent;
        bool audioVoiceMuted;
        int alertSoundVolumePercent;
        bool audioAlertsMuted;
        int radioVolumePercent;
        bool audioRadioMuted;
        string audioVoiceDspMode;
        bool audioRogerBeepEnabled;
        bool audioDeckClickEnabled;
        bool enableAiCopilot;
        bool aiAutoDisableWhenNoMic;
        bool aiRequireWakeWord;
        string aiWakeWord;
        bool aiWakeWordFollowUpEnabled;
        int aiWakeWordFollowUpSeconds;
        string aiSttEngine;
        string whisperModelId;
        int alertToastDurationSeconds;
        bool enableRavenColonial;
        string ravenColonialBuildId;
        bool enableScreenshotManager;
        string screenshotFormat;
        NightModeSnapshot nightMode;
        HudColorPalette colorPalette;
        WebDashboardLayoutDto desktopDashboardLayoutSnapshot;
        StreamerPrivacySettings privacySettings;
        bool privacyActiveWeb;
        bool privacyHideLocationWeb;
        bool privacyHideCarrierWeb;
        bool privacyHideTargetsWeb;
        bool privacyHideCreditsWeb;
        string[] blueprints;
        SurfaceBookmarkItem[] surfaceBookmarksSnapshot;
        string[] bannerAlertIds;
        VoiceMacroDefinition[] voiceMacros;
        PreSerializedJson? radioStationsJson;
        PreSerializedJson? radioPresetsJson;
        AppConfig evalConfigSnapshot;
        lock (ConfigService.StateSyncRoot)
        {
            language = cfg.InterfaceLanguage;
            hideNavigationMenuText = cfg.HideNavigationMenuText;
            navigationMenuPosition = cfg.NavigationMenuPosition;
            missionExpiryWarningHours = cfg.MissionExpiryWarningHours;
            missionExpiryCriticalHours = cfg.MissionExpiryCriticalHours;
            enableSpanshSystemData = cfg.EnableSpanshSystemData;
            enableFrontierCapi = cfg.EnableFrontierCapi;
            enableEddnUpload = cfg.EnableEddnUpload;
            enableEdsmSync = cfg.EnableEdsmSync;
            enableInaraSync = cfg.EnableInaraSync;
            enableSpanshFactionsDump = cfg.EnableSpanshFactionsDump;
            enableEliteBgsWatchlist = cfg.EnableEliteBgsWatchlist;
            enableArdentMarketApi = cfg.EnableArdentMarketApi;
            enableEdastroDssa = cfg.EnableEdastroDssa;
            enableGalpedia = cfg.EnableGalpedia;
            enableCanonnUpload = cfg.EnableCanonnUpload;
            enableDiscord = cfg.EnableDiscord;
            string edsmApiKey = cfg.EdsmApiKey ?? "";
            string inaraApiKey = cfg.InaraApiKey ?? "";
            string discordWebhookUrl = cfg.DiscordWebhookUrl ?? "";
            miningTargetMinerals = cfg.MiningTargetMinerals ?? "";
            miningMinPercent = cfg.MiningMinPercent;
            miningTargetCores = cfg.MiningTargetCores ?? "";
            autoContextDeck = cfg.AutoContextDeck;
            useCustomDeck = cfg.UseCustomDeckLayout;
            hideUnassignedBindings = cfg.HideUnassignedBindings;
            radioAutoDuckEnabled = cfg.RadioAutoDuckEnabled;
            radioSquelchEnabled = cfg.RadioSquelchEnabled;
            radioCombatDuckEnabled = cfg.RadioCombatDuckEnabled;
            radioWitchspaceStaticEnabled = cfg.RadioWitchspaceStaticEnabled;
            radioAutoContextEnabled = cfg.RadioAutoContextEnabled;
            audioMasterVolumePercent = cfg.AudioMasterVolumePercent;
            audioMasterMuted = cfg.AudioMasterMuted;
            audioVoiceVolumePercent = cfg.AudioVoiceVolumePercent;
            audioVoiceMuted = cfg.AudioVoiceMuted;
            alertSoundVolumePercent = cfg.AlertSoundVolumePercent;
            audioAlertsMuted = cfg.AudioAlertsMuted;
            radioVolumePercent = cfg.RadioVolumePercent;
            audioRadioMuted = cfg.AudioRadioMuted;
            audioVoiceDspMode = AudioPlaybackHelper.NormalizeVoiceDspMode(cfg.AudioVoiceDspMode);
            audioRogerBeepEnabled = cfg.AudioRogerBeepEnabled;
            audioDeckClickEnabled = cfg.AudioDeckClickEnabled;
            enableAiCopilot = cfg.EnableAiCopilot;
            aiAutoDisableWhenNoMic = cfg.AiAutoDisableWhenNoMic;
            aiRequireWakeWord = cfg.AiRequireWakeWord;
            aiWakeWord = string.IsNullOrWhiteSpace(cfg.AiWakeWord) ? "COVAS" : cfg.AiWakeWord.Trim();
            aiWakeWordFollowUpEnabled = cfg.AiWakeWordFollowUpEnabled;
            aiWakeWordFollowUpSeconds = Math.Clamp(cfg.AiWakeWordFollowUpSeconds, 5, 60);
            aiSttEngine = string.IsNullOrWhiteSpace(cfg.AiSttEngine) ? "auto" : cfg.AiSttEngine;
            whisperModelId = cfg.WhisperModelId;
            alertToastDurationSeconds = Math.Clamp(cfg.AlertToastDurationSeconds, 3, 15);
            enableRavenColonial = cfg.EnableRavenColonial;
            ravenColonialBuildId = cfg.RavenColonialBuildId ?? "";
            enableScreenshotManager = cfg.EnableScreenshotManager;
            screenshotFormat = cfg.ScreenshotFormat;
            nightMode = NightModeEvaluator.Evaluate(cfg);
            colorPalette = nightMode.IsActiveNow
                ? NightModeEvaluator.RedShiftPalette
                : ColorAccessibilityCatalog.Resolve(cfg.ColorAccessibilityMode, cfg.ThemeAccentHex, cfg.ThemeSecondaryHex);

            privacySettings = privacy is not null
                ? StreamerPrivacyService.CaptureSettings(cfg)
                : new StreamerPrivacySettings(false, "global", true, true, true, false, true);
            privacyActiveWeb = privacy is not null && StreamerPrivacyService.ShouldRedact(privacySettings, "web");
            privacyHideLocationWeb = privacyActiveWeb && privacySettings.HideLocation;
            privacyHideCarrierWeb = privacyActiveWeb && privacySettings.HideCarrier;
            privacyHideTargetsWeb = privacyActiveWeb && privacySettings.HideTargetsAndCmdr;
            privacyHideCreditsWeb = privacyActiveWeb && privacySettings.HideCredits;

            string dashPreset = cfg.DashboardLayoutPreset ?? "default";
            int orderCount = cfg.DashboardCardOrder?.Count ?? 0;
            int hiddenCount = cfg.DashboardHiddenCards?.Count ?? 0;
            int wideCount = cfg.DashboardWideCards?.Count ?? 0;
            var cachedDash = Volatile.Read(ref _cachedDashboardLayout);
            if (cachedDash is not null &&
                cachedDash.Revision == deckRev &&
                cachedDash.OrderCount == orderCount &&
                cachedDash.HiddenCount == hiddenCount &&
                cachedDash.WideCount == wideCount &&
                string.Equals(cachedDash.Preset, dashPreset, StringComparison.Ordinal))
            {
                desktopDashboardLayoutSnapshot = cachedDash.Layout;
            }
            else
            {
                desktopDashboardLayoutSnapshot = new WebDashboardLayoutDto
                {
                    Preset = dashPreset,
                    Order = cfg.DashboardCardOrder?.ToArray() ?? Array.Empty<string>(),
                    Hidden = cfg.DashboardHiddenCards?.ToArray() ?? Array.Empty<string>(),
                    Wide = cfg.DashboardWideCards?.ToArray()
                };
                Volatile.Write(ref _cachedDashboardLayout, new DashboardLayoutCache(deckRev, dashPreset, orderCount, hiddenCount, wideCount, desktopDashboardLayoutSnapshot));
            }

            blueprints = SnapshotBlueprintsLocked(cfg.EngineeringWishlistBlueprints, deckRev);
            surfaceBookmarksSnapshot = privacyHideLocationWeb
                ? Array.Empty<SurfaceBookmarkItem>()
                : SnapshotSurfaceBookmarksLocked(cfg.SurfaceBookmarks, deckRev);
            bannerAlertIds = SnapshotBannerAlertIdsLocked(cfg.AlertPreferences, deckRev);
            voiceMacros = SnapshotVoiceMacrosLocked(cfg.AiVoiceMacros, deckRev);
            (radioStationsJson, radioPresetsJson) = GetCachedRadioStationListsLocked(radio, cfg, deckRev);

            int headerModulesCount = cfg.HeaderModules?.Count ?? 0;
            int enableFlagsMask =
                (enableFrontierCapi ? 1 << 0 : 0) |
                (enableEddnUpload ? 1 << 1 : 0) |
                (enableEdsmSync ? 1 << 2 : 0) |
                (enableInaraSync ? 1 << 3 : 0) |
                (enableSpanshSystemData ? 1 << 4 : 0) |
                (enableEliteBgsWatchlist ? 1 << 5 : 0) |
                (enableArdentMarketApi ? 1 << 6 : 0) |
                (enableEdastroDssa ? 1 << 7 : 0) |
                (enableGalpedia ? 1 << 8 : 0) |
                (enableCanonnUpload ? 1 << 9 : 0) |
                (enableDiscord ? 1 << 10 : 0);
            var cachedEval = Volatile.Read(ref _cachedEvalConfig);
            if (cachedEval is not null &&
                cachedEval.Revision == deckRev &&
                cachedEval.HeaderModulesCount == headerModulesCount &&
                cachedEval.MiningMinPercent == miningMinPercent &&
                cachedEval.EnableFlagsMask == enableFlagsMask &&
                string.Equals(cachedEval.Language, language, StringComparison.Ordinal) &&
                string.Equals(cachedEval.MiningTargetMinerals, miningTargetMinerals, StringComparison.Ordinal) &&
                string.Equals(cachedEval.MiningTargetCores, miningTargetCores, StringComparison.Ordinal) &&
                string.Equals(cachedEval.EdsmApiKey, edsmApiKey, StringComparison.Ordinal) &&
                string.Equals(cachedEval.InaraApiKey, inaraApiKey, StringComparison.Ordinal) &&
                string.Equals(cachedEval.DiscordWebhookUrl, discordWebhookUrl, StringComparison.Ordinal))
            {
                evalConfigSnapshot = cachedEval.EvalConfig;
            }
            else
            {
                evalConfigSnapshot = new AppConfig
                {
                    InterfaceLanguage = language,
                    HeaderModules = cfg.HeaderModules?.ToList() ?? [],
                    MiningTargetMinerals = miningTargetMinerals,
                    MiningMinPercent = miningMinPercent,
                    MiningTargetCores = miningTargetCores,
                    EnableFrontierCapi = enableFrontierCapi,
                    EnableEddnUpload = enableEddnUpload,
                    EnableEdsmSync = enableEdsmSync,
                    EnableInaraSync = enableInaraSync,
                    EnableSpanshSystemData = enableSpanshSystemData,
                    EnableEliteBgsWatchlist = enableEliteBgsWatchlist,
                    EnableArdentMarketApi = enableArdentMarketApi,
                    EnableEdastroDssa = enableEdastroDssa,
                    EnableGalpedia = enableGalpedia,
                    EnableCanonnUpload = enableCanonnUpload,
                    EnableDiscord = enableDiscord,
                    EdsmApiKey = edsmApiKey,
                    InaraApiKey = inaraApiKey,
                    DiscordWebhookUrl = discordWebhookUrl
                };
                Volatile.Write(ref _cachedEvalConfig, new EvalConfigCache(
                    deckRev, language, headerModulesCount, miningTargetMinerals, miningMinPercent, miningTargetCores,
                    enableFlagsMask, edsmApiKey, inaraApiKey, discordWebhookUrl, evalConfigSnapshot));
            }
        }
        var lang = GetCachedLanguageBundle(language);
        var rawState = _fileWatcher.State;
        var state = privacy is not null ? privacy.CreateSanitizedSnapshot(rawState, privacySettings, "web") : rawState;
        var bulkSalesTax = GetCachedBulkSalesTax(rawState, privacyHideLocationWeb);
        var wishlist = GetCachedEngineeringWishlist(blueprints, state);
        var radioStatus = radio?.GetStatus();
        string? radioNow = radioStatus is { IsPlaying: true } ? radioStatus.StationName : null;
        var resolvedDeck = GetCachedResolvedDeckTabs(cfg, state, language, deckRev, useCustomDeck, hideUnassignedBindings);
        string autoContextDeckTabId = autoContextDeck
            ? (DeckLayoutService.ResolveAutoContextTabId(resolvedDeck.Tabs, state) ?? "")
            : "";
        var spanshState = _spanshSystemDataService.State;
        var recentIssues = AppDiagnosticsLogger.GetRecentIssuesSnapshot();
        var diagnosticIssues = recentIssues.Count == 0
            ? Array.Empty<WebDiagnosticIssueDto>()
            : recentIssues.Select(i => new WebDiagnosticIssueDto
            {
                TimestampUtc = i.TimestampUtc,
                Level = i.Level,
                Category = i.Category,
                Message = privacyActiveWeb ? StreamerPrivacyService.RedactFreeText(i.Message, rawState, privacySettings, "web") : i.Message,
                Details = privacyActiveWeb ? StreamerPrivacyService.RedactFreeText(i.Details, rawState, privacySettings, "web") : i.Details,
                Occurrences = i.Occurrences
            }).ToArray();
        var canopyBreach = _canopyBreach?.GetSnapshot(privacyHideLocationWeb);

        return new WebFullStatePayload
        {
            State = state,
            HeaderModules = HeaderTelemetry.Present(state, evalConfigSnapshot, language, radioNow),
            DeckTranslations = lang.DeckTranslations,
            HideNavigationMenuText = hideNavigationMenuText,
            NavigationMenuPosition = navigationMenuPosition,
            MissionExpiryWarningHours = missionExpiryWarningHours,
            MissionExpiryCriticalHours = missionExpiryCriticalHours,
            SectionLanguage = language,
            SectionTranslations = lang.SectionTranslations,
            NavigationTranslations = lang.NavigationTranslations,
            DashboardTranslations = lang.DashboardTranslations,
            CoreAlertTranslations = lang.CoreAlertTranslations,
            TableHeaders = lang.TableHeaders,
            MaterialTranslations = lang.MaterialTranslations,
            FlightTranslations = lang.FlightTranslations,
            OnFootStatus = FlightTranslations.OnFootStatus(state, language),
            OperationsTranslations = lang.OperationsTranslations,
            ExplorationTranslations = lang.ExplorationTranslations,
            InputTranslations = lang.InputTranslations,
            OperationsView = BuildOperationsView(state, language),
            SpanshView = privacyHideLocationWeb
                ? SpanshTranslations.Present(new SpanshSystemDataState(SpanshSystemDataStatus.WaitingForSystem, null, false), language)
                : GetSpanshView(language),
            SpanshEnabled = enableSpanshSystemData,
            UnifiedFactions = GetCachedUnifiedFactions(state),
            UnifiedStations = GetCachedUnifiedStations(state, privacyHideLocationWeb ? null : spanshState.Snapshot),
            UnifiedOnFoot = GetCachedUnifiedOnFoot(state, wishlist.Rows),
            UnifiedCarrierInventory = GetCachedUnifiedCarrier(state),
            EnabledIntegrations = new WebEnabledIntegrationsDto
            {
                FrontierCapi = enableFrontierCapi,
                Eddn = enableEddnUpload,
                Edsm = enableEdsmSync,
                Inara = enableInaraSync,
                Spansh = enableSpanshSystemData,
                SpanshFactionsDump = enableSpanshFactionsDump,
                EliteBgsWatchlist = enableEliteBgsWatchlist,
                ArdentMarketApi = enableArdentMarketApi,
                EdastroDssa = enableEdastroDssa,
                Galpedia = enableGalpedia,
                CanonnUpload = enableCanonnUpload,
                Discord = enableDiscord
            },
            ServiceHealth = ExternalServiceHealthEvaluator.Build(
                evalConfigSnapshot,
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
            StatusBarText = !string.IsNullOrWhiteSpace(_statusBarMessage)
                ? (privacyActiveWeb ? StreamerPrivacyService.RedactFreeText(_statusBarMessage, rawState, privacySettings, "web") : _statusBarMessage)
                : lang.ReadyStatusText,
            DiagnosticIssues = diagnosticIssues,
            InaraSystemUrl = !privacyHideLocationWeb && enableInaraSync && !string.IsNullOrWhiteSpace(state.CurrentSystem) && state.CurrentSystem != "---"
                ? CommunitySyncService.BuildInaraDeepLink("system", state.CurrentSystem)
                : "",
            SurfaceBookmarks = surfaceBookmarksSnapshot,
            MiningTargets = miningTargetMinerals,
            MiningMinPercent = miningMinPercent,
            MiningTargetCores = miningTargetCores,
            ProspectorEval = state.LastProspectedAsteroid is null ? null : MiningProspectorEvaluator.Evaluate(state.LastProspectedAsteroid, evalConfigSnapshot),
            AutoContextDeck = autoContextDeck,
            AutoContextDeckTabId = autoContextDeckTabId,
            DeckTabs = resolvedDeck.SerializedTabs,
            DeckConfigRevision = deckRev,
            RadioStatus = radioStatus,
            RadioStations = radioStationsJson,
            RadioPresets = radioPresetsJson,
            RadioOptions = new WebRadioOptionsDto
            {
                AutoDuck = radioAutoDuckEnabled,
                Squelch = radioSquelchEnabled,
                CombatDuck = radioCombatDuckEnabled,
                WitchspaceStatic = radioWitchspaceStaticEnabled,
                AutoContext = radioAutoContextEnabled
            },
            AudioMixer = new WebAudioMixerDto
            {
                MasterVolume = audioMasterVolumePercent,
                MasterMuted = audioMasterMuted,
                VoiceVolume = audioVoiceVolumePercent,
                VoiceMuted = audioVoiceMuted,
                AlertsVolume = alertSoundVolumePercent,
                AlertsMuted = audioAlertsMuted,
                RadioVolume = radioVolumePercent,
                RadioMuted = audioRadioMuted,
                VoiceDspMode = audioVoiceDspMode,
                RogerBeep = audioRogerBeepEnabled,
                DeckClick = audioDeckClickEnabled
            },
            EngineeringCatalog = StaticEngineeringCatalog,
            CarrierView = GetCarrierView(state.Carrier, language),
            LanguageSettings = lang.LanguageSettings,
            DetailPopup = lang.DetailPopup,
            UiTranslations = lang.UiTranslations,
            AiCopilotEnabled = enableAiCopilot,
            AiHandsFreeActive = IsDesktopAiHandsFreeActive,
            AiAutoDisableWhenNoMic = aiAutoDisableWhenNoMic,
            AiRequireWakeWord = aiRequireWakeWord,
            AiWakeWord = aiWakeWord,
            AiWakeWordFollowUpEnabled = aiWakeWordFollowUpEnabled,
            AiWakeWordFollowUpSeconds = aiWakeWordFollowUpSeconds,
            AiSttEngine = aiSttEngine,
            WhisperOfflineReady = _aiCopilot.OfflineWhisperStt is { } wstt &&
                                  wstt.IsEngineInstalled() &&
                                  wstt.IsModelInstalled(whisperModelId),
            PendingAiProposals = _aiCopilot.GetPendingConfigProposals(),
            PresetName = _bindingsService.UsingDefaultBindings ? lang.DefaultProfileLabel : _bindingsService.ActivePresetName,
            Alerts = MaskAlertsForWeb(_alertService.Alerts, rawState, privacySettings, privacyActiveWeb),
            ActiveAlerts = MaskAlertsForWeb(_alertService.ActiveAlerts, rawState, privacySettings, privacyActiveWeb),
            AlertToastDurationSeconds = alertToastDurationSeconds,
            BannerAlertIds = bannerAlertIds,
            GalaxyStatus = _galaxyStatus.Current,
            LandingPad = state.AssignedLandingPad is int pad && pad > 0
                ? BuildLandingPadWebView(pad, state.AssignedLandingStation, state.AssignedLandingStationType, state.CurrentSystem, language)
                : null,
            SystemMap = GetCachedSystemMap(state.ExplorationBodies, state.CurrentSystem),
            ExobiologyGuide = GetCachedExobiologyGuide(state),
            RavenColonial = new WebRavenColonialDto
            {
                Enabled = enableRavenColonial,
                BuildId = privacyHideLocationWeb ? "" : ravenColonialBuildId,
                Status = privacyActiveWeb
                    ? StreamerPrivacyService.RedactFreeText(_ravenColonial?.LastStatus ?? "", rawState, privacySettings, "web")
                    : (_ravenColonial?.LastStatus ?? "")
            },
            TacticalEncounters = _tacticalEncounters is null ? null : new WebTacticalEncountersDto
            {
                Count = _tacticalEncounters.Count,
                ActiveLookup = string.IsNullOrWhiteSpace(rawState.CurrentTarget?.PilotName)
                    ? null
                    : _tacticalEncounters.Lookup(rawState.CurrentTarget.PilotName, privacyHideLocationWeb, privacyHideTargetsWeb),
                Recent = _tacticalEncounters.GetRecent(20, privacyHideLocationWeb, privacyHideTargetsWeb)
            },
            SessionLedger = _sessionLedger?.GetSnapshot(privacyHideCreditsWeb),
            FlightRecorder = _flightRecorder?.GetStatus() is { } recStatus
                ? MaskFlightRecorder(recStatus, rawState, privacySettings, privacyHideLocationWeb)
                : null,
            PowerplayTactical = _powerplayTactical?.GetSnapshot(privacyHideLocationWeb),
            ShipAutonomy = _shipAutonomy?.Current,
            RebuyAudit = _rebuyAudit?.GetSnapshot(privacyHideCreditsWeb),
            EmergencyRescue = EmergencyRescueService.BuildSnapshot(state, canopyBreach, GetConfigInterfaceLanguage()),
            CanopyBreach = canopyBreach ?? CanopyBreachSnapshot.Empty,
            GroundCz = _groundCz?.GetSnapshot(privacyHideLocationWeb, privacyHideCreditsWeb) ?? GroundConflictZoneSnapshot.Empty,
            FlightChecklist = MaskFlightChecklist(_flightChecklist?.Current ?? FlightChecklistSnapshot.Empty, privacyHideCreditsWeb),
            SystemHealth = _systemHealth?.Current ?? ProcessNetworkHealthSnapshot.Empty,
            PlanetaryNav = privacyHideLocationWeb ? PlanetaryNavigationSnapshot.Empty : (_planetaryNav?.Current ?? PlanetaryNavigationSnapshot.Empty),
            RouteFeeder = privacyHideLocationWeb ? RouteFeederSnapshot.Empty : (_routeFeeder?.Current ?? RouteFeederSnapshot.Empty),
            CarrierUpkeep = _carrierAnalytics?.GetUpkeepForecast(privacyHideCreditsWeb, privacyHideCarrierWeb) ?? CarrierUpkeepForecastSnapshot.Empty,
            CarrierMarketMonitor = privacyHideCarrierWeb
                ? CarrierMarketMonitorSnapshot.Empty
                : (_carrierAnalytics?.GetMarketMonitor(privacyHideLocationWeb, privacyHideCreditsWeb) ?? CarrierMarketMonitorSnapshot.Empty),
            AntiXeno = MaskAntiXeno(_antiXenoTactical?.CurrentSnapshot ?? AntiXenoTacticalSnapshot.Empty, privacyHideCreditsWeb),
            SmugglingProtocol = _smugglingAndRareGoods?.GetSmugglingSnapshot(privacyHideLocationWeb) ?? SmugglingProtocolSnapshot.Empty,
            RareGoods = _smugglingAndRareGoods?.GetRareGoodsSnapshot(privacyHideLocationWeb) ?? RareGoodsSnapshot.Empty,
            CommanderProfiles = MaskCommanderProfiles(_commanderProfiles?.CurrentSnapshot ?? MultiCommanderSnapshot.Empty, privacyHideLocationWeb, privacyHideTargetsWeb),
            FieldNotes = (privacyHideLocationWeb || privacyHideCarrierWeb || privacyHideTargetsWeb) ? FieldNotesSnapshot.Empty : (_fieldNotes?.CurrentSnapshot ?? FieldNotesSnapshot.Empty),
            GalnetPlayer = _galnetPlayer?.CurrentSnapshot ?? GalnetPlayerSnapshot.Empty,
            CockpitSoundboard = _cockpitSoundboard?.CurrentSnapshot ?? SoundboardSnapshot.Empty,
            OutfittingCompare = _outfittingComparator?.GetSnapshot(privacyHideLocationWeb),
            ColorAccessibilityPalette = colorPalette,
            NightMode = nightMode,
            DesktopDashboardLayout = desktopDashboardLayoutSnapshot,
            HeadTracking = _headTracking?.CurrentState,
            MissionBoardScan = (privacyHideLocationWeb || privacyHideCreditsWeb) ? null : _specializedVision?.LastMissionScan,
            PioneerFinds = _specializedVision is null || privacyHideLocationWeb || privacyHideCreditsWeb ? null : new WebPioneerFindsDto
            {
                LastScan = _specializedVision.LastPioneerScan,
                Items = _specializedVision.SavedPioneerFinds
            },
            BgsWatchlistDeltas = new WebBgsWatchlistDeltasDto
            {
                Items = privacyHideLocationWeb ? new List<EliteBgsFactionWatchItem>() : state.WatchedBgsFactions,
                RecentChanges = privacyHideLocationWeb ? Array.Empty<BgsWatchChangeEvent>() : (_eliteBgsWatchlist?.RecentChanges ?? Array.Empty<BgsWatchChangeEvent>())
            },
            WingSync = _wingSync?.GetSnapshot(privacyHideLocationWeb, privacyHideTargetsWeb),
            PluginWidgets = _declarativePlugins?.GetRenderedWidgets(state),
            ActiveSpanshRoute = GetCachedActiveSpanshRoute(privacyHideLocationWeb),
            BoxelInfo = privacyHideLocationWeb ? null : BuildBoxelWebView(state),
            LoadoutLinks = (privacyHideTargetsWeb || privacyHideCreditsWeb) ? null : GetCachedLoadoutLinks(state.LastLoadoutJson),
            EngineeringWishlist = wishlist.SerializedRows,
            GalnetArticles = GetCachedGalnetArticles(),
            Galpedia = Galpedia is null || privacyHideLocationWeb ? null : new WebGalpediaDto
            {
                IsLoading = Galpedia.IsLoading,
                Entry = Galpedia.CurrentEntry
            },
            BulkSalesTax = bulkSalesTax,
            StoredModulesAnalysis = GetCachedStoredModulesAnalysis(state, privacyHideLocationWeb || privacyHideCarrierWeb, language),
            ShipIntegrity = MaskShipIntegrity(_shipIntegrity?.Current ?? ShipIntegritySnapshot.Empty, rawState, privacySettings, privacyHideTargetsWeb),
            PassengerAdvisor = GetCachedPassengerAdvisor(state, privacyHideLocationWeb, language),
            AsteroidRespawns = BuildWebAsteroidRespawnsSnapshot(rawState, privacy, privacyHideLocationWeb, language),
            Astrophotography = GetCachedAstrophotography(rawState, privacy, privacyHideLocationWeb, language),
            CommsHub = _commsHub?.GetSnapshot(privacyHideTargetsWeb, rawState, maskBody: privacyHideLocationWeb || privacyHideCarrierWeb) ?? CommsHubSnapshot.Empty,
            SynthesisAdvisor = GetCachedSynthesisAdvisor(state, language),
            NotorietyTracker = _notorietyTracker?.GetSnapshot(language) ?? NotorietySnapshot.Empty,
            SlfCrew = _slfCrewTracker?.GetSnapshot(language, privacyHideCreditsWeb) ?? SlfCrewSnapshot.Empty,
            CombatPostMortem = _combatPostMortem?.GetSnapshot(privacyHideLocationWeb, language, privacyHideTargetsWeb, privacyHideCreditsWeb) ?? CombatPostMortemSnapshot.Empty,
            BuckyballTimer = _buckyballTimer?.GetSnapshot(privacyHideLocationWeb, language) ?? BuckyballTimerSnapshot.Empty,
            UnlockRoadmap = GetCachedUnlockRoadmap(state, language),
            AfkGuardian = _afkGuardian?.GetSnapshot(language) ?? AfkGuardianSnapshot.Empty,
            JumpSandbox = ShipAutonomyService.BuildJumpSandboxTelemetry(rawState),
            StationQuickFlip = GetCachedStationQuickFlip(state, language, privacyHideLocationWeb),
            PadSizeGuard = GetCachedPadSizeGuard(rawState, language, spanshState.Snapshot, privacyHideLocationWeb),
            CadetTutor = _cadetTutor?.GetSnapshot(language) ?? CadetTutorSnapshot.Empty,
            CqcTracker = _cqcTracker?.GetSnapshot(language, privacyHideCreditsWeb) ?? CqcTrackerSnapshot.Empty,
            CodexTracker = _codexTracker?.GetSnapshot(privacyHideLocationWeb, language) ?? CodexTrackerSnapshot.Empty,
            LoreRadar = _loreRadar?.GetSnapshot(privacyHideLocationWeb, language) ?? LoreRadarSnapshot.Empty,
            HasLatestDiscoveryCard = ScreenshotManager?.HasLatestDiscoveryCard == true &&
                                     (!privacyActiveWeb ||
                                      ((!privacyHideLocationWeb || ScreenshotManager.LastDiscoveryCardHiddenLocation) &&
                                       (!privacyHideTargetsWeb || ScreenshotManager.LastDiscoveryCardHiddenCmdr))),
            StreamerPrivacy = new WebStreamerPrivacyDto
            {
                Enabled = privacySettings.Enabled,
                Scope = privacySettings.Scope,
                HideLocation = privacySettings.HideLocation,
                HideCarrier = privacySettings.HideCarrier,
                HideTargetsAndCmdr = privacySettings.HideTargetsAndCmdr,
                HideCredits = privacySettings.HideCredits,
                RedactAlertsAndTts = privacySettings.RedactAlertsAndTts,
                ActiveForWeb = privacyActiveWeb
            },
            AiMetrics = new WebAiMetricsDto
            {
                ZeroTokenResponses = _aiCopilot.ZeroTokenResponses,
                LlmTurns = _aiCopilot.LlmTurns
            },
            ActiveCovasProfile = _aiCopilot.GetActiveCovasProfile(),
            Bindings = GetCachedBindingsProjection(deckRev),
            VoiceMacros = voiceMacros,
            IsMacroRunning = _inputSimulator.IsMacroRunning,
            ScreenshotManager = new WebScreenshotManagerDto
            {
                Enabled = enableScreenshotManager,
                Format = screenshotFormat,
                Recent = (privacyHideLocationWeb || privacyHideTargetsWeb)
                    ? Array.Empty<ProcessedScreenshotItem>()
                    : GetCachedRecentScreenshots()
            },
            LogbookEntries = (privacyHideLocationWeb || privacyHideTargetsWeb || privacyHideCreditsWeb)
                ? Array.Empty<CommanderLogbookEntry>()
                : GetCachedLogbookEntries(),
            AppVersion = HttpClientHeaderDefaults.ProductVersion
        };
    }

    private PreSerializedJson GetCachedBindingsProjection(long deckRevision)
    {
        var source = _bindingsService.Bindings;
        var cached = Volatile.Read(ref _cachedBindingsProjection);
        if (cached is not null && cached.Revision == deckRevision && ReferenceEquals(cached.Source, source))
            return cached.SerializedItems;

        PreSerializedJson serialized = source.Count == 0
            ? PreSerializedJson.EmptyArray
            : PreSerializedJson.From(
                source.Select(static b => new WebBindingProjectionDto { ActionId = b.ActionId, DisplayName = b.DisplayName }).ToArray(),
                WebSnapshotJsonContext.Default.WebBindingProjectionDtoArray);
        Volatile.Write(ref _cachedBindingsProjection, new BindingsProjectionCache(source, deckRevision, serialized));
        return serialized;
    }

    private VoiceMacroDefinition[] SnapshotVoiceMacrosLocked(List<VoiceMacroDefinition>? macros, long deckRevision)
    {
        if (macros is null)
            return Array.Empty<VoiceMacroDefinition>();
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

    private string[] SnapshotBlueprintsLocked(List<string>? source, long deckRevision)
    {
        if (source is null)
            return Array.Empty<string>();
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

    private SurfaceBookmarkItem[] SnapshotSurfaceBookmarksLocked(List<SurfaceBookmarkItem>? source, long deckRevision)
    {
        if (source is null)
            return Array.Empty<SurfaceBookmarkItem>();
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

    private string[] SnapshotBannerAlertIdsLocked(Dictionary<string, AlertChannelPreferences>? preferences, long deckRevision)
    {
        if (preferences is null)
            return Array.Empty<string>();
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

    private PreSerializedJson GetCachedGalnetArticles()
    {
        var source = _galnetService.Articles;
        var cached = Volatile.Read(ref _cachedGalnetArticles);
        if (cached is not null && ReferenceEquals(cached.Source, source))
            return cached.SerializedViews;

        PreSerializedJson serialized = source.Count == 0
            ? PreSerializedJson.EmptyArray
            : PreSerializedJson.From(
                source.Take(15).Select(static a => new WebGalnetArticleDto
                {
                    Title = a.Title,
                    Date = a.DateDisplay,
                    Body = a.Body
                }).ToArray(),
                WebSnapshotJsonContext.Default.WebGalnetArticleDtoArray);
        Volatile.Write(ref _cachedGalnetArticles, new GalnetArticlesCache(source, serialized));
        return serialized;
    }

    private static WebLandingPadDto BuildLandingPadWebView(int pad, string station, string stationType, string currentSystem, string language)
    {
        var info = LandingPadLocatorService.Resolve(pad, stationType);
        return new WebLandingPadDto
        {
            PadNumber = pad,
            Station = string.IsNullOrWhiteSpace(station) ? currentSystem : station,
            Guidance = info.FormatGuidance(language),
            BayIndicator = info.BuildBayIndicator()
        };
    }

    private static WebSystemMapDto? BuildSystemMapWebView(IReadOnlyList<ExplorationBodyItem> bodies, string currentSystem)
    {
        if (bodies is null || bodies.Count == 0)
            return null;

        var layout = SystemMapLayoutBuilder.Build(bodies, currentSystem);
        return new WebSystemMapDto
        {
            Width = layout.CanvasWidth,
            Height = layout.CanvasHeight,
            SpineLines = layout.SafeSpineLines.Select(static s => new WebSystemMapSpineLineDto
            {
                X1 = s.X1,
                Y1 = s.Y1,
                X2 = s.X2,
                Y2 = s.Y2
            }).ToArray(),
            Brackets = layout.Brackets.Select(static b => new WebSystemMapBracketDto
            {
                X1 = b.X1,
                X2 = b.X2,
                TopY = b.TopY,
                AnchorY1 = b.AnchorY1,
                AnchorY2 = b.AnchorY2
            }).ToArray(),
            MoonBrackets = layout.SafeMoonBrackets.Select(static mb => new WebSystemMapMoonBracketDto
            {
                LeftX = mb.LeftX,
                AnchorX1 = mb.AnchorX1,
                Y1 = mb.Y1,
                AnchorX2 = mb.AnchorX2,
                Y2 = mb.Y2
            }).ToArray(),
            Nodes = layout.Nodes.Select(static n => new WebSystemMapNodeDto
            {
                X = n.X,
                Y = n.Y,
                RadiusPx = n.RadiusPx,
                FillHex = n.FillHex,
                StrokeHex = n.StrokeHex,
                AtmosphereHaloHex = n.AtmosphereHaloHex,
                IsEarthLike = n.IsEarthLike,
                IsStar = n.IsStar,
                IsRootStar = n.IsRootStar,
                IsBarycentre = n.IsBarycentre,
                IsAsteroidBelt = n.IsAsteroidBelt,
                StationCount = n.StationCount,
                StationsSummary = n.StationsSummary,
                HasRings = n.HasRings,
                HasBioHalo = n.HasBioHalo,
                IsHighGravity = n.IsHighGravity,
                IsLandable = n.IsLandable,
                IsSpanshOnly = n.IsSpanshOnly,
                IsTerraformable = n.IsTerraformable,
                HasGeoSignals = n.HasGeoSignals,
                IsPristineRing = n.IsPristineRing,
                IsFirstDiscoveryCandidate = n.IsFirstDiscoveryCandidate,
                SemiMajorAxisMeters = SanitizeFiniteNullable(n.SemiMajorAxisMeters),
                Eccentricity = SanitizeFiniteNullable(n.Eccentricity),
                OrbitalPeriodSeconds = SanitizeFiniteNullable(n.OrbitalPeriodSeconds),
                PeriapsisDeg = SanitizeFiniteNullable(n.PeriapsisDeg),
                ShortLabel = n.ShortLabel,
                StarType = n.Body.StarType,
                ParentIndex = n.ParentIndex,
                StarBandIndex = n.StarBandIndex,
                IndentLevel = n.IndentLevel,
                BodyName = n.Body.BodyName,
                BodyType = n.Body.BodyType,
                DistanceLs = SanitizeFiniteNullable(n.Body.DistanceFromArrivalLs),
                GravityG = n.Body.SurfaceGravity is double grav && double.IsFinite(grav) ? Math.Round(grav / JournalEventHelpers.StandardGravityMs2, 2) : (double?)null,
                BioSignals = n.Body.BiologicalSignalCount,
                GeoSignals = n.Body.GeologicalSignalCount,
                EstimatedValue = n.Body.EstimatedCredits ?? 0,
                DataSource = n.Body.DataSource
            }).ToArray()
        };
    }

    private static WebExobiologyGuideDto? ResolveExobiologyGuideWebView(ShipState state)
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
        return new WebExobiologyGuideDto
        {
            Genus = guide.DisplayName,
            MinDistanceMeters = guide.MinDistanceMeters,
            TerrainKey = guide.TerrainKey,
            TipKey = guide.SearchTipKey,
            SvgPath = guide.SvgPathData,
            ReferenceUrl = guide.ReferenceUrl
        };
    }

    private WebBoxelViewDto? BuildBoxelWebView(ShipState state)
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
        WebBoxelViewDto immediateView = BuildBoxelViewModel(info, heliumRich, 0, quickCandidates, quickNext);

        if (Interlocked.CompareExchange(ref _boxelScanInFlight, 1, 0) == 0)
        {
            Volatile.Write(ref _pendingBoxelSystem, currentSystem);
            string journalFolder = GetConfigJournalFolderPath();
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
                WebBoxelViewDto fullView = BuildBoxelViewModel(targetInfo, currentHeliumRich, visited.Count, candidates, next);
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

    private static WebBoxelViewDto BuildBoxelViewModel(
        BoxelInfo info,
        bool heliumRich,
        int visitedCount,
        IReadOnlyList<BoxelCandidateItem> candidates,
        string? nextCandidate) =>
        new()
        {
            SectorName = info.SectorName,
            BoxelPrefix = info.BoxelPrefix,
            MassCode = info.MassCode.ToString().ToUpperInvariant(),
            CubeSizeLy = info.CubeSizeLy,
            CurrentIndex = info.CurrentIndex,
            ExpectedProfileKey = info.ExpectedProfileKey,
            HeliumRich = heliumRich,
            VisitedCount = visitedCount,
            NextCandidate = nextCandidate,
            Candidates = candidates.Select(static c => new WebBoxelCandidateDto
            {
                SystemName = c.SystemName,
                Index = c.Index,
                IsCurrent = c.IsCurrent,
                VisitedLocally = c.VisitedLocally,
                KnownExternally = c.KnownExternally,
                StatusBadge = c.StatusBadge
            }).ToArray()
        };

    private WebOperationsViewDto BuildOperationsView(ShipState state, string language)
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
                state.ActiveMissions.Select(item => new WebMissionViewDto
                {
                    Name = OperationsTranslations.MissionName(item, language),
                    Expiry = OperationsTranslations.Expiry(item.Expiry, language),
                    Remaining = OperationsTranslations.Remaining(item.Expiry, language)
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
            var culture = LanguageCatalog.GetCulture(language);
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

        return new WebOperationsViewDto
        {
            CargoStates = cargoCache.States,
            Missions = missionsCache.Views,
            PassengerExpiries = passengersCache.Expiries,
            PassengerTypes = passengersCache.Types,
            BackpackTypes = backpackCache.Types,
            MarketFlags = marketFlagsCache.Flags,
            MarketStatus = snapStatuses.MarketStatus,
            OutfittingStatus = snapStatuses.OutfittingStatus,
            ShipyardStatus = snapStatuses.ShipyardStatus,
            ConstructionStatus = snapStatuses.ConstructionStatus,
            ConstructionProgress = snapStatuses.ConstructionProgress,
            ExplorationBodies = explorationCache.Views,
            Profile = profileCache.Views,
            JournalEvents = journalCache.Views
        };
    }

    private readonly ArrayBufferWriter<byte> _stateBufferWriter = new(16384);
    private readonly ArrayBufferWriter<byte> _hardwareBufferWriter = new(2048);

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
                            JsonSerializer.Serialize(writer, BuildFullPayload(), WebSnapshotJsonContext.Default.WebFullStatePayload);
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

                    if (!_hardwareSockets.IsEmpty)
                    {
                        var (hwEnabledForBroadcast, hwAccentForBroadcast, hwPrivacySettings, hwPrivacyActive) = ReadHardwareConfigAndPrivacy();
                        if (hwEnabledForBroadcast)
                        {
                            var hwState = hwPrivacyActive && _streamerPrivacy is not null
                                ? _streamerPrivacy.CreateSanitizedSnapshot(_fileWatcher.State, hwPrivacySettings, "web")
                                : _fileWatcher.State;
                            var hwDto = HardwareTelemetrySnapshotBuilder.Build(hwState, hwAccentForBroadcast, BuildHardwareLiveContext(hwState));
                            _hardwareBufferWriter.Clear();
                            using (var hwWriter = new Utf8JsonWriter(_hardwareBufferWriter))
                                JsonSerializer.Serialize(hwWriter, hwDto, CoreJsonContext.Default.HardwareTelemetrySnapshot);
                            var hwSpan = _hardwareBufferWriter.WrittenSpan;
                            var prevHw = Volatile.Read(ref _lastHardwareBroadcastBytes);
                            if (prevHw is null || !hwSpan.SequenceEqual(prevHw))
                            {
                                byte[] hwBytes = hwSpan.ToArray();
                                Volatile.Write(ref _lastHardwareBroadcastBytes, hwBytes);
                                foreach (var (_, hwClient) in _hardwareSockets)
                                    hwClient.EnqueueState(hwBytes);
                            }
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
                _ => AppDiagnosticsLogger.RunSafeTimerCallback("WebServer.Spectrum", "BroadcastRadioSpectrumFrame", BroadcastRadioSpectrumFrame),
                null,
                due,
                TimeSpan.FromMilliseconds(85));
        }
    }

    private void ResumeRadioSpectrumTimerIfNeeded()
    {
        Volatile.Write(ref _lastRadioSpectrumBytes, null);
        Volatile.Write(ref _lastAiSpectrumBytes, null);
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
            {
                _radioSpectrumTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                Volatile.Write(ref _lastRadioSpectrumBytes, null);
                Volatile.Write(ref _lastAiSpectrumBytes, null);
            }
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
        Volatile.Write(ref _lastRadioSpectrumBytes, null);
        Volatile.Write(ref _lastAiSpectrumBytes, null);
    }

    private readonly ArrayBufferWriter<byte> _spectrumWriterBuffer = new(256);

    private bool TrySerializeChangedSpectrumFrame(string type, float[] bands, ref byte[]? lastBytes, out byte[]? bytes)
    {
        _spectrumWriterBuffer.Clear();
        using var writer = new Utf8JsonWriter(_spectrumWriterBuffer);
        writer.WriteStartObject();
        writer.WriteString("type", type);
        writer.WriteStartArray("bands");
        int count = Math.Min(bands.Length, 48);
        for (int i = 0; i < count; i++)
            writer.WriteNumberValue(QuantizeSpectrumBand(bands[i]));
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        var span = _spectrumWriterBuffer.WrittenSpan;
        var prev = Volatile.Read(ref lastBytes);
        if (prev is not null && span.SequenceEqual(prev))
        {
            bytes = null;
            return false;
        }
        bytes = span.ToArray();
        Volatile.Write(ref lastBytes, bytes);
        return true;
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
            if (radioBands is { Length: > 0 } &&
                TrySerializeChangedSpectrumFrame("radio_spectrum", radioBands, ref _lastRadioSpectrumBytes, out var radioBytes) &&
                radioBytes is not null)
            {
                foreach (var (_, client) in _sockets)
                    client.EnqueueRadioSpectrum(radioBytes);
            }

            if (aiBands is { Length: > 0 } &&
                TrySerializeChangedSpectrumFrame("ai_spectrum", aiBands, ref _lastAiSpectrumBytes, out var aiBytes) &&
                aiBytes is not null)
            {
                foreach (var (_, client) in _sockets)
                    client.EnqueueAiSpectrum(aiBytes);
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
                        PauseRadioSpectrumTimerIfIdle();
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
                        PauseRadioSpectrumTimerIfIdle();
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

    private static FlightChecklistSnapshot MaskFlightChecklist(FlightChecklistSnapshot snap, bool hideCredits) =>
        StreamerPrivacyService.MaskFlightChecklist(snap, hideCredits);

    private static AstrophotographySnapshot BuildWebAstrophotographySnapshot(
        ShipState rawState,
        StreamerPrivacyService? privacy,
        bool hideLocation,
        string language) =>
        AstrophotographyService.Evaluate(rawState, language: language, hideLocation: hideLocation && privacy is not null);

}
