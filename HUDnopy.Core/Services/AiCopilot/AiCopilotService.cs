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
public sealed partial class AiCopilotService : IDisposable
{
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
    private readonly Dictionary<string, long> _lastApproachBriefingsUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _announcedSignalsInSystem = new(StringComparer.OrdinalIgnoreCase);
    private int _dynamicEventBusy;
    private readonly CancellationTokenSource _timerCts = new();
    private readonly Lock _proactiveStateLock = new();
    private string _lastSpokenReply = "";
    private long _wakeWordFollowUpUntilUtcTicks;
    private string _announcedExoDistanceKey = "";
    private bool _announcedFuelScoopFull;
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
            reply => Volatile.Write(ref _lastSpokenReply, RedactForDisplayIfPrivacyActive(reply)));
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
            () => StreamerPrivacy);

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

        var ops = OperationsTranslations.ForLanguage(cfg.InterfaceLanguage);
        var cult = LanguageCatalog.GetCulture(cfg.InterfaceLanguage);

        // 1. Observatory BioInsights-style genetic sample distance reached alert (0 tokens)
        if (state.ExobiologyTracker is { SamplesCollected: > 0 and < 3 } exo &&
            double.IsFinite(exo.RequiredDistanceMeters) &&
            double.IsFinite(exo.CurrentDistanceMeters) &&
            exo.RequiredDistanceMeters > 0 &&
            exo.CurrentDistanceMeters >= exo.RequiredDistanceMeters)
        {
            string key = $"{exo.BodyName}|{exo.Species}|{exo.SamplesCollected}";
            bool shouldAnnounceExo = false;
            lock (_proactiveStateLock)
            {
                if (!string.Equals(_announcedExoDistanceKey, key, StringComparison.OrdinalIgnoreCase))
                {
                    _announcedExoDistanceKey = key;
                    shouldAnnounceExo = true;
                }
            }
            if (shouldAnnounceExo)
            {
                string msg = string.Format(cult, ops["covasExoDistanceReady"], exo.Species, exo.CurrentDistanceMeters.ToString("0", cult), exo.SamplesCollected + 1);
                InvokeSafe(CopilotMessageAdded, "COVAS (Exobio)", RedactForDisplayIfPrivacyActive(msg), nameof(CopilotMessageAdded));
                if (cfg.AiSpeakReplies && !IsAlertVoiceHandledByAlertService(cfg, "exobio-sample-ready"))
                    _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(RedactForTtsBeforeNormalize(msg), cfg.InterfaceLanguage));
            }
        }

        // 2. EDDI-style fuel scoop tank full announcement (0 tokens)
        if (state.InMainShip && state.HasFuelTelemetry && double.IsFinite(state.FuelMax) && state.FuelMax > 0 && double.IsFinite(state.FuelMain))
        {
            bool shouldAnnounceFuel = false;
            lock (_proactiveStateLock)
            {
                if (state.FuelMain < state.FuelMax * 0.94)
                {
                    _announcedFuelScoopFull = false;
                }
                else if (state.ScoopingFuel && state.FuelMain >= state.FuelMax * 0.995 && !_announcedFuelScoopFull)
                {
                    _announcedFuelScoopFull = true;
                    shouldAnnounceFuel = true;
                }
            }
            if (shouldAnnounceFuel)
            {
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
            lock (_announcedSignalsInSystem)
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
                        notes.Add($"Watched BGS factions here: {string.Join(", ", watchedHere)}");
                }
                int missionsHere = snapState.ActiveMissions
                    .Count(m => string.Equals(m.DestinationSystem, sys, StringComparison.OrdinalIgnoreCase));
                if (missionsHere > 0)
                {
                    bool isEs = string.Equals(cfg.InterfaceLanguage, "es-ES", StringComparison.OrdinalIgnoreCase);
                    notes.Add(isEs
                        ? $"Tienes {missionsHere} misión{(missionsHere == 1 ? "" : "es")} con destino en este sistema"
                        : $"You have {missionsHere} mission{(missionsHere == 1 ? "" : "s")} with destination in this system");
                }
                if (snapState.NavRoute.Count > 0 &&
                    string.Equals(snapState.NavRoute[^1].StarSystem, sys, StringComparison.OrdinalIgnoreCase))
                {
                    bool isEs = string.Equals(cfg.InterfaceLanguage, "es-ES", StringComparison.OrdinalIgnoreCase);
                    notes.Add(isEs ? "Destino final de ruta alcanzado" : "Final route destination reached");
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

        int cooldown = Math.Clamp(cfg.AiDynamicEventCooldownSeconds, 10, 600);
        long nowUtcTicks = DateTimeOffset.UtcNow.UtcTicks;
        long lastDynTicks = Volatile.Read(ref _lastDynamicEventUtcTicks);
        if (lastDynTicks > 0 && TimeSpan.FromTicks(nowUtcTicks - lastDynTicks).TotalSeconds < cooldown)
            return;

        var dynPrivacy = StreamerPrivacy?.GetSettingsSnapshot();
        bool dynHideLoc = dynPrivacy is { } dp1 && StreamerPrivacyService.ShouldRedact(dp1, "desktop") && dp1.HideLocation;
        bool dynHideCredits = dynPrivacy is { } dp2 && StreamerPrivacyService.ShouldRedact(dp2, "desktop") && dp2.HideCredits;
        string? eventCue = BuildDynamicEventCue(gameEvent, GetEffectiveStateForCopilot(), dynHideLoc, dynHideCredits);
        if (string.IsNullOrWhiteSpace(eventCue))
            return;

        if (_askLock.CurrentCount == 0 || Interlocked.Exchange(ref _dynamicEventBusy, 1) != 0)
            return;

        Volatile.Write(ref _lastDynamicEventUtcTicks, nowUtcTicks);
        _ = Task.Run(async () =>
        {
            try
            {
                string prompt = $"Evento táctico recién ocurrido: {eventCue}. Da un comentario breve de copiloto (1 o 2 frases máximo, tono natural de cabina).";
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
            }
        });
    }

    /// <summary>
    /// Handles zero-token tactical announcements directly from Journal events without calling any LLM.
    /// Covers High-G approach warnings, valuable FSS signals (HGE/Thargoid/Guardian/Megaship),
    /// high-yield mining prospecting, and incoming player/pirate radio chatter.
    /// </summary>
    private void TryHandleZeroTokenTacticalEvent(AppConfig cfg, GameJournalEvent gameEvent)
    {
        var data = gameEvent.Data;
        bool hasDataObject = data.ValueKind == JsonValueKind.Object;
        var ops = OperationsTranslations.ForLanguage(cfg.InterfaceLanguage);
        string? announcement = null;
        string? speechDspOverride = null;

        switch (gameEvent.EventType)
        {
            case "ApproachSettlement" when cfg.AiApproachBriefing:
                {
                    string name = GetStr(data, "Name_Localised") ?? GetStr(data, "Name") ?? "";
                    announcement = BuildApproachBriefing(cfg, ops, name);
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
                        announcement = BuildApproachBriefing(cfg, ops, body);
                    }
                    break;
                }

            case "Undocked":
                {
                    var st = _fileWatcher.State;
                    if (st.HasLimpetController && st.LimpetCount == 0)
                    {
                        bool isEs = string.Equals(cfg.InterfaceLanguage, "es-ES", StringComparison.OrdinalIgnoreCase);
                        announcement = isEs
                            ? "Atención comandante: llevas controlador de drones pero cero drones en bodega."
                            : "Commander reminder: you have a limpet controller fitted, but zero limpets in cargo.";
                    }
                    break;
                }

            case "Interdicted":
                {
                    bool isPlayer = hasDataObject && data.TryGetProperty("IsPlayer", out var ip) && ip.ValueKind == JsonValueKind.True;
                    string interdictor = GetStr(data, "Interdictor") ?? "";
                    if (isPlayer && !string.IsNullOrWhiteSpace(interdictor) &&
                        StreamerPrivacy?.GetSettingsSnapshot() is { } interdictPs &&
                        StreamerPrivacyService.ShouldRedact(interdictPs, "desktop") &&
                        interdictPs.HideTargetsAndCmdr)
                    {
                        interdictor = StreamerPrivacyService.RedactedTag;
                    }
                    string faction = GetStr(data, "Faction") ?? "";
                    bool isEs = string.Equals(cfg.InterfaceLanguage, "es-ES", StringComparison.OrdinalIgnoreCase);
                    string who = !string.IsNullOrWhiteSpace(interdictor)
                        ? (isPlayer ? $"CMDR {interdictor}" : interdictor)
                        : (!string.IsNullOrWhiteSpace(faction) ? faction : (isEs ? "hostil desconocido" : "unknown hostile"));
                    announcement = isEs
                        ? $"Alerta de interdicción: {(isPlayer ? "comandante humano " : "")}{who}."
                        : $"Interdiction alert: {(isPlayer ? "human commander " : "")}{who}.";
                    break;
                }

            case "Docked":
                {
                    var st = GetEffectiveStateForCopilot();
                    var pSnap = StreamerPrivacy?.GetSettingsSnapshot();
                    bool hideLoc = pSnap is { } p1 && StreamerPrivacyService.ShouldRedact(p1, "desktop") && p1.HideLocation;
                    bool hideCredits = pSnap is { } p2 && StreamerPrivacyService.ShouldRedact(p2, "desktop") && p2.HideCredits;
                    var cult = LanguageCatalog.GetCulture(cfg.InterfaceLanguage);
                    string station = hideLoc ? StreamerPrivacyService.RedactedTag : (GetStr(data, "StationName") ?? st.StationName);
                    bool isEs = string.Equals(cfg.InterfaceLanguage, "es-ES", StringComparison.OrdinalIgnoreCase);
                    var reminders = new List<string>();
                    int missionsHere = _fileWatcher.State.ActiveMissions.Count(m =>
                        string.Equals(m.DestinationSystem, _fileWatcher.State.CurrentSystem, StringComparison.OrdinalIgnoreCase));
                    if (missionsHere > 0)
                        reminders.Add(isEs ? $"{missionsHere} misión{(missionsHere == 1 ? "" : "es")} en este sistema" : $"{missionsHere} mission{(missionsHere == 1 ? "" : "s")} in this system");
                    if (!hideCredits)
                    {
                        long unsold = st.UnsoldCartographyCredits + st.UnsoldExobiologyCredits;
                        if (unsold >= 2_000_000)
                            reminders.Add(isEs ? $"{unsold.ToString("N0", cult)} créditos en datos sin vender" : $"{unsold.ToString("N0", cult)} credits in unsold exploration data");
                        if (st.CombatSession.PendingCredits >= 500_000)
                            reminders.Add(isEs ? $"{st.CombatSession.PendingCredits.ToString("N0", cult)} créditos en recompensas" : $"{st.CombatSession.PendingCredits.ToString("N0", cult)} credits in bounties");
                    }
                    if (reminders.Count > 0)
                        announcement = isEs
                            ? $"Atracado en {station}. Recordatorio: {string.Join(", ", reminders)}."
                            : $"Docked at {station}. Reminder: {string.Join(", ", reminders)}.";
                    break;
                }

            case "FSSAllBodiesFound":
                {
                    var st = _fileWatcher.State;
                    var pSnap = StreamerPrivacy?.GetSettingsSnapshot();
                    bool hideLoc = pSnap is { } p1 && StreamerPrivacyService.ShouldRedact(p1, "desktop") && p1.HideLocation;
                    bool hideCredits = pSnap is { } p2 && StreamerPrivacyService.ShouldRedact(p2, "desktop") && p2.HideCredits;
                    var cult = LanguageCatalog.GetCulture(cfg.InterfaceLanguage);
                    int bodyCount = GetInt(data, "Count") ?? st.ExplorationBodies.Count;
                    var valuable = hideLoc
                        ? new List<string>()
                        : st.ExplorationBodies
                            .Where(static b => b.WasMapped != true && ((b.EstimatedCredits ?? 0) >= 500_000 || b.IsVirginBioLandable))
                            .OrderByDescending(static b => b.EstimatedCredits ?? 0)
                            .Take(3)
                            .Select(static b => b.BodyName)
                            .ToList();
                    long totalEst = st.ExplorationBodies.Sum(static b => b.EstimatedCredits ?? 0);
                    if (valuable.Count > 0 || totalEst >= 1_000_000)
                    {
                        bool isEs = string.Equals(cfg.InterfaceLanguage, "es-ES", StringComparison.OrdinalIgnoreCase);
                        string valList = valuable.Count > 0
                            ? (isEs ? $" Destacados para mapear: {string.Join(", ", valuable)}." : $" Worth mapping: {string.Join(", ", valuable)}.")
                            : "";
                        announcement = hideCredits
                            ? (isEs ? $"Escaneo completo de {bodyCount} cuerpos.{valList}" : $"Full system scan complete: {bodyCount} bodies.{valList}")
                            : (isEs
                                ? $"Escaneo completo de {bodyCount} cuerpos. Valor estimado: {totalEst.ToString("N0", cult)} créditos.{valList}"
                                : $"Full system scan complete: {bodyCount} bodies, estimated {totalEst.ToString("N0", cult)} credits.{valList}");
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
                                bioCount += GetInt(sig, "Count") ?? 0;
                            }
                        }
                        if (bioCount > 0)
                        {
                            string dedupeKey = $"BIO|{bodyName}";
                            bool isNew;
                            lock (_announcedSignalsInSystem)
                                isNew = _announcedSignalsInSystem.Add(dedupeKey);
                            if (isNew)
                            {
                                bool hideLoc = StreamerPrivacy?.GetSettingsSnapshot() is { } ps &&
                                    StreamerPrivacyService.ShouldRedact(ps, "desktop") && ps.HideLocation;
                                string dispBody = hideLoc ? StreamerPrivacyService.RedactedTag : bodyName;
                                bool isEs = string.Equals(cfg.InterfaceLanguage, "es-ES", StringComparison.OrdinalIgnoreCase);
                                announcement = isEs
                                    ? $"Escaneo superficial en {dispBody}: {bioCount} señal{(bioCount == 1 ? "" : "es")} biológica{(bioCount == 1 ? "" : "s")} detectada{(bioCount == 1 ? "" : "s")}."
                                    : $"Surface scan on {dispBody}: {bioCount} biological signal{(bioCount == 1 ? "" : "s")} detected.";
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
                            gravityG = gMs2 / 9.80665;
                    }
                    gravityG ??= _fileWatcher.State.ApproachBodyGravityG ?? _fileWatcher.State.Gravity;

                    double highGThreshold = Math.Clamp(cfg.HighGravityThresholdG, 0.5, 5.0);
                    if (gravityG is double gVal && double.IsFinite(gVal) && gVal >= highGThreshold)
                    {
                        bool hideLoc = StreamerPrivacy?.GetSettingsSnapshot() is { } ps &&
                            StreamerPrivacyService.ShouldRedact(ps, "desktop") && ps.HideLocation;
                        string dispBody = hideLoc ? StreamerPrivacyService.RedactedTag : bodyName;
                        announcement = string.Format(ops["covasHighGravity"], dispBody, gVal.ToString("0.00", LanguageCatalog.GetCulture(cfg.InterfaceLanguage)));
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
                        lock (_announcedSignalsInSystem)
                            isNew = _announcedSignalsInSystem.Add(dedupeKey);
                        if (isNew)
                        {
                            bool hideLoc = StreamerPrivacy?.GetSettingsSnapshot() is { } ps &&
                                StreamerPrivacyService.ShouldRedact(ps, "desktop") && ps.HideLocation;
                            string dispSys = hideLoc ? StreamerPrivacyService.RedactedTag : rawSys;
                            announcement = string.Format(ops["covasSignalInSystem"], category, dispSys);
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

                    var eval = MiningProspectorEvaluator.Evaluate(data, cfg);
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
                        bool hideCmdr = StreamerPrivacy?.GetSettingsSnapshot() is { } ps &&
                            StreamerPrivacyService.ShouldRedact(ps, "desktop") && ps.HideTargetsAndCmdr;
                        string dispFrom = hideCmdr ? StreamerPrivacyService.RedactedTag : from;
                        announcement = string.Format(ops["covasRadioPlayer"], channel, dispFrom, AiTextUtilities.Truncate(msgLoc, 140));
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

        RecordZeroTokenResponse();
        InvokeSafe(CopilotMessageAdded, "COVAS (Táctico)", RedactForDisplayIfPrivacyActive(announcement), nameof(CopilotMessageAdded));
        if (cfg.AiSpeakReplies)
            _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(RedactForTtsBeforeNormalize(announcement), cfg.InterfaceLanguage), dspModeOverride: speechDspOverride);
    }

    private string? BuildApproachBriefing(AppConfig cfg, IReadOnlyDictionary<string, string> ops, string locationName)
    {
        if (string.IsNullOrWhiteSpace(locationName))
            return null;

        long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        string key = $"{_fileWatcher.State.CurrentSystem}|{locationName}".Trim();
        lock (_announcedSignalsInSystem)
        {
            if (_lastApproachBriefingsUtc.TryGetValue(key, out long prevTicks) &&
                TimeSpan.FromTicks(nowTicks - prevTicks).TotalSeconds < 180)
            {
                return null;
            }
            if (_lastApproachBriefingsUtc.Count > 40)
                _lastApproachBriefingsUtc.Clear();
            _lastApproachBriefingsUtc[key] = nowTicks;
        }

        var st = _fileWatcher.State;
        var pSnap = StreamerPrivacy?.GetSettingsSnapshot();
        bool hideLoc = pSnap is { } p1 && StreamerPrivacyService.ShouldRedact(p1, "desktop") && p1.HideLocation;
        bool hideCredits = pSnap is { } p2 && StreamerPrivacyService.ShouldRedact(p2, "desktop") && p2.HideCredits;
        var cult = LanguageCatalog.GetCulture(cfg.InterfaceLanguage);
        string dispLocation = hideLoc ? StreamerPrivacyService.RedactedTag : locationName;
        var notes = new List<string>();

        int missionsHere = st.ActiveMissions.Count(m =>
            string.Equals(m.DestinationStation, locationName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(m.DestinationSystem, st.CurrentSystem, StringComparison.OrdinalIgnoreCase));
        if (missionsHere > 0)
            notes.Add(string.Format(ops["covasApproachMissions"], missionsHere));

        int illegalCargo = st.CargoInventory.Where(c => c.Stolen > 0).Sum(c => c.Stolen);
        bool isWanted = st.LegalState.Contains("Wanted", StringComparison.OrdinalIgnoreCase) ||
                        st.LegalState.Contains("Hostile", StringComparison.OrdinalIgnoreCase) ||
                        st.LegalState.Contains("Buscado", StringComparison.OrdinalIgnoreCase);
        if (illegalCargo > 0 || isWanted)
            notes.Add(ops["covasApproachWantedOrIllegal"]);

        if (!hideCredits)
        {
            long unsold = st.UnsoldCartographyCredits + st.UnsoldExobiologyCredits;
            if (unsold >= 2_000_000)
                notes.Add(string.Format(ops["covasApproachUnsoldData"], unsold.ToString("N0", cult)));
        }

        if (!hideLoc)
        {
            string controllingFaction = st.SystemFactions.FirstOrDefault()?.Name ?? "";
            if (notes.Count == 0 && !string.IsNullOrWhiteSpace(controllingFaction))
            {
                string sec = string.IsNullOrWhiteSpace(st.SecurityLevel) || st.SecurityLevel == "---" ? "—" : st.SecurityLevel;
                notes.Add($"{controllingFaction} ({sec})");
            }
        }

        return notes.Count == 0
            ? string.Format(ops["covasApproachSimple"], dispLocation)
            : string.Format(ops["covasApproachFull"], dispLocation, string.Join(" · ", notes));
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

    internal static string? BuildDynamicEventCue(GameJournalEvent gameEvent, ShipState? shipState = null, bool hideLocation = false, bool hideCredits = false)
    {
        var data = gameEvent.Data;
        bool hasDataObject = data.ValueKind == JsonValueKind.Object;

        switch (gameEvent.EventType)
        {
            case "StartJump":
                string? starClass = GetStr(data, "StarClass");
                string jumpTargetLabel = hideLocation ? "el sistema destino" : (GetStr(data, "StarSystem") ?? "sistema");
                if (EliteFileWatcherService.IsHazardousStarClass(starClass))
                    return $"Saltando a {jumpTargetLabel} con estrella peligrosa clase {starClass}.";
                if (!string.IsNullOrWhiteSpace(starClass) &&
                    !EliteFileWatcherService.IsScoopableStarClass(starClass) &&
                    shipState is { HasFuelTelemetry: true } &&
                    double.IsFinite(shipState.FuelMax) && shipState.FuelMax > 0 &&
                    double.IsFinite(shipState.FuelMain) &&
                    (shipState.FuelMain / shipState.FuelMax) < 0.30)
                {
                    int fuelPct = (int)Math.Round(Math.Clamp(shipState.FuelMain / shipState.FuelMax * 100.0, 0, 100));
                    return $"Saltando a {jumpTargetLabel} con estrella no repostable clase {starClass} y combustible bajo ({fuelPct}%).";
                }
                return null;

            case "Scan":
                string? pClass = GetStr(data, "PlanetClass") ?? "";
                if (pClass.Contains("Earthlike", StringComparison.OrdinalIgnoreCase) ||
                    pClass.Contains("Water world", StringComparison.OrdinalIgnoreCase) ||
                    pClass.Contains("Ammonia world", StringComparison.OrdinalIgnoreCase))
                {
                    string bodyLabel = hideLocation ? "un planeta" : (GetStr(data, "BodyName") ?? "planeta");
                    return $"Descubrimiento valioso escaneado: {bodyLabel} ({pClass}).";
                }
                return null;

            case "ShipTargeted":
                if (hasDataObject &&
                    data.TryGetProperty("TargetLocked", out var tl) && tl.ValueKind == JsonValueKind.True &&
                    string.Equals(GetStr(data, "LegalStatus"), "Wanted", StringComparison.OrdinalIgnoreCase) &&
                    data.TryGetProperty("Bounty", out var bp) && bp.ValueKind == JsonValueKind.Number &&
                    bp.TryGetInt64(out long bounty) && bounty >= 250_000)
                {
                    string shipLabel = GetStr(data, "Ship_Localised") ?? GetStr(data, "Ship") ?? "nave";
                    return hideCredits
                        ? $"Objetivo buscado fijado: {shipLabel} con recompensa elevada."
                        : $"Objetivo buscado fijado: {shipLabel} con recompensa de {bounty} créditos.";
                }
                return null;

            case "ScanOrganic":
                if (string.Equals(GetStr(data, "ScanType"), "Analyse", StringComparison.OrdinalIgnoreCase))
                    return $"Muestra exobiológica completada: {GetStr(data, "Species_Localised") ?? GetStr(data, "Species") ?? "especie orgánica"}.";
                return null;

            case "CockpitBreached":
                return "¡Emergencia! Cabina comprometida, soporte vital activo.";

            case "UnderAttack":
                return "La nave está recibiendo fuego hostil.";

            default:
                return null;
        }
    }

    public void ClearHistory()
    {
        lock (_historyLock)
            _history.Clear();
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
            return (false, "Copiloto IA cerrado.");
        var cfg = _configService.Current;
        if (!cfg.EnableAiCopilot)
            return (false, "Copiloto IA desactivado.");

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

    public Task<(bool Success, List<string> Models, string Message)> FetchAvailableModelsAsync(
        string provider,
        string endpoint,
        string apiKey) =>
        _providerClient.FetchAvailableModelsAsync(provider, endpoint, apiKey);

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

    private void RecordDialogueTurn(string userText, string assistantProse)
    {
        string cleanUser = TrimHistoryEntry(userText);
        string cleanAssistant = TrimHistoryEntry(assistantProse);
        if (string.IsNullOrEmpty(cleanUser) && string.IsNullOrEmpty(cleanAssistant))
            return;

        lock (_historyLock)
        {
            _history.Add(("user", cleanUser));
            _history.Add(("assistant", cleanAssistant));
            if (_history.Count > 12)
                _history.RemoveRange(0, _history.Count - 12);
        }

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
        bool isHandsFree = false) =>
        AskInternalAsync(userPrompt, speakOverride, streamToUi, cancelPrevious, isHandsFree, allowActions: true, recordHistory: true);

    private async Task<(bool Success, string Reply)> AskInternalAsync(
        string userPrompt,
        bool speakOverride,
        bool streamToUi,
        bool cancelPrevious,
        bool isHandsFree,
        bool allowActions,
        bool recordHistory)
    {
        if (_disposed)
            return (false, "");

        var cfg = _configService.Current;
        if (!cfg.EnableAiCopilot)
            return (false, "Activa el Copiloto IA en AJUSTES -> Servidor Web -> Copiloto IA.");
        if (string.IsNullOrWhiteSpace(userPrompt))
            return (false, "");

        string originalPrompt = userPrompt.Trim();
        string normalizedInput = originalPrompt.Length <= 140
            ? AiTextUtilities.NormalizeVoiceMatchText(originalPrompt, cfg.AiWakeWord)
            : "";

        if (allowActions && !string.IsNullOrEmpty(normalizedInput))
        {
            // 00. Instant zero-LLM voice/text confirmation or dismissal of pending COVAS config proposals (0 ms, 0 tokens)
            var (proposalHandled, proposalReply) = _proposalManager.TryHandlePendingProposalVoiceCommand(cfg, originalPrompt, allowShortYesNo: true, speakOverride: speakOverride);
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
        var ct = reqScope.Token;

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
                if (AiTextUtilities.IsRepeatVoiceCommand(originalPrompt, cfg.AiWakeWord))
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
                if (SpecializedVision is not null && AiTextUtilities.IsMissionBoardVisionPrompt(originalPrompt, cfg.AiWakeWord))
                {
                    var (okScan, summary, _) = await SpecializedVision.ScanMissionBoardAsync(speakSummary: speakOverride, ct: ct).ConfigureAwait(false);
                    return (okScan, RedactForDisplayIfPrivacyActive(summary));
                }
                if (SpecializedVision is not null && AiTextUtilities.IsPioneerVisionPrompt(originalPrompt, cfg.AiWakeWord))
                {
                    var (okShop, summary, _) = await SpecializedVision.ScanPioneerOrBartenderAsync(speakSummary: speakOverride, ct: ct).ConfigureAwait(false);
                    return (okShop, RedactForDisplayIfPrivacyActive(summary));
                }

                // 0c. Voice/text screen vision trigger ("mira mi pantalla" / "look at my screen")
                if (AiTextUtilities.IsScreenVisionPrompt(originalPrompt, cfg.AiWakeWord))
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
            string systemPrompt = _promptBuilder.BuildSystemPrompt(cfg, GetEffectiveStateForCopilot(), effectivePrompt, allowActions);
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

            rawReply = reply;
            // 2-step ReAct query loop: if COVAS requested live lookups via [[QUERY:...]], execute them and ask for the final reasoned answer
            if (AiTextUtilities.QueryCaptureRegex().IsMatch(rawReply))
            {
                streamSpeaker = new SentenceStreamSpeaker(
                    _speechService,
                    cfg.InterfaceLanguage,
                    speakEnabled: speakOverride && cfg.AiSpeakReplies,
                    onTextChunk: streamToUi ? chunk => InvokeSafe(CopilotStreamChunk, RedactForDisplayIfPrivacyActive(chunk), nameof(CopilotStreamChunk)) : null,
                    speechSanitizer: RedactForTtsBeforeNormalize);
                rawReply = await _queryExecutor.ResolveQueriesAndFollowUpAsync(cfg, systemPrompt, messages, rawReply, streamSpeaker, ct, maxTokens).ConfigureAwait(false);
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
        }

        // Release _askLock before executing embedded actions so re-entrant actions (e.g. LOGBOOK_GENERATE) never self-deadlock.
        try
        {
            var (cleanProse, displayReply, actionSpoke) = await ProcessEmbeddedActionsAsync(cfg, rawReply, isHandsFree: isHandsFree, allowActions: allowActions, ct: ct).ConfigureAwait(false);
            string spokenProse = cleanProse;
            string safeProse = RedactForDisplayIfPrivacyActive(cleanProse);
            string safeDisplay = RedactForDisplayIfPrivacyActive(displayReply);
            if (!string.IsNullOrWhiteSpace(safeProse))
                Volatile.Write(ref _lastSpokenReply, safeProse);
            if (recordHistory)
                RecordDialogueTurn(RedactForDisplayIfPrivacyActive(originalPrompt), safeProse);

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
    public async Task<(bool Success, string Reply)> RunPreFlightCheckAsync(bool streamToUi = true)
    {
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
            .Where(g => s.CargoInventory.Where(c => EliteFileWatcherService.CommodityMatches(c.Name, c.DisplayName, g.Key)).Sum(static c => c.Count) < g.Sum(static m => m.Count!.Value))
            .Select(static g => g.Key)
            .ToList();
        if (missingCargo.Count > 0)
            issues.Add($"Falta carga de misión en bodega: {string.Join(", ", missingCargo)}");

        string prompt = issues.Count == 0
            ? $"Realiza un chequeo pre-vuelo en 2 frases: todos los sistemas nominales ({string.Join(", ", okNotes)}). Da autorización de despegue."
            : $"Realiza un chequeo pre-vuelo en 2 frases alertando de estos avisos antes de despegar: {string.Join("; ", issues)}.";

        return await AskAsync(prompt, streamToUi: streamToUi);
    }

    public async Task<(bool Success, string Reply)> SummarizeGalnetAsync(bool streamToUi = true)
    {
        var cfg = _configService.Current;
        if (!cfg.EnableAiCopilot)
            return (false, "Activa el Copiloto IA en AJUSTES.");

        var articles = _galnetService.Articles;
        if (articles.Count == 0)
        {
            await _galnetService.RefreshAsync(cfg.InterfaceLanguage);
            articles = _galnetService.Articles;
        }
        if (articles.Count == 0)
            return (false, "No hay noticias de GalNet disponibles en este momento.");

        var sb = new StringBuilder();
        sb.AppendLine("Resume de forma breve y clara en 4 o 5 viñetas (estilo boletín de a bordo COVAS) estas últimas noticias de GalNet:");
        foreach (var a in articles.Take(6))
        {
            string excerpt = AiTextUtilities.Truncate(a.Body, 360);
            sb.AppendLine($"- [{a.DateDisplay}] {a.Title}: {excerpt}");
        }

        return await AskAsync(sb.ToString(), streamToUi: streamToUi);
    }

    public async Task<(bool Success, string Reply)> SummarizeSessionAsync(bool streamToUi = true)
    {
        var cfg = _configService.Current;
        if (!cfg.EnableAiCopilot)
            return (false, "Activa el Copiloto IA en AJUSTES.");

        return await AskAsync(
            "Redacta una entrada breve de Cuaderno de Bitácora (máximo 1 párrafo, estilo diario de comandante) resumiendo mi sesión actual con los datos de telemetría disponibles.",
            streamToUi: streamToUi);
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
            var nullSpeaker = new SentenceStreamSpeaker(_speechService, cfg.InterfaceLanguage, speakEnabled: false, onTextChunk: null);
            var (ok, rawReply) = await _providerClient.SendTextRequestAsync(cfg, systemPrompt, messages, thinkingBudget: 0, nullSpeaker, effectiveCt).ConfigureAwait(false);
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
        }
    }

    /// <summary>
    /// Clears any active wake-word follow-up grace window so the next hands-free utterance requires the wake word immediately.
    /// </summary>
    public void ClearWakeWordFollowUpWindow() => Volatile.Write(ref _wakeWordFollowUpUntilUtcTicks, 0);

    public async Task<(bool Success, string Transcript, string Reply)> AskWithAudioWavAsync(byte[] wavBytes, bool isHandsFree = false)
    {
        if (_disposed)
            return (false, "", "");

        var cfg = _configService.Current;
        if (!cfg.EnableAiCopilot)
            return (false, "", "Activa el Copiloto IA en AJUSTES.");
        if (wavBytes is null || wavBytes.Length <= 44)
            return (false, "", "No se detectó audio del micrófono.");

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
            try
            {
                using (var sttScope = CreateRequestScope(cancelPrevious: !isHandsFree))
                {
                    (wOk, wTranscript) = await OfflineWhisperStt.TranscribeWavAsync(
                        wavBytes, cfg.InterfaceLanguage, cfg.WhisperModelId, wakeWord, sttScope.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return (false, "", "");
            }
            if (!wOk)
                return isHandsFree ? (true, "", "") : (false, "", string.IsNullOrWhiteSpace(wTranscript) ? "No se pudo transcribir el audio con Whisper." : wTranscript);
            if (string.IsNullOrWhiteSpace(wTranscript))
                return isHandsFree ? (true, "", "") : (false, "", "No se detectó voz en el audio.");
            if (AiTextUtilities.IsSilenceVoiceCommand(wTranscript, wakeWord))
            {
                Volatile.Write(ref _wakeWordFollowUpUntilUtcTicks, 0);
                CancelAllActiveRequests();
                _speechService.StopSpeaking();
                return (true, "🔇", "");
            }
            if (requireWake && !AiTextUtilities.ContainsWakeWord(wTranscript, wakeWord))
            {
                bool explicitProposalCmd = _proposalManager.GetPendingConfigProposals().Count > 0 &&
                    AiConfigProposalManager.ClassifyPendingProposalVoiceCommand(wTranscript, wakeWord, allowShortYesNo: false) != ProposalVoiceAction.None;
                if (!explicitProposalCmd)
                    return (true, "", "");
            }
            string safeWTranscript = RedactForDisplayIfPrivacyActive(wTranscript);
            InvokeSafe(VoiceTranscriptReady, safeWTranscript, nameof(VoiceTranscriptReady));
            var (wChatOk, wChatReply) = await AskAsync(
                wTranscript,
                speakOverride: true,
                streamToUi: true,
                cancelPrevious: !isHandsFree,
                isHandsFree: isHandsFree).ConfigureAwait(false);
            if (wChatOk && isHandsFree && cfg.AiRequireWakeWord && cfg.AiWakeWordFollowUpEnabled)
                Volatile.Write(ref _wakeWordFollowUpUntilUtcTicks, DateTimeOffset.UtcNow.AddSeconds(followUpSeconds).UtcTicks);
            return (wChatOk, safeWTranscript, wChatReply);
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
            var ct = reqScope.Token;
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
                string systemPrompt = _promptBuilder.BuildSystemPrompt(cfg, GetEffectiveStateForCopilot(), userPrompt: null);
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

                reply = rawAudioReply;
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
                            speechSanitizer: RedactForTtsBeforeNormalize);
                        var queryBase = new List<(string, string)>(recentHistory) { ("user", "[Comando de voz del comandante]") };
                        reply = await _queryExecutor.ResolveQueriesAndFollowUpAsync(
                            cfg,
                            systemPrompt,
                            queryBase,
                            reply,
                            streamSpeaker,
                            ct,
                            audioMaxTokens).ConfigureAwait(false);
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
                var (cleanProse, displayReply, actionSpoke) = await ProcessEmbeddedActionsAsync(cfg, reply, isHandsFree: isHandsFree, allowActions: true, ct: ct).ConfigureAwait(false);
                string spokenProse = cleanProse;
                string safeProse = RedactForDisplayIfPrivacyActive(cleanProse);
                string safeDisplay = RedactForDisplayIfPrivacyActive(displayReply);
                if (!string.IsNullOrWhiteSpace(safeProse))
                    Volatile.Write(ref _lastSpokenReply, safeProse);
                RecordDialogueTurn("[Comando de voz]", safeProse);

                if (isHandsFree && cfg.AiRequireWakeWord && cfg.AiWakeWordFollowUpEnabled)
                    Volatile.Write(ref _wakeWordFollowUpUntilUtcTicks, DateTimeOffset.UtcNow.AddSeconds(followUpSeconds).UtcTicks);
                if (cfg.AiSpeakReplies && !actionSpoke && !string.IsNullOrWhiteSpace(spokenProse) && !spokeAnySentence)
                    _speechService.SpeakCustomText(AiTextUtilities.NormalizeTextForSpeech(RedactForTtsBeforeNormalize(spokenProse), cfg.InterfaceLanguage));
                return (true, "🎤 [Comando de voz]", safeDisplay);
            }
            catch (OperationCanceledException)
            {
                return (false, "", "");
            }
        }

        // 2. OpenAI / Groq (Whisper) or Local Ollama (Windows Speech)
        bool tOk;
        string transcript;
        try
        {
            using var sttScope = CreateRequestScope(cancelPrevious: !isHandsFree);
            var sttCt = sttScope.Token;
            (tOk, transcript) = string.Equals(cfg.AiActiveProvider?.Trim(), "openai", StringComparison.OrdinalIgnoreCase)
                ? await _providerClient.TranscribeWithWhisperAsync(cfg, wavBytes, sttCt).ConfigureAwait(false)
                : await Task.Run(() => _providerClient.TranscribeWithWindowsSpeech(wavBytes, cfg.InterfaceLanguage, cfg, sttCt), sttCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (false, "", "");
        }

        if (!tOk || string.IsNullOrWhiteSpace(transcript))
            return isHandsFree ? (true, "", "") : (false, "", string.IsNullOrWhiteSpace(transcript) ? "No se pudo transcribir el audio." : transcript);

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
            isHandsFree: isHandsFree).ConfigureAwait(false);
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
        if (_disposed)
            return (false, "");

        var cfg = _configService.Current;
        if (!cfg.EnableAiCopilot)
            return (false, "Activa el Copiloto IA en AJUSTES.");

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
            return (false, "No se pudo capturar la pantalla.");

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
            string systemPrompt = _promptBuilder.BuildSystemPrompt(cfg, GetEffectiveStateForCopilot(), prompt);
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

            rawReply = reply;
            if (AiTextUtilities.QueryCaptureRegex().IsMatch(rawReply))
            {
                streamSpeaker = new SentenceStreamSpeaker(
                    _speechService,
                    cfg.InterfaceLanguage,
                    speakEnabled: speakOverride && cfg.AiSpeakReplies,
                    onTextChunk: streamToUi ? chunk => InvokeSafe(CopilotStreamChunk, RedactForDisplayIfPrivacyActive(chunk), nameof(CopilotStreamChunk)) : null,
                    speechSanitizer: RedactForTtsBeforeNormalize);
                var queryBase = new List<(string, string)> { ("user", prompt) };
                rawReply = await _queryExecutor.ResolveQueriesAndFollowUpAsync(cfg, systemPrompt, queryBase, rawReply, streamSpeaker, ct, visionMaxTokens).ConfigureAwait(false);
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
        }

        // Release _askLock before embedded actions so re-entrant actions never self-deadlock.
        try
        {
            var (cleanProse, displayReply, actionSpoke) = await ProcessEmbeddedActionsAsync(cfg, rawReply, isHandsFree: isHandsFree, allowActions: true, ct: ct).ConfigureAwait(false);
            string spokenProse = cleanProse;
            string safeProse = RedactForDisplayIfPrivacyActive(cleanProse);
            string safeDisplay = RedactForDisplayIfPrivacyActive(displayReply);
            if (!string.IsNullOrWhiteSpace(safeProse))
                Volatile.Write(ref _lastSpokenReply, safeProse);
            RecordDialogueTurn(RedactForDisplayIfPrivacyActive($"[👁 Pantalla] {prompt}"), safeProse);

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
        var cfg = _configService.Current;
        if (!cfg.EnableAiCopilot || _disposed)
            return (false, "AI Copilot is disabled in Settings.");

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
            return (false, "Could not capture screen.");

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
            var silentSpeaker = new SentenceStreamSpeaker(_speechService, cfg.InterfaceLanguage, speakEnabled: false);
            RecordLlmTurn();
            var (ok, rawReply) = await _providerClient
                .SendVisionRequestAsync(cfg, systemPrompt, userPrompt, jpeg, silentSpeaker, ct, maxTokensOverride)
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
