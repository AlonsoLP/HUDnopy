// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/MainWindow.xaml.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Main WPF window lifecycle, system tray, Mini-HUD overlay, and telemetry dispatch.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Documents;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using HUDnopy.Models;
using HUDnopy.Services;
using HUDnopy.Services.Integrations;
using HUDnopy.UI.Controls;
using HUDnopy.UI.Views;
using HUDnopy.Localization;

namespace HUDnopy;

/// <summary>
/// Main WPF window lifecycle, system tray, Mini-HUD overlay, and telemetry dispatch.
/// </summary>
public partial class MainWindow : Window
{
    private readonly ApplicationServices _services;
    private readonly ConfigService _configService;
    private readonly BindingsService _bindingsService;
    private readonly InputSimulatorService _inputSimulator;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly AlertService _alertService;
    private readonly AlertSoundService _alertSoundService;
    private readonly PiperTtsService _piperTts;
    private readonly WhisperSttService _whisperStt;
    private readonly CockpitRadioService _cockpitRadio;
    private HUDnopy.UI.HudOverlayWindow? _overlayWindow;
    private readonly AlertSpeechService _alertSpeechService;
    private readonly SpanshSystemDataService _spanshSystemDataService;
    private readonly SpanshFactionsDumpService _spanshFactionsDump;
    private readonly CommunitySyncService _communitySync;
    private readonly FrontierCapiService _frontierCapi;
    private readonly GalaxyStatusService _galaxyStatus;
    private readonly GalnetService _galnetService;
    private readonly GalpediaService _galpedia;
    private readonly EliteBgsWatchlistService _eliteBgsWatchlist;
    private readonly ArdentMarketService _ardentMarket;
    private readonly EdastroCanonnService _edastroCanonn;
    private readonly DiscordIntegrationService _discord;
    private readonly RavenColonialService _ravenColonial;
    private readonly MobilePushNotificationService _mobilePush;
    private readonly AiCopilotService _aiCopilot;
    private readonly ScreenshotManagerService _screenshotManager;
    private readonly CommanderLogbookService _commanderLogbook;
    private readonly TacticalEncounterService _tacticalEncounters;
    private readonly SessionLedgerService _sessionLedger;
    private readonly FlightRecorderService _flightRecorder;
    private readonly DeclarativePluginService _declarativePlugins;
    private readonly HapticTelemetryService _haptics;
    private readonly HardwareTelemetryBridgeService _hardwareBridge;
    private readonly PowerplayTacticalService _powerplayTactical;
    private readonly WingSyncService _wingSync;
    private readonly OutfittingBuildComparatorService _outfittingComparator;
    private readonly ShipAutonomyService _shipAutonomy;
    private readonly ShipIntegrityService _shipIntegrity;
    private readonly AsteroidRespawnService _asteroidRespawns;
    private readonly CommsHubService _commsHub;
    private readonly NotorietyTrackerService _notorietyTracker;
    private readonly SlfCrewTrackerService _slfCrewTracker;
    private readonly CombatPostMortemService _combatPostMortem;
    private readonly BuckyballTimerService _buckyballTimer;
    private readonly AfkGuardianService _afkGuardian;
    private readonly CadetTutorService _cadetTutor;
    private readonly CqcTrackerService _cqcTracker;
    private readonly CodexTrackerService _codexTracker;
    private readonly LoreRadarService _loreRadar;
    private readonly RebuyAuditService _rebuyAudit;
    private readonly CanopyBreachProtocolService _canopyBreach;
    private readonly GroundConflictZoneService _groundCz;
    private readonly FlightChecklistService _flightChecklist;
    private readonly HeadTrackingService _headTracking;
    private readonly SpecializedVisionService _specializedVision;
    private readonly BindsProfileLauncherService _bindsLauncher;
    private readonly SystemHealthMonitorService _systemHealth;
    private readonly PlanetaryNavigationAssistService _planetaryNav;
    private readonly RouteFeederService _routeFeeder;
    private readonly CarrierOperationsAnalyticsService _carrierAnalytics;
    private readonly AntiXenoTacticalService _antiXenoTactical;
    private readonly SmugglingAndRareGoodsService _smugglingAndRareGoods;
    private readonly CommanderProfileService _commanderProfiles;
    private readonly FieldNotesService _fieldNotes;
    private readonly GalnetVoiceReaderService _galnetPlayer;
    private readonly TelemetrySoundboardService _cockpitSoundboard;
    private readonly StreamerPrivacyService _streamerPrivacy;
    private readonly JournalArchiverService _journalArchiver;
    private readonly WebServerService _webServer;
    private string _lastSystemNoteLoaded = "";
    private string _lastEdsmIntelSystem = "";
    private string _lastEdsmDiscoverySystem = "";
    private List<SpanshRouteWaypoint> _spanshRouteWaypoints = new();
    private string _lastSpanshRouteAutoCopied = "";
    private bool _viewingHistoricalJournal;
    private bool _lastNightModeActive;
    private readonly Lock _aiVoiceLock = new();
    private NAudio.Wave.WaveIn? _aiVoiceRecorder;
    private EventHandler<NAudio.Wave.WaveInEventArgs>? _aiVoiceDataHandler;
    private MemoryStream? _aiVoiceStream;
    private NAudio.Wave.WaveFileWriter? _aiVoiceWriter;
    private volatile bool _isRecordingAiVoice;
    private NAudio.Wave.WaveIn? _aiVadRecorder;
    private NAudio.CoreAudioApi.MMDeviceEnumerator? _audioDeviceEnumerator;
    private NAudio.CoreAudioApi.MMDeviceNotificationClient? _audioDeviceNotifications;
    private volatile bool _aiHandsFreeActive;
    private volatile bool _aiHandsFreeProcessing;
    private readonly Lock _vadLock = new();
    private readonly Queue<byte[]> _vadPreBuffer = new();
    private MemoryStream? _vadUtterancePcm;
    private bool _vadInSpeech;
    private int _vadSpeechFrames;
    private int _vadSilenceFrames;
    private double _vadNoiseFloor = 0.008;
    private int _vadBargeInFrames;
    private readonly Lock _shipUiUpdateLock = new();
    private ShipState? _pendingShipUiState;
    private bool _shipUiUpdateQueued;
    private volatile bool _isOverlayOpen;
    private readonly CancellationTokenSource _windowLifetimeCts = new();
    private MenuItem? _trayItemOpen;
    private MenuItem? _trayItemWeb;
    private MenuItem? _trayItemReload;
    private MenuItem? _trayItemExit;
    private Action<AppConfig>? _configChangedHandler;
    private readonly List<Action> _serviceUnsubscribers = new();

    private void TrackUnsubscribe(Action unsubscribe) => _serviceUnsubscribers.Add(unsubscribe);

    private ShipState GetDesktopSanitizedState() =>
        _streamerPrivacy.CreateSanitizedSnapshot(_fileWatcher.State, "desktop");

    private (bool Active, bool HideLocation, bool HideCarrier, bool HideTargetsAndCmdr, bool HideCredits, bool RedactAlertsAndTts)? _activeTickPrivacy;

    private (bool Active, bool HideLocation, bool HideCarrier, bool HideTargetsAndCmdr, bool HideCredits, bool RedactAlertsAndTts) GetDesktopPrivacyFlags()
    {
        if (_activeTickPrivacy is { } cached)
            return cached;
        var settings = _streamerPrivacy.GetSettingsSnapshot();
        bool active = StreamerPrivacyService.ShouldRedact(settings, "desktop");
        return (
            active,
            active && settings.HideLocation,
            active && settings.HideCarrier,
            active && settings.HideTargetsAndCmdr,
            active && settings.HideCredits,
            active && settings.RedactAlertsAndTts);
    }

    private static bool IsRedactedText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return true;
        string trimmed = value.Trim();
        return trimmed is "---" or "—" ||
               trimmed.Contains(StreamerPrivacyService.RedactedTag, StringComparison.OrdinalIgnoreCase);
    }

    private bool TryGetClipboardText(out string text)
    {
        text = "";
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                text = System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : "";
                return true;
            }
            catch (System.Runtime.InteropServices.COMException ex) when (attempt < 2)
            {
                AppDiagnosticsLogger.Warn("Clipboard", $"Clipboard read busy on attempt {attempt + 1}: {ex.Message}");
                System.Threading.Thread.Sleep(25);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("Clipboard", $"Failed to read text from clipboard: {ex.Message}");
                return false;
            }
        }
        return false;
    }

    private bool TrySetClipboardText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                System.Windows.Clipboard.SetText(text);
                return true;
            }
            catch (System.Runtime.InteropServices.COMException ex) when (attempt < 2)
            {
                AppDiagnosticsLogger.Warn("Clipboard", $"Clipboard busy on attempt {attempt + 1}: {ex.Message}");
                System.Threading.Thread.Sleep(25);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("Clipboard", $"Failed to copy text to clipboard: {ex.Message}");
                return false;
            }
        }
        return false;
    }

    private bool TrySaveConfig(string context)
    {
        try
        {
            _configService.Save();
            return true;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Config", $"Failed to save configuration ({context}): {ex.Message}");
            if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                SetStatusBarMessage($"⚠ {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
            return false;
        }
    }

    private void BeginUiDispatch(Action action)
    {
        if (_isExplicitExit || Dispatcher.HasShutdownStarted)
            return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                return;
            try
            {
                action();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (!AppDiagnosticsLogger.IsCorruptedStateException(ex))
            {
                AppDiagnosticsLogger.Error("UI.Dispatch", "Unhandled error in dispatched UI callback.", ex);
                try { SetStatusBarMessage($"⚠ UI Error ({ex.GetType().Name}): {AppDiagnosticsLogger.SanitizeText(ex.Message)}"); }
                catch { }
            }
        });
    }
    private int _fontZoomWheelDelta;
    private System.Windows.Threading.DispatcherTimer? _fontZoomApplyTimer;
    private System.Windows.Threading.DispatcherTimer? _fontZoomSaveTimer;
    private int _pendingFontScalePercent;
    private System.Windows.Threading.DispatcherTimer? _searchDebounceTimer;
    private Action? _pendingSearchAction;
    private System.Windows.Threading.DispatcherTimer? _debouncedConfigSaveTimer;
    private string _pendingDebouncedSaveLabel = "Settings";

    private void ScheduleDebouncedConfigSave(string label, int delayMs = 400)
    {
        if (_isExplicitExit || Dispatcher.HasShutdownStarted || _configService is null)
            return;
        _pendingDebouncedSaveLabel = label;
        if (_debouncedConfigSaveTimer is null)
        {
            _debouncedConfigSaveTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(delayMs)
            };
            _debouncedConfigSaveTimer.Tick += (_, _) =>
            {
                _debouncedConfigSaveTimer.Stop();
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                TrySaveConfig(_pendingDebouncedSaveLabel);
            };
        }
        _debouncedConfigSaveTimer.Stop();
        _debouncedConfigSaveTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        _debouncedConfigSaveTimer.Start();
    }

    private void DebounceSearch(Action action, int delayMs = 150)
    {
        _pendingSearchAction = action;
        if (_searchDebounceTimer is null)
        {
            _searchDebounceTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(delayMs)
            };
            _searchDebounceTimer.Tick += (_, _) =>
                RunUi("Search Debounce", () =>
                {
                    _searchDebounceTimer.Stop();
                    var run = _pendingSearchAction;
                    _pendingSearchAction = null;
                    run?.Invoke();
                });
        }
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        _searchDebounceTimer.Start();
    }
    private System.Windows.Threading.DispatcherTimer? _alertToastTimer;
    private string? _alertToastId;

    private WpfTrayIcon? _trayIcon;
    private volatile bool _isExplicitExit;
    private bool _trayBalloonShown = false;
    private bool _suppressEvents = false;
    private bool _refreshingVpnInterfaces;
    private bool _applyingWebSettings;
    private bool _materialFilterControlsReady;
    private bool _materialsRefreshDeferred;
    private bool _updatingTableFilters;
    private bool _isFullscreen;
    private bool _wasInFsdJump;
    private string? _selectedBindingCategory;
    private Rect _windowedBounds;
    private WindowState _windowedState;
    private WindowStyle _windowedStyle;
    private ResizeMode _windowedResizeMode;
    private readonly ConditionalWeakTable<FrameworkElement, FontSizeBaseline> _desktopFontBaseSizes = new();
    private double _desktopFontScale = 1;
    private string _uiLanguage = "en-GB";
    private System.Globalization.CultureInfo UiCulture => LanguageCatalog.GetCulture(_uiLanguage);
    private string _readyStatusText = "";
    private string? _displayedBindsFile;
    private IReadOnlyList<string>? _installedVoiceNames;
    private readonly Dictionary<DataGridColumn, string> _tableHeaderKeys = new();
    private (uint Flags, double FontScale, System.Windows.Media.Brush Accent, System.Windows.Media.Brush Dim,
        System.Windows.Media.Brush Danger, System.Windows.Media.Brush Muted, System.Windows.Media.Brush Panel)? _cockpitCardsKey;
    private IReadOnlyList<ProfileValueItem>? _lastProfileSource;
    private IReadOnlyList<ExplorationBodyItem>? _lastExplorationBodiesSource;
    private IReadOnlyList<JournalEntryItem>? _lastRecentEventsSource;
    private (CarrierState? Source, string Language)? _lastCarrierState;
    private int _lastMissionRefreshMinute = -1;

    private sealed record FontSizeBaseline(double BaseSize, double? LineHeight);

    private SettingsView? _settingsView;
    internal bool IsSettingsViewLoaded => _settingsView is not null;
    internal SettingsView? SettingsViewForSmokeTest => _settingsView;
    internal void OpenSettingsViewForSmokeTest() => SwitchView(7);
    internal void SelectViewForSmokeTest(int index) => SwitchView(index);

    private SettingsView EnsureSettingsViewLoaded()
    {
        if (_settingsView is { } existing)
            return existing;

        var sv = new SettingsView(this);
        _settingsView = sv;
        ViewConfigHost.Content = sv;
        RegisterTableHeadersFor(sv.GetTables());

        SyncConfigToSettingsView(sv);
        ApplySettingsViewLabels(sv);
        ApplyTableHeadersFor(sv.GetTables());
        RefreshHeaderOptions();
        RefreshWebServerUi();
        RefreshSoundDirectories();
        RefreshBindingsUi();
        RefreshDiagnosticIssuesUi();
        RefreshAudioMixerUi();
        RefreshAiMemoryPreview();
        ApplyPendingUpdateReleaseUi(sv);
        sv.ApplyControlWidths(_desktopFontScale);
        Dispatcher.BeginInvoke(
            new Action(() =>
            {
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                ApplyDesktopFontScale(_desktopFontScale, sv);
            }),
            System.Windows.Threading.DispatcherPriority.Loaded);
        return sv;
    }

    public MainWindow(ApplicationServices services)
    {
        InitializeComponent();
        ViewNavigation.AttachHost(this);
        ViewOperations.AttachHost(this);
        ViewInventory.AttachHost(this);
        ViewInventory.GridMaterials.LostKeyboardFocus += GridMaterials_LostKeyboardFocus;
        ViewActivity.AttachHost(this);
        Title = $"{HttpClientHeaderDefaults.ProductName} v{HttpClientHeaderDefaults.ProductVersion} // SHIP CONTROL SYSTEM";
        _readyStatusText = TxtStatusBarLeft.Text;
        _materialFilterControlsReady = true;

        _configService = services.Configuration;
        _services = services;
        _configService.ApplyThemeToApplication();

        _bindingsService = services.Bindings;
        _inputSimulator = services.InputSimulator;
        _fileWatcher = services.ShipState;
        _alertService = services.Alerts;
        _alertSoundService = services.AlertSounds;
        _piperTts = services.PiperTts;
        _whisperStt = services.WhisperStt;
        _cockpitRadio = services.CockpitRadio;
        _alertSpeechService = services.AlertSpeech;
        _spanshSystemDataService = services.SpanshSystemData;
        _spanshFactionsDump = services.SpanshFactionsDump;
        _communitySync = services.CommunitySync;
        _frontierCapi = services.FrontierCapi;
        _galaxyStatus = services.GalaxyStatus;
        _galnetService = services.Galnet;
        _galpedia = services.Galpedia;
        _eliteBgsWatchlist = services.EliteBgsWatchlist;
        _ardentMarket = services.ArdentMarket;
        _edastroCanonn = services.EdastroCanonn;
        _discord = services.Discord;
        _ravenColonial = services.RavenColonial;
        _mobilePush = services.MobilePush;
        _aiCopilot = services.AiCopilot;
        _screenshotManager = services.ScreenshotManager;
        _commanderLogbook = services.CommanderLogbook;
        _tacticalEncounters = services.TacticalEncounters;
        _sessionLedger = services.SessionLedger;
        _flightRecorder = services.FlightRecorder;
        _declarativePlugins = services.DeclarativePlugins;
        _haptics = services.Haptics;
        _hardwareBridge = services.HardwareBridge;
        _powerplayTactical = services.PowerplayTactical;
        _wingSync = services.WingSync;
        _outfittingComparator = services.OutfittingComparator;
        _shipAutonomy = services.ShipAutonomy;
        _shipIntegrity = services.ShipIntegrity;
        _asteroidRespawns = services.AsteroidRespawns;
        _commsHub = services.CommsHub;
        _notorietyTracker = services.NotorietyTracker;
        _slfCrewTracker = services.SlfCrewTracker;
        _combatPostMortem = services.CombatPostMortem;
        _buckyballTimer = services.BuckyballTimer;
        _afkGuardian = services.AfkGuardian;
        _cadetTutor = services.CadetTutor;
        _cqcTracker = services.CqcTracker;
        _codexTracker = services.CodexTracker;
        _loreRadar = services.LoreRadar;
        _rebuyAudit = services.RebuyAudit;
        _canopyBreach = services.CanopyBreach;
        _groundCz = services.GroundCz;
        _flightChecklist = services.FlightChecklist;
        _headTracking = services.HeadTracking;
        _specializedVision = services.SpecializedVision;
        _bindsLauncher = services.BindsLauncher;
        _systemHealth = services.SystemHealth;
        _planetaryNav = services.PlanetaryNav;
        _routeFeeder = services.RouteFeeder;
        _carrierAnalytics = services.CarrierAnalytics;
        _antiXenoTactical = services.AntiXenoTactical;
        _smugglingAndRareGoods = services.SmugglingAndRareGoods;
        _commanderProfiles = services.CommanderProfiles;
        _fieldNotes = services.FieldNotes;
        _galnetPlayer = services.GalnetPlayer;
        _cockpitSoundboard = services.CockpitSoundboard;
        _streamerPrivacy = services.StreamerPrivacy;
        _journalArchiver = services.JournalArchiver;
        _webServer = services.WebServer;
        InitializeTableHeaderKeys();
        AddHandler(System.Windows.Controls.Expander.ExpandedEvent, new RoutedEventHandler(OnExpanderExpanded));
        AddHandler(System.Windows.Controls.Expander.CollapsedEvent, new RoutedEventHandler(OnExpanderCollapsed));
        AddHandler(System.Windows.Controls.Primitives.Selector.SelectionChangedEvent, new SelectionChangedEventHandler(OnDeckTabControlSelectionChanged));
        if (ViewNavigation.CmbSurfaceSiteLayout is not null)
        {
            ViewNavigation.CmbSurfaceSiteLayout.ItemsSource = SurfaceSiteTacticalCatalog.All;
            ViewNavigation.CmbSurfaceSiteLayout.SelectedIndex = 0;
        }

        if (ViewNavigation.SystemMapControl is not null)
        {
            ViewNavigation.SystemMapControl.BodySelected += OnSystemMapBodySelected;
            TrackUnsubscribe(() =>
            {
                if (ViewNavigation.SystemMapControl is not null)
                    ViewNavigation.SystemMapControl.BodySelected -= OnSystemMapBodySelected;
            });
        }
        AddHandler(DataGridRow.MouseLeftButtonUpEvent, new System.Windows.Input.MouseButtonEventHandler(OnAnyDataGridRowTapped), handledEventsToo: true);
        InitializeTrayIcon();

        Action<string> speechFailedHandler = message => BeginUiDispatch(() => SetStatusBarMessage($"⚠ {message}"));
        _alertSpeechService.SpeechFailed += speechFailedHandler;
        TrackUnsubscribe(() => _alertSpeechService.SpeechFailed -= speechFailedHandler);

        Action<bool> speakingChangedHandler = speaking => BeginUiDispatch(() => UpdateAiAudioVisualizer(speaking));
        _alertSpeechService.SpeakingStateChanged += speakingChangedHandler;
        TrackUnsubscribe(() => _alertSpeechService.SpeakingStateChanged -= speakingChangedHandler);

        Action communitySyncChangedHandler = () => BeginUiDispatch(RefreshCommunitySyncStatus);
        _communitySync.SyncStatusChanged += communitySyncChangedHandler;
        TrackUnsubscribe(() => _communitySync.SyncStatusChanged -= communitySyncChangedHandler);

        Action<EdsmSystemIntel> edsmIntelHandler = intel => BeginUiDispatch(() => ApplyEdsmSystemIntel(intel));
        _communitySync.EdsmSystemIntelUpdated += edsmIntelHandler;
        TrackUnsubscribe(() => _communitySync.EdsmSystemIntelUpdated -= edsmIntelHandler);

        Action<EdsmSystemDiscoveryIntel> edsmDiscoveryHandler = intel => BeginUiDispatch(() => ApplyEdsmDiscoveryIntel(intel));
        _communitySync.EdsmDiscoveryUpdated += edsmDiscoveryHandler;
        TrackUnsubscribe(() => _communitySync.EdsmDiscoveryUpdated -= edsmDiscoveryHandler);

        Action frontierCapiHandler = () => BeginUiDispatch(RefreshFrontierCapiUi);
        _frontierCapi.StatusChanged += frontierCapiHandler;
        TrackUnsubscribe(() => _frontierCapi.StatusChanged -= frontierCapiHandler);

        Action<GalaxyStatusSnapshot> galaxyStatusHandler = snap => BeginUiDispatch(() => UpdateGalaxyStatusUi(snap));
        _galaxyStatus.StatusUpdated += galaxyStatusHandler;
        TrackUnsubscribe(() => _galaxyStatus.StatusUpdated -= galaxyStatusHandler);

        Action galnetUpdatedHandler = () => BeginUiDispatch(RefreshGalnetUi);
        _galnetService.ArticlesUpdated += galnetUpdatedHandler;
        TrackUnsubscribe(() => _galnetService.ArticlesUpdated -= galnetUpdatedHandler);

        Action galpediaUpdatedHandler = () => BeginUiDispatch(RefreshGalpediaUi);
        _galpedia.EntryUpdated += galpediaUpdatedHandler;
        TrackUnsubscribe(() => _galpedia.EntryUpdated -= galpediaUpdatedHandler);

        Action<IReadOnlyList<EliteBgsFactionWatchItem>> bgsWatchlistHandler = items => BeginUiDispatch(() => UpdateEliteBgsWatchlistUi(items));
        _eliteBgsWatchlist.WatchlistUpdated += bgsWatchlistHandler;
        TrackUnsubscribe(() => _eliteBgsWatchlist.WatchlistUpdated -= bgsWatchlistHandler);

        Action<PowerplayTacticalSnapshot> powerplayHandler = _ => BeginUiDispatch(() =>
        {
            var p = GetDesktopPrivacyFlags();
            UpdatePowerplayTacticalUi(_powerplayTactical.GetSnapshot(p.HideLocation));
        });
        _powerplayTactical.SnapshotUpdated += powerplayHandler;
        TrackUnsubscribe(() => _powerplayTactical.SnapshotUpdated -= powerplayHandler);

        Action<WingSyncSnapshot> wingSyncHandler = _ => BeginUiDispatch(() =>
        {
            var p = GetDesktopPrivacyFlags();
            UpdateWingSyncUi(_wingSync.GetSnapshot(p.HideLocation, p.HideTargetsAndCmdr));
        });
        _wingSync.SnapshotUpdated += wingSyncHandler;
        TrackUnsubscribe(() => _wingSync.SnapshotUpdated -= wingSyncHandler);

        Action<OutfittingComparatorSnapshot> outfittingCompHandler = _ => BeginUiDispatch(() =>
        {
            var p = GetDesktopPrivacyFlags();
            UpdateOutfittingComparatorUi(_outfittingComparator.GetSnapshot(p.HideLocation));
        });
        _outfittingComparator.SnapshotUpdated += outfittingCompHandler;
        TrackUnsubscribe(() => _outfittingComparator.SnapshotUpdated -= outfittingCompHandler);

        Action<FuelAutonomySnapshot> autonomyHandler = snap => BeginUiDispatch(() =>
        {
            var p = GetDesktopPrivacyFlags();
            UpdateAutonomyAndRebuyUi(snap, _rebuyAudit.GetSnapshot(p.HideCredits));
        });
        _shipAutonomy.SnapshotUpdated += autonomyHandler;
        TrackUnsubscribe(() => _shipAutonomy.SnapshotUpdated -= autonomyHandler);

        Action<RebuyAuditSnapshot> rebuyHandler = _ => BeginUiDispatch(() =>
        {
            var p = GetDesktopPrivacyFlags();
            UpdateAutonomyAndRebuyUi(_shipAutonomy.Current, _rebuyAudit.GetSnapshot(p.HideCredits));
        });
        _rebuyAudit.SnapshotUpdated += rebuyHandler;
        TrackUnsubscribe(() => _rebuyAudit.SnapshotUpdated -= rebuyHandler);

        Action<ShipIntegritySnapshot> shipIntegrityHandler = snap => BeginUiDispatch(() => UpdateShipIntegrityUi(snap));
        _shipIntegrity.SnapshotUpdated += shipIntegrityHandler;
        TrackUnsubscribe(() => _shipIntegrity.SnapshotUpdated -= shipIntegrityHandler);

        Action asteroidRespawnHandler = () => BeginUiDispatch(UpdateAsteroidRespawnsUi);
        _asteroidRespawns.Changed += asteroidRespawnHandler;
        TrackUnsubscribe(() => _asteroidRespawns.Changed -= asteroidRespawnHandler);

        Action commsHubHandler = () => BeginUiDispatch(UpdateCommsHubUi);
        _commsHub.Changed += commsHubHandler;
        TrackUnsubscribe(() => _commsHub.Changed -= commsHubHandler);

        Action notorietyHandler = () => BeginUiDispatch(UpdateNotorietyUi);
        _notorietyTracker.Changed += notorietyHandler;
        TrackUnsubscribe(() => _notorietyTracker.Changed -= notorietyHandler);

        Action slfCrewHandler = () => BeginUiDispatch(UpdateSlfCrewUi);
        _slfCrewTracker.Changed += slfCrewHandler;
        TrackUnsubscribe(() => _slfCrewTracker.Changed -= slfCrewHandler);

        Action postMortemHandler = () => BeginUiDispatch(UpdateCombatPostMortemUi);
        _combatPostMortem.Changed += postMortemHandler;
        TrackUnsubscribe(() => _combatPostMortem.Changed -= postMortemHandler);

        Action buckyballHandler = () => BeginUiDispatch(UpdateBuckyballTimerUi);
        _buckyballTimer.Changed += buckyballHandler;
        TrackUnsubscribe(() => _buckyballTimer.Changed -= buckyballHandler);

        Action afkHandler = () => BeginUiDispatch(UpdateAfkGuardianUi);
        _afkGuardian.Changed += afkHandler;
        TrackUnsubscribe(() => _afkGuardian.Changed -= afkHandler);

        Action cadetHandler = () => BeginUiDispatch(UpdateCadetTutorUi);
        _cadetTutor.Changed += cadetHandler;
        TrackUnsubscribe(() => _cadetTutor.Changed -= cadetHandler);

        Action cqcHandler = () => BeginUiDispatch(UpdateCqcTrackerUi);
        _cqcTracker.Changed += cqcHandler;
        TrackUnsubscribe(() => _cqcTracker.Changed -= cqcHandler);

        Action codexHandler = () => BeginUiDispatch(UpdateCodexTrackerUi);
        _codexTracker.Changed += codexHandler;
        TrackUnsubscribe(() => _codexTracker.Changed -= codexHandler);

        Action loreHandler = () => BeginUiDispatch(UpdateLoreRadarUi);
        _loreRadar.Changed += loreHandler;
        TrackUnsubscribe(() => _loreRadar.Changed -= loreHandler);

        Action<CanopyBreachSnapshot> canopyHandler = _ => BeginUiDispatch(() =>
        {
            var p = GetDesktopPrivacyFlags();
            UpdateEmergencyRescueAndCanopyUi(GetDesktopSanitizedState(), _canopyBreach.GetSnapshot(p.HideLocation));
        });
        _canopyBreach.SnapshotUpdated += canopyHandler;
        TrackUnsubscribe(() => _canopyBreach.SnapshotUpdated -= canopyHandler);

        Action<GroundConflictZoneSnapshot> gczHandler = _ => BeginUiDispatch(() =>
        {
            var p = GetDesktopPrivacyFlags();
            UpdateGroundCzUi(_groundCz.GetSnapshot(p.HideLocation, p.HideCredits));
        });
        _groundCz.SnapshotUpdated += gczHandler;
        TrackUnsubscribe(() => _groundCz.SnapshotUpdated -= gczHandler);

        Action<FlightChecklistSnapshot> checklistHandler = snap => BeginUiDispatch(() => UpdateFlightChecklistUi(snap));
        _flightChecklist.SnapshotUpdated += checklistHandler;
        TrackUnsubscribe(() => _flightChecklist.SnapshotUpdated -= checklistHandler);

        Action discordStatusHandler = () => BeginUiDispatch(RefreshV3IntegrationsStatus);
        _discord.StatusChanged += discordStatusHandler;
        TrackUnsubscribe(() => _discord.StatusChanged -= discordStatusHandler);

        Action<string, string> aiMessageAddedHandler = (speaker, msg) => BeginUiDispatch(() => AppendProactiveAiChatLine(speaker, msg));
        _aiCopilot.CopilotMessageAdded += aiMessageAddedHandler;
        TrackUnsubscribe(() => _aiCopilot.CopilotMessageAdded -= aiMessageAddedHandler);

        Action<string> aiStreamChunkHandler = chunk => BeginUiDispatch(() => AppendAiStreamChunk(chunk));
        _aiCopilot.CopilotStreamChunk += aiStreamChunkHandler;
        TrackUnsubscribe(() => _aiCopilot.CopilotStreamChunk -= aiStreamChunkHandler);

        Action<string> aiVoiceTranscriptHandler = transcript => BeginUiDispatch(() => HandleAiVoiceTranscriptReady(transcript));
        _aiCopilot.VoiceTranscriptReady += aiVoiceTranscriptHandler;
        TrackUnsubscribe(() => _aiCopilot.VoiceTranscriptReady -= aiVoiceTranscriptHandler);

        Action<AiConfigProposal> aiProposalSuggestedHandler = _ => BeginUiDispatch(() =>
        {
            RefreshCovasProposalPopup();
            ObserveBackgroundTask("COVAS Proposal Broadcast", _webServer.BroadcastStateAsync());
        });
        _aiCopilot.ConfigProposalSuggested += aiProposalSuggestedHandler;
        TrackUnsubscribe(() => _aiCopilot.ConfigProposalSuggested -= aiProposalSuggestedHandler);

        Action aiProposalAppliedHandler = () => BeginUiDispatch(() =>
        {
            SyncConfigProposalToUi();
            ObserveBackgroundTask("COVAS Applied Broadcast", _webServer.BroadcastStateAsync());
        });
        _aiCopilot.ConfigProposalApplied += aiProposalAppliedHandler;
        TrackUnsubscribe(() => _aiCopilot.ConfigProposalApplied -= aiProposalAppliedHandler);

        Action<string, string> aiSpanshRouteHandler = (mode, dest) => BeginUiDispatch(() => ExecuteSpanshRouteFromAi(mode, dest));
        _aiCopilot.SpanshRouteRequested += aiSpanshRouteHandler;
        TrackUnsubscribe(() => _aiCopilot.SpanshRouteRequested -= aiSpanshRouteHandler);

        Action<string> aiSpanshServiceHandler = svc => BeginUiDispatch(() => ExecuteSpanshServiceFromAi(svc));
        _aiCopilot.SpanshServiceRequested += aiSpanshServiceHandler;
        TrackUnsubscribe(() => _aiCopilot.SpanshServiceRequested -= aiSpanshServiceHandler);

        Action<string> aiCopySystemHandler = sys => BeginUiDispatch(() => CopySystemToClipboard(sys));
        _aiCopilot.CopySystemRequested += aiCopySystemHandler;
        TrackUnsubscribe(() => _aiCopilot.CopySystemRequested -= aiCopySystemHandler);

        Action<string> aiBookmarkSaveHandler = label => BeginUiDispatch(() => HandleAiSurfaceBookmarkSave(label));
        _aiCopilot.SurfaceBookmarkSaveRequested += aiBookmarkSaveHandler;
        TrackUnsubscribe(() => _aiCopilot.SurfaceBookmarkSaveRequested -= aiBookmarkSaveHandler);

        Action<string> aiSurfaceNavigateHandler = target => BeginUiDispatch(() => HandleAiSurfaceNavigate(target));
        _aiCopilot.SurfaceNavigateRequested += aiSurfaceNavigateHandler;
        TrackUnsubscribe(() => _aiCopilot.SurfaceNavigateRequested -= aiSurfaceNavigateHandler);

        Action<string, bool> aiSpanshItemHandler = (query, lyr) => BeginUiDispatch(() => HandleAiSpanshItemSearch(query, lyr));
        _aiCopilot.SpanshItemRequested += aiSpanshItemHandler;
        TrackUnsubscribe(() => _aiCopilot.SpanshItemRequested -= aiSpanshItemHandler);

        Action<string> aiExportShipHandler = target => BeginUiDispatch(() => HandleAiExportShip(target));
        _aiCopilot.ExportShipRequested += aiExportShipHandler;
        TrackUnsubscribe(() => _aiCopilot.ExportShipRequested -= aiExportShipHandler);

        Action<string> aiUiNavHandler = target => BeginUiDispatch(() => HandleAiUiNavigation(target));
        _aiCopilot.UiNavigationRequested += aiUiNavHandler;
        TrackUnsubscribe(() => _aiCopilot.UiNavigationRequested -= aiUiNavHandler);

        Action aiSpanshTradeHandler = () => BeginUiDispatch(() => BtnPlotSpanshTrade_Click(this, new RoutedEventArgs()));
        _aiCopilot.SpanshTradeRequested += aiSpanshTradeHandler;
        TrackUnsubscribe(() => _aiCopilot.SpanshTradeRequested -= aiSpanshTradeHandler);

        Action<string> aiSpanshMiningHandler = mineral => BeginUiDispatch(() => HandleAiSpanshMining(mineral));
        _aiCopilot.SpanshMiningRequested += aiSpanshMiningHandler;
        TrackUnsubscribe(() => _aiCopilot.SpanshMiningRequested -= aiSpanshMiningHandler);

        Action aiColonisationSupplierHandler = () => BeginUiDispatch(() => BtnFindColonisationSupplier_Click(this, new RoutedEventArgs()));
        _aiCopilot.ColonisationSupplierRequested += aiColonisationSupplierHandler;
        TrackUnsubscribe(() => _aiCopilot.ColonisationSupplierRequested -= aiColonisationSupplierHandler);

        Action<string> aiWishlistAddHandler = bpId => BeginUiDispatch(() => HandleAiWishlistAdd(bpId));
        _aiCopilot.WishlistAddRequested += aiWishlistAddHandler;
        TrackUnsubscribe(() => _aiCopilot.WishlistAddRequested -= aiWishlistAddHandler);

        Action<double> aiTritiumCalcHandler = ly => BeginUiDispatch(() => HandleAiTritiumCalc(ly));
        _aiCopilot.TritiumCalcRequested += aiTritiumCalcHandler;
        TrackUnsubscribe(() => _aiCopilot.TritiumCalcRequested -= aiTritiumCalcHandler);

        Action aiMemoryChangedHandler = () => BeginUiDispatch(RefreshAiMemoryPreview);
        _aiCopilot.MemoryChanged += aiMemoryChangedHandler;
        TrackUnsubscribe(() => _aiCopilot.MemoryChanged -= aiMemoryChangedHandler);

        Action aiMetricsChangedHandler = () => BeginUiDispatch(RefreshAiSavingsBadge);
        _aiCopilot.MetricsChanged += aiMetricsChangedHandler;
        TrackUnsubscribe(() => _aiCopilot.MetricsChanged -= aiMetricsChangedHandler);

        Action<SpanshFactionsDumpStatus> factionsStatusHandler = _ => BeginUiDispatch(RefreshSpanshFactionsDumpUi);
        _spanshFactionsDump.StatusChanged += factionsStatusHandler;
        TrackUnsubscribe(() => _spanshFactionsDump.StatusChanged -= factionsStatusHandler);

        Action<RadioStatusSnapshot> radioStatusHandler = status => BeginUiDispatch(() =>
        {
            RefreshCockpitRadioUi(status);
            RefreshHeaderModules(GetDesktopSanitizedState());
        });
        _cockpitRadio.StatusChanged += radioStatusHandler;
        TrackUnsubscribe(() => _cockpitRadio.StatusChanged -= radioStatusHandler);
        lock (ConfigService.StateSyncRoot)
            _lastNightModeActive = NightModeEvaluator.IsActive(_configService.Current);
        int headerClockTickCount = 0;
        _headerClockTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _headerClockTimer.Tick += (_, _) =>
            RunUi("Header Clock Tick", () =>
            {
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                headerClockTickCount++;
                bool nightActive;
                lock (ConfigService.StateSyncRoot)
                    nightActive = NightModeEvaluator.IsActive(_configService.Current);
                if (nightActive != _lastNightModeActive)
                {
                    _lastNightModeActive = nightActive;
                    _configService.ApplyThemeToApplication();
                    RefreshNightModeHeaderButton();
                    RenderCockpitSystemCards(GetDesktopSanitizedState());
                    RefreshServiceHealthUi();
                    ObserveBackgroundTask("Auto Night Mode Broadcast", _webServer.BroadcastStateAsync());
                }
                if (_configService.Current.HeaderModules.Contains("utcClock", StringComparer.Ordinal))
                    RefreshHeaderModules(GetDesktopSanitizedState());
                if (CovasProposalPopup?.Visibility == Visibility.Visible)
                    RefreshCovasProposalPopup();
                if (headerClockTickCount % 2 == 0 &&
                    ViewNavigation.Visibility == Visibility.Visible &&
                    _fileWatcher.State.ExplorationBodies.Count > 0)
                {
                    UpdateAstrophotographyUi(GetDesktopSanitizedState());
                }
            });
        _headerClockTimer.Start();
        Closed += (_, _) => _headerClockTimer?.Stop();
        SourceInitialized += (_, _) => RegisterGlobalPttHotkey();
        LoadConfigToUi();
        RefreshJournalHistoryList();
        ApplyNavigationLabels();
        ApplyDashboardLabels();
        InitializeDesktopDashboardLayout();
        ApplyTableHeaders();
        ApplyMaterialLabels();
        ApplyFlightLabels();
        ApplySettingsLabels();
        RefreshWebServerUi();
        RefreshSoundDirectories();
        ApplyOperationsLabels();
        ApplyDeckLabels();

        _fileWatcher.StateUpdated += OnShipStateUpdated;
        Action unhandledUpdatedHandler = () => BeginUiDispatch(RefreshUnhandledMessagesUi);
        _fileWatcher.UnhandledMessagesUpdated += unhandledUpdatedHandler;
        TrackUnsubscribe(() => _fileWatcher.UnhandledMessagesUpdated -= unhandledUpdatedHandler);

        AppDiagnosticsLogger.TechnicalStateSnapshotProvider = () =>
        {
            var st = _fileWatcher.State;
            string mode = st.OnFoot ? "OnFoot" : st.InSRV ? "SRV" : st.InFighter ? "Fighter" : "Ship";
            string flight = st.Docked ? "Docked" : st.Landed ? "Landed" : st.Supercruise ? "Supercruise" : "NormalSpace";
            return $"Game={st.IsGameDetected}, Mode={mode}, Flight={flight}, WebHUD={_webServer.IsRunning}, Overlay={_isOverlayOpen}";
        };
        AppDiagnosticsLogger.RecentIssuesChanged += OnRecentIssuesChanged;
        _spanshSystemDataService.StateChanged += OnSpanshDataChanged;

        Action alertsChangedHandler = () => BeginUiDispatch(RefreshAlertsUi);
        _alertService.AlertsChanged += alertsChangedHandler;
        TrackUnsubscribe(() => _alertService.AlertsChanged -= alertsChangedHandler);

        Action<AlertNotification> alertRaisedHandler = alert => BeginUiDispatch(() => ShowAlertToast(alert));
        _alertService.AlertRaised += alertRaisedHandler;
        TrackUnsubscribe(() => _alertService.AlertRaised -= alertRaisedHandler);

        Action<string> soundPlaybackFailedHandler = message => BeginUiDispatch(() => SetStatusBarMessage($"⚠ {message}"));
        _alertSoundService.PlaybackFailed += soundPlaybackFailedHandler;
        TrackUnsubscribe(() => _alertSoundService.PlaybackFailed -= soundPlaybackFailedHandler);

        Action<List<GameBinding>> bindingsUpdatedHandler = _ => BeginUiDispatch(RefreshBindingsUi);
        _bindingsService.BindingsUpdated += bindingsUpdatedHandler;
        TrackUnsubscribe(() => _bindingsService.BindingsUpdated -= bindingsUpdatedHandler);

        Action webServerStatusHandler = () => BeginUiDispatch(RefreshWebServerUi);
        _webServer.ServerStatusChanged += webServerStatusHandler;
        TrackUnsubscribe(() => _webServer.ServerStatusChanged -= webServerStatusHandler);

        Action<string> webStatusMsgHandler = msg => BeginUiDispatch(() => SetStatusBarMessage(msg, mirrorToWeb: false));
        _webServer.StatusBarMessageReceived += webStatusMsgHandler;
        TrackUnsubscribe(() => _webServer.StatusBarMessageReceived -= webStatusMsgHandler);

        Action voiceMacrosUpdatedHandler = () => BeginUiDispatch(() => { if (_settingsView is not null) RefreshAiVoiceMacrosUi(); });
        _webServer.VoiceMacrosUpdated += voiceMacrosUpdatedHandler;
        TrackUnsubscribe(() => _webServer.VoiceMacrosUpdated -= voiceMacrosUpdatedHandler);

        Action<bool> macroRunningHandler = _ => BeginUiDispatch(RefreshMacroRunningUi);
        _inputSimulator.MacroRunningChanged += macroRunningHandler;
        TrackUnsubscribe(() => _inputSimulator.MacroRunningChanged -= macroRunningHandler);

        Action<ProcessedScreenshotItem> screenshotProcessedHandler = _ => BeginUiDispatch(RefreshRecentScreenshotsUi);
        _screenshotManager.ScreenshotProcessed += screenshotProcessedHandler;
        TrackUnsubscribe(() => _screenshotManager.ScreenshotProcessed -= screenshotProcessedHandler);

        Action logbookEntriesChangedHandler = () => BeginUiDispatch(() => RefreshLogbookEntriesUi());
        _commanderLogbook.EntriesChanged += logbookEntriesChangedHandler;
        TrackUnsubscribe(() => _commanderLogbook.EntriesChanged -= logbookEntriesChangedHandler);

        Action tacticalEncountersChangedHandler = () => BeginUiDispatch(RefreshTacticalEncountersUi);
        _tacticalEncounters.EncountersChanged += tacticalEncountersChangedHandler;
        TrackUnsubscribe(() => _tacticalEncounters.EncountersChanged -= tacticalEncountersChangedHandler);

        Action sessionLedgerUpdatedHandler = () => BeginUiDispatch(RefreshSessionLedgerUi);
        _sessionLedger.LedgerUpdated += sessionLedgerUpdatedHandler;
        TrackUnsubscribe(() => _sessionLedger.LedgerUpdated -= sessionLedgerUpdatedHandler);

        Action flightRecorderStatusHandler = () => BeginUiDispatch(RefreshFlightRecorderUi);
        _flightRecorder.StatusChanged += flightRecorderStatusHandler;
        TrackUnsubscribe(() => _flightRecorder.StatusChanged -= flightRecorderStatusHandler);

        Action declarativePluginsChangedHandler = () => BeginUiDispatch(() =>
        {
            RefreshDeclarativePluginsUi();
            RefreshPluginWidgetsUi(GetDesktopSanitizedState());
        });
        _declarativePlugins.PluginsChanged += declarativePluginsChangedHandler;
        TrackUnsubscribe(() => _declarativePlugins.PluginsChanged -= declarativePluginsChangedHandler);

        Action<HeadTrackingOverlayState> headTrackingStateHandler = ht => BeginUiDispatch(() => ApplyHeadTrackingStateToUi(ht));
        _headTracking.StateChanged += headTrackingStateHandler;
        TrackUnsubscribe(() => _headTracking.StateChanged -= headTrackingStateHandler);

        Action specializedVisionChangedHandler = () => BeginUiDispatch(RefreshSpecializedVisionUi);
        _specializedVision.StateChanged += specializedVisionChangedHandler;
        TrackUnsubscribe(() => _specializedVision.StateChanged -= specializedVisionChangedHandler);

        Action<BindsLauncherSnapshot> bindsLauncherUpdatedHandler = _ => BeginUiDispatch(() => RefreshBindsLauncherUi());
        _bindsLauncher.SnapshotUpdated += bindsLauncherUpdatedHandler;
        TrackUnsubscribe(() => _bindsLauncher.SnapshotUpdated -= bindsLauncherUpdatedHandler);

        Action<ProcessNetworkHealthSnapshot> systemHealthUpdatedHandler = snap => BeginUiDispatch(() => ApplySystemHealthToUi(snap));
        _systemHealth.HealthUpdated += systemHealthUpdatedHandler;
        TrackUnsubscribe(() => _systemHealth.HealthUpdated -= systemHealthUpdatedHandler);

        Action<PlanetaryNavigationSnapshot> planetaryNavHandler = snap => BeginUiDispatch(() => ApplyPlanetaryNavToUi(snap));
        _planetaryNav.SnapshotUpdated += planetaryNavHandler;
        TrackUnsubscribe(() => _planetaryNav.SnapshotUpdated -= planetaryNavHandler);

        Action<RouteFeederSnapshot> routeFeederHandler = snap => BeginUiDispatch(() => ApplyRouteFeederToUi(snap));
        _routeFeeder.SnapshotUpdated += routeFeederHandler;
        TrackUnsubscribe(() => _routeFeeder.SnapshotUpdated -= routeFeederHandler);

        Action<string> routeCopyHandler = sys => BeginUiDispatch(() => HandleRouteFeederClipboardCopy(sys));
        _routeFeeder.ClipboardCopyRequested += routeCopyHandler;
        TrackUnsubscribe(() => _routeFeeder.ClipboardCopyRequested -= routeCopyHandler);

        Action carrierAnalyticsHandler = () => BeginUiDispatch(ApplyCarrierAnalyticsToUi);
        _carrierAnalytics.SnapshotUpdated += carrierAnalyticsHandler;
        TrackUnsubscribe(() => _carrierAnalytics.SnapshotUpdated -= carrierAnalyticsHandler);

        Action<AntiXenoTacticalSnapshot> axHandler = _ => BeginUiDispatch(ApplyAntiXenoToUi);
        _antiXenoTactical.SnapshotUpdated += axHandler;
        TrackUnsubscribe(() => _antiXenoTactical.SnapshotUpdated -= axHandler);

        Action<SmugglingProtocolSnapshot> smugglingHandler = _ => BeginUiDispatch(ApplySmugglingToUi);
        _smugglingAndRareGoods.SmugglingSnapshotUpdated += smugglingHandler;
        TrackUnsubscribe(() => _smugglingAndRareGoods.SmugglingSnapshotUpdated -= smugglingHandler);

        Action<RareGoodsSnapshot> rareGoodsHandler = _ => BeginUiDispatch(ApplyRareGoodsToUi);
        _smugglingAndRareGoods.RareGoodsSnapshotUpdated += rareGoodsHandler;
        TrackUnsubscribe(() => _smugglingAndRareGoods.RareGoodsSnapshotUpdated -= rareGoodsHandler);

        Action<MultiCommanderSnapshot> cmdrProfilesHandler = _ => BeginUiDispatch(ApplyMultiCmdrToUi);
        _commanderProfiles.SnapshotUpdated += cmdrProfilesHandler;
        TrackUnsubscribe(() => _commanderProfiles.SnapshotUpdated -= cmdrProfilesHandler);

        Action<string, string, bool> activeCmdrChangedHandler = (_, _, _) => BeginUiDispatch(ResetCommanderScopedUiCaches);
        _commanderProfiles.ActiveCommanderChanged += activeCmdrChangedHandler;
        TrackUnsubscribe(() => _commanderProfiles.ActiveCommanderChanged -= activeCmdrChangedHandler);

        Action<FieldNotesSnapshot> fieldNotesHandler = _ => BeginUiDispatch(ApplyFieldNotesToUi);
        _fieldNotes.SnapshotUpdated += fieldNotesHandler;
        TrackUnsubscribe(() => _fieldNotes.SnapshotUpdated -= fieldNotesHandler);

        Action<GalnetPlayerSnapshot> galnetPlayerHandler = _ => BeginUiDispatch(ApplyGalnetPlayerToUi);
        _galnetPlayer.SnapshotUpdated += galnetPlayerHandler;
        TrackUnsubscribe(() => _galnetPlayer.SnapshotUpdated -= galnetPlayerHandler);

        Action<SoundboardSnapshot> soundboardHandler = _ => BeginUiDispatch(ApplySoundboardToUi);
        _cockpitSoundboard.SnapshotUpdated += soundboardHandler;
        TrackUnsubscribe(() => _cockpitSoundboard.SnapshotUpdated -= soundboardHandler);

        Action streamerPrivacyHandler = () => BeginUiDispatch(() =>
        {
            RefreshStreamerPrivacyHeaderButton();
            if (GetDesktopPrivacyFlags().Active && RowDetailOverlay?.Visibility == Visibility.Visible)
                CloseRowDetailOverlay();
            UpdateShipUi(_fileWatcher.State);
            UpdateSpanshUi(_spanshSystemDataService.State);
            RefreshAlertsUi();
            RefreshSessionLedgerUi();
            RefreshTacticalEncountersUi();
            RefreshSurfaceBookmarksUi();
            RefreshGalpediaUi();
            if (ViewNavigation.TxtEdsmDiscoveryBadge is not null &&
                ViewNavigation.TxtEdsmDiscoveryBadge.Visibility == Visibility.Visible)
            {
                if (_fileWatcher.State.EdsmDiscoveryIntel is { } edsmIntel)
                    ApplyEdsmDiscoveryIntel(edsmIntel, allowSpeech: false);
                else if (GetDesktopPrivacyFlags().HideLocation)
                    ViewNavigation.TxtEdsmDiscoveryBadge.Text = StreamerPrivacyService.RedactedTag;
            }
            if (GetDesktopPrivacyFlags().HideLocation && ViewNavigation.TxtEdsmSystemIntel is not null)
            {
                ViewNavigation.TxtEdsmSystemIntel.Text = "";
                ViewNavigation.TxtEdsmSystemIntel.Visibility = Visibility.Collapsed;
            }
            if (_viewingHistoricalJournal && _lastHistoricalJournalEntries is not null && ViewActivity.GridJournal is not null)
                RefreshHistoricalJournalPrivacyUi();
            if (_lastExpeditionStats is not null && ViewActivity.TxtExpeditionSummary is not null)
                ViewActivity.TxtExpeditionSummary.Text = FormatExpeditionSummary(_lastExpeditionStats);
            var privacyNow = GetDesktopPrivacyFlags();
            if (privacyNow.HideCredits && ViewActivity.GridCareerTrophies is not null)
                ViewActivity.GridCareerTrophies.ItemsSource = null;
            if (privacyNow.HideLocation)
            {
                if (ViewActivity.GridCareerTrophies is not null)
                    ViewActivity.GridCareerTrophies.ItemsSource = null;
                ViewActivity.GalaxyHeatmapView?.SetHeatmap(null);
                if (ViewNavigation.GridSpanshServices is not null)
                {
                    ViewNavigation.GridSpanshServices.ItemsSource = null;
                    ViewNavigation.GridSpanshServices.Visibility = Visibility.Collapsed;
                }
                if (ViewNavigation.TxtSpanshServicesStatus is not null)
                    ViewNavigation.TxtSpanshServicesStatus.Text = StreamerPrivacyService.RedactedTag;
                if (ViewOperations.GridSpanshMiningRings is not null)
                {
                    ViewOperations.GridSpanshMiningRings.ItemsSource = null;
                    ViewOperations.GridSpanshMiningRings.Visibility = Visibility.Collapsed;
                }
                if (ViewOperations.TxtSpanshMiningStatus is not null)
                    ViewOperations.TxtSpanshMiningStatus.Text = StreamerPrivacyService.RedactedTag;
                if (ViewOperations.GridColonisationSuppliers is not null)
                {
                    ViewOperations.GridColonisationSuppliers.ItemsSource = null;
                    ViewOperations.GridColonisationSuppliers.Visibility = Visibility.Collapsed;
                }
                if (ViewOperations.TxtColonisationSupplierStatus is not null)
                    ViewOperations.TxtColonisationSupplierStatus.Text = StreamerPrivacyService.RedactedTag;
                if (ViewInventory.GridShoppingTripStops is not null)
                {
                    ViewInventory.GridShoppingTripStops.ItemsSource = null;
                    ViewInventory.GridShoppingTripStops.Visibility = Visibility.Collapsed;
                }
                if (ViewInventory.BtnLoadShoppingTripRoute is not null)
                    ViewInventory.BtnLoadShoppingTripRoute.Visibility = Visibility.Collapsed;
                if (ViewInventory.TxtShoppingTripSummary is not null)
                    ViewInventory.TxtShoppingTripSummary.Text = StreamerPrivacyService.RedactedTag;
                if (ViewInventory.GridArdentMarket is not null)
                {
                    ViewInventory.GridArdentMarket.ItemsSource = null;
                    ViewInventory.GridArdentMarket.Visibility = Visibility.Collapsed;
                }
                if (ViewInventory.TxtArdentMarketStatus is not null)
                    ViewInventory.TxtArdentMarketStatus.Text = StreamerPrivacyService.RedactedTag;
            }
            if (privacyNow.HideLocation || privacyNow.HideCredits)
            {
                if (ViewInventory.GridSpanshTrade is not null)
                {
                    ViewInventory.GridSpanshTrade.ItemsSource = null;
                    ViewInventory.GridSpanshTrade.Visibility = Visibility.Collapsed;
                }
                if (ViewInventory.TxtSpanshTradeStatus is not null)
                    ViewInventory.TxtSpanshTradeStatus.Text = StreamerPrivacyService.RedactedTag;
            }
            ApplyRouteFeederToUi(_routeFeeder.Current);
            ApplyCarrierAnalyticsToUi();
            ApplyAntiXenoToUi();
            ApplySmugglingToUi();
            ApplyRareGoodsToUi();
            ApplyMultiCmdrToUi();
            ApplyFieldNotesToUi();
            RefreshLogbookEntriesUi();
            RefreshRecentScreenshotsUi();
            RefreshSpecializedVisionUi();
            RefreshFlightRecorderUi();
            RefreshServiceHealthUi(forceOverlay: ServiceHealthOverlay?.Visibility == Visibility.Visible);
            RefreshNavigationDeckBadges();
            RefreshInventoryDeckBadges();
            RefreshOperationsAndActivityDeckBadges();
        });
        _streamerPrivacy.PrivacyChanged += streamerPrivacyHandler;
        TrackUnsubscribe(() => _streamerPrivacy.PrivacyChanged -= streamerPrivacyHandler);

        Action<GameJournalEvent> journalEventReceivedHandler = ev =>
        {
            if (!ev.IsHistorical && string.Equals(ev.EventType, "LoadGame", StringComparison.OrdinalIgnoreCase))
            {
                BeginUiDispatch(() =>
                    ObserveBackgroundTask("LoadGame Integrations Sync", TriggerStartupIntegrationsSyncAsync(forceOverlay: false, allowDelayedRetry: true)));
            }
        };
        services.GameEvents.JournalEventReceived += journalEventReceivedHandler;
        TrackUnsubscribe(() => services.GameEvents.JournalEventReceived -= journalEventReceivedHandler);
        _configChangedHandler = _ => BeginUiDispatch(() =>
        {
            var sanitized = GetDesktopSanitizedState();
            RefreshHeaderOptions();
            RefreshHeaderModules(sanitized);
            RefreshSurfaceBookmarksUi();
            _lastWishlistSignature = null;
            UpdateEngineeringWishlistUi(sanitized);
            SyncIntegrationsUiFromConfig();
            if (ChkAutoContextDeck is not null)
            {
                bool prevSuppress = _suppressEvents;
                _suppressEvents = true;
                try { ChkAutoContextDeck.IsChecked = _configService.Current.AutoContextDeck; }
                finally { _suppressEvents = prevSuppress; }
            }
            if (_webServer.IsRunning)
                UpdateWebQrCode(_webServer.GetAccessUrls().ToArray());
        });
        _configService.ConfigChanged += _configChangedHandler;

        RefreshBindingsUi();
        RefreshHeaderOptions();
        UpdateShipUi(_fileWatcher.State);
        RefreshAlertsUi();
        RefreshDiagnosticIssuesUi();
        RefreshActiveCovasProfileUi();
        RefreshLogbookEntriesUi();
        RefreshRecentScreenshotsUi();
        RefreshTacticalEncountersUi();
        RefreshSessionLedgerUi();
        RefreshSpecializedVisionUi();
        RefreshPluginWidgetsUi(GetDesktopSanitizedState());
        ApplySystemHealthToUi(_systemHealth.Current);
        ApplyPlanetaryNavToUi(_planetaryNav.Current);
        ApplyRouteFeederToUi(_routeFeeder.Current);
        ApplyCarrierAnalyticsToUi();
        ApplyAntiXenoToUi();
        ApplySmugglingToUi();
        ApplyRareGoodsToUi();
        ApplyMultiCmdrToUi();
        ApplyFieldNotesToUi();
        ApplyGalnetPlayerToUi();
        ApplySoundboardToUi();
        ApplyMaterialCheatsheetToUi();
        SwitchView(0);

        Loaded += async (_, _) => await RunUiAsync("MainWindow Loaded", async () =>
        {
            ObserveBackgroundTask("Startup Integrations Sync", TriggerStartupIntegrationsSyncAsync());
            Task loadVoicesTask = LoadAlertSpeechVoicesAsync(_configService.Current.SpeechVoiceName);
            if (_configService.Current.AutoStartWebServer && !_isExplicitExit && !Dispatcher.HasShutdownStarted)
            {
                try
                {
                    await _webServer.StartAsync();
                }
                catch (Exception webEx)
                {
                    AppDiagnosticsLogger.Error("WebServer", "Failed to auto-start Kestrel web server on startup.", webEx);
                    if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                        SetStatusBarMessage($"⚠ Web HUD: {AppDiagnosticsLogger.SanitizeText(webEx.Message)}");
                }
            }

            try
            {
                await loadVoicesTask;
            }
            catch (Exception voiceEx)
            {
                AppDiagnosticsLogger.Warn("Speech", $"Failed to enumerate system speech voices: {voiceEx.Message}");
            }

            if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                return;

            RefreshWebServerUi();
            ApplyDesktopFontScale(_configService.Current.DesktopFontScalePercent / 100d);
            if (_configService.Current.StartMinimizedToTray && OwnedWindows.Count == 0 && !_isExplicitExit && !Dispatcher.HasShutdownStarted)
            {
                MinimizeToTray();
            }
        });
    }

    private void InitializeTrayIcon()
    {
        Icon? iconHandle = null;
        try
        {
            iconHandle = CreateHudTrayIcon();
            var contextMenu = new ContextMenu
            {
                BorderThickness = new Thickness(1),
                Padding = new Thickness(4)
            };
            contextMenu.SetResourceReference(BackgroundProperty, "HudPanelBrush");
            contextMenu.SetResourceReference(BorderBrushProperty, "HudBorderBrush");
            contextMenu.SetResourceReference(ForegroundProperty, "HudTextBrush");

            var itemOpen = new MenuItem { Header = "Abrir Panel Principal", FontWeight = FontWeights.Bold, MinHeight = 38 };
            itemOpen.SetResourceReference(ForegroundProperty, "HudTextBrush");
            itemOpen.Click += (_, _) => RestoreFromTray();
            _trayItemOpen = itemOpen;

            var itemOpenWeb = new MenuItem { Header = "Abrir Interfaz Web en Navegador", MinHeight = 38 };
            itemOpenWeb.SetResourceReference(ForegroundProperty, "HudTextBrush");
            itemOpenWeb.Click += (_, _) => BtnOpenWeb_Click(this, new RoutedEventArgs());
            _trayItemWeb = itemOpenWeb;

            var itemReload = new MenuItem { Header = "Recargar Archivos del Juego", MinHeight = 38 };
            itemReload.SetResourceReference(ForegroundProperty, "HudTextBrush");
            itemReload.Click += (_, _) => BtnReloadFiles_Click(this, new RoutedEventArgs());
            _trayItemReload = itemReload;

            var itemExit = new MenuItem { Header = "Salir", MinHeight = 38 };
            itemExit.SetResourceReference(ForegroundProperty, "HudDangerBrush");
            itemExit.Click += (_, _) => ExitApplicationDefinitively();
            _trayItemExit = itemExit;

            contextMenu.Items.Add(itemOpen);
            contextMenu.Items.Add(itemOpenWeb);
            contextMenu.Items.Add(itemReload);
            contextMenu.Items.Add(new Separator());
            contextMenu.Items.Add(itemExit);

            _trayIcon = new WpfTrayIcon(iconHandle, "HUDnopy")
            {
                ContextMenu = contextMenu
            };
            iconHandle = null; // Ownership transferred to WpfTrayIcon
            _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
        }
        catch
        {
            iconHandle?.Dispose();
            _trayIcon?.Dispose();
            _trayIcon = null;
            throw;
        }
    }

    private static Icon CreateHudTrayIcon()
    {
        try
        {
            var streamInfo = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/HUDnopy.ico"));
            if (streamInfo?.Stream != null)
            {
                using (streamInfo.Stream)
                {
                    var smSize = new System.Drawing.Size(
                        Math.Max(16, (int)Math.Ceiling(SystemParameters.SmallIconWidth)),
                        Math.Max(16, (int)Math.Ceiling(SystemParameters.SmallIconHeight)));
                    return new System.Drawing.Icon(streamInfo.Stream, smSize);
                }
            }
        }
        catch
        {
            // Fall back to procedural vector icon if packaged resource fails to load.
        }

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(System.Drawing.Color.FromArgb(12, 15, 20));

            using var pen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(255, 113, 0), 2.5f);
            g.DrawPolygon(pen, new System.Drawing.Point[]
            {
                new(16, 3),
                new(29, 25),
                new(21, 27),
                new(16, 21),
                new(11, 27),
                new(3, 25)
            });

            using var brush = new SolidBrush(System.Drawing.Color.FromArgb(255, 179, 0));
            g.FillEllipse(brush, 13, 12, 6, 6);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var tempIcon = System.Drawing.Icon.FromHandle(hIcon);
            return (System.Drawing.Icon)tempIcon.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [System.Runtime.InteropServices.LibraryImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr hIcon);

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
    }

    private void MinimizeToTray()
    {
        Hide();
        if (!_trayBalloonShown && _trayIcon != null)
        {
            _trayBalloonShown = true;
            var text = SettingsTranslations.ForLanguage(_uiLanguage);
            _trayIcon.ShowBalloonTip(text["trayBalloonTitle"], text["trayBalloon"], TrayBalloonIcon.Info);
        }
    }

    private void OnRecentIssuesChanged() =>
        BeginUiDispatch(RefreshDiagnosticIssuesUi);

    private System.Windows.Threading.DispatcherTimer? _headerClockTimer;

    internal void CleanupUiResourcesOnShutdown()
    {
        static void SafeStep(Action step)
        {
            try { step(); } catch { }
        }

        _isExplicitExit = true;
        AppDiagnosticsLogger.TechnicalStateSnapshotProvider = null;
        SafeStep(() => ViewInventory.GridMaterials.LostKeyboardFocus -= GridMaterials_LostKeyboardFocus);
        SafeStep(() => AppDiagnosticsLogger.RecentIssuesChanged -= OnRecentIssuesChanged);
        SafeStep(() => _fileWatcher.StateUpdated -= OnShipStateUpdated);
        SafeStep(() => _spanshSystemDataService.StateChanged -= OnSpanshDataChanged);
        if (_configChangedHandler is not null)
        {
            SafeStep(() => _configService.ConfigChanged -= _configChangedHandler);
            _configChangedHandler = null;
        }
        foreach (var unsub in _serviceUnsubscribers)
            SafeStep(unsub);
        _serviceUnsubscribers.Clear();

        SafeStep(() => _windowLifetimeCts.Cancel());

        // Stop UI timers immediately and flush any pending debounced config saves before shutdown
        SafeStep(() => _headerClockTimer?.Stop());
        SafeStep(() => StopButtonCooldownTimer());
        SafeStep(() => _searchDebounceTimer?.Stop());
        _pendingSearchAction = null;
        SafeStep(() => _fontZoomApplyTimer?.Stop());
        bool flushPendingSave = false;
        if (_fontZoomSaveTimer is { IsEnabled: true })
        {
            SafeStep(() => _fontZoomSaveTimer.Stop());
            flushPendingSave = true;
        }
        if (_radioVolumeSaveTimer is { IsEnabled: true })
        {
            SafeStep(() => _radioVolumeSaveTimer.Stop());
            flushPendingSave = true;
        }
        if (_alertThresholdSaveTimer is { IsEnabled: true })
        {
            SafeStep(() => _alertThresholdSaveTimer.Stop());
            flushPendingSave = true;
        }
        if (_debouncedConfigSaveTimer is { IsEnabled: true })
        {
            SafeStep(() => _debouncedConfigSaveTimer.Stop());
            flushPendingSave = true;
        }
        SafeStep(() => _alertBannerPreviewTimer?.Stop());
        SafeStep(() => _alertToastTimer?.Stop());
        SafeStep(() => _aiStreamUiFlushTimer?.Stop());
        if (flushPendingSave)
            TrySaveConfig("Shutdown Flush");

        SafeStep(() => _trayIcon?.Dispose());
        _trayIcon = null;
        _trayItemOpen = null;
        _trayItemWeb = null;
        _trayItemReload = null;
        _trayItemExit = null;

        SafeStep(() => _routeDetailEnrichCts?.Cancel());
        SafeStep(() => _routeDetailEnrichCts?.Dispose());
        _routeDetailEnrichCts = null;
        CancelAllSpanshCts();
        SafeStep(() => _activeAiTurnCts?.Cancel());
        SafeStep(() => _activeAiTurnCts?.Dispose());
        _activeAiTurnCts = null;

        // UI-thread-bound cleanup
        SafeStep(StopAboutOrbitalAnimation);
        SafeStep(StopAiHandsFree);
        SafeStep(StopMicrophonePresenceMonitor);
        SafeStep(CleanupAiVoiceRecorder);
        SafeStep(UnregisterGlobalPttHotkey);
        SafeStep(CloseOverlayWindow);
        _hotkeyHwndSource = null;
    }

    private async void ExitApplicationDefinitively()
    {
        if (_isExplicitExit)
            return;
        _isExplicitExit = true;
        try
        {
            Hide();
            CleanupUiResourcesOnShutdown();

            // Stop Kestrel FIRST so in-flight HTTP/WS handlers never hit disposed dependencies
            try { await _webServer.StopAsync(); } catch { }

            await Task.Run(() =>
            {
                try { _services.Dispose(); } catch { }
                try { _windowLifetimeCts.Dispose(); } catch { }
                try { _startupSyncGate.Dispose(); } catch { }
            });
            System.Windows.Application.Current?.Shutdown();
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Shutdown", $"Error during application exit: {ex.Message}");
            System.Windows.Application.Current?.Shutdown();
        }
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        if (!_isExplicitExit)
        {
            e.Cancel = true;
            MinimizeToTray();
        }
    }

    private void LoadConfigToUi()
    {
        bool prevSuppress = _suppressEvents;
        _suppressEvents = true;
        var cfg = _configService.Current;
        try
        {
            if (!LanguageCatalog.TryNormalize(cfg.InterfaceLanguage, out _uiLanguage))
            {
                SetStatusBarMessage($"⚠ {string.Format(
                    SettingsTranslations.ForLanguage("en-GB")["invalidLanguage"],
                    cfg.InterfaceLanguage)}");
                _uiLanguage = "en-GB";
            }
            lock (ConfigService.StateSyncRoot)
                cfg.InterfaceLanguage = _uiLanguage;

            int speechRate;
            int rawSpeechRate;
            lock (ConfigService.StateSyncRoot)
            {
                rawSpeechRate = cfg.SpeechRate;
                speechRate = Math.Clamp(rawSpeechRate, -5, 5);
            }
            if (speechRate != rawSpeechRate)
            {
                var text = SettingsTranslations.ForLanguage(_uiLanguage);
                string warning = string.Format(text["voiceRateInvalid"], rawSpeechRate, speechRate);
                try
                {
                    _configService.SetSpeechRate(speechRate);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
                {
                    lock (ConfigService.StateSyncRoot)
                        cfg.SpeechRate = speechRate;
                    warning += " " + string.Format(text["voiceRateSaveError"], AppDiagnosticsLogger.SanitizeText(ex.Message));
                }
                SetStatusBarMessage($"⚠ {warning}");
            }
            lock (ConfigService.StateSyncRoot)
            {
                cfg.SpeechQueueMode = cfg.SpeechQueueMode is "immediate" or "sequential" ? cfg.SpeechQueueMode : "tactical";
                cfg.SpeechQueueExpirationSeconds = Math.Clamp(cfg.SpeechQueueExpirationSeconds, 2, 15);
            }

            RefreshVpnInterfaces(cfg.WebVpnInterfaceId);
            RefreshCommunitySyncStatus();
            RefreshFrontierCapiUi();
            if (ViewInventory.CmbEngineeringBlueprint is not null)
            {
                ViewInventory.CmbEngineeringBlueprint.ItemsSource = EngineeringWishlistService.Catalog;
                if (ViewInventory.CmbEngineeringBlueprint.SelectedIndex < 0)
                    ViewInventory.CmbEngineeringBlueprint.SelectedIndex = 0;
            }
            StartMicrophonePresenceMonitor();
            RefreshMicrophoneAvailabilityUi();
            ChkAutoContextDeck.IsChecked = cfg.AutoContextDeck;
            if (ViewActivity.SldRadioVolume is not null) ViewActivity.SldRadioVolume.Value = Math.Clamp(cfg.RadioVolumePercent, 0, 100);
            if (ViewActivity.ChkRadioAutoDuck is not null) ViewActivity.ChkRadioAutoDuck.IsChecked = cfg.RadioAutoDuckEnabled;
            RefreshCockpitRadioStationsUi();
            ViewOperations.TxtMiningTargets.Text = cfg.MiningTargetMinerals;
            ViewOperations.TxtMiningMinPercent.Text = Math.Clamp(cfg.MiningMinPercent, 1, 100).ToString();
            ViewOperations.TxtMiningTargetCores.Text = cfg.MiningTargetCores;
            RefreshSurfaceBookmarksUi();
            UpdateAiConfigVisibility();
            UpdateCommunitySyncVisibility();
            UpdateV3IntegrationsVisibility();
            if (_settingsView is { } loadedSettings)
                SyncConfigToSettingsView(loadedSettings);
        }
        finally
        {
            _suppressEvents = prevSuppress;
        }
        ApplyNavigationMenuPosition(cfg.NavigationMenuPosition);
        ApplyNavigationMenuTextVisibility(cfg.HideNavigationMenuText);
        ApplyDesktopFontScale(Math.Clamp(cfg.DesktopFontScalePercent, 50, 200) / 100d);
    }

    private void SyncConfigToSettingsView(SettingsView sv)
    {
        bool prevSuppress = _suppressEvents;
        _suppressEvents = true;
        var cfg = _configService.Current;
        try
        {
            sv.CmbUiLanguage.SelectedValue = _uiLanguage;
            ApplyLanguageSettingsLabels(sv);

            sv.TxtConfigPort.Text = cfg.WebServerPort.ToString();
            sv.ChkEnableWebServer.IsChecked = cfg.AutoStartWebServer;
            sv.CmbWebAccessMode.SelectedValue = cfg.WebAccessMode;
            RefreshVpnInterfaces(cfg.WebVpnInterfaceId);
            UpdateVpnOptionsVisibility();
            sv.ChkEnableSpanshSystemData.IsChecked = cfg.EnableSpanshSystemData;
            sv.ChkEnableEddnUpload.IsChecked = cfg.EnableEddnUpload;
            sv.ChkEnableEdsmSync.IsChecked = cfg.EnableEdsmSync;
            sv.TxtEdsmApiKey.Text = cfg.EdsmApiKey;
            sv.ChkEnableInaraSync.IsChecked = cfg.EnableInaraSync;
            sv.TxtInaraApiKey.Text = cfg.InaraApiKey;
            UpdateCommunitySyncVisibility();
            sv.ChkEnableFrontierCapi.IsChecked = cfg.EnableFrontierCapi;
            RefreshFrontierCapiUi();
            LoadV3IntegrationsConfigToUi(cfg, forceOverwriteEditableText: true);
            sv.ChkEnableAiCopilot.IsChecked = cfg.EnableAiCopilot;
            sv.CmbAiActiveProvider.SelectedValue = string.IsNullOrWhiteSpace(cfg.AiActiveProvider) ? "ollama" : cfg.AiActiveProvider;
            sv.CmbAiPersonality.SelectedValue = string.IsNullOrWhiteSpace(cfg.AiPersonality) ? "covas" : cfg.AiPersonality;
            sv.TxtAiOllamaEndpoint.Text = cfg.AiOllamaEndpoint;
            SetAiModelComboInitial(sv.CmbAiOllamaModel, cfg.AiOllamaModel);
            sv.TxtAiGeminiApiKey.Text = cfg.AiGeminiApiKey;
            SetAiModelComboInitial(sv.CmbAiGeminiModel, cfg.AiGeminiModel);
            sv.TxtAiOpenAiEndpoint.Text = cfg.AiOpenAiEndpoint;
            sv.TxtAiOpenAiApiKey.Text = cfg.AiOpenAiApiKey;
            SetAiModelComboInitial(sv.CmbAiOpenAiModel, cfg.AiOpenAiModel);
            sv.ChkAiSpeakReplies.IsChecked = cfg.AiSpeakReplies;
            sv.ChkAiAllowActions.IsChecked = cfg.AiAllowActions;
            sv.ChkAiDynamicEvents.IsChecked = cfg.AiDynamicEvents;
            sv.CmbAiVerbosity.SelectedValue = string.IsNullOrWhiteSpace(cfg.AiVerbosity) ? "normal" : cfg.AiVerbosity;
            sv.CmbAiThinkingMode.SelectedValue = string.IsNullOrWhiteSpace(cfg.AiThinkingMode) ? "auto" : cfg.AiThinkingMode;
            sv.TxtAiCustomPersonality.Text = cfg.AiCustomPersonality ?? "";
            sv.ChkAiRequireWakeWord.IsChecked = cfg.AiRequireWakeWord;
            sv.TxtAiWakeWord.Text = string.IsNullOrWhiteSpace(cfg.AiWakeWord) ? "COVAS" : cfg.AiWakeWord;
            int followUpSecs = Math.Clamp(cfg.AiWakeWordFollowUpSeconds, 5, 60);
            sv.ChkAiWakeWordFollowUp.IsChecked = cfg.AiWakeWordFollowUpEnabled;
            sv.SldAiWakeWordFollowUpSeconds.Value = followUpSecs;
            sv.TxtAiWakeWordFollowUpValue.Text = $"{followUpSecs} s";
            sv.AiWakeWordFollowUpPanel.Visibility = cfg.AiWakeWordFollowUpEnabled ? Visibility.Visible : Visibility.Collapsed;
            sv.ChkAiPttAutoStop.IsChecked = cfg.AiPttAutoStopOnSilence;
            sv.ChkAiAutoDisableWhenNoMic.IsChecked = cfg.AiAutoDisableWhenNoMic;
            sv.ChkAiArrivalBriefing.IsChecked = cfg.AiSystemArrivalBriefing;
            sv.ChkAiTacticalHighGravity.IsChecked = cfg.AiTacticalHighGravity;
            sv.ChkAiTacticalValuableSignals.IsChecked = cfg.AiTacticalValuableSignals;
            sv.ChkAiTacticalMiningProspector.IsChecked = cfg.AiTacticalMiningProspector;
            sv.ChkAiTacticalRadioChatter.IsChecked = cfg.AiTacticalRadioChatter;
            sv.ChkAiApproachBriefing.IsChecked = cfg.AiApproachBriefing;
            sv.ChkAiChatterUseCommsDsp.IsChecked = cfg.AiChatterUseCommsDsp;
            sv.ChkAiVoiceMacrosEnabled.IsChecked = cfg.AiVoiceMacrosEnabled;
            sv.ChkEnableShipCovasProfiles.IsChecked = cfg.EnableShipCovasProfiles;
            PopulateShipCovasProfileCombos(sv);
            sv.CmbShipProfileRole.SelectedValue = "combat";
            LoadShipCovasRoleFields(sv);
            RefreshMacroBuilderActions(sv);
            if (sv.CmbMacroStepRepeat.SelectedIndex < 0) sv.CmbMacroStepRepeat.SelectedIndex = 0;
            if (sv.CmbMacroStepDelay.SelectedIndex < 0) sv.CmbMacroStepDelay.SelectedValue = "1000";
            if (sv.CmbMacroPreset.SelectedIndex < 0) sv.CmbMacroPreset.SelectedIndex = 0;
            RefreshAiVoiceMacrosUi();
            RefreshMacroRunningUi();
            sv.ChkEnableScreenshotManager.IsChecked = cfg.EnableScreenshotManager;
            sv.TxtScreenshotSourceFolder.Text = string.IsNullOrWhiteSpace(cfg.ScreenshotSourceFolder) ? AppConfig.GetDefaultScreenshotsPath() : cfg.ScreenshotSourceFolder;
            sv.TxtScreenshotOutputFolder.Text = cfg.ScreenshotOutputFolder ?? "";
            sv.CmbScreenshotFormat.SelectedValue = string.Equals(cfg.ScreenshotFormat, "jpg", StringComparison.OrdinalIgnoreCase) ? "jpg" : "png";
            int jpgQ = Math.Clamp(cfg.ScreenshotJpegQuality, 50, 100);
            sv.SldScreenshotJpegQuality.Value = jpgQ;
            sv.TxtScreenshotJpegQualityVal.Text = $"{jpgQ}%";
            sv.TxtScreenshotTemplate.Text = string.IsNullOrWhiteSpace(cfg.ScreenshotFilenameTemplate) ? "{date}_{system}_{body}" : cfg.ScreenshotFilenameTemplate;
            sv.ChkScreenshotSubfolderBySystem.IsChecked = cfg.ScreenshotSubfolderBySystem;
            sv.ChkScreenshotDeleteOriginalBmp.IsChecked = cfg.ScreenshotDeleteOriginalBmp;
            sv.ChkScreenshotSendToDiscord.IsChecked = cfg.ScreenshotSendToDiscord;
            UpdateScreenshotManagerVisibility(sv);
            sv.ChkAiGlobalPttHotkey.IsChecked = cfg.AiGlobalPttHotkeyEnabled;
            sv.CmbAiGlobalPttHotkey.SelectedValue = string.IsNullOrWhiteSpace(cfg.AiGlobalPttHotkey) ? "Ctrl+Alt+V" : cfg.AiGlobalPttHotkey;
            RefreshAiMemoryPreview();
            UpdateAiConfigVisibility();
            sv.CmbSpeechEngine.SelectedValue = string.IsNullOrWhiteSpace(cfg.SpeechEngine) ? "sapi" : cfg.SpeechEngine;
            RefreshPiperVoicesUi();
            sv.TxtConfigJournalPath.Text = cfg.JournalFolderPath;
            sv.TxtConfigBindingsPath.Text = cfg.BindingsFolderPath;
            sv.TxtConfigSelectedBindsFile.Text = cfg.SelectedBindsFile;
            sv.ChkHideUnassignedBindings.IsChecked = cfg.HideUnassignedBindings;
            sv.ChkHideNavigationMenuText.IsChecked = cfg.HideNavigationMenuText;
            sv.ChkFocusGameWindow.IsChecked = cfg.FocusGameWindowOnInput;
            sv.ChkStartMinimizedToTray.IsChecked = cfg.StartMinimizedToTray;
            sv.CmbNavigationMenuPosition.SelectedValue = cfg.NavigationMenuPosition;
            sv.TxtProcessExitGraceSeconds.Text = cfg.GameProcessExitGraceSeconds.ToString();
            sv.TxtCustomAccentHex.Text = cfg.ThemeAccentHex;
            sv.TxtCustomSecondaryHex.Text = cfg.ThemeSecondaryHex;
            sv.CmbColorAccessibilityMode.SelectedValue = ColorAccessibilityCatalog.NormalizeMode(cfg.ColorAccessibilityMode);
            sv.ChkOverlayClickThrough.IsChecked = cfg.OverlayClickThrough;
            sv.ChkOverlayHideMainWindow.IsChecked = cfg.OverlayHideMainWindow;
            sv.ChkOverlayVrCaptureMode.IsChecked = cfg.OverlayVrCaptureMode;
            int ovOpPct = Math.Clamp((int)Math.Round((double.IsFinite(cfg.OverlayOpacity) ? cfg.OverlayOpacity : 0.84) * 100.0), 25, 100);
            sv.SldOverlayOpacity.Value = ovOpPct;
            sv.TxtOverlayOpacityVal.Text = $"{ovOpPct}%";
            int ovScalePct = Math.Clamp(cfg.OverlayFontScalePercent, 80, 200);
            sv.SldOverlayFontScale.Value = ovScalePct;
            sv.TxtOverlayFontScaleVal.Text = $"{ovScalePct}%";
            sv.CmbOverlayToggleHotkey.SelectedValue = string.IsNullOrWhiteSpace(cfg.OverlayToggleHotkey) ? "Ctrl+Alt+O" : cfg.OverlayToggleHotkey;
            sv.ChkEnableHeadTrackingUdp.IsChecked = cfg.EnableHeadTrackingUdp;
            sv.ChkOverlayDimOnGuiFocus.IsChecked = cfg.OverlayDimOnGuiFocus;
            sv.ChkHeadTrackingCollapseContext.IsChecked = cfg.HeadTrackingCollapseContextWhenDimmed;
            sv.TxtHeadTrackingPort.Text = cfg.HeadTrackingUdpPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            sv.TxtHeadTrackingYaw.Text = cfg.HeadTrackingYawThresholdDeg.ToString(System.Globalization.CultureInfo.InvariantCulture);
            sv.TxtHeadTrackingPitch.Text = cfg.HeadTrackingPitchThresholdDeg.ToString(System.Globalization.CultureInfo.InvariantCulture);
            int htDimPct = Math.Clamp(cfg.HeadTrackingDimOpacityPercent, 5, 80);
            sv.SldHeadTrackingDim.Value = htDimPct;
            sv.TxtHeadTrackingDimVal.Text = $"{htDimPct}%";
            ApplyHeadTrackingStateToUi(_headTracking.CurrentState);
            sv.ChkEnableObsOverlay.IsChecked = cfg.EnableObsOverlay;
            if (sv.CmbObsLayout.SelectedIndex < 0) sv.CmbObsLayout.SelectedIndex = 0;
            RefreshObsOverlayUrlUi();
            sv.CmbStreamerPrivacyScope.SelectedValue = StreamerPrivacyService.NormalizeScope(cfg.StreamerPrivacyScope);
            if (sv.CmbStreamerPrivacyScope.SelectedIndex < 0) sv.CmbStreamerPrivacyScope.SelectedIndex = 0;
            sv.ChkPrivacyHideLocation.IsChecked = cfg.StreamerPrivacyHideLocation;
            sv.ChkPrivacyHideCarrier.IsChecked = cfg.StreamerPrivacyHideCarrier;
            sv.ChkPrivacyHideTargetsCmdr.IsChecked = cfg.StreamerPrivacyHideTargetsAndCmdr;
            sv.ChkPrivacyHideCredits.IsChecked = cfg.StreamerPrivacyHideCredits;
            sv.ChkPrivacyRedactAlertsTts.IsChecked = cfg.StreamerPrivacyRedactAlertsAndTts;
            RefreshStreamerPrivacyHeaderButton();
            sv.ChkEnableMobilePush.IsChecked = cfg.EnableMobilePush;
            sv.TxtPushNtfyUrl.Text = cfg.PushNtfyUrl ?? "";
            sv.TxtPushNtfyToken.Text = cfg.PushNtfyToken ?? "";
            sv.TxtPushTelegramBotToken.Text = cfg.PushTelegramBotToken ?? "";
            sv.TxtPushTelegramChatId.Text = cfg.PushTelegramChatId ?? "";
            sv.ChkPushCarrierJump.IsChecked = cfg.PushOnCarrierJump;
            sv.ChkPushLowTritium.IsChecked = cfg.PushOnCarrierLowTritium;
            sv.TxtPushTritiumThreshold.Text = Math.Clamp(cfg.PushCarrierTritiumThreshold, 50, 1000).ToString(System.Globalization.CultureInfo.InvariantCulture);
            sv.ChkPushCovasTimer.IsChecked = cfg.PushOnCovasTimer;
            sv.ChkPushDiscovery.IsChecked = cfg.PushOnValuableDiscovery;
            sv.ChkPushBgs.IsChecked = cfg.PushOnBgsAlert;
            sv.MobilePushOptionsPanel.Visibility = cfg.EnableMobilePush ? Visibility.Visible : Visibility.Collapsed;
            sv.ChkEnableRavenColonial.IsChecked = cfg.EnableRavenColonial;
            sv.TxtRavenBuildId.Text = cfg.RavenColonialBuildId ?? "";
            sv.TxtRavenApiKey.Text = cfg.RavenColonialApiKey ?? "";
            sv.ChkRavenAutoContribute.IsChecked = cfg.RavenColonialAutoContribute;
            sv.RavenColonialOptionsPanel.Visibility = cfg.EnableRavenColonial ? Visibility.Visible : Visibility.Collapsed;
            sv.TxtRavenStatus.Text = _ravenColonial.LastStatus;
            RefreshIntegrationHeaderBadges();
            sv.ChkAllowPluginWebhooks.IsChecked = cfg.AllowPluginWebhooks;
            sv.ChkEnableHaptics.IsChecked = cfg.EnableHaptics;
            int hGain = Math.Clamp(cfg.HapticGainPercent, 10, 100);
            sv.SldHapticGain.Value = hGain;
            sv.TxtHapticGainVal.Text = $"{hGain}%";
            sv.ChkEnableHardwareApi.IsChecked = cfg.EnableHardwareApi;
            sv.ChkEnableHardwareActions.IsChecked = cfg.EnableHardwareActions;
            sv.ChkEnableHardwareActions.IsEnabled = cfg.EnableHardwareApi;
            sv.ChkEnableHardwareUdp.IsChecked = cfg.EnableHardwareUdp;
            sv.TxtHardwareUdpHost.Text = cfg.HardwareUdpHost ?? "127.0.0.1";
            sv.TxtHardwareUdpPort.Text = cfg.HardwareUdpPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            sv.TxtHardwareApiEndpoint.Text = $"https://127.0.0.1:{cfg.WebServerPort}/api/hardware/state  |  /api/hardware/catalog  |  /ws/hardware";
            sv.ChkEnableMcpServer.IsChecked = cfg.EnableMcpServer;
            sv.ChkEnableMcpWriteTools.IsChecked = cfg.EnableMcpWriteTools;
            sv.ChkEnableMcpWriteTools.IsEnabled = cfg.EnableMcpServer;
            sv.TxtMcpEndpoint.Text = $"https://127.0.0.1:{cfg.WebServerPort}/mcp";
            sv.ChkEnablePrometheusMetrics.IsChecked = cfg.EnablePrometheusMetrics;
            sv.TxtPrometheusEndpoint.Text = $"https://127.0.0.1:{cfg.WebServerPort}/metrics";
            RefreshFlightRecorderUi();
            RefreshDeclarativePluginsUi();
            RefreshHardwareStatusUi(GetDesktopSanitizedState(), force: true);
            SyncWingSyncSettingsUi(forceOverwriteEditableText: true);
            sv.TxtAboutVersion.Text = $"v{HttpClientHeaderDefaults.ProductVersion}";
            sv.TxtAboutAuthor.Text = $"{HttpClientHeaderDefaults.Authors} ({HttpClientHeaderDefaults.Copyright})";
            sv.TxtAboutLicense.Text = HttpClientHeaderDefaults.License;
            sv.BtnAboutWeb.Tag = HttpClientHeaderDefaults.WebsiteUrl;
            sv.BtnAboutGitHub.Tag = HttpClientHeaderDefaults.RepositoryUrl;
            sv.BtnAboutWiki.Tag = HttpClientHeaderDefaults.WikiUrl;
            sv.BtnAboutReleases.Tag = HttpClientHeaderDefaults.ReleasesUrl;
            sv.BtnAboutVersion.Tag = HttpClientHeaderDefaults.ReleasesUrl;
            sv.BtnAboutIssues.Tag = HttpClientHeaderDefaults.IssuesUrl;
            sv.ChkEnableAutoUpdateCheck.IsChecked = cfg.EnableAutoUpdateCheck;
            sv.ChkAboutVisualEffects.IsChecked = cfg.EnableUiVisualEffects;
            sv.ChkEnableAutoBindsBackup.IsChecked = cfg.EnableAutoBindsBackup;
            sv.CmbGameLaunchMode.SelectedValue = string.IsNullOrWhiteSpace(cfg.GameLaunchMode) ? "steam" : cfg.GameLaunchMode.Trim().ToLowerInvariant();
            sv.TxtCustomGameLauncherPath.Text = cfg.CustomGameLauncherPath ?? "";
            sv.ChkEnableHealthMiniStrip.IsChecked = cfg.EnableHealthMiniStrip;
            sv.ChkEnableFrontierLatencyProbe.IsChecked = cfg.EnableFrontierLatencyProbe;
            sv.TxtJournalArchiveDays.Text = cfg.JournalArchiveRetainDays.ToString(System.Globalization.CultureInfo.InvariantCulture);
            sv.TxtJournalArchiveMinFiles.Text = cfg.JournalArchiveRetainMinFiles.ToString(System.Globalization.CultureInfo.InvariantCulture);
            RefreshJournalArchiverPreviewUi();
            RefreshBindsLauncherUi(sv);
            ApplySystemHealthToUi(_systemHealth.Current);
            RefreshAboutRuntimeInfo();
            sv.CmbAiSttEngine.SelectedValue = string.IsNullOrWhiteSpace(cfg.AiSttEngine) ? "auto" : cfg.AiSttEngine;
            sv.CmbWhisperModel.SelectedValue = string.IsNullOrWhiteSpace(cfg.WhisperModelId) ? "tiny" : cfg.WhisperModelId;
            sv.ChkWhisperUseGpuVulkan.IsChecked = cfg.WhisperUseGpuVulkan;
            RefreshWhisperStatusUi();
            InitializeDeckEditorUi();
            RefreshWebCertificateTrustUi();
            sv.TxtAiDynamicCooldown.Text = cfg.AiDynamicEventCooldownSeconds.ToString();
            sv.TxtFuelLowThreshold.Text = cfg.FuelLowThresholdPercent.ToString();
            sv.TxtFuelCriticalThreshold.Text = cfg.FuelCriticalThresholdPercent.ToString();
            sv.TxtHullCriticalThreshold.Text = cfg.HullCriticalThresholdPercent.ToString();
            sv.TxtMissionExpiryWarningHours.Text = cfg.MissionExpiryWarningHours.ToString();
            sv.TxtMissionExpiryCriticalHours.Text = cfg.MissionExpiryCriticalHours.ToString();
            sv.TxtCargoFullThreshold.Text = Math.Clamp(cfg.CargoFullThresholdPercent, 50, 100).ToString();
            sv.TxtFsdHealthThreshold.Text = Math.Clamp(cfg.FsdHealthThresholdPercent, 20, 95).ToString();
            sv.TxtRebuySafetyMultiplier.Text = Math.Clamp(cfg.RebuySafetyMultiplier, 1, 10).ToString();
            ViewInventory.TxtTargetBuildSpec.Text = cfg.TargetBuildSpec ?? "";
            double grav = Math.Round(Math.Clamp(cfg.HighGravityThresholdG, 0.5, 5.0), 1);
            sv.SldHighGravityThreshold.Value = grav;
            sv.TxtHighGravityThresholdVal.Text = $"{grav:F1} G";
            int toastSec = Math.Clamp(cfg.AlertToastDurationSeconds, 3, 15);
            sv.SldAlertToastDuration.Value = toastSec;
            sv.TxtAlertToastDurationVal.Text = $"{toastSec} s";
            sv.ChkSuppressInfoAlertsInCombat.IsChecked = cfg.SuppressInfoAlertsInCombat;
            sv.ChkEnableAnomalyPredictor.IsChecked = cfg.EnableAnomalyPredictor;
            sv.TxtAnomalyHighG.Text = Math.Clamp(cfg.AnomalyHighGravityThresholdG, 1.5, 10.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            sv.TxtAnomalyEccentricity.Text = Math.Clamp(cfg.AnomalyEccentricityThreshold, 0.50, 0.99).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            sv.ChkAnomalyShepherd.IsChecked = cfg.AnomalyEnableShepherdMoons;
            sv.ChkAnomalyRingGrazing.IsChecked = cfg.AnomalyEnableRingGrazing;
            sv.ChkAnomalyHeliumBoxel.IsChecked = cfg.AnomalyEnableHeliumRichBoxel;
            sv.ChkAnomalyHgePredictor.IsChecked = cfg.AnomalyEnableHgePredictor;
            sv.SldAlertSoundVolume.Value = Math.Clamp(cfg.AlertSoundVolumePercent, 0, 100);
            int speechRate = Math.Clamp(cfg.SpeechRate, -5, 5);
            sv.SldSpeechRate.Value = speechRate;
            sv.TxtSpeechRate.Text = speechRate.ToString("+0;-0;0");
            sv.CmbSpeechQueueMode.SelectedValue = cfg.SpeechQueueMode;
            sv.SldSpeechExpiration.Value = Math.Clamp(cfg.SpeechQueueExpirationSeconds, 2, 15);
            UpdateSpeechQueueUi();
            sv.ChkCaptureUnhandledEvents.IsChecked = cfg.CaptureUnhandledEvents;
            sv.ChkWriteUnhandledEventsFile.IsChecked = cfg.WriteUnhandledEventsToFile;
            sv.ChkGroupUnhandledEvents.IsChecked = cfg.GroupUnhandledEvents;
            int fontPct = Math.Clamp(cfg.DesktopFontScalePercent, 50, 200);
            sv.SldDesktopFontScale.Value = fontPct;
            sv.TxtDesktopFontScale.Text = $"{fontPct} %";
            BuildAlertSettingsGrid();
            UpdateThemePresetOptions();
        }
        finally
        {
            _suppressEvents = prevSuppress;
        }
        RestoreSettingsExpandedPanels(sv);
    }

    private void ApplyNavigationLabels()
    {
        var text = NavigationTranslations.ForLanguage(_uiLanguage);
        (System.Windows.Controls.RadioButton Button, string Key)[] buttons =
        {
            (NavDashboard, "dashboard"), (NavCockpit, "flight"), (NavNavigation, "navigation"),
            (NavOperations, "operations"), (NavInventory, "inventory"), (NavActivity, "activity"), (NavControls, "controls"),
            (NavConfig, "settings")
        };
        foreach (var (button, key) in buttons)
        {
            var entry = text[key];
            if (button.Content is not StackPanel item || item.Children.Count < 2 || item.Children[1] is not TextBlock label)
                throw new InvalidOperationException($"Invalid navigation content: {key}.");
            label.Text = entry.Label;
            button.Language = System.Windows.Markup.XmlLanguage.GetLanguage(_uiLanguage);
            button.ToolTip = entry.Tooltip;
            System.Windows.Automation.AutomationProperties.SetName(button, entry.AccessibleName);
        }
    }


    private void ApplyNavigationMenuPosition(string position)
    {
        string normalizedPosition = position is "left" or "right" or "top" or "bottom"
            ? position
            : "left";

        MainLayoutGrid.ColumnDefinitions.Clear();
        MainLayoutGrid.RowDefinitions.Clear();

        switch (normalizedPosition)
        {
            case "right":
                MainLayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                MainLayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(MainContentGrid, 0);
                Grid.SetRow(MainContentGrid, 0);
                Grid.SetColumn(NavigationMenu, 1);
                Grid.SetRow(NavigationMenu, 0);
                NavigationMenu.BorderThickness = new Thickness(1, 0, 0, 0);
                SetNavigationBorderThickness(new Thickness(0, 0, 4, 0));
                break;
            case "top":
                MainLayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                MainLayoutGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                MainLayoutGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                Grid.SetColumn(NavigationMenu, 0);
                Grid.SetRow(NavigationMenu, 0);
                Grid.SetColumn(MainContentGrid, 0);
                Grid.SetRow(MainContentGrid, 1);
                NavigationMenu.BorderThickness = new Thickness(0, 0, 0, 1);
                SetNavigationBorderThickness(new Thickness(0, 0, 0, 4));
                break;
            case "bottom":
                MainLayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                MainLayoutGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                MainLayoutGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetColumn(NavigationMenu, 0);
                Grid.SetRow(NavigationMenu, 1);
                Grid.SetColumn(MainContentGrid, 0);
                Grid.SetRow(MainContentGrid, 0);
                NavigationMenu.BorderThickness = new Thickness(0, 1, 0, 0);
                SetNavigationBorderThickness(new Thickness(0, 4, 0, 0));
                break;
            default:
                MainLayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                MainLayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Grid.SetColumn(NavigationMenu, 0);
                Grid.SetRow(NavigationMenu, 0);
                Grid.SetColumn(MainContentGrid, 1);
                Grid.SetRow(MainContentGrid, 0);
                NavigationMenu.BorderThickness = new Thickness(0, 0, 1, 0);
                SetNavigationBorderThickness(new Thickness(4, 0, 0, 0));
                break;
        }

        bool horizontalNavigation = normalizedPosition is "top" or "bottom";
        NavigationMenu.Width = !horizontalNavigation && _configService.Current.HideNavigationMenuText
            ? 76
            : double.NaN;
        if (!horizontalNavigation)
        {
            int menuColumn = normalizedPosition == "right" ? 1 : 0;
            MainLayoutGrid.ColumnDefinitions[menuColumn].Width =
                _configService.Current.HideNavigationMenuText ? new GridLength(76) : GridLength.Auto;
        }
        NavigationItems.Orientation = horizontalNavigation
            ? System.Windows.Controls.Orientation.Horizontal
            : System.Windows.Controls.Orientation.Vertical;
        NavigationScrollViewer.HorizontalScrollBarVisibility = horizontalNavigation
            ? ScrollBarVisibility.Auto
            : ScrollBarVisibility.Disabled;
        NavigationScrollViewer.VerticalScrollBarVisibility = horizontalNavigation
            ? ScrollBarVisibility.Disabled
            : ScrollBarVisibility.Auto;
    }

    private void SetNavigationBorderThickness(Thickness thickness)
    {
        NavDashboard.BorderThickness = thickness;
        NavCockpit.BorderThickness = thickness;
        NavNavigation.BorderThickness = thickness;
        NavOperations.BorderThickness = thickness;
        NavInventory.BorderThickness = thickness;
        NavActivity.BorderThickness = thickness;
        NavControls.BorderThickness = thickness;
        NavConfig.BorderThickness = thickness;
    }

    private void ApplyNavigationMenuTextVisibility(bool hideText)
    {
        foreach (var radioButton in NavigationItems.Children.OfType<System.Windows.Controls.RadioButton>())
        {
            if (radioButton.Content is not StackPanel item)
                continue;

            radioButton.HorizontalContentAlignment = hideText
                ? System.Windows.HorizontalAlignment.Center
                : System.Windows.HorizontalAlignment.Left;
            radioButton.Padding = hideText
                ? new Thickness(0, 12 * _desktopFontScale, 0, 12 * _desktopFontScale)
                : new Thickness(16 * _desktopFontScale, 12 * _desktopFontScale, 16 * _desktopFontScale, 12 * _desktopFontScale);

            var icon = item.Children.OfType<TextBlock>().FirstOrDefault();
            if (icon != null)
                icon.Margin = hideText ? new Thickness(0) : new Thickness(0, 0, 10, 0);

            foreach (var label in item.Children.OfType<TextBlock>().Skip(1))
                label.Visibility = hideText ? Visibility.Collapsed : Visibility.Visible;
        }

        bool horizontalNavigation = _configService.Current.NavigationMenuPosition is "top" or "bottom";
        NavigationMenu.Width = hideText && !horizontalNavigation ? 76 : double.NaN;
        if (!horizontalNavigation)
        {
            int menuColumn = _configService.Current.NavigationMenuPosition == "right" ? 1 : 0;
            MainLayoutGrid.ColumnDefinitions[menuColumn].Width =
                hideText ? new GridLength(76) : GridLength.Auto;
        }
    }

    private void ApplyDesktopFontScale(double scale)
    {
        ApplyDesktopFontScale(scale, this);
    }

    private void ScheduleDesktopFontScale(DependencyObject root)
    {
        if (_isExplicitExit || Dispatcher.HasShutdownStarted)
            return;
        Dispatcher.BeginInvoke(
            new Action(() =>
            {
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                ApplyDesktopFontScale(_desktopFontScale, root);
            }),
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private bool _collapsingSettingsAccordion;
    private bool _restoringSettingsAccordion;

    private void OnDeckTabControlSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource is System.Windows.Controls.TabControl tab)
            ScheduleDesktopFontScale(tab);
    }

    private void OnExpanderExpanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not System.Windows.Controls.Expander expanded)
            return;

        FrameworkElement? ownerSection = CollapseSiblingSettingsExpanders(expanded);
        if (!_restoringSettingsAccordion && ownerSection is not null && !string.IsNullOrEmpty(expanded.Name))
            _configService?.SetSettingsExpandedPanel(ownerSection.Name, expanded.Name);

        ScheduleDesktopFontScale(expanded);
    }

    private void OnExpanderCollapsed(object sender, RoutedEventArgs e)
    {
        if (_collapsingSettingsAccordion || _restoringSettingsAccordion || _configService is null)
            return;
        if (e.OriginalSource is not System.Windows.Controls.Expander collapsed || string.IsNullOrEmpty(collapsed.Name))
            return;

        FrameworkElement? ownerSection = FindSettingsOwnerSection(collapsed, out _);
        if (ownerSection is not null &&
            _configService.Current.SettingsExpandedPanels is { } saved &&
            saved.TryGetValue(ownerSection.Name, out string? current) &&
            string.Equals(current, collapsed.Name, StringComparison.Ordinal))
        {
            _configService.SetSettingsExpandedPanel(ownerSection.Name, null);
        }
    }

    private void RestoreSettingsExpandedPanels(SettingsView sv)
    {
        var saved = _configService?.Current.SettingsExpandedPanels;
        if (saved is null || saved.Count == 0)
            return;

        _restoringSettingsAccordion = true;
        try
        {
            foreach (var (_, panelName) in saved)
            {
                if (!string.IsNullOrWhiteSpace(panelName) &&
                    sv.FindName(panelName) is System.Windows.Controls.Expander exp)
                {
                    exp.IsExpanded = true;
                }
            }
        }
        finally
        {
            _restoringSettingsAccordion = false;
        }
    }

    private FrameworkElement? FindSettingsOwnerSection(DependencyObject element, out HashSet<DependencyObject> ancestors)
    {
        if (_settingsView is { } sv)
            return sv.FindOwnerSection(element, out ancestors);
        ancestors = new HashSet<DependencyObject>();
        return null;
    }

    private FrameworkElement? CollapseSiblingSettingsExpanders(System.Windows.Controls.Expander expanded)
    {
        FrameworkElement? ownerSection = FindSettingsOwnerSection(expanded, out var ancestors);
        if (_collapsingSettingsAccordion || ownerSection is null)
            return ownerSection;

        _collapsingSettingsAccordion = true;
        try
        {
            foreach (var other in EnumerateExpanders(ownerSection))
            {
                if (!ReferenceEquals(other, expanded) && !ancestors.Contains(other) && other.IsExpanded)
                    other.IsExpanded = false;
            }
        }
        finally
        {
            _collapsingSettingsAccordion = false;
        }
        return ownerSection;
    }

    private static IEnumerable<System.Windows.Controls.Expander> EnumerateExpanders(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is System.Windows.Controls.Expander exp)
                yield return exp;
            foreach (var nested in EnumerateExpanders(child))
                yield return nested;
        }
    }

    private void ApplyDesktopFontScale(double scale, DependencyObject root)
    {
        double newScale = Math.Clamp(scale, 0.5, 2.0);
        bool scaleChanged = Math.Abs(_desktopFontScale - newScale) > 1e-6;
        var elements = EnumerateVisualElements(root).ToArray();

        foreach (FrameworkElement element in elements)
        {
            if (_desktopFontBaseSizes.TryGetValue(element, out _) ||
                BindingOperations.IsDataBound(element, TextElement.FontSizeProperty))
            {
                continue;
            }

            var source = DependencyPropertyHelper.GetValueSource(element, TextElement.FontSizeProperty);
            double? lineHeight = element is TextBlock block && !double.IsNaN(block.LineHeight)
                ? block.LineHeight
                : null;

            // Let elements with inherited FontSize keep inheriting from their scaled ancestor.
            // Recording/overwriting them with a local value causes double-division when an ancestor
            // sets a local FontSize and has not been scaled yet (e.g. inside a collapsed Expander).
            if (source.BaseValueSource == BaseValueSource.Inherited)
            {
                if (lineHeight is double lh)
                    _desktopFontBaseSizes.Add(element, new FontSizeBaseline(double.NaN, lh));
                continue;
            }

            double currentSize = TextElement.GetFontSize(element);
            _desktopFontBaseSizes.Add(element, new FontSizeBaseline(currentSize, lineHeight));
        }

        foreach (FrameworkElement element in elements)
        {
            if (_desktopFontBaseSizes.TryGetValue(element, out FontSizeBaseline? baseline))
            {
                if (!double.IsNaN(baseline.BaseSize))
                    TextElement.SetFontSize(element, baseline.BaseSize * newScale);
                if (element is TextBlock block && baseline.LineHeight is double lineHeight)
                    block.LineHeight = lineHeight * newScale;
            }
        }

        if (ReferenceEquals(root, this) || scaleChanged)
        {
            foreach (var radioButton in NavigationItems.Children.OfType<System.Windows.Controls.RadioButton>())
            {
                radioButton.FontSize = 13 * newScale;
                radioButton.Padding = _configService.Current.HideNavigationMenuText
                    ? new Thickness(0, 12 * newScale, 0, 12 * newScale)
                    : new Thickness(16 * newScale, 12 * newScale, 16 * newScale, 12 * newScale);
            }

            ViewNavigation.ApplyControlWidths(newScale);
            ViewInventory.ApplyControlWidths(newScale);
            ViewActivity.ApplyControlWidths(newScale);
            ViewOperations.ApplyControlWidths(newScale);
            _settingsView?.ApplyControlWidths(newScale);

            _desktopFontScale = newScale;
            UpdateNavigationActionsColumns();
            if (PopupQuickTools?.Child is DependencyObject popupChild)
                ApplyDesktopFontScale(newScale, popupChild);
        }
        UpdateAllResponsiveSplits(root);
    }

    internal void ApplySettingsComboWidths(SettingsView sv)
    {
        SizeComboBoxToLongestItem(sv.CmbAlertVoice,
            sv.CmbAlertVoice.Items.OfType<SpeechVoiceOption>().Select(option => option.DisplayName));
        SizeComboBoxToLongestItem(sv.CmbSpeechQueueMode,
            sv.CmbSpeechQueueMode.Items.OfType<System.Windows.Controls.ComboBoxItem>().Select(item => item.Content as string ?? ""));
        SizeComboBoxToLongestItem(sv.CmbThemePresets,
            sv.CmbThemePresets.Items.OfType<ThemePresetOption>().Select(option => option.Name));
        UpdateWebUrlListHeight(sv.LstWebUrls.Items.Count);
    }

    private void ScaledTemplateText_Loaded(object sender, RoutedEventArgs e)
    {
        var text = (TextBlock)sender;
        if (!_desktopFontBaseSizes.TryGetValue(text, out FontSizeBaseline? baseline))
        {
            baseline = new FontSizeBaseline(text.FontSize, null);
            _desktopFontBaseSizes.Add(text, baseline);
        }
        text.FontSize = baseline.BaseSize * _desktopFontScale;
    }

    private static IEnumerable<FrameworkElement> EnumerateVisualElements(DependencyObject root)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is FrameworkElement element)
            {
                if (element.Visibility == Visibility.Collapsed)
                    continue;
                yield return element;
            }

            int childCount = VisualTreeHelper.GetChildrenCount(node);
            if (childCount == 0 && node is HeaderedContentControl { Header: DependencyObject headerObj })
            {
                stack.Push(headerObj);
                continue;
            }

            for (int i = childCount - 1; i >= 0; i--)
                stack.Push(VisualTreeHelper.GetChild(node, i));
        }
    }

    internal async void ChkHideNavigationMenuText_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Nav Menu Text Toggle", async () =>
        {
            if (_suppressEvents || _settingsView is not { } sv)
                return;

            bool hideText = sv.ChkHideNavigationMenuText.IsChecked == true;
            lock (ConfigService.StateSyncRoot)
                _configService.Current.HideNavigationMenuText = hideText;
            _configService.Save();
            ApplyNavigationMenuTextVisibility(hideText);
            await _webServer.BroadcastStateAsync();
        });

    internal void SldDesktopFontScale_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_settingsView is not { } sv)
            return;

        int percent = (int)Math.Round(sv.SldDesktopFontScale.Value);
        sv.TxtDesktopFontScale.Text = $"{percent} %";
        ApplyDesktopFontScalePercent(percent, fromSlider: true);
    }

    private void ApplyDesktopFontScalePercent(int percent, bool fromSlider)
    {
        if (_isExplicitExit || Dispatcher.HasShutdownStarted)
            return;
        percent = Math.Clamp(percent, 50, 200);
        if (_settingsView is { } sv)
        {
            sv.TxtDesktopFontScale.Text = $"{percent} %";
            if (!fromSlider)
                sv.SldDesktopFontScale.Value = percent;
        }
        _pendingFontScalePercent = percent;

        if (_suppressEvents)
        {
            ApplyDesktopFontScale(percent / 100d);
            return;
        }

        // Coalesce rapid Ctrl+Wheel / slider drags (45 ms) so WPF doesn't re-layout on every wheel tick
        if (_fontZoomApplyTimer is null)
        {
            _fontZoomApplyTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(45)
            };
            _fontZoomApplyTimer.Tick += (_, _) =>
            {
                _fontZoomApplyTimer.Stop();
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                ApplyDesktopFontScale(_pendingFontScalePercent / 100d);
            };
        }
        _fontZoomApplyTimer.Stop();
        _fontZoomApplyTimer.Start();

        // Debounce config.json disk writes (400 ms) so zooming never stalls on file I/O
        lock (ConfigService.StateSyncRoot)
            _configService.Current.DesktopFontScalePercent = percent;
        if (_fontZoomSaveTimer is null)
        {
            _fontZoomSaveTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(400)
            };
            _fontZoomSaveTimer.Tick += (_, _) =>
            {
                _fontZoomSaveTimer.Stop();
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                TrySaveConfig("Desktop Font Scale");
            };
        }
        _fontZoomSaveTimer.Stop();
        _fontZoomSaveTimer.Start();
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            _fontZoomWheelDelta = 0;
            DependencyObject? source = e.OriginalSource as DependencyObject;
            while (source is not null &&
                   source is not (System.Windows.Controls.DataGrid or System.Windows.Controls.ListBox or ScrollViewer or System.Windows.Controls.TextBox))
            {
                source = GetVisualParent(source);
            }

            if (source is FrameworkElement scrollableControl)
            {
                ScrollViewer? inner = scrollableControl switch
                {
                    ScrollViewer sv => sv,
                    System.Windows.Controls.TextBox tb when tb.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled =>
                        EnumerateVisualElements(tb).OfType<ScrollViewer>().FirstOrDefault(),
                    System.Windows.Controls.DataGrid or System.Windows.Controls.ListBox =>
                        EnumerateVisualElements(scrollableControl).OfType<ScrollViewer>().FirstOrDefault(),
                    _ => null
                };

                if (inner is not null)
                {
                    DependencyObject? parent = GetVisualParent(scrollableControl);
                    while (parent is not null && parent is not ScrollViewer)
                        parent = GetVisualParent(parent);

                    if (parent is ScrollViewer outer)
                    {
                        bool canScroll = scrollableControl is System.Windows.Controls.TextBox txtBox
                            ? txtBox.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled &&
                              txtBox.ExtentHeight > txtBox.ViewportHeight &&
                              (e.Delta > 0
                                  ? txtBox.VerticalOffset > 0
                                  : txtBox.VerticalOffset + txtBox.ViewportHeight < txtBox.ExtentHeight - 0.5)
                            : inner.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled &&
                              (e.Delta > 0
                                  ? inner.VerticalOffset > 0
                                  : inner.VerticalOffset < inner.ScrollableHeight);

                        if (!canScroll)
                        {
                            e.Handled = true;
                            outer.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
                            {
                                RoutedEvent = Mouse.MouseWheelEvent,
                                Source = outer
                            });
                        }
                    }
                }
            }
            return;
        }

        e.Handled = true;
        _fontZoomWheelDelta += e.Delta;
        int steps = _fontZoomWheelDelta / 120;
        _fontZoomWheelDelta %= 120;
        if (steps != 0)
        {
            int currentPercent = _settingsView is { } sv
                ? (int)Math.Round(sv.SldDesktopFontScale.Value)
                : Math.Clamp(_configService.Current.DesktopFontScalePercent, 50, 200);
            int nextPercent = Math.Clamp(currentPercent + steps * 5, 50, 200);
            if (_settingsView is not null)
                _settingsView.SldDesktopFontScale.Value = nextPercent;
            else
                ApplyDesktopFontScalePercent(nextPercent, fromSlider: false);
        }
    }

    private static DependencyObject? GetVisualParent(DependencyObject node) =>
        node is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(node)
            : (node as FrameworkContentElement)?.Parent;

    internal async void CmbNavigationMenuPosition_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        await RunUiAsync("Nav Menu Position", async () =>
        {
            if (_suppressEvents || _settingsView is not { } sv || sv.CmbNavigationMenuPosition.SelectedValue is not string position)
                return;

            ApplyNavigationMenuPosition(position);
            lock (ConfigService.StateSyncRoot)
                _configService.Current.NavigationMenuPosition = position;
            _configService.Save();
            await _webServer.BroadcastStateAsync();
        });


    private void OnShipStateUpdated(ShipState state)
    {
        if (Dispatcher.HasShutdownStarted)
            return;

        lock (_shipUiUpdateLock)
        {
            _pendingShipUiState = state;
            if (_shipUiUpdateQueued)
                return;
            _shipUiUpdateQueued = true;
        }

        BeginUiDispatch(() =>
        {
            ShipState? latest;
            lock (_shipUiUpdateLock)
            {
                latest = _pendingShipUiState;
                _pendingShipUiState = null;
                _shipUiUpdateQueued = false;
            }

            if (latest != null)
                UpdateShipUi(latest);
        });
    }


    private void GridMaterials_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_materialsRefreshDeferred || _isExplicitExit || Dispatcher.HasShutdownStarted)
            return;
        if (ViewInventory.GridMaterials.IsKeyboardFocusWithin)
            return;
        _materialsRefreshDeferred = false;
        var s = _fileWatcher.State;
        var targetMaterials = s.HasMaterialsTelemetry ? s.MaterialsInventory : null;
        if (!ReferenceEquals(ViewInventory.GridMaterials.ItemsSource, targetMaterials))
        {
            ViewInventory.GridMaterials.ItemsSource = targetMaterials;
            ApplyMaterialFilters();
        }
    }

    private void UpdateShipUi(ShipState rawState)
    {
        if (_isExplicitExit || Dispatcher.HasShutdownStarted)
            return;
        var privacy = GetDesktopPrivacyFlags();
        _activeTickPrivacy = privacy;
        try
        {
        UpdateBulkSalesTaxUi(rawState);
        ShipState s = _streamerPrivacy.CreateSanitizedSnapshot(rawState, "desktop");
        UpdateDashboardUi(s);
        UpdateFlightUi(s);

        static (int, string, string, double, double, bool) RouteRowKey(RouteWaypoint row) =>
            (row.Index, row.StarSystem, row.StarClass, row.StepDistanceLy, row.DistanceFromStartLy, row.IsCurrentSystem);
        if (ViewNavigation.GridNavRoute.ItemsSource is not IReadOnlyList<RouteWaypoint> currentRoute ||
            (!ReferenceEquals(currentRoute, s.NavRoute) &&
             (currentRoute.Count != s.NavRoute.Count ||
              !currentRoute.Select(RouteRowKey).SequenceEqual(s.NavRoute.Select(RouteRowKey)))))
            ViewNavigation.GridNavRoute.ItemsSource = s.NavRoute;

        // Cargo and Journal
        if (!ReferenceEquals(ViewInventory.GridCargo.ItemsSource, s.CargoInventory))
            ViewInventory.GridCargo.ItemsSource = s.CargoInventory;

        UpdateSarCargoSummaryUi(s);

        var targetMaterials = s.HasMaterialsTelemetry ? s.MaterialsInventory : null;
        if (!ReferenceEquals(ViewInventory.GridMaterials.ItemsSource, targetMaterials))
        {
            if (ViewInventory.GridMaterials.IsKeyboardFocusWithin)
            {
                _materialsRefreshDeferred = true;
            }
            else
            {
                _materialsRefreshDeferred = false;
                ViewInventory.GridMaterials.ItemsSource = targetMaterials;
                ApplyMaterialFilters();
            }
        }
        UpdateMaterialTraderSummary(s);
        UpdateShipLockerUi(s);
        UpdateEngineersUi(s);
        UpdateMiningUi(s);
        UpdateTargetAndCombatUi(s);
        UpdateCarrierAdvancedUi(s);
        UpdateLandingPadUi(s);
        UpdateOverlayAndDeckLiveUi(s);
        UpdateCarrierCountdownAndRunway(s);
        UpdateMissionsGroupedSummary(s);
        UpdateCargoTradeProfitUi(s);
        UpdateEngineeringWishlistUi(s);
        UpdateFrontierCapiDataUi(s);
        UpdateBgsAndSystemNoteUi(s, rawState);
        UpdatePowerplayTacticalUi(_powerplayTactical.GetSnapshot(privacy.HideLocation));
        UpdateWingSyncUi(_wingSync.GetSnapshot(privacy.HideLocation, privacy.HideTargetsAndCmdr));
        UpdateAutonomyAndRebuyUi(_shipAutonomy.Current, _rebuyAudit.GetSnapshot(privacy.HideCredits));
        UpdateShipIntegrityUi(_shipIntegrity.Current);
        UpdateAsteroidRespawnsUi();
        UpdateCommsHubUi();
        UpdateSynthesisAdvisorUi(s);
        UpdateNotorietyUi();
        UpdateSlfCrewUi();
        UpdateCombatPostMortemUi();
        UpdateBuckyballTimerUi();
        UpdateUnlockRoadmapUi(s);
        UpdateAfkGuardianUi();
        UpdateJumpSandboxUi(s);
        UpdateStationQuickFlipUi(s);
        UpdatePadSizeGuardUi(s);
        UpdateCadetTutorUi();
        UpdateCqcTrackerUi();
        UpdateCodexTrackerUi();
        UpdateLoreRadarUi();
        UpdateEmergencyRescueAndCanopyUi(s, _canopyBreach.GetSnapshot(privacy.HideLocation));
        UpdateGroundCzUi(_groundCz.GetSnapshot(privacy.HideLocation, privacy.HideCredits));
        UpdateFlightChecklistUi(_flightChecklist.Current);
        UpdateOutfittingComparatorUi(_outfittingComparator.GetSnapshot(privacy.HideLocation));
        UpdateSessionStatsUi(s);
        AdvanceSpanshRouteOnSystemChange(rawState);
        UpdateRouteStarMapUi(s);
        UpdateBoxelSurveyUi(s);
        UpdateSurfaceSiteTacticalUi(s);
        ApplyNearbyRareGoodsToUi();
        RefreshPluginWidgetsUi(s);
        RefreshHardwareStatusUi(s);
        UpdateSurfaceNavigationUi(s);
        RefreshNavigationDeckBadges();
        RefreshInventoryDeckBadges();
        RefreshOperationsAndActivityDeckBadges();
        UpdateAvionicsVisuals(s);
        _cockpitRadio.SetCombatDucked(s.IsInDanger || s.BeingInterdicted);
        if (s.FsdJump && !_wasInFsdJump)
            _cockpitRadio.TriggerWitchspaceStatic();
        _wasInFsdJump = s.FsdJump;
        if (_configService.Current.EnableGalpedia && rawState.Docked && !string.IsNullOrWhiteSpace(rawState.StationName))
        {
            if (!privacy.HideLocation && !(privacy.HideCarrier && GalpediaService.IsFleetCarrierName(rawState.StationName)))
                _galpedia.RequestAutoLookup(rawState.StationName, _uiLanguage);
        }
        UpdateMaterialsStatus(s);

        int currentMinute = DateTimeOffset.Now.Minute;
        if (!ReferenceEquals(ViewOperations.GridMissions.ItemsSource, s.ActiveMissions))
        {
            ViewOperations.GridMissions.ItemsSource = s.ActiveMissions;
            _lastMissionRefreshMinute = currentMinute;
        }
        else if (s.ActiveMissions.Count > 0 && currentMinute != _lastMissionRefreshMinute)
        {
            _lastMissionRefreshMinute = currentMinute;
            System.Windows.Data.CollectionViewSource.GetDefaultView(ViewOperations.GridMissions.ItemsSource)?.Refresh();
        }

        if (!ReferenceEquals(ViewOperations.GridPassengers.ItemsSource, s.PassengerManifest))
            ViewOperations.GridPassengers.ItemsSource = s.PassengerManifest;
        UpdatePassengerAdvisorUi(s);
        if (!ReferenceEquals(ViewInventory.GridMarket.ItemsSource, s.Market.Items))
            UpdateMarketUi(s);
        if (!ReferenceEquals(ViewInventory.GridOutfitting.ItemsSource, s.Outfitting.Items))
            ViewInventory.GridOutfitting.ItemsSource = s.Outfitting.Items;
        if (!ReferenceEquals(ViewInventory.GridShipyard.ItemsSource, s.Shipyard.Items))
            ViewInventory.GridShipyard.ItemsSource = s.Shipyard.Items;
        if (!ReferenceEquals(_lastProfileSource, s.CommanderProfile))
            UpdateProfileUi(s);
        UpdateOperationsStatus(s);
        if (!ReferenceEquals(ViewOperations.GridColonisationResources.ItemsSource, s.Colonisation.Resources))
            ViewOperations.GridColonisationResources.ItemsSource = s.Colonisation.Resources;

        if (!ReferenceEquals(_lastRecentEventsSource, s.RecentEvents))
            UpdateJournalUi(s);
        if (!ReferenceEquals(_lastExplorationBodiesSource, s.ExplorationBodies))
            UpdateExplorationUi(s);
        if (_lastCarrierState is not { } carrierKey ||
            !ReferenceEquals(carrierKey.Source, s.Carrier) ||
            !string.Equals(carrierKey.Language, _uiLanguage, StringComparison.Ordinal))
            UpdateCarrierUi(s);
        }
        finally
        {
            _activeTickPrivacy = null;
        }
    }

    private static readonly FrozenSet<string> ExplorationJournalEventTypes = FrozenSet.ToFrozenSet(
    [
        "FSSDiscoveryScan",
        "FSSAllBodiesFound",
        "SAAScanComplete",
        "ScanOrganic",
        "CodexEntry",
        "SellExplorationData",
        "MultiSellExplorationData"
    ], StringComparer.Ordinal);

    private void UpdateJournalUi(ShipState s)
    {
        _lastRecentEventsSource = s.RecentEvents;
        var journalSelected = (ViewActivity.GridJournal.SelectedItem as JournalEntryView)?.Entry;
        var explorationSelected = (ViewActivity.GridExplorationEvents.SelectedItem as JournalEntryView)?.Entry;
        var rows = s.RecentEvents.Select(entry => JournalTranslations.Present(entry, _uiLanguage)).ToList();
        if (!_viewingHistoricalJournal)
        {
            ViewActivity.GridJournal.ItemsSource = rows;
            ViewActivity.GridJournal.SelectedItem = rows.FirstOrDefault(row => ReferenceEquals(row.Entry, journalSelected));
        }
        var explorationRows = rows
            .Where(entry => ExplorationJournalEventTypes.Contains(entry.EventType))
            .ToList();
        if (ViewActivity.GridExplorationEvents.ItemsSource is not IReadOnlyList<JournalEntryView> curExpRows ||
            curExpRows.Count != explorationRows.Count ||
            !curExpRows.Select(static r => r.Entry).SequenceEqual(explorationRows.Select(static r => r.Entry)))
        {
            ViewActivity.GridExplorationEvents.ItemsSource = explorationRows;
            ViewActivity.GridExplorationEvents.SelectedItem = explorationRows.FirstOrDefault(row => ReferenceEquals(row.Entry, explorationSelected));
        }
        var explorationText = ExplorationTranslations.ForLanguage(_uiLanguage);
        ViewActivity.TxtExplorationEventsStatus.Text = explorationRows.Count == 0
            ? explorationText["milestonesEmpty"]
            : string.Format(explorationText["milestonesCount"], explorationRows.Count);
    }

    /// <summary>
    /// Updates the bottom status bar text and color semantics, optionally mirroring to the Web HUD.
    /// </summary>
    internal void SetStatusBarMessage(string message) =>
        SetStatusBarMessage(message, mirrorToWeb: true);

    /// <summary>
    /// Updates the bottom status bar text and color semantics with optional Web HUD mirroring.
    /// </summary>
    internal void SetStatusBarMessage(string message, bool mirrorToWeb)
    {
        if (TxtStatusBarLeft is null || string.IsNullOrWhiteSpace(message))
            return;
        TxtStatusBarLeft.Text = message;
        TxtStatusBarLeft.ToolTip = message;
        if (message.StartsWith("⚠", StringComparison.Ordinal))
            TxtStatusBarLeft.SetResourceReference(TextBlock.ForegroundProperty, "HudDangerBrush");
        else if (message.StartsWith("✓", StringComparison.Ordinal) || message.StartsWith("⬆", StringComparison.Ordinal))
            TxtStatusBarLeft.SetResourceReference(TextBlock.ForegroundProperty, "HudOkBrush");
        else
            TxtStatusBarLeft.SetResourceReference(TextBlock.ForegroundProperty, "HudMutedBrush");
        if (mirrorToWeb)
            _webServer?.SetStatusBarMessage(message);
    }

}

