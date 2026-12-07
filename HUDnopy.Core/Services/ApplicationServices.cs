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
    private static int _activeWebServerCount;
    private int _disposed;
    private bool _ownsActiveWebServerSlot;
    private readonly Action<bool>? _onSpeakingStateChanged;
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
    private readonly Action<string, string, bool>? _onActiveCommanderChanged;

    public ConfigService Configuration { get; }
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
        IScreenshotImageConverter? screenshotConverter = null)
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
            Bindings = new BindingsService(Configuration);
            BindsLauncher = new BindsProfileLauncherService(Configuration, Bindings);
            InputSimulator = new InputSimulatorService(Bindings, Configuration);
            GameEvents = new GameEventHub();
            ShipState = new EliteFileWatcherService(Configuration, InputSimulator, GameEvents, autoStart: false);
            Alerts = new AlertService(Configuration, ShipState, GameEvents);
            TacticalEncounters = new TacticalEncounterService(GameEvents, ShipState);
            Alerts.TacticalEncounters = TacticalEncounters;
            SessionLedger = new SessionLedgerService(GameEvents);
            FlightRecorder = new FlightRecorderService(ShipState, GameEvents);
            DeclarativePlugins = new DeclarativePluginService(Configuration, ShipState, GameEvents);
            _onPluginAlertRaised = (title, msg) => Alerts?.NotifyPluginAlert(title, msg);
            DeclarativePlugins.PluginAlertRaised += _onPluginAlertRaised;
            Haptics = new HapticTelemetryService(Configuration, ShipState, GameEvents);
            HardwareBridge = new HardwareTelemetryBridgeService(Configuration, ShipState);
            HeadTracking = new HeadTrackingService(Configuration, ShipState);
            SystemHealth = new SystemHealthMonitorService(Configuration);
            PowerplayTactical = new PowerplayTacticalService(GameEvents, ShipState);
            WingSync = new WingSyncService(Configuration, ShipState, GameEvents);
            OutfittingComparator = new OutfittingBuildComparatorService(Configuration, ShipState);
            _onOutfittingMatches = snap => Alerts?.NotifyOutfittingMatch(snap);
            OutfittingComparator.MatchesFound += _onOutfittingMatches;
            ShipAutonomy = new ShipAutonomyService(ShipState);
            RebuyAudit = new RebuyAuditService(Configuration, ShipState, GameEvents);
            _onRebuyRisk = snap => Alerts?.NotifyRebuyRisk(snap);
            RebuyAudit.RiskDetected += _onRebuyRisk;
            AlertSounds = new AlertSoundService(Alerts, Configuration);
            PiperTts = new PiperTtsService();
            WhisperStt = new WhisperSttService();
            CockpitRadio = new CockpitRadioService(Configuration);
            AlertSpeech = new AlertSpeechService(Alerts, Configuration, PiperTts);
            AlertSpeech.EffectivePiperVoiceProvider = () => ShipCovasProfileResolver.ResolveActiveProfile(Configuration.Current, ShipState.State).PiperVoiceId;
            AlertSpeech.EffectiveVoiceDspProvider = () => ShipCovasProfileResolver.ResolveActiveProfile(Configuration.Current, ShipState.State).VoiceDspMode;
            _onSpeakingStateChanged = isSpeaking => CockpitRadio?.SetDucked(isSpeaking);
            AlertSpeech.SpeakingStateChanged += _onSpeakingStateChanged;
            InputSimulator.IsGameDetected = () => ShipState.State.IsGameDetected;
            SpanshSystemData = new SpanshSystemDataService(Configuration, ShipState);
            CanopyBreach = new CanopyBreachProtocolService(Configuration, ShipState, GameEvents, SpanshSystemData, ShipAutonomy);
            _onCanopyBreach = snap => Alerts?.NotifyCanopyBreachProtocol(snap);
            CanopyBreach.BreachActivated += _onCanopyBreach;
            GroundCz = new GroundConflictZoneService(ShipState, GameEvents);
            FlightChecklist = new FlightChecklistService(ShipState, GameEvents);
            _onChecklistUndockWarning = msg => Alerts?.NotifyPluginAlert("Pre-Flight Checklist", msg);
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
            GalaxyStatus = new GalaxyStatusService();
            Galnet = new GalnetService();
            _onGalnetArticlesUpdated = () => Alerts?.NotifyGalnetArticles(Galnet.Articles);
            Galnet.ArticlesUpdated += _onGalnetArticlesUpdated;
            Galpedia = new GalpediaService(isEnabled: () => Configuration.Current.EnableGalpedia);
            SpanshFactionsDump = new SpanshFactionsDumpService(Configuration);
            EliteBgsWatchlist = new EliteBgsWatchlistService(Configuration, ShipState, SpanshFactionsDump, GalaxyStatus);
            _onBgsWatchChange = change => Alerts?.NotifyBgsWatchlistChange(change);
            EliteBgsWatchlist.ChangeDetected += _onBgsWatchChange;
            ArdentMarket = new ArdentMarketService(Configuration, ShipState);
            CarrierAnalytics = new CarrierOperationsAnalyticsService(Configuration, ShipState, GameEvents, ArdentMarket);
            _onCarrierAnalyticsAlert = (title, msg, _) => Alerts?.NotifyPluginAlert(title, msg);
            CarrierAnalytics.CarrierAlertRaised += _onCarrierAnalyticsAlert;
            AntiXenoTactical = new AntiXenoTacticalService(ShipState, GameEvents, Configuration);
            _onAxPriorityAlert = (title, msg, isCritical) =>
            {
                Alerts?.NotifyPluginAlert(title, msg);
                if (isCritical)
                    AlertSpeech?.SpeakCustomText(msg);
            };
            AntiXenoTactical.PriorityVoiceAlertRequested += _onAxPriorityAlert;
            SmugglingAndRareGoods = new SmugglingAndRareGoodsService(ShipState, GameEvents, Configuration);
            _onSmugglingTacticalAlert = (title, msg, isCritical) =>
            {
                Alerts?.NotifyPluginAlert(title, msg);
                if (isCritical || Configuration.Current.EnableSmugglingProtocolAlerts)
                    AlertSpeech?.SpeakCustomText(msg);
            };
            SmugglingAndRareGoods.TacticalAlertRequested += _onSmugglingTacticalAlert;
            CommanderProfiles = new CommanderProfileService(Configuration, ShipState, GameEvents);
            FieldNotes = new FieldNotesService(Configuration, ShipState);
            if (!string.IsNullOrEmpty(CommanderProfiles.ActiveFid))
            {
                string initialCmdrDir = CommanderProfiles.GetCommanderDirectory(CommanderProfiles.ActiveFid);
                SessionLedger.SwitchCommanderDirectory(initialCmdrDir, isInitialAdoption: true);
                FieldNotes.SwitchCommanderDirectory(initialCmdrDir, isInitialAdoption: true);
                SmugglingAndRareGoods.SwitchCommanderDirectory(initialCmdrDir, isInitialAdoption: true);
                FlightChecklist.SwitchCommanderDirectory(initialCmdrDir, isInitialAdoption: true);
                TacticalEncounters.SwitchCommanderDirectory(initialCmdrDir, isInitialAdoption: true);
            }
            _onActiveCommanderChanged = (_, cmdrDir, isInitialAdoption) =>
            {
                SessionLedger.SwitchCommanderDirectory(cmdrDir, isInitialAdoption);
                FieldNotes.SwitchCommanderDirectory(cmdrDir, isInitialAdoption);
                SmugglingAndRareGoods.SwitchCommanderDirectory(cmdrDir, isInitialAdoption);
                FlightChecklist.SwitchCommanderDirectory(cmdrDir, isInitialAdoption);
                TacticalEncounters.SwitchCommanderDirectory(cmdrDir, isInitialAdoption);
                if (!isInitialAdoption)
                {
                    CarrierAnalytics.ResetForCommanderSwitch();
                    CommunitySync.ResetForCommanderSwitch();
                    AntiXenoTactical.ResetSession();
                    GroundCz.ResetSession();
                    PowerplayTactical.ResetForCommanderSwitch();
                }
            };
            CommanderProfiles.ActiveCommanderChanged += _onActiveCommanderChanged;
            GalnetPlayer = new GalnetVoiceReaderService(Galnet, AlertSpeech);
            CockpitSoundboard = new TelemetrySoundboardService(Configuration, ShipState, GameEvents, AlertSounds);
            EdastroCanonn = new EdastroCanonnService(Configuration, ShipState, GameEvents);
            Discord = new DiscordIntegrationService(Configuration, ShipState, GameEvents, EliteBgsWatchlist);
            ScreenshotManager = new ScreenshotManagerService(Configuration, ShipState, GameEvents, screenshotConverter, Discord);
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
                GalnetPlayer = GalnetPlayer
            };
            CommanderLogbook = new CommanderLogbookService(Configuration, ShipState, AiCopilot, ScreenshotManager);
            AiCopilot.Logbook = CommanderLogbook;
            SpecializedVision = new SpecializedVisionService(Configuration, ShipState, AiCopilot, Discord, AlertSpeech);
            AiCopilot.SpecializedVision = SpecializedVision;
            RavenColonial = new RavenColonialService(Configuration, ShipState, GameEvents);
            MobilePush = new MobilePushNotificationService(Configuration, ShipState, GameEvents, EliteBgsWatchlist, AiCopilot, Discord);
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
                CockpitSoundboard = CockpitSoundboard
            };
            Interlocked.Increment(ref _activeWebServerCount);
            _ownsActiveWebServerSlot = true;
            AiCopilot.WebHudStatusProvider = () => WebServer.IsRunning
                ? $"Web HUD active on port {WebServer.CurrentPort}. URLs: {string.Join(", ", WebServer.GetAccessUrls())}."
                : $"Web HUD is stopped ({WebServer.StatusMessage}).";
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
        if (CommanderProfiles is not null && _onActiveCommanderChanged is not null)
            CommanderProfiles.ActiveCommanderChanged -= _onActiveCommanderChanged;

        // Strict reverse-dependency shutdown order: external surface -> consumers -> integrations -> telemetry -> audio/input
        SafeDispose(WebServer);
        if (_ownsActiveWebServerSlot)
        {
            _ownsActiveWebServerSlot = false;
            if (Interlocked.Decrement(ref _activeWebServerCount) <= 0)
                WebHttpsCertificate.DisposeCachedCertificate();
        }
        SafeDispose(MobilePush);
        SafeDispose(RavenColonial);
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
        SafeDispose(Alerts);
        SafeDispose(InputSimulator as IDisposable);
        SafeDispose(AlertSounds);
        SafeDispose(AlertSpeech);
        SafeDispose(CockpitRadio);
        SafeDispose(WhisperStt);
        SafeDispose(PiperTts);
    }
}
