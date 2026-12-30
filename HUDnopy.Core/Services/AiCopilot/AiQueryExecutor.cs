// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/AiCopilot/AiQueryExecutor.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Two-step ReAct [[QUERY:...]] resolution, short-TTL query caching,
//              and analytical local/remote telemetry report builders.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;
using HUDnopy.Services.Integrations;

namespace HUDnopy.Services.AiCopilot;

/// <summary>
/// Optional read-only service accessors supplied by <see cref="AiCopilotService"/> to <see cref="AiQueryExecutor"/>.
/// </summary>
internal sealed record AiQueryDependencies(
    BindingsService? Bindings = null,
    Func<FlightSafetyCopilotService?>? GetFlightSafety = null,
    Func<CanopyBreachProtocolService?>? GetCanopyBreach = null,
    Func<GroundConflictZoneService?>? GetGroundCz = null,
    Func<SessionLedgerService?>? GetSessionLedger = null,
    Func<TacticalEncounterService?>? GetTacticalEncounters = null,
    Func<OutfittingBuildComparatorService?>? GetOutfittingComparator = null,
    Func<RebuyAuditService?>? GetRebuyAudit = null,
    Func<ShipAutonomyService?>? GetShipAutonomy = null,
    Func<RavenColonialService?>? GetRavenColonial = null,
    Func<WingSyncService?>? GetWingSync = null,
    Func<BindsProfileLauncherService?>? GetBindsLauncher = null,
    Func<ScreenshotManagerService?>? GetScreenshotManager = null,
    Func<FlightRecorderService?>? GetFlightRecorder = null,
    Func<SystemHealthMonitorService?>? GetSystemHealth = null,
    Func<FlightChecklistService?>? GetFlightChecklist = null,
    Func<PlanetaryNavigationAssistService?>? GetPlanetaryNav = null,
    Func<RouteFeederService?>? GetRouteFeeder = null,
    Func<BuckyballTimerService?>? GetBuckyballTimer = null,
    Func<CarrierOperationsAnalyticsService?>? GetCarrierAnalytics = null,
    Func<ShipIntegrityService?>? GetShipIntegrity = null,
    Func<AsteroidRespawnService?>? GetAsteroidRespawns = null,
    Func<SmugglingAndRareGoodsService?>? GetSmugglingAndRareGoods = null,
    Func<FieldNotesService?>? GetFieldNotes = null,
    Func<AntiXenoTacticalService?>? GetAntiXenoTactical = null,
    Func<NotorietyTrackerService?>? GetNotorietyTracker = null,
    Func<SlfCrewTrackerService?>? GetSlfCrewTracker = null,
    Func<CombatPostMortemService?>? GetCombatPostMortem = null,
    Func<AfkGuardianService?>? GetAfkGuardian = null,
    Func<CqcTrackerService?>? GetCqcTracker = null,
    Func<CommsHubService?>? GetCommsHub = null,
    Func<CodexTrackerService?>? GetCodexTracker = null,
    Func<LoreRadarService?>? GetLoreRadar = null,
    Func<CadetTutorService?>? GetCadetTutor = null,
    Func<CommanderProfileService?>? GetCommanderProfiles = null,
    Func<SpecializedVisionService?>? GetSpecializedVision = null,
    Func<JournalArchiverService?>? GetJournalArchiver = null,
    Func<HeadTrackingService?>? GetHeadTracking = null);

/// <summary>
/// Executes read-only [[QUERY:...]] directives emitted by COVAS, caches remote query results for 60s,
/// and produces structured telemetry/inventory/fleet/integration reports without owning any <c>HttpClient</c>.
/// </summary>
internal sealed class AiQueryExecutor
{
    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly SpanshSystemDataService _spanshService;
    private readonly CommunitySyncService _communitySync;
    private readonly GalaxyStatusService _galaxyStatus;
    private readonly IAiProviderClient _providerClient;
    private readonly EliteBgsWatchlistService? _eliteBgsWatchlist;
    private readonly ArdentMarketService? _ardentMarket;
    private readonly EdastroCanonnService? _edastroCanonn;
    private readonly DiscordIntegrationService? _discord;
    private readonly FrontierCapiService? _frontierCapi;
    private readonly AlertService? _alertService;
    private readonly Func<GalpediaService?> _getGalpedia;
    private readonly Func<CockpitRadioService?> _getCockpitRadio;
    private readonly Func<string?> _getWebHudStatus;
    private readonly Action<string> _onCopySystem;
    private readonly Func<SpanshFactionsDumpService?>? _getSpanshFactionsDump;
    private readonly Action? _onLlmTurn;
    private readonly Func<StreamerPrivacyService?>? _getStreamerPrivacy;
    private readonly AiQueryDependencies _deps;

    private readonly Lock _queryCacheLock = new();
    private readonly Dictionary<string, (DateTimeOffset ExpiresUtc, string Result)> _queryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _externalQueryLock = new();
    private string _lastExternalQuerySummary = "";
    private DateTimeOffset _lastExternalQueryUtc = DateTimeOffset.MinValue;

    private static readonly FrozenSet<string> CacheableRemoteQueries = new[]
    {
        "SYSTEM", "EDSM_TRAFFIC", "EDSM_DISTANCE", "EDSM_DISCOVERY", "EDSM_STATIONS", "EDSM_NEARBY",
        "SPANSH", "SPANSH_BODIES", "SPANSH_CARRIERS", "SPANSH_TRADE", "SPANSH_MINING",
        "ARDENT", "CARGO_BEST_SELL", "DSSA", "BGS", "INARA", "COMMUNITY_GOALS"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public AiQueryExecutor(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        SpanshSystemDataService spanshService,
        CommunitySyncService communitySync,
        GalaxyStatusService galaxyStatus,
        IAiProviderClient providerClient,
        EliteBgsWatchlistService? eliteBgsWatchlist,
        ArdentMarketService? ardentMarket,
        EdastroCanonnService? edastroCanonn,
        DiscordIntegrationService? discord,
        FrontierCapiService? frontierCapi,
        AlertService? alertService,
        Func<GalpediaService?> getGalpedia,
        Func<CockpitRadioService?> getCockpitRadio,
        Func<string?> getWebHudStatus,
        Action<string> onCopySystem,
        Func<SpanshFactionsDumpService?>? getSpanshFactionsDump = null,
        Action? onLlmTurn = null,
        Func<StreamerPrivacyService?>? getStreamerPrivacy = null,
        AiQueryDependencies? deps = null)
    {
        _configService = configService;
        _fileWatcher = fileWatcher;
        _spanshService = spanshService;
        _communitySync = communitySync;
        _galaxyStatus = galaxyStatus;
        _providerClient = providerClient;
        _eliteBgsWatchlist = eliteBgsWatchlist;
        _ardentMarket = ardentMarket;
        _edastroCanonn = edastroCanonn;
        _discord = discord;
        _frontierCapi = frontierCapi;
        _alertService = alertService;
        _getGalpedia = getGalpedia;
        _getCockpitRadio = getCockpitRadio;
        _getWebHudStatus = getWebHudStatus;
        _onCopySystem = onCopySystem;
        _getSpanshFactionsDump = getSpanshFactionsDump;
        _onLlmTurn = onLlmTurn;
        _getStreamerPrivacy = getStreamerPrivacy;
        _deps = deps ?? new AiQueryDependencies();
    }

    private StreamerPrivacySettings? GetPrivacySettingsSnapshot() =>
        _getStreamerPrivacy?.Invoke()?.GetSettingsSnapshot();

    private bool IsPrivacyDesktopActive(out StreamerPrivacySettings settings)
    {
        if (GetPrivacySettingsSnapshot() is { } ps && StreamerPrivacyService.ShouldRedact(ps, "desktop"))
        {
            settings = ps;
            return true;
        }
        settings = default;
        return false;
    }

    private ShipState GetEffectiveState(out bool privacyActive, out StreamerPrivacySettings privacy)
    {
        var raw = _fileWatcher.State;
        if (_getStreamerPrivacy?.Invoke() is { } sp)
        {
            privacy = sp.GetSettingsSnapshot();
            if (StreamerPrivacyService.ShouldRedact(privacy, "desktop"))
            {
                privacyActive = true;
                return sp.CreateSanitizedSnapshot(raw, privacy, "desktop");
            }
        }
        else
        {
            privacy = default;
        }
        privacyActive = false;
        return raw;
    }

    internal string? GetRecentExternalQuerySummary()
    {
        if (IsPrivacyDesktopActive(out var ps) && (ps.HideLocation || ps.HideCarrier || ps.HideTargetsAndCmdr || ps.HideCredits))
            return null;

        lock (_externalQueryLock)
        {
            if (!string.IsNullOrWhiteSpace(_lastExternalQuerySummary) &&
                DateTimeOffset.UtcNow - _lastExternalQueryUtc <= TimeSpan.FromMinutes(5))
            {
                return AiTextUtilities.StripInternalTags(_lastExternalQuerySummary);
            }
        }
        return null;
    }

    private static string SanitizeExternalText(string? raw, int maxChars = 1200)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        string stripped = AiTextUtilities.StripInternalTags(raw);
        return stripped.Length > maxChars ? AiTextUtilities.Truncate(stripped, maxChars) : stripped;
    }

    private static bool IsNonCacheableResult(string? result)
    {
        if (string.IsNullOrWhiteSpace(result))
            return true;

        return result.StartsWith("Error", StringComparison.OrdinalIgnoreCase)
            || result.Contains("disabled in Settings", StringComparison.OrdinalIgnoreCase)
            || result.Contains("desactivado en Ajustes", StringComparison.OrdinalIgnoreCase)
            || result.Contains("no está conectado", StringComparison.OrdinalIgnoreCase)
            || result.Contains("Could not ", StringComparison.OrdinalIgnoreCase)
            || result.Contains("No EDSM ", StringComparison.OrdinalIgnoreCase)
            || result.Contains(" HTTP ", StringComparison.OrdinalIgnoreCase)
            || result.Contains("cooling down", StringComparison.OrdinalIgnoreCase)
            || result.Contains(" error ", StringComparison.OrdinalIgnoreCase)
            || result.Contains("cancelled", StringComparison.OrdinalIgnoreCase)
            || result.Contains("disposed", StringComparison.OrdinalIgnoreCase)
            || result.Contains("unavailable", StringComparison.OrdinalIgnoreCase)
            || result.Contains("vacío", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Executes up to 3 read-only [[QUERY:...]] requests emitted by the LLM and performs one follow-up turn
    /// so COVAS can reason over real live data and give a natural spoken answer.
    /// </summary>
    internal async Task<string> ResolveQueriesAndFollowUpAsync(
        AppConfig cfg,
        string systemPrompt,
        List<(string Role, string Content)> baseMessages,
        string firstReply,
        SentenceStreamSpeaker? streamSpeaker = null,
        CancellationToken ct = default,
        int? maxTokensOverride = null)
    {
        var rawMatches = AiTextUtilities.QueryCaptureRegex().Matches(firstReply);
        if (rawMatches.Count == 0)
            return AiTextUtilities.QueryTagRegex().Replace(firstReply, "").Trim();

        int count = Math.Min(rawMatches.Count, 3);
        var parsedQueries = new (string Kind, string Param)[count];
        var tasks = new Task<string>[count];
        for (int i = 0; i < count; i++)
        {
            var m = rawMatches[i];
            string kind = m.Groups[1].Value.Trim().ToUpperInvariant();
            string param = m.Groups[2].Success ? AiTextUtilities.TrimOuterQuotes(m.Groups[2].Value) : "";
            parsedQueries[i] = (kind, param);
            tasks[i] = ExecuteQueryAsync(kind, param, ct);
        }

        string[] results = await Task.WhenAll(tasks);
        ct.ThrowIfCancellationRequested();

        var sb = new StringBuilder();
        sb.AppendLine("[RESULTADOS DE CONSULTA EN VIVO]");
        for (int i = 0; i < count; i++)
            sb.AppendLine($"- {parsedQueries[i].Kind}({parsedQueries[i].Param}): {results[i]}");
        sb.AppendLine("Responde ahora directamente al comandante usando estos datos exactos, sin emitir nuevas etiquetas [[QUERY:...]].");

        var followUpMessages = new List<(string Role, string Content)>(baseMessages)
        {
            ("assistant", firstReply),
            ("user", sb.ToString())
        };

        _onLlmTurn?.Invoke();
        var (ok, secondReply) = await _providerClient.SendTextRequestAsync(cfg, systemPrompt, followUpMessages, thinkingBudget: 0, streamSpeaker: streamSpeaker, ct: ct, maxTokensOverride: maxTokensOverride);
        if (!ok || string.IsNullOrWhiteSpace(secondReply))
            return string.Join("\n", results);

        return AiTextUtilities.QueryTagRegex().Replace(secondReply, "").Trim();
    }

    private async Task<string> ExecuteQueryAsync(string kind, string param, CancellationToken ct = default)
    {
        var rawState = _fileWatcher.State;
        var stSnap = GetEffectiveState(out bool privacyActive, out var privacy);
        bool hideLocation = privacyActive && privacy.HideLocation;
        bool hideCredits = privacyActive && privacy.HideCredits;
        bool hideCmdr = privacyActive && privacy.HideTargetsAndCmdr;
        bool isRemote = CacheableRemoteQueries.Contains(kind);
        string upperKind = kind.ToUpperInvariant();
        string cacheKey = "";
        if (isRemote && !privacyActive)
        {
            string extraScope = upperKind switch
            {
                "CARGO_BEST_SELL" => stSnap.CargoInventory.OrderByDescending(static c => c.Count).FirstOrDefault() is { } topCargo
                    ? $"|{topCargo.Name}:{topCargo.Count}"
                    : "|empty",
                "SPANSH_TRADE" => $"|{stSnap.StationName}|{stSnap.CargoCapacity}",
                _ => ""
            };
            cacheKey = $"{upperKind}|{param.Trim()}|{stSnap.CurrentSystem}{extraScope}";
            lock (_queryCacheLock)
            {
                if (_queryCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresUtc > DateTimeOffset.UtcNow)
                    return cached.Result;
            }
        }

        bool isLocationAnchoredEmpty = string.IsNullOrWhiteSpace(param) ||
            param.Trim().Equals("now", StringComparison.OrdinalIgnoreCase);
        bool isEdsmDistanceImplicitOrigin = upperKind == "EDSM_DISTANCE" &&
            (!param.Contains('|', StringComparison.Ordinal) || string.IsNullOrWhiteSpace(param.Split('|', 2)[0]));
        bool isEdsmNearbyImplicitOrigin = upperKind == "EDSM_NEARBY" &&
            string.IsNullOrWhiteSpace(param.Split(['|', ':'], 2, StringSplitOptions.TrimEntries)[0]);

        try
        {
            ct.ThrowIfCancellationRequested();
            if (hideLocation &&
                (upperKind is "SPANSH" or "SPANSH_BODIES" or "SPANSH_CARRIERS" or "SPANSH_TRADE" or "SPANSH_MINING" or
                              "DSSA" or "ARDENT" or "CARGO_BEST_SELL" or "BGS" or "SPANSH_SYSTEM" ||
                 isEdsmDistanceImplicitOrigin ||
                 isEdsmNearbyImplicitOrigin ||
                 (upperKind is "SYSTEM" or "EDSM_TRAFFIC" or "EDSM_DISTANCE" or "EDSM_DISCOVERY" or "EDSM_STATIONS" or "EDSM_NEARBY" or "GALPEDIA" &&
                  isLocationAnchoredEmpty)))
            {
                return $"Consulta {upperKind} ocultada por Modo Streamer Privacy (ubicación protegida).";
            }
            if (hideCmdr && upperKind == "INARA")
                return "Consulta INARA ocultada por Modo Streamer Privacy (identidad protegida).";

            (bool Cacheable, string Result) outcome = upperKind switch
            {
                "MATERIAL" => (false, QueryMaterialInventory(param, stSnap)),
                "EXPLORATION" => (false, QueryExplorationReport(param, stSnap)),
                "MISSIONS" => (false, QueryMissionsReport(param, stSnap)),
                "REPORT" => (false, QueryOperationalReport(param, stSnap)),
                "PROFILE" => (false, QueryProfileReport(param, stSnap)),
                "FLEET" => (false, QueryFleetReport(param, stSnap)),
                "CARGO_PROFIT" => (false, QueryCargoProfitReport(stSnap)),
                "WISHLIST" => (false, QueryWishlistReport(stSnap)),
                "SURFACE" => (false, QuerySurfaceReport(stSnap)),
                "PASSENGERS" => (false, QueryPassengersReport(stSnap)),
                "SERVER" => (false, QueryServerAndIntegrationsStatus()),
                "ALERTS" => (false, privacyActive
                    ? StreamerPrivacyService.RedactFreeText(QueryActiveAlertsReport(), rawState, privacy, "desktop")
                    : QueryActiveAlertsReport()),
                "LANDING_PAD" => (false, QueryLandingPadReport(stSnap)),
                "FUEL_EMERGENCY" => (false, await QueryFuelEmergencyAsync(ct).ConfigureAwait(false)),
                "EXPEDITION" => (hideLocation || hideCredits)
                    ? (false, "Resumen de expedición ocultado por Modo Streamer Privacy.")
                    : (false, await QueryExpeditionSummaryAsync(ct).ConfigureAwait(false)),
                "WEB_HUD" => (false, QueryWebHudStatus()),
                "COMMUNITY_GOALS" => await QueryCommunityGoalsAsync(ct).ConfigureAwait(false),
                "SPANSH_SYSTEM" => (false, QuerySpanshSystemDump()),
                "SYSTEM" => await QueryEdsmSystemOutcomeAsync(param, hideLocation, ct).ConfigureAwait(false),
                "EDSM_TRAFFIC" => await QueryEdsmTrafficAsync(param, ct).ConfigureAwait(false),
                "EDSM_DISTANCE" => await QueryEdsmDistanceAsync(param, ct).ConfigureAwait(false),
                "EDSM_DISCOVERY" => await QueryEdsmDiscoveryAsync(param, ct).ConfigureAwait(false),
                "EDSM_STATIONS" => await QueryEdsmStationsOutcomeAsync(param, ct).ConfigureAwait(false),
                "EDSM_NEARBY" => await QueryEdsmNearbyOutcomeAsync(param, ct).ConfigureAwait(false),
                "SPANSH" => await QuerySpanshNearestAsync(param, ct).ConfigureAwait(false),
                "SPANSH_BODIES" => await QuerySpanshBodiesAsync(param, ct).ConfigureAwait(false),
                "SPANSH_CARRIERS" => await QuerySpanshCarriersAsync(param, ct).ConfigureAwait(false),
                "SPANSH_TRADE" => await QuerySpanshTradeLiveAsync(ct).ConfigureAwait(false),
                "SPANSH_MINING" => await QuerySpanshMiningLiveAsync(param, ct).ConfigureAwait(false),
                "ARDENT" => await QueryArdentMarketAsync(param, ct).ConfigureAwait(false),
                "CARGO_BEST_SELL" => await QueryCargoBestSellArdentAsync(ct).ConfigureAwait(false),
                "DSSA" => await QueryDssaNearestAsync(ct).ConfigureAwait(false),
                "BGS" => await QueryEliteBgsWatchlistAsync(ct).ConfigureAwait(false),
                "FACTION" => (false, QuerySpanshFactionReport(param)),
                "INARA" => await QueryInaraReadAsync(param, ct).ConfigureAwait(false),
                "LOGBOOK" => (hideLocation || hideCredits)
                    ? (false, "Bitácora ocultada por Modo Streamer Privacy.")
                    : (false, privacyActive
                        ? StreamerPrivacyService.RedactFreeText(
                            SanitizeExternalText(await ExpeditionAnalyticsService.QueryLogbookAsync(_configService.Current.JournalFolderPath, param, commanderFidFilter: rawState.CommanderFid, ct: ct, language: _configService.Current.InterfaceLanguage).ConfigureAwait(false)),
                            rawState, privacy, "desktop")
                        : SanitizeExternalText(await ExpeditionAnalyticsService.QueryLogbookAsync(_configService.Current.JournalFolderPath, param, commanderFidFilter: rawState.CommanderFid, ct: ct, language: _configService.Current.InterfaceLanguage).ConfigureAwait(false))),
                "CAPI_JOURNAL" => (hideLocation || hideCredits)
                    ? (false, "Historial cAPI ocultado por Modo Streamer Privacy.")
                    : (false, privacyActive
                        ? StreamerPrivacyService.RedactFreeText(
                            SanitizeExternalText(await QueryCapiJournalHistoryAsync(param, ct).ConfigureAwait(false)),
                            rawState, privacy, "desktop")
                        : SanitizeExternalText(await QueryCapiJournalHistoryAsync(param, ct).ConfigureAwait(false))),
                "STATION" => (false, SanitizeExternalText(await QueryStationSnapshotAsync(param, stSnap, allowEdsmFallback: !hideLocation, ct: ct).ConfigureAwait(false))),
                "SYNTHESIS" => (false, QuerySynthesisReadiness()),
                "ODYSSEY_GEAR" => (false, QueryOdysseyGearReport(stSnap)),
                "EXOBIO_VALUE" => (false, QueryExobioAndCartoValueReport(stSnap)),
                "RECENT_EVENTS" => (false, QueryRecentEventsReport(param, stSnap)),
                "GALPEDIA" => (false, await QueryGalpediaAsync(param, ct).ConfigureAwait(false)),
                "LOADOUT" => (false, QueryShipLoadoutModules(param, stSnap)),
                "TARGET" => (false, QueryCurrentTargetReport(stSnap)),
                "SERVICES_HEALTH" => (false, QueryServicesHealthReport(stSnap)),
                "RADIO" => (false, QueryRadioStatusReport()),
                "BOOKMARKS" => (false, QueryBookmarksAndNotesReport(stSnap)),
                "FLIGHT_SAFETY" => (false, QueryFlightSafetyAndSar(rawState, stSnap, hideLocation)),
                "EMERGENCY" => (false, QueryEmergencyRescue(stSnap, hideLocation)),
                "GROUND_CZ" => (false, QueryGroundCz(hideLocation, hideCredits)),
                "TACTICAL_ENCOUNTERS" => (false, QueryTacticalEncounters(param, hideLocation, hideCmdr)),
                "BUILD_COMPARE" => (false, QueryBuildComparator(hideLocation)),
                "AT_RISK" => (false, QueryAtRiskCapital(stSnap, hideCredits)),
                "JUMP_SANDBOX" => (false, QueryJumpSandbox(param, stSnap)),
                "WING_SYNC" => (false, QueryWingSync(hideLocation, hideCmdr)),
                "CONTROLS" => (false, QueryControlsTrainer(param)),
                "RAVEN_COLONIAL" => (false, QueryRavenColonial(stSnap, hideLocation)),
                "SURFACE_GUIDE" => (false, QuerySurfaceGuide(param, stSnap)),
                "SYSTEM_HEALTH" => (false, QuerySystemHealthAndRecorder(hideLocation)),
                "AUTONOMY" => (false, QueryShipAutonomy(stSnap)),
                "QUICK_FLIP" => (false, QueryStationQuickFlip(stSnap, hideLocation, hideCredits)),
                "PAD_GUARD" => (false, QueryPadSizeGuard(stSnap, hideLocation)),
                "BULK_TAX" => (false, QueryBulkSalesTax(stSnap, hideLocation, hideCredits)),
                "STORED_MODULES" => (false, QueryStoredModulesOptimizer(stSnap, hideLocation)),
                "ASTROPHOTOGRAPHY" => (false, QueryAstrophotography(stSnap, hideLocation)),
                "UNLOCK_ROADMAP" => (false, QueryUnlockRoadmap(stSnap)),
                "RARE_GOODS" => (false, QueryRareGoods(stSnap, hideLocation)),
                "FLIGHT_OPS" => (false, QueryFlightOps(param, hideLocation)),
                "SHIP_CARE" => (false, QueryShipCare(param, hideLocation, privacyActive && privacy.HideCarrier, hideCmdr, hideCredits)),
                "COMBAT_EXT" => (false, QueryCombatExtended(param, rawState, hideLocation, hideCmdr, hideCredits)),
                "LORE_CODEX" => (false, QueryLoreAndCodex(param, hideLocation, hideCmdr, hideCredits)),
                _ => (false, $"Consulta no soportada: {kind}")
            };

            string result = outcome.Result;
            if (isRemote && !privacyActive && outcome.Cacheable && !IsNonCacheableResult(result))
            {
                var now = DateTimeOffset.UtcNow;
                lock (_queryCacheLock)
                {
                    if (_queryCache.Count > 40)
                    {
                        foreach (var kv in _queryCache)
                        {
                            if (kv.Value.ExpiresUtc <= now)
                                _queryCache.Remove(kv.Key);
                        }
                        if (_queryCache.Count > 40)
                            _queryCache.Clear();
                    }
                    _queryCache[cacheKey] = (now.AddSeconds(60), result);
                }
                lock (_externalQueryLock)
                {
                    _lastExternalQuerySummary = $"{upperKind}({param}): {AiTextUtilities.Truncate(result, 420)}";
                    _lastExternalQueryUtc = now;
                }
            }

            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("AI.Query", $"Live query '{kind}' failed: {ex.Message}");
            return $"Error en consulta {kind}: {ex.Message}";
        }
    }

    private string QuerySynthesisReadiness() =>
        BuildSynthesisReadinessReport(_fileWatcher.State.MaterialsInventory);

    internal static string BuildSynthesisReadinessReport(IReadOnlyList<MaterialItem> inventory)
    {
        if (inventory is null || inventory.Count == 0)
            return "Inventario de materiales vacío o aún no cargado.";

        var counts = SynthesisAdvisorService.BuildMaterialCounts(inventory);
        int CountOf(string name) => counts.TryGetValue(name, out int count) ? count : 0;

        int Craftable(params ReadOnlySpan<(string Mat, int Req)> reqs)
        {
            int min = int.MaxValue;
            foreach (var (mat, req) in reqs)
            {
                int count = CountOf(mat) / req;
                if (count < min) min = count;
            }
            return min == int.MaxValue ? 0 : min;
        }

        int fsdBasic = Craftable(("carbon", 1), ("vanadium", 1), ("germanium", 1));
        int fsdStd = Craftable(("vanadium", 1), ("germanium", 1), ("cadmium", 2), ("niobium", 1));
        int fsdPrem = Craftable(("carbon", 1), ("germanium", 1), ("arsenic", 1), ("niobium", 3), ("yttrium", 1), ("polonium", 1));
        int lifeSupport = Craftable(("iron", 2), ("nickel", 1));
        int afmuBasic = Craftable(("nickel", 2), ("zinc", 2), ("chromium", 2), ("vanadium", 3));
        int srvRefuel = Craftable(("sulphur", 1), ("phosphorus", 1));
        int srvRepair = Craftable(("iron", 2), ("nickel", 1));
        int limpets = Craftable(("iron", 10), ("nickel", 10));

        return $"Síntesis disponibles — Inyección FSD: Básica ×{fsdBasic}, Estándar ×{fsdStd}, Premium ×{fsdPrem} | Soporte vital O2: ×{lifeSupport} | Recarga AFMU básica: ×{afmuBasic} | SRV combustible: ×{srvRefuel}, reparación: ×{srvRepair} | Drones (×4): ×{limpets}.";
    }

    private async Task<string> QueryCapiJournalHistoryAsync(string dateParam, CancellationToken ct = default)
    {
        if (_frontierCapi is null || !_configService.Current.EnableFrontierCapi || !_frontierCapi.IsConnected)
            return "Frontier cAPI no está conectado o activado en Ajustes -> Integraciones.";

        DateTime? targetDate = null;
        if (!string.IsNullOrWhiteSpace(dateParam) &&
            !dateParam.Equals("today", StringComparison.OrdinalIgnoreCase) &&
            DateTime.TryParseExact(dateParam.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            targetDate = parsed.Date;
        }

        var (_, _, msg) = await _frontierCapi.FetchJournalHistoryAsync(targetDate, ct).ConfigureAwait(false);
        return SanitizeExternalText(msg);
    }

    private static long SaturatingSum<T>(IEnumerable<T> source, Func<T, long> selector)
    {
        long total = 0;
        foreach (var item in source)
        {
            long val = selector(item);
            if (val > 0)
                total = JournalEventHelpers.SaturatingAdd(total, val, 0, 0);
        }
        return total;
    }

    internal string QueryOdysseyGearReport(ShipState? stateOverride = null)
    {
        var s = stateOverride ?? _fileWatcher.State;
        var bp = s.BackpackInventory ?? new List<BackpackItem>();
        string suitInfo = !string.IsNullOrWhiteSpace(s.ActiveSuit)
            ? $"Traje: {s.ActiveSuit}{(string.IsNullOrWhiteSpace(s.ActiveSuitLoadout) ? "" : $" ({s.ActiveSuitLoadout})")} | "
            : "";
        string topItems = bp.Count > 0
            ? string.Join(", ", bp.OrderByDescending(static i => i.Count).Take(8).Select(static i => $"{i.DisplayName} ×{i.Count}"))
            : "Mochila vacía";
        return $"Odyssey a pie: {suitInfo}{s.OnFootStatusDisplay} | Salud: {s.HealthDisplay} | Oxígeno: {s.OxygenDisplay} | Mochila ({SaturatingSum(bp, static i => i.Count)} ítems): {topItems}.";
    }

    internal string QueryExobioAndCartoValueReport(ShipState? stateOverride = null)
    {
        var s = stateOverride ?? _fileWatcher.State;
        bool hideLocation = IsPrivacyDesktopActive(out var ps) && ps.HideLocation;
        long totalRisk = JournalEventHelpers.SaturatingAdd(s.UnsoldCartographyCredits, s.UnsoldExobiologyCredits, 0, 0);
        string exoActive = s.ExobiologyTracker is { } exo
            ? $" Muestra activa: {exo.Species} en {(hideLocation ? StreamerPrivacyService.RedactedTag : exo.BodyName)} ({exo.SamplesCollected}/3, {(double.IsFinite(exo.CurrentDistanceMeters) ? exo.CurrentDistanceMeters : 0):0}/{(double.IsFinite(exo.RequiredDistanceMeters) ? exo.RequiredDistanceMeters : 0):0} m)."
            : "";
        var topBodies = s.ExplorationBodies
            .Where(static b => (b.EstimatedCredits ?? 0) >= 250_000 || b.BiologicalSignalCount > 0)
            .OrderByDescending(static b => b.EstimatedCredits ?? 0)
            .Take(4)
            .Select(static b => $"{b.BodyName} ({b.BodyType}, {(b.EstimatedCredits ?? 0):N0} CR{(b.BiologicalSignalCount > 0 ? $", {b.BiologicalSignalCount} bio" : "")})")
            .ToList();
        string bodiesStr = topBodies.Count > 0 ? $" Cuerpos destacados en sistema: {string.Join(" | ", topBodies)}." : "";
        return $"Datos sin vender en riesgo: {totalRisk:N0} CR total (Cartografía: {s.UnsoldCartographyCredits:N0} CR, Exobiología: {s.UnsoldExobiologyCredits:N0} CR).{exoActive}{bodiesStr}";
    }

    internal string QueryRecentEventsReport(string filter, ShipState? stateOverride = null)
    {
        var events = (stateOverride ?? _fileWatcher.State).RecentEvents ?? new List<JournalEntryItem>();
        if (events.Count == 0)
            return "No hay eventos recientes registrados en el diario.";

        IEnumerable<JournalEntryItem> seq = events;
        if (!string.IsNullOrWhiteSpace(filter))
        {
            string f = filter.Trim();
            seq = seq.Where(e =>
                e.EventType.Contains(f, StringComparison.OrdinalIgnoreCase) ||
                e.Summary.Contains(f, StringComparison.OrdinalIgnoreCase));
        }

        var list = seq.Take(8).Select(static e => $"[{e.Timestamp}] {e.EventType}: {e.Summary}").ToList();
        return list.Count > 0
            ? $"Últimos eventos del diario: {string.Join(" | ", list)}"
            : $"No hay eventos recientes que coincidan con '{filter}'.";
    }

    private async Task<(bool Cacheable, string Result)> QueryEdsmDiscoveryAsync(string systemName, CancellationToken ct = default)
    {
        if (!_configService.Current.EnableEdsmSync)
            return (false, "EDSM integration is disabled in Settings -> Integrations.");
        string sys = string.IsNullOrWhiteSpace(systemName) ? _fileWatcher.State.CurrentSystem : systemName.Trim();
        var intel = await _communitySync.FetchEdsmDiscoveryAndFactionsAsync(sys, ct).ConfigureAwait(false);
        if (intel is null)
            return (false, $"Could not retrieve EDSM discovery intel for {sys}.");
        string factions = intel.Factions.Count > 0
            ? $" Factions: {string.Join(", ", intel.Factions.Take(3).Select(static f => $"{f.Name} {f.InfluenceDisplay} ({f.FactionState})"))}."
            : "";
        return (true, SanitizeExternalText($"{intel.SystemName}: {intel.DiscoveryBadge}.{factions}"));
    }

    private async Task<(bool Cacheable, string Result)> QuerySpanshBodiesAsync(string materialQuery, CancellationToken ct = default)
    {
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, "Spansh integration is disabled in Settings -> Integrations.");
        var st = _fileWatcher.State;
        var (ok, results, msg) = await _spanshService.SearchBodiesAsync(materialQuery, st.CurrentSystem, st.StarPos, ct: ct).ConfigureAwait(false);
        if (!ok || results.Count == 0)
            return (false, SanitizeExternalText(msg));
        return (true, SanitizeExternalText(string.Join(" | ", results.Take(5).Select(static b => $"{b.BodyName} ({b.SystemName}, {b.DistanceDisplay}, {b.GravityDisplay}: {b.MaterialsSummary})"))));
    }

    private async Task<(bool Cacheable, string Result)> QuerySpanshCarriersAsync(string service, CancellationToken ct = default)
    {
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, "Spansh integration is disabled in Settings -> Integrations.");
        var st = _fileWatcher.State;
        var (ok, results, msg) = await _spanshService.SearchFleetCarriersAsync(service, st.CurrentSystem, st.StarPos, ct: ct).ConfigureAwait(false);
        if (!ok || results.Count == 0)
            return (false, SanitizeExternalText(msg));
        return (true, SanitizeExternalText(string.Join(" | ", results.Take(5).Select(static c => $"{c.Callsign} in {c.SystemName} ({c.DistanceDisplay})"))));
    }

    private async Task<(bool Cacheable, string Result)> QueryArdentMarketAsync(string param, CancellationToken ct = default)
    {
        if (_ardentMarket is null || !_configService.Current.EnableArdentMarketApi)
            return (false, "Ardent Insight Market API is disabled in Settings -> Integrations.");
        string[] parts = param.Split('|', 3, StringSplitOptions.TrimEntries);
        string commodity = parts.Length > 0 ? parts[0] : "";
        string mode = parts.Length > 1 && parts[1].Equals("buy", StringComparison.OrdinalIgnoreCase) ? "buy" : "sell";
        bool includeCarriers = parts.Length > 2 && (parts[2].Contains("carrier", StringComparison.OrdinalIgnoreCase) || parts[2].Equals("true", StringComparison.OrdinalIgnoreCase));
        var (ok, offers, msg) = await _ardentMarket.SearchCommodityAsync(commodity, mode, includeCarriers: includeCarriers, ct: ct).ConfigureAwait(false);
        if (!ok || offers.Count == 0)
            return (false, SanitizeExternalText(msg));
        return (true, SanitizeExternalText(string.Join(" | ", offers.Take(5).Select(static o => $"{o.StationName} ({o.SystemName}, {o.DistanceDisplay}, Pad {o.MaxLandingPad}): {o.PriceDisplay} x{o.QuantityDisplay}"))));
    }

    private async Task<(bool Cacheable, string Result)> QueryDssaNearestAsync(CancellationToken ct = default)
    {
        if (_edastroCanonn is null || !_configService.Current.EnableEdastroDssa)
            return (false, "EDAstro DSSA integration is disabled in Settings -> Integrations.");
        var (ok, carriers, msg) = await _edastroCanonn.GetNearestDssaCarriersAsync(ct: ct).ConfigureAwait(false);
        if (!ok || carriers.Count == 0)
            return (false, SanitizeExternalText(msg));
        return (true, SanitizeExternalText(string.Join(" | ", carriers.Take(5).Select(static c => $"{c.Callsign} {c.Name} in {c.SystemName} ({c.DistanceDisplay}, {c.Region})"))));
    }

    private async Task<(bool Cacheable, string Result)> QueryEliteBgsWatchlistAsync(CancellationToken ct = default)
    {
        if (_eliteBgsWatchlist is null || !_configService.Current.EnableEliteBgsWatchlist)
            return (false, "EliteBGS Watchlist is disabled in Settings -> Integrations.");
        var (ok, items, msg) = await _eliteBgsWatchlist.RefreshAsync(ct).ConfigureAwait(false);
        if (!ok || items.Count == 0)
            return (false, SanitizeExternalText(msg));
        return (true, SanitizeExternalText(string.Join(" | ", items.Take(8).Select(static f => $"{f.FactionName} @ {f.SystemName}: {f.InfluenceDisplay} ({f.State}{(f.HasConflict ? " CONFLICT!" : "")})"))));
    }

    private async Task<(bool Cacheable, string Result)> QueryInaraReadAsync(string param, CancellationToken ct = default)
    {
        if (!_configService.Current.EnableInaraSync)
            return (false, "Inara integration is disabled in Settings -> Integrations.");
        if (param.Equals("cgs", StringComparison.OrdinalIgnoreCase))
        {
            var (ok, goals, msg) = await _communitySync.FetchInaraCommunityGoalsAsync(ct).ConfigureAwait(false);
            if (!ok || goals.Count == 0)
                return (false, SanitizeExternalText(msg));
            return (true, SanitizeExternalText(string.Join(" | ", goals.Take(4).Select(static g => $"{g.Title} @ {g.StarSystem} ({g.StationName})"))));
        }
        var (pOk, profile, pMsg) = await _communitySync.FetchInaraCommanderProfileAsync(string.IsNullOrWhiteSpace(param) ? null : param, ct).ConfigureAwait(false);
        if (!pOk || profile is null)
            return (false, SanitizeExternalText(pMsg));
        return (true, SanitizeExternalText($"CMDR {profile.CommanderName}, Squadron: {profile.SquadronName} ({profile.SquadronRank}), Allegiance: {profile.PreferredAllegiance}."));
    }

    internal string QueryCargoProfitReport(ShipState? stateOverride = null)
    {
        var s = stateOverride ?? _fileWatcher.State;
        if (s.CargoInventory.Count == 0)
            return "Tu bodega de carga está vacía.";

        var notes = new List<string>();
        bool hasMatchingStationMarket = s.Market is { Available: true, Items.Count: > 0 } &&
            !string.IsNullOrWhiteSpace(s.StationName) &&
            (string.IsNullOrWhiteSpace(s.Market.StationName) ||
             string.Equals(s.Market.StationName, s.StationName, StringComparison.OrdinalIgnoreCase));
        if (hasMatchingStationMarket)
        {
            var marketItems = s.Market!.Items;
            long totalSell = 0, totalProfit = 0;
            foreach (var c in s.CargoInventory)
            {
                var m = marketItems.FirstOrDefault(x =>
                    EliteFileWatcherService.CommodityMatches(x.Name, x.DisplayName, c.Name, c.DisplayName));
                if (m is not null && m.SellPrice > 0 && c.Count > 0)
                {
                    totalSell = JournalEventHelpers.SaturatingAdd(totalSell, JournalEventHelpers.SaturatingMultiply(m.SellPrice, c.Count), 0, 0);
                    if (m.MeanPrice > 0 && m.SellPrice > m.MeanPrice)
                        totalProfit = JournalEventHelpers.SaturatingAdd(totalProfit, JournalEventHelpers.SaturatingMultiply(m.SellPrice - m.MeanPrice, c.Count), 0, 0);
                }
            }
            if (totalSell > 0)
                notes.Add($"Valor de venta en {s.StationName}: {totalSell:N0} CR (beneficio est. sobre media: +{totalProfit:N0} CR)");
        }
        else
        {
            notes.Add("Sin mercado atracado para valorar venta local.");
        }

        if (s.Colonisation.Resources.Count > 0)
        {
            var matches = s.CargoInventory
                .Where(c => s.Colonisation.Resources.Any(r => r.RequiredAmount > r.ProvidedAmount &&
                    EliteFileWatcherService.CommodityMatches(r.Name, r.DisplayName, c.Name, c.DisplayName)))
                .Select(static c => $"{(string.IsNullOrWhiteSpace(c.DisplayName) ? c.Name : c.DisplayName)} ({c.Count} t)")
                .ToList();
            if (matches.Count > 0)
                notes.Add($"Útil para colonización activa: {string.Join(", ", matches)}");
        }

        return $"Bodega ({s.CargoUsed}/{s.CargoCapacity} t): {string.Join(" | ", notes)}";
    }

    internal string QueryWishlistReport(ShipState? stateOverride = null)
    {
        var cfg = _configService.Current;
        List<string>? wishlistSnapshot;
        lock (ConfigService.StateSyncRoot)
            wishlistSnapshot = cfg.EngineeringWishlistBlueprints is { Count: > 0 } ? cfg.EngineeringWishlistBlueprints.ToList() : null;
        if (wishlistSnapshot is not { Count: > 0 })
            return "No tienes planos añadidos a tu lista de deseos (Engineering Wishlist).";

        var rows = EngineeringWishlistService.Evaluate(wishlistSnapshot, stateOverride ?? _fileWatcher.State);
        var missing = rows.Where(static r => r.Missing > 0).OrderByDescending(static r => r.Missing).Take(10)
            .Select(static r => $"{r.MaterialName} ({r.Category}): faltan {r.Missing} (tienes {r.Owned}/{r.Required})").ToList();
        return missing.Count == 0
            ? $"Wishlist ({wishlistSnapshot.Count} planos): ¡Tienes todos los materiales necesarios!"
            : $"Wishlist ({wishlistSnapshot.Count} planos) — Materiales faltantes: {string.Join(" | ", missing)}";
    }

    internal string QuerySurfaceReport(ShipState? stateOverride = null)
    {
        var s = stateOverride ?? _fileWatcher.State;
        var parts = new List<string>();
        if (s.HasLatLong)
            parts.Add($"Posición en {s.BodyName}: LAT {s.Latitude:0.000}, LON {s.Longitude:0.000}, ALT {s.Altitude:0} m, Rumbo {s.Heading:0}°, Gravedad {s.GravityDisplay}{(s.TemperatureKelvin is > 0 ? $", Temp {s.TemperatureKelvin:0} K" : "")}");
        else
            parts.Add("Sin telemetría activa de superficie.");

        bool hideLocation = IsPrivacyDesktopActive(out var privacy) && privacy.HideLocation;
        if (s.ExobiologyTracker is { } exo)
            parts.Add($"Exobiología activa: {exo.Species} ({exo.SamplesCollected}/3 muestras, distancia {exo.CurrentDistanceMeters:0}/{exo.RequiredDistanceMeters} m)");

        if (!hideLocation)
        {
            List<SurfaceBookmarkItem> bms;
            lock (ConfigService.StateSyncRoot)
                bms = _configService.Current.SurfaceBookmarks?.ToList() ?? new List<SurfaceBookmarkItem>();
            if (bms.Count > 0)
                parts.Add($"Marcadores ({bms.Count}): {string.Join(", ", bms.Take(5).Select(static b => $"{AiTextUtilities.StripInternalTags(b.Label)}@{AiTextUtilities.StripInternalTags(b.BodyName)}"))}");
        }

        return string.Join(" | ", parts);
    }

    internal string QueryPassengersReport(ShipState? stateOverride = null)
    {
        var s = stateOverride ?? _fileWatcher.State;
        var paxMissions = s.ActiveMissions.Where(static m => m.PassengerMission == true).ToList();
        if (s.PassengerManifest.Count == 0 && paxMissions.Count == 0)
            return "No llevas pasajeros a bordo actualmente.";

        var parts = new List<string>();
        if (s.PassengerManifest.Count > 0)
            parts.Add($"Pasajeros ({s.PassengerManifest.Count} grupos): {string.Join(" | ", s.PassengerManifest.Take(8).Select(static p => $"{p.Type} x{p.Count}{(p.Vip ? " VIP" : "")}{(p.Wanted ? " BUSCADO" : "")}{(string.IsNullOrWhiteSpace(p.DestinationSystem) ? "" : $" → {p.DestinationSystem}{(string.IsNullOrWhiteSpace(p.DestinationStation) ? "" : $" ({p.DestinationStation})")}")}"))}");

        if (paxMissions.Count > 0)
            parts.Add($"Destinos de pasajeros: {string.Join(" | ", paxMissions.Take(6).Select(static m => $"{m.Name} → {m.DestinationSystem}{(string.IsNullOrWhiteSpace(m.DestinationStation) ? "" : $" ({m.DestinationStation})")}, {m.Reward ?? 0:N0} CR"))}");

        return string.Join(" | ", parts);
    }

    internal string QueryServerAndIntegrationsStatus(ShipState? stateOverride = null)
    {
        var s = stateOverride ?? _fileWatcher.State;
        var cfg = _configService.Current;
        var snap = _galaxyStatus.Current;
        var activeApis = new List<string>();
        if (cfg.EnableFrontierCapi) activeApis.Add($"Frontier cAPI{(_frontierCapi?.IsConnected == true ? "(OK)" : "(NoAuth)")}");
        if (cfg.EnableEddnUpload)
            activeApis.Add(_communitySync.EddnUploadedCount > 0 ? $"EDDN({_communitySync.EddnUploadedCount} sent)" : "EDDN");
        if (cfg.EnableEdsmSync) activeApis.Add("EDSM");
        if (cfg.EnableInaraSync)
            activeApis.Add(_communitySync.InaraUploadedCount > 0 ? $"Inara({_communitySync.InaraUploadedCount} sent)" : "Inara");
        if (cfg.EnableSpanshSystemData) activeApis.Add("Spansh");
        if (cfg.EnableEliteBgsWatchlist)
        {
            int watchedCount = s.WatchedBgsFactions.Count;
            activeApis.Add(watchedCount > 0 ? $"EliteBGS({watchedCount} tracked)" : "EliteBGS");
        }
        if (cfg.EnableArdentMarketApi) activeApis.Add("Ardent");
        if (cfg.EnableEdastroDssa) activeApis.Add("EDAstro-DSSA");
        if (cfg.EnableCanonnUpload)
            activeApis.Add(_edastroCanonn is { CanonnUploadedCount: > 0 } ? $"Canonn({_edastroCanonn.CanonnUploadedCount} sent)" : "Canonn");
        if (cfg.EnableDiscord) activeApis.Add("Discord");

        string server = string.IsNullOrWhiteSpace(snap.ServerMessage) ? "Sin datos" : snap.ServerMessage;
        var nowUtc = DateTimeOffset.UtcNow;
        string tickInfo;
        if (snap.LastBgsTickUtc is DateTimeOffset lastTick &&
            lastTick >= new DateTimeOffset(2014, 1, 1, 0, 0, 0, TimeSpan.Zero) &&
            lastTick <= nowUtc.AddDays(1))
        {
            double elapsedDays = (nowUtc - lastTick).TotalDays;
            int daysToAdd = elapsedDays < 0 ? 1 : (int)Math.Floor(elapsedDays) + 1;
            var nextTick = lastTick.AddDays(daysToAdd);
            if (nextTick <= nowUtc)
                nextTick = nextTick.AddDays(1);
            var remaining = nextTick - nowUtc;
            tickInfo = $"Último Tick BGS: {lastTick:yyyy-MM-dd HH:mm}Z | Próximo Tick BGS estimado: {nextTick:yyyy-MM-dd HH:mm}Z (quedan {(int)remaining.TotalHours}h {remaining.Minutes}m) | Hora UTC actual: {nowUtc:HH:mm}Z";
        }
        else
        {
            tickInfo = $"Último Tick BGS: desconocido (sin respuesta de EDCD/EliteBGS) | Hora UTC actual: {nowUtc:HH:mm}Z";
        }
        return $"Servidor Elite: {server} | {tickInfo} | Integraciones activas ({activeApis.Count}): {(activeApis.Count > 0 ? string.Join(", ", activeApis) : "ninguna")}";
    }

    private async Task<(bool Cacheable, string Result)> QueryCommunityGoalsAsync(CancellationToken ct = default)
    {
        var s = _fileWatcher.State;
        var goals = s.CommunityGoals;
        if (goals.Count == 0 && _configService.Current.EnableInaraSync)
        {
            var (_, fetched, _) = await _communitySync.FetchInaraCommunityGoalsAsync(ct).ConfigureAwait(false);
            goals = fetched;
        }
        if (goals.Count == 0)
            return (false, "No hay Community Goals activos cargados (activa Frontier cAPI o Inara Read API).");
        return (true, SanitizeExternalText($"Community Goals ({goals.Count}): {string.Join(" | ", goals.Take(5).Select(static g => $"{g.Title} en {g.StarSystem} ({g.StationName}) — {g.ProgressDisplay}, caduca {g.ExpiryDisplay}"))}"));
    }

    internal string QuerySpanshSystemDump()
    {
        if (IsPrivacyDesktopActive(out var ps) && ps.HideLocation)
            return "Volcado de Spansh ocultado por Modo Streamer Privacy.";
        if (!_configService.Current.EnableSpanshSystemData)
            return "Spansh System Data está desactivado en Ajustes -> Integraciones.";
        var snap = _spanshService.State.Snapshot;
        if (snap is null)
            return "No hay volcado de Spansh cargado para el sistema actual.";
        int landables = snap.Bodies.Count(static b => b.IsLandable == true);
        return $"Spansh ({snap.Name}): {snap.BodyCount} cuerpos ({landables} aterrizables), {snap.StationCount} estaciones.";
    }

    internal string? TryGetReadySpanshSystemSummary()
    {
        if (IsPrivacyDesktopActive(out var ps) && ps.HideLocation)
            return null;
        if (!_configService.Current.EnableSpanshSystemData)
            return null;
        var snap = _spanshService.State.Snapshot;
        if (snap is null)
            return null;
        int landables = snap.Bodies.Count(static b => b.IsLandable == true);
        string topStations = snap.Stations.Count > 0
            ? " | Estaciones: " + string.Join(", ", snap.Stations.Take(6).Select(static st => $"{st.Name} ({st.Type})"))
            : "";
        return $"Spansh caché ({snap.Name}): {snap.BodyCount} cuerpos ({landables} aterrizables), {snap.StationCount} estaciones{topStations}.";
    }

    internal string QuerySpanshFactionReport(string query)
    {
        var cfg = _configService.Current;
        if (!cfg.EnableSpanshFactionsDump)
            return "El volcado local de facciones Spansh está desactivado en Ajustes -> Integraciones.";
        var svc = _getSpanshFactionsDump?.Invoke();
        if (svc is null)
            return "Índice de facciones Spansh no disponible.";

        string clean = (query ?? "").Trim();
        if (string.IsNullOrWhiteSpace(clean))
            return "Especifica el nombre de la facción a consultar.";

        var fac = svc.FindFaction(clean);
        if (fac is null)
            return $"No se encontró ninguna facción llamada '{clean}' en el índice local de Spansh.";

        string topSys = fac.Systems.Count == 0
            ? "sin presencias registradas"
            : string.Join(", ", fac.Systems.Take(6).Select(static sys =>
                $"{sys.SystemName} ({sys.InfluencePercent:0.0}%, {sys.State}{(sys.IsControlling ? ", controla" : "")})"));

        return SanitizeExternalText(
            $"Facción '{fac.Name}' ({(string.IsNullOrWhiteSpace(fac.Allegiance) ? "?" : fac.Allegiance)} / {(string.IsNullOrWhiteSpace(fac.Government) ? "?" : fac.Government)}): " +
            $"{fac.SystemCount} sistemas ({fac.ControlledCount} controlados). Principales: {topSys}.");
    }

    private async Task<(bool Cacheable, string Result)> QueryEdsmTrafficAsync(string systemName, CancellationToken ct = default)
    {
        if (!_configService.Current.EnableEdsmSync)
            return (false, "EDSM integration is disabled in Settings -> Integrations.");
        string sys = string.IsNullOrWhiteSpace(systemName) ? _fileWatcher.State.CurrentSystem : systemName.Trim();
        var intel = await _communitySync.FetchEdsmSystemIntelAsync(sys, ct).ConfigureAwait(false);
        if (intel is null)
            return (false, $"No EDSM traffic data available for {sys}.");
        string safeComment = SanitizeExternalText(intel.RemoteComment, 500);
        string noteStr = !string.IsNullOrWhiteSpace(safeComment) ? $" | EDSM note: {safeComment}" : "";
        return (true, SanitizeExternalText($"EDSM {intel.SystemName}: Traffic {intel.TrafficDay}/day ({intel.TrafficWeek}/week), Destructions {intel.DeathsDay}/day ({intel.DeathsWeek}/week){noteStr}."));
    }

    private async Task<(bool Cacheable, string Result)> QueryEdsmStationsOutcomeAsync(string systemName, CancellationToken ct = default)
    {
        string raw = await _communitySync.QueryEdsmStationsSummaryAsync(systemName, ct).ConfigureAwait(false);
        string clean = SanitizeExternalText(raw);
        return (!IsNonCacheableResult(clean), clean);
    }

    private async Task<(bool Cacheable, string Result)> QueryEdsmNearbyOutcomeAsync(string param, CancellationToken ct = default)
    {
        string raw = await _communitySync.QueryEdsmNearbySystemsSummaryAsync(param, ct).ConfigureAwait(false);
        string clean = SanitizeExternalText(raw);
        return (!IsNonCacheableResult(clean), clean);
    }

    private async Task<(bool Cacheable, string Result)> QueryEdsmDistanceAsync(string param, CancellationToken ct = default)
    {
        if (!_configService.Current.EnableEdsmSync)
            return (false, "EDSM integration is disabled in Settings -> Integrations.");
        string[] parts = (param ?? "").Split('|', 2, StringSplitOptions.TrimEntries);
        string fromSys = parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[0]) ? parts[0] : _fileWatcher.State.CurrentSystem;
        string toSys = parts.Length == 2 ? parts[1] : (parts.Length == 1 ? parts[0] : "");
        if (string.IsNullOrWhiteSpace(fromSys) || string.IsNullOrWhiteSpace(toSys))
            return (false, "Provide origin and destination systems.");

        var c1Task = _communitySync.FetchEdsmCoordinatesAsync(fromSys, ct);
        var c2Task = _communitySync.FetchEdsmCoordinatesAsync(toSys, ct);
        await Task.WhenAll(c1Task, c2Task).ConfigureAwait(false);
        var c1 = await c1Task.ConfigureAwait(false);
        var c2 = await c2Task.ConfigureAwait(false);
        if (c1 is null || c2 is null)
            return (false, $"Could not resolve EDSM 3D coordinates for '{fromSys}' or '{toSys}'.");

        double dx = c2.Value.X - c1.Value.X;
        double dy = c2.Value.Y - c1.Value.Y;
        double dz = c2.Value.Z - c1.Value.Z;
        double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        return (true, $"3D distance from {fromSys} to {toSys}: {dist:0.00} LY.");
    }

    private async Task<(bool Cacheable, string Result)> QuerySpanshTradeLiveAsync(CancellationToken ct = default)
    {
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, "Spansh integration is disabled in Settings -> Integrations.");
        var st = _fileWatcher.State;
        var (ok, hops, msg) = await _spanshService.PlotTradeRouteAsync(st.CurrentSystem, st.StationName, st.CargoCapacity, st.Credits, 30, st.CargoCapacity >= 200, ct: ct).ConfigureAwait(false);
        if (!ok || hops.Count == 0)
            return (false, SanitizeExternalText(msg));
        return (true, SanitizeExternalText(string.Join(" | ", hops.Take(3).Select(static h => $"Hop {h.Hop}: {h.RouteDisplay} — {h.Commodity} ({h.ProfitDisplay}, {h.DistanceDisplay})"))));
    }

    private async Task<(bool Cacheable, string Result)> QuerySpanshMiningLiveAsync(string mineral, CancellationToken ct = default)
    {
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, "Spansh integration is disabled in Settings -> Integrations.");
        var st = _fileWatcher.State;
        string target = string.IsNullOrWhiteSpace(mineral) ? "Platinum" : mineral.Trim();
        var (ok, rings, msg) = await _spanshService.SearchMiningRingsAsync(target, st.CurrentSystem, st.StarPos, ct).ConfigureAwait(false);
        if (!ok || rings.Count == 0)
            return (false, SanitizeExternalText(msg));
        return (true, SanitizeExternalText(string.Join(" | ", rings.Take(5).Select(static r => $"{r.RingName} ({r.SystemName}, {r.DistanceDisplay}, {r.RingType}): {r.Signals}"))));
    }

    private async Task<(bool Cacheable, string Result)> QueryCargoBestSellArdentAsync(CancellationToken ct = default)
    {
        if (_ardentMarket is null || !_configService.Current.EnableArdentMarketApi)
            return (false, "Ardent Insight Market API is disabled in Settings -> Integrations.");
        var st = _fileWatcher.State;
        if (st.CargoInventory.Count == 0)
            return (false, "Your ship cargo hold is empty.");
        var topCargo = st.CargoInventory.OrderByDescending(static c => c.Count).First();
        string comm = !string.IsNullOrWhiteSpace(topCargo.DisplayName) ? topCargo.DisplayName : topCargo.Name;
        var (ok, offers, msg) = await _ardentMarket.SearchCommodityAsync(comm, "sell", st.CurrentSystem, ct: ct).ConfigureAwait(false);
        if (!ok || offers.Count == 0)
            return (false, SanitizeExternalText($"No Ardent sell offers found for {comm}: {msg}"));
        var topOffers = offers.Take(3).Select(o => $"{o.StationName} ({o.SystemName}, {o.DistanceDisplay}, Pad {o.MaxLandingPad}): {o.PriceDisplay}/t (~{JournalEventHelpers.SaturatingMultiply(Math.Max(0L, o.Price), Math.Max(0, topCargo.Count)):N0} CR total)");
        return (true, SanitizeExternalText($"Best Ardent sell stations for {topCargo.Count}t {comm}: {string.Join(" | ", topOffers)}"));
    }

    internal string QueryActiveAlertsReport()
    {
        if (_alertService is null)
            return "Alert service is unavailable.";
        var active = _alertService.ActiveAlerts;
        if (active.Count == 0)
            return "No active tactical alerts right now.";
        return $"Active alerts ({active.Count}): {string.Join(" | ", active.Take(6).Select(static a => $"[{a.Severity}] {a.Title}: {a.Message}"))}";
    }

    internal string QueryLandingPadReport(ShipState? stateOverride = null)
    {
        var s = stateOverride ?? _fileWatcher.State;
        if (s.AssignedLandingPad is not int pad || pad <= 0)
            return "No landing pad is currently assigned.";
        var info = LandingPadLocatorService.Resolve(pad, s.AssignedLandingStationType);
        return $"Pad {pad} at {(string.IsNullOrWhiteSpace(s.AssignedLandingStation) ? s.StationName : s.AssignedLandingStation)}: {info.FormatGuidance(_configService.Current.InterfaceLanguage)}";
    }

    internal string QueryWebHudStatus() =>
        IsPrivacyDesktopActive(out _)
            ? "Web HUD URLs hidden while Streamer Privacy is active."
            : (_getWebHudStatus() ?? "Web HUD status is unavailable.");

    private async Task<string> QueryFuelEmergencyAsync(CancellationToken ct = default)
    {
        var s = _fileWatcher.State;
        double pct = s.FuelMax > 0 && double.IsFinite(s.FuelMain) && double.IsFinite(s.FuelMax)
            ? (s.FuelMain / s.FuelMax) * 100.0
            : 0;
        var parts = new List<string>
        {
            $"Fuel: {s.FuelMain:0.0}/{s.FuelMax:0.0} t ({pct:0}%). Next scoopable on route: {(s.RouteHasNoFuelStar ? "NONE" : (s.JumpsToNextFuelStar?.ToString() ?? "N/A"))}."
        };

        if (IsPrivacyDesktopActive(out var ps) && ps.HideLocation)
        {
            parts.Add("Nearest refuel carrier lookup skipped while Streamer Privacy location masking is active.");
            return string.Join(" ", parts);
        }

        if (_configService.Current.EnableSpanshSystemData)
        {
            var (ok, carriers, _) = await _spanshService.SearchFleetCarriersAsync("Refuel", s.CurrentSystem, s.StarPos, maxDistanceLy: 150, ct: ct).ConfigureAwait(false);
            if (ok && carriers.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var nearest = carriers[0];
                _onCopySystem(nearest.SystemName);
                parts.Add(SanitizeExternalText($"Nearest Refuel Carrier: {nearest.Callsign} in {nearest.SystemName} ({nearest.DistanceDisplay}, system copied to clipboard)."));
            }
        }
        return string.Join(" ", parts);
    }

    private async Task<string> QueryExpeditionSummaryAsync(CancellationToken ct = default)
    {
        string? fid = _fileWatcher.State.CommanderFid;
        var exp = await ExpeditionAnalyticsService.AnalyzeFolderAsync(_configService.Current.JournalFolderPath, maxFiles: 100, commanderFidFilter: fid, ct: ct).ConfigureAwait(false);
        return $"Expedition ({exp.JournalsScanned} journals): {exp.TotalJumps:N0} jumps, {exp.TotalDistanceLy:N1} LY, {exp.UniqueSystems:N0} unique systems, {exp.EarthLikeWorlds} ELW / {exp.WaterWorlds} WW / {exp.AmmoniaWorlds} AW, {exp.OrganicsAnalysed} exobiology, {exp.MissionsCompleted} missions, {exp.TotalBountiesAndSalesCredits:N0} CR earned.";
    }

    internal string QueryMaterialInventory(string query, ShipState? stateOverride = null)
    {
        var s = stateOverride ?? _fileWatcher.State;
        string q = (query ?? "").Trim();
        string lower = q.ToLowerInvariant().Replace('|', ':');

        // Parse analytical tokens in any order (e.g. "full:g5", "g5:full", "g5", "lowest:raw", "raw", "100%:g5")
        var tokens = lower.Split(new[] { ':', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool isBareCategoryOrGrade = tokens.Length > 0 && tokens.All(static t =>
            t is "raw" or "bruto" or "manufactured" or "manufacturados" or "encoded" or "codificados" or "datos"
                or "odyssey" or "locker" or "taquilla" or "all" or "todos"
                or "g1" or "g2" or "g3" or "g4" or "g5"
                or "lowest" or "min" or "escasos" or "highest" or "max" or "full" or "llenos" or "100%" or "100"
                or "summary" or "resumen");

        bool wantSummary = tokens.Any(static t => t is "summary" or "resumen") || string.IsNullOrWhiteSpace(lower);
        bool wantLowest = tokens.Any(static t => t is "lowest" or "min" or "escasos" || t.StartsWith("escas", StringComparison.Ordinal));
        bool wantHighest = tokens.Any(static t => t is "highest" or "max" or "full" or "llenos" or "100%" or "100" || t.StartsWith("lleno", StringComparison.Ordinal));

        if (wantSummary || wantLowest || wantHighest || isBareCategoryOrGrade)
        {
            string filter = tokens.FirstOrDefault(static t =>
                t is "raw" or "bruto" or "manufactured" or "manufacturados" or "encoded" or "codificados" or "datos"
                    or "odyssey" or "locker" or "taquilla" or "g1" or "g2" or "g3" or "g4" or "g5") ?? "";

            if (wantSummary && string.IsNullOrEmpty(filter))
            {
                if (s.MaterialsInventory.Count == 0 && s.ShipLockerInventory.Count == 0)
                    return "Aún no hay telemetría de materiales cargada en esta sesión.";

                var byCat = s.MaterialsInventory
                    .GroupBy(static m => string.IsNullOrWhiteSpace(m.Category) ? "Otros" : m.Category)
                    .Select(g =>
                    {
                        int full = g.Count(static m => m.MaxCapacity > 0 && m.Count >= m.MaxCapacity);
                        int low = g.Count(static m => m.Count <= 5);
                        double avgPct = g.Where(static m => m.MaxCapacity > 0)
                            .Select(static m => (double)m.Count / m.MaxCapacity * 100.0)
                            .DefaultIfEmpty(0)
                            .Average();
                        return $"{g.Key}: {g.Count()} tipos ({full} llenos, {low} muy bajos ≤5, llenado medio {avgPct:0}%)";
                    });
                return $"Resumen de materiales de nave: {string.Join(" | ", byCat)}. Taquilla Odyssey: {s.ShipLockerInventory.Count} tipos ({SaturatingSum(s.ShipLockerInventory, static l => l.Count)} ítems). Mochila: {s.BackpackInventory.Count} tipos.";
            }

            if (filter is "odyssey" or "locker" or "taquilla")
            {
                if (s.ShipLockerInventory.Count == 0)
                    return "La taquilla Odyssey está vacía o sin datos cargados.";
                var ordered = wantLowest
                    ? s.ShipLockerInventory.OrderBy(static l => l.Count).ThenBy(static l => l.DisplayName)
                    : s.ShipLockerInventory.OrderByDescending(static l => l.Count).ThenBy(static l => l.DisplayName);
                var items = ordered.Take(10).Select(static l => $"{l.DisplayName} ({l.Type}): {l.Count}");
                return $"{(wantLowest ? "Ítems con MENOS cantidad" : "Ítems con MÁS cantidad")} en taquilla Odyssey: {string.Join(" | ", items)}";
            }

            if (s.MaterialsInventory.Count == 0)
                return "Aún no hay telemetría de materiales de nave cargada en esta sesión.";

            IEnumerable<MaterialItem> pool = s.MaterialsInventory;
            if (filter is "raw" or "bruto")
                pool = pool.Where(static m => m.Category.Contains("bruto", StringComparison.OrdinalIgnoreCase) || m.Id.StartsWith("raw:", StringComparison.OrdinalIgnoreCase));
            else if (filter is "manufactured" or "manufacturados")
                pool = pool.Where(static m => m.Category.Contains("Manufact", StringComparison.OrdinalIgnoreCase) || m.Id.StartsWith("manufactured:", StringComparison.OrdinalIgnoreCase));
            else if (filter is "encoded" or "codificados" or "datos")
                pool = pool.Where(static m => m.Category.Contains("codific", StringComparison.OrdinalIgnoreCase) || m.Id.StartsWith("encoded:", StringComparison.OrdinalIgnoreCase));
            else if (filter.Length == 2 && filter[0] == 'g' && int.TryParse(filter[1..], NumberStyles.None, CultureInfo.InvariantCulture, out int gNum))
                pool = pool.Where(m => m.Grade == gNum);

            var list = pool.ToList();
            if (list.Count == 0)
                return $"No hay materiales registrados para el filtro '{filter}'.";

            if (wantLowest)
            {
                var bottom = list
                    .OrderBy(static m => m.Count)
                    .ThenBy(static m => m.MaxCapacity > 0 ? (double)m.Count / m.MaxCapacity : 0)
                    .Take(10)
                    .Select(static m => $"{m.DisplayName} ({m.Category}, G{m.Grade?.ToString() ?? "?"}): {m.Count}/{m.MaxCapacity}");
                return $"Materiales con MENOS cantidad{(string.IsNullOrEmpty(filter) ? "" : $" ({filter})")}: {string.Join(" | ", bottom)}";
            }
            else if (wantHighest)
            {
                var at100 = list.Where(static m => m.MaxCapacity > 0 && m.Count >= m.MaxCapacity).ToList();
                if (at100.Count > 0)
                {
                    return $"Materiales AL 100%{(string.IsNullOrEmpty(filter) ? "" : $" ({filter})")} — Total {at100.Count}: {string.Join(", ", at100.Select(static m => $"{m.DisplayName} ({m.Count}/{m.MaxCapacity})"))}";
                }
                var top = list
                    .OrderByDescending(static m => m.MaxCapacity > 0 ? (double)m.Count / m.MaxCapacity : 0)
                    .ThenByDescending(static m => m.Count)
                    .Take(8)
                    .Select(static m => $"{m.DisplayName} ({m.Count}/{m.MaxCapacity})");
                return $"Ningún material está al 100%{(string.IsNullOrEmpty(filter) ? "" : $" en {filter}")}. Más cercanos al máximo: {string.Join(" | ", top)}";
            }
            else
            {
                var at100 = list.Where(static m => m.MaxCapacity > 0 && m.Count >= m.MaxCapacity).ToList();
                var bottom = list.OrderBy(static m => m.Count).Take(6).Select(static m => $"{m.DisplayName} ({m.Count}/{m.MaxCapacity})");
                double avgPct = list.Where(static m => m.MaxCapacity > 0)
                    .Select(static m => (double)m.Count / m.MaxCapacity * 100.0)
                    .DefaultIfEmpty(0)
                    .Average();
                string fullNote = at100.Count > 0
                    ? $"Al 100% ({at100.Count}): {string.Join(", ", at100.Select(static m => $"{m.DisplayName} ({m.Count}/{m.MaxCapacity})"))}"
                    : $"Al 100%: ninguno";
                return $"Filtro {filter} ({list.Count} tipos, llenado medio {avgPct:0}%) — {fullNote} | Más escasos: {string.Join(", ", bottom)}";
            }
        }

        var matches = new List<string>();
        foreach (var m in s.MaterialsInventory)
        {
            if (m.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                m.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add($"{m.DisplayName} ({m.Category}, G{m.Grade?.ToString() ?? "?"}): {m.Count}/{m.MaxCapacity}");
            }
        }
        foreach (var l in s.ShipLockerInventory)
        {
            if (l.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                l.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add($"{l.DisplayName} (Taquilla Odyssey/{l.Type}): {l.Count}");
            }
        }
        foreach (var b in s.BackpackInventory)
        {
            if (b.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                b.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add($"{b.DisplayName} (Mochila/{b.Type}): {b.Count}");
            }
        }

        if (matches.Count == 0)
            return $"No se encontró '{q}' en materiales de nave, taquilla Odyssey ni mochila (cantidad: 0).";

        return string.Join(" | ", matches.Take(10));
    }

    internal string QueryExplorationReport(string param, ShipState? stateOverride = null)
    {
        var s = stateOverride ?? _fileWatcher.State;
        string p = (param ?? "bodies").Trim();
        string lower = p.ToLowerInvariant();

        if (lower.StartsWith("materials:", StringComparison.Ordinal) || lower.StartsWith("material:", StringComparison.Ordinal) ||
            lower.StartsWith("materials|", StringComparison.Ordinal) || lower.StartsWith("material|", StringComparison.Ordinal))
        {
            string elem = p.Split(new[] { ':', '|' }, 2)[1].Trim();
            if (string.IsNullOrWhiteSpace(elem))
                return "Especifica el elemento químico a buscar en los planetas del sistema.";

            var hits = s.ExplorationBodies
                .Where(static b => b.Landable == true && b.Materials.Count > 0)
                .Select(b => new
                {
                    b.BodyName,
                    b.DistanceFromArrivalLs,
                    GravityG = b.SurfaceGravity.HasValue ? b.SurfaceGravity.Value / JournalEventHelpers.StandardGravityMs2 : (double?)null,
                    Mat = b.Materials.FirstOrDefault(m => m.Name.Contains(elem, StringComparison.OrdinalIgnoreCase))
                })
                .Where(static x => x.Mat is not null)
                .OrderByDescending(static x => x.Mat!.Percent)
                .Take(6)
                .Select(static x => $"{x.BodyName}: {x.Mat!.Name} {x.Mat.Percent:0.0}% ({(x.DistanceFromArrivalLs.HasValue ? $"{x.DistanceFromArrivalLs.Value:0} LS" : "? LS")}{(x.GravityG.HasValue ? $", {x.GravityG.Value:0.00} G" : "")})")
                .ToList();

            return hits.Count == 0
                ? $"No se encontró '{elem}' en los cuerpos aterrizables escaneados de {s.CurrentSystem}."
                : $"Mejores planetas con {elem} en {s.CurrentSystem}: {string.Join(" | ", hits)}";
        }

        if (lower == "bio")
        {
            var bioBodies = s.ExplorationBodies
                .Where(static b => b.BiologicalSignalCount > 0)
                .OrderByDescending(static b => b.EstimatedExobiologyCredits ?? 0)
                .ThenByDescending(static b => b.BiologicalSignalCount)
                .Take(8)
                .Select(static b =>
                {
                    string pred = string.IsNullOrWhiteSpace(b.PredictedExobiology) ? "" : $", predicción: {b.PredictedExobiology}";
                    string val = b.EstimatedExobiologyCredits > 0 ? $", ~{b.EstimatedExobiologyCredits:N0} CR" : "";
                    return $"{b.BodyName} ({b.BiologicalSignalCount} bio, {(b.DistanceFromArrivalLs.HasValue ? $"{b.DistanceFromArrivalLs.Value:0} LS" : "? LS")}{val}{pred})";
                })
                .ToList();

            return bioBodies.Count == 0
                ? $"No hay cuerpos con señales biológicas registrados en {s.CurrentSystem}."
                : $"Cuerpos con exobiología en {s.CurrentSystem}: {string.Join(" | ", bioBodies)}";
        }

        if (lower == "gravity")
        {
            var landables = s.ExplorationBodies
                .Where(static b => b.Landable == true && b.SurfaceGravity is > 0)
                .OrderByDescending(static b => b.SurfaceGravity!.Value)
                .ToList();

            if (landables.Count == 0)
                return $"No hay datos de gravedad de cuerpos aterrizables en {s.CurrentSystem}.";

            var highest = landables.Take(3).Select(static b => $"{b.BodyName} ({b.SurfaceGravity!.Value / JournalEventHelpers.StandardGravityMs2:0.00} G)");
            var lowest = landables.TakeLast(3).Reverse().Select(static b => $"{b.BodyName} ({b.SurfaceGravity!.Value / JournalEventHelpers.StandardGravityMs2:0.00} G)");
            return $"Gravedad en {s.CurrentSystem} ({landables.Count} aterrizables) — Mayor: {string.Join(", ", highest)} | Menor: {string.Join(", ", lowest)}";
        }

        if (lower == "route")
        {
            if (s.NavRoute.Count == 0)
                return "No hay ninguna ruta de navegación trazada actualmente.";
            int fuelStars = s.NavRoute.Count(static w => w.IsFuelStar);
            int nonFuel = s.NavRoute.Count - fuelStars;
            var dest = s.NavRoute[^1];
            double totalLy = s.NavRoute
                .Where(static w => double.IsFinite(w.StepDistanceLy) && w.StepDistanceLy > 0)
                .Sum(static w => w.StepDistanceLy);
            return $"Ruta activa hacia {dest.StarSystem}: {s.NavRoute.Count} sistemas ({totalLy:0.0} AL totales), {fuelStars} estrellas repostables y {nonFuel} no repostables. Próxima repostable en: {(s.RouteHasNoFuelStar ? "NINGUNA" : (s.JumpsToNextFuelStar?.ToString() ?? "?"))} saltos.";
        }

        if (lower == "factions")
        {
            if (s.SystemFactions.Count == 0)
                return $"No hay facciones BGS registradas en {s.CurrentSystem}.";
            var list = s.SystemFactions
                .OrderByDescending(static f => f.InfluencePercent)
                .Take(8)
                .Select(static f => $"{f.Name}: {f.InfluenceDisplay} ({f.FactionState}, {f.Government}, {f.Allegiance})");
            return $"Facciones BGS en {s.CurrentSystem}: {string.Join(" | ", list)}";
        }

        // Default: bodies ranking
        if (s.ExplorationBodies.Count == 0)
            return $"No hay cuerpos escaneados en {s.CurrentSystem}.";

        var bodies = s.ExplorationBodies
            .OrderByDescending(static b => b.EstimatedCredits ?? 0)
            .ThenBy(static b => b.IsSpanshOnly ? 1 : 0)
            .Take(10)
            .Select(static b => $"{b.BodyName} ({b.BodyType}, {(b.DistanceFromArrivalLs.HasValue ? $"{b.DistanceFromArrivalLs.Value:0} LS" : "? LS")}, {(b.IsSpanshOnly ? "Spansh sin escanear" : $"~{b.EstimatedCredits ?? 0:N0} CR{((b.HasCompletedMapping || b.WasMapped == true) ? ", mapeado" : ", sin mapear")}")}{(b.BiologicalSignalCount > 0 ? $", {b.BiologicalSignalCount} bio" : "")})");
        return $"Cuerpos en {s.CurrentSystem} ({s.SystemScannedBodies}/{s.SystemTotalBodies?.ToString() ?? "?"} escaneados, {s.ExplorationBodies.Count} listados): {string.Join(" | ", bodies)}";
    }

    internal string QueryMissionsReport(string param, ShipState? stateOverride = null)
    {
        var s = stateOverride ?? _fileWatcher.State;
        string lower = (param ?? "summary").Trim().ToLowerInvariant();
        if (s.ActiveMissions.Count == 0)
            return "No tienes ninguna misión activa actualmente.";

        if (lower == "urgent")
        {
            var urgent = s.ActiveMissions
                .Where(static m => m.Expiry.HasValue)
                .OrderBy(static m => m.Expiry!.Value)
                .Take(6)
                .Select(static m => $"{m.Name} → {(string.IsNullOrWhiteSpace(m.DestinationSystem) ? "?" : m.DestinationSystem)} (caduca en {m.TimeRemaining}, recompensa {m.Reward ?? 0:N0} CR)")
                .ToList();
            return urgent.Count == 0
                ? "Tus misiones activas no tienen fecha de caducidad registrada."
                : $"Misiones más urgentes: {string.Join(" | ", urgent)}";
        }

        if (lower == "rewards")
        {
            long total = SaturatingSum(s.ActiveMissions, static m => m.Reward ?? 0);
            var top = s.ActiveMissions
                .OrderByDescending(static m => m.Reward ?? 0)
                .Take(6)
                .Select(static m => $"{m.Name} ({m.Reward ?? 0:N0} CR → {m.DestinationSystem})");
            return $"Total recompensas de {s.ActiveMissions.Count} misiones activas: {total:N0} CR. Mejores: {string.Join(" | ", top)}";
        }

        if (lower == "massacre")
        {
            if (s.MassacreStacks.Count == 0)
                return "No tienes misiones de masacre apiladas actualmente.";
            long totalRew = SaturatingSum(s.MassacreStacks, static m => m.TotalReward);
            var stacks = s.MassacreStacks.Select(static m => $"{m.IssuingFaction} contra {m.TargetFaction}: {m.MissionCount} misiones, {m.RequiredKills} bajas, {m.TotalReward:N0} CR");
            return $"Apilamiento de masacres ({totalRew:N0} CR totales): {string.Join(" | ", stacks)}";
        }

        if (lower == "cargo")
        {
            var deliveryGroups = s.ActiveMissions
                .Where(static m => !string.IsNullOrWhiteSpace(m.Commodity) && m.Count is > 0 && m.PassengerMission != true)
                .GroupBy(static m => m.Commodity.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    long needed = SaturatingSum(g, static m => m.Count!.Value);
                    long onBoard = SaturatingSum(
                        s.CargoInventory.Where(c => EliteFileWatcherService.CommodityMatches(c.Name, c.DisplayName, g.Key)),
                        static c => c.Count);
                    long missing = Math.Max(0L, needed - onBoard);
                    return $"{g.Key}: necesitas {needed} t, llevas {onBoard} t{(missing > 0 ? $" (FALTAN {missing} t)" : " (OK)")}";
                })
                .ToList();

            return deliveryGroups.Count == 0
                ? "No tienes misiones activas que requieran transporte de mercancía."
                : $"Carga de misiones: {string.Join(" | ", deliveryGroups)}";
        }

        // Default summary
        long totalCredits = SaturatingSum(s.ActiveMissions, static m => m.Reward ?? 0);
        var byDest = s.ActiveMissions
            .GroupBy(static m => string.IsNullOrWhiteSpace(m.DestinationSystem) ? "Sin destino" : m.DestinationSystem, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(static g => g.Count())
            .Take(6)
            .Select(g => $"{g.Key} ({g.Count()} misiones, {SaturatingSum(g, static m => m.Reward ?? 0):N0} CR)");
        var nextExp = s.ActiveMissions.Where(static m => m.Expiry.HasValue).OrderBy(static m => m.Expiry!.Value).FirstOrDefault();
        return $"Resumen misiones: {s.ActiveMissions.Count} activas, {totalCredits:N0} CR totales. Por destino: {string.Join(" | ", byDest)}.{(nextExp is not null ? $" Próxima en caducar: {nextExp.Name} ({nextExp.TimeRemaining})." : "")}";
    }

    internal string QueryOperationalReport(string param, ShipState? stateOverride = null)
    {
        var s = stateOverride ?? _fileWatcher.State;
        string lower = (param ?? "session").Trim().ToLowerInvariant();

        if (lower is "colonisation" or "colonizacion")
        {
            if (s.Colonisation.Resources.Count == 0)
                return "No hay datos de obra de colonización activos en esta sesión.";

            long totalReq = SaturatingSum(s.Colonisation.Resources, static r => r.RequiredAmount);
            long totalProv = SaturatingSum(s.Colonisation.Resources, static r => r.ProvidedAmount);
            long remaining = totalReq > totalProv ? totalReq - totalProv : 0;
            long trips = s.CargoCapacity > 0 && remaining > 0
                ? JournalEventHelpers.ClampDoubleToInt64(Math.Ceiling((double)remaining / s.CargoCapacity))
                : 0;
            var pending = s.Colonisation.Resources
                .Where(static r => r.RequiredAmount > r.ProvidedAmount)
                .OrderByDescending(static r => r.RequiredAmount - r.ProvidedAmount)
                .Take(8)
                .Select(static r => $"{r.DisplayName}: faltan {r.RequiredAmount - r.ProvidedAmount:N0} t");

            return $"Colonización ({s.Colonisation.ProgressDisplay}): entregadas {totalProv:N0}/{totalReq:N0} t, faltan {remaining:N0} t{(trips > 0 ? $" (~{trips} viajes con tu bodega de {s.CargoCapacity} t)" : "")}. Pendiente: {string.Join(" | ", pending)}";
        }

        if (lower == "combat")
        {
            bool hideCredits = IsPrivacyDesktopActive(out var ps) && ps.HideCredits;
            var cs = s.CombatSession;
            if (hideCredits)
            {
                var byFacRedacted = cs.ByFaction.OrderByDescending(static f => f.Kills).Take(5)
                    .Select(static f => $"{f.Faction}: {f.Kills} bajas").ToList();
                return $"Informe combate sesión: {cs.TotalKills} bajas (recompensas ocultas por privacidad).{(byFacRedacted.Count > 0 ? " Por facción: " + string.Join(" | ", byFacRedacted) : "")}";
            }
            var byFac = cs.ByFaction.OrderByDescending(static f => f.PendingCredits).Take(5)
                .Select(static f => $"{f.Faction}: {f.Kills} bajas ({f.PendingCredits:N0} CR)").ToList();
            return $"Informe combate sesión: {cs.TotalKills} bajas, {cs.PendingCredits:N0} CR pendientes de cobro ({cs.CreditsPerHour:N0} CR/h).{(byFac.Count > 0 ? " Por facción: " + string.Join(" | ", byFac) : "")}";
        }

        if (lower == "mining")
        {
            var ms = s.MiningSession;
            var byMin = ms.RefinedByMineral.OrderByDescending(static m => m.Tons).Take(6)
                .Select(static m => $"{m.Mineral}: {m.Tons} t").ToList();
            string lastAst = s.LastProspectedAsteroid is not null ? $" | Último asteroide: {s.LastProspectedAsteroid.SummaryDisplay}" : "";
            return $"Informe minería sesión: {ms.TotalRefinedTons} t refinadas ({ms.TonsPerHour:0.0} t/h), {ms.AsteroidsProspected} asteroides prospectados.{(byMin.Count > 0 ? " Desglose: " + string.Join(", ", byMin) : "")}{lastAst}";
        }

        if (lower == "ship")
        {
            if (s.ShipModules.Count == 0)
                return $"Nave {s.ShipType} ({s.ShipName}), sin datos detallados de módulos todavía.";
            double totalMw = s.ShipModules
                .Where(static m => m.On && double.IsFinite(m.PowerDrawMw))
                .Sum(static m => m.PowerDrawMw);
            double fuelMain = double.IsFinite(s.FuelMain) ? s.FuelMain : 0;
            double fuelMax = double.IsFinite(s.FuelMax) ? s.FuelMax : 0;
            var mods = s.ShipModules
                .Take(16)
                .Select(static m => $"{m.DisplayName} (P{m.Priority}, {(double.IsFinite(m.HealthPercent) ? m.HealthPercent : 0):0}%{(string.IsNullOrWhiteSpace(m.Engineering) ? "" : $", {m.Engineering}")})");
            return $"Nave {s.ShipType} ({s.ShipName}): {s.ShipModules.Count} módulos, consumo activo {totalMw:0.00} MW, bodega {s.CargoUsed}/{s.CargoCapacity} t, combustible {fuelMain:0.0}/{fuelMax:0.0} t. Módulos: {string.Join(" | ", mods)}";
        }

        // Default: session report
        var st = s.SessionStats;
        bool hideSessionCredits = IsPrivacyDesktopActive(out var sps) && sps.HideCredits;
        string ledgerPart = "";
        if (_deps.GetSessionLedger?.Invoke() is { } ledgerSvc)
        {
            var lSnap = ledgerSvc.GetSnapshot(hideSessionCredits);
            string deltaStr = lSnap.DeltaVsAveragePercent.HasValue
                ? $" (delta vs media: {lSnap.DeltaVsAveragePercent.Value:+0.0;-0.0;0.0}%)"
                : "";
            var topActs = lSnap.Activities
                .Where(static a => a.NetCredits != 0 || a.EventCount > 0)
                .OrderByDescending(static a => Math.Abs(a.NetCredits))
                .Take(4)
                .Select(a => hideSessionCredits ? $"{a.ActivityLabel}: {a.EventCount} ev" : $"{a.ActivityLabel}: {a.NetCredits:+#,0;-#,0;0} CR");
            string actsList = string.Join(" | ", topActs);
            ledgerPart = hideSessionCredits
                ? $" | Ledger ({lSnap.ElapsedMinutes:0.#} min):{(string.IsNullOrEmpty(actsList) ? "" : $" {actsList}")}"
                : $" | Ledger ({lSnap.ElapsedMinutes:0.#} min): {lSnap.TotalNetCredits:+#,0;-#,0;0} CR ({lSnap.TotalCreditsPerHour:N0} CR/h){deltaStr}{(string.IsNullOrEmpty(actsList) ? "" : $" [{actsList}]")}";
        }
        if (hideSessionCredits)
            return $"Informe de sesión: créditos ocultos por privacidad, {st.SystemsVisited} sistemas visitados ({st.TotalDistanceLy:0.0} AL), {st.BodiesScanned} cuerpos escaneados, {st.OrganicsAnalysed} especies exobiológicas, {st.MissionsCompleted} misiones completadas.{ledgerPart}";
        return $"Informe de sesión: balance neto {st.NetCredits:+#,0;-#,0;0} CR ({st.CreditsPerHour:N0} CR/h), {st.SystemsVisited} sistemas visitados ({st.TotalDistanceLy:0.0} AL), {st.BodiesScanned} cuerpos escaneados, {st.OrganicsAnalysed} especies exobiológicas, {st.MissionsCompleted} misiones completadas. Sin vender: Cartografía ~{s.UnsoldCartographyCredits:N0} CR, Exobiología ~{s.UnsoldExobiologyCredits:N0} CR.{ledgerPart}";
    }

    internal string QueryProfileReport(string param, ShipState? stateOverride = null)
    {
        var s = stateOverride ?? _fileWatcher.State;
        string lower = string.IsNullOrWhiteSpace(param) ? "all" : param.Trim().ToLowerInvariant();
        if (lower is not ("ranks" or "engineers" or "stats" or "all"))
            lower = "all";
        var sections = new List<string>();
        bool hasCategoryKeys = s.CommanderProfile.Any(static p => !string.IsNullOrWhiteSpace(p.CategoryKey));

        if (lower is "ranks" or "all")
        {
            var rankSource = hasCategoryKeys
                ? s.CommanderProfile.Where(static p => p.CategoryKey is "Rank" or "Progress" or "Reputation")
                : s.CommanderProfile;
            var ranks = rankSource.Take(18).Select(static p => $"{p.Name}: {p.Value}").ToList();
            if (ranks.Count > 0)
                sections.Add($"Perfil/Rangos: {string.Join(" | ", ranks)}");
            else
                sections.Add("Sin datos de rangos cargados en esta sesión.");
        }

        if (lower is "engineers" or "all")
        {
            if (s.Engineers.Count > 0)
            {
                int totalG5 = s.Engineers.Count(static e => e.Rank >= 5);
                var g5List = s.Engineers
                    .Where(static e => e.Rank >= 5)
                    .Take(15)
                    .Select(static e => e.Name)
                    .ToList();
                var pending = s.Engineers
                    .Where(static e => (e.Rank ?? 0) < 5)
                    .Take(12)
                    .Select(static e => $"{e.Name} ({e.Progress}, G{e.Rank?.ToString() ?? "0"})")
                    .ToList();
                sections.Add($"Ingenieros: {s.Engineers.Count} registrados ({totalG5} en Grado 5: {(g5List.Count > 0 ? string.Join(", ", g5List) : "ninguno")}). Pendientes de G5: {(pending.Count > 0 ? string.Join(" | ", pending) : "ninguno")}");
            }
            else
            {
                sections.Add("Sin datos de ingenieros cargados en esta sesión.");
            }
        }

        if (lower is "stats" or "all")
        {
            var statsSource = hasCategoryKeys
                ? s.CommanderProfile.Where(static p => string.Equals(p.CategoryKey, "Statistics", StringComparison.OrdinalIgnoreCase))
                : s.CommanderProfile.Skip(12);
            bool hideStatCredits = IsPrivacyDesktopActive(out var statsPrivacy) && statsPrivacy.HideCredits;
            if (hideStatCredits)
            {
                statsSource = statsSource.Where(static p => !IsFinancialStatisticName(p.Name));
            }
            var statsItems = statsSource.Take(20).Select(static p => $"{p.Name}: {p.Value}").ToList();
            if (statsItems.Count > 0)
                sections.Add($"Estadísticas del Comandante: {string.Join(" | ", statsItems)}");
            if (s.InaraProfile is { } ip && !string.IsNullOrWhiteSpace(ip.CommanderName))
            {
                string sq = string.IsNullOrWhiteSpace(ip.SquadronName) ? "" : $" · Escuadrón: {ip.SquadronName} ({ip.SquadronRank})";
                sections.Add($"Inara CMDR: {ip.CommanderName}{sq}");
            }
        }

        return string.Join("\n", sections);
    }

    internal async Task<string> QueryGalpediaAsync(string param, CancellationToken ct = default)
    {
        var galpedia = _getGalpedia();
        if (galpedia is null)
            return "El servicio Galpedia no está disponible.";
        if (!_configService.Current.EnableGalpedia)
            return "Galpedia está desactivado en Ajustes → Fuentes externas. Puedes activarlo con [[ACTION:TOGGLE_INTEGRATION|galpedia|on]].";

        string station = string.IsNullOrWhiteSpace(param) || param.Equals("now", StringComparison.OrdinalIgnoreCase)
            ? _fileWatcher.State.StationName
            : param.Trim();
        if (string.IsNullOrWhiteSpace(station))
            return "Indica el nombre de una estación o atraca en una para consultar Galpedia.";

        var entry = await galpedia.LookupStationAsync(station, _configService.Current.InterfaceLanguage, ct).ConfigureAwait(false);
        if (!entry.Found)
            return $"No se encontró reseña histórica ni lore en Galpedia para '{station}'.";

        string sub = string.IsNullOrWhiteSpace(entry.Subtitle) ? "" : $" ({entry.Subtitle})";
        return SanitizeExternalText($"Galpedia [{entry.Source}] — {entry.Title}{sub}: {entry.Summary}", 1200);
    }

    internal string QueryShipLoadoutModules(string param, ShipState? stateOverride = null)
    {
        var s = stateOverride ?? _fileWatcher.State;
        if (s.ShipModules.Count == 0)
            return "No hay datos de módulos instalados cargados en esta sesión.";

        string lower = (param ?? "all").Trim().ToLowerInvariant();
        IEnumerable<ShipModuleItem> query = s.ShipModules;
        if (lower is "damaged" or "dañados" or "damage")
            query = query.Where(static m => double.IsFinite(m.HealthPercent) && m.HealthPercent is >= 0 and < 99.5).OrderBy(static m => m.HealthPercent);
        else if (lower is "weapons" or "armas" or "hardpoints")
            query = query.Where(static m => m.Slot.Contains("Hardpoint", StringComparison.OrdinalIgnoreCase));
        else if (lower is "core" or "principales")
            query = query.Where(static m =>
                m.Slot.Contains("PowerPlant", StringComparison.OrdinalIgnoreCase) ||
                m.Slot.Contains("MainEngines", StringComparison.OrdinalIgnoreCase) ||
                m.Slot.Contains("FrameShiftDrive", StringComparison.OrdinalIgnoreCase) ||
                m.Slot.Contains("PowerDistributor", StringComparison.OrdinalIgnoreCase) ||
                m.Slot.Contains("Radar", StringComparison.OrdinalIgnoreCase) ||
                m.Slot.Contains("LifeSupport", StringComparison.OrdinalIgnoreCase));
        else if (lower is not ("all" or "now" or ""))
            query = query.Where(m =>
                m is not null &&
                ((m.DisplayName ?? "").Contains(lower, StringComparison.OrdinalIgnoreCase) ||
                 (m.Slot ?? "").Contains(lower, StringComparison.OrdinalIgnoreCase) ||
                 (m.Engineering ?? "").Contains(lower, StringComparison.OrdinalIgnoreCase)));

        var list = query.Take(16).ToList();
        if (list.Count == 0)
            return lower is "damaged" or "dañados" or "damage"
                ? "Todos los módulos instalados están al 100% de integridad."
                : $"No se encontraron módulos instalados para '{param}'.";

        var lines = list.Select(static m =>
        {
            string eng = string.IsNullOrWhiteSpace(m.Engineering) ? "" : $" [{m.Engineering}]";
            double hp = double.IsFinite(m.HealthPercent) ? m.HealthPercent : 0;
            return $"{m.DisplayName} ({hp:0}% · P{m.Priority}{eng})";
        });
        return $"Módulos instalados ({list.Count}/{s.ShipModules.Count}): {string.Join(" | ", lines)}";
    }

    internal string QueryCurrentTargetReport(ShipState? stateOverride = null)
    {
        var t = (stateOverride ?? _fileWatcher.State).CurrentTarget;
        if (t is null || (string.IsNullOrWhiteSpace(t.Ship) && string.IsNullOrWhiteSpace(t.PilotName)))
            return "No hay ningún objetivo fijado actualmente.";

        string pilotLabel = string.IsNullOrWhiteSpace(t.PilotName) ? "Contacto sin escanear" : t.PilotName;
        string shipLabel = string.IsNullOrWhiteSpace(t.Ship) ? "?" : t.Ship;
        string rankLabel = string.IsNullOrWhiteSpace(t.PilotRank) ? "?" : t.PilotRank;
        string legal = t.IsWanted ? $"BUSCADO ({t.Bounty:N0} CR)" : (string.IsNullOrWhiteSpace(t.LegalStatus) ? "Limpio" : t.LegalStatus);
        string shd = t.ShieldHealth.HasValue ? $"{t.ShieldHealth.Value:0}%" : "?";
        string hull = t.HullHealth.HasValue ? $"{t.HullHealth.Value:0}%" : "?";
        string sub = string.IsNullOrWhiteSpace(t.Subsystem) ? "" : $" · Subsistema: {t.Subsystem} ({(t.SubsystemHealth.HasValue ? $"{t.SubsystemHealth.Value:0}%" : "?")})";
        string fac = string.IsNullOrWhiteSpace(t.Faction) ? "" : $" · Facción: {t.Faction}";
        return $"Objetivo: {pilotLabel} ({shipLabel}, {rankLabel}) · {legal} · Escudos {shd} · Casco {hull}{sub}{fac}";
    }

    private static bool IsFinancialStatisticName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        return name.Contains("Bank_Account", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Profit", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Credit", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Spent", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Earnings", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Balance", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Wealth", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Bounties", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Bonds", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Fine", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Rebuy", StringComparison.OrdinalIgnoreCase);
    }

    internal string QueryServicesHealthReport(ShipState? stateOverride = null)
    {
        bool privacyActive = IsPrivacyDesktopActive(out var ps);
        bool hideLocation = privacyActive && ps.HideLocation;
        var items = ExternalServiceHealthEvaluator.Build(
            _configService.Current,
            stateOverride ?? _fileWatcher.State,
            hideLocation ? null : _spanshService,
            _communitySync,
            _frontierCapi,
            _eliteBgsWatchlist,
            _ardentMarket,
            _edastroCanonn,
            _discord,
            hideLocation ? null : _getGalpedia(),
            _configService.Current.InterfaceLanguage);
        var lines = items.Select(static i => $"{i.Name}: [{(i.Enabled ? i.Status.ToUpperInvariant() : "OFF")}] {i.Detail}");
        string report = $"Salud de servicios externos ({items.Count(static i => i.Enabled)}/{items.Count} activos): {string.Join(" | ", lines)}";
        return privacyActive
            ? StreamerPrivacyService.RedactFreeText(report, _fileWatcher.State, ps, "desktop")
            : report;
    }

    internal string QueryRadioStatusReport()
    {
        var radio = _getCockpitRadio();
        if (radio is null)
            return "El servicio de radio de cabina no está disponible.";
        var st = radio.GetStatus();
        var stations = radio.GetAllStations().Select(static s => s.Name).Take(8);
        string stationName = AiTextUtilities.StripInternalTags(st.StationName);
        string safeTrack = AiTextUtilities.StripInternalTags(st.NowPlaying);
        string track = string.IsNullOrWhiteSpace(safeTrack) ? "" : $" · Sonando ahora: '{safeTrack}'";
        string sleep = st.SleepTimerRemainingMinutes > 0 ? $" · Temporizador: {st.SleepTimerRemainingMinutes} min" : "";
        string playing = st.IsPlaying
            ? $"Reproduciendo '{stationName}' ({st.FrequencyMhz} MHz, DSP {st.DspMode}, vol {st.VolumePercent}%{track}{sleep})"
            : $"Detenida (última: '{stationName}' {st.FrequencyMhz} MHz, vol {st.VolumePercent}%)";
        return $"Radio de cabina: {playing}. Emisoras disponibles: {string.Join(", ", stations)}.";
    }

    internal string QueryBookmarksAndNotesReport(ShipState? stateOverride = null)
    {
        bool hideLocation = IsPrivacyDesktopActive(out var ps) && ps.HideLocation;
        var s = stateOverride ?? _fileWatcher.State;
        var cfg = _configService.Current;
        var parts = new List<string>();
        if (!hideLocation && !string.IsNullOrWhiteSpace(s.CurrentSystemNote))
            parts.Add($"Nota de {s.CurrentSystem}: {AiTextUtilities.StripInternalTags(s.CurrentSystemNote)}");
        int notesCount;
        List<string> bodyMarks;
        lock (ConfigService.StateSyncRoot)
        {
            notesCount = cfg.SystemNotes?.Count ?? 0;
            bodyMarks = !hideLocation
                ? (cfg.SurfaceBookmarks?
                    .Where(b => string.IsNullOrWhiteSpace(s.BodyName) || b.BodyName.Equals(s.BodyName, StringComparison.OrdinalIgnoreCase))
                    .Take(8)
                    .Select(static b => $"{AiTextUtilities.StripInternalTags(b.Label)} ({AiTextUtilities.StripInternalTags(b.BodyName)}: {b.Latitude:0.000}, {b.Longitude:0.000})")
                    .ToList() ?? new List<string>())
                : new List<string>();
        }
        if (notesCount > 0)
            parts.Add($"Total de notas de sistema guardadas: {notesCount}");
        if (bodyMarks.Count > 0)
            parts.Add($"Marcadores de superficie: {string.Join(" | ", bodyMarks)}");
        return parts.Count > 0 ? string.Join("\n", parts) : "No hay notas de sistema ni marcadores de superficie guardados.";
    }

    internal string QueryFleetReport(string param, ShipState? stateOverride = null)
    {
        var s = stateOverride ?? _fileWatcher.State;
        string p = (param ?? "ships").Trim();
        string lower = p.ToLowerInvariant();

        if (lower.StartsWith("ships", StringComparison.Ordinal))
        {
            string filter = (p.Contains(':') || p.Contains('|')) ? p.Split(new[] { ':', '|' }, 2)[1].Trim() : "";
            string normFilter = string.IsNullOrWhiteSpace(filter) ? "" : AiTextUtilities.NormalizeVoiceMatchText(filter, null);

            var results = new List<string>();
            if (!string.IsNullOrWhiteSpace(normFilter) &&
                (AiTextUtilities.NormalizeVoiceMatchText(s.ShipName, null).Contains(normFilter, StringComparison.OrdinalIgnoreCase) ||
                 AiTextUtilities.NormalizeVoiceMatchText(s.ShipType, null).Contains(normFilter, StringComparison.OrdinalIgnoreCase)))
            {
                string activeLoc = string.IsNullOrWhiteSpace(s.StationName) ? s.CurrentSystem : $"{s.CurrentSystem} ({s.StationName})";
                results.Add($"[NAVE ACTIVA] {s.ShipType}{(string.IsNullOrWhiteSpace(s.ShipName) ? "" : $" «{s.ShipName}»")} en {activeLoc}");
            }

            if (s.StoredShips.Count == 0 && results.Count == 0)
                return "No hay flota almacenada cargada (conecta Frontier cAPI en Ajustes -> Integraciones para sincronizar tus naves).";

            var stored = s.StoredShips
                .Where(sh => string.IsNullOrWhiteSpace(normFilter) ||
                             (sh.ShipType ?? "").Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                             (sh.ShipName ?? "").Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                             (sh.StarSystem ?? "").Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                             AiTextUtilities.NormalizeVoiceMatchText(sh.ShipType ?? "", null).Contains(normFilter, StringComparison.OrdinalIgnoreCase) ||
                             AiTextUtilities.NormalizeVoiceMatchText(sh.ShipName ?? "", null).Contains(normFilter, StringComparison.OrdinalIgnoreCase) ||
                             AiTextUtilities.NormalizeVoiceMatchText(sh.StarSystem ?? "", null).Contains(normFilter, StringComparison.OrdinalIgnoreCase))
                .Take(40)
                .Select(static sh => $"{sh.ShipType}{(string.IsNullOrWhiteSpace(sh.ShipName) ? "" : $" «{sh.ShipName}»")} en {sh.StarSystem} ({sh.StationName}, {sh.Value:N0} CR)");
            results.AddRange(stored);

            return results.Count == 0
                ? $"No se encontró ninguna nave almacenada que coincida con '{filter}'."
                : string.IsNullOrWhiteSpace(normFilter)
                    ? $"Flota almacenada ({s.StoredShips.Count} naves en total): {string.Join(" | ", results)}"
                    : $"Coincidencias de flota para '{filter}': {string.Join(" | ", results)}";
        }

        if (lower.StartsWith("modules", StringComparison.Ordinal))
        {
            if (s.StoredModules.Count == 0)
                return "No hay módulos almacenados cargados (conecta Frontier cAPI en Ajustes -> Integraciones).";
            string filter = (p.Contains(':') || p.Contains('|')) ? p.Split(new[] { ':', '|' }, 2)[1].Trim() : "";
            var mods = s.StoredModules
                .Where(m => m is not null &&
                            (string.IsNullOrWhiteSpace(filter) ||
                             (m.DisplayName ?? "").Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                             (m.Name ?? "").Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                             (m.StarSystem ?? "").Contains(filter, StringComparison.OrdinalIgnoreCase)))
                .Take(15)
                .Select(static m => $"{m.DisplayName}{(string.IsNullOrWhiteSpace(m.Engineering) ? "" : $" [{m.Engineering}]")} en {m.StarSystem} ({m.StationName})")
                .ToList();
            return mods.Count == 0
                ? $"No se encontró ningún módulo almacenado que coincida con '{filter}'."
                : $"Módulos almacenados ({s.StoredModules.Count} totales): {string.Join(" | ", mods)}";
        }

        if (lower == "orders")
        {
            if (s.CarrierMarketOrders.Count == 0)
                return "No hay órdenes de mercado activas en el portanaves (cAPI).";
            var orders = s.CarrierMarketOrders.Take(15)
                .Select(static o => $"{o.OrderType} {o.Commodity} x{o.Quantity} a {o.PriceDisplay}");
            return $"Órdenes de mercado del portanaves ({s.CarrierMarketOrders.Count}): {string.Join(" | ", orders)}";
        }

        if (lower == "services")
        {
            return s.CarrierServices.Count == 0
                ? "No hay servicios activos del portanaves registrados."
                : $"Servicios activos en el portanaves: {string.Join(", ", s.CarrierServices)}";
        }

        if (lower == "bartender")
        {
            if (s.CarrierMaterials.Count == 0)
                return "No hay datos del Bartender del portanaves registrados.";
            var items = s.CarrierMaterials.Take(15)
                .Select(static m => $"{m.DisplayName}: stock {m.Stock}, demanda {m.Demand}, precio {m.Price:N0} CR");
            return $"Bartender ({s.CarrierMaterialsStation}): {string.Join(" | ", items)}";
        }

        if (lower == "cargo")
        {
            if (s.CarrierCargo.Count == 0)
                return "No hay datos de bodega del portanaves (cAPI) cargados.";
            long totalTons = SaturatingSum(s.CarrierCargo, static c => c.Quantity);
            var items = s.CarrierCargo.OrderByDescending(static c => c.Quantity).Take(15)
                .Select(static c => $"{c.Commodity}: {c.Quantity} t");
            return $"Bodega del portanaves ({totalTons:N0} t en {s.CarrierCargo.Count} mercancías): {string.Join(" | ", items)}";
        }

        // Default: carrier financial & operational report
        if (s.Carrier is not { } fc)
            return "No hay datos de portanaves registrados en esta sesión.";

        long balance = fc.Balance ?? 0;
        long upkeep = fc.WeeklyUpkeep is > 0 ? fc.WeeklyUpkeep.Value : 10_000_000;
        double estWeeks = balance > 0 ? balance / (double)upkeep : 0;
        string upkeepLabel = fc.WeeklyUpkeep is > 0 ? $"{upkeep:N0} CR/sem real" : "~10M/sem est.";
        return $"Portanaves {fc.Name} [{fc.Callsign}] en {fc.System}: Tritio {fc.Fuel?.ToString() ?? "?"} t (salto máx. {fc.JumpRange?.ToString("0") ?? "500"} AL), espacio libre {fc.FreeSpace?.ToString("N0") ?? "?"}/{fc.Capacity?.ToString("N0") ?? "?"} t, saldo {balance:N0} CR (disponible {fc.Available?.ToString("N0") ?? "?"} CR, reserva {fc.Reserve?.ToString("N0") ?? "?"} CR, autonomía ~{estWeeks:0} semanas a {upkeepLabel}).";
    }

    private async Task<(bool Cacheable, string Result)> QueryEdsmSystemOutcomeAsync(string systemName, bool hideLocation = false, CancellationToken ct = default)
    {
        string raw = await _communitySync.QueryEdsmSystemSummaryAsync(systemName, ct, hideLocation).ConfigureAwait(false);
        string clean = SanitizeExternalText(raw);
        return (!IsNonCacheableResult(clean), clean);
    }

    private async Task<(bool Cacheable, string Result)> QuerySpanshNearestAsync(string serviceKey, CancellationToken ct = default)
    {
        if (!_configService.Current.EnableSpanshSystemData)
            return (false, "Spansh integration is disabled in Settings -> Integrations.");
        var state = _fileWatcher.State;
        var (ok, results, msg) = await _spanshService.SearchNearestServicesAsync(serviceKey, state.CurrentSystem, state.StarPos, ct: ct).ConfigureAwait(false);
        if (!ok || results.Count == 0)
            return (false, SanitizeExternalText(string.IsNullOrWhiteSpace(msg) ? $"Sin resultados en Spansh para {serviceKey}." : msg));

        var top = results.Take(3).Select(static r =>
            $"{r.SystemName} — {r.StationName} ({r.DistanceDisplay}, Pad {r.LandingPad})");
        return (true, SanitizeExternalText(string.Join(" | ", top)));
    }

    private async Task<string> QueryStationSnapshotAsync(string param, ShipState s, bool allowEdsmFallback, CancellationToken ct = default)
    {
        string[] parts = param.Split(new[] { '|', ':' }, 2, StringSplitOptions.TrimEntries);
        string kind = parts[0].ToLowerInvariant();
        string rawFilter = parts.Length > 1 ? parts[1].Trim() : "";
        string filter = rawFilter.ToLowerInvariant() is "" or "*" or "all" or "todo" or "todos" or "todas" or "list" or "lista"
            ? ""
            : rawFilter;

        if (kind == "shipyard")
        {
            if (s.Shipyard?.Available == true && s.Shipyard.Items.Count > 1 &&
                (string.IsNullOrWhiteSpace(s.StationName) || string.Equals(s.Shipyard.StationName, s.StationName, StringComparison.OrdinalIgnoreCase)))
            {
                return QueryStationSnapshot(param, s);
            }

            // Live EDSM fallback if local Shipyard.json is missing or hit the Odyssey 1-ship bug (only when EDSM is enabled)
            if (allowEdsmFallback && _configService.Current.EnableEdsmSync && s.Docked && !string.IsNullOrWhiteSpace(s.CurrentSystem) && !string.IsNullOrWhiteSpace(s.StationName))
            {
                var edsm = await EliteFileWatcherService.FetchEdsmShipyardAsync(s.CurrentSystem, s.StationName, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (edsm is { Items.Count: > 0 })
                {
                    var matches = edsm.Items
                        .Where(sh => string.IsNullOrWhiteSpace(filter) ||
                                     sh.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase))
                        .Take(25)
                        .Select(static sh => sh.ShipPrice > 0 ? $"{sh.DisplayName} ({sh.ShipPrice:N0} CR)" : sh.DisplayName)
                        .ToList();
                    return matches.Count == 0
                        ? $"No se vende '{filter}' en el astillero de {s.StationName} según EDSM."
                        : SanitizeExternalText($"Astillero {s.StationName} (EDSM, {edsm.Items.Count} naves en total): {string.Join(" | ", matches)}");
                }
            }
        }

        return QueryStationSnapshot(param, s);
    }

    internal string QueryStationSnapshot(string param, ShipState? stateOverride = null)
    {
        var s = stateOverride ?? _fileWatcher.State;
        string[] parts = param.Split(new[] { '|', ':' }, 2, StringSplitOptions.TrimEntries);
        string kind = parts[0].ToLowerInvariant();
        string rawFilter = parts.Length > 1 ? parts[1].Trim() : "";
        string filter = rawFilter.ToLowerInvariant() is "" or "*" or "all" or "todo" or "todos" or "todas" or "list" or "lista"
            ? ""
            : rawFilter;

        if (kind == "shipyard")
        {
            if (s.Shipyard?.Available != true || s.Shipyard.Items.Count == 0)
                return "No hay datos de astillero cargados todavía (en Elite Dangerous hay que abrir la pantalla de Astillero dentro de la estación para que el juego genere Shipyard.json).";
            var list = s.Shipyard.Items
                .Where(sh => string.IsNullOrWhiteSpace(filter) ||
                             sh.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                             sh.ShipType.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .Take(25)
                .Select(static sh => $"{sh.DisplayName} ({sh.ShipPrice:N0} CR)")
                .ToList();
            return list.Count == 0
                ? $"No se vende '{filter}' en el astillero de {s.Shipyard.StationName}."
                : $"Astillero {s.Shipyard.StationName} ({s.Shipyard.Items.Count} naves en total): {string.Join(" | ", list)}";
        }

        if (kind == "outfitting")
        {
            if (s.Outfitting?.Available != true || s.Outfitting.Items.Count == 0)
                return "No hay datos de equipamiento local cargados.";
            var list = s.Outfitting.Items
                .Where(m => string.IsNullOrWhiteSpace(filter) ||
                            m.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                            m.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .Take(10)
                .Select(static m => $"{m.DisplayName} ({m.BuyPrice:N0} CR)")
                .ToList();
            return list.Count == 0
                ? $"No se encontró módulo '{filter}' en el equipamiento de {s.Outfitting.StationName}."
                : $"Equipamiento {s.Outfitting.StationName}: {string.Join(" | ", list)}";
        }

        if (kind == "market")
        {
            if (s.Market?.Available != true || s.Market.Items.Count == 0)
                return "No hay datos de mercado local cargados.";
            var list = s.Market.Items
                .Where(m => string.IsNullOrWhiteSpace(filter) ||
                            m.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                            m.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .Take(8)
                .Select(static m => $"{m.DisplayName}: compra {m.BuyPrice:N0} CR (stock {m.Stock:N0}), venta {m.SellPrice:N0} CR (demanda {m.Demand:N0})")
                .ToList();
            return list.Count == 0
                ? $"No se encontró '{filter}' en el mercado de {s.Market.StationName}."
                : $"Mercado {s.Market.StationName}: {string.Join(" | ", list)}";
        }

        return $"Tipo de consulta de estación desconocido: {kind}";
    }

    internal string QueryFlightSafetyAndSar(ShipState rawState, ShipState safeState, bool hideLocation)
    {
        var sb = new StringBuilder();
        var now = DateTimeOffset.UtcNow;
        var safety = _deps.GetFlightSafety?.Invoke();
        if (safety is not null)
        {
            var sco = safety.CurrentSco;
            var srv = safety.CurrentSrv;
            sb.Append($"SCO: {(sco.Active ? $"ACTIVE ({sco.BurnRateTonsPerSec:0.00} T/s, empty in {sco.SecondsToEmpty?.ToString("0") ?? "?"}s, reserve warn={sco.ReserveWarningActive})" : "inactive")}. ");
            if (srv.Active)
            {
                string dist = srv.DistanceToShipMeters.HasValue ? $"{srv.DistanceToShipMeters.Value:0}m" : "n/a";
                sb.Append($"SRV: fuel {srv.SrvFuelPercent:0}%, cargo {srv.SrvCargoTons}t, ship dist {dist}, dismissed={srv.ShipDismissedInOrbit}, warn={srv.NearAutoDismissWarning}, crit={srv.ImminentAutoDismissCritical}. ");
            }
        }
        var sar = SearchAndRescueService.AnalyzeCargo(safeState);
        sb.Append(sar.HasSarCargo
            ? $"SAR cargo: {sar.TotalSarTons}t (occupied pods={sar.OccupiedEscapePods}, damaged={sar.DamagedEscapePods}, black boxes={sar.BlackBoxes}, other={sar.OtherSarTons}, stolen={sar.StolenSarTons}). "
            : "SAR cargo: none. ");
        var mega = SearchAndRescueService.EvaluateMegashipMaintenance(safeState.DockedStationType, safeState.StationName, now);
        if (mega.IsMegaship)
        {
            string stationLabel = hideLocation ? "Megaship" : (safeState.StationName ?? "Megaship");
            sb.Append($"Megaship {stationLabel}: maintenance in {Math.Max(0, mega.HoursUntilMaintenanceUtc):0.1}h (warning={mega.WithinWarningWindow}, {mega.NextMaintenanceUtc:ddd HH:mm} UTC).");
        }
        return sb.ToString().Trim();
    }

    internal string QueryEmergencyRescue(ShipState safeState, bool hideLocation)
    {
        var canopy = _deps.GetCanopyBreach?.Invoke()?.GetSnapshot(hideLocation);
        var rescue = EmergencyRescueService.BuildSnapshot(safeState, canopy);
        string repair = canopy is not null && !string.IsNullOrWhiteSpace(canopy.NearestRepairStation)
            ? $" Nearest repair: {(hideLocation ? StreamerPrivacyService.RedactedTag : $"{canopy.NearestRepairStation} ({canopy.NearestRepairSystem}, {canopy.NearestRepairDistanceLy?.ToString("0.0") ?? "?"} LY)")}."
            : "";
        return $"Emergency: distress={rescue.IsDistress} ({rescue.DistressReason}), codeRed={rescue.IsCodeRed}, canopyBreached={rescue.CanopyBreached} (O2={rescue.OxygenRemainingDisplay}, synth={canopy?.SynthesisChargesAvailable ?? 0}), hull={rescue.HullPercent:0}%, fuel={rescue.FuelPercent:0}%.{repair}";
    }

    internal string QueryGroundCz(bool hideLocation, bool hideCredits)
    {
        var gcz = _deps.GetGroundCz?.Invoke();
        if (gcz is null) return "Ground Conflict Zone tracker unavailable.";
        var snap = gcz.GetSnapshot(hideLocation, hideCredits);
        string bonds = hideCredits ? StreamerPrivacyService.RedactedTag : $"{snap.SessionBondCredits:N0} CR ({snap.CreditsPerHour:N0} CR/h)";
        return $"GCZ: active={snap.Active}, settlement={(hideLocation ? StreamerPrivacyService.RedactedTag : snap.SettlementName)}, roundKills={snap.RoundKills}, session={snap.Wins}W/{snap.Losses}L ({snap.SessionRounds} rounds, {snap.SessionKills} kills), bonds={bonds}, relogReminder={snap.RelogReminderActive}.";
    }

    internal string QueryTacticalEncounters(string param, bool hideLocation, bool hideCmdr)
    {
        var enc = _deps.GetTacticalEncounters?.Invoke();
        if (enc is null) return "Tactical Encounters service unavailable.";
        string q = (param ?? "").Trim();
        if (!string.IsNullOrEmpty(q) && !q.Equals("now", StringComparison.OrdinalIgnoreCase) && !q.Equals("recent", StringComparison.OrdinalIgnoreCase))
        {
            var r = enc.Lookup(q, hideLocation, hideCmdr);
            if (r is null) return $"No encounter record found for '{(hideCmdr ? StreamerPrivacyService.RedactedTag : q)}'.";
            return $"Encounter {r.PilotName} (tag={r.WatchlistTag}, ship={r.LastShip}, seen={r.TimesSeen}, interdictions={r.InterdictionsByPilot}, kills={r.KillsOfPilot}, system={r.LastSystem}).";
        }
        var recent = enc.GetRecent(8, hideLocation, hideCmdr);
        if (recent.Count == 0) return "No recent tactical encounters recorded.";
        return "Recent encounters: " + string.Join(" | ", recent.Select(static r => $"{r.PilotName} [{(string.IsNullOrEmpty(r.WatchlistTag) ? "none" : r.WatchlistTag)}] {r.LastShip} x{r.TimesSeen}"));
    }

    internal string QueryBuildComparator(bool hideLocation)
    {
        var cmp = _deps.GetOutfittingComparator?.Invoke();
        if (cmp is null) return "Outfitting Build Comparator unavailable.";
        var snap = cmp.GetSnapshot(hideLocation);
        if (string.IsNullOrWhiteSpace(snap.TargetBuildName) && snap.TargetModuleCount == 0)
            return "No target outfitting build loaded.";
        return $"Build Comparator '{snap.TargetBuildName}' ({snap.TargetShipType}): {snap.TargetModuleCount} modules, {snap.MissingTargetCount} missing, {snap.StationMatches.Count} available at current station{(hideLocation ? "" : $" ({snap.StationName})")}.";
    }

    internal string QueryAtRiskCapital(ShipState safeState, bool hideCredits)
    {
        var audit = _deps.GetRebuyAudit?.Invoke();
        if (audit is not null)
        {
            var snap = audit.GetSnapshot(hideCredits);
            return hideCredits
                ? $"At-Risk Capital: {StreamerPrivacyService.RedactedTag} (risk={snap.RiskLevel}, highG={snap.HighGravityRiskWarning})."
                : $"At-Risk Capital: {snap.TotalAtRiskCredits:N0} CR (Carto={snap.CartographyAtRisk:N0}, Exo={snap.ExobiologyAtRisk:N0}, Bounties={snap.BountiesAtRisk:N0}, Cargo={snap.CargoValueAtRisk:N0}, Rebuy={snap.RebuyCost:N0}), coverage={snap.CoverageRatio:0.0}x, risk={snap.RiskLevel}, highG={snap.HighGravityRiskWarning}.";
        }
        if (hideCredits) return $"At-Risk Capital: {StreamerPrivacyService.RedactedTag}.";
        return $"At-Risk Capital: Carto={safeState.UnsoldCartographyCredits:N0} CR, Exo={safeState.UnsoldExobiologyCredits:N0} CR, Cargo={safeState.CargoValueAtRiskCredits:N0} CR, Rebuy={safeState.ShipRebuyCost:N0} CR.";
    }

    internal string QueryJumpSandbox(string param, ShipState safeState)
    {
        var tel = ShipAutonomyService.BuildJumpSandboxTelemetry(safeState);
        string p = (param ?? "").Trim().ToLowerInvariant();
        int simCargo = tel.CurrentCargoTons;
        if (p is "empty" or "unladen" or "0")
            simCargo = 0;
        else if (int.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedCargo))
            simCargo = Math.Clamp(parsedCargo, 0, Math.Max(1000, tel.CargoCapacityTons));
        var res = ShipAutonomyService.SimulateJumpSandbox(tel, simCargo, tel.FuelMainTons);
        return $"Jump Sandbox (cargo={simCargo}/{tel.CargoCapacityTons}t, fuel={tel.FuelMainTons:0.0}/{tel.FuelMaxTons:0.0}t): singleJump={res.SingleJumpLy:0.00} LY, maxJumps={res.MaxJumpsRemaining}, totalRange={res.TotalRangeLy:0.0} LY, reachesNextRoute={res.ReachesNextRouteJump}.";
    }

    internal string QueryWingSync(bool hideLocation, bool hideCmdr)
    {
        var wing = _deps.GetWingSync?.Invoke();
        if (wing is null) return "Wingman Sync service unavailable.";
        var snap = wing.GetSnapshot(hideLocation, hideCmdr);
        if (!snap.Enabled) return "Wingman Sync is disabled (opt-in).";
        return $"Wing Sync ({snap.Mode}, connected={snap.IsConnected}, peers={snap.PeerCount}): {snap.StatusText}";
    }

    internal string QueryControlsTrainer(string param)
    {
        if (_deps.Bindings is null) return "Bindings service unavailable.";
        string[] parts = (param ?? "").Split('|', 2, StringSplitOptions.TrimEntries);
        string ctx = ControlsTrainerService.ContextAll;
        string query = "";
        if (parts.Length == 2)
        {
            ctx = parts[0].ToLowerInvariant();
            query = parts[1];
        }
        else if (parts.Length == 1 && !string.IsNullOrWhiteSpace(parts[0]))
        {
            string lower = parts[0].ToLowerInvariant();
            if (lower is "all" or "flight" or "combat" or "srv" or "onfoot" or "fss" or "camera")
                ctx = lower;
            else
                query = parts[0];
        }
        string lang = ReadInterfaceLanguage();
        var snap = ControlsTrainerService.Build(_deps.Bindings, ctx, query: query, language: lang);
        if (snap.Entries.Count == 0)
            return $"Controls ({snap.PresetName}): no matching bindings for context='{ctx}', query='{query}'.";
        var top = snap.Entries.Take(10).Select(static e => $"{e.DisplayName}: {e.PrimaryBind}{(string.IsNullOrWhiteSpace(e.SecondaryBind) ? "" : $" / {e.SecondaryBind}")}");
        return $"Controls ({snap.PresetName}, {snap.ReturnedCount}/{snap.TotalCount}): " + string.Join(" | ", top);
    }

    internal string QueryRavenColonial(ShipState safeState, bool hideLocation)
    {
        bool enabled;
        string buildId;
        lock (ConfigService.StateSyncRoot)
        {
            enabled = _configService.Current.EnableRavenColonial;
            buildId = _configService.Current.RavenColonialBuildId ?? "";
        }
        string status = _deps.GetRavenColonial?.Invoke()?.LastStatus ?? "unavailable";
        if (!enabled) return "Raven Colonial integration is disabled (opt-in).";
        return $"Raven Colonial: enabled=true, buildId={(hideLocation ? StreamerPrivacyService.RedactedTag : buildId)}, status={(hideLocation ? StreamerPrivacyService.RedactedTag : status)}, activeColonisationResources={safeState.Colonisation.Resources.Count}.";
    }

    internal string QuerySurfaceGuide(string param, ShipState safeState)
    {
        string q = (param ?? "").Trim();
        if (!string.IsNullOrEmpty(q))
        {
            var exo = ExobiologyVisualGuideCatalog.Resolve(q);
            if (exo is not null)
                return $"Exobiology Guide '{exo.DisplayName}': minSampleDistance={exo.MinDistanceMeters}m, terrain={exo.TerrainKey}, tip={exo.SearchTipKey}.";
            var site = SurfaceSiteTacticalCatalog.GetById(q);
            if (site is not null)
                return $"Surface Site '{site.Name}' ({site.Category}): {site.Summary} ({site.Nodes.Count} nodes, {site.ChecklistSteps.Count} checklist steps).";
        }
        string recId = SurfaceSiteTacticalCatalog.RecommendSiteId(safeState);
        var rec = SurfaceSiteTacticalCatalog.GetById(recId);
        return rec is not null
            ? $"Recommended Surface Site '{rec.Name}' ({rec.Category}): {rec.Summary}"
            : "Surface guide: specify a genus/species or tactical site id.";
    }

    internal string QuerySystemHealthAndRecorder(bool hideLocation)
    {
        var sb = new StringBuilder();
        var health = _deps.GetSystemHealth?.Invoke()?.Current;
        if (health is not null)
            sb.Append($"Health: gameRunning={health.GameRunning}, cpu={health.CpuPercent:0.0}%, ram={health.WorkingSetMb:0}MB, net={health.NetworkStatus}, frontierMs={health.FrontierLatencyMs?.ToString() ?? "n/a"}. ");
        var rec = _deps.GetFlightRecorder?.Invoke()?.GetStatus();
        if (rec is not null)
            sb.Append($"FlightRecorder: recording={rec.IsRecording}, replaying={rec.IsReplaying}, frames={rec.FramesRecorded}. ");
        var shots = _deps.GetScreenshotManager?.Invoke();
        if (shots is not null)
            sb.Append($"Screenshots: recent={shots.GetRecentScreenshots().Count}, hasDiscoveryCard={shots.HasLatestDiscoveryCard}. ");
        var binds = _deps.GetBindsLauncher?.Invoke();
        if (binds is not null && !hideLocation)
            sb.Append("BindsVault: ready. ");
        var ht = _deps.GetHeadTracking?.Invoke()?.CurrentState;
        if (ht is not null)
            sb.Append($"HeadTracking: enabled={ht.Enabled}, signal={ht.SignalActive}, lookingAway={ht.IsLookingAtSidePanel}, guiPanelOpen={ht.GuiPanelOpen}. ");
        var arch = _deps.GetJournalArchiver?.Invoke();
        if (arch is not null && !hideLocation)
        {
            var prev = arch.PreviewArchive();
            sb.Append($"JournalArchiver: candidates={prev.CandidateFileCount}, archives={prev.ExistingArchiveCount}, retained={prev.RetainedRecentFiles}.");
        }
        return sb.Length > 0 ? sb.ToString().Trim() : "System health/recorder services unavailable.";
    }

    internal string QueryFlightOps(string param, bool hideLocation)
    {
        string sub = string.IsNullOrWhiteSpace(param) ? "all" : param.Trim().ToLowerInvariant();
        string lang = ReadInterfaceLanguage();
        var parts = new List<string>();
        if (sub is "all" or "checklist" && _deps.GetFlightChecklist?.Invoke() is { } fc)
        {
            var s = fc.Current;
            parts.Add($"Checklist ({s.ProfileName}): {s.CompletedCount}/{s.TotalCount}, warnings={s.AutoWarningCount}, next='{s.NextPendingLabel}'.");
        }
        if (sub is "all" or "glide" && _deps.GetPlanetaryNav?.Invoke() is { } pn)
        {
            var s = pn.Current;
            string tgt = hideLocation ? StreamerPrivacyService.RedactedTag : s.TargetLabel;
            parts.Add($"PlanetaryNav: hasTarget={s.HasTarget} ({tgt}), voice={s.VoiceGuidanceEnabled}, glideAudio={s.GlideAudioEnabled}, bearing={s.BearingDegrees?.ToString("0") ?? "n/a"}°.");
        }
        if (sub is "all" or "route" && _deps.GetRouteFeeder?.Invoke() is { } rf)
        {
            var s = rf.Current;
            string nextSys = hideLocation ? StreamerPrivacyService.RedactedTag : s.NextSystemName;
            parts.Add($"RouteFeeder ({s.SourceName}): {s.CompletedCount}/{s.TotalCount} done, remaining={s.RemainingCount}, next='{nextSys}'.");
        }
        if (sub is "all" or "buckyball" && _deps.GetBuckyballTimer?.Invoke() is { } bb)
        {
            var s = bb.GetSnapshot(hideLocation, lang);
            parts.Add($"Buckyball: runActive={s.IsRunActive} ({s.ElapsedRunDisplay}), dockingActive={s.IsDockingTimerActive} ({s.CurrentDockingDisplay}), lastPb={s.LastDockingWasNewPb}.");
        }
        return parts.Count > 0 ? string.Join(" | ", parts) : $"FlightOps ({sub}): no matching service available.";
    }

    internal string QueryShipCare(string param, bool hideLocation, bool hideCarrier, bool hideCmdr, bool hideCredits)
    {
        string sub = string.IsNullOrWhiteSpace(param) ? "all" : param.Trim().ToLowerInvariant();
        string lang = ReadInterfaceLanguage();
        var parts = new List<string>();
        if (sub is "all" or "integrity" && _deps.GetShipIntegrity?.Invoke() is { } si)
        {
            var s = si.Current;
            string shipLabel = hideCmdr ? StreamerPrivacyService.RedactedTag : s.ShipLabel;
            parts.Add($"ShipIntegrity ({shipLabel}): {s.EstimatedIntegrityPercent:0.0}%, hullResist={s.EffectiveHullResistancePercent:0.0}%, needsMaint={s.NeedsAdvancedMaintenance}.");
        }
        if (sub is "all" or "carrier" && _deps.GetCarrierAnalytics?.Invoke() is { } ca)
        {
            var u = ca.GetUpkeepForecast(hideCredits, hideCarrier);
            var m = ca.GetMarketMonitor(hideLocation, hideCredits, hideCarrier);
            parts.Add(u.HasCarrier
                ? $"CarrierAnalytics: runway={u.RunwayWeeks:0.0}w, orders={m.ActiveBuyOrders}B/{m.ActiveSellOrders}S, lowStock={m.LowStockAlertCount}, arb={m.ArbitrageOpportunityCount}."
                : "CarrierAnalytics: no carrier.");
        }
        if (sub is "all" or "asteroids" && _deps.GetAsteroidRespawns?.Invoke() is { } ar)
        {
            var s = ar.GetSnapshot(language: lang, hideSensitiveLocation: hideLocation);
            parts.Add($"AsteroidRespawns: cooldown={s.ActiveCooldownCount}, ready={s.ReadyCount} (laser={s.LaserCooldownHours}h, core={s.CoreCooldownDays}d).");
        }
        if (sub is "all" or "smuggling" && _deps.GetSmugglingAndRareGoods?.Invoke() is { } sr)
        {
            var sm = sr.GetSmugglingSnapshot(hideLocation);
            var rg = sr.GetRareGoodsSnapshot(hideLocation);
            parts.Add($"Smuggling: illicit={sm.HasIllicitCargo}, stolen={sm.StolenTons}t, wantedPax={sm.WantedPassengerCount}, risk={sm.RiskLevel}. RareGoods: lots={rg.ActiveLots}, tons={rg.TotalTons}, optimalReady={rg.OptimalReadyCount}.");
        }
        if (sub is "all" or "notes" && _deps.GetFieldNotes?.Invoke() is { } fn)
        {
            parts.Add(fn.BuildVoiceSummary(hideSensitiveLocation: hideLocation || hideCarrier));
        }
        return parts.Count > 0 ? string.Join(" | ", parts) : $"ShipCare ({sub}): no matching service available.";
    }

    internal string QueryCombatExtended(string param, ShipState rawState, bool hideLocation, bool hideCmdr, bool hideCredits)
    {
        string sub = string.IsNullOrWhiteSpace(param) ? "all" : param.Trim().ToLowerInvariant();
        string lang = ReadInterfaceLanguage();
        var parts = new List<string>();
        if (sub is "all" or "ax" && _deps.GetAntiXenoTactical?.Invoke() is { } ax)
            parts.Add(ax.BuildVoiceSummary(forceHideCredits: hideCredits));
        if (sub is "all" or "notoriety" && _deps.GetNotorietyTracker?.Invoke() is { } nt)
        {
            var s = nt.GetSnapshot(lang);
            parts.Add($"Notoriety: {s.NotorietyLevel}/{s.MaxNotoriety}, canUseIF={s.CanUseInterstellarFactors}, cooldown={s.TotalCooldownDisplay}.");
        }
        if (sub is "all" or "slf" && _deps.GetSlfCrewTracker?.Invoke() is { } slf)
        {
            var s = slf.GetSnapshot(lang, hideCredits);
            parts.Add($"SLF Crew: hangar={s.HasFighterHangarInstalled}, activePilot={s.HasActivePilot}, warning={s.UndockWithoutPilotWarning}, count={s.CrewCount}{(hideCredits ? "" : $", wages={s.TotalWagesDisplay}")}.");
        }
        if (sub is "all" or "postmortem" && _deps.GetCombatPostMortem?.Invoke() is { } pm)
        {
            var s = pm.GetSnapshot(hideLocation, lang, hideCmdr, hideCredits);
            parts.Add($"CombatPostMortem: hasReport={s.HasReport}, active={s.HasActiveIncident}, events={s.RecentEventsCount}. {s.Summary}");
        }
        if (sub is "all" or "afk" && _deps.GetAfkGuardian?.Invoke() is { } afk)
        {
            var s = afk.GetSnapshot(lang);
            parts.Add($"AfkGuardian: enabled={s.Enabled}, alarm={s.AlarmActive}, reason='{s.ActiveReason}'.");
        }
        if (sub is "all" or "cqc" && _deps.GetCqcTracker?.Invoke() is { } cqc)
        {
            var s = cqc.GetSnapshot(lang, hideCredits);
            parts.Add($"CQC: rank={s.RankName} ({s.RankProgressPercent}%), kills={s.TotalKills}, KD={s.KdRatio:0.00}, inSession={s.InCqcSessionNow}.");
        }
        if (sub is "all" or "comms" && _deps.GetCommsHub?.Invoke() is { } ch)
        {
            var s = ch.GetSnapshot(maskTargetsAndCmdr: hideCmdr, rawState: rawState, maskBody: hideLocation || hideCmdr);
            parts.Add($"CommsHub: translator={s.TranslatorEnabled}, msgs={s.MessageCount}, translated={s.TranslatedCount}, presets={s.QuickReplies.Count}.");
        }
        return parts.Count > 0 ? string.Join(" | ", parts) : $"CombatExt ({sub}): no matching service available.";
    }

    internal string QueryLoreAndCodex(string param, bool hideLocation, bool hideCmdr, bool hideCredits)
    {
        string sub = string.IsNullOrWhiteSpace(param) ? "all" : param.Trim().ToLowerInvariant();
        string lang = ReadInterfaceLanguage();
        var parts = new List<string>();
        if (sub is "all" or "codex" && _deps.GetCodexTracker?.Invoke() is { } cx)
        {
            var s = cx.GetSnapshot(hideLocation, lang);
            parts.Add($"Codex: region={(hideLocation ? StreamerPrivacyService.RedactedTag : s.CurrentRegion)}, discovered={s.TotalDiscoveredEntries}, regions={s.RegionsVisitedCount}/{s.TotalRegions}.");
        }
        if (sub is "all" or "lore" && _deps.GetLoreRadar?.Invoke() is { } lr)
        {
            var s = lr.GetSnapshot(hideLocation, lang);
            parts.Add($"LoreRadar: nearbyUnvisited={s.NearbyUnvisitedCount}, visited={s.TotalVisitedCount}/{s.TotalCatalogCount}.");
        }
        if (sub is "all" or "cadet" && _deps.GetCadetTutor?.Invoke() is { } ct)
        {
            var s = ct.GetSnapshot(lang);
            parts.Add($"CadetTutor: enabled={s.Enabled}, completed={s.CompletedCount}/{s.TotalMilestones}, latest='{s.LatestTipTitle}'.");
        }
        if (sub is "all" or "profiles" && _deps.GetCommanderProfiles?.Invoke() is { } cp)
        {
            var s = cp.CurrentSnapshot;
            parts.Add($"CommanderProfiles: count={s.DiscoveredCount}, active={(hideCmdr ? StreamerPrivacyService.RedactedTag : s.ActiveCommanderName)}, autoSwitch={s.AutoSwitchOnJournal}.");
        }
        if (sub is "all" or "vision" && _deps.GetSpecializedVision?.Invoke() is { } sv)
        {
            string missionInfo = sv.LastMissionScan is null ? "none" : (hideCredits || hideLocation ? "redacted" : $"{sv.LastMissionScan.Missions.Count} missions");
            string pioneerInfo = sv.LastPioneerScan is null ? "none" : (hideCredits || hideLocation ? "redacted" : $"{sv.LastPioneerScan.Items.Count} items");
            parts.Add($"SpecializedVision: missionBoard={missionInfo}, pioneerShop={pioneerInfo}.");
        }
        return parts.Count > 0 ? string.Join(" | ", parts) : $"LoreCodex ({sub}): no matching service available.";
    }

    internal string QueryShipAutonomy(ShipState safeState)
    {
        var snap = _deps.GetShipAutonomy?.Invoke()?.Current;
        if (snap is null)
            return $"Fuel: {safeState.FuelMain:0.0}/{safeState.FuelMax:0.0} t, maxJump={safeState.MaxJumpRangeLy:0.0} LY.";
        return $"Autonomy: fuel={snap.TotalFuelTons:0.0}t, burn={snap.BurnRateTonsPerHour:0.00}t/h, remaining={snap.AutonomyDisplay}, jumpRange={snap.CurrentJumpRangeLy:0.0} LY, maxJumps={snap.MaxJumpsRemaining}, totalRange={snap.TotalRangeRemainingLy:0.0} LY, power={snap.ActivePowerMw:0.00} MW, thermal={snap.ThermalState}.";
    }

    internal string QueryStationQuickFlip(ShipState safeState, bool hideLocation, bool hideCredits)
    {
        var snap = StationQuickFlipEvaluator.Evaluate(safeState, ReadInterfaceLanguage(), hideLocation);
        if (!snap.HasMarket) return "Station Quick-Flip: no local market data loaded.";
        if (hideCredits) return $"Station Quick-Flip: {snap.BargainCount} bargains (profits hidden by privacy).";
        return $"Station Quick-Flip ({snap.StationName}): {snap.BargainCount} bargains, bestProfit={snap.BestPotentialProfitCredits:N0} CR. {snap.Summary}";
    }

    internal string QueryPadSizeGuard(ShipState safeState, bool hideLocation)
    {
        var snap = PadSizeGuardEvaluator.Evaluate(safeState, ReadInterfaceLanguage(), hideLocation ? null : _spanshService.State.Snapshot, hideLocation);
        return $"Pad Size Guard ({snap.ShipType}, pad {snap.ShipPadSize}): conflicts={snap.ConflictCount}, badge={snap.StatusBadge}. {snap.Summary}";
    }

    internal string QueryBulkSalesTax(ShipState safeState, bool hideLocation, bool hideCredits)
    {
        var snap = BulkSalesTaxEvaluator.Evaluate(safeState, hideLocation);
        if (!snap.HasWarnings) return "Bulk Sales Tax: no warnings for current cargo/market.";
        return hideCredits
            ? $"Bulk Sales Tax: {snap.AffectedCount} affected commodities (critical={snap.HasCritical})."
            : $"Bulk Sales Tax ({snap.StationName}): {snap.AffectedCount} affected (critical={snap.HasCritical}). {snap.Summary}";
    }

    internal string QueryStoredModulesOptimizer(ShipState safeState, bool hideLocation)
    {
        var snap = StoredModulesOptimizerService.Analyze(safeState);
        return hideLocation
            ? $"Stored Modules: {snap.TotalCount}/{snap.MaxSlots} ({snap.UsagePercent:0}%), engineered={snap.EngineeredCount}, duplicates={snap.UnengineeredDuplicateCount}, hot={snap.HotCount}."
            : $"Stored Modules: {snap.Summary}";
    }

    internal string QueryAstrophotography(ShipState safeState, bool hideLocation)
    {
        var snap = AstrophotographyService.Evaluate(safeState, language: ReadInterfaceLanguage(), hideLocation: hideLocation);
        return $"Astrophotography: {snap.OpportunityCount} opportunities (eclipse={snap.HasImminentEclipse}). {snap.Summary}";
    }

    internal string QueryUnlockRoadmap(ShipState safeState)
    {
        var snap = UnlockRoadmapService.Evaluate(safeState, ReadInterfaceLanguage());
        return $"Unlock Roadmap: unlocked={snap.UnlockedCount}/{snap.TotalTracked}, ready={snap.ReadyToUnlockCount}, near={snap.NearCompletionCount}. Next: {snap.NextRecommendedAction}";
    }

    internal string QueryRareGoods(ShipState safeState, bool hideLocation)
    {
        if (hideLocation)
            return "Nearby Rare Goods hidden by Streamer Privacy (location protected).";
        return RareGoodsFinderCatalog.BuildNearbySummary(safeState.StarPos, safeState.CurrentSystem);
    }

    private string ReadInterfaceLanguage()
    {
        lock (ConfigService.StateSyncRoot)
            return _configService.Current.InterfaceLanguage;
    }
}
