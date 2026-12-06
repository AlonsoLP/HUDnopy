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

    public ConfigService Configuration { get; }
    public BindingsService Bindings { get; } = null!;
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
            PowerplayTactical = new PowerplayTacticalService(GameEvents, ShipState);
            WingSync = new WingSyncService(Configuration, ShipState, GameEvents);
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
                PowerplayTactical = PowerplayTactical
            };
            CommanderLogbook = new CommanderLogbookService(Configuration, ShipState, AiCopilot, ScreenshotManager);
            AiCopilot.Logbook = CommanderLogbook;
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
                WingSync = WingSync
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
        SafeDispose(SpanshSystemData);
        SafeDispose(FrontierCapi);
        SafeDispose(EliteBgsWatchlist);
        SafeDispose(SpanshFactionsDump);
        SafeDispose(ArdentMarket);
        SafeDispose(EdastroCanonn);
        SafeDispose(Galnet);
        SafeDispose(Galpedia);
        SafeDispose(GalaxyStatus);
        SafeDispose(WingSync);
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
