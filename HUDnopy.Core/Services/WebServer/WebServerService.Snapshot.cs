// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/WebServer/WebServerService.Snapshot.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: WebSocket /ws endpoint, real-time state snapshot builder, system map
//              projection, operations payload, and radio FFT spectrum broadcasts.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using HUDnopy.Models;
using HUDnopy.Localization;
using HUDnopy.Services.Integrations;

namespace HUDnopy.Services;

public partial class WebServerService
{
    private void MapWebSocketEndpoint(WebApplication app, WebAccessControl? access)
    {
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
                    ServerStatusChanged?.Invoke();

                    try
                    {
                        await SendToSocketAsync(client, BuildFullPayload());
                        var buffer = new byte[1024];
                        while (ws.State == WebSocketState.Open && !socketCts.IsCancellationRequested)
                        {
                            var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), socketCts.Token);
                            if (result.MessageType == WebSocketMessageType.Close)
                            {
                                await CloseReceivedWebSocketAsync(client, WebSocketCloseStatus.NormalClosure, "Closed", socketCts.Token);
                                break;
                            }
                            // Web HUD clients never transmit unsolicited WS data frames; close on violation.
                            await CloseReceivedWebSocketAsync(client, WebSocketCloseStatus.PolicyViolation, "Unsupported client frame", socketCts.Token);
                            break;
                        }
                    }
                    catch
                    {
                        // Client disconnected
                    }
                    finally
                    {
                        if (_sockets.TryRemove(id, out var removed))
                        {
                            removed.Dispose();
                            ServerStatusChanged?.Invoke();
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

        object links = new
        {
            edsyUrl = ShipLoadoutExportService.BuildEdsyUrl(loadoutJson),
            coriolisUrl = ShipLoadoutExportService.BuildCoriolisUrl(loadoutJson)
        };
        Volatile.Write(ref _cachedLoadoutLinks, new LoadoutLinksCache(loadoutJson, links));
        return links;
    }

    private IReadOnlyList<WishlistMaterialRow> GetCachedEngineeringWishlist(IReadOnlyList<string> blueprints, ShipState state)
    {
        string key = blueprints.Count == 0 ? "" : string.Join(",", blueprints);
        var cached = Volatile.Read(ref _cachedWishlist);
        if (cached is not null &&
            ReferenceEquals(cached.Mats, state.MaterialsInventory) &&
            ReferenceEquals(cached.Backpack, state.BackpackInventory) &&
            ReferenceEquals(cached.Locker, state.ShipLockerInventory) &&
            string.Equals(cached.BlueprintsKey, key, StringComparison.Ordinal))
            return cached.Rows;

        var rows = EngineeringWishlistService.Evaluate(blueprints, state);
        Volatile.Write(ref _cachedWishlist, new WishlistCache(state.MaterialsInventory, state.BackpackInventory, state.ShipLockerInventory, key, rows));
        return rows;
    }

    private object BuildFullPayload()
    {
        string language = _configService.Current.InterfaceLanguage;
        var state = _fileWatcher.State;
        List<string> blueprints;
        List<SurfaceBookmarkItem> surfaceBookmarksSnapshot;
        lock (ConfigService.StateSyncRoot)
        {
            blueprints = _configService.Current.EngineeringWishlistBlueprints?.ToList() ?? new List<string>();
            surfaceBookmarksSnapshot = _configService.Current.SurfaceBookmarks?.ToList() ?? new List<SurfaceBookmarkItem>();
        }
        var radioStatus = CockpitRadio?.GetStatus();
        string? radioNow = radioStatus is { IsPlaying: true } ? radioStatus.StationName : null;
        var resolvedDeckTabs = DeckLayoutService.BuildResolvedTabs(
            _configService.Current, _bindingsService, state, language, _configService.Current.HideUnassignedBindings);
        string autoContextDeckTabId = _configService.Current.AutoContextDeck
            ? (DeckLayoutService.ResolveAutoContextTabId(resolvedDeckTabs, state) ?? "")
            : "";

        return new
        {
            state,
            headerModules = HeaderTelemetry.Present(state, _configService.Current, language, radioNow),
            deckTranslations = DeckTranslations.ForLanguage(language),
            hideNavigationMenuText = _configService.Current.HideNavigationMenuText,
            navigationMenuPosition = _configService.Current.NavigationMenuPosition,
            missionExpiryWarningHours = _configService.Current.MissionExpiryWarningHours,
            missionExpiryCriticalHours = _configService.Current.MissionExpiryCriticalHours,
            sectionLanguage = language,
            sectionTranslations = SectionTranslations.ForLanguage(language),
            navigationTranslations = NavigationTranslations.ForLanguage(language),
            dashboardTranslations = DashboardTranslations.ForLanguage(language),
            coreAlertTranslations = CoreAlertTranslations.ForLanguage(language),
            tableHeaders = TableHeaderTranslations.ForLanguage(language),
            materialTranslations = MaterialTranslations.ForLanguage(language),
            flightTranslations = FlightTranslations.ForLanguage(language),
            onFootStatus = FlightTranslations.OnFootStatus(state, language),
            operationsTranslations = OperationsTranslations.ForLanguage(language),
            explorationTranslations = ExplorationTranslations.ForLanguage(language),
            inputTranslations = InputTranslations.ForLanguage(language),
            operationsView = BuildOperationsView(state, language),
            spanshView = GetSpanshView(language),
            spanshEnabled = _configService.Current.EnableSpanshSystemData,
            unifiedFactions = UnifiedDataMerger.BuildUnifiedFactions(state, state.WatchedBgsFactions, includeRemoteWatchlist: true),
            unifiedStations = UnifiedDataMerger.BuildUnifiedStations(state, _spanshSystemDataService.State.Snapshot),
            unifiedOnFoot = UnifiedDataMerger.BuildUnifiedOnFootInventory(state.BackpackInventory, state.ShipLockerInventory),
            unifiedCarrierInventory = UnifiedDataMerger.BuildUnifiedCarrierInventory(state.CarrierCargo, state.CarrierMarketOrders),
            enabledIntegrations = new
            {
                frontierCapi = _configService.Current.EnableFrontierCapi,
                eddn = _configService.Current.EnableEddnUpload,
                edsm = _configService.Current.EnableEdsmSync,
                inara = _configService.Current.EnableInaraSync,
                spansh = _configService.Current.EnableSpanshSystemData,
                eliteBgsWatchlist = _configService.Current.EnableEliteBgsWatchlist,
                ardentMarketApi = _configService.Current.EnableArdentMarketApi,
                edastroDssa = _configService.Current.EnableEdastroDssa,
                galpedia = _configService.Current.EnableGalpedia,
                canonnUpload = _configService.Current.EnableCanonnUpload,
                discord = _configService.Current.EnableDiscord
            },
            serviceHealth = ExternalServiceHealthEvaluator.Build(
                _configService.Current,
                state,
                _spanshSystemDataService,
                _communitySync,
                frontierCapi: _frontierCapi,
                eliteBgs: _eliteBgsWatchlist,
                ardent: _ardentMarket,
                edastroCanonn: _edastroCanonn,
                discord: _discord,
                galpedia: Galpedia,
                language: language),
            statusBarText = !string.IsNullOrWhiteSpace(_statusBarMessage)
                ? _statusBarMessage
                : SettingsTranslations.ForLanguage(language)["readyStatus"],
            diagnosticIssues = AppDiagnosticsLogger.GetRecentIssuesSnapshot()
                .Select(static i => new
                {
                    i.TimestampUtc,
                    i.Level,
                    i.Category,
                    i.Message,
                    i.Details,
                    i.Occurrences
                })
                .ToArray(),
            inaraSystemUrl = _configService.Current.EnableInaraSync && !string.IsNullOrWhiteSpace(state.CurrentSystem) && state.CurrentSystem != "---"
                ? CommunitySyncService.BuildInaraDeepLink("system", state.CurrentSystem)
                : "",
            surfaceBookmarks = surfaceBookmarksSnapshot,
            miningTargets = _configService.Current.MiningTargetMinerals ?? "",
            miningMinPercent = _configService.Current.MiningMinPercent,
            autoContextDeck = _configService.Current.AutoContextDeck,
            autoContextDeckTabId,
            deckTabs = resolvedDeckTabs,
            radioStatus = CockpitRadio?.GetStatus(),
            radioStations = CockpitRadio?.GetAllStations(),
            radioPresets = CockpitRadio?.GetPresetStations(),
            radioOptions = new
            {
                autoDuck = _configService.Current.RadioAutoDuckEnabled,
                squelch = _configService.Current.RadioSquelchEnabled,
                combatDuck = _configService.Current.RadioCombatDuckEnabled,
                witchspaceStatic = _configService.Current.RadioWitchspaceStaticEnabled
            },
            audioMixer = new
            {
                masterVolume = _configService.Current.AudioMasterVolumePercent,
                masterMuted = _configService.Current.AudioMasterMuted,
                voiceVolume = _configService.Current.AudioVoiceVolumePercent,
                voiceMuted = _configService.Current.AudioVoiceMuted,
                alertsVolume = _configService.Current.AlertSoundVolumePercent,
                alertsMuted = _configService.Current.AudioAlertsMuted,
                radioVolume = _configService.Current.RadioVolumePercent,
                radioMuted = _configService.Current.AudioRadioMuted,
                voiceDspMode = AudioPlaybackHelper.NormalizeVoiceDspMode(_configService.Current.AudioVoiceDspMode),
                rogerBeep = _configService.Current.AudioRogerBeepEnabled,
                deckClick = _configService.Current.AudioDeckClickEnabled
            },
            engineeringCatalog = StaticEngineeringCatalog,
            carrierView = GetCarrierView(state.Carrier, language),
            languageSettings = LanguageSettingsTranslations.ForLanguage(language),
            detailPopup = DetailPopupTranslations.ForLanguage(language),
            uiTranslations = new { diagIssuesTitle = SettingsTranslations.ForLanguage(language)["diagIssuesTitle"] },
            aiCopilotEnabled = _configService.Current.EnableAiCopilot,
            aiHandsFreeActive = IsDesktopAiHandsFreeActive,
            aiAutoDisableWhenNoMic = _configService.Current.AiAutoDisableWhenNoMic,
            aiRequireWakeWord = _configService.Current.AiRequireWakeWord,
            aiWakeWord = string.IsNullOrWhiteSpace(_configService.Current.AiWakeWord) ? "COVAS" : _configService.Current.AiWakeWord.Trim(),
            aiWakeWordFollowUpEnabled = _configService.Current.AiWakeWordFollowUpEnabled,
            aiWakeWordFollowUpSeconds = Math.Clamp(_configService.Current.AiWakeWordFollowUpSeconds, 5, 60),
            pendingAiProposals = _aiCopilot.GetPendingConfigProposals(),
            presetName = _bindingsService.UsingDefaultBindings ? DeckTranslations.ForLanguage(language)["defaultProfile"] : _bindingsService.ActivePresetName,
            alerts = _alertService.Alerts,
            activeAlerts = _alertService.ActiveAlerts,
            alertToastDurationSeconds = Math.Clamp(_configService.Current.AlertToastDurationSeconds, 3, 15),
            bannerAlertIds = SnapshotBannerAlertIds(_configService.Current.AlertPreferences),
            galaxyStatus = _galaxyStatus.Current,
            landingPad = state.AssignedLandingPad is int pad && pad > 0
                ? BuildLandingPadWebView(pad, state.AssignedLandingStation, state.AssignedLandingStationType, state.CurrentSystem, language)
                : null,
            systemMap = GetCachedSystemMap(state.ExplorationBodies, state.CurrentSystem),
            loadoutLinks = GetCachedLoadoutLinks(state.LastLoadoutJson),
            engineeringWishlist = GetCachedEngineeringWishlist(blueprints, state),
            galnetArticles = GetCachedGalnetArticles(),
            galpedia = Galpedia is null ? null : new
            {
                isLoading = Galpedia.IsLoading,
                entry = Galpedia.CurrentEntry
            },
            appVersion = HttpClientHeaderDefaults.ProductVersion
        };
    }

    private static string[] SnapshotBannerAlertIds(Dictionary<string, AlertChannelPreferences>? preferences)
    {
        if (preferences is null)
            return Array.Empty<string>();
        lock (ConfigService.StateSyncRoot)
        {
            return preferences
                .Where(static kv => kv.Value is not null &&
                                    kv.Value.VisualEnabled &&
                                    string.Equals(AlertChannelPreferences.NormalizeVisualStyle(kv.Value.VisualStyle), "banner", StringComparison.Ordinal))
                .Select(static kv => kv.Key)
                .ToArray();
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

    private object BuildOperationsView(ShipState state, string language)
    {
        var culture = System.Globalization.CultureInfo.GetCultureInfo(language);
        string progress = state.Colonisation.ConstructionProgress.HasValue
            ? $"{(state.Colonisation.ConstructionProgress.Value * 100).ToString("0.#", culture)}%"
            : "---";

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

        int currentMinute = DateTimeOffset.UtcNow.Minute;
        var missionsCache = Volatile.Read(ref _cachedMissionsView);
        if (missionsCache is null ||
            !ReferenceEquals(missionsCache.Source, state.ActiveMissions) ||
            !string.Equals(missionsCache.Language, language, StringComparison.Ordinal) ||
            (state.ActiveMissions.Count > 0 && missionsCache.Minute != currentMinute))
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

    public async Task BroadcastStateAsync()
    {
        if (!IsRunning || _sockets.IsEmpty) return;

        Interlocked.Exchange(ref _broadcastRequested, 1);
        if (Interlocked.CompareExchange(ref _broadcastRunning, 1, 0) != 0)
            return;

        while (true)
        {
            try
            {
                while (Interlocked.Exchange(ref _broadcastRequested, 0) == 1)
                {
                    if (!IsRunning || _sockets.IsEmpty) break;

                    byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(BuildFullPayload());
                    var prevBytes = Volatile.Read(ref _lastBroadcastBytes);
                    if (prevBytes is not null && bytes.AsSpan().SequenceEqual(prevBytes))
                        continue;
                    Volatile.Write(ref _lastBroadcastBytes, bytes);

                    var snapshot = _sockets.ToArray();
                    if (snapshot.Length == 0) break;

                    // Broadcast in parallel with per-socket locks and individual send timeouts so a slow client never stalls others
                    var sendTasks = new Task[snapshot.Length];
                    for (int i = 0; i < snapshot.Length; i++)
                    {
                        var (id, client) = snapshot[i];
                        sendTasks[i] = SendBytesToClientAsync(id, client, bytes);
                    }
                    await Task.WhenAll(sendTasks);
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
                !_sockets.IsEmpty &&
                Interlocked.CompareExchange(ref _broadcastRunning, 1, 0) == 0)
            {
                continue;
            }
            break;
        }
    }

    private void OnRadioStatusChanged(RadioStatusSnapshot status) => _ = BroadcastStateAsync();

    private void StartRadioSpectrumTimer()
    {
        if (CockpitRadio is not null && !_radioSubscribed)
        {
            _radioSubscribed = true;
            CockpitRadio.StatusChanged += OnRadioStatusChanged;
        }
        _radioSpectrumTimer?.Dispose();
        _radioSpectrumTimer = new System.Threading.Timer(
            _ => _ = BroadcastRadioSpectrumFrameAsync(),
            null,
            TimeSpan.FromMilliseconds(250),
            TimeSpan.FromMilliseconds(85));
    }

    private void StopRadioSpectrumTimer()
    {
        if (CockpitRadio is not null && _radioSubscribed)
        {
            _radioSubscribed = false;
            CockpitRadio.StatusChanged -= OnRadioStatusChanged;
        }
        _radioSpectrumTimer?.Dispose();
        _radioSpectrumTimer = null;
    }

    private async Task BroadcastRadioSpectrumFrameAsync()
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
            var snapshot = _sockets.ToArray();
            if (snapshot.Length == 0)
                return;

            if (radioBands is { Length: > 0 })
            {
                int[] pct = new int[radioBands.Length];
                for (int i = 0; i < radioBands.Length; i++)
                    pct[i] = Math.Clamp((int)Math.Round(radioBands[i] * 100f), 0, 100);
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(
                    new SpectrumBroadcastDto("radio_spectrum", pct),
                    CoreJsonContext.Default.SpectrumBroadcastDto);
                await Task.WhenAll(snapshot.Select(kv => SendBytesToClientAsync(kv.Key, kv.Value, bytes)));
            }

            if (aiBands is { Length: > 0 })
            {
                int[] pct = new int[aiBands.Length];
                for (int i = 0; i < aiBands.Length; i++)
                    pct[i] = Math.Clamp((int)Math.Round(aiBands[i] * 100f), 0, 100);
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(
                    new SpectrumBroadcastDto("ai_spectrum", pct),
                    CoreJsonContext.Default.SpectrumBroadcastDto);
                await Task.WhenAll(snapshot.Select(kv => SendBytesToClientAsync(kv.Key, kv.Value, bytes)));
            }
        }
        catch { /* non-fatal visualizer tick */ }
        finally
        {
            Interlocked.Exchange(ref _spectrumBroadcastBusy, 0);
        }
    }

    private async Task SendBytesToClientAsync(Guid id, WebSocketClient client, byte[] bytes)
    {
        if (client.Socket.State != WebSocketState.Open)
        {
            if (_sockets.TryRemove(id, out var closedClient))
            {
                try { closedClient.Socket.Abort(); } catch { }
                closedClient.Dispose();
                ServerStatusChanged?.Invoke();
            }
            return;
        }

        using var sendTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        bool locked = false;
        bool removeClient = false;
        try
        {
            await client.SendLock.WaitAsync(sendTimeout.Token);
            locked = true;
            if (client.Socket.State != WebSocketState.Open)
            {
                removeClient = true;
                return;
            }
            await client.Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, sendTimeout.Token);
        }
        catch
        {
            removeClient = true;
        }
        finally
        {
            if (locked)
            {
                try { client.SendLock.Release(); } catch (ObjectDisposedException) { }
            }
            if (removeClient && _sockets.TryRemove(id, out var removedClient))
            {
                try { removedClient.Socket.Abort(); } catch { }
                removedClient.Dispose();
                ServerStatusChanged?.Invoke();
            }
        }
    }

    private static async Task SendToSocketAsync(WebSocketClient client, object payload)
    {
        if (client.Socket.State != WebSocketState.Open) return;
        using var sendTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.SendLock.WaitAsync(sendTimeout.Token);
        try
        {
            if (client.Socket.State != WebSocketState.Open) return;

            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
            await client.Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, sendTimeout.Token);
        }
        finally
        {
            try { client.SendLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

}
