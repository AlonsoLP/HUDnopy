// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/ApplicationServices.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Dependency composition root wiring all HUDnopy background services.
// -----------------------------------------------------------------------------

using System;
using System.Threading;
using HUDnopy.Services.Integrations;

namespace HUDnopy.Services;

/// <summary>
/// Dependency composition root wiring all HUDnopy background services.
/// </summary>
public sealed class ApplicationServices : IDisposable
{
    private int _disposed;
    private readonly Action<bool>? _onSpeakingStateChanged;
    private readonly Action<Models.ShipState>? _onRadioAutoContextStateUpdated;
    private readonly Action? _onGalnetArticlesUpdated;
    private readonly Action<string, string>? _onPluginAlertRaised;
    private readonly Action<HUDnopy.Models.BgsWatchChangeEvent>? _onBgsWatchChange;
    private readonly Action<HUDnopy.Models.OutfittingComparatorSnapshot>? _onOutfittingMatches;
    private readonly Action<HUDnopy.Models.RebuyAuditSnapshot>? _onRebuyRisk;
    private readonly Action<HUDnopy.Models.CanopyBreachSnapshot>? _onCanopyBreach;
    private readonly Action<string>? _onChecklistUndockWarning;
    private readonly Action<string>? _onPlanetaryVoiceGuidance;
    private readonly Action<double, int>? _onPlanetaryGlideTone;
    private readonly Action<string>? _onRouteFeederVoice;
    private readonly Action<string, string, bool>? _onCarrierAnalyticsAlert;
    private readonly Action<string, string, bool>? _onAxPriorityAlert;
    private readonly Action<string, string, bool>? _onSmugglingTacticalAlert;
    private readonly Action<string>? _onSlfUndockWithoutPilot;
    private readonly Action<string>? _onAfkGuardianPulse;
    private readonly Action<string>? _onPaintRepairedWarning;
    private readonly Action<HUDnopy.Models.CadetMilestoneTip>? _onCadetTipTriggered;
    private readonly Action<HUDnopy.Models.LoreLandmarkRow>? _onNearbyLoreDetected;
    private readonly Action<string, string, bool>? _onActiveCommanderChanged;

    public ConfigService Configuration { get; }
    public StreamerPrivacyService StreamerPrivacy { get; }
    public JournalArchiverService JournalArchiver { get; }
    public BindingsService Bindings { get; } = null!;
    public BindsProfileLauncherService BindsLauncher { get; } = null!;
    public InputSimulatorService InputSimulator { get; } = null!;
    public GameEventHub GameEvents { get; } = null!;
    public EliteFileWatcherService ShipState { get; } = null!;
    public AlertService Alerts { get; } = null!;
    public AlertSoundService AlertSounds { get; } = null!;
    public PiperTtsService PiperTts { get; } = null!;
    public WhisperSttService WhisperStt { get; } = null!;
    public CockpitRadioService CockpitRadio { get; } = null!;
    public AlertSpeechService AlertSpeech { get; } = null!;
    public SpanshSystemDataService SpanshSystemData { get; } = null!;
    public CommunitySyncService CommunitySync { get; } = null!;
    public FrontierCapiService FrontierCapi { get; } = null!;
    public GalaxyStatusService GalaxyStatus { get; } = null!;
    public GalnetService Galnet { get; } = null!;
    public GalpediaService Galpedia { get; } = null!;
    public SpanshFactionsDumpService SpanshFactionsDump { get; } = null!;
    public EliteBgsWatchlistService EliteBgsWatchlist { get; } = null!;
    public ArdentMarketService ArdentMarket { get; } = null!;
    public EdastroCanonnService EdastroCanonn { get; } = null!;
    public DiscordIntegrationService Discord { get; } = null!;
    public RavenColonialService RavenColonial { get; } = null!;
    public MobilePushNotificationService MobilePush { get; } = null!;
    public AiCopilotService AiCopilot { get; } = null!;
    public ScreenshotManagerService ScreenshotManager { get; } = null!;
    public CommanderLogbookService CommanderLogbook { get; } = null!;
    public TacticalEncounterService TacticalEncounters { get; } = null!;
    public SessionLedgerService SessionLedger { get; } = null!;
    public FlightRecorderService FlightRecorder { get; } = null!;
    public DeclarativePluginService DeclarativePlugins { get; } = null!;
    public HapticTelemetryService Haptics { get; } = null!;
    public HardwareTelemetryBridgeService HardwareBridge { get; } = null!;
    public PowerplayTacticalService PowerplayTactical { get; } = null!;
    public WingSyncService WingSync { get; } = null!;
    public OutfittingBuildComparatorService OutfittingComparator { get; } = null!;
    public ShipAutonomyService ShipAutonomy { get; } = null!;
    public ShipIntegrityService ShipIntegrity { get; } = null!;
    public AsteroidRespawnService AsteroidRespawns { get; } = null!;
    public CommsHubService CommsHub { get; } = null!;
    public NotorietyTrackerService NotorietyTracker { get; } = null!;
    public SlfCrewTrackerService SlfCrewTracker { get; } = null!;
    public CombatPostMortemService CombatPostMortem { get; } = null!;
    public BuckyballTimerService BuckyballTimer { get; } = null!;
    public AfkGuardianService AfkGuardian { get; } = null!;
    public CadetTutorService CadetTutor { get; } = null!;
    public CqcTrackerService CqcTracker { get; } = null!;
    public CodexTrackerService CodexTracker { get; } = null!;
    public LoreRadarService LoreRadar { get; } = null!;
    public RebuyAuditService RebuyAudit { get; } = null!;
    public CanopyBreachProtocolService CanopyBreach { get; } = null!;
    public GroundConflictZoneService GroundCz { get; } = null!;
    public FlightChecklistService FlightChecklist { get; } = null!;
    public PlanetaryNavigationAssistService PlanetaryNav { get; } = null!;
    public RouteFeederService RouteFeeder { get; } = null!;
    public CarrierOperationsAnalyticsService CarrierAnalytics { get; } = null!;
    public AntiXenoTacticalService AntiXenoTactical { get; } = null!;
    public SmugglingAndRareGoodsService SmugglingAndRareGoods { get; } = null!;
    public CommanderProfileService CommanderProfiles { get; } = null!;
    public FieldNotesService FieldNotes { get; } = null!;
    public GalnetVoiceReaderService GalnetPlayer { get; } = null!;
    public TelemetrySoundboardService CockpitSoundboard { get; } = null!;
    public HeadTrackingService HeadTracking { get; } = null!;
    public SpecializedVisionService SpecializedVision { get; } = null!;
    public SystemHealthMonitorService SystemHealth { get; } = null!;
    public WebServerService WebServer { get; } = null!;

    public ApplicationServices(
        ConfigService? customConfiguration = null,
        IHudThemeApplier? themeApplier = null,
        IScreenCaptureProvider? screenCaptureProvider = null,
        IScreenshotImageConverter? screenshotConverter = null,
        bool autoStartBackgroundServices = true,
        IDiscoveryCardRenderer? discoveryCardRenderer = null)
    {
        try
        {
            if (customConfiguration is not null)
            {
                if (themeApplier is not null)
                    customConfiguration.ThemeApplier = themeApplier;
                Configuration = customConfiguration;
            }
            else
            {
                Configuration = new ConfigService(themeApplier);
            }
            StreamerPrivacy = new StreamerPrivacyService(Configuration);
            JournalArchiver = new JournalArchiverService(Configuration);
            Bindings = new BindingsService(Configuration);
            BindsLauncher = new BindsProfileLauncherService(Configuration, Bindings);
            InputSimulator = new InputSimulatorService(Bindings, Configuration);
            GameEvents = new GameEventHub();
            ShipState = new EliteFileWatcherService(Configuration, InputSimulator, GameEvents, autoStart: false);
            Alerts = new AlertService(Configuration, ShipState, GameEvents);
            Alerts.StreamerPrivacy = StreamerPrivacy;
            TacticalEncounters = new TacticalEncounterService(GameEvents, ShipState);
            Alerts.TacticalEncounters = TacticalEncounters;
            SessionLedger = new SessionLedgerService(GameEvents);
            FlightRecorder = new FlightRecorderService(ShipState, GameEvents, getLanguage: GetInterfaceLanguage);
            DeclarativePlugins = new DeclarativePluginService(Configuration, ShipState, GameEvents);
            DeclarativePlugins.StreamerPrivacy = StreamerPrivacy;
            _onPluginAlertRaised = (title, msg) => Alerts?.NotifyPluginAlert(title, msg);
            DeclarativePlugins.PluginAlertRaised += _onPluginAlertRaised;
            Haptics = new HapticTelemetryService(Configuration, ShipState, GameEvents);
            HardwareBridge = new HardwareTelemetryBridgeService(Configuration, ShipState);
            HardwareBridge.StreamerPrivacy = StreamerPrivacy;
            HeadTracking = new HeadTrackingService(Configuration, ShipState);
            SystemHealth = new SystemHealthMonitorService(Configuration);
            PowerplayTactical = new PowerplayTacticalService(GameEvents, ShipState, GetInterfaceLanguage);
            WingSync = new WingSyncService(Configuration, ShipState, GameEvents);
            OutfittingComparator = new OutfittingBuildComparatorService(Configuration, ShipState);
            _onOutfittingMatches = snap => Alerts?.NotifyOutfittingMatch(snap);
            OutfittingComparator.MatchesFound += _onOutfittingMatches;
            ShipAutonomy = new ShipAutonomyService(ShipState);
            ShipIntegrity = new ShipIntegrityService(ShipState, GameEvents) { UiLanguage = GetInterfaceLanguage() };
            Alerts.ShipIntegrity = ShipIntegrity;
            AsteroidRespawns = new AsteroidRespawnService(null, () => ShipState.State, GameEvents, GetInterfaceLanguage);
            NotorietyTracker = new NotorietyTrackerService(null, ShipState, GameEvents, GetInterfaceLanguage);
            SlfCrewTracker = new SlfCrewTrackerService(null, ShipState, GameEvents, GetInterfaceLanguage);
            CombatPostMortem = new CombatPostMortemService(null, ShipState, GameEvents, GetInterfaceLanguage);
            BuckyballTimer = new BuckyballTimerService(null, ShipState, GameEvents, GetInterfaceLanguage);
            AfkGuardian = new AfkGuardianService(ShipState, GameEvents, GetInterfaceLanguage);
            CadetTutor = new CadetTutorService(Configuration, ShipState, GameEvents);
            CqcTracker = new CqcTrackerService(null, ShipState, GameEvents, GetInterfaceLanguage);
            CodexTracker = new CodexTrackerService(null, ShipState, GameEvents, GetInterfaceLanguage);
            LoreRadar = new LoreRadarService(null, ShipState, GameEvents, GetInterfaceLanguage);
            RebuyAudit = new RebuyAuditService(Configuration, ShipState, GameEvents);
            _onRebuyRisk = snap => Alerts?.NotifyRebuyRisk(snap);
            RebuyAudit.RiskDetected += _onRebuyRisk;
            AlertSounds = new AlertSoundService(Alerts, Configuration);
            PiperTts = new PiperTtsService { UiLanguage = GetInterfaceLanguage() };
            WhisperStt = new WhisperSttService(getLanguage: GetInterfaceLanguage);
            CockpitRadio = new CockpitRadioService(Configuration);
            AlertSpeech = new AlertSpeechService(Alerts, Configuration, PiperTts);
            AlertSpeech.EffectivePiperVoiceProvider = () => ShipCovasProfileResolver.ResolveActiveProfile(Configuration.Current, ShipState.State).PiperVoiceId;
            AlertSpeech.EffectiveVoiceDspProvider = () => ShipCovasProfileResolver.ResolveActiveProfile(Configuration.Current, ShipState.State).VoiceDspMode;
            AlertSpeech.TextSanitizer = text => StreamerPrivacy.RedactFreeText(text, ShipState.State, "tts");
            _onSlfUndockWithoutPilot = msg =>
            {
                NotifyRedactedPluginAlert("SLF Crew Warning", msg);
                AlertSpeech?.SpeakCustomText(msg);
            };
            SlfCrewTracker.UndockWithoutPilotDetected += _onSlfUndockWithoutPilot;
            _onAfkGuardianPulse = msg =>
            {
                AlertSounds?.PlayInstrumentTone(880, 320);
                NotifyRedactedPluginAlert("AFK GUARDIAN", msg);
                AlertSpeech?.SpeakCustomText($"AFK Guardian alert: {msg}");
            };
            AfkGuardian.AlarmPulseRaised += _onAfkGuardianPulse;
            _onPaintRepairedWarning = msg =>
            {
                NotifyRedactedPluginAlert("Paint Trophy Guard", msg);
                string safeTts = StreamerPrivacy.RedactFreeText(msg, ShipState.State, "tts");
                AlertSpeech?.SpeakCustomText(safeTts);
            };
            ShipIntegrity.PaintRepairedWarningRaised += _onPaintRepairedWarning;
            _onCadetTipTriggered = tip =>
            {
                NotifyRedactedPluginAlert($"Cadet: {tip.Title}", tip.Explanation);
                bool speakTts;
                lock (ConfigService.StateSyncRoot)
                    speakTts = Configuration.Current.CadetTutorSpeakTts;
                if (speakTts)
                    AlertSpeech?.SpeakCustomText($"{tip.Title}. {tip.Explanation}");
            };
            CadetTutor.TipTriggered += _onCadetTipTriggered;
            _onNearbyLoreDetected = hit =>
            {
                if (string.IsNullOrWhiteSpace(hit?.Name))
                    return;
                var privacySettings = StreamerPrivacy?.GetSettingsSnapshot();
                bool hideLoc = privacySettings is { HideLocation: true } ps &&
                               (StreamerPrivacyService.ShouldRedact(ps, "alert") ||
                                StreamerPrivacyService.ShouldRedact(ps, "desktop"));
                string siteName = hideLoc ? StreamerPrivacyService.RedactedTag : hit.Name;
                string sysName = hideLoc ? StreamerPrivacyService.RedactedTag : hit.SystemName;
                string body = hideLoc
                    ? $"{sysName} — Location hidden by Streamer Privacy."
                    : $"{sysName} ({hit.DistanceDisplay}) — {hit.LoreTeaser}";
                Alerts?.NotifyPluginAlert($"Lore Radar: {siteName}", body);
            };
            LoreRadar.NearbyLoreDetected += _onNearbyLoreDetected;
            _onSpeakingStateChanged = isSpeaking => CockpitRadio?.SetDucked(isSpeaking);
            AlertSpeech.SpeakingStateChanged += _onSpeakingStateChanged;
            _onRadioAutoContextStateUpdated = state => CockpitRadio?.EvaluateTelemetryContext(state, DateTimeOffset.UtcNow);
            ShipState.StateUpdated += _onRadioAutoContextStateUpdated;
            InputSimulator.IsGameDetected = () => ShipState.State.IsGameDetected;
            SpanshSystemData = new SpanshSystemDataService(Configuration, ShipState);
            CanopyBreach = new CanopyBreachProtocolService(Configuration, ShipState, GameEvents, SpanshSystemData, ShipAutonomy);
            _onCanopyBreach = snap => Alerts?.NotifyCanopyBreachProtocol(snap);
            CanopyBreach.BreachActivated += _onCanopyBreach;
            GroundCz = new GroundConflictZoneService(ShipState, GameEvents, GetInterfaceLanguage);
            FlightChecklist = new FlightChecklistService(ShipState, GameEvents, getLanguage: GetInterfaceLanguage);
            _onChecklistUndockWarning = msg => NotifyRedactedPluginAlert("Pre-Flight Checklist", msg);
            FlightChecklist.UndockWarningRaised += _onChecklistUndockWarning;
            PlanetaryNav = new PlanetaryNavigationAssistService(Configuration, ShipState);
            _onPlanetaryVoiceGuidance = msg => AlertSpeech?.SpeakCustomText(msg);
            _onPlanetaryGlideTone = (freq, ms) => AlertSounds?.PlayInstrumentTone(freq, ms);
            PlanetaryNav.VoiceGuidanceRequested += _onPlanetaryVoiceGuidance;
            PlanetaryNav.GlideToneRequested += _onPlanetaryGlideTone;
            RouteFeeder = new RouteFeederService(Configuration, ShipState, GameEvents);
            _onRouteFeederVoice = msg => AlertSpeech?.SpeakCustomText(msg);
            RouteFeeder.VoiceAnnouncementRequested += _onRouteFeederVoice;
            CommunitySync = new CommunitySyncService(Configuration, ShipState, GameEvents);
            FrontierCapi = new FrontierCapiService(Configuration, ShipState, GameEvents);
            GalaxyStatus = new GalaxyStatusService(autoStart: autoStartBackgroundServices);
            Galnet = new GalnetService();
            _onGalnetArticlesUpdated = () => Alerts?.NotifyGalnetArticles(Galnet.Articles);
            Galnet.ArticlesUpdated += _onGalnetArticlesUpdated;
            Galpedia = new GalpediaService(isEnabled: () =>
            {
                lock (ConfigService.StateSyncRoot)
                    return Configuration.Current.EnableGalpedia;
            });
            SpanshFactionsDump = new SpanshFactionsDumpService(Configuration);
            EliteBgsWatchlist = new EliteBgsWatchlistService(Configuration, ShipState, SpanshFactionsDump, GalaxyStatus, autoStart: autoStartBackgroundServices);
            _onBgsWatchChange = change => Alerts?.NotifyBgsWatchlistChange(change);
            EliteBgsWatchlist.ChangeDetected += _onBgsWatchChange;
            ArdentMarket = new ArdentMarketService(Configuration, ShipState);
            CarrierAnalytics = new CarrierOperationsAnalyticsService(Configuration, ShipState, GameEvents, ArdentMarket);
            _onCarrierAnalyticsAlert = (title, msg, _) => NotifyRedactedPluginAlert(title, msg);
            CarrierAnalytics.CarrierAlertRaised += _onCarrierAnalyticsAlert;
            AntiXenoTactical = new AntiXenoTacticalService(ShipState, GameEvents, Configuration);
            _onAxPriorityAlert = (title, msg, isCritical) =>
            {
                NotifyRedactedPluginAlert(title, msg);
                if (isCritical)
                    AlertSpeech?.SpeakCustomText(msg);
            };
            AntiXenoTactical.PriorityVoiceAlertRequested += _onAxPriorityAlert;
            SmugglingAndRareGoods = new SmugglingAndRareGoodsService(ShipState, GameEvents, Configuration);
            _onSmugglingTacticalAlert = (title, msg, isCritical) =>
            {
                NotifyRedactedPluginAlert(title, msg);
                bool smugglingAlertsEnabled;
                lock (ConfigService.StateSyncRoot)
                    smugglingAlertsEnabled = Configuration.Current.EnableSmugglingProtocolAlerts;
                if (isCritical || smugglingAlertsEnabled)
                    AlertSpeech?.SpeakCustomText(msg);
            };
            SmugglingAndRareGoods.TacticalAlertRequested += _onSmugglingTacticalAlert;
            CommanderProfiles = new CommanderProfileService(Configuration, ShipState, GameEvents);
            FieldNotes = new FieldNotesService(Configuration, ShipState);
            ICommanderScopedService[] commanderScopedServices =
            [
                SessionLedger,
                FieldNotes,
                SmugglingAndRareGoods,
                FlightChecklist,
                TacticalEncounters,
                ShipIntegrity,
                AsteroidRespawns,
                NotorietyTracker,
                SlfCrewTracker,
                CombatPostMortem,
                BuckyballTimer,
                CadetTutor,
                CqcTracker,
                CodexTracker,
                LoreRadar,
                RouteFeeder
            ];
            if (!string.IsNullOrEmpty(CommanderProfiles.ActiveFid))
            {
                string initialCmdrDir = CommanderProfiles.GetCommanderDirectory(CommanderProfiles.ActiveFid);
                foreach (var svc in commanderScopedServices)
                    svc.SwitchCommanderDirectory(initialCmdrDir, isInitialAdoption: true);
            }
            _onActiveCommanderChanged = (_, cmdrDir, isInitialAdoption) =>
            {
                foreach (var svc in commanderScopedServices)
                    svc.SwitchCommanderDirectory(cmdrDir, isInitialAdoption);
                SpecializedVision?.SwitchCommanderDirectory(cmdrDir, isInitialAdoption);
                CommanderLogbook?.SwitchCommanderDirectory(cmdrDir, isInitialAdoption);
                AiCopilot?.SwitchCommanderDirectory(cmdrDir, isInitialAdoption);
                if (!isInitialAdoption)
                {
                    ScreenshotManager?.ResetForCommanderSwitch();
                    CarrierAnalytics.ResetForCommanderSwitch();
                    CommunitySync.ResetForCommanderSwitch();
                    AntiXenoTactical.ResetSession();
                    GroundCz.ResetSession();
                    PowerplayTactical.ResetForCommanderSwitch();
                    CommsHub?.ResetForCommanderSwitch();
                    WingSync?.ResetForCommanderSwitch();
                    CanopyBreach?.ResetForCommanderSwitch();
                    AfkGuardian?.ResetForCommanderSwitch();
                }
            };
            CommanderProfiles.ActiveCommanderChanged += _onActiveCommanderChanged;
            GalnetPlayer = new GalnetVoiceReaderService(Galnet, AlertSpeech, GetInterfaceLanguage);
            CockpitSoundboard = new TelemetrySoundboardService(Configuration, ShipState, GameEvents, AlertSounds);
            EdastroCanonn = new EdastroCanonnService(Configuration, ShipState, GameEvents);
            Discord = new DiscordIntegrationService(Configuration, ShipState, GameEvents, EliteBgsWatchlist);
            ScreenshotManager = new ScreenshotManagerService(Configuration, ShipState, GameEvents, screenshotConverter, Discord, discoveryCardRenderer);
            AiCopilot = new AiCopilotService(Configuration, ShipState, Bindings, InputSimulator, SpanshSystemData, CommunitySync, Galnet, GalaxyStatus, AlertSpeech, GameEvents, EliteBgsWatchlist, ArdentMarket, EdastroCanonn, Discord, FrontierCapi, Alerts)
            {
                OfflineWhisperStt = WhisperStt,
                Galpedia = Galpedia,
                CockpitRadio = CockpitRadio,
                ScreenCaptureProvider = screenCaptureProvider,
                SpanshFactionsDump = SpanshFactionsDump,
                DeclarativePlugins = DeclarativePlugins,
                PowerplayTactical = PowerplayTactical,
                FlightChecklist = FlightChecklist,
                PlanetaryNav = PlanetaryNav,
                RouteFeeder = RouteFeeder,
                CarrierAnalytics = CarrierAnalytics,
                AntiXenoTactical = AntiXenoTactical,
                SmugglingAndRareGoods = SmugglingAndRareGoods,
                CommanderProfiles = CommanderProfiles,
                FieldNotes = FieldNotes,
                GalnetPlayer = GalnetPlayer,
                ShipIntegrity = ShipIntegrity,
                AsteroidRespawns = AsteroidRespawns,
                NotorietyTracker = NotorietyTracker,
                SlfCrewTracker = SlfCrewTracker,
                CombatPostMortem = CombatPostMortem,
                BuckyballTimer = BuckyballTimer,
                RebuyAudit = RebuyAudit,
                AfkGuardian = AfkGuardian,
                CadetTutor = CadetTutor,
                CqcTracker = CqcTracker,
                CodexTracker = CodexTracker,
                LoreRadar = LoreRadar,
                FlightSafety = Alerts.FlightSafetyCopilot,
                CanopyBreach = CanopyBreach,
                GroundCz = GroundCz,
                SessionLedger = SessionLedger,
                TacticalEncounters = TacticalEncounters,
                OutfittingComparator = OutfittingComparator,
                WingSync = WingSync,
                BindsLauncher = BindsLauncher,
                ScreenshotManager = ScreenshotManager,
                FlightRecorder = FlightRecorder,
                SystemHealth = SystemHealth,
                ShipAutonomy = ShipAutonomy,
                JournalArchiver = JournalArchiver,
                HeadTracking = HeadTracking
            };
            if (!string.IsNullOrEmpty(CommanderProfiles.ActiveFid))
                AiCopilot.SwitchCommanderDirectory(CommanderProfiles.GetCommanderDirectory(CommanderProfiles.ActiveFid), isInitialAdoption: true);
            CommanderLogbook = new CommanderLogbookService(Configuration, ShipState, AiCopilot, ScreenshotManager);
            AiCopilot.Logbook = CommanderLogbook;
            CommsHub = new CommsHubService(Configuration, GameEvents, AiCopilot, InputSimulator, AlertSpeech, () => ShipState.State);
            AiCopilot.CommsHub = CommsHub;
            SpecializedVision = new SpecializedVisionService(Configuration, ShipState, AiCopilot, Discord, AlertSpeech)
            {
                StreamerPrivacy = StreamerPrivacy
            };
            if (!string.IsNullOrEmpty(CommanderProfiles.ActiveFid))
                SpecializedVision.SwitchCommanderDirectory(CommanderProfiles.GetCommanderDirectory(CommanderProfiles.ActiveFid), isInitialAdoption: true);
            AiCopilot.SpecializedVision = SpecializedVision;
            RavenColonial = new RavenColonialService(Configuration, ShipState, GameEvents);
            AiCopilot.RavenColonial = RavenColonial;
            MobilePush = new MobilePushNotificationService(Configuration, ShipState, GameEvents, EliteBgsWatchlist, AiCopilot, Discord);
            AiCopilot.MobilePush = MobilePush;
            WebServer = new WebServerService(Configuration, ShipState, Bindings, InputSimulator, Alerts, SpanshSystemData, AiCopilot, GalaxyStatus, Galnet, EliteBgsWatchlist, ArdentMarket, EdastroCanonn, CommunitySync, AlertSpeech, FrontierCapi, Discord)
            {
                CockpitRadio = CockpitRadio,
                Galpedia = Galpedia,
                SpanshFactionsDump = SpanshFactionsDump,
                CommanderLogbook = CommanderLogbook,
                ScreenshotManager = ScreenshotManager,
                RavenColonial = RavenColonial,
                TacticalEncounters = TacticalEncounters,
                SessionLedger = SessionLedger,
                FlightRecorder = FlightRecorder,
                DeclarativePlugins = DeclarativePlugins,
                PowerplayTactical = PowerplayTactical,
                WingSync = WingSync,
                OutfittingComparator = OutfittingComparator,
                ShipAutonomy = ShipAutonomy,
                RebuyAudit = RebuyAudit,
                CanopyBreach = CanopyBreach,
                GroundCz = GroundCz,
                FlightChecklist = FlightChecklist,
                HeadTracking = HeadTracking,
                SpecializedVision = SpecializedVision,
                BindsLauncher = BindsLauncher,
                SystemHealth = SystemHealth,
                PlanetaryNav = PlanetaryNav,
                RouteFeeder = RouteFeeder,
                CarrierAnalytics = CarrierAnalytics,
                AntiXenoTactical = AntiXenoTactical,
                SmugglingAndRareGoods = SmugglingAndRareGoods,
                CommanderProfiles = CommanderProfiles,
                FieldNotes = FieldNotes,
                GalnetPlayer = GalnetPlayer,
                CockpitSoundboard = CockpitSoundboard,
                CommsHub = CommsHub,
                StreamerPrivacy = StreamerPrivacy,
                JournalArchiver = JournalArchiver,
                ShipIntegrity = ShipIntegrity,
                AsteroidRespawns = AsteroidRespawns,
                NotorietyTracker = NotorietyTracker,
                SlfCrewTracker = SlfCrewTracker,
                CombatPostMortem = CombatPostMortem,
                BuckyballTimer = BuckyballTimer,
                AfkGuardian = AfkGuardian,
                CadetTutor = CadetTutor,
                CqcTracker = CqcTracker,
                CodexTracker = CodexTracker,
                LoreRadar = LoreRadar
            };
            HardwareBridge.LiveContextProvider = WebServer.BuildHardwareLiveContextSnapshot;
            AiCopilot.StreamerPrivacy = StreamerPrivacy;
            AiCopilot.WebHudStatusProvider = () => WebServer.IsRunning
                ? $"Web HUD active on port {WebServer.CurrentPort}. URLs: {string.Join(", ", WebServer.GetAccessUrls())}."
                : $"Web HUD is stopped ({WebServer.StatusMessage}).";
            if (autoStartBackgroundServices)
                ShipState.Start();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        static void SafeDispose(IDisposable? d) { try { d?.Dispose(); } catch { } }

        if (AlertSpeech is not null && _onSpeakingStateChanged is not null)
            AlertSpeech.SpeakingStateChanged -= _onSpeakingStateChanged;
        if (ShipState is not null && _onRadioAutoContextStateUpdated is not null)
            ShipState.StateUpdated -= _onRadioAutoContextStateUpdated;
        if (Galnet is not null && _onGalnetArticlesUpdated is not null)
            Galnet.ArticlesUpdated -= _onGalnetArticlesUpdated;
        if (DeclarativePlugins is not null && _onPluginAlertRaised is not null)
            DeclarativePlugins.PluginAlertRaised -= _onPluginAlertRaised;
        if (EliteBgsWatchlist is not null && _onBgsWatchChange is not null)
            EliteBgsWatchlist.ChangeDetected -= _onBgsWatchChange;
        if (OutfittingComparator is not null && _onOutfittingMatches is not null)
            OutfittingComparator.MatchesFound -= _onOutfittingMatches;
        if (RebuyAudit is not null && _onRebuyRisk is not null)
            RebuyAudit.RiskDetected -= _onRebuyRisk;
        if (CanopyBreach is not null && _onCanopyBreach is not null)
            CanopyBreach.BreachActivated -= _onCanopyBreach;
        if (FlightChecklist is not null && _onChecklistUndockWarning is not null)
            FlightChecklist.UndockWarningRaised -= _onChecklistUndockWarning;
        if (PlanetaryNav is not null)
        {
            if (_onPlanetaryVoiceGuidance is not null)
                PlanetaryNav.VoiceGuidanceRequested -= _onPlanetaryVoiceGuidance;
            if (_onPlanetaryGlideTone is not null)
                PlanetaryNav.GlideToneRequested -= _onPlanetaryGlideTone;
        }
        if (RouteFeeder is not null && _onRouteFeederVoice is not null)
            RouteFeeder.VoiceAnnouncementRequested -= _onRouteFeederVoice;
        if (CarrierAnalytics is not null && _onCarrierAnalyticsAlert is not null)
            CarrierAnalytics.CarrierAlertRaised -= _onCarrierAnalyticsAlert;
        if (AntiXenoTactical is not null && _onAxPriorityAlert is not null)
            AntiXenoTactical.PriorityVoiceAlertRequested -= _onAxPriorityAlert;
        if (SmugglingAndRareGoods is not null && _onSmugglingTacticalAlert is not null)
            SmugglingAndRareGoods.TacticalAlertRequested -= _onSmugglingTacticalAlert;
        if (SlfCrewTracker is not null && _onSlfUndockWithoutPilot is not null)
            SlfCrewTracker.UndockWithoutPilotDetected -= _onSlfUndockWithoutPilot;
        if (AfkGuardian is not null && _onAfkGuardianPulse is not null)
            AfkGuardian.AlarmPulseRaised -= _onAfkGuardianPulse;
        if (ShipIntegrity is not null && _onPaintRepairedWarning is not null)
            ShipIntegrity.PaintRepairedWarningRaised -= _onPaintRepairedWarning;
        if (CadetTutor is not null && _onCadetTipTriggered is not null)
            CadetTutor.TipTriggered -= _onCadetTipTriggered;
        if (LoreRadar is not null && _onNearbyLoreDetected is not null)
            LoreRadar.NearbyLoreDetected -= _onNearbyLoreDetected;
        if (CommanderProfiles is not null && _onActiveCommanderChanged is not null)
            CommanderProfiles.ActiveCommanderChanged -= _onActiveCommanderChanged;

        // Strict reverse-dependency shutdown order: external surface -> consumers -> integrations -> telemetry -> audio/input
        if (HardwareBridge is not null)
            HardwareBridge.LiveContextProvider = null;
        SafeDispose(WebServer);
        WebHttpsCertificate.DisposeCachedCertificateIfIdle();
        SafeDispose(JournalArchiver);
        SafeDispose(MobilePush);
        SafeDispose(RavenColonial);
        SafeDispose(CommsHub);
        SafeDispose(AiCopilot);
        SafeDispose(ScreenshotManager);
        SafeDispose(Discord);
        SafeDispose(CommunitySync);
        SafeDispose(CanopyBreach);
        SafeDispose(GroundCz);
        SafeDispose(FlightChecklist);
        SafeDispose(RouteFeeder);
        SafeDispose(PlanetaryNav);
        SafeDispose(SmugglingAndRareGoods);
        SafeDispose(AntiXenoTactical);
        SafeDispose(CarrierAnalytics);
        SafeDispose(SpanshSystemData);
        SafeDispose(FrontierCapi);
        SafeDispose(EliteBgsWatchlist);
        SafeDispose(SpanshFactionsDump);
        SafeDispose(ArdentMarket);
        SafeDispose(EdastroCanonn);
        SafeDispose(GalnetPlayer);
        SafeDispose(CockpitSoundboard);
        SafeDispose(CommanderProfiles);
        SafeDispose(Galnet);
        SafeDispose(Galpedia);
        SafeDispose(GalaxyStatus);
        SafeDispose(WingSync);
        SafeDispose(SystemHealth);
        SafeDispose(BindsLauncher);
        SafeDispose(RebuyAudit);
        SafeDispose(ShipIntegrity);
        SafeDispose(AsteroidRespawns);
        SafeDispose(NotorietyTracker);
        SafeDispose(SlfCrewTracker);
        SafeDispose(BuckyballTimer);
        SafeDispose(CombatPostMortem);
        SafeDispose(FieldNotes);
        SafeDispose(AfkGuardian);
        SafeDispose(LoreRadar);
        SafeDispose(CodexTracker);
        SafeDispose(CqcTracker);
        SafeDispose(CadetTutor);
        SafeDispose(ShipAutonomy);
        SafeDispose(OutfittingComparator);
        SafeDispose(HeadTracking);
        SafeDispose(HardwareBridge);
        SafeDispose(Haptics);
        SafeDispose(DeclarativePlugins);
        SafeDispose(FlightRecorder);
        SafeDispose(SessionLedger);
        SafeDispose(PowerplayTactical);
        SafeDispose(TacticalEncounters);
        SafeDispose(ShipState);
        ExpeditionAnalyticsService.DisposeDefaultIndexStore();
        SafeDispose(Alerts);
        SafeDispose(InputSimulator);
        SafeDispose(AlertSounds);
        SafeDispose(AlertSpeech);
        SafeDispose(CockpitRadio);
        SafeDispose(WhisperStt);
        SafeDispose(PiperTts);
    }

    private string GetInterfaceLanguage()
    {
        lock (ConfigService.StateSyncRoot)
            return Configuration.Current.InterfaceLanguage;
    }

    private void NotifyRedactedPluginAlert(string title, string message)
    {
        var state = ShipState.State;
        string safeTitle = StreamerPrivacy.RedactFreeText(title ?? "", state, "alert");
        string safeMessage = StreamerPrivacy.RedactFreeText(message ?? "", state, "alert");
        Alerts?.NotifyPluginAlert(safeTitle, safeMessage);
    }
}
