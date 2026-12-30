// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/AiCopilot/AiCopilotService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Conversational COVAS AI copilot orchestrator supporting Ollama, Gemini,
//              OpenAI, voice input, ReAct queries, actions, proposals, and dynamic commentary.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;
using HUDnopy.Services.AiCopilot;
using HUDnopy.Services.Integrations;
using static HUDnopy.Services.JsonElementExtensions;

namespace HUDnopy.Services;

/// <summary>
/// Represents a pending Level 3 configuration proposal queued for commander confirmation.
/// </summary>
public sealed record AiConfigProposal(string Id, string Key, string Value, string QuestionSummary);

/// <summary>
/// Conversational COVAS AI copilot orchestrating prompt building, LLM streaming, ReAct queries,
/// embedded actions, configuration proposals, voice pipelines, and zero-token tactical commentary.
/// </summary>
public sealed partial class AiCopilotService : ICommanderScopedService, IDisposable
{
    public const string StateFileName = "covas-state.json";

    private string AiSettingsLoc(string key, string? langOverride = null) =>
        SettingsTranslations.ForLanguage(string.IsNullOrWhiteSpace(langOverride) ? _configService.Current.InterfaceLanguage : langOverride)[key];
    private const int MaxPersistedHistoryMessages = 16;
    private const int MaxPersistedMemoryItems = 30;

    private sealed record CovasHistoryEntry(string Role, string Content);
    private sealed record CovasCommanderState(
        List<string> Memory,
        List<CovasHistoryEntry> History,
        string UpdatedUtc);

    private static readonly JsonSerializerOptions CommanderStateJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly Lock _statePersistenceLock = new();
    private string? _commanderStatePath;
    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly InputSimulatorService _inputSimulator;
    private readonly SpanshSystemDataService _spanshService;
    private readonly CommunitySyncService _communitySync;
    private readonly GalnetService _galnetService;
    private readonly GalaxyStatusService _galaxyStatus;
    private readonly AlertSpeechService _speechService;
    private readonly EliteBgsWatchlistService? _eliteBgsWatchlist;
    private readonly ArdentMarketService? _ardentMarket;
    private readonly EdastroCanonnService? _edastroCanonn;
    private readonly DiscordIntegrationService? _discord;
    private readonly FrontierCapiService? _frontierCapi;
    private readonly AlertService? _alertService;
    private readonly GameEventHub _gameEvents;

    private readonly IAiProviderClient _providerClient;
    private readonly bool _ownsProviderClient;
    private readonly AiConfigProposalManager _proposalManager;
    private readonly AiQueryExecutor _queryExecutor;
    private readonly AiPromptBuilder _promptBuilder;

    private string _announcedPvpWarningSystem = "";

    public Func<string>? WebHudStatusProvider { get; set; }
    public bool IsThinking => _askLock.CurrentCount == 0 || Volatile.Read(ref _dynamicEventBusy) != 0;
    public GalpediaService? Galpedia { get; set; }
    public CockpitRadioService? CockpitRadio { get; set; }
    public IScreenCaptureProvider? ScreenCaptureProvider { get; set; }
    public SpanshFactionsDumpService? SpanshFactionsDump { get; set; }
    public CommanderLogbookService? Logbook { get; set; }
    public SpecializedVisionService? SpecializedVision { get; set; }
    public FlightChecklistService? FlightChecklist { get; set; }
    public PlanetaryNavigationAssistService? PlanetaryNav { get; set; }
    public RouteFeederService? RouteFeeder { get; set; }
    public CarrierOperationsAnalyticsService? CarrierAnalytics { get; set; }
    public AntiXenoTacticalService? AntiXenoTactical { get; set; }
    public SmugglingAndRareGoodsService? SmugglingAndRareGoods { get; set; }
    public CommanderProfileService? CommanderProfiles { get; set; }
    public FieldNotesService? FieldNotes { get; set; }
    public GalnetVoiceReaderService? GalnetPlayer { get; set; }
    public StreamerPrivacyService? StreamerPrivacy { get; set; }

    private readonly Lock _historyLock = new();
    private readonly List<(string Role, string Content)> _history = new();
    private readonly SemaphoreSlim _askLock = new(1, 1);
    private readonly Lock _activeRequestCtsLock = new();
    private readonly HashSet<CancellationTokenSource> _activeRequestCtsSet = new();
    private long _lastDynamicEventUtcTicks;
    private long _lastRadioChatterUtcTicks;
    private readonly Lock _signalDedupeLock = new();
    private readonly Dictionary<string, long> _lastApproachBriefingsUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _announcedSignalsInSystem = new(StringComparer.OrdinalIgnoreCase);
    private int _dynamicEventBusy;
    private readonly CancellationTokenSource _timerCts = new();
    private readonly Lock _proactiveStateLock = new();
    private string _lastSpokenReply = "";
    private long _wakeWordFollowUpUntilUtcTicks;
    private long _commanderGeneration;
    private string _announcedExoBody = "";
    private string _announcedExoSpecies = "";
    private int _announcedExoSamples = -1;
    private volatile bool _announcedFuelScoopFull;
    private int _zeroTokenResponses;
    private int _llmTurns;
    private volatile bool _disposed;

    public int ZeroTokenResponses => Volatile.Read(ref _zeroTokenResponses);
    public int LlmTurns => Volatile.Read(ref _llmTurns);
    public event Action? MetricsChanged;
    public event Action<string, string>? TimerCompleted;

    private readonly Lock _obsExchangeLock = new();
    private (string Prompt, string Reply, DateTimeOffset TimestampUtc) _lastCovasExchange = ("", "", DateTimeOffset.MinValue);

    public (string Prompt, string Reply, DateTimeOffset TimestampUtc) LastCovasExchange
    {
        get
        {
            lock (_obsExchangeLock)
                return _lastCovasExchange;
        }
    }

    private ShipState GetEffectiveStateForCopilot()
    {
        if (StreamerPrivacy is { } sp)
        {
            var ps = sp.GetSettingsSnapshot();
            if (StreamerPrivacyService.ShouldRedact(ps, "desktop"))
                return sp.CreateSanitizedSnapshot(_fileWatcher.State, ps, "desktop");
        }
        return _fileWatcher.State;
    }

    private string RedactForDisplayIfPrivacyActive(string text)
    {
        if (string.IsNullOrEmpty(text) || StreamerPrivacy is not { } sp)
            return text;
        var ps = sp.GetSettingsSnapshot();
        return StreamerPrivacyService.ShouldRedact(ps, "desktop")
            ? StreamerPrivacyService.RedactFreeText(text, _fileWatcher.State, ps, "desktop")
            : text;
    }

    private string RedactForTtsBeforeNormalize(string text)
    {
        if (string.IsNullOrEmpty(text) || StreamerPrivacy is not { } sp)
            return text;
        var ps = sp.GetSettingsSnapshot();
        return StreamerPrivacyService.ShouldRedact(ps, "tts")
            ? StreamerPrivacyService.RedactFreeText(text, _fileWatcher.State, ps, "tts")
            : text;
    }

    private static void InvokeSafe(Action? handler, string eventName)
    {
        if (handler is null)
            return;
        foreach (var sub in Delegate.EnumerateInvocationList(handler))
        {
            try { sub(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("AI.Copilot", $"{eventName} subscriber failed: {ex.Message}"); }
        }
    }

    private static void InvokeSafe<T>(Action<T>? handler, T arg, string eventName)
    {
        if (handler is null)
            return;
        foreach (var sub in Delegate.EnumerateInvocationList(handler))
        {
            try { sub(arg); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("AI.Copilot", $"{eventName} subscriber failed: {ex.Message}"); }
        }
    }

    private static void InvokeSafe<T1, T2>(Action<T1, T2>? handler, T1 arg1, T2 arg2, string eventName)
    {
        if (handler is null)
            return;
        foreach (var sub in Delegate.EnumerateInvocationList(handler))
        {
            try { sub(arg1, arg2); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("AI.Copilot", $"{eventName} subscriber failed: {ex.Message}"); }
        }
    }

    /// <summary>
    /// Returns the effective COVAS personality, verbosity, voice DSP, and Piper voice for the active ship.
    /// </summary>
    public ResolvedCovasProfile GetActiveCovasProfile() =>
        ShipCovasProfileResolver.ResolveActiveProfile(_configService.Current, _fileWatcher.State);

    public event Action<string, string>? CopilotMessageAdded;
    public event Action<string>? CopilotStreamChunk;
    public event Action<string>? VoiceTranscriptReady;
    public event Action<AiConfigProposal>? ConfigProposalSuggested;
    public event Action? ConfigProposalApplied;
    public event Action<string, string>? SpanshRouteRequested;
    public event Action<string>? SpanshServiceRequested;
    public event Action<string>? CopySystemRequested;
    public event Action<string>? SurfaceBookmarkSaveRequested;
    public event Action<string>? SurfaceNavigateRequested;
    public event Action<string, bool>? SpanshItemRequested;
    public event Action<string>? ExportShipRequested;
    public event Action<string>? UiNavigationRequested;
    public event Action? SpanshTradeRequested;
    public event Action<string>? SpanshMiningRequested;
    public event Action? ColonisationSupplierRequested;
    public event Action<string>? WishlistAddRequested;
    public event Action<double>? TritiumCalcRequested;
    public event Action? MemoryChanged;
    public long LastResponseLatencyMs { get; private set; }
    public long LastFirstTokenLatencyMs { get; private set; }
    public bool LastThinkingUsed { get; private set; }
    public WhisperSttService? OfflineWhisperStt { get; set; }
    public DeclarativePluginService? DeclarativePlugins { get; set; }
    public PowerplayTacticalService? PowerplayTactical { get; set; }
    public ShipIntegrityService? ShipIntegrity { get; set; }
    public AsteroidRespawnService? AsteroidRespawns { get; set; }
    public CommsHubService? CommsHub { get; set; }
    public NotorietyTrackerService? NotorietyTracker { get; set; }
    public SlfCrewTrackerService? SlfCrewTracker { get; set; }
    public CombatPostMortemService? CombatPostMortem { get; set; }
    public BuckyballTimerService? BuckyballTimer { get; set; }
    public RebuyAuditService? RebuyAudit { get; set; }
    public AfkGuardianService? AfkGuardian { get; set; }
    public CadetTutorService? CadetTutor { get; set; }
    public CqcTrackerService? CqcTracker { get; set; }
    public CodexTrackerService? CodexTracker { get; set; }
    public LoreRadarService? LoreRadar { get; set; }
    public FlightSafetyCopilotService? FlightSafety { get; set; }
    public CanopyBreachProtocolService? CanopyBreach { get; set; }
    public GroundConflictZoneService? GroundCz { get; set; }
    public SessionLedgerService? SessionLedger { get; set; }
    public TacticalEncounterService? TacticalEncounters { get; set; }
    public OutfittingBuildComparatorService? OutfittingComparator { get; set; }
    public RavenColonialService? RavenColonial { get; set; }
    public WingSyncService? WingSync { get; set; }
    public BindsProfileLauncherService? BindsLauncher { get; set; }
    public ScreenshotManagerService? ScreenshotManager { get; set; }
    public FlightRecorderService? FlightRecorder { get; set; }
    public SystemHealthMonitorService? SystemHealth { get; set; }
    public MobilePushNotificationService? MobilePush { get; set; }
    public ShipAutonomyService? ShipAutonomy { get; set; }
    public JournalArchiverService? JournalArchiver { get; set; }
    public HeadTrackingService? HeadTracking { get; set; }

    public AiCopilotService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        BindingsService bindingsService,
        InputSimulatorService inputSimulator,
        SpanshSystemDataService spanshService,
        CommunitySyncService communitySync,
        GalnetService galnetService,
        GalaxyStatusService galaxyStatus,
        AlertSpeechService speechService,
        GameEventHub gameEvents,
        EliteBgsWatchlistService? eliteBgsWatchlist = null,
        ArdentMarketService? ardentMarket = null,
        EdastroCanonnService? edastroCanonn = null,
        DiscordIntegrationService? discord = null,
        FrontierCapiService? frontierCapi = null,
        AlertService? alertService = null)
        : this(
            configService,
            fileWatcher,
            bindingsService,
            inputSimulator,
            spanshService,
            communitySync,
            galnetService,
            galaxyStatus,
            speechService,
            gameEvents,
            eliteBgsWatchlist,
            ardentMarket,
            edastroCanonn,
            discord,
            frontierCapi,
            alertService,
            providerClient: null)
    {
    }

    internal AiCopilotService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        BindingsService bindingsService,
        InputSimulatorService inputSimulator,
        SpanshSystemDataService spanshService,
        CommunitySyncService communitySync,
        GalnetService galnetService,
        GalaxyStatusService galaxyStatus,
        AlertSpeechService speechService,
        GameEventHub gameEvents,
        EliteBgsWatchlistService? eliteBgsWatchlist,
        ArdentMarketService? ardentMarket,
        EdastroCanonnService? edastroCanonn,
        DiscordIntegrationService? discord,
        FrontierCapiService? frontierCapi,
        AlertService? alertService,
        IAiProviderClient? providerClient)
    {
        _configService = configService;
        _fileWatcher = fileWatcher;
        _inputSimulator = inputSimulator;
        _spanshService = spanshService;
        _communitySync = communitySync;
        _galnetService = galnetService;
        _galaxyStatus = galaxyStatus;
        _speechService = speechService;
        _eliteBgsWatchlist = eliteBgsWatchlist;
        _ardentMarket = ardentMarket;
        _edastroCanonn = edastroCanonn;
        _discord = discord;
        _frontierCapi = frontierCapi;
        _alertService = alertService;
        _gameEvents = gameEvents;

        _providerClient = providerClient ?? new HttpAiProviderClient();
        _ownsProviderClient = providerClient is null;

        _proposalManager = new AiConfigProposalManager(
            configService,
            fileWatcher,
            speechService,
            eliteBgsWatchlist,
            discord,
            () => CockpitRadio,
            ClearWakeWordFollowUpWindow,
            reply => Volatile.Write(ref _lastSpokenReply, RedactForDisplayIfPrivacyActive(reply)),
            () => WingSync);
        _proposalManager.ConfigProposalSuggested += proposal => InvokeSafe(ConfigProposalSuggested, proposal, nameof(ConfigProposalSuggested));
        _proposalManager.ConfigProposalApplied += () => InvokeSafe(ConfigProposalApplied, nameof(ConfigProposalApplied));

        _queryExecutor = new AiQueryExecutor(
            configService,
            fileWatcher,
            spanshService,
            communitySync,
            galaxyStatus,
            _providerClient,
            eliteBgsWatchlist,
            ardentMarket,
            edastroCanonn,
            discord,
            frontierCapi,
            alertService,
            () => Galpedia,
            () => CockpitRadio,
            () => WebHudStatusProvider?.Invoke(),
            sys => InvokeSafe(CopySystemRequested, sys, nameof(CopySystemRequested)),
            () => SpanshFactionsDump,
            RecordLlmTurn,
            () => StreamerPrivacy,
            new AiQueryDependencies(
                Bindings: bindingsService,
                GetFlightSafety: () => FlightSafety ?? _alertService?.FlightSafetyCopilot,
                GetCanopyBreach: () => CanopyBreach,
                GetGroundCz: () => GroundCz,
                GetSessionLedger: () => SessionLedger,
                GetTacticalEncounters: () => TacticalEncounters,
                GetOutfittingComparator: () => OutfittingComparator,
                GetRebuyAudit: () => RebuyAudit,
                GetShipAutonomy: () => ShipAutonomy,
                GetRavenColonial: () => RavenColonial,
                GetWingSync: () => WingSync,
                GetBindsLauncher: () => BindsLauncher,
                GetScreenshotManager: () => ScreenshotManager,
                GetFlightRecorder: () => FlightRecorder,
                GetSystemHealth: () => SystemHealth,
                GetFlightChecklist: () => FlightChecklist,
                GetPlanetaryNav: () => PlanetaryNav,
                GetRouteFeeder: () => RouteFeeder,
                GetBuckyballTimer: () => BuckyballTimer,
                GetCarrierAnalytics: () => CarrierAnalytics,
                GetShipIntegrity: () => ShipIntegrity,
                GetAsteroidRespawns: () => AsteroidRespawns,
                GetSmugglingAndRareGoods: () => SmugglingAndRareGoods,
                GetFieldNotes: () => FieldNotes,
                GetAntiXenoTactical: () => AntiXenoTactical,
                GetNotorietyTracker: () => NotorietyTracker,
                GetSlfCrewTracker: () => SlfCrewTracker,
                GetCombatPostMortem: () => CombatPostMortem,
                GetAfkGuardian: () => AfkGuardian,
                GetCqcTracker: () => CqcTracker,
                GetCommsHub: () => CommsHub,
                GetCodexTracker: () => CodexTracker,
                GetLoreRadar: () => LoreRadar,
                GetCadetTutor: () => CadetTutor,
                GetCommanderProfiles: () => CommanderProfiles,
                GetSpecializedVision: () => SpecializedVision,
                GetJournalArchiver: () => JournalArchiver,
                GetHeadTracking: () => HeadTracking));

        _promptBuilder = new AiPromptBuilder(
            bindingsService,
            galnetService,
            galaxyStatus,
            _queryExecutor,
            _proposalManager,
            () => CockpitRadio,
            () => PowerplayTactical,
            () => StreamerPrivacy);

        _gameEvents.JournalEventReceived += OnJournalEventReceived;
        _fileWatcher.StateUpdated += OnShipStateUpdated;
        if (_eliteBgsWatchlist is not null)
            _eliteBgsWatchlist.ConflictDetected += OnEliteBgsConflictDetected;
        _communitySync.EdsmSystemIntelUpdated += OnEdsmSystemIntelUpdated;
    }

    public IReadOnlyList<AiConfigProposal> GetPendingConfigProposals() =>
        _proposalManager.GetPendingConfigProposals();

    public bool DismissConfigProposal(string proposalId) =>
        _proposalManager.DismissConfigProposal(proposalId);

    public (int AppliedCount, string Message) ApplyAllConfigProposals() =>
        _proposalManager.ApplyAllConfigProposals();

    public int DismissAllConfigProposals() =>
        _proposalManager.DismissAllConfigProposals();

    public (bool Success, string Message) ApplyConfigProposal(string proposalId) =>
        _proposalManager.ApplyConfigProposal(proposalId);

    private bool IsAlertVoiceHandledByAlertService(AppConfig cfg, string alertId)
    {
        if (_alertService is null)
            return false;

        lock (ConfigService.StateSyncRoot)
            return cfg.AlertPreferences is not null && cfg.AlertPreferences.TryGetValue(alertId, out var pref) && pref.VoiceEnabled;
    }

    private void OnShipStateUpdated(ShipState state)
    {
        if (_disposed || _fileWatcher.IsReplayMode || !state.HasStatusTelemetry)
            return;

        var cfg = _configService.Current;
        if (!cfg.EnableAiCopilot)
            return;

        // 1. Observatory BioInsights-style genetic sample distance reached alert (0 tokens)
        if (state.ExobiologyTracker is { SamplesCollected: > 0 and < 3 } exo &&
            double.IsFinite(exo.RequiredDistanceMeters) &&
            double.IsFinite(exo.CurrentDistanceMeters) &&
            exo.RequiredDistanceMeters > 0 &&
            exo.CurrentDistanceMeters >= exo.RequiredDistanceMeters)
        {
            bool maybeNewExo =
                Volatile.Read(ref _announcedExoSamples) != exo.SamplesCollected ||
                !string.Equals(Volatile.Read(ref _announcedExoSpecies), exo.Species, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Volatile.Read(ref _announcedExoBody), exo.BodyName, StringComparison.OrdinalIgnoreCase);
            bool shouldAnnounceExo = false;
            if (maybeNewExo)
            {
                lock (_proactiveStateLock)
                {
                    if (_announcedExoSamples != exo.SamplesCollected ||
                        !string.Equals(_announcedExoSpecies, exo.Species, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(_announcedExoBody, exo.BodyName, StringComparison.OrdinalIgnoreCase))
                    {
                        Volatile.Write(ref _announcedExoBody, exo.BodyName);
                        Volatile.Write(ref _announcedExoSpecies, exo.Species);
                        Volatile.Write(ref _announcedExoSamples, exo.SamplesCollected);
                        shouldAnnounceExo = true;
                    }
                }
            }
            if (shouldAnnounceExo)
            {
                var ops = OperationsTranslations.ForLanguage(cfg.InterfaceLanguage);
                var cult = LanguageCatalog.GetCulture(cfg.InterfaceLanguage);
                string msg = string.Format(cult, ops["covasExoDistanceReady"], exo.Species, exo.CurrentDistanceMeters.ToString("0", cult), exo.SamplesCollected + 1);
                InvokeSafe(CopilotMessageAdded, "COVAS (Exobio)", RedactForDisplayIfPrivacyActive(msg), nameof(CopilotMessageAdded));
                if (cfg.AiSpeakReplies && !IsAlertVoiceHandledByAlertService(cfg, "exobio-sample-ready"))
                    _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(RedactForTtsBeforeNormalize(msg), cfg.InterfaceLanguage));
            }
        }

        // 2. EDDI-style fuel scoop tank full announcement (0 tokens)
        if (state.InMainShip && state.HasFuelTelemetry && double.IsFinite(state.FuelMax) && state.FuelMax > 0 && double.IsFinite(state.FuelMain))
        {
            bool belowReset = state.FuelMain < state.FuelMax * 0.94;
            bool reachedFull = state.ScoopingFuel && state.FuelMain >= state.FuelMax * 0.995;
            bool shouldAnnounceFuel = false;
            if ((belowReset && _announcedFuelScoopFull) || (reachedFull && !_announcedFuelScoopFull))
            {
                lock (_proactiveStateLock)
                {
                    if (belowReset)
                    {
                        _announcedFuelScoopFull = false;
                    }
                    else if (reachedFull && !_announcedFuelScoopFull)
                    {
                        _announcedFuelScoopFull = true;
                        shouldAnnounceFuel = true;
                    }
                }
            }
            if (shouldAnnounceFuel)
            {
                var ops = OperationsTranslations.ForLanguage(cfg.InterfaceLanguage);
                string msg = ops["covasFuelTankFull"];
                InvokeSafe(CopilotMessageAdded, "COVAS (Fuel)", RedactForDisplayIfPrivacyActive(msg), nameof(CopilotMessageAdded));
                if (cfg.AiSpeakReplies && !IsAlertVoiceHandledByAlertService(cfg, "fuel-scoop-full"))
                    _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(RedactForTtsBeforeNormalize(msg), cfg.InterfaceLanguage));
            }
        }
    }

    private void OnEliteBgsConflictDetected(EliteBgsFactionWatchItem item)
    {
        if (_disposed)
            return;

        var cfg = _configService.Current;
        if (!cfg.EnableAiCopilot || !cfg.EnableEliteBgsWatchlist)
            return;

        string msg = $"EliteBGS alert: {item.FactionName} in {item.SystemName} ({item.InfluenceDisplay}) — {item.State}.";
        string displayMsg = RedactForDisplayIfPrivacyActive(msg);
        string ttsMsg = msg;
        if (StreamerPrivacy?.GetSettingsSnapshot() is { } privacy)
        {
            bool hideLocDesktop = StreamerPrivacyService.ShouldRedact(privacy, "desktop") && privacy.HideLocation;
            bool hideLocTts = StreamerPrivacyService.ShouldRedact(privacy, "tts") && privacy.HideLocation;
            if (hideLocDesktop && !string.IsNullOrWhiteSpace(item.SystemName))
                displayMsg = displayMsg.Replace(item.SystemName, StreamerPrivacyService.RedactedTag, StringComparison.OrdinalIgnoreCase);
            if (hideLocTts)
            {
                ttsMsg = StreamerPrivacyService.RedactFreeText(msg, _fileWatcher.State, privacy, "tts");
                if (!string.IsNullOrWhiteSpace(item.SystemName))
                    ttsMsg = ttsMsg.Replace(item.SystemName, "redacted", StringComparison.OrdinalIgnoreCase);
            }
        }
        InvokeSafe(CopilotMessageAdded, "COVAS (BGS)", displayMsg, nameof(CopilotMessageAdded));
        if (cfg.AiSpeakReplies)
            _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(ttsMsg, cfg.InterfaceLanguage));
    }

    private void OnEdsmSystemIntelUpdated(EdsmSystemIntel intel)
    {
        if (_disposed)
            return;

        var cfg = _configService.Current;
        if (!cfg.EnableAiCopilot || !cfg.EnableEdsmSync || intel.DeathsDay < 3)
            return;
        if (!string.Equals(intel.SystemName, _fileWatcher.State.CurrentSystem, StringComparison.OrdinalIgnoreCase))
            return;
        string prevWarned = Volatile.Read(ref _announcedPvpWarningSystem);
        if (string.Equals(prevWarned, intel.SystemName, StringComparison.OrdinalIgnoreCase))
            return;
        Volatile.Write(ref _announcedPvpWarningSystem, intel.SystemName);

        string msg = $"EDSM tactical warning in {intel.SystemName}: {intel.DeathsDay} ship destructions reported in the last 24 hours ({intel.TrafficDay} visitors). Exercise caution.";
        InvokeSafe(CopilotMessageAdded, "COVAS (EDSM)", RedactForDisplayIfPrivacyActive(msg), nameof(CopilotMessageAdded));
        if (cfg.AiSpeakReplies)
            _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(RedactForTtsBeforeNormalize(msg), cfg.InterfaceLanguage));
    }

    internal static bool TryClassifyTacticalFssSignal(
        JsonElement data,
        IReadOnlyDictionary<string, string> ops,
        out string category)
    {
        category = "";
        if (data.ValueKind != JsonValueKind.Object)
            return false;

        if (data.TryGetProperty("IsStation", out var isSt) && isSt.ValueKind == JsonValueKind.True)
            return false;

        string signalType = GetStr(data, "SignalType") ?? "";
        if (signalType.Equals("FleetCarrier", StringComparison.OrdinalIgnoreCase) ||
            signalType.Equals("SquadronCarrier", StringComparison.OrdinalIgnoreCase) ||
            signalType.Equals("Outpost", StringComparison.OrdinalIgnoreCase) ||
            signalType.Equals("StationMegaShip", StringComparison.OrdinalIgnoreCase) ||
            signalType.Equals("NavBeacon", StringComparison.OrdinalIgnoreCase) ||
            signalType.Equals("ResourceExtraction", StringComparison.OrdinalIgnoreCase) ||
            signalType.Equals("Installation", StringComparison.OrdinalIgnoreCase) ||
            signalType.StartsWith("Station", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string signalRaw = GetStr(data, "SignalName") ?? "";
        string signalLoc = GetStr(data, "SignalName_Localised") ?? signalRaw;
        string ussType = GetStr(data, "USSType") ?? "";

        if (ussType.Contains("VeryValuableSalvage", StringComparison.OrdinalIgnoreCase) ||
            (signalType.Equals("USS", StringComparison.OrdinalIgnoreCase) &&
             (signalLoc.Contains("High Grade", StringComparison.OrdinalIgnoreCase) ||
              signalLoc.Contains("Alto grado", StringComparison.OrdinalIgnoreCase))))
        {
            category = ops["covasSignalHge"];
            return true;
        }
        if (ussType.Contains("NonHuman", StringComparison.OrdinalIgnoreCase) ||
            signalRaw.Contains("Thargoid", StringComparison.OrdinalIgnoreCase) ||
            signalLoc.Contains("Non-Human", StringComparison.OrdinalIgnoreCase) ||
            signalLoc.Contains("No humana", StringComparison.OrdinalIgnoreCase))
        {
            category = ops["covasSignalThargoid"];
            return true;
        }
        if (signalRaw.Contains("Guardian", StringComparison.OrdinalIgnoreCase) ||
            signalLoc.Contains("Guardian", StringComparison.OrdinalIgnoreCase))
        {
            category = ops["covasSignalGuardian"];
            return true;
        }
        if (string.Equals(signalType, "Megaship", StringComparison.OrdinalIgnoreCase))
        {
            category = string.Format(ops["covasSignalMegaship"], signalLoc);
            return true;
        }
        return false;
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (_disposed || gameEvent.IsHistorical || gameEvent.IsReplay || _fileWatcher.IsReplayMode)
            return;

        var cfg = _configService.Current;
        if (!cfg.EnableAiCopilot)
            return;

        // Clear per-system signal deduplication on jump
        if (gameEvent.EventType is "FSDJump" or "Location")
        {
            lock (_signalDedupeLock)
                _announcedSignalsInSystem.Clear();
        }

        // Express System Arrival Briefing on FSDJump (personal note, carrier presence, or security)
        if (cfg.AiSystemArrivalBriefing && gameEvent.EventType == "FSDJump" && gameEvent.Data.ValueKind == JsonValueKind.Object)
        {
            string sys = gameEvent.Data.TryGetProperty("StarSystem", out var sp) && sp.ValueKind == JsonValueKind.String
                ? sp.GetString() ?? ""
                : "";
            if (!string.IsNullOrWhiteSpace(sys))
            {
                var snapState = _fileWatcher.State;
                var privacySnap = StreamerPrivacy?.GetSettingsSnapshot();
                bool hideLocDesktop = privacySnap is { } ps1 && StreamerPrivacyService.ShouldRedact(ps1, "desktop") && ps1.HideLocation;
                bool hideCarrierDesktop = privacySnap is { } ps3 && StreamerPrivacyService.ShouldRedact(ps3, "desktop") && ps3.HideCarrier;
                bool hideLocTts = privacySnap is { } ps2 && StreamerPrivacyService.ShouldRedact(ps2, "tts") && ps2.HideLocation;
                var ops = OperationsTranslations.ForLanguage(cfg.InterfaceLanguage);
                var notes = new List<string>();
                if (!hideLocDesktop)
                {
                    string? sysNote = null;
                    lock (ConfigService.StateSyncRoot)
                        cfg.SystemNotes?.TryGetValue(sys, out sysNote);
                    if (!string.IsNullOrWhiteSpace(sysNote))
                        notes.Add(string.Format(ops["covasArrivalNote"], sysNote));
                }
                if (!hideCarrierDesktop && snapState.Carrier is { } fc && string.Equals(fc.System, sys, StringComparison.OrdinalIgnoreCase))
                    notes.Add(string.Format(ops["covasArrivalCarrier"], fc.Name));
                if (gameEvent.Data.TryGetProperty("SystemSecurity_Localised", out var secP) && secP.ValueKind == JsonValueKind.String)
                {
                    string sec = secP.GetString() ?? "";
                    if (sec.Contains("Anarchy", StringComparison.OrdinalIgnoreCase) || sec.Contains("Anarqu", StringComparison.OrdinalIgnoreCase))
                        notes.Add(ops["covasArrivalAnarchy"]);
                }
                if (!hideLocDesktop && cfg.EnableEliteBgsWatchlist && snapState.WatchedBgsFactions.Count > 0)
                {
                    var watchedHere = snapState.WatchedBgsFactions
                        .Where(f => string.Equals(f.SystemName, sys, StringComparison.OrdinalIgnoreCase))
                        .Take(2)
                        .Select(static f => $"{f.FactionName} ({f.InfluenceDisplay}, {f.State})")
                        .ToList();
                    if (watchedHere.Count > 0)
                        notes.Add(AiCopilotLocalizer.ArrivalWatchedBgs(cfg.InterfaceLanguage, string.Join(", ", watchedHere)));
                }
                int missionsHere = snapState.ActiveMissions
                    .Count(m => string.Equals(m.DestinationSystem, sys, StringComparison.OrdinalIgnoreCase));
                if (missionsHere > 0)
                {
                    notes.Add(AiCopilotLocalizer.ArrivalMissionsHere(cfg.InterfaceLanguage, missionsHere));
                }
                if (snapState.NavRoute.Count > 0 &&
                    string.Equals(snapState.NavRoute[^1].StarSystem, sys, StringComparison.OrdinalIgnoreCase))
                {
                    notes.Add(AiCopilotLocalizer.ArrivalFinalDestination(cfg.InterfaceLanguage));
                }

                if (notes.Count > 0)
                {
                    string briefing = string.Format(ops["covasArrivalBriefing"], sys, string.Join(". ", notes));
                    string displayBriefing = RedactForDisplayIfPrivacyActive(briefing);
                    if (hideLocDesktop)
                        displayBriefing = displayBriefing.Replace(sys, StreamerPrivacyService.RedactedTag, StringComparison.OrdinalIgnoreCase);
                    string ttsBriefing = hideLocTts
                        ? StreamerPrivacyService.RedactFreeText(briefing, snapState, privacySnap!.Value, "tts").Replace(sys, "redacted", StringComparison.OrdinalIgnoreCase)
                        : RedactForTtsBeforeNormalize(briefing);
                    InvokeSafe(CopilotMessageAdded, "COVAS (Briefing)", displayBriefing, nameof(CopilotMessageAdded));
                    if (cfg.AiSpeakReplies)
                        _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(ttsBriefing, cfg.InterfaceLanguage));
                }
            }
        }

        // Zero-token tactical announcements (High-G, FSS valuable signals, Mining prospector, Radio chatter)
        TryHandleZeroTokenTacticalEvent(cfg, gameEvent);

        if (!cfg.AiDynamicEvents)
            return;

        if (gameEvent.EventType is not ("StartJump" or "Scan" or "ShipTargeted" or "ScanOrganic" or "CockpitBreached" or "UnderAttack" or "Interdicted" or "CarrierJump" or "Docked" or "ReceiveText"))
            return;

        int cooldown = Math.Clamp(cfg.AiDynamicEventCooldownSeconds, 10, 600);
        long nowUtcTicks = DateTimeOffset.UtcNow.UtcTicks;
        long lastDynTicks = Volatile.Read(ref _lastDynamicEventUtcTicks);
        if (lastDynTicks > 0 && TimeSpan.FromTicks(nowUtcTicks - lastDynTicks).TotalSeconds < cooldown)
            return;

        var dynPrivacy = StreamerPrivacy?.GetSettingsSnapshot();
        bool dynRedactDesktop = dynPrivacy is { } dp0 && StreamerPrivacyService.ShouldRedact(dp0, "desktop");
        bool dynHideLoc = dynRedactDesktop && dynPrivacy!.Value.HideLocation;
        bool dynHideCredits = dynRedactDesktop && dynPrivacy!.Value.HideCredits;
        bool dynHideCarrier = dynRedactDesktop && dynPrivacy!.Value.HideCarrier;
        bool dynHideTargets = dynRedactDesktop && dynPrivacy!.Value.HideTargetsAndCmdr;
        ShipState? cueState = gameEvent.EventType == "StartJump" ? GetEffectiveStateForCopilot() : null;
        string? eventCue = BuildDynamicEventCue(
            gameEvent,
            cueState,
            dynHideLoc,
            dynHideCredits,
            cfg.InterfaceLanguage,
            dynHideCarrier,
            dynHideTargets,
            TacticalEncounters);
        if (string.IsNullOrWhiteSpace(eventCue))
            return;

        if (_askLock.CurrentCount == 0 || Interlocked.Exchange(ref _dynamicEventBusy, 1) != 0)
            return;

        Volatile.Write(ref _lastDynamicEventUtcTicks, nowUtcTicks);
        _ = Task.Run(async () =>
        {
            try
            {
                string prompt = AiCopilotLocalizer.DynamicEventPrompt(cfg.InterfaceLanguage, eventCue);
                // Never allow unsolicited dynamic events to execute ship actions or pollute user dialogue history.
                var (ok, reply) = await AskInternalAsync(prompt, speakOverride: true, streamToUi: false, cancelPrevious: false, isHandsFree: false, allowActions: false, recordHistory: false).ConfigureAwait(false);
                if (ok && !string.IsNullOrWhiteSpace(reply))
                    InvokeSafe(CopilotMessageAdded, "COVAS (Evento)", reply, nameof(CopilotMessageAdded));
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("AI.DynamicEvent", $"Dynamic tactical commentary failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _dynamicEventBusy, 0);
                InvokeSafe(MetricsChanged, nameof(MetricsChanged));
            }
        });
    }

    private static bool ShouldHandleZeroTokenTacticalEvent(AppConfig cfg, string eventType) => eventType switch
    {
        "ApproachSettlement" or "SupercruiseExit" => cfg.AiApproachBriefing,
        "Undocked" or "Interdicted" or "Docked" or "FSSAllBodiesFound" or "SAASignalsFound" => true,
        "ApproachBody" => cfg.AiTacticalHighGravity,
        "FSSSignalDiscovered" => cfg.AiTacticalValuableSignals,
        "ProspectedAsteroid" => cfg.AiTacticalMiningProspector,
        "ReceiveText" => cfg.AiTacticalRadioChatter,
        _ => false
    };

    /// <summary>
    /// Handles zero-token tactical announcements directly from Journal events without calling any LLM.
    /// Covers High-G approach warnings, valuable FSS signals (HGE/Thargoid/Guardian/Megaship),
    /// high-yield mining prospecting, and incoming player/pirate radio chatter.
    /// </summary>
    private void TryHandleZeroTokenTacticalEvent(AppConfig cfg, GameJournalEvent gameEvent)
    {
        if (!ShouldHandleZeroTokenTacticalEvent(cfg, gameEvent.EventType))
            return;

        var data = gameEvent.Data;
        bool hasDataObject = data.ValueKind == JsonValueKind.Object;
        var ops = OperationsTranslations.ForLanguage(cfg.InterfaceLanguage);
        StreamerPrivacySettings? privacySnap = StreamerPrivacy?.GetSettingsSnapshot();
        bool redactDesktop = privacySnap is { } pd && StreamerPrivacyService.ShouldRedact(pd, "desktop");
        bool redactTts = privacySnap is { } pt && StreamerPrivacyService.ShouldRedact(pt, "tts");
        bool hideLocDesktop = redactDesktop && privacySnap!.Value.HideLocation;
        bool hideLocTts = redactTts && privacySnap!.Value.HideLocation;
        bool hideCarrierDesktop = redactDesktop && privacySnap!.Value.HideCarrier;
        bool hideCarrierTts = redactTts && privacySnap!.Value.HideCarrier;
        bool hideCmdrDesktop = redactDesktop && privacySnap!.Value.HideTargetsAndCmdr;
        bool hideCmdrTts = redactTts && privacySnap!.Value.HideTargetsAndCmdr;
        bool hideCreditsDesktop = redactDesktop && privacySnap!.Value.HideCredits;
        bool hideCreditsTts = redactTts && privacySnap!.Value.HideCredits;
        string? announcement = null;
        string? ttsAnnouncement = null;
        string? speechDspOverride = null;

        switch (gameEvent.EventType)
        {
            case "ApproachSettlement" when cfg.AiApproachBriefing:
                {
                    string name = GetStr(data, "Name_Localised") ?? GetStr(data, "Name") ?? "";
                    (announcement, ttsAnnouncement) = BuildApproachBriefingPair(cfg, ops, name, privacySnap, hideLocDesktop, hideLocTts, hideCarrierDesktop, hideCarrierTts, hideCreditsDesktop, hideCreditsTts);
                    break;
                }

            case "SupercruiseExit" when cfg.AiApproachBriefing:
                {
                    string bodyType = GetStr(data, "BodyType") ?? "";
                    if (bodyType.Equals("Station", StringComparison.OrdinalIgnoreCase) ||
                        bodyType.Equals("Outpost", StringComparison.OrdinalIgnoreCase) ||
                        bodyType.Equals("SurfaceStation", StringComparison.OrdinalIgnoreCase) ||
                        bodyType.Equals("MegaShip", StringComparison.OrdinalIgnoreCase) ||
                        bodyType.Equals("Starport", StringComparison.OrdinalIgnoreCase))
                    {
                        string body = GetStr(data, "Body") ?? "";
                        (announcement, ttsAnnouncement) = BuildApproachBriefingPair(cfg, ops, body, privacySnap, hideLocDesktop, hideLocTts, hideCarrierDesktop, hideCarrierTts, hideCreditsDesktop, hideCreditsTts);
                    }
                    break;
                }

            case "Undocked":
                {
                    var st = _fileWatcher.State;
                    if (st.HasLimpetController && st.LimpetCount == 0)
                        announcement = AiCopilotLocalizer.ProactiveZeroLimpets(cfg.InterfaceLanguage);
                    break;
                }

            case "Interdicted":
                {
                    bool isPlayer = hasDataObject && data.TryGetProperty("IsPlayer", out var ip) && ip.ValueKind == JsonValueKind.True;
                    string rawInterdictor = GetStr(data, "Interdictor") ?? "";
                    string dispInterdictor = (isPlayer && hideCmdrDesktop && !string.IsNullOrWhiteSpace(rawInterdictor))
                        ? StreamerPrivacyService.RedactedTag
                        : rawInterdictor;
                    string ttsInterdictor = (isPlayer && hideCmdrTts && !string.IsNullOrWhiteSpace(rawInterdictor))
                        ? "redacted"
                        : rawInterdictor;
                    string faction = GetStr(data, "Faction") ?? "";
                    string unknownHostile = AiCopilotLocalizer.UnknownHostile(cfg.InterfaceLanguage);
                    string whoDisp = !string.IsNullOrWhiteSpace(dispInterdictor)
                        ? (isPlayer ? $"CMDR {dispInterdictor}" : dispInterdictor)
                        : (!string.IsNullOrWhiteSpace(faction) ? faction : unknownHostile);
                    string whoTts = !string.IsNullOrWhiteSpace(ttsInterdictor)
                        ? (isPlayer ? $"CMDR {ttsInterdictor}" : ttsInterdictor)
                        : (!string.IsNullOrWhiteSpace(faction) ? faction : unknownHostile);
                    announcement = AiCopilotLocalizer.ProactiveInterdiction(cfg.InterfaceLanguage, isPlayer, whoDisp);
                    ttsAnnouncement = AiCopilotLocalizer.ProactiveInterdiction(cfg.InterfaceLanguage, isPlayer, whoTts);
                    break;
                }

            case "Docked":
                {
                    var rawState = _fileWatcher.State;
                    var st = privacySnap is { } psDocked && StreamerPrivacy is { } spDocked
                        ? spDocked.CreateSanitizedSnapshot(rawState, psDocked, "desktop")
                        : rawState;
                    var cult = LanguageCatalog.GetCulture(cfg.InterfaceLanguage);
                    string rawStation = !string.IsNullOrWhiteSpace(rawState.StationName) ? rawState.StationName : (GetStr(data, "StationName") ?? "");
                    string dispStation = hideLocDesktop
                        ? StreamerPrivacyService.RedactedTag
                        : (!string.IsNullOrWhiteSpace(st.StationName) ? st.StationName : rawStation);
                    string ttsStation = hideLocTts
                        ? "redacted"
                        : (hideCarrierTts && !string.IsNullOrWhiteSpace(rawStation)
                            ? StreamerPrivacyService.RedactFreeText(rawStation, rawState, privacySnap!.Value, "tts")
                            : rawStation);
                    var dispReminders = new List<string>();
                    var ttsReminders = new List<string>();
                    int missionsHere = rawState.ActiveMissions.Count(m =>
                        string.Equals(m.DestinationSystem, rawState.CurrentSystem, StringComparison.OrdinalIgnoreCase));
                    if (missionsHere > 0)
                    {
                        string mText = AiCopilotLocalizer.DockedMissionsReminder(cfg.InterfaceLanguage, missionsHere);
                        dispReminders.Add(mText);
                        ttsReminders.Add(mText);
                    }
                    long unsold = JournalEventHelpers.SaturatingAdd(rawState.UnsoldCartographyCredits, rawState.UnsoldExobiologyCredits, 0, 0);
                    if (unsold >= 2_000_000)
                    {
                        string uText = AiCopilotLocalizer.DockedUnsoldDataReminder(cfg.InterfaceLanguage, unsold.ToString("N0", cult));
                        if (!hideCreditsDesktop) dispReminders.Add(uText);
                        if (!hideCreditsTts) ttsReminders.Add(uText);
                    }
                    if (rawState.CombatSession.PendingCredits >= 500_000)
                    {
                        string bText = AiCopilotLocalizer.DockedBountiesReminder(cfg.InterfaceLanguage, rawState.CombatSession.PendingCredits.ToString("N0", cult));
                        if (!hideCreditsDesktop) dispReminders.Add(bText);
                        if (!hideCreditsTts) ttsReminders.Add(bText);
                    }
                    if (dispReminders.Count > 0)
                        announcement = AiCopilotLocalizer.DockedSummary(cfg.InterfaceLanguage, dispStation, string.Join(", ", dispReminders));
                    if (ttsReminders.Count > 0)
                        ttsAnnouncement = AiCopilotLocalizer.DockedSummary(cfg.InterfaceLanguage, ttsStation, string.Join(", ", ttsReminders));
                    break;
                }

            case "FSSAllBodiesFound":
                {
                    var st = _fileWatcher.State;
                    var cult = LanguageCatalog.GetCulture(cfg.InterfaceLanguage);
                    int bodyCount = GetInt(data, "Count") ?? st.ExplorationBodies.Count;
                    var rawValuable = st.ExplorationBodies
                        .Where(static b => b.WasMapped != true && ((b.EstimatedCredits ?? 0) >= 500_000 || b.IsVirginBioLandable))
                        .OrderByDescending(static b => b.EstimatedCredits ?? 0)
                        .Take(3)
                        .Select(static b => b.BodyName)
                        .ToList();
                    long totalEst = 0;
                    foreach (var b in st.ExplorationBodies)
                    {
                        long est = b.EstimatedCredits ?? 0;
                        if (est > 0)
                            totalEst = JournalEventHelpers.SaturatingAdd(totalEst, est, 0, 0);
                    }
                    if (rawValuable.Count > 0 || totalEst >= 1_000_000)
                    {
                        string valDisp = (!hideLocDesktop && rawValuable.Count > 0)
                            ? AiCopilotLocalizer.FssWorthMappingSuffix(cfg.InterfaceLanguage, string.Join(", ", rawValuable))
                            : "";
                        string valTts = (!hideLocTts && rawValuable.Count > 0)
                            ? AiCopilotLocalizer.FssWorthMappingSuffix(cfg.InterfaceLanguage, string.Join(", ", rawValuable))
                            : "";
                        string estStr = totalEst.ToString("N0", cult);
                        announcement = AiCopilotLocalizer.FssScanComplete(cfg.InterfaceLanguage, bodyCount, hideCreditsDesktop ? null : estStr, valDisp);
                        ttsAnnouncement = AiCopilotLocalizer.FssScanComplete(cfg.InterfaceLanguage, bodyCount, hideCreditsTts ? null : estStr, valTts);
                    }
                    break;
                }

            case "SAASignalsFound":
                {
                    string bodyName = GetStr(data, "BodyName") ?? "";
                    if (!string.IsNullOrWhiteSpace(bodyName) &&
                        hasDataObject &&
                        data.TryGetProperty("Signals", out var sigs) && sigs.ValueKind == JsonValueKind.Array)
                    {
                        int bioCount = 0;
                        foreach (var sig in sigs.EnumerateArray())
                        {
                            string sigType = $"{GetStr(sig, "Type")} {GetStr(sig, "Type_Localised")}";
                            if (sigType.Contains("Biological", StringComparison.OrdinalIgnoreCase) ||
                                sigType.Contains("Biológ", StringComparison.OrdinalIgnoreCase) ||
                                sigType.Contains("Biolog", StringComparison.OrdinalIgnoreCase) ||
                                sigType.Contains("Биолог", StringComparison.OrdinalIgnoreCase))
                            {
                                int sigCount = GetInt(sig, "Count") ?? 0;
                                if (sigCount > 0)
                                    bioCount = (int)Math.Min(int.MaxValue, (long)bioCount + sigCount);
                            }
                        }
                        if (bioCount > 0)
                        {
                            string dedupeKey = $"BIO|{bodyName}";
                            bool isNew;
                            lock (_signalDedupeLock)
                                isNew = _announcedSignalsInSystem.Add(dedupeKey);
                            if (isNew)
                            {
                                string dispBody = hideLocDesktop ? StreamerPrivacyService.RedactedTag : bodyName;
                                string ttsBody = hideLocTts ? "redacted" : bodyName;
                                announcement = AiCopilotLocalizer.SaaBioSignals(cfg.InterfaceLanguage, dispBody, bioCount);
                                ttsAnnouncement = AiCopilotLocalizer.SaaBioSignals(cfg.InterfaceLanguage, ttsBody, bioCount);
                            }
                        }
                    }
                    break;
                }

            case "ApproachBody" when cfg.AiTacticalHighGravity:
                {
                    string bodyName = GetStr(data, "Body") ?? "";
                    double? gravityG = null;
                    if (!string.IsNullOrWhiteSpace(bodyName))
                    {
                        var body = _fileWatcher.State.ExplorationBodies
                            .FirstOrDefault(b => string.Equals(b.BodyName, bodyName, StringComparison.OrdinalIgnoreCase));
                        if (body?.SurfaceGravity is double gMs2 && double.IsFinite(gMs2) && gMs2 > 0)
                            gravityG = gMs2 / JournalEventHelpers.StandardGravityMs2;
                    }
                    gravityG ??= _fileWatcher.State.ApproachBodyGravityG ?? _fileWatcher.State.Gravity;

                    double highGThreshold = Math.Clamp(cfg.HighGravityThresholdG, 0.5, 5.0);
                    if (gravityG is double gVal && double.IsFinite(gVal) && gVal >= highGThreshold)
                    {
                        string dispBody = hideLocDesktop ? StreamerPrivacyService.RedactedTag : bodyName;
                        string ttsBody = hideLocTts ? "redacted" : bodyName;
                        string gText = gVal.ToString("0.00", LanguageCatalog.GetCulture(cfg.InterfaceLanguage));
                        announcement = string.Format(ops["covasHighGravity"], dispBody, gText);
                        ttsAnnouncement = string.Format(ops["covasHighGravity"], ttsBody, gText);
                    }
                    break;
                }

            case "FSSSignalDiscovered" when cfg.AiTacticalValuableSignals:
                {
                    if (TryClassifyTacticalFssSignal(data, ops, out string category))
                    {
                        string rawSys = _fileWatcher.State.CurrentSystem;
                        string dedupeKey = $"{rawSys}|{category}";
                        bool isNew;
                        lock (_signalDedupeLock)
                            isNew = _announcedSignalsInSystem.Add(dedupeKey);
                        if (isNew)
                        {
                            string dispSys = hideLocDesktop ? StreamerPrivacyService.RedactedTag : rawSys;
                            string ttsSys = hideLocTts ? "redacted" : rawSys;
                            announcement = string.Format(ops["covasSignalInSystem"], category, dispSys);
                            ttsAnnouncement = string.Format(ops["covasSignalInSystem"], category, ttsSys);
                        }
                    }
                    break;
                }

            case "ProspectedAsteroid" when cfg.AiTacticalMiningProspector:
                {
                    bool prospectVoiceHandled;
                    lock (ConfigService.StateSyncRoot)
                        prospectVoiceHandled = cfg.AlertPreferences is not null && cfg.AlertPreferences.TryGetValue("mining-prospect", out var prospectPref) && prospectPref.VoiceEnabled;
                    if (prospectVoiceHandled)
                        break;

                    MiningEvaluationResult eval;
                    lock (ConfigService.StateSyncRoot)
                        eval = MiningProspectorEvaluator.Evaluate(data, cfg);
                    if (eval.IsDepleted)
                        break;
                    if (!string.IsNullOrWhiteSpace(eval.MatchedCore))
                    {
                        announcement = string.Format(ops["covasMiningCore"], eval.MatchedCore);
                        break;
                    }
                    if (eval.MaterialMatches.Count > 0)
                    {
                        var hits = eval.MaterialMatches
                            .Select(m => string.Format(ops["covasMiningHit"], m.DisplayName, m.Proportion.ToString("0", CultureInfo.InvariantCulture)))
                            .ToArray();
                        announcement = string.Format(ops["covasMiningRich"], string.Join(", ", hits));
                    }
                    break;
                }

            case "ReceiveText" when cfg.AiTacticalRadioChatter:
                {
                    long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
                    long lastTicks = Volatile.Read(ref _lastRadioChatterUtcTicks);
                    if (lastTicks > 0 && TimeSpan.FromTicks(nowTicks - lastTicks).TotalSeconds < 12)
                        break;

                    string channel = (GetStr(data, "Channel") ?? "").ToLowerInvariant();
                    string from = GetStr(data, "From_Localised") ?? GetStr(data, "From") ?? "";
                    string msgRaw = GetStr(data, "Message") ?? "";
                    string msgLoc = GetStr(data, "Message_Localised") ?? msgRaw;
                    if (string.IsNullOrWhiteSpace(msgLoc))
                        break;

                    bool isPlayerChannel = channel is "player" or "wing" or "squadron" or "friend" or "friends";
                    bool isPirateThreat = msgRaw.Contains("Pirate_", StringComparison.OrdinalIgnoreCase) &&
                        (msgRaw.Contains("Scan", StringComparison.OrdinalIgnoreCase) ||
                         msgRaw.Contains("Attack", StringComparison.OrdinalIgnoreCase) ||
                         msgRaw.Contains("Threat", StringComparison.OrdinalIgnoreCase));
                    bool isAuthorityScan = (msgRaw.Contains("Police_", StringComparison.OrdinalIgnoreCase) ||
                                            msgRaw.Contains("Station_", StringComparison.OrdinalIgnoreCase)) &&
                        (msgRaw.Contains("Scan", StringComparison.OrdinalIgnoreCase) ||
                         msgRaw.Contains("Attack", StringComparison.OrdinalIgnoreCase));

                    if (isPlayerChannel)
                    {
                        Volatile.Write(ref _lastRadioChatterUtcTicks, nowTicks);
                        speechDspOverride = cfg.AiChatterUseCommsDsp ? "eva" : null;
                        string dispFrom = hideCmdrDesktop ? StreamerPrivacyService.RedactedTag : from;
                        string ttsFrom = hideCmdrTts ? "redacted" : from;
                        string truncatedMsg = AiTextUtilities.Truncate(msgLoc, 140);
                        announcement = string.Format(ops["covasRadioPlayer"], channel, dispFrom, truncatedMsg);
                        ttsAnnouncement = string.Format(ops["covasRadioPlayer"], channel, ttsFrom, truncatedMsg);
                    }
                    else if (isPirateThreat)
                    {
                        Volatile.Write(ref _lastRadioChatterUtcTicks, nowTicks);
                        speechDspOverride = cfg.AiChatterUseCommsDsp ? "eva" : null;
                        announcement = string.Format(ops["covasRadioHostile"], from, AiTextUtilities.Truncate(msgLoc, 140));
                    }
                    else if (isAuthorityScan)
                    {
                        Volatile.Write(ref _lastRadioChatterUtcTicks, nowTicks);
                        speechDspOverride = cfg.AiChatterUseCommsDsp ? "eva" : null;
                        announcement = string.Format(ops["covasRadioAuthority"], string.IsNullOrWhiteSpace(from) ? "Security" : from, AiTextUtilities.Truncate(msgLoc, 140));
                    }
                    break;
                }
        }

        if (string.IsNullOrWhiteSpace(announcement))
            return;

        string finalDisplay = redactDesktop
            ? StreamerPrivacyService.RedactFreeText(announcement, _fileWatcher.State, privacySnap!.Value, "desktop")
            : announcement;
        string finalTts = ttsAnnouncement ?? announcement;
        if (redactTts)
            finalTts = StreamerPrivacyService.RedactFreeText(finalTts, _fileWatcher.State, privacySnap!.Value, "tts");

        RecordZeroTokenResponse();
        InvokeSafe(CopilotMessageAdded, AiCopilotLocalizer.TacticalSpeakerLabel(cfg.InterfaceLanguage), finalDisplay, nameof(CopilotMessageAdded));
        if (cfg.AiSpeakReplies)
            _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(finalTts, cfg.InterfaceLanguage), dspModeOverride: speechDspOverride);
    }

    private (string? Display, string? Tts) BuildApproachBriefingPair(
        AppConfig cfg,
        IReadOnlyDictionary<string, string> ops,
        string locationName,
        StreamerPrivacySettings? privacySnap,
        bool hideLocDesktop,
        bool hideLocTts,
        bool hideCarrierDesktop,
        bool hideCarrierTts,
        bool hideCreditsDesktop,
        bool hideCreditsTts)
    {
        if (string.IsNullOrWhiteSpace(locationName))
            return (null, null);

        long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        string key = $"{_fileWatcher.State.CurrentSystem}|{locationName}".Trim();
        lock (_signalDedupeLock)
        {
            if (_lastApproachBriefingsUtc.TryGetValue(key, out long prevTicks) &&
                TimeSpan.FromTicks(nowTicks - prevTicks).TotalSeconds < 180)
            {
                return (null, null);
            }
            if (_lastApproachBriefingsUtc.Count > 40)
                _lastApproachBriefingsUtc.Clear();
            _lastApproachBriefingsUtc[key] = nowTicks;
        }

        var st = _fileWatcher.State;
        var cult = LanguageCatalog.GetCulture(cfg.InterfaceLanguage);
        string dispLocation = hideLocDesktop
            ? StreamerPrivacyService.RedactedTag
            : (hideCarrierDesktop && privacySnap is { } pcd ? StreamerPrivacyService.RedactFreeText(locationName, st, pcd, "desktop") : locationName);
        string ttsLocation = hideLocTts
            ? "redacted"
            : (hideCarrierTts && privacySnap is { } pct ? StreamerPrivacyService.RedactFreeText(locationName, st, pct, "tts") : locationName);
        var dispNotes = new List<string>();
        var ttsNotes = new List<string>();

        int missionsHere = st.ActiveMissions.Count(m =>
            string.Equals(m.DestinationStation, locationName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(m.DestinationSystem, st.CurrentSystem, StringComparison.OrdinalIgnoreCase));
        if (missionsHere > 0)
        {
            string mNote = string.Format(ops["covasApproachMissions"], missionsHere);
            dispNotes.Add(mNote);
            ttsNotes.Add(mNote);
        }

        long illegalCargo = 0;
        foreach (var c in st.CargoInventory)
        {
            if (c.Stolen > 0)
                illegalCargo = JournalEventHelpers.SaturatingAdd(illegalCargo, c.Stolen, 0, 0);
        }
        bool isWanted = st.LegalState.Contains("Wanted", StringComparison.OrdinalIgnoreCase) ||
                        st.LegalState.Contains("Hostile", StringComparison.OrdinalIgnoreCase) ||
                        st.LegalState.Contains("Buscado", StringComparison.OrdinalIgnoreCase);
        if (illegalCargo > 0 || isWanted)
        {
            dispNotes.Add(ops["covasApproachWantedOrIllegal"]);
            ttsNotes.Add(ops["covasApproachWantedOrIllegal"]);
        }

        long unsold = JournalEventHelpers.SaturatingAdd(st.UnsoldCartographyCredits, st.UnsoldExobiologyCredits, 0, 0);
        if (unsold >= 2_000_000)
        {
            string uNote = string.Format(ops["covasApproachUnsoldData"], unsold.ToString("N0", cult));
            if (!hideCreditsDesktop) dispNotes.Add(uNote);
            if (!hideCreditsTts) ttsNotes.Add(uNote);
        }

        string controllingFaction = st.SystemFactions.FirstOrDefault()?.Name ?? "";
        if (!string.IsNullOrWhiteSpace(controllingFaction))
        {
            string sec = string.IsNullOrWhiteSpace(st.SecurityLevel) || st.SecurityLevel == "---" ? "—" : st.SecurityLevel;
            string fNote = $"{controllingFaction} ({sec})";
            if (!hideLocDesktop && dispNotes.Count == 0) dispNotes.Add(fNote);
            if (!hideLocTts && ttsNotes.Count == 0) ttsNotes.Add(fNote);
        }

        string dispText = dispNotes.Count == 0
            ? string.Format(ops["covasApproachSimple"], dispLocation)
            : string.Format(ops["covasApproachFull"], dispLocation, string.Join(" · ", dispNotes));
        string ttsText = ttsNotes.Count == 0
            ? string.Format(ops["covasApproachSimple"], ttsLocation)
            : string.Format(ops["covasApproachFull"], ttsLocation, string.Join(" · ", ttsNotes));
        return (dispText, ttsText);
    }

    private void RecordZeroTokenResponse()
    {
        Interlocked.Increment(ref _zeroTokenResponses);
        InvokeSafe(MetricsChanged, nameof(MetricsChanged));
    }

    private void RecordLlmTurn()
    {
        Interlocked.Increment(ref _llmTurns);
        InvokeSafe(MetricsChanged, nameof(MetricsChanged));
    }

    internal static string? BuildDynamicEventCue(
        GameJournalEvent gameEvent,
        ShipState? shipState = null,
        bool hideLocation = false,
        bool hideCredits = false,
        string? language = null,
        bool hideCarrier = false,
        bool hideTargetsAndCmdr = false,
        TacticalEncounterService? tacticalEncounters = null)
    {
        var data = gameEvent.Data;
        bool hasDataObject = data.ValueKind == JsonValueKind.Object;

        switch (gameEvent.EventType)
        {
            case "StartJump":
                string? starClass = GetStr(data, "StarClass");
                string jumpTargetLabel = hideLocation ? AiCopilotLocalizer.GenericSystemLabel(language) : (GetStr(data, "StarSystem") ?? AiCopilotLocalizer.GenericSystemLabel(language));
                if (EliteFileWatcherService.IsHazardousStarClass(starClass))
                    return AiCopilotLocalizer.CueHazardousStar(language, jumpTargetLabel, starClass!);
                if (!string.IsNullOrWhiteSpace(starClass) &&
                    !EliteFileWatcherService.IsScoopableStarClass(starClass) &&
                    shipState is { HasFuelTelemetry: true } &&
                    double.IsFinite(shipState.FuelMax) && shipState.FuelMax > 0 &&
                    double.IsFinite(shipState.FuelMain) &&
                    (shipState.FuelMain / shipState.FuelMax) < 0.30)
                {
                    int fuelPct = (int)Math.Round(Math.Clamp(shipState.FuelMain / shipState.FuelMax * 100.0, 0, 100));
                    return AiCopilotLocalizer.CueLowFuelNonScoopable(language, jumpTargetLabel, starClass, fuelPct);
                }
                return null;

            case "Scan":
                string? pClass = GetStr(data, "PlanetClass") ?? "";
                if (pClass.Contains("Earthlike", StringComparison.OrdinalIgnoreCase) ||
                    pClass.Contains("Water world", StringComparison.OrdinalIgnoreCase) ||
                    pClass.Contains("Ammonia world", StringComparison.OrdinalIgnoreCase))
                {
                    string bodyLabel = hideLocation ? AiCopilotLocalizer.GenericPlanetLabel(language) : (GetStr(data, "BodyName") ?? AiCopilotLocalizer.GenericPlanetLabel(language));
                    return AiCopilotLocalizer.CueValuableScan(language, bodyLabel, pClass);
                }
                return null;

            case "ShipTargeted":
                if (hasDataObject &&
                    data.TryGetProperty("TargetLocked", out var tl) && tl.ValueKind == JsonValueKind.True)
                {
                    string? pilotName = GetStr(data, "PilotName_Localised") ?? GetStr(data, "PilotName");
                    if (tacticalEncounters is not null && !string.IsNullOrWhiteSpace(pilotName))
                    {
                        var rec = tacticalEncounters.Lookup(pilotName, hideLocation, hideTargetsAndCmdr);
                        if (rec is not null &&
                            (string.Equals(rec.WatchlistTag, "Hostile", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(rec.WatchlistTag, "Ganker", StringComparison.OrdinalIgnoreCase)))
                        {
                            string dispPilot = hideTargetsAndCmdr ? AiCopilotLocalizer.GenericPilotLabel(language) : rec.PilotName;
                            return AiCopilotLocalizer.CueWatchlistTarget(language, dispPilot, rec.WatchlistTag);
                        }
                    }

                    if (string.Equals(GetStr(data, "LegalStatus"), "Wanted", StringComparison.OrdinalIgnoreCase) &&
                        data.TryGetProperty("Bounty", out var bp) && bp.ValueKind == JsonValueKind.Number &&
                        bp.TryGetInt64(out long bounty) && bounty >= 250_000)
                    {
                        string shipLabel = GetStr(data, "Ship_Localised") ?? GetStr(data, "Ship") ?? AiCopilotLocalizer.GenericShipLabel(language);
                        return AiCopilotLocalizer.CueWantedTarget(language, shipLabel, bounty, hideCredits);
                    }
                }
                return null;

            case "ScanOrganic":
                if (string.Equals(GetStr(data, "ScanType"), "Analyse", StringComparison.OrdinalIgnoreCase))
                    return AiCopilotLocalizer.CueExobioComplete(language, GetStr(data, "Species_Localised") ?? GetStr(data, "Species") ?? "organic species");
                return null;

            case "CockpitBreached":
                return AiCopilotLocalizer.CueCanopyBreached(language);

            case "UnderAttack":
                return AiCopilotLocalizer.CueUnderAttack(language);

            case "Interdicted":
                {
                    bool submitted = hasDataObject && data.TryGetProperty("Submitted", out var sub) && sub.ValueKind == JsonValueKind.True;
                    bool isPlayer = hasDataObject && data.TryGetProperty("IsPlayer", out var ip) && ip.ValueKind == JsonValueKind.True;
                    string rawInterdictor = GetStr(data, "Interdictor") ?? (hideLocation ? "" : GetStr(data, "Faction")) ?? "";
                    string dispInterdictor = (isPlayer && hideTargetsAndCmdr) || string.IsNullOrWhiteSpace(rawInterdictor)
                        ? AiCopilotLocalizer.GenericPilotLabel(language)
                        : rawInterdictor;
                    return AiCopilotLocalizer.CueInterdicted(language, submitted, dispInterdictor);
                }

            case "CarrierJump":
                {
                    string carrierLabel = hideCarrier
                        ? AiCopilotLocalizer.GenericCarrierLabel(language)
                        : (GetStr(data, "StationName") ?? AiCopilotLocalizer.GenericCarrierLabel(language));
                    string sysLabel = hideLocation
                        ? AiCopilotLocalizer.GenericSystemLabel(language)
                        : (GetStr(data, "StarSystem") ?? AiCopilotLocalizer.GenericSystemLabel(language));
                    return AiCopilotLocalizer.CueCarrierJump(language, carrierLabel, sysLabel);
                }

            case "Docked":
                {
                    string? stType = GetStr(data, "StationType");
                    string? stName = GetStr(data, "StationName");
                    var maint = SearchAndRescueService.EvaluateMegashipMaintenance(stType, stName, gameEvent.Timestamp);
                    if (maint.IsMegaship && maint.WithinWarningWindow)
                    {
                        string dispStation = hideLocation ? "Megaship" : (stName ?? "Megaship");
                        string windowNote = $"maintenance in {Math.Max(0, maint.HoursUntilMaintenanceUtc):0.0}h ({maint.NextMaintenanceUtc:ddd HH:mm} UTC)";
                        return AiCopilotLocalizer.CueMegashipMaintenance(language, dispStation, windowNote);
                    }
                    return null;
                }

            case "ReceiveText":
                {
                    string channel = GetStr(data, "Channel") ?? "";
                    if (!string.IsNullOrEmpty(channel) &&
                        !string.Equals(channel, "npc", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(channel, "system", StringComparison.OrdinalIgnoreCase))
                        return null;
                    string msg = (GetStr(data, "Message") ?? "") + " " + (GetStr(data, "Message_Localised") ?? "");
                    if (msg.Contains("thargoid", StringComparison.OrdinalIgnoreCase) ||
                        msg.Contains("shutdown", StringComparison.OrdinalIgnoreCase) ||
                        msg.Contains("hyperdict", StringComparison.OrdinalIgnoreCase))
                    {
                        return AiCopilotLocalizer.CueThargoidHyperdiction(language);
                    }
                    return null;
                }

            default:
                return null;
        }
    }

    public void SwitchCommanderDirectory(string? commanderDirectory, bool isInitialAdoption = false)
    {
        if (_disposed || string.IsNullOrWhiteSpace(commanderDirectory))
            return;

        string dirFull;
        try { dirFull = Path.GetFullPath(commanderDirectory.Trim()); }
        catch { return; }

        Interlocked.Increment(ref _commanderGeneration);

        if (JournalEventHelpers.HasReparsePointInPath(dirFull))
        {
            lock (_statePersistenceLock)
                _commanderStatePath = null;
            lock (_historyLock)
                _history.Clear();
            lock (ConfigService.StateSyncRoot)
                _configService.Current.AiCommanderMemory = new List<string>();
            AppDiagnosticsLogger.Warn("AI.Copilot", "Skipped commander COVAS state switch for reparse-point directory and cleared in-memory state.");
            InvokeSafe(MemoryChanged, nameof(MemoryChanged));
            return;
        }

        string targetPath = Path.Combine(dirFull, StateFileName);
        if (JournalEventHelpers.HasReparsePointInPath(targetPath))
        {
            lock (_statePersistenceLock)
                _commanderStatePath = null;
            lock (_historyLock)
                _history.Clear();
            lock (ConfigService.StateSyncRoot)
                _configService.Current.AiCommanderMemory = new List<string>();
            AppDiagnosticsLogger.Warn("AI.Copilot", "Skipped reparse-point covas-state.json and cleared in-memory state.");
            InvokeSafe(MemoryChanged, nameof(MemoryChanged));
            return;
        }

        bool fileExists = File.Exists(targetPath);
        bool notifyMemory = false;

        if (fileExists)
        {
            try
            {
                string json = File.ReadAllText(targetPath);
                var loaded = JsonSerializer.Deserialize<CovasCommanderState>(json, CommanderStateJsonOptions);
                if (loaded is null)
                    throw new JsonException("Null COVAS commander state payload.");

                var cleanMem = (loaded.Memory ?? new List<string>())
                    .Where(static s => !string.IsNullOrWhiteSpace(s))
                    .Select(static s => s.Trim())
                    .TakeLast(MaxPersistedMemoryItems)
                    .ToList();
                var cleanHist = (loaded.History ?? new List<CovasHistoryEntry>())
                    .Where(static h => h is not null && h.Role is "user" or "assistant")
                    .Select(static h => (h.Role, TrimHistoryEntry(h.Content)))
                    .TakeLast(MaxPersistedHistoryMessages)
                    .ToList();

                lock (_statePersistenceLock)
                    _commanderStatePath = targetPath;
                lock (_historyLock)
                {
                    _history.Clear();
                    _history.AddRange(cleanHist);
                }
                lock (ConfigService.StateSyncRoot)
                    _configService.Current.AiCommanderMemory = cleanMem;
                notifyMemory = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Never overwrite a corrupt file or leak prior commander data (AGENTS.md Rule #9).
                lock (_statePersistenceLock)
                    _commanderStatePath = null;
                lock (_historyLock)
                    _history.Clear();
                lock (ConfigService.StateSyncRoot)
                    _configService.Current.AiCommanderMemory = new List<string>();
                AppDiagnosticsLogger.Warn("AI.Copilot", $"Failed reading covas-state.json ({AppDiagnosticsLogger.SanitizeText(ex.Message)}); cleared in-memory state without overwriting.");
                notifyMemory = true;
            }
        }
        else
        {
            lock (_statePersistenceLock)
                _commanderStatePath = targetPath;
            lock (_historyLock)
                _history.Clear();

            if (!isInitialAdoption)
            {
                // Preserve migrated v1.3.1 profile.json memory when covas-state.json does not exist yet.
                string profilePath = Path.Combine(dirFull, "profile.json");
                bool hasProfile = File.Exists(profilePath) && !JournalEventHelpers.IsReparsePointPath(profilePath);
                bool hasMigratedMemory;
                lock (ConfigService.StateSyncRoot)
                    hasMigratedMemory = _configService.Current.AiCommanderMemory?.Any(static s => !string.IsNullOrWhiteSpace(s)) == true;

                if (hasProfile && hasMigratedMemory)
                {
                    PersistCommanderState();
                }
                else
                {
                    lock (ConfigService.StateSyncRoot)
                        _configService.Current.AiCommanderMemory = new List<string>();
                }
                notifyMemory = true;
            }
            else
            {
                PersistCommanderState();
            }
        }

        if (notifyMemory)
            InvokeSafe(MemoryChanged, nameof(MemoryChanged));
    }

    private void PersistCommanderState(long? expectedCommanderGen = null)
    {
        if (_disposed || _fileWatcher.IsReplayMode)
            return;

        string? path;
        lock (_statePersistenceLock)
        {
            if (expectedCommanderGen.HasValue && Volatile.Read(ref _commanderGeneration) != expectedCommanderGen.Value)
                return;
            path = _commanderStatePath;
        }
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            string? parentDir = Path.GetDirectoryName(path);
            if ((!string.IsNullOrEmpty(parentDir) && JournalEventHelpers.HasReparsePointInPath(parentDir)) ||
                JournalEventHelpers.HasReparsePointInPath(path))
                return;

            List<string> memSnap;
            lock (ConfigService.StateSyncRoot)
                memSnap = (_configService.Current.AiCommanderMemory ?? new List<string>()).TakeLast(MaxPersistedMemoryItems).ToList();

            List<CovasHistoryEntry> histSnap;
            lock (_historyLock)
                histSnap = _history.TakeLast(MaxPersistedHistoryMessages).Select(static t => new CovasHistoryEntry(t.Role, t.Content)).ToList();

            var dto = new CovasCommanderState(memSnap, histSnap, DateTimeOffset.UtcNow.ToString("O"));
            string json = JsonSerializer.Serialize(dto, CommanderStateJsonOptions);
            JournalEventHelpers.AtomicWriteUtf8File(path, json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppDiagnosticsLogger.Warn("AI.Copilot", $"Failed persisting covas-state.json: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    public void ClearHistory()
    {
        lock (_historyLock)
            _history.Clear();
        PersistCommanderState();
    }

    public string GetActiveProviderSummary()
    {
        var cfg = _configService.Current;
        if (!cfg.EnableAiCopilot)
            return "OFF";

        return cfg.AiActiveProvider switch
        {
            "gemini" => $"Gemini ({cfg.AiGeminiModel})",
            "openai" => $"OpenAI-compatible ({cfg.AiOpenAiModel})",
            _ => $"Local / Ollama ({cfg.AiOllamaModel})"
        };
    }

    public async Task<(bool Success, string Reply)> TestConnectionAsync()
    {
        if (_disposed)
            return (false, AiSettingsLoc("aiCopilotClosedMsg"));
        var cfg = _configService.Current;
        if (!cfg.EnableAiCopilot)
            return (false, AiSettingsLoc("aiCopilotDisabledMsg", cfg.InterfaceLanguage));

        RequestScope reqScope;
        try { reqScope = CreateRequestScope(cancelPrevious: false); }
        catch (OperationCanceledException) { return (false, ""); }

        using var scopeGuard = reqScope;
        try
        {
            string systemPrompt = "Responde únicamente con 'OK - COVAS en línea' en el idioma del usuario.";
            return await _providerClient.SendTextRequestAsync(cfg, systemPrompt, new List<(string, string)> { ("user", "Test de conexión.") }, ct: reqScope.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (false, "");
        }
    }

    public async Task<(bool Success, List<string> Models, string Message)> FetchAvailableModelsAsync(
        string provider,
        string endpoint,
        string apiKey,
        CancellationToken externalCt = default)
    {
        if (_disposed || externalCt.IsCancellationRequested)
            return (false, new List<string>(), "");

        RequestScope reqScope;
        try { reqScope = CreateRequestScope(cancelPrevious: false); }
        catch (OperationCanceledException) { return (false, new List<string>(), ""); }

        using var scopeGuard = reqScope;
        using var linkedCts = externalCt.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(reqScope.Token, externalCt)
            : null;
        var ct = linkedCts?.Token ?? reqScope.Token;
        try
        {
            return await _providerClient.FetchAvailableModelsAsync(provider, endpoint, apiKey, ct, _configService.Current.InterfaceLanguage).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (false, new List<string>(), "");
        }
    }

    private readonly struct RequestScope : IDisposable
    {
        private readonly AiCopilotService _owner;
        private readonly CancellationTokenSource _cts;

        public RequestScope(AiCopilotService owner, CancellationTokenSource cts)
        {
            _owner = owner;
            _cts = cts;
        }

        public CancellationToken Token => _cts.Token;

        public void Dispose()
        {
            lock (_owner._activeRequestCtsLock)
                _owner._activeRequestCtsSet.Remove(_cts);
            _cts.Dispose();
        }
    }

    public void CancelAllActiveRequests()
    {
        CancellationTokenSource[] snapshot;
        lock (_activeRequestCtsLock)
        {
            if (_activeRequestCtsSet.Count == 0)
                return;
            snapshot = _activeRequestCtsSet.ToArray();
        }
        foreach (var cts in snapshot)
        {
            try { cts.Cancel(); } catch { }
        }
    }

    private static string TrimHistoryEntry(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";
        return AiTextUtilities.Truncate(text.Trim(), 800);
    }

    private void RecordDialogueTurn(string userText, string assistantProse, long? expectedCommanderGen = null)
    {
        if (expectedCommanderGen.HasValue && Volatile.Read(ref _commanderGeneration) != expectedCommanderGen.Value)
            return;

        string cleanUser = TrimHistoryEntry(userText);
        string cleanAssistant = TrimHistoryEntry(assistantProse);
        if (string.IsNullOrEmpty(cleanUser) && string.IsNullOrEmpty(cleanAssistant))
            return;

        lock (_historyLock)
        {
            if (expectedCommanderGen.HasValue && Volatile.Read(ref _commanderGeneration) != expectedCommanderGen.Value)
                return;
            _history.Add(("user", cleanUser));
            _history.Add(("assistant", cleanAssistant));
            if (_history.Count > MaxPersistedHistoryMessages)
                _history.RemoveRange(0, _history.Count - MaxPersistedHistoryMessages);
        }
        PersistCommanderState(expectedCommanderGen);

        if (expectedCommanderGen.HasValue && Volatile.Read(ref _commanderGeneration) != expectedCommanderGen.Value)
            return;

        lock (_obsExchangeLock)
        {
            _lastCovasExchange = (
                AiTextUtilities.Truncate(cleanUser, 120),
                AiTextUtilities.Truncate(cleanAssistant, 260),
                DateTimeOffset.UtcNow);
        }
    }

    /// <summary>
    /// Creates a scoped CancellationTokenSource for a new request and optionally cancels any previous
    /// in-flight request so user queries never pile up and chain stale answers together.
    /// </summary>
    private RequestScope CreateRequestScope(bool cancelPrevious)
    {
        CancellationTokenSource[]? toCancel = null;
        CancellationTokenSource cts;
        lock (_activeRequestCtsLock)
        {
            if (_disposed)
                throw new OperationCanceledException();

            if (cancelPrevious && _activeRequestCtsSet.Count > 0)
                toCancel = _activeRequestCtsSet.ToArray();

            cts = CancellationTokenSource.CreateLinkedTokenSource(_timerCts.Token);
            _activeRequestCtsSet.Add(cts);
        }

        if (toCancel is not null)
        {
            foreach (var prev in toCancel)
            {
                try { prev.Cancel(); } catch { }
            }
        }
        return new RequestScope(this, cts);
    }

    public Task<(bool Success, string Reply)> AskAsync(
        string userPrompt,
        bool speakOverride = true,
        bool streamToUi = true,
        bool cancelPrevious = true,
        bool isHandsFree = false,
        CancellationToken externalCt = default) =>
        AskInternalAsync(userPrompt, speakOverride, streamToUi, cancelPrevious, isHandsFree, allowActions: true, recordHistory: true, externalCt: externalCt);

    private async Task<(bool Success, string Reply)> AskInternalAsync(
        string userPrompt,
        bool speakOverride,
        bool streamToUi,
        bool cancelPrevious,
        bool isHandsFree,
        bool allowActions,
        bool recordHistory,
        CancellationToken externalCt = default)
    {
        if (_disposed || externalCt.IsCancellationRequested)
            return (false, "");

        long cmdrGen = Volatile.Read(ref _commanderGeneration);
        var cfg = _configService.Current;
        if (!cfg.EnableAiCopilot)
            return (false, AiSettingsLoc("aiEnableInSettingsPathMsg", cfg.InterfaceLanguage));
        if (string.IsNullOrWhiteSpace(userPrompt))
            return (false, "");

        string originalPrompt = userPrompt.Trim();
        string normalizedInput = originalPrompt.Length <= 140
            ? AiTextUtilities.NormalizeVoiceMatchText(originalPrompt, cfg.AiWakeWord)
            : "";

        if (allowActions && !string.IsNullOrEmpty(normalizedInput))
        {
            // 00. Instant zero-LLM voice/text confirmation or dismissal of pending COVAS config proposals (0 ms, 0 tokens)
            var (proposalHandled, proposalReply) = _proposalManager.TryHandlePendingProposalVoiceCommand(cfg, originalPrompt, allowShortYesNo: true, speakOverride: speakOverride, preNormalizedInput: normalizedInput);
            if (proposalHandled)
            {
                RecordZeroTokenResponse();
                return (true, proposalReply);
            }
        }

        RequestScope reqScope;
        try
        {
            reqScope = CreateRequestScope(cancelPrevious);
        }
        catch (OperationCanceledException)
        {
            return (false, "");
        }

        using var scopeGuard = reqScope;
        using var linkedReq = CancellationTokenSource.CreateLinkedTokenSource(reqScope.Token, externalCt);
        var ct = linkedReq.Token;

        string effectivePrompt = originalPrompt;
        try
        {
            if (allowActions)
            {
                if (!string.IsNullOrEmpty(normalizedInput))
                {
                    // 0. Instant zero-LLM voice macro check (0 ms latency, 0 API tokens)
                    if (cfg.AiVoiceMacrosEnabled && cfg.AiAllowActions)
                    {
                        var (matched, macroReply) = await TryExecuteVoiceMacroAsync(
                            cfg,
                            originalPrompt,
                            preNormalizedInput: normalizedInput,
                            isHandsFree: isHandsFree,
                            speakOverride: speakOverride,
                            ct: ct).ConfigureAwait(false);
                        if (matched)
                        {
                            RecordZeroTokenResponse();
                            return (true, RedactForDisplayIfPrivacyActive(macroReply));
                        }
                    }
                }

                // 0b. Instant zero-LLM repeat-last-reply or single-stat cockpit telemetry query (0 ms, 0 tokens)
                if (!string.IsNullOrEmpty(normalizedInput) && AiTextUtilities.IsRepeatVoiceCommandNormalized(normalizedInput))
                {
                    string lastSpoken = Volatile.Read(ref _lastSpokenReply);
                    if (!string.IsNullOrWhiteSpace(lastSpoken))
                    {
                        RecordZeroTokenResponse();
                        if (speakOverride && cfg.AiSpeakReplies)
                            _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(RedactForTtsBeforeNormalize(lastSpoken), cfg.InterfaceLanguage));
                        return (true, RedactForDisplayIfPrivacyActive(lastSpoken));
                    }
                }
                var (instantOk, instantReply) = TryAnswerInstantTelemetryQuery(cfg, originalPrompt, preNormalizedInput: normalizedInput);
                if (instantOk)
                {
                    RecordZeroTokenResponse();
                    string safeInstantReply = RedactForDisplayIfPrivacyActive(instantReply);
                    Volatile.Write(ref _lastSpokenReply, safeInstantReply);
                    if (speakOverride && cfg.AiSpeakReplies)
                        _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(RedactForTtsBeforeNormalize(instantReply), cfg.InterfaceLanguage));
                    return (true, safeInstantReply);
                }

                if (!string.IsNullOrEmpty(normalizedInput) && CommsHub is not null)
                {
                    var (commsMatched, commsReply) = await CommsHub.TryHandleVoiceQuickReplyAsync(normalizedInput, ct).ConfigureAwait(false);
                    if (commsMatched)
                    {
                        RecordZeroTokenResponse();
                        string safeCommsReply = RedactForDisplayIfPrivacyActive(commsReply);
                        Volatile.Write(ref _lastSpokenReply, safeCommsReply);
                        if (speakOverride && cfg.AiSpeakReplies)
                            _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(RedactForTtsBeforeNormalize(commsReply), cfg.InterfaceLanguage));
                        return (true, safeCommsReply);
                    }
                }

                // 0b-bis. Specialized Screen Vision triggers (Mission Board & Pioneer/Bartender scanner)
                string visionNorm = originalPrompt.Length <= 140
                    ? normalizedInput
                    : AiTextUtilities.NormalizeVoiceMatchText(originalPrompt, cfg.AiWakeWord);
                if (SpecializedVision is not null && AiTextUtilities.IsMissionBoardVisionPromptNormalized(visionNorm))
                {
                    var (okScan, summary, _) = await SpecializedVision.ScanMissionBoardAsync(speakSummary: speakOverride, ct: ct).ConfigureAwait(false);
                    return (okScan, RedactForDisplayIfPrivacyActive(summary));
                }
                if (SpecializedVision is not null && AiTextUtilities.IsPioneerVisionPromptNormalized(visionNorm))
                {
                    var (okShop, summary, _) = await SpecializedVision.ScanPioneerOrBartenderAsync(speakSummary: speakOverride, ct: ct).ConfigureAwait(false);
                    return (okShop, RedactForDisplayIfPrivacyActive(summary));
                }

                // 0c. Voice/text screen vision trigger ("mira mi pantalla" / "look at my screen")
                if (AiTextUtilities.IsScreenVisionPromptNormalized(visionNorm))
                    return await AskWithScreenVisionAsync(originalPrompt, speakOverride, streamToUi, cancelPrevious: false, isHandsFree: isHandsFree, externalCt: ct).ConfigureAwait(false);
            }

            // If the user asks about GalNet and articles have not been fetched yet, load them on the fly
            if (_galnetService.Articles.Count == 0 &&
                (originalPrompt.Contains("galnet", StringComparison.OrdinalIgnoreCase) ||
                 originalPrompt.Contains("notic", StringComparison.OrdinalIgnoreCase) ||
                 originalPrompt.Contains("news", StringComparison.OrdinalIgnoreCase)))
            {
                await _galnetService.RefreshAsync(cfg.InterfaceLanguage, ct).ConfigureAwait(false);
            }

            // If the user asks about station history / Galpedia while docked, resolve on the fly (blocked if HideLocation active)
            bool hideLocDesktop = StreamerPrivacy?.GetSettingsSnapshot() is { } psGal &&
                StreamerPrivacyService.ShouldRedact(psGal, "desktop") && psGal.HideLocation;
            string? stationName = hideLocDesktop ? null : _fileWatcher.State.StationName;
            if (cfg.EnableGalpedia && Galpedia is not null &&
                !string.IsNullOrWhiteSpace(stationName) &&
                (originalPrompt.Contains("galpedia", StringComparison.OrdinalIgnoreCase) ||
                 originalPrompt.Contains("historia", StringComparison.OrdinalIgnoreCase) ||
                 originalPrompt.Contains("history", StringComparison.OrdinalIgnoreCase) ||
                 originalPrompt.Contains("quien era", StringComparison.OrdinalIgnoreCase) ||
                 originalPrompt.Contains("quién era", StringComparison.OrdinalIgnoreCase) ||
                 originalPrompt.Contains("named after", StringComparison.OrdinalIgnoreCase)))
            {
                var gEntry = await Galpedia.LookupStationAsync(stationName, cfg.InterfaceLanguage, ct).ConfigureAwait(false);
                if (gEntry.Found)
                {
                    string safeSummary = AiTextUtilities.StripInternalTags(gEntry.Summary);
                    effectivePrompt = $"{originalPrompt}\n\n[GALPEDIA ({gEntry.Source}) — {gEntry.Title} ({gEntry.Subtitle}): {safeSummary}]";
                }
            }
        }
        catch (OperationCanceledException)
        {
            return (false, "");
        }

        try
        {
            await _askLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (false, "");
        }

        string rawReply;
        bool spokeAnySentence;
        try
        {
            ct.ThrowIfCancellationRequested();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            LastFirstTokenLatencyMs = 0;
            var activeProfile = GetActiveCovasProfile();
            string systemPrompt = _promptBuilder.BuildSystemPrompt(cfg, GetEffectiveStateForCopilot(), effectivePrompt, allowActions, resolvedProfile: activeProfile);
            int thinkingBudget = AiTextUtilities.ResolveThinkingBudget(cfg, originalPrompt, activeProfile.Verbosity);
            int maxTokens = AiTextUtilities.GetVerbosityMaxTokens(cfg, activeProfile.Verbosity);
            LastThinkingUsed = thinkingBudget > 0 &&
                string.Equals(cfg.AiActiveProvider, "gemini", StringComparison.OrdinalIgnoreCase) &&
                AiTextUtilities.SupportsGeminiThinking(cfg.AiGeminiModel);
            List<(string Role, string Content)> messages;
            lock (_historyLock)
            {
                messages = new List<(string, string)>(_history) { ("user", effectivePrompt) };
                if (messages.Count > 12)
                    messages.RemoveRange(0, messages.Count - 12);
            }

            var streamSpeaker = new SentenceStreamSpeaker(
                _speechService,
                cfg.InterfaceLanguage,
                speakEnabled: speakOverride && cfg.AiSpeakReplies,
                onTextChunk: streamToUi ? chunk => InvokeSafe(CopilotStreamChunk, RedactForDisplayIfPrivacyActive(chunk), nameof(CopilotStreamChunk)) : null,
                onFirstToken: () => { if (LastFirstTokenLatencyMs == 0) LastFirstTokenLatencyMs = sw.ElapsedMilliseconds; },
                speechSanitizer: RedactForTtsBeforeNormalize);

            RecordLlmTurn();
            var (success, reply) = await _providerClient.SendTextRequestAsync(cfg, systemPrompt, messages, thinkingBudget, streamSpeaker, ct, maxTokens).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                return (false, "");
            if (!success)
            {
                LastResponseLatencyMs = sw.ElapsedMilliseconds;
                return (false, reply);
            }

            rawReply = AiTextUtilities.StripThinkBlocks(reply);
            // 2-step ReAct query loop: if COVAS requested live lookups via [[QUERY:...]], execute them and ask for the final reasoned answer
            if (AiTextUtilities.QueryCaptureRegex().IsMatch(rawReply))
            {
                streamSpeaker = new SentenceStreamSpeaker(
                    _speechService,
                    cfg.InterfaceLanguage,
                    speakEnabled: speakOverride && cfg.AiSpeakReplies,
                    onTextChunk: streamToUi ? chunk => InvokeSafe(CopilotStreamChunk, RedactForDisplayIfPrivacyActive(chunk), nameof(CopilotStreamChunk)) : null,
                    speechSanitizer: RedactForTtsBeforeNormalize,
                    hasPriorUiChunk: streamSpeaker.HasEmittedUiChunk);
                rawReply = AiTextUtilities.StripThinkBlocks(
                    await _queryExecutor.ResolveQueriesAndFollowUpAsync(cfg, systemPrompt, messages, rawReply, streamSpeaker, ct, maxTokens).ConfigureAwait(false));
                if (ct.IsCancellationRequested)
                    return (false, "");
            }

            streamSpeaker.FlushRemaining();
            spokeAnySentence = streamSpeaker.SpokeAnySentence;
            LastResponseLatencyMs = sw.ElapsedMilliseconds;
        }
        catch (OperationCanceledException)
        {
            return (false, "");
        }
        finally
        {
            _askLock.Release();
            InvokeSafe(MetricsChanged, nameof(MetricsChanged));
        }

        // Release _askLock before executing embedded actions so re-entrant actions (e.g. LOGBOOK_GENERATE) never self-deadlock.
        try
        {
            var (cleanProse, displayReply, actionSpoke) = await ProcessEmbeddedActionsAsync(cfg, rawReply, isHandsFree: isHandsFree, allowActions: allowActions, ct: ct, expectedCommanderGen: cmdrGen).ConfigureAwait(false);
            string spokenProse = cleanProse;
            string safeProse = RedactForDisplayIfPrivacyActive(cleanProse);
            string safeDisplay = RedactForDisplayIfPrivacyActive(displayReply);
            if (!string.IsNullOrWhiteSpace(safeProse) && Volatile.Read(ref _commanderGeneration) == cmdrGen)
                Volatile.Write(ref _lastSpokenReply, safeProse);
            if (recordHistory)
                RecordDialogueTurn(RedactForDisplayIfPrivacyActive(originalPrompt), safeProse, cmdrGen);

            if (speakOverride && cfg.AiSpeakReplies && !actionSpoke && !string.IsNullOrWhiteSpace(spokenProse) && !spokeAnySentence)
                _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(RedactForTtsBeforeNormalize(spokenProse), cfg.InterfaceLanguage));

            return (true, safeDisplay);
        }
        catch (OperationCanceledException)
        {
            return (false, "");
        }
    }

    /// <summary>
    /// Runs a tactical pre-flight check inspecting fuel, limpets, FSD health, missing mission cargo,
    /// hull/shields, and route fuel stars, then asks COVAS for a concise spoken briefing.
    /// </summary>
    public async Task<(bool Success, string Reply)> RunPreFlightCheckAsync(bool streamToUi = true, CancellationToken externalCt = default)
    {
        if (externalCt.IsCancellationRequested)
            return (false, "");
        var s = _fileWatcher.State;
        var issues = new List<string>();
        var okNotes = new List<string>();

        if (double.IsFinite(s.FuelMax) && s.FuelMax > 0 && double.IsFinite(s.FuelMain))
        {
            double pct = (s.FuelMain / s.FuelMax) * 100.0;
            if (pct < 50) issues.Add($"Combustible bajo ({pct:0}%)");
            else okNotes.Add($"combustible al {pct:0}%");
        }
        if (s.HasLimpetController && s.LimpetCount == 0)
            issues.Add("Tienes controlador de drones pero 0 drones en bodega");
        if (s.FsdHealthPercent is < 85)
            issues.Add($"Motor FSD desgastado al {s.FsdHealthPercent:0}%");
        if (s.HullHealth is > 0 and < 90)
            issues.Add($"Casco al {s.HullHealth:0}%");
        if (s.RouteHasNoFuelStar && s.NavRoute.Count > 1)
            issues.Add("La ruta activa no contiene estrellas repostables");

        var missingCargo = s.ActiveMissions
            .Where(static m => !string.IsNullOrWhiteSpace(m.Commodity) && m.Count is > 0 && m.PassengerMission != true)
            .GroupBy(static m => m.Commodity.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(g =>
                s.CargoInventory
                    .Where(c => EliteFileWatcherService.CommodityMatches(c.Name, c.DisplayName, g.Key))
                    .Aggregate(0L, static (acc, c) => c.Count > 0 ? JournalEventHelpers.SaturatingAdd(acc, c.Count, 0, 0) : acc) <
                g.Aggregate(0L, static (acc, m) => m.Count!.Value > 0 ? JournalEventHelpers.SaturatingAdd(acc, m.Count!.Value, 0, 0) : acc))
            .Select(static g => g.Key)
            .ToList();
        if (missingCargo.Count > 0)
            issues.Add($"Falta carga de misión en bodega: {string.Join(", ", missingCargo)}");

        string prompt = issues.Count == 0
            ? $"Realiza un chequeo pre-vuelo en 2 frases: todos los sistemas nominales ({string.Join(", ", okNotes)}). Da autorización de despegue."
            : $"Realiza un chequeo pre-vuelo en 2 frases alertando de estos avisos antes de despegar: {string.Join("; ", issues)}.";

        return await AskAsync(prompt, streamToUi: streamToUi, externalCt: externalCt).ConfigureAwait(false);
    }

    public async Task<(bool Success, string Reply)> SummarizeGalnetAsync(bool streamToUi = true, CancellationToken externalCt = default)
    {
        if (_disposed || externalCt.IsCancellationRequested)
            return (false, "");
        var cfg = _configService.Current;
        if (!cfg.EnableAiCopilot)
            return (false, AiSettingsLoc("aiEnableInSettingsMsg", cfg.InterfaceLanguage));

        var articles = _galnetService.Articles;
        if (articles.Count == 0)
        {
            try
            {
                await _galnetService.RefreshAsync(cfg.InterfaceLanguage, externalCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return (false, "");
            }
            if (_disposed || externalCt.IsCancellationRequested)
                return (false, "");
            articles = _galnetService.Articles;
        }
        if (articles.Count == 0)
            return (false, AiSettingsLoc("aiGalnetNoNewsMsg", cfg.InterfaceLanguage));

        var sb = new StringBuilder();
        sb.AppendLine("Resume de forma breve y clara en 4 o 5 viñetas (estilo boletín de a bordo COVAS) estas últimas noticias de GalNet:");
        foreach (var a in articles.Take(6))
        {
            string excerpt = AiTextUtilities.Truncate(a.Body, 360);
            sb.AppendLine($"- [{a.DateDisplay}] {a.Title}: {excerpt}");
        }

        return await AskAsync(sb.ToString(), streamToUi: streamToUi, externalCt: externalCt).ConfigureAwait(false);
    }

    public async Task<(bool Success, string Reply)> SummarizeSessionAsync(bool streamToUi = true, CancellationToken externalCt = default)
    {
        if (_disposed || externalCt.IsCancellationRequested)
            return (false, "");
        var cfg = _configService.Current;
        if (!cfg.EnableAiCopilot)
            return (false, AiSettingsLoc("aiEnableInSettingsMsg", cfg.InterfaceLanguage));

        return await AskAsync(
            "Redacta una entrada breve de Cuaderno de Bitácora (máximo 1 párrafo, estilo diario de comandante) resumiendo mi sesión actual con los datos de telemetría disponibles.",
            streamToUi: streamToUi,
            externalCt: externalCt).ConfigureAwait(false);
    }

    /// <summary>
    /// Uses a single compact LLM call (without mutating chat history or triggering actions) to draft
    /// an immersive Commander Logbook narrative from verified Journal milestones.
    /// </summary>
    public async Task<(bool Success, string Narrative, string Error)> GenerateLogbookNarrativeAsync(
        string milestonesContext,
        string language,
        CancellationToken ct = default)
    {
        if (_disposed)
            return (false, "", "Cancelled.");

        var cfg = _configService.Current;
        if (!cfg.EnableAiCopilot)
            return (false, "", "AI Copilot is disabled in Settings.");

        if (string.IsNullOrWhiteSpace(milestonesContext))
            return (false, "", "No Journal milestones provided.");

        string targetLang = (language ?? cfg.InterfaceLanguage) switch
        {
            "es-ES" => "Español",
            "fr-FR" => "Français",
            "de-DE" => "Deutsch",
            "ru-RU" => "Русский",
            "pt-BR" => "Português",
            _ => "English"
        };

        string systemPrompt =
            $"You are COVAS writing an immersive Elite Dangerous Commander's Logbook entry in {targetLang}. " +
            "Write 2 to 3 evocative first-person paragraphs grounded STRICTLY in the verified telemetry and milestones provided. " +
            "Never invent systems, bodies, values, or events not listed in the facts. Plain prose only (no Markdown headers or tags).";

        var messages = new List<(string Role, string Content)>
        {
            ("user", $"Compose a Commander's Logbook entry from these verified milestones:\n{milestonesContext}")
        };

        RequestScope reqScope;
        try
        {
            reqScope = CreateRequestScope(cancelPrevious: false);
        }
        catch (OperationCanceledException)
        {
            return (false, "", "Cancelled.");
        }

        using var scopeGuard = reqScope;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, reqScope.Token);
        var effectiveCt = linkedCts.Token;

        try
        {
            await _askLock.WaitAsync(effectiveCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (false, "", "Cancelled.");
        }

        try
        {
            RecordLlmTurn();
            var (ok, rawReply) = await _providerClient.SendTextRequestAsync(cfg, systemPrompt, messages, thinkingBudget: 0, streamSpeaker: null, ct: effectiveCt).ConfigureAwait(false);
            if (!ok || string.IsNullOrWhiteSpace(rawReply))
                return (false, "", string.IsNullOrWhiteSpace(rawReply) ? "Empty AI response." : rawReply);

            string clean = AiTextUtilities.StripInternalTags(rawReply).Trim();
            return string.IsNullOrWhiteSpace(clean)
                ? (false, "", "Empty AI response.")
                : (true, clean, "");
        }
        catch (OperationCanceledException)
        {
            return (false, "", "Cancelled.");
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
        finally
        {
            _askLock.Release();
            InvokeSafe(MetricsChanged, nameof(MetricsChanged));
        }
    }

    /// <summary>
    /// Clears any active wake-word follow-up grace window so the next hands-free utterance requires the wake word immediately.
    /// </summary>
    public void ClearWakeWordFollowUpWindow() => Volatile.Write(ref _wakeWordFollowUpUntilUtcTicks, 0);

    public async Task<(bool Success, string Transcript, string Reply)> AskWithAudioWavAsync(
        byte[] wavBytes,
        bool isHandsFree = false,
        CancellationToken externalCt = default)
    {
        if (_disposed || externalCt.IsCancellationRequested)
            return (false, "", "");

        long cmdrGen = Volatile.Read(ref _commanderGeneration);
        var cfg = _configService.Current;
        if (!cfg.EnableAiCopilot)
            return (false, "", AiSettingsLoc("aiEnableInSettingsMsg", cfg.InterfaceLanguage));
        if (wavBytes is null || wavBytes.Length <= 44)
            return (false, "", AiSettingsLoc("aiNoMicAudioMsg", cfg.InterfaceLanguage));

        string wakeWord = (cfg.AiWakeWord ?? "COVAS").Trim();
        long wakeUntilTicks = Volatile.Read(ref _wakeWordFollowUpUntilUtcTicks);
        bool inFollowUpWindow = cfg.AiWakeWordFollowUpEnabled && wakeUntilTicks > 0 && DateTimeOffset.UtcNow.UtcTicks <= wakeUntilTicks;
        bool requireWake = isHandsFree && cfg.AiRequireWakeWord && !string.IsNullOrWhiteSpace(wakeWord) && !inFollowUpWindow;
        int followUpSeconds = Math.Clamp(cfg.AiWakeWordFollowUpSeconds, 5, 60);

        // 0. Offline Whisper.cpp STT when explicitly selected by the user (works with all LLM providers)
        if (string.Equals(cfg.AiSttEngine, "whisper_local", StringComparison.OrdinalIgnoreCase) &&
            OfflineWhisperStt is not null)
        {
            bool wOk;
            string wTranscript;
            bool sttCancelled = false;
            try
            {
                using (var sttScope = CreateRequestScope(cancelPrevious: !isHandsFree))
                using (var linkedStt = CancellationTokenSource.CreateLinkedTokenSource(sttScope.Token, externalCt))
                {
                    (wOk, wTranscript) = await OfflineWhisperStt.TranscribeWavAsync(
                        wavBytes, cfg.InterfaceLanguage, cfg.WhisperModelId, wakeWord, useGpuVulkan: cfg.WhisperUseGpuVulkan, ct: linkedStt.Token).ConfigureAwait(false);
                    sttCancelled = linkedStt.IsCancellationRequested;
                }
            }
            catch (OperationCanceledException)
            {
                return (false, "", "");
            }
            if (sttCancelled || _disposed || externalCt.IsCancellationRequested)
                return (false, "", "");
            return await HandleSttTranscriptAndAskAsync(
                cfg,
                wOk,
                wTranscript,
                emptyErrorMessage: AiSettingsLoc("aiWhisperTranscribeFailedMsg", cfg.InterfaceLanguage),
                noVoiceErrorMessage: AiSettingsLoc("aiNoVoiceInAudioMsg", cfg.InterfaceLanguage),
                wakeWord,
                requireWake,
                isHandsFree,
                followUpSeconds,
                externalCt).ConfigureAwait(false);
        }

        // 1. Gemini: direct multimodal WAV audio with SSE sentence-by-sentence TTS streaming + multi-turn history
        if (string.Equals(cfg.AiActiveProvider?.Trim(), "gemini", StringComparison.OrdinalIgnoreCase))
        {
            RequestScope reqScope;
            try
            {
                reqScope = CreateRequestScope(cancelPrevious: !isHandsFree);
            }
            catch (OperationCanceledException)
            {
                return (false, "", "");
            }

            using var scopeGuard = reqScope;
            using var linkedReq = CancellationTokenSource.CreateLinkedTokenSource(reqScope.Token, externalCt);
            var ct = linkedReq.Token;
            try
            {
                await _askLock.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return (false, "", "");
            }

            string reply;
            bool spokeAnySentence;
            bool silenceBargeIn = false;
            try
            {
                ct.ThrowIfCancellationRequested();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                LastFirstTokenLatencyMs = 0;

                List<(string Role, string Content)> recentHistory;
                lock (_historyLock)
                    recentHistory = new List<(string, string)>(_history.TakeLast(8));

                var streamSpeaker = new SentenceStreamSpeaker(
                    _speechService,
                    cfg.InterfaceLanguage,
                    speakEnabled: cfg.AiSpeakReplies,
                    onTextChunk: chunk => InvokeSafe(CopilotStreamChunk, RedactForDisplayIfPrivacyActive(chunk), nameof(CopilotStreamChunk)),
                    onFirstToken: () => { if (LastFirstTokenLatencyMs == 0) LastFirstTokenLatencyMs = sw.ElapsedMilliseconds; },
                    speechSanitizer: RedactForTtsBeforeNormalize);

                // When wake-word gating is enabled, buffer the reply before streaming TTS/UI so non-matching speech is never spoken or shown.
                var activeStreamSpeaker = requireWake ? null : streamSpeaker;
                var activeProfile = GetActiveCovasProfile();
                int audioMaxTokens = AiTextUtilities.GetVerbosityMaxTokens(cfg, activeProfile.Verbosity);
                int audioThinkingBudget = string.Equals(cfg.AiThinkingMode, "yes", StringComparison.OrdinalIgnoreCase)
                    ? (activeProfile.Verbosity == "detailed" ? 1024 : 512)
                    : 0;
                LastThinkingUsed = audioThinkingBudget > 0 && AiTextUtilities.SupportsGeminiThinking(cfg.AiGeminiModel);
                string systemPrompt = _promptBuilder.BuildSystemPrompt(cfg, GetEffectiveStateForCopilot(), userPrompt: null, resolvedProfile: activeProfile);
                var pendingProposals = _proposalManager.GetPendingConfigProposals();
                RecordLlmTurn();
                var (ok, rawAudioReply) = await _providerClient.SendGeminiAudioAsync(
                    cfg,
                    systemPrompt,
                    wavBytes,
                    requireWake ? wakeWord : null,
                    pendingProposals,
                    activeStreamSpeaker,
                    recentHistory,
                    ct,
                    audioMaxTokens,
                    audioThinkingBudget).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                    return (false, "", "");
                if (!ok)
                {
                    LastResponseLatencyMs = sw.ElapsedMilliseconds;
                    return (false, "🎤 [Voz]", rawAudioReply);
                }

                reply = AiTextUtilities.StripThinkBlocks(rawAudioReply);
                bool hasIgnore = false;
                bool hasSilence = false;
                foreach (Match ctrlMatch in AiTextUtilities.ControlTagRegex().Matches(reply))
                {
                    ReadOnlySpan<char> tagInner = ctrlMatch.Value.AsSpan().TrimStart('[').Trim();
                    if (tagInner.StartsWith("IGNORE", StringComparison.OrdinalIgnoreCase))
                        hasIgnore = true;
                    else if (tagInner.StartsWith("SILENCE", StringComparison.OrdinalIgnoreCase))
                        hasSilence = true;
                }
                if (hasSilence)
                {
                    LastResponseLatencyMs = 0;
                    Volatile.Write(ref _wakeWordFollowUpUntilUtcTicks, 0);
                    silenceBargeIn = true;
                }
                else if (hasIgnore)
                {
                    LastResponseLatencyMs = 0;
                    return (true, "", "");
                }

                if (!silenceBargeIn)
                {
                    if (requireWake)
                    {
                        if (!AiTextUtilities.WakeTagRegex().IsMatch(reply))
                        {
                            LastResponseLatencyMs = 0;
                            return (true, "", "");
                        }
                        reply = AiTextUtilities.WakeTagRegex().Replace(reply, "").Trim();
                        if (string.IsNullOrWhiteSpace(reply))
                        {
                            LastResponseLatencyMs = 0;
                            return (true, "", "");
                        }
                    }
                    else
                    {
                        reply = AiTextUtilities.WakeTagRegex().Replace(reply, "").Trim();
                    }

                    if (AiTextUtilities.QueryCaptureRegex().IsMatch(reply))
                    {
                        streamSpeaker = new SentenceStreamSpeaker(
                            _speechService,
                            cfg.InterfaceLanguage,
                            speakEnabled: cfg.AiSpeakReplies,
                            onTextChunk: chunk => InvokeSafe(CopilotStreamChunk, RedactForDisplayIfPrivacyActive(chunk), nameof(CopilotStreamChunk)),
                            speechSanitizer: RedactForTtsBeforeNormalize,
                            hasPriorUiChunk: streamSpeaker.HasEmittedUiChunk);
                        var queryBase = new List<(string, string)>(recentHistory) { ("user", "[Comando de voz del comandante]") };
                        reply = AiTextUtilities.StripThinkBlocks(await _queryExecutor.ResolveQueriesAndFollowUpAsync(
                            cfg,
                            systemPrompt,
                            queryBase,
                            reply,
                            streamSpeaker,
                            ct,
                            audioMaxTokens).ConfigureAwait(false));
                        if (ct.IsCancellationRequested)
                            return (false, "", "");
                    }

                    streamSpeaker.FlushRemaining();
                    LastResponseLatencyMs = sw.ElapsedMilliseconds;
                }
                spokeAnySentence = streamSpeaker.SpokeAnySentence;
            }
            catch (OperationCanceledException)
            {
                return (false, "", "");
            }
            finally
            {
                _askLock.Release();
                InvokeSafe(MetricsChanged, nameof(MetricsChanged));
            }

            if (silenceBargeIn)
            {
                CancelAllActiveRequests();
                _speechService.StopSpeaking();
                return (true, "🔇", "");
            }

            // Release _askLock before embedded actions so re-entrant actions never self-deadlock.
            try
            {
                _proposalManager.ProcessGeminiProposalActionTags(ref reply);
                var (cleanProse, displayReply, actionSpoke) = await ProcessEmbeddedActionsAsync(cfg, reply, isHandsFree: isHandsFree, allowActions: true, ct: ct, expectedCommanderGen: cmdrGen).ConfigureAwait(false);
                string spokenProse = cleanProse;
                string safeProse = RedactForDisplayIfPrivacyActive(cleanProse);
                string safeDisplay = RedactForDisplayIfPrivacyActive(displayReply);
                if (!string.IsNullOrWhiteSpace(safeProse) && Volatile.Read(ref _commanderGeneration) == cmdrGen)
                    Volatile.Write(ref _lastSpokenReply, safeProse);
                string voiceTag = AiSettingsLoc("covasVoiceCommandTag", cfg.InterfaceLanguage);
                RecordDialogueTurn(voiceTag, safeProse, cmdrGen);

                if (isHandsFree && cfg.AiRequireWakeWord && cfg.AiWakeWordFollowUpEnabled)
                    Volatile.Write(ref _wakeWordFollowUpUntilUtcTicks, DateTimeOffset.UtcNow.AddSeconds(followUpSeconds).UtcTicks);
                if (cfg.AiSpeakReplies && !actionSpoke && !string.IsNullOrWhiteSpace(spokenProse) && !spokeAnySentence)
                    _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(RedactForTtsBeforeNormalize(spokenProse), cfg.InterfaceLanguage));
                return (true, $"🎤 {voiceTag}", safeDisplay);
            }
            catch (OperationCanceledException)
            {
                return (false, "", "");
            }
        }

        // 2. OpenAI / Groq (Whisper) or Local Ollama (Windows Speech)
        bool tOk;
        string transcript;
        bool stt2Cancelled = false;
        try
        {
            using var sttScope = CreateRequestScope(cancelPrevious: !isHandsFree);
            using var linkedStt = CancellationTokenSource.CreateLinkedTokenSource(sttScope.Token, externalCt);
            var sttCt = linkedStt.Token;
            (tOk, transcript) = string.Equals(cfg.AiActiveProvider?.Trim(), "openai", StringComparison.OrdinalIgnoreCase)
                ? await _providerClient.TranscribeWithWhisperAsync(cfg, wavBytes, sttCt).ConfigureAwait(false)
                : await Task.Run(() => _providerClient.TranscribeWithWindowsSpeech(wavBytes, cfg.InterfaceLanguage, cfg, sttCt), sttCt).ConfigureAwait(false);
            stt2Cancelled = linkedStt.IsCancellationRequested;
        }
        catch (OperationCanceledException)
        {
            return (false, "", "");
        }

        if (stt2Cancelled || _disposed || externalCt.IsCancellationRequested)
            return (false, "", "");

        return await HandleSttTranscriptAndAskAsync(
            cfg,
            tOk,
            transcript,
            emptyErrorMessage: AiSettingsLoc("aiTranscribeFailedMsg", cfg.InterfaceLanguage),
            noVoiceErrorMessage: AiSettingsLoc("aiTranscribeFailedMsg", cfg.InterfaceLanguage),
            wakeWord,
            requireWake,
            isHandsFree,
            followUpSeconds,
            externalCt).ConfigureAwait(false);
    }

    private async Task<(bool Success, string Transcript, string Reply)> HandleSttTranscriptAndAskAsync(
        AppConfig cfg,
        bool sttOk,
        string transcript,
        string emptyErrorMessage,
        string noVoiceErrorMessage,
        string wakeWord,
        bool requireWake,
        bool isHandsFree,
        int followUpSeconds,
        CancellationToken externalCt)
    {
        if (!sttOk)
            return isHandsFree ? (true, "", "") : (false, "", string.IsNullOrWhiteSpace(transcript) ? emptyErrorMessage : transcript);
        if (string.IsNullOrWhiteSpace(transcript))
            return isHandsFree ? (true, "", "") : (false, "", noVoiceErrorMessage);
        if (AiTextUtilities.IsSilenceVoiceCommand(transcript, wakeWord))
        {
            Volatile.Write(ref _wakeWordFollowUpUntilUtcTicks, 0);
            CancelAllActiveRequests();
            _speechService.StopSpeaking();
            return (true, "🔇", "");
        }
        if (requireWake && !AiTextUtilities.ContainsWakeWord(transcript, wakeWord))
        {
            bool explicitProposalCmd = _proposalManager.GetPendingConfigProposals().Count > 0 &&
                AiConfigProposalManager.ClassifyPendingProposalVoiceCommand(transcript, wakeWord, allowShortYesNo: false) != ProposalVoiceAction.None;
            if (!explicitProposalCmd)
                return (true, "", "");
        }

        string safeTranscript = RedactForDisplayIfPrivacyActive(transcript);
        InvokeSafe(VoiceTranscriptReady, safeTranscript, nameof(VoiceTranscriptReady));
        var (chatOk, chatReply) = await AskAsync(
            transcript,
            speakOverride: true,
            streamToUi: true,
            cancelPrevious: !isHandsFree,
            isHandsFree: isHandsFree,
            externalCt: externalCt).ConfigureAwait(false);
        if (chatOk && isHandsFree && cfg.AiRequireWakeWord && cfg.AiWakeWordFollowUpEnabled)
            Volatile.Write(ref _wakeWordFollowUpUntilUtcTicks, DateTimeOffset.UtcNow.AddSeconds(followUpSeconds).UtcTicks);
        return (chatOk, safeTranscript, chatReply);
    }

    /// <summary>
    /// Captures the active cockpit display and sends it to a multimodal LLM (Gemini / OpenAI / Vision Ollama).
    /// </summary>
    public async Task<(bool Success, string Reply)> AskWithScreenVisionAsync(
        string? userPrompt = null,
        bool speakOverride = true,
        bool streamToUi = true,
        bool cancelPrevious = true,
        bool isHandsFree = false,
        CancellationToken externalCt = default)
    {
        if (_disposed || externalCt.IsCancellationRequested)
            return (false, "");

        long cmdrGen = Volatile.Read(ref _commanderGeneration);
        var cfg = _configService.Current;
        if (!cfg.EnableAiCopilot)
            return (false, AiSettingsLoc("aiEnableInSettingsMsg", cfg.InterfaceLanguage));

        RequestScope reqScope;
        try
        {
            reqScope = CreateRequestScope(cancelPrevious);
        }
        catch (OperationCanceledException)
        {
            return (false, "");
        }

        using var scopeGuard = reqScope;
        using var linkedCts = externalCt.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(reqScope.Token, externalCt)
            : null;
        var ct = linkedCts?.Token ?? reqScope.Token;

        byte[]? jpeg;
        try
        {
            jpeg = await Task.Run(() => CapturePrimaryScreenJpeg(), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (false, "");
        }
        if (jpeg is null || jpeg.Length == 0)
            return (false, AiSettingsLoc("aiScreenCaptureFailedMsg", cfg.InterfaceLanguage));

        string prompt = string.IsNullOrWhiteSpace(userPrompt)
            ? (string.Equals(cfg.InterfaceLanguage, "es-ES", StringComparison.OrdinalIgnoreCase)
                ? "Analiza brevemente esta captura de cabina de Elite Dangerous y dime lo más relevante o accionable que ves."
                : "Briefly analyze this Elite Dangerous cockpit screenshot and report the most relevant or actionable details.")
            : userPrompt.Trim();

        try
        {
            await _askLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (false, "");
        }

        string rawReply;
        bool spokeAnySentence;
        try
        {
            ct.ThrowIfCancellationRequested();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            LastFirstTokenLatencyMs = 0;
            LastThinkingUsed = false;
            var activeProfile = GetActiveCovasProfile();
            int visionMaxTokens = AiTextUtilities.GetVerbosityMaxTokens(cfg, activeProfile.Verbosity);
            string systemPrompt = _promptBuilder.BuildSystemPrompt(cfg, GetEffectiveStateForCopilot(), prompt, resolvedProfile: activeProfile);
            var streamSpeaker = new SentenceStreamSpeaker(
                _speechService,
                cfg.InterfaceLanguage,
                speakEnabled: speakOverride && cfg.AiSpeakReplies,
                onTextChunk: streamToUi ? chunk => InvokeSafe(CopilotStreamChunk, RedactForDisplayIfPrivacyActive(chunk), nameof(CopilotStreamChunk)) : null,
                onFirstToken: () => { if (LastFirstTokenLatencyMs == 0) LastFirstTokenLatencyMs = sw.ElapsedMilliseconds; },
                speechSanitizer: RedactForTtsBeforeNormalize);

            RecordLlmTurn();
            var (ok, reply) = await _providerClient.SendVisionRequestAsync(cfg, systemPrompt, prompt, jpeg, streamSpeaker, ct, visionMaxTokens).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                return (false, "");
            if (!ok)
            {
                LastResponseLatencyMs = sw.ElapsedMilliseconds;
                return (false, reply);
            }

            rawReply = AiTextUtilities.StripThinkBlocks(reply);
            if (AiTextUtilities.QueryCaptureRegex().IsMatch(rawReply))
            {
                streamSpeaker = new SentenceStreamSpeaker(
                    _speechService,
                    cfg.InterfaceLanguage,
                    speakEnabled: speakOverride && cfg.AiSpeakReplies,
                    onTextChunk: streamToUi ? chunk => InvokeSafe(CopilotStreamChunk, RedactForDisplayIfPrivacyActive(chunk), nameof(CopilotStreamChunk)) : null,
                    speechSanitizer: RedactForTtsBeforeNormalize,
                    hasPriorUiChunk: streamSpeaker.HasEmittedUiChunk);
                var queryBase = new List<(string, string)> { ("user", prompt) };
                rawReply = AiTextUtilities.StripThinkBlocks(
                    await _queryExecutor.ResolveQueriesAndFollowUpAsync(cfg, systemPrompt, queryBase, rawReply, streamSpeaker, ct, visionMaxTokens).ConfigureAwait(false));
                if (ct.IsCancellationRequested)
                    return (false, "");
            }

            streamSpeaker.FlushRemaining();
            spokeAnySentence = streamSpeaker.SpokeAnySentence;
            LastResponseLatencyMs = sw.ElapsedMilliseconds;
        }
        catch (OperationCanceledException)
        {
            return (false, "");
        }
        finally
        {
            _askLock.Release();
            InvokeSafe(MetricsChanged, nameof(MetricsChanged));
        }

        // Release _askLock before embedded actions so re-entrant actions never self-deadlock.
        try
        {
            var (cleanProse, displayReply, actionSpoke) = await ProcessEmbeddedActionsAsync(cfg, rawReply, isHandsFree: isHandsFree, allowActions: true, ct: ct, expectedCommanderGen: cmdrGen).ConfigureAwait(false);
            string spokenProse = cleanProse;
            string safeProse = RedactForDisplayIfPrivacyActive(cleanProse);
            string safeDisplay = RedactForDisplayIfPrivacyActive(displayReply);
            if (!string.IsNullOrWhiteSpace(safeProse) && Volatile.Read(ref _commanderGeneration) == cmdrGen)
                Volatile.Write(ref _lastSpokenReply, safeProse);
            RecordDialogueTurn(RedactForDisplayIfPrivacyActive($"[👁 Pantalla] {prompt}"), safeProse, cmdrGen);

            if (speakOverride && cfg.AiSpeakReplies && !actionSpoke && !string.IsNullOrWhiteSpace(spokenProse) && !spokeAnySentence)
                _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(RedactForTtsBeforeNormalize(spokenProse), cfg.InterfaceLanguage));

            return (true, safeDisplay);
        }
        catch (OperationCanceledException)
        {
            return (false, "");
        }
    }

    /// <summary>
    /// Captures the cockpit screen at higher legibility and runs a stateless structured Screen Vision request
    /// without mutating dialogue history or streaming raw JSON to speech output.
    /// </summary>
    internal async Task<(bool Success, string RawReply)> RunStructuredVisionPromptAsync(
        string systemPrompt,
        string userPrompt,
        int maxWidth = 1600,
        long jpegQuality = 85,
        CancellationToken externalCt = default,
        int? maxTokensOverride = 1600)
    {
        if (externalCt.IsCancellationRequested)
            return (false, "");

        var cfg = _configService.Current;
        if (!cfg.EnableAiCopilot || _disposed)
            return (false, AiSettingsLoc("aiEnableInSettingsMsg", cfg.InterfaceLanguage));

        RequestScope reqScope;
        try
        {
            reqScope = CreateRequestScope(cancelPrevious: false);
        }
        catch (OperationCanceledException)
        {
            return (false, "");
        }

        using var scopeGuard = reqScope;
        using var linkedCts = externalCt.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(reqScope.Token, externalCt)
            : null;
        var ct = linkedCts?.Token ?? reqScope.Token;

        byte[]? jpeg;
        try
        {
            jpeg = await Task.Run(() => CapturePrimaryScreenJpeg(maxWidth, jpegQuality), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (false, "");
        }

        if (jpeg is null || jpeg.Length == 0)
            return (false, AiSettingsLoc("aiScreenCaptureFailedMsg", cfg.InterfaceLanguage));

        try
        {
            await _askLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (false, "");
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            RecordLlmTurn();
            var (ok, rawReply) = await _providerClient
                .SendVisionRequestAsync(cfg, systemPrompt, userPrompt, jpeg, streamSpeaker: null, ct: ct, maxTokensOverride: maxTokensOverride)
                .ConfigureAwait(false);
            LastResponseLatencyMs = sw.ElapsedMilliseconds;
            return (ok, rawReply);
        }
        catch (OperationCanceledException)
        {
            return (false, "");
        }
        finally
        {
            _askLock.Release();
            InvokeSafe(MetricsChanged, nameof(MetricsChanged));
        }
    }

    public void Dispose()
    {
        CancellationTokenSource[] toCancel;
        lock (_activeRequestCtsLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            toCancel = _activeRequestCtsSet.ToArray();
        }
        try { _timerCts.Cancel(); } catch { }
        foreach (var cts in toCancel)
        {
            try { cts.Cancel(); } catch { }
        }
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        if (_eliteBgsWatchlist is not null)
            _eliteBgsWatchlist.ConflictDetected -= OnEliteBgsConflictDetected;
        _communitySync.EdsmSystemIntelUpdated -= OnEdsmSystemIntelUpdated;
        if (_ownsProviderClient)
            _providerClient.Dispose();
    }

    // =========================================================================
    // Internal Forwarding Shims (preserved for existing test suites)
    // =========================================================================

    internal enum ProposalVoiceAction { None, ConfirmOne, ConfirmAll, DismissOne, DismissAll }

    internal static string TrimOuterQuotes(string? raw) => AiTextUtilities.TrimOuterQuotes(raw);
    internal static string StripInternalTags(string rawReply) => AiTextUtilities.StripInternalTags(rawReply);
    internal static string NormalizeTextForSpeech(string text, string language) => AiTextUtilities.NormalizeTextForSpeech(text, language);
    internal static string NormalizeVoiceMatchText(string text, string? wakeWord) => AiTextUtilities.NormalizeVoiceMatchText(text, wakeWord);
    internal static int ComputeLevenshteinDistance(string a, string b) => AiTextUtilities.ComputeLevenshteinDistance(a, b);
    internal static bool ContainsWakeWord(string transcript, string wakeWord) => AiTextUtilities.ContainsWakeWord(transcript, wakeWord);
    internal static bool IsSilenceVoiceCommand(string text) => AiTextUtilities.IsSilenceVoiceCommand(text);
    internal static bool IsRepeatVoiceCommand(string text, string? wakeWord) => AiTextUtilities.IsRepeatVoiceCommand(text, wakeWord);
    internal static bool IsScreenVisionPrompt(string text, string? wakeWord) => AiTextUtilities.IsScreenVisionPrompt(text, wakeWord);
    internal static bool IsComplexPrompt(string? prompt) => AiTextUtilities.IsComplexPrompt(prompt);
    internal static string? ExtractGeminiReplyText(JsonElement root, bool preserveWhitespace = false) => AiTextUtilities.ExtractGeminiReplyText(root, preserveWhitespace);
    internal static bool TryBuildAiEndpointUri(string? baseUrl, string relativeSegment, string? apiKey, out Uri? uri, out string error) => AiTextUtilities.TryBuildAiEndpointUri(baseUrl, relativeSegment, apiKey, out uri, out error);
    internal static bool TryParseFlexibleBool(string raw, out bool result, bool allowMuteWords = false) => AiConfigProposalManager.TryParseFlexibleBool(raw, out result, allowMuteWords);
    internal static ProposalVoiceAction ClassifyPendingProposalVoiceCommand(string rawPrompt, string? wakeWord, bool allowShortYesNo) => AiConfigProposalManager.ClassifyPendingProposalVoiceCommand(rawPrompt, wakeWord, allowShortYesNo);
    internal static string? FindMentionedMarketCommodity(ShipState s, string normalizedPrompt) => AiPromptBuilder.FindMentionedMarketCommodity(s, normalizedPrompt);
    internal static string BuildSynthesisReadinessReport(IReadOnlyList<MaterialItem> inventory) => AiQueryExecutor.BuildSynthesisReadinessReport(inventory);

    internal (bool Handled, string Reply) TryHandlePendingProposalVoiceCommand(AppConfig cfg, string rawPrompt, bool allowShortYesNo = true, bool speakOverride = true) =>
        _proposalManager.TryHandlePendingProposalVoiceCommand(cfg, rawPrompt, allowShortYesNo, speakOverride);

    internal void ExtractConfigProposals(ref string text) => _proposalManager.ExtractConfigProposals(ref text);
    internal string BuildPreInjectedAnalytics(ShipState s, string? userPrompt) => _promptBuilder.BuildPreInjectedAnalytics(s, userPrompt);
    internal string QueryServerAndIntegrationsStatus() => _queryExecutor.QueryServerAndIntegrationsStatus();
    internal string QueryCurrentTargetReport() => _queryExecutor.QueryCurrentTargetReport();
    internal string QueryShipLoadoutModules(string param) => _queryExecutor.QueryShipLoadoutModules(param);
    internal string QueryServicesHealthReport() => _queryExecutor.QueryServicesHealthReport();
    internal string QueryRadioStatusReport() => _queryExecutor.QueryRadioStatusReport();
    internal string QueryBookmarksAndNotesReport() => _queryExecutor.QueryBookmarksAndNotesReport();
    internal Task<string> QueryGalpediaAsync(string param) => _queryExecutor.QueryGalpediaAsync(param);

    /// <summary>
    /// Translates an incoming player chat message into the target HUD language (opt-in only).
    /// Returns empty text with Ok=true if the AI classifies the message as already in target language ("SAME").
    /// </summary>
    internal async Task<(bool Ok, string TranslatedText)> TranslateCommsTextAsync(
        string text,
        string targetLanguage,
        CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(text))
            return (false, "");

        var cfg = _configService.Current;
        if (!cfg.EnableAiCopilot || !cfg.EnableCommsTranslator)
            return (false, "");

        string targetLangName = targetLanguage switch
        {
            "es-ES" => "Spanish",
            "fr-FR" => "French",
            "de-DE" => "German",
            "ru-RU" => "Russian",
            "pt-BR" => "Brazilian Portuguese",
            _ => "English"
        };

        string systemPrompt =
            $"You are an Elite Dangerous cockpit comms translator. Translate the commander chat message concisely into {targetLangName}. " +
            $"If the message is already written in {targetLangName} or only contains universal callsigns/slang (like o7, gg, ty), reply with the exact single token SAME. " +
            "Output ONLY the translated text without quotes, labels, or explanation.";

        try
        {
            RequestScope reqScope;
            try { reqScope = CreateRequestScope(cancelPrevious: false); }
            catch (OperationCanceledException) { return (false, ""); }

            using var scopeGuard = reqScope;
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, reqScope.Token);
            var (ok, reply) = await _providerClient.SendTextRequestAsync(
                cfg,
                systemPrompt,
                [("user", text.Trim())],
                thinkingBudget: 0,
                streamSpeaker: null,
                ct: linkedCts.Token,
                maxTokensOverride: 160).ConfigureAwait(false);

            if (!ok || string.IsNullOrWhiteSpace(reply))
                return (false, "");

            string cleaned = AiTextUtilities.StripInternalTags(reply).Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(cleaned) || cleaned.Equals("SAME", StringComparison.OrdinalIgnoreCase))
                return (true, "");

            return (true, cleaned);
        }
        catch (OperationCanceledException)
        {
            return (false, "");
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("CommsTranslator", $"Translation failed: {ex.Message}");
            return (false, "");
        }
    }
}
