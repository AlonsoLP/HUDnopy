// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/WebServer/WebServerService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Embedded Kestrel HTTPS/WebSocket server powering the local Web HUD and remote controls.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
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
using HUDnopy.Services.Mcp;

namespace HUDnopy.Services;

/// <summary>
/// Embedded Kestrel HTTPS/WebSocket server powering the local Web HUD and remote controls.
/// </summary>
public sealed record WebNetworkInterfaceOption(string Id, string DisplayName, IPAddress[] Addresses);

public partial class WebServerService : IDisposable
{
    private static readonly JsonSerializerOptions CamelCaseJsonOptions = HttpClientHeaderDefaults.CamelCaseJsonOptions;
    private static readonly PreSerializedJson StaticEngineeringCatalog = PreSerializedJson.From(
        EngineeringWishlistService.Catalog
            .Select(static b => new WebEngineeringCatalogItemDto { Id = b.Id, DisplayName = b.DisplayName })
            .ToArray(),
        WebSnapshotJsonContext.Default.WebEngineeringCatalogItemDtoArray);
    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly BindingsService _bindingsService;
    private readonly InputSimulatorService _inputSimulator;
    private readonly AlertService _alertService;
    private readonly SpanshSystemDataService _spanshSystemDataService;
    private readonly AiCopilotService _aiCopilot;
    private readonly GalaxyStatusService _galaxyStatus;
    private GalnetArticlesCache? _cachedGalnetArticles;
    private readonly GalnetService _galnetService;
    private readonly EliteBgsWatchlistService? _eliteBgsWatchlist;
    private readonly ArdentMarketService? _ardentMarket;
    private readonly EdastroCanonnService? _edastroCanonn;
    private readonly CommunitySyncService? _communitySync;
    private readonly AlertSpeechService? _alertSpeech;
    private readonly FrontierCapiService? _frontierCapi;
    private readonly DiscordIntegrationService? _discord;
    private CockpitRadioService? _cockpitRadio;

    public CockpitRadioService? CockpitRadio
    {
        get => _cockpitRadio;
        set
        {
            lock (_radioEventLock)
            {
                if (ReferenceEquals(_cockpitRadio, value))
                    return;
                if (_cockpitRadio is not null && _radioSubscribed)
                {
                    _radioSubscribed = false;
                    _cockpitRadio.StatusChanged -= OnRadioStatusChanged;
                }
                _cockpitRadio = value;
                if (_cockpitRadio is not null && _radioTimerActive && Volatile.Read(ref _disposed) == 0)
                {
                    _radioSubscribed = true;
                    _cockpitRadio.StatusChanged += OnRadioStatusChanged;
                }
            }
        }
    }

    /// <summary>
    /// Tracks whether the desktop COVAS hands-free microphone mode is currently active so the Web HUD can synchronize touch UI hints.
    /// </summary>
    public bool IsDesktopAiHandsFreeActive { get; set; }
    public event Action? VoiceMacrosUpdated;

    /// <summary>
    /// Snapshot of a currently connected Web HUD WebSocket client for management in Settings.
    /// </summary>
    public sealed record WebClientInfo(Guid Id, string RemoteAddress, string DeviceLabel, DateTimeOffset ConnectedAtUtc);

    private sealed class WebSocketClient(WebSocket socket, string remoteAddress, string deviceLabel, string? sessionToken)
    {
        private byte[]? _pendingState;
        private readonly ConcurrentQueue<byte[]> _pendingTtsClips = new();
        private byte[]? _pendingRadioSpectrum;
        private byte[]? _pendingAiSpectrum;
        private int _wakeSignaled;
        private int _outboundCompleted;
        private readonly SemaphoreSlim _outboundSignal = new(0, 1);

        public WebSocket Socket { get; } = socket;
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public CancellationTokenSource DisconnectCts { get; } = new();
        public string RemoteAddress { get; } = remoteAddress;
        public string DeviceLabel { get; } = deviceLabel;
        public string? SessionToken { get; } = sessionToken;
        public DateTimeOffset ConnectedAtUtc { get; } = DateTimeOffset.UtcNow;

        public void EnqueueState(byte[] bytes)
        {
            if (Volatile.Read(ref _outboundCompleted) != 0)
                return;
            Interlocked.Exchange(ref _pendingState, bytes);
            SignalWake();
        }

        public void EnqueueRadioSpectrum(byte[] bytes)
        {
            if (Volatile.Read(ref _outboundCompleted) != 0)
                return;
            Interlocked.Exchange(ref _pendingRadioSpectrum, bytes);
            SignalWake();
        }

        public void EnqueueAiSpectrum(byte[] bytes)
        {
            if (Volatile.Read(ref _outboundCompleted) != 0)
                return;
            Interlocked.Exchange(ref _pendingAiSpectrum, bytes);
            SignalWake();
        }

        public void EnqueueTtsClip(byte[] bytes)
        {
            if (Volatile.Read(ref _outboundCompleted) != 0)
                return;
            _pendingTtsClips.Enqueue(bytes);
            while (_pendingTtsClips.Count > MaxTtsClips && _pendingTtsClips.TryDequeue(out _)) { }
            SignalWake();
        }

        public byte[]? TakeNextOutbound() =>
            Interlocked.Exchange(ref _pendingState, null)
            ?? (_pendingTtsClips.TryDequeue(out byte[]? clip) ? clip : null)
            ?? Interlocked.Exchange(ref _pendingRadioSpectrum, null)
            ?? Interlocked.Exchange(ref _pendingAiSpectrum, null);

        public bool IsOutboundCompleted => Volatile.Read(ref _outboundCompleted) != 0;

        public void PrepareToWait()
        {
            while (_outboundSignal.Wait(0)) { }
            Interlocked.Exchange(ref _wakeSignaled, 0);
        }

        public Task WaitForOutboundAsync(CancellationToken ct) => _outboundSignal.WaitAsync(ct);

        public void CompleteOutbound()
        {
            if (Interlocked.Exchange(ref _outboundCompleted, 1) == 0)
            {
                Interlocked.Exchange(ref _pendingState, null);
                while (_pendingTtsClips.TryDequeue(out _)) { }
                Interlocked.Exchange(ref _pendingRadioSpectrum, null);
                Interlocked.Exchange(ref _pendingAiSpectrum, null);
                if (Interlocked.Exchange(ref _wakeSignaled, 1) == 0)
                {
                    try { _outboundSignal.Release(); }
                    catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException) { }
                }
            }
        }

        private void SignalWake()
        {
            if (Volatile.Read(ref _outboundCompleted) != 0)
                return;
            if (Interlocked.CompareExchange(ref _wakeSignaled, 1, 0) == 0)
            {
                try { _outboundSignal.Release(); }
                catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException) { }
            }
        }
    }

    private static string NormalizeRemoteIp(IPAddress? address)
    {
        if (address is null)
            return "unknown";
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString();
    }

    public static bool IsLoopbackIp(string? ip) =>
        !string.IsNullOrWhiteSpace(ip) &&
        IPAddress.TryParse(ip.Trim(), out var parsed) &&
        IPAddress.IsLoopback(parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4() : parsed);

    private static string ParseFriendlyDeviceLabel(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
            return "Web HUD";

        string os = userAgent.Contains("Android", StringComparison.OrdinalIgnoreCase) ? "Android"
            : userAgent.Contains("iPad", StringComparison.OrdinalIgnoreCase) ? "iPadOS"
            : userAgent.Contains("iPhone", StringComparison.OrdinalIgnoreCase) ? "iOS"
            : userAgent.Contains("Windows", StringComparison.OrdinalIgnoreCase) ? "Windows"
            : userAgent.Contains("Macintosh", StringComparison.OrdinalIgnoreCase) || userAgent.Contains("Mac OS", StringComparison.OrdinalIgnoreCase) ? "macOS"
            : userAgent.Contains("Linux", StringComparison.OrdinalIgnoreCase) ? "Linux"
            : "Device";

        string browser = userAgent.Contains("Edg/", StringComparison.OrdinalIgnoreCase) ? "Edge"
            : userAgent.Contains("OPR/", StringComparison.OrdinalIgnoreCase) ? "Opera"
            : userAgent.Contains("Firefox/", StringComparison.OrdinalIgnoreCase) ? "Firefox"
            : userAgent.Contains("Chrome/", StringComparison.OrdinalIgnoreCase) ? "Chrome"
            : userAgent.Contains("Safari/", StringComparison.OrdinalIgnoreCase) ? "Safari"
            : "Browser";

        return $"{os} · {browser}";
    }

    private sealed class PrecompressedAsset
    {
        public byte[] Raw { get; }
        private readonly Lazy<byte[]> _brotli;
        private readonly Lazy<byte[]> _gzip;
        public byte[] Brotli => _brotli.Value;
        public byte[] Gzip => _gzip.Value;
        public string ContentType { get; }

        public PrecompressedAsset(string text, string contentType)
        {
            ContentType = contentType;
            Raw = Encoding.UTF8.GetBytes(text);
            _brotli = new Lazy<byte[]>(() => Compress(Raw, static s => new BrotliStream(s, CompressionLevel.Optimal, leaveOpen: true)));
            _gzip = new Lazy<byte[]>(() => Compress(Raw, static s => new GZipStream(s, CompressionLevel.Optimal, leaveOpen: true)));
        }

        private static byte[] Compress(byte[] input, Func<Stream, Stream> factory)
        {
            using var ms = new MemoryStream();
            using (var cs = factory(ms))
                cs.Write(input, 0, input.Length);
            return ms.ToArray();
        }

        public Task WriteAsync(HttpContext context)
        {
            context.Response.ContentType = ContentType;
            context.Response.Headers.Vary = "Accept-Encoding";
            string accept = context.Request.Headers.AcceptEncoding.ToString();
            byte[] payload;
            if (AcceptsEncoding(accept, "br"))
            {
                context.Response.Headers.ContentEncoding = "br";
                payload = Brotli;
            }
            else if (AcceptsEncoding(accept, "gzip"))
            {
                context.Response.Headers.ContentEncoding = "gzip";
                payload = Gzip;
            }
            else
            {
                payload = Raw;
            }
            context.Response.ContentLength = payload.Length;
            return context.Response.Body.WriteAsync(payload, context.RequestAborted).AsTask();
        }
    }

    private static bool AcceptsEncoding(string? acceptHeader, string encoding)
    {
        if (string.IsNullOrWhiteSpace(acceptHeader))
            return false;
        ReadOnlySpan<char> span = acceptHeader.AsSpan();
        while (!span.IsEmpty)
        {
            int comma = span.IndexOf(',');
            ReadOnlySpan<char> segment = (comma >= 0 ? span[..comma] : span).Trim();
            span = comma >= 0 ? span[(comma + 1)..] : ReadOnlySpan<char>.Empty;
            if (segment.IsEmpty)
                continue;
            int semi = segment.IndexOf(';');
            ReadOnlySpan<char> name = (semi >= 0 ? segment[..semi] : segment).Trim();
            if (!name.Equals(encoding.AsSpan(), StringComparison.OrdinalIgnoreCase))
                continue;
            if (semi < 0)
                return true;
            bool rejected = false;
            ReadOnlySpan<char> parameters = segment[(semi + 1)..];
            while (!parameters.IsEmpty)
            {
                int nextSemi = parameters.IndexOf(';');
                ReadOnlySpan<char> param = (nextSemi >= 0 ? parameters[..nextSemi] : parameters).Trim();
                parameters = nextSemi >= 0 ? parameters[(nextSemi + 1)..] : ReadOnlySpan<char>.Empty;
                int eq = param.IndexOf('=');
                if (eq <= 0)
                    continue;
                ReadOnlySpan<char> key = param[..eq].Trim();
                ReadOnlySpan<char> val = param[(eq + 1)..].Trim();
                if (key.Equals("q".AsSpan(), StringComparison.OrdinalIgnoreCase) &&
                    double.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double q) &&
                    q <= 0.0)
                {
                    rejected = true;
                    break;
                }
            }
            if (!rejected)
                return true;
        }
        return false;
    }

    /// <summary>Ordered allowlist of modular ES module files served under <c>/js/</c>.</summary>
    internal static readonly string[] JsModuleFiles =
    [
        "state.js",
        "utils.js",
        "audio-radio.js",
        "ws.js",
        "covas.js",
        "ops-tactical.js",
        "ops-exploration.js",
        "operations.js",
        "detail-popup.js",
        "avionics-maps.js",
        "ops-immersion.js",
        "render-helpers.js",
        "render-panels.js",
        "render-exploration.js",
        "render-operations.js",
        "render-core.js",
        "layout-editor.js",
        "subtabs.js"
    ];

    private sealed record StaticAssetBundle(
        PrecompressedAsset Html,
        PrecompressedAsset Css,
        PrecompressedAsset Js,
        FrozenDictionary<string, PrecompressedAsset> JsModules,
        PrecompressedAsset? SwJs,
        PrecompressedAsset? IconSvg,
        PrecompressedAsset? ObsHtml,
        PrecompressedAsset? ObsJs,
        FrozenDictionary<string, byte[]> PngIcons);
    private sealed record ManifestAssetCache(string AccentHex, PrecompressedAsset Asset);
    private sealed record GalnetArticlesCache(IReadOnlyList<GalnetArticle>? Source, PreSerializedJson SerializedViews);
    private sealed record SpanshViewCache(SpanshSystemDataState? Source, string Language, SpanshSystemDisplay View);
    private sealed record CarrierViewCache(CarrierState? Source, string Language, CarrierDisplay View);
    private sealed record MarketFlagsCache(IReadOnlyList<MarketCommodityItem>? Source, string Language, string[] Flags);
    private sealed record ExplorationBodiesCache(IReadOnlyList<ExplorationBodyItem>? Source, string Language, ExplorationBodyView[] Views);
    private sealed record ProfileCache(IReadOnlyList<ProfileValueItem>? Source, string Language, ProfileValueView[] Views);
    private sealed record JournalEventsCache(IReadOnlyList<JournalEntryItem>? Source, string Language, JournalEntryView[] Views);
    private sealed record SystemMapCache(IReadOnlyList<ExplorationBodyItem>? Source, string System, PreSerializedJson? SerializedView);
    private sealed record LoadoutLinksCache(string? LoadoutJson, PreSerializedJson? SerializedLinks);
    private sealed record WishlistCache(IReadOnlyList<MaterialItem>? Mats, IReadOnlyList<BackpackItem>? Backpack, IReadOnlyList<BackpackItem>? Locker, string[] Blueprints, IReadOnlyList<WishlistMaterialRow> Rows, PreSerializedJson SerializedRows);
    private sealed record CargoStatesCache(IReadOnlyList<CargoItem>? Source, string Language, string[] States);
    private sealed record MissionsViewCache(IReadOnlyList<MissionItem>? Source, string Language, long MinuteEpoch, WebMissionViewDto[] Views);
    private sealed record PassengersViewCache(IReadOnlyList<PassengerItem>? Source, string Language, string[] Expiries, string[] Types);
    private sealed record BackpackTypesCache(IReadOnlyList<BackpackItem>? Source, string Language, string[] Types);
    private sealed record SnapshotStatusesCache(MarketSnapshot? Market, OutfittingSnapshot? Outfitting, ShipyardSnapshot? Shipyard, ColonisationSnapshot? Colonisation, string Language, string MarketStatus, string OutfittingStatus, string ShipyardStatus, string ConstructionStatus, string ConstructionProgress);
    private sealed record UnifiedFactionsCache(IReadOnlyList<SystemFactionItem>? Source, IReadOnlyList<EliteBgsFactionWatchItem>? Watchlist, string CurrentSystem, PreSerializedJson SerializedRows);
    private sealed record UnifiedStationsCache(SpanshSystemSnapshot? Spansh, string CurrentSystem, string StationName, bool Docked, string DockedStationType, string DockedStationEconomy, string AssignedType, string Economy, string BodyName, MarketSnapshot? Market, OutfittingSnapshot? Outfitting, ShipyardSnapshot? Shipyard, PreSerializedJson SerializedRows);
    private sealed record UnifiedOnFootCache(IReadOnlyList<BackpackItem>? Backpack, IReadOnlyList<BackpackItem>? Locker, IReadOnlyList<WishlistMaterialRow>? WishlistRows, PreSerializedJson SerializedRows);
    private sealed record UnifiedCarrierCache(IReadOnlyList<CarrierCargoItem>? Cargo, IReadOnlyList<CarrierMarketOrderItem>? Orders, PreSerializedJson SerializedRows);
    private sealed record EvalConfigCache(
        long Revision,
        string Language,
        int HeaderModulesCount,
        string MiningTargetMinerals,
        int MiningMinPercent,
        string MiningTargetCores,
        int EnableFlagsMask,
        string EdsmApiKey,
        string InaraApiKey,
        string DiscordWebhookUrl,
        AppConfig EvalConfig);
    private sealed record DashboardLayoutCache(
        long Revision,
        string Preset,
        int OrderCount,
        int HiddenCount,
        int WideCount,
        WebDashboardLayoutDto Layout);
    private sealed record RadioStationListsCache(CockpitRadioService? Radio, long Revision, int CustomCount, int FavCount, string Signature, PreSerializedJson SerializedStations, PreSerializedJson SerializedPresets);
    private sealed record ScreenshotsSnapshotCache(ScreenshotManagerService? Source, long Version, ProcessedScreenshotItem[] Items);
    private sealed record LogbookSnapshotCache(CommanderLogbookService? Source, long Version, CommanderLogbookEntry[] Items);
    private sealed record BulkSalesTaxCache(bool Docked, string DockedStationType, string StationName, MarketSnapshot? Market, IReadOnlyList<CargoItem>? Cargo, bool HideLocation, BulkSalesTaxSnapshot Snapshot);
    private sealed record AstrophotographyCache(IReadOnlyList<ExplorationBodyItem>? Bodies, string CurrentSystem, long MinuteEpoch, string Language, bool HideLocation, AstrophotographySnapshot Snapshot);
    private sealed record StationQuickFlipCache(MarketSnapshot? Market, IReadOnlyList<ShipModuleItem>? ShipModules, int CargoCapacity, int CargoUsed, string StationName, string Language, bool HideLocation, StationQuickFlipSnapshot Snapshot);
    private sealed record PadSizeGuardCache(string ShipType, string ShipTypeInternal, string DestinationName, string DestinationSystem, string AssignedStation, string AssignedType, string CurrentSystem, IReadOnlyList<MissionItem>? Missions, SpanshSystemSnapshot? Spansh, string Language, bool HideLocation, PadSizeGuardSnapshot Snapshot);
    private sealed record ExobiologyGuideCache(string? Species, string? Genus, IReadOnlyList<ExplorationBodyItem>? Bodies, WebExobiologyGuideDto? View);
    private sealed record ActiveSpanshRouteCache(SpanshRouteWaypoint[] Source, PreSerializedJson Serialized);
    private sealed record UnlockRoadmapCache(IReadOnlyList<MaterialItem>? Mats, IReadOnlyList<CargoItem>? Cargo, IReadOnlyList<BackpackItem>? Locker, IReadOnlyList<BackpackItem>? Backpack, IReadOnlyList<EngineerProgressItem>? Engineers, bool HasCredits500k, bool HasBounty100k, string Language, PreSerializedJson Serialized);
    private sealed record SynthesisAdvisorCache(IReadOnlyList<MaterialItem>? Mats, bool IsLowDensityOrEdge, string Language, PreSerializedJson Serialized);
    private sealed record StoredModulesAnalysisCache(IReadOnlyList<StoredModuleItem>? Modules, string System, string Station, bool Docked, string? CarrierCallsign, bool HideLocation, string Language, PreSerializedJson Serialized);
    private sealed record PassengerAdvisorCache(IReadOnlyList<ShipModuleItem>? ShipModules, IReadOnlyList<PassengerItem>? Manifest, double[]? StarPos, IReadOnlyList<RouteWaypoint>? NavRoute, long MinuteEpoch, bool HideLocation, string Language, PreSerializedJson Serialized);
    private sealed record ResolvedDeckCache(long Revision, bool UseCustom, bool HideUnassigned, string Language, int ActiveMask, int TabCount, List<ResolvedDeckTab> Tabs, PreSerializedJson SerializedTabs);
    private sealed record BoxelViewCache(string System, bool HeliumRich, int RecentCount, WebBoxelViewDto? View);
    private sealed record BindingsProjectionCache(IReadOnlyList<GameBinding>? Source, long Revision, PreSerializedJson SerializedItems);
    private sealed record VoiceMacrosCache(long Revision, int Count, VoiceMacroDefinition[] Macros);
    private sealed record BannerAlertIdsCache(long Revision, int Count, string[] Ids);
    private sealed record BlueprintsCache(long Revision, int Count, string[] Items);
    private sealed record SurfaceBookmarksCache(long Revision, int Count, SurfaceBookmarkItem[] Items);
    private sealed record LanguageBundleCache(
        string Language,
        PreSerializedJson DeckTranslations,
        PreSerializedJson SectionTranslations,
        PreSerializedJson NavigationTranslations,
        PreSerializedJson DashboardTranslations,
        PreSerializedJson CoreAlertTranslations,
        PreSerializedJson TableHeaders,
        PreSerializedJson MaterialTranslations,
        PreSerializedJson FlightTranslations,
        PreSerializedJson OperationsTranslations,
        PreSerializedJson ExplorationTranslations,
        PreSerializedJson InputTranslations,
        PreSerializedJson LanguageSettings,
        PreSerializedJson DetailPopup,
        PreSerializedJson UiTranslations,
        string ReadyStatusText,
        string DefaultProfileLabel);

    private static StaticAssetBundle? _cachedStaticAssets;
    private static string? _cachedManifestTemplate;
    private static ManifestAssetCache? _cachedManifestAsset;

    private static PrecompressedAsset? TryLoadOptionalWebAsset(string webDir, string fileName, string contentType)
    {
        string path = Path.Combine(webDir, fileName);
        if (!File.Exists(path))
            return null;
        return new PrecompressedAsset(File.ReadAllText(path, Encoding.UTF8), contentType);
    }

    private static StaticAssetBundle GetOrLoadPrecompressedAssets()
    {
        if (Volatile.Read(ref _cachedStaticAssets) is { } existing)
            return existing;
        var jsModules = JsModuleFiles.ToFrozenDictionary(
            file => file,
            file => new PrecompressedAsset(WebUiDocument.LoadJsModule(file), "application/javascript; charset=utf-8"),
            StringComparer.Ordinal);
        string webDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Web");
        var pngIcons = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (string pngName in new[] { "icon-192.png", "icon-512.png", "apple-touch-icon.png" })
        {
            string pngPath = Path.Combine(webDir, pngName);
            if (File.Exists(pngPath))
                pngIcons[pngName] = File.ReadAllBytes(pngPath);
        }
        var created = new StaticAssetBundle(
            new PrecompressedAsset(WebUiDocument.Load(), "text/html; charset=utf-8"),
            new PrecompressedAsset(WebUiDocument.LoadAsset("styles.css"), "text/css; charset=utf-8"),
            new PrecompressedAsset(WebUiDocument.LoadAsset("app.js"), "application/javascript; charset=utf-8"),
            jsModules,
            TryLoadOptionalWebAsset(webDir, "sw.js", "application/javascript; charset=utf-8"),
            TryLoadOptionalWebAsset(webDir, "icon.svg", "image/svg+xml; charset=utf-8"),
            TryLoadOptionalWebAsset(webDir, "obs-overlay.html", "text/html; charset=utf-8"),
            TryLoadOptionalWebAsset(webDir, "obs-overlay.js", "application/javascript; charset=utf-8"),
            pngIcons.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase));
        Volatile.Write(ref _cachedStaticAssets, created);
        return created;
    }

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly Lock _wsSlotLock = new();
    private readonly Dictionary<string, int> _wsCountByIp = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _hwCountByIp = new(StringComparer.OrdinalIgnoreCase);
    private int _wsActiveCount;
    private int _hwActiveCount;
    private int _disposed;
    private int _hasCertLease;
    private WebApplication? _app;
    private CancellationTokenSource? _cts;
    private readonly ConcurrentDictionary<Guid, WebSocketClient> _sockets = new();
    private readonly ConcurrentDictionary<Guid, WebSocketClient> _hardwareSockets = new();
    private byte[]? _lastHardwareBroadcastBytes;
    private readonly ConcurrentDictionary<string, byte> _blockedIps = new(StringComparer.OrdinalIgnoreCase);
    private byte[]? _lastBroadcastBytes;
    private long _stateRevision;
    private long _lastBroadcastRevision = -1;
    private int _broadcastRequested;
    private int _broadcastRunning;
    private bool _radioTimerActive;
    private long _clientErrorWindowMinute;
    private int _clientErrorWindowCount;
    private SpanshViewCache? _cachedSpanshView;
    private CarrierViewCache? _cachedCarrierView;
    private MarketFlagsCache? _cachedMarketFlags;
    private ExplorationBodiesCache? _cachedExplorationBodies;
    private ProfileCache? _cachedProfile;
    private JournalEventsCache? _cachedJournalEvents;
    private SystemMapCache? _cachedSystemMap;
    private LoadoutLinksCache? _cachedLoadoutLinks;
    private WishlistCache? _cachedWishlist;
    private UnifiedFactionsCache? _cachedUnifiedFactions;
    private UnifiedStationsCache? _cachedUnifiedStations;
    private UnifiedOnFootCache? _cachedUnifiedOnFoot;
    private UnifiedCarrierCache? _cachedUnifiedCarrier;
    private RadioStationListsCache? _cachedRadioStationLists;
    private EvalConfigCache? _cachedEvalConfig;
    private DashboardLayoutCache? _cachedDashboardLayout;
    private ScreenshotsSnapshotCache? _cachedScreenshots;
    private LogbookSnapshotCache? _cachedLogbook;
    private BulkSalesTaxCache? _cachedBulkSalesTax;
    private AstrophotographyCache? _cachedAstrophotography;
    private StationQuickFlipCache? _cachedStationQuickFlip;
    private PadSizeGuardCache? _cachedPadSizeGuard;
    private ExobiologyGuideCache? _cachedExobiologyGuide;
    private long _logbookVersion;
    private byte[]? _lastRadioSpectrumBytes;
    private byte[]? _lastAiSpectrumBytes;
    private ActiveSpanshRouteCache? _cachedActiveSpanshRoute;
    private UnlockRoadmapCache? _cachedUnlockRoadmap;
    private SynthesisAdvisorCache? _cachedSynthesisAdvisor;
    private StoredModulesAnalysisCache? _cachedStoredModulesAnalysis;
    private PassengerAdvisorCache? _cachedPassengerAdvisor;
    private ResolvedDeckCache? _cachedResolvedDeck;
    private LanguageBundleCache? _cachedLanguageBundle;
    private BoxelViewCache? _cachedBoxelView;
    private int _boxelScanInFlight;
    private string _pendingBoxelSystem = "";
    private BindingsProjectionCache? _cachedBindingsProjection;
    private VoiceMacrosCache? _cachedVoiceMacros;
    private BannerAlertIdsCache? _cachedBannerAlertIds;
    private BlueprintsCache? _cachedBlueprints;
    private SurfaceBookmarksCache? _cachedSurfaceBookmarks;
    private long _deckConfigRevision;
    private int _servicesRefreshBusy;
    private int _expeditionAnalyzeBusy;
    private int _boxelCheckBusy;
    private int _trophiesAnalyzeBusy;
    private int _codexScanBusy;
    private int _slfAuditBusy;
    private int _cqcAuditBusy;
    private int _commandersScanBusy;
    private readonly SemaphoreSlim _pipPresetLock = new(1, 1);
    private GalpediaService? _galpedia;
    private CommanderLogbookService? _commanderLogbook;
    private ScreenshotManagerService? _screenshotManager;
    private RavenColonialService? _ravenColonial;
    private TacticalEncounterService? _tacticalEncounters;
    private SessionLedgerService? _sessionLedger;
    private FlightRecorderService? _flightRecorder;
    private DeclarativePluginService? _declarativePlugins;
    private PowerplayTacticalService? _powerplayTactical;
    private WingSyncService? _wingSync;
    private OutfittingBuildComparatorService? _outfittingComparator;
    private ShipAutonomyService? _shipAutonomy;
    private RebuyAuditService? _rebuyAudit;
    private CanopyBreachProtocolService? _canopyBreach;
    private GroundConflictZoneService? _groundCz;
    private FlightChecklistService? _flightChecklist;
    private HeadTrackingService? _headTracking;
    private SpecializedVisionService? _specializedVision;
    private SystemHealthMonitorService? _systemHealth;
    private PlanetaryNavigationAssistService? _planetaryNav;
    private RouteFeederService? _routeFeeder;
    private CarrierOperationsAnalyticsService? _carrierAnalytics;
    private AntiXenoTacticalService? _antiXenoTactical;
    private SmugglingAndRareGoodsService? _smugglingAndRareGoods;
    private CommanderProfileService? _commanderProfiles;
    private FieldNotesService? _fieldNotes;
    private GalnetVoiceReaderService? _galnetPlayer;
    private TelemetrySoundboardService? _cockpitSoundboard;
    private StreamerPrivacyService? _streamerPrivacy;
    private JournalArchiverService? _journalArchiver;
    private ShipIntegrityService? _shipIntegrity;
    private AsteroidRespawnService? _asteroidRespawns;
    private CommsHubService? _commsHub;
    private NotorietyTrackerService? _notorietyTracker;
    private SlfCrewTrackerService? _slfCrewTracker;
    private CombatPostMortemService? _combatPostMortem;
    private BuckyballTimerService? _buckyballTimer;
    private AfkGuardianService? _afkGuardian;
    private CadetTutorService? _cadetTutor;
    private CqcTrackerService? _cqcTracker;
    private CodexTrackerService? _codexTracker;
    private LoreRadarService? _loreRadar;
    private SpanshRouteWaypoint[] _activeSpanshRoute = [];

    public ShipIntegrityService? ShipIntegrity
    {
        get => _shipIntegrity;
        set
        {
            if (ReferenceEquals(_shipIntegrity, value))
                return;
            if (_shipIntegrity is not null)
                _shipIntegrity.SnapshotUpdated -= OnShipIntegrityUpdated;
            _shipIntegrity = value;
            if (_shipIntegrity is not null && Volatile.Read(ref _disposed) == 0)
                _shipIntegrity.SnapshotUpdated += OnShipIntegrityUpdated;
        }
    }

    private void OnShipIntegrityUpdated(ShipIntegritySnapshot _) => OnBroadcastRequested();

    public AsteroidRespawnService? AsteroidRespawns
    {
        get => _asteroidRespawns;
        set
        {
            if (ReferenceEquals(_asteroidRespawns, value))
                return;
            if (_asteroidRespawns is not null)
                _asteroidRespawns.Changed -= OnBroadcastRequested;
            _asteroidRespawns = value;
            if (_asteroidRespawns is not null && Volatile.Read(ref _disposed) == 0)
                _asteroidRespawns.Changed += OnBroadcastRequested;
        }
    }

    public CommsHubService? CommsHub
    {
        get => _commsHub;
        set
        {
            if (ReferenceEquals(_commsHub, value))
                return;
            if (_commsHub is not null)
                _commsHub.Changed -= OnBroadcastRequested;
            _commsHub = value;
            if (_commsHub is not null && Volatile.Read(ref _disposed) == 0)
                _commsHub.Changed += OnBroadcastRequested;
        }
    }

    public NotorietyTrackerService? NotorietyTracker
    {
        get => _notorietyTracker;
        set
        {
            if (ReferenceEquals(_notorietyTracker, value))
                return;
            if (_notorietyTracker is not null)
                _notorietyTracker.Changed -= OnBroadcastRequested;
            _notorietyTracker = value;
            if (_notorietyTracker is not null && Volatile.Read(ref _disposed) == 0)
                _notorietyTracker.Changed += OnBroadcastRequested;
        }
    }

    public SlfCrewTrackerService? SlfCrewTracker
    {
        get => _slfCrewTracker;
        set
        {
            if (ReferenceEquals(_slfCrewTracker, value))
                return;
            if (_slfCrewTracker is not null)
                _slfCrewTracker.Changed -= OnBroadcastRequested;
            _slfCrewTracker = value;
            if (_slfCrewTracker is not null && Volatile.Read(ref _disposed) == 0)
                _slfCrewTracker.Changed += OnBroadcastRequested;
        }
    }

    public CombatPostMortemService? CombatPostMortem
    {
        get => _combatPostMortem;
        set
        {
            if (ReferenceEquals(_combatPostMortem, value))
                return;
            if (_combatPostMortem is not null)
                _combatPostMortem.Changed -= OnBroadcastRequested;
            _combatPostMortem = value;
            if (_combatPostMortem is not null && Volatile.Read(ref _disposed) == 0)
                _combatPostMortem.Changed += OnBroadcastRequested;
        }
    }

    public BuckyballTimerService? BuckyballTimer
    {
        get => _buckyballTimer;
        set
        {
            if (ReferenceEquals(_buckyballTimer, value))
                return;
            if (_buckyballTimer is not null)
                _buckyballTimer.Changed -= OnBroadcastRequested;
            _buckyballTimer = value;
            if (_buckyballTimer is not null && Volatile.Read(ref _disposed) == 0)
                _buckyballTimer.Changed += OnBroadcastRequested;
        }
    }

    public AfkGuardianService? AfkGuardian
    {
        get => _afkGuardian;
        set
        {
            if (ReferenceEquals(_afkGuardian, value))
                return;
            if (_afkGuardian is not null)
                _afkGuardian.Changed -= OnBroadcastRequested;
            _afkGuardian = value;
            if (_afkGuardian is not null && Volatile.Read(ref _disposed) == 0)
                _afkGuardian.Changed += OnBroadcastRequested;
        }
    }

    public CadetTutorService? CadetTutor
    {
        get => _cadetTutor;
        set
        {
            if (ReferenceEquals(_cadetTutor, value))
                return;
            if (_cadetTutor is not null)
                _cadetTutor.Changed -= OnBroadcastRequested;
            _cadetTutor = value;
            if (_cadetTutor is not null && Volatile.Read(ref _disposed) == 0)
                _cadetTutor.Changed += OnBroadcastRequested;
        }
    }

    public CqcTrackerService? CqcTracker
    {
        get => _cqcTracker;
        set
        {
            if (ReferenceEquals(_cqcTracker, value))
                return;
            if (_cqcTracker is not null)
                _cqcTracker.Changed -= OnBroadcastRequested;
            _cqcTracker = value;
            if (_cqcTracker is not null && Volatile.Read(ref _disposed) == 0)
                _cqcTracker.Changed += OnBroadcastRequested;
        }
    }

    public CodexTrackerService? CodexTracker
    {
        get => _codexTracker;
        set
        {
            if (ReferenceEquals(_codexTracker, value))
                return;
            if (_codexTracker is not null)
                _codexTracker.Changed -= OnBroadcastRequested;
            _codexTracker = value;
            if (_codexTracker is not null && Volatile.Read(ref _disposed) == 0)
                _codexTracker.Changed += OnBroadcastRequested;
        }
    }

    public LoreRadarService? LoreRadar
    {
        get => _loreRadar;
        set
        {
            if (ReferenceEquals(_loreRadar, value))
                return;
            if (_loreRadar is not null)
                _loreRadar.Changed -= OnBroadcastRequested;
            _loreRadar = value;
            if (_loreRadar is not null && Volatile.Read(ref _disposed) == 0)
                _loreRadar.Changed += OnBroadcastRequested;
        }
    }

    public StreamerPrivacyService? StreamerPrivacy
    {
        get => _streamerPrivacy;
        set
        {
            if (ReferenceEquals(_streamerPrivacy, value))
                return;
            if (_streamerPrivacy is not null)
                _streamerPrivacy.PrivacyChanged -= OnBroadcastRequested;
            _streamerPrivacy = value;
            if (_streamerPrivacy is not null && Volatile.Read(ref _disposed) == 0)
                _streamerPrivacy.PrivacyChanged += OnBroadcastRequested;
        }
    }

    public JournalArchiverService? JournalArchiver
    {
        get => _journalArchiver;
        set => _journalArchiver = value;
    }

    public OutfittingBuildComparatorService? OutfittingComparator
    {
        get => _outfittingComparator;
        set
        {
            if (ReferenceEquals(_outfittingComparator, value))
                return;
            if (_outfittingComparator is not null)
                _outfittingComparator.SnapshotUpdated -= OnOutfittingComparatorUpdated;
            _outfittingComparator = value;
            if (_outfittingComparator is not null && Volatile.Read(ref _disposed) == 0)
                _outfittingComparator.SnapshotUpdated += OnOutfittingComparatorUpdated;
        }
    }

    public ShipAutonomyService? ShipAutonomy
    {
        get => _shipAutonomy;
        set
        {
            if (ReferenceEquals(_shipAutonomy, value))
                return;
            if (_shipAutonomy is not null)
                _shipAutonomy.SnapshotUpdated -= OnShipAutonomyUpdated;
            _shipAutonomy = value;
            if (_shipAutonomy is not null && Volatile.Read(ref _disposed) == 0)
                _shipAutonomy.SnapshotUpdated += OnShipAutonomyUpdated;
        }
    }

    public RebuyAuditService? RebuyAudit
    {
        get => _rebuyAudit;
        set
        {
            if (ReferenceEquals(_rebuyAudit, value))
                return;
            if (_rebuyAudit is not null)
                _rebuyAudit.SnapshotUpdated -= OnRebuyAuditUpdated;
            _rebuyAudit = value;
            if (_rebuyAudit is not null && Volatile.Read(ref _disposed) == 0)
                _rebuyAudit.SnapshotUpdated += OnRebuyAuditUpdated;
        }
    }

    public CanopyBreachProtocolService? CanopyBreach
    {
        get => _canopyBreach;
        set
        {
            if (ReferenceEquals(_canopyBreach, value))
                return;
            if (_canopyBreach is not null)
                _canopyBreach.SnapshotUpdated -= OnCanopyBreachUpdated;
            _canopyBreach = value;
            if (_canopyBreach is not null && Volatile.Read(ref _disposed) == 0)
                _canopyBreach.SnapshotUpdated += OnCanopyBreachUpdated;
        }
    }

    public GroundConflictZoneService? GroundCz
    {
        get => _groundCz;
        set
        {
            if (ReferenceEquals(_groundCz, value))
                return;
            if (_groundCz is not null)
                _groundCz.SnapshotUpdated -= OnGroundCzUpdated;
            _groundCz = value;
            if (_groundCz is not null && Volatile.Read(ref _disposed) == 0)
                _groundCz.SnapshotUpdated += OnGroundCzUpdated;
        }
    }

    public FlightChecklistService? FlightChecklist
    {
        get => _flightChecklist;
        set
        {
            if (ReferenceEquals(_flightChecklist, value))
                return;
            if (_flightChecklist is not null)
                _flightChecklist.SnapshotUpdated -= OnFlightChecklistUpdated;
            _flightChecklist = value;
            if (_flightChecklist is not null && Volatile.Read(ref _disposed) == 0)
                _flightChecklist.SnapshotUpdated += OnFlightChecklistUpdated;
        }
    }

    public HeadTrackingService? HeadTracking
    {
        get => _headTracking;
        set
        {
            if (ReferenceEquals(_headTracking, value))
                return;
            if (_headTracking is not null)
                _headTracking.StateChanged -= OnHeadTrackingStateChanged;
            _headTracking = value;
            if (_headTracking is not null && Volatile.Read(ref _disposed) == 0)
                _headTracking.StateChanged += OnHeadTrackingStateChanged;
        }
    }

    public BindsProfileLauncherService? BindsLauncher { get; set; }

    public SystemHealthMonitorService? SystemHealth
    {
        get => _systemHealth;
        set
        {
            if (ReferenceEquals(_systemHealth, value))
                return;
            if (_systemHealth is not null)
                _systemHealth.HealthUpdated -= OnSystemHealthUpdated;
            _systemHealth = value;
            if (_systemHealth is not null && Volatile.Read(ref _disposed) == 0)
                _systemHealth.HealthUpdated += OnSystemHealthUpdated;
        }
    }

    public PlanetaryNavigationAssistService? PlanetaryNav
    {
        get => _planetaryNav;
        set
        {
            if (ReferenceEquals(_planetaryNav, value))
                return;
            if (_planetaryNav is not null)
                _planetaryNav.SnapshotUpdated -= OnPlanetaryNavUpdated;
            _planetaryNav = value;
            if (_planetaryNav is not null && Volatile.Read(ref _disposed) == 0)
                _planetaryNav.SnapshotUpdated += OnPlanetaryNavUpdated;
        }
    }

    public RouteFeederService? RouteFeeder
    {
        get => _routeFeeder;
        set
        {
            if (ReferenceEquals(_routeFeeder, value))
                return;
            if (_routeFeeder is not null)
                _routeFeeder.SnapshotUpdated -= OnRouteFeederUpdated;
            _routeFeeder = value;
            if (_routeFeeder is not null && Volatile.Read(ref _disposed) == 0)
                _routeFeeder.SnapshotUpdated += OnRouteFeederUpdated;
        }
    }

    public CarrierOperationsAnalyticsService? CarrierAnalytics
    {
        get => _carrierAnalytics;
        set
        {
            if (ReferenceEquals(_carrierAnalytics, value))
                return;
            if (_carrierAnalytics is not null)
                _carrierAnalytics.SnapshotUpdated -= OnBroadcastRequested;
            _carrierAnalytics = value;
            if (_carrierAnalytics is not null && Volatile.Read(ref _disposed) == 0)
                _carrierAnalytics.SnapshotUpdated += OnBroadcastRequested;
        }
    }

    public AntiXenoTacticalService? AntiXenoTactical
    {
        get => _antiXenoTactical;
        set
        {
            if (ReferenceEquals(_antiXenoTactical, value))
                return;
            if (_antiXenoTactical is not null)
                _antiXenoTactical.SnapshotUpdated -= OnAntiXenoUpdated;
            _antiXenoTactical = value;
            if (_antiXenoTactical is not null && Volatile.Read(ref _disposed) == 0)
                _antiXenoTactical.SnapshotUpdated += OnAntiXenoUpdated;
        }
    }

    public SmugglingAndRareGoodsService? SmugglingAndRareGoods
    {
        get => _smugglingAndRareGoods;
        set
        {
            if (ReferenceEquals(_smugglingAndRareGoods, value))
                return;
            if (_smugglingAndRareGoods is not null)
            {
                _smugglingAndRareGoods.SmugglingSnapshotUpdated -= OnSmugglingUpdated;
                _smugglingAndRareGoods.RareGoodsSnapshotUpdated -= OnRareGoodsUpdated;
            }
            _smugglingAndRareGoods = value;
            if (_smugglingAndRareGoods is not null && Volatile.Read(ref _disposed) == 0)
            {
                _smugglingAndRareGoods.SmugglingSnapshotUpdated += OnSmugglingUpdated;
                _smugglingAndRareGoods.RareGoodsSnapshotUpdated += OnRareGoodsUpdated;
            }
        }
    }

    public CommanderProfileService? CommanderProfiles
    {
        get => _commanderProfiles;
        set
        {
            if (ReferenceEquals(_commanderProfiles, value))
                return;
            if (_commanderProfiles is not null)
                _commanderProfiles.SnapshotUpdated -= OnCommanderProfilesUpdated;
            _commanderProfiles = value;
            if (_commanderProfiles is not null && Volatile.Read(ref _disposed) == 0)
                _commanderProfiles.SnapshotUpdated += OnCommanderProfilesUpdated;
        }
    }

    public FieldNotesService? FieldNotes
    {
        get => _fieldNotes;
        set
        {
            if (ReferenceEquals(_fieldNotes, value))
                return;
            if (_fieldNotes is not null)
                _fieldNotes.SnapshotUpdated -= OnFieldNotesUpdated;
            _fieldNotes = value;
            if (_fieldNotes is not null && Volatile.Read(ref _disposed) == 0)
                _fieldNotes.SnapshotUpdated += OnFieldNotesUpdated;
        }
    }

    public GalnetVoiceReaderService? GalnetPlayer
    {
        get => _galnetPlayer;
        set
        {
            if (ReferenceEquals(_galnetPlayer, value))
                return;
            if (_galnetPlayer is not null)
                _galnetPlayer.SnapshotUpdated -= OnGalnetPlayerUpdated;
            _galnetPlayer = value;
            if (_galnetPlayer is not null && Volatile.Read(ref _disposed) == 0)
                _galnetPlayer.SnapshotUpdated += OnGalnetPlayerUpdated;
        }
    }

    public TelemetrySoundboardService? CockpitSoundboard
    {
        get => _cockpitSoundboard;
        set
        {
            if (ReferenceEquals(_cockpitSoundboard, value))
                return;
            if (_cockpitSoundboard is not null)
                _cockpitSoundboard.SnapshotUpdated -= OnSoundboardUpdated;
            _cockpitSoundboard = value;
            if (_cockpitSoundboard is not null && Volatile.Read(ref _disposed) == 0)
                _cockpitSoundboard.SnapshotUpdated += OnSoundboardUpdated;
        }
    }

    public SpecializedVisionService? SpecializedVision
    {
        get => _specializedVision;
        set
        {
            if (ReferenceEquals(_specializedVision, value))
                return;
            if (_specializedVision is not null)
                _specializedVision.StateChanged -= OnBroadcastRequested;
            _specializedVision = value;
            if (_specializedVision is not null && Volatile.Read(ref _disposed) == 0)
                _specializedVision.StateChanged += OnBroadcastRequested;
        }
    }

    public PowerplayTacticalService? PowerplayTactical
    {
        get => _powerplayTactical;
        set
        {
            if (ReferenceEquals(_powerplayTactical, value))
                return;
            if (_powerplayTactical is not null)
                _powerplayTactical.SnapshotUpdated -= OnPowerplaySnapshotUpdated;
            _powerplayTactical = value;
            if (_powerplayTactical is not null && Volatile.Read(ref _disposed) == 0)
                _powerplayTactical.SnapshotUpdated += OnPowerplaySnapshotUpdated;
        }
    }

    public WingSyncService? WingSync
    {
        get => _wingSync;
        set
        {
            if (ReferenceEquals(_wingSync, value))
                return;
            if (_wingSync is not null)
                _wingSync.SnapshotUpdated -= OnWingSyncSnapshotUpdated;
            _wingSync = value;
            if (_wingSync is not null && Volatile.Read(ref _disposed) == 0)
                _wingSync.SnapshotUpdated += OnWingSyncSnapshotUpdated;
        }
    }

    public FlightRecorderService? FlightRecorder
    {
        get => _flightRecorder;
        set
        {
            if (ReferenceEquals(_flightRecorder, value))
                return;
            if (_flightRecorder is not null)
                _flightRecorder.StatusChanged -= OnBroadcastRequested;
            _flightRecorder = value;
            if (_flightRecorder is not null && Volatile.Read(ref _disposed) == 0)
                _flightRecorder.StatusChanged += OnBroadcastRequested;
        }
    }

    public DeclarativePluginService? DeclarativePlugins
    {
        get => _declarativePlugins;
        set
        {
            if (ReferenceEquals(_declarativePlugins, value))
                return;
            if (_declarativePlugins is not null)
                _declarativePlugins.PluginsChanged -= OnBroadcastRequested;
            _declarativePlugins = value;
            if (_declarativePlugins is not null && Volatile.Read(ref _disposed) == 0)
                _declarativePlugins.PluginsChanged += OnBroadcastRequested;
        }
    }

    public TacticalEncounterService? TacticalEncounters
    {
        get => _tacticalEncounters;
        set
        {
            if (ReferenceEquals(_tacticalEncounters, value))
                return;
            if (_tacticalEncounters is not null)
                _tacticalEncounters.EncountersChanged -= OnBroadcastRequested;
            _tacticalEncounters = value;
            if (_tacticalEncounters is not null && Volatile.Read(ref _disposed) == 0)
                _tacticalEncounters.EncountersChanged += OnBroadcastRequested;
        }
    }

    public SessionLedgerService? SessionLedger
    {
        get => _sessionLedger;
        set
        {
            if (ReferenceEquals(_sessionLedger, value))
                return;
            if (_sessionLedger is not null)
                _sessionLedger.LedgerUpdated -= OnSessionLedgerUpdated;
            _sessionLedger = value;
            if (_sessionLedger is not null && Volatile.Read(ref _disposed) == 0)
                _sessionLedger.LedgerUpdated += OnSessionLedgerUpdated;
        }
    }

    /// <summary>
    /// Optional opt-in Raven Colonial colonisation sync client.
    /// </summary>
    public RavenColonialService? RavenColonial
    {
        get => _ravenColonial;
        set
        {
            if (ReferenceEquals(_ravenColonial, value))
                return;
            if (_ravenColonial is not null)
                _ravenColonial.StatusChanged -= OnBroadcastRequested;
            _ravenColonial = value;
            if (_ravenColonial is not null && Volatile.Read(ref _disposed) == 0)
                _ravenColonial.StatusChanged += OnBroadcastRequested;
        }
    }

    /// <summary>
    /// Updates the synced Spansh route waypoints rendered by both Desktop and Web Route Projector.
    /// </summary>
    private void OnPowerplaySnapshotUpdated(PowerplayTacticalSnapshot _) => OnBroadcastRequested();
    private void OnWingSyncSnapshotUpdated(WingSyncSnapshot _) => OnBroadcastRequested();
    private void OnOutfittingComparatorUpdated(OutfittingComparatorSnapshot _) => OnBroadcastRequested();
    private void OnShipAutonomyUpdated(FuelAutonomySnapshot _) => OnBroadcastRequested();
    private void OnRebuyAuditUpdated(RebuyAuditSnapshot _) => OnBroadcastRequested();
    private void OnCanopyBreachUpdated(CanopyBreachSnapshot _) => OnBroadcastRequested();
    private void OnGroundCzUpdated(GroundConflictZoneSnapshot _) => OnBroadcastRequested();
    private void OnFlightChecklistUpdated(FlightChecklistSnapshot _) => OnBroadcastRequested();
    private void OnHeadTrackingStateChanged(HeadTrackingOverlayState _) => OnBroadcastRequested();
    private void OnSystemHealthUpdated(ProcessNetworkHealthSnapshot _) => OnBroadcastRequested();
    private void OnPlanetaryNavUpdated(PlanetaryNavigationSnapshot _) => OnBroadcastRequested();
    private void OnRouteFeederUpdated(RouteFeederSnapshot _) => OnBroadcastRequested();
    private void OnAntiXenoUpdated(AntiXenoTacticalSnapshot _) => OnBroadcastRequested();
    private void OnSmugglingUpdated(SmugglingProtocolSnapshot _) => OnBroadcastRequested();
    private void OnRareGoodsUpdated(RareGoodsSnapshot _) => OnBroadcastRequested();
    private void OnCommanderProfilesUpdated(MultiCommanderSnapshot _) => OnBroadcastRequested();
    private void OnFieldNotesUpdated(FieldNotesSnapshot _) => OnBroadcastRequested();
    private void OnGalnetPlayerUpdated(GalnetPlayerSnapshot _) => OnBroadcastRequested();
    private void OnSoundboardUpdated(SoundboardSnapshot _) => OnBroadcastRequested();

    public void SetActiveSpanshRoute(IReadOnlyList<SpanshRouteWaypoint>? waypoints)
    {
        Volatile.Write(ref _activeSpanshRoute, waypoints is { Count: > 0 } ? waypoints.ToArray() : []);
        OnBroadcastRequested();
    }

    /// <summary>
    /// Optional Galpedia historical/lore lookup service for stations.
    /// </summary>
    public GalpediaService? Galpedia
    {
        get => _galpedia;
        set
        {
            if (ReferenceEquals(_galpedia, value))
                return;
            if (_galpedia is not null)
                _galpedia.EntryUpdated -= OnBroadcastRequested;
            _galpedia = value;
            if (_galpedia is not null && Volatile.Read(ref _disposed) == 0)
                _galpedia.EntryUpdated += OnBroadcastRequested;
        }
    }

    /// <summary>
    /// Optional opt-in Spansh factions dump service for offline faction lookup and BGS fallback.
    /// </summary>
    public SpanshFactionsDumpService? SpanshFactionsDump { get; set; }

    /// <summary>
    /// Optional Commander Logbook service for live Web HUD entry synchronization.
    /// </summary>
    public CommanderLogbookService? CommanderLogbook
    {
        get => _commanderLogbook;
        set
        {
            if (ReferenceEquals(_commanderLogbook, value))
                return;
            if (_commanderLogbook is not null)
                _commanderLogbook.EntriesChanged -= OnLogbookEntriesChanged;
            _commanderLogbook = value;
            Interlocked.Increment(ref _logbookVersion);
            if (_commanderLogbook is not null && Volatile.Read(ref _disposed) == 0)
                _commanderLogbook.EntriesChanged += OnLogbookEntriesChanged;
        }
    }

    /// <summary>
    /// Optional Screenshot Manager service for live Web HUD recent captures synchronization.
    /// </summary>
    public ScreenshotManagerService? ScreenshotManager
    {
        get => _screenshotManager;
        set
        {
            if (ReferenceEquals(_screenshotManager, value))
                return;
            if (_screenshotManager is not null)
                _screenshotManager.ScreenshotProcessed -= OnScreenshotProcessed;
            _screenshotManager = value;
            if (_screenshotManager is not null && Volatile.Read(ref _disposed) == 0)
                _screenshotManager.ScreenshotProcessed += OnScreenshotProcessed;
        }
    }
    private readonly Lock _radioEventLock = new();
    private bool _radioSubscribed;
    private System.Threading.Timer? _radioSpectrumTimer;
    private int _spectrumBroadcastBusy;
    private CargoStatesCache? _cachedCargoStates;
    private MissionsViewCache? _cachedMissionsView;
    private PassengersViewCache? _cachedPassengersView;
    private BackpackTypesCache? _cachedBackpackTypes;
    private SnapshotStatusesCache? _cachedSnapshotStatuses;
    private volatile X509Certificate2? _certificate;
    private volatile string? _cachedCertificateFingerprint;
    private volatile WebAccessControl? _accessControl;
    private volatile string[] _activeUrls = [];
    private volatile bool _isRunning;

    public bool IsRunning
    {
        get => _isRunning;
        private set => _isRunning = value;
    }
    private volatile int _currentPort;
    private volatile string? _statusMessage;

    public int CurrentPort
    {
        get => _currentPort;
        private set => _currentPort = value;
    }

    public string StatusMessage
    {
        get => _statusMessage ?? SettingsTranslations.ForLanguage(GetConfigInterfaceLanguage())["webStoppedStatus"];
        private set => _statusMessage = value;
    }
    public string? SessionCode => _accessControl?.Code;
    public string? CertificateFingerprint => _cachedCertificateFingerprint;
    public bool IsCertificateTrusted => WebHttpsCertificate.IsTrustedInCurrentUserRoot(_certificate);


    public event Action? ServerStatusChanged;
    public event Action<string>? StatusBarMessageReceived;

    private volatile string _statusBarMessage = "";

    private void RaiseServerStatusChanged()
    {
        if (ServerStatusChanged is not { } handlers)
            return;
        foreach (var d in Delegate.EnumerateInvocationList(handlers))
        {
            try { d(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("WebServer", $"ServerStatusChanged subscriber failed: {ex.Message}"); }
        }
    }

    private void RaiseStatusBarMessageReceived(string message)
    {
        if (StatusBarMessageReceived is not { } handlers)
            return;
        foreach (var d in Delegate.EnumerateInvocationList(handlers))
        {
            try { d(message); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("WebServer", $"StatusBarMessageReceived subscriber failed: {ex.Message}"); }
        }
    }

    private void RaiseVoiceMacrosUpdated()
    {
        if (VoiceMacrosUpdated is not { } handlers)
            return;
        foreach (var d in Delegate.EnumerateInvocationList(handlers))
        {
            try { d(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("WebServer", $"VoiceMacrosUpdated subscriber failed: {ex.Message}"); }
        }
    }

    private static string TruncateSafe(string text, int maxLen) =>
        JournalEventHelpers.TruncateSafe(text, maxLen);

    private static string RedactPathToFileName(string? path) =>
        string.IsNullOrWhiteSpace(path)
            ? ""
            : Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

    private static ShipIntegritySnapshot MaskShipIntegrity(
        ShipIntegritySnapshot snap,
        ShipState rawState,
        StreamerPrivacySettings privacy,
        bool hideTargetsAndCmdr) =>
        StreamerPrivacyService.MaskShipIntegrity(snap, rawState, privacy, hideTargetsAndCmdr, "web");

    private static AntiXenoTacticalSnapshot MaskAntiXeno(AntiXenoTacticalSnapshot snap, bool hideCredits)
    {
        if (!hideCredits)
            return snap;
        var breakdown = snap.Breakdown is { Count: > 0 }
            ? snap.Breakdown.Select(static b => b with { Credits = 0, CreditsDisplay = StreamerPrivacyService.RedactedTag }).ToArray()
            : Array.Empty<AntiXenoKillSummary>();
        return snap with
        {
            TotalAxBonds = 0,
            SummaryText = StreamerPrivacyService.RedactedTag,
            Breakdown = breakdown
        };
    }

    private static FlightRecorderStatus MaskFlightRecorder(
        FlightRecorderStatus status,
        ShipState rawState,
        StreamerPrivacySettings privacy,
        bool hideLocation) =>
        StreamerPrivacyService.MaskFlightRecorder(status, rawState, privacy, hideLocation, "web");

    private (StreamerPrivacySettings Settings, bool Active, bool HideLocation, bool HideCarrier, bool HideTargetsAndCmdr, bool HideCredits, bool RedactAlertsAndTts) GetWebPrivacyFlags()
    {
        var privacy = _streamerPrivacy;
        if (privacy is null)
            return (new StreamerPrivacySettings(false, "global", true, true, true, false, true), false, false, false, false, false, false);
        var settings = privacy.GetSettingsSnapshot();
        bool active = StreamerPrivacyService.ShouldRedact(settings, "web");
        return (
            settings,
            active,
            active && settings.HideLocation,
            active && settings.HideCarrier,
            active && settings.HideTargetsAndCmdr,
            active && settings.HideCredits,
            active && settings.RedactAlertsAndTts);
    }

    /// <summary>
    /// Updates the live status bar message shared between the Desktop WPF bottom bar
    /// and connected Web HUD clients.
    /// </summary>
    public void SetStatusBarMessage(string message, bool notifyDesktop = false)
    {
        string normalized = (message ?? "").Trim();
        if (string.Equals(_statusBarMessage, normalized, StringComparison.Ordinal))
            return;
        _statusBarMessage = normalized;
        if (notifyDesktop && !string.IsNullOrEmpty(normalized))
            RaiseStatusBarMessageReceived(normalized);
        OnBroadcastRequested();
    }

    public WebServerService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        BindingsService bindingsService,
        InputSimulatorService inputSimulator,
        AlertService alertService,
        SpanshSystemDataService spanshSystemDataService,
        AiCopilotService aiCopilot,
        GalaxyStatusService galaxyStatus,
        GalnetService galnetService,
        EliteBgsWatchlistService? eliteBgsWatchlist = null,
        ArdentMarketService? ardentMarket = null,
        EdastroCanonnService? edastroCanonn = null,
        CommunitySyncService? communitySync = null,
        AlertSpeechService? alertSpeech = null,
        FrontierCapiService? frontierCapi = null,
        DiscordIntegrationService? discord = null)
    {
        _configService = configService;
        _fileWatcher = fileWatcher;
        _bindingsService = bindingsService;
        _inputSimulator = inputSimulator;
        _alertService = alertService;
        _spanshSystemDataService = spanshSystemDataService;
        _aiCopilot = aiCopilot;
        _galaxyStatus = galaxyStatus;
        _galnetService = galnetService;
        _eliteBgsWatchlist = eliteBgsWatchlist;
        _ardentMarket = ardentMarket;
        _edastroCanonn = edastroCanonn;
        _communitySync = communitySync;
        _alertSpeech = alertSpeech;
        _frontierCapi = frontierCapi;
        _discord = discord;

        _fileWatcher.StateUpdated += OnShipStateUpdated;
        _bindingsService.BindingsUpdated += OnBindingsUpdated;
        _inputSimulator.MacroRunningChanged += OnMacroRunningChanged;
        _aiCopilot.MetricsChanged += OnBroadcastRequested;
        _alertService.AlertsChanged += OnAlertsChanged;
        _spanshSystemDataService.StateChanged += OnSpanshStateChanged;
        _configService.ConfigChanged += OnConfigChanged;
        _galaxyStatus.StatusUpdated += OnGalaxyStatusUpdated;
        _galnetService.ArticlesUpdated += OnBroadcastRequested;
        if (_eliteBgsWatchlist is not null)
            _eliteBgsWatchlist.WatchlistUpdated += OnBgsWatchlistUpdated;
        if (_edastroCanonn is not null)
            _edastroCanonn.StatusChanged += OnBroadcastRequested;
        if (_alertSpeech is not null)
        {
            _alertSpeech.HasExternalAudioSink = () => !_sockets.IsEmpty;
            _alertSpeech.SpeechAudioReady += OnSpeechAudioReady;
            _alertSpeech.SpeakingStateChanged += OnAlertSpeakingStateChanged;
        }
    }

    private void OnAlertSpeakingStateChanged(bool _) => OnBroadcastRequested();

    private const int MaxTtsClips = 8;
    private const int MaxTtsClipBytes = 4 * 1024 * 1024;
    private readonly Lock _ttsClipLock = new();
    private readonly Queue<string> _ttsClipOrder = new();
    private readonly Dictionary<string, byte[]> _ttsClips = new(StringComparer.Ordinal);
    private long _ttsClipSeq;

    internal string? StoreTtsClipAndBroadcast(byte[] wavBytes)
    {
        if (wavBytes is null || wavBytes.Length <= 44 || wavBytes.Length > MaxTtsClipBytes)
            return null;

        var (_, _, _, _, _, _, redactTts) = GetWebPrivacyFlags();
        if (redactTts)
            return null;

        string clipId = $"{Interlocked.Increment(ref _ttsClipSeq)}_{Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant()}";
        lock (_ttsClipLock)
        {
            _ttsClips[clipId] = wavBytes;
            _ttsClipOrder.Enqueue(clipId);
            while (_ttsClipOrder.Count > MaxTtsClips)
            {
                string evicted = _ttsClipOrder.Dequeue();
                _ttsClips.Remove(evicted);
            }
        }

        if (!_sockets.IsEmpty)
        {
            byte[] frame = System.Text.Encoding.UTF8.GetBytes($"{{\"type\":\"tts_clip\",\"id\":\"{clipId}\"}}");
            foreach (var client in _sockets.Values)
                client.EnqueueTtsClip(frame);
        }
        return clipId;
    }

    private bool TryGetTtsClip(string clipId, out byte[] wavBytes)
    {
        wavBytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(clipId) || clipId.Length > 48)
            return false;
        foreach (char c in clipId)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
                return false;
        }

        var (_, _, _, _, _, _, redactTts) = GetWebPrivacyFlags();
        if (redactTts)
            return false;

        lock (_ttsClipLock)
        {
            return _ttsClips.TryGetValue(clipId, out wavBytes!);
        }
    }

    private void ClearTtsClips()
    {
        lock (_ttsClipLock)
        {
            _ttsClips.Clear();
            _ttsClipOrder.Clear();
        }
    }

    private void OnSpeechAudioReady(byte[] wavBytes)
    {
        if (_sockets.IsEmpty)
            return;
        StoreTtsClipAndBroadcast(wavBytes);
    }

    /// <summary>Requests an immediate WebSocket state broadcast to connected Web HUD clients.</summary>
    public void RequestImmediateBroadcast() => OnBroadcastRequested();

    private void OnBroadcastRequested()
    {
        Interlocked.Increment(ref _stateRevision);
        _ = BroadcastStateAsync();
    }
    private void OnShipStateUpdated(ShipState state)
    {
        Volatile.Read(ref _mcpServer)?.NotifyResourceUpdated(McpServerConstants.ResourceShipState);
        OnBroadcastRequested();
    }
    private void OnAlertsChanged()
    {
        Volatile.Read(ref _mcpServer)?.NotifyResourceUpdated(McpServerConstants.ResourceAlerts);
        OnBroadcastRequested();
    }
    private void OnSessionLedgerUpdated()
    {
        Volatile.Read(ref _mcpServer)?.NotifyResourceUpdated(McpServerConstants.ResourceSessionLedger);
        OnBroadcastRequested();
    }
    private void OnBindingsUpdated(List<GameBinding> bindings)
    {
        Interlocked.Increment(ref _deckConfigRevision);
        OnBroadcastRequested();
    }
    private void OnSpanshStateChanged(SpanshSystemDataState state) => OnBroadcastRequested();
    private void OnLogbookEntriesChanged()
    {
        Interlocked.Increment(ref _logbookVersion);
        OnBroadcastRequested();
    }
    private void OnScreenshotProcessed(ProcessedScreenshotItem _) => OnBroadcastRequested();
    private void OnMacroRunningChanged(bool _) => OnBroadcastRequested();
    private void OnConfigChanged(AppConfig config)
    {
        Interlocked.Increment(ref _deckConfigRevision);
        Volatile.Read(ref _mcpServer)?.OnConfigChanged(config);
        bool hwEnabled;
        lock (ConfigService.StateSyncRoot)
            hwEnabled = _configService.Current.EnableHardwareApi;
        if (!hwEnabled)
            CloseHardwareSockets();
        SyncHardwareDiscoveryFile();
        OnBroadcastRequested();
    }
    private void OnGalaxyStatusUpdated(GalaxyStatusSnapshot snapshot) => OnBroadcastRequested();
    private void OnBgsWatchlistUpdated(IReadOnlyList<EliteBgsFactionWatchItem> items) => OnBroadcastRequested();


    public async Task StartAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StartCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StartCoreAsync()
    {
        if (IsRunning || Volatile.Read(ref _disposed) != 0)
            return;

        int port;
        string mode;
        string vpnInterfaceId;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            port = cfg.WebServerPort;
            mode = cfg.WebAccessMode;
            vpnInterfaceId = cfg.WebVpnInterfaceId;
        }
        CurrentPort = port;
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _cts, cts)?.Dispose();

        try
        {
            var assets = GetOrLoadPrecompressedAssets();
            var webUiHtml = assets.Html;
            var webUiCss = assets.Css;
            var webUiJs = assets.Js;
            if (mode is not ("local" or "open" or "code" or "vpn"))
                throw new InvalidOperationException(SettingsTranslations.ForLanguage(GetConfigInterfaceLanguage())["webInvalidAccessModeMsg"]);
            var interfaces = GetNetworkInterfaces();
            var selectedInterface = mode == "vpn"
                ? interfaces.FirstOrDefault(item => item.Id == vpnInterfaceId)
                : null;
            if (mode == "vpn" && selectedInterface is null)
                throw new InvalidOperationException(SettingsTranslations.ForLanguage(GetConfigInterfaceLanguage())["webVpnUnavailableMsg"]);

            var allAddresses = interfaces.SelectMany(item => item.Addresses).Distinct().ToArray();
            AcquireCertLease();
            var cert = WebHttpsCertificate.LoadOrCreate(allAddresses);
            _certificate = cert;
            _cachedCertificateFingerprint = Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256));
            _accessControl = mode == "code" ? new WebAccessControl() : null;
            var access = _accessControl;
            var urls = new List<string> { $"https://localhost:{port}" };
            if (mode is "open" or "code")
                urls.AddRange(allAddresses.Select(address => $"https://{address}:{port}"));
            else if (selectedInterface is not null)
                urls.AddRange(selectedInterface.Addresses.Select(address => $"https://{address}:{port}"));
            _activeUrls = urls.Distinct(StringComparer.Ordinal).ToArray();

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(options =>
            {
                options.Limits.MaxRequestBodySize = 4096;
                options.Limits.MaxConcurrentConnections = 64;
                options.Limits.MaxConcurrentUpgradedConnections = 32;
                if (mode is "open" or "code")
                    options.ListenAnyIP(port, endpoint => endpoint.UseHttps(cert));
                else
                {
                    options.ListenLocalhost(port, endpoint => endpoint.UseHttps(cert));
                    if (selectedInterface is not null)
                        foreach (var address in selectedInterface.Addresses.Distinct())
                            options.Listen(address, port, endpoint => endpoint.UseHttps(cert));
                }
            });

            var app = builder.Build();
            _app = app;
            app.UseWebSockets(new WebSocketOptions
            {
                KeepAliveInterval = TimeSpan.FromSeconds(30),
                KeepAliveTimeout = TimeSpan.FromSeconds(15)
            });
            ConfigureSecurityMiddleware(app, access);
            MapWebEndpoints(app, access, webUiHtml, webUiCss, webUiJs, assets.JsModules, assets.SwJs, assets.IconSvg, assets.ObsHtml, assets.ObsJs, assets.PngIcons);
            MapWebSocketEndpoint(app, access);

            if (Volatile.Read(ref _disposed) != 0)
            {
                _app = null;
                try { await app.DisposeAsync(); } catch { }
                _certificate = null;
        _cachedCertificateFingerprint = null;
                ReleaseCertLease();
                _accessControl = null;
                _activeUrls = [];
                try { Interlocked.Exchange(ref _cts, null)?.Dispose(); } catch { }
                return;
            }

            await app.StartAsync(cts.Token);
            if (Volatile.Read(ref _disposed) != 0)
            {
                _app = null;
                using var stopTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                try { await app.StopAsync(stopTimeout.Token); } catch { }
                try { await app.DisposeAsync(); } catch { }
                _certificate = null;
        _cachedCertificateFingerprint = null;
                ReleaseCertLease();
                _accessControl = null;
                _activeUrls = [];
                try { Interlocked.Exchange(ref _cts, null)?.Dispose(); } catch { }
                return;
            }

            IsRunning = true;
            if (Volatile.Read(ref _disposed) == 0)
                SyncHardwareDiscoveryFile();
            string? preferredWingBase = _activeUrls.FirstOrDefault(static u =>
                !u.StartsWith("https://localhost:", StringComparison.OrdinalIgnoreCase) &&
                !u.StartsWith("https://127.0.0.1:", StringComparison.OrdinalIgnoreCase)) ?? _activeUrls.FirstOrDefault();
            if (Volatile.Read(ref _disposed) == 0 && !string.IsNullOrWhiteSpace(preferredWingBase))
            {
                string wsUrl = preferredWingBase.Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase).TrimEnd('/') + "/ws/wing";
                string fp = cert.GetCertHashString(HashAlgorithmName.SHA256);
                _wingSync?.SetHostEndpointInfo(wsUrl, fp);
            }
            if (Volatile.Read(ref _disposed) == 0)
                StartRadioSpectrumTimer();
            StatusMessage = string.Format(CultureInfo.InvariantCulture, SettingsTranslations.ForLanguage(GetConfigInterfaceLanguage())["webActiveOnPortFmt"], port);
            RaiseServerStatusChanged();
        }
        catch (Exception ex)
        {
            StopRadioSpectrumTimer();
            var appToCleanup = Interlocked.Exchange(ref _app, null);
            if (appToCleanup is not null)
            {
                try
                {
                    using var stopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                    await appToCleanup.StopAsync(stopCts.Token);
                }
                catch { }
                try { await appToCleanup.DisposeAsync(); } catch { }
            }
            _certificate = null;
        _cachedCertificateFingerprint = null;
            ReleaseCertLease();
            _accessControl = null;
            _activeUrls = [];
            try { Interlocked.Exchange(ref _cts, null)?.Dispose(); } catch { }
            CurrentPort = 0;
            IsRunning = false;
            StatusMessage = string.Format(
                CultureInfo.InvariantCulture,
                SettingsTranslations.ForLanguage(GetConfigInterfaceLanguage())["webPortErrorFmt"],
                port,
                AppDiagnosticsLogger.SanitizeText(ex.Message));
            AppDiagnosticsLogger.Error("WebServer", $"Failed to start Kestrel on port {port}.", ex);
            RaiseServerStatusChanged();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        StopRadioSpectrumTimer();
        Volatile.Read(ref _mcpServer)?.CloseAllSessions();
        _wingSync?.SetHostEndpointInfo("", "");
        IsRunning = false;
        CurrentPort = 0;
        FlushRadioVolumeConfigSave();
        var appToStop = Interlocked.Exchange(ref _app, null);
        if (appToStop is null && _sockets.IsEmpty && _hardwareSockets.IsEmpty && _cts is null)
            return;

        try
        {
            // Close active WebSockets cleanly before cancelling _cts so CloseOutputAsync can finish the handshake.
            if (!_sockets.IsEmpty || !_hardwareSockets.IsEmpty)
            {
                var closeTasks = new List<Task>(_sockets.Count + _hardwareSockets.Count);
                foreach (var (id, _) in _sockets)
                {
                    if (_sockets.TryRemove(id, out var removed))
                        closeTasks.Add(CloseClientSafelyAsync(removed, WebSocketCloseStatus.NormalClosure, "Server stopping"));
                }
                foreach (var (id, _) in _hardwareSockets)
                {
                    if (_hardwareSockets.TryRemove(id, out var removedHw))
                        closeTasks.Add(CloseClientSafelyAsync(removedHw, WebSocketCloseStatus.NormalClosure, "Server stopping"));
                }
                if (closeTasks.Count > 0)
                {
                    try { await Task.WhenAll(closeTasks); } catch { }
                }
            }
            try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
            Volatile.Write(ref _lastBroadcastBytes, null);
            Volatile.Write(ref _lastHardwareBroadcastBytes, null);
            Volatile.Write(ref _lastRadioSpectrumBytes, null);
            Volatile.Write(ref _lastAiSpectrumBytes, null);
            ClearTtsClips();
        }
        catch
        {
            // Continue into Kestrel teardown even if socket close threw
        }

        try
        {
            if (appToStop is not null)
            {
                using var stopTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
                try { await appToStop.StopAsync(stopTimeout.Token); } catch { }
                try { await appToStop.DisposeAsync(); } catch { }
            }
        }
        finally
        {
            _certificate = null;
        _cachedCertificateFingerprint = null;
            ReleaseCertLease();
            _accessControl = null;
            _activeUrls = [];
            try { Interlocked.Exchange(ref _cts, null)?.Dispose(); } catch { }
            CurrentPort = 0;
            IsRunning = false;
            _statusMessage = null;
            RaiseServerStatusChanged();
        }
    }

    public async Task RestartAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
            await StartCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private void AcquireCertLease()
    {
        if (Interlocked.Exchange(ref _hasCertLease, 1) == 0)
            WebHttpsCertificate.AcquireServerLease();
    }

    private void ReleaseCertLease()
    {
        if (Interlocked.Exchange(ref _hasCertLease, 0) != 0)
            WebHttpsCertificate.ReleaseServerLease();
    }

    private SpanshSystemDisplay GetSpanshView(string language)
    {
        var source = _spanshSystemDataService.State;
        var cached = Volatile.Read(ref _cachedSpanshView);
        if (cached is not null &&
            ReferenceEquals(cached.Source, source) &&
            string.Equals(cached.Language, language, StringComparison.Ordinal))
            return cached.View;

        var view = SpanshTranslations.Present(source, language);
        Volatile.Write(ref _cachedSpanshView, new SpanshViewCache(source, language, view));
        return view;
    }

    private CarrierDisplay GetCarrierView(CarrierState? carrier, string language)
    {
        var cached = Volatile.Read(ref _cachedCarrierView);
        if (cached is not null &&
            ReferenceEquals(cached.Source, carrier) &&
            string.Equals(cached.Language, language, StringComparison.Ordinal))
            return cached.View;

        var view = CarrierTranslations.Present(carrier, language);
        Volatile.Write(ref _cachedCarrierView, new CarrierViewCache(carrier, language, view));
        return view;
    }


    public static IReadOnlyList<WebNetworkInterfaceOption> GetNetworkInterfaces()
    {
        var interfaces = new List<WebNetworkInterfaceOption>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                try
                {
                    var addresses = ni.GetIPProperties().UnicastAddresses.Select(item => item.Address)
                        .Where(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
                        .Distinct().ToArray();
                    if (addresses.Length > 0)
                        interfaces.Add(new WebNetworkInterfaceOption(ni.Id, $"{ni.Name} ({string.Join(", ", addresses.Select(a => a.ToString()))})", addresses));
                }
                catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or UnauthorizedAccessException)
                {
                    // Skip transient or inaccessible adapters without hiding healthy interfaces.
                }
            }
        }
        catch (Exception ex) when (!AppDiagnosticsLogger.IsCorruptedStateException(ex))
        {
            AppDiagnosticsLogger.Warn("WebServer", $"Failed to enumerate network interfaces: {ex.Message}");
        }
        return interfaces;
    }

    public IReadOnlyList<string> GetAccessUrls() => _activeUrls;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        StopRadioSpectrumTimer();
        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        _bindingsService.BindingsUpdated -= OnBindingsUpdated;
        _inputSimulator.MacroRunningChanged -= OnMacroRunningChanged;
        _aiCopilot.MetricsChanged -= OnBroadcastRequested;
        _alertService.AlertsChanged -= OnAlertsChanged;
        _spanshSystemDataService.StateChanged -= OnSpanshStateChanged;
        _configService.ConfigChanged -= OnConfigChanged;
        _galaxyStatus.StatusUpdated -= OnGalaxyStatusUpdated;
        _galnetService.ArticlesUpdated -= OnBroadcastRequested;
        if (_alertSpeech is not null)
        {
            _alertSpeech.SpeechAudioReady -= OnSpeechAudioReady;
            _alertSpeech.SpeakingStateChanged -= OnAlertSpeakingStateChanged;
            _alertSpeech.HasExternalAudioSink = null;
        }
        ClearTtsClips();
        if (_galpedia is not null)
            _galpedia.EntryUpdated -= OnBroadcastRequested;
        if (_commanderLogbook is not null)
            _commanderLogbook.EntriesChanged -= OnLogbookEntriesChanged;
        if (_screenshotManager is not null)
            _screenshotManager.ScreenshotProcessed -= OnScreenshotProcessed;
        if (_ravenColonial is not null)
            _ravenColonial.StatusChanged -= OnBroadcastRequested;
        if (_tacticalEncounters is not null)
            _tacticalEncounters.EncountersChanged -= OnBroadcastRequested;
        if (_sessionLedger is not null)
            _sessionLedger.LedgerUpdated -= OnSessionLedgerUpdated;
        Interlocked.Exchange(ref _mcpServer, null)?.Dispose();
        DisposeRadioVolumeSaveTimer();
        if (_flightRecorder is not null)
            _flightRecorder.StatusChanged -= OnBroadcastRequested;
        if (_declarativePlugins is not null)
            _declarativePlugins.PluginsChanged -= OnBroadcastRequested;
        if (_powerplayTactical is not null)
            _powerplayTactical.SnapshotUpdated -= OnPowerplaySnapshotUpdated;
        if (_wingSync is not null)
            _wingSync.SnapshotUpdated -= OnWingSyncSnapshotUpdated;
        if (_outfittingComparator is not null)
            _outfittingComparator.SnapshotUpdated -= OnOutfittingComparatorUpdated;
        if (_shipAutonomy is not null)
            _shipAutonomy.SnapshotUpdated -= OnShipAutonomyUpdated;
        if (_rebuyAudit is not null)
            _rebuyAudit.SnapshotUpdated -= OnRebuyAuditUpdated;
        if (_canopyBreach is not null)
            _canopyBreach.SnapshotUpdated -= OnCanopyBreachUpdated;
        if (_groundCz is not null)
            _groundCz.SnapshotUpdated -= OnGroundCzUpdated;
        if (_flightChecklist is not null)
            _flightChecklist.SnapshotUpdated -= OnFlightChecklistUpdated;
        if (_headTracking is not null)
            _headTracking.StateChanged -= OnHeadTrackingStateChanged;
        if (_specializedVision is not null)
            _specializedVision.StateChanged -= OnBroadcastRequested;
        if (_systemHealth is not null)
            _systemHealth.HealthUpdated -= OnSystemHealthUpdated;
        if (_planetaryNav is not null)
            _planetaryNav.SnapshotUpdated -= OnPlanetaryNavUpdated;
        if (_routeFeeder is not null)
            _routeFeeder.SnapshotUpdated -= OnRouteFeederUpdated;
        if (_carrierAnalytics is not null)
            _carrierAnalytics.SnapshotUpdated -= OnBroadcastRequested;
        if (_antiXenoTactical is not null)
            _antiXenoTactical.SnapshotUpdated -= OnAntiXenoUpdated;
        if (_smugglingAndRareGoods is not null)
        {
            _smugglingAndRareGoods.SmugglingSnapshotUpdated -= OnSmugglingUpdated;
            _smugglingAndRareGoods.RareGoodsSnapshotUpdated -= OnRareGoodsUpdated;
        }
        if (_commanderProfiles is not null)
            _commanderProfiles.SnapshotUpdated -= OnCommanderProfilesUpdated;
        if (_fieldNotes is not null)
            _fieldNotes.SnapshotUpdated -= OnFieldNotesUpdated;
        if (_galnetPlayer is not null)
            _galnetPlayer.SnapshotUpdated -= OnGalnetPlayerUpdated;
        if (_cockpitSoundboard is not null)
            _cockpitSoundboard.SnapshotUpdated -= OnSoundboardUpdated;
        if (_streamerPrivacy is not null)
            _streamerPrivacy.PrivacyChanged -= OnBroadcastRequested;
        if (_shipIntegrity is not null)
            _shipIntegrity.SnapshotUpdated -= OnShipIntegrityUpdated;
        if (_asteroidRespawns is not null)
            _asteroidRespawns.Changed -= OnBroadcastRequested;
        if (_commsHub is not null)
            _commsHub.Changed -= OnBroadcastRequested;
        if (_notorietyTracker is not null)
            _notorietyTracker.Changed -= OnBroadcastRequested;
        if (_slfCrewTracker is not null)
            _slfCrewTracker.Changed -= OnBroadcastRequested;
        if (_combatPostMortem is not null)
            _combatPostMortem.Changed -= OnBroadcastRequested;
        if (_buckyballTimer is not null)
            _buckyballTimer.Changed -= OnBroadcastRequested;
        if (_afkGuardian is not null)
            _afkGuardian.Changed -= OnBroadcastRequested;
        if (_cadetTutor is not null)
            _cadetTutor.Changed -= OnBroadcastRequested;
        if (_cqcTracker is not null)
            _cqcTracker.Changed -= OnBroadcastRequested;
        if (_codexTracker is not null)
            _codexTracker.Changed -= OnBroadcastRequested;
        if (_loreRadar is not null)
            _loreRadar.Changed -= OnBroadcastRequested;
        _wingSync?.SetHostEndpointInfo("", "");
        if (_eliteBgsWatchlist is not null)
            _eliteBgsWatchlist.WatchlistUpdated -= OnBgsWatchlistUpdated;
        if (_edastroCanonn is not null)
            _edastroCanonn.StatusChanged -= OnBroadcastRequested;
        lock (_radioEventLock)
        {
            if (_cockpitRadio is not null && _radioSubscribed)
            {
                _radioSubscribed = false;
                _cockpitRadio.StatusChanged -= OnRadioStatusChanged;
            }
        }

        IsRunning = false;
        _accessControl = null;
        _activeUrls = [];
        Volatile.Write(ref _lastBroadcastBytes, null);
        Volatile.Write(ref _lastHardwareBroadcastBytes, null);

        bool locked = false;
        bool deferredCertRelease = false;
        try
        {
            locked = _lifecycleLock.Wait(TimeSpan.FromMilliseconds(1500));
            StopRadioSpectrumTimer();
            _wingSync?.SetHostEndpointInfo("", "");
            IsRunning = false;
            _accessControl = null;
            _activeUrls = [];
            var ctsToCancel = _cts;
            try { ctsToCancel?.Cancel(); } catch (ObjectDisposedException) { }
            foreach (var (id, _) in _sockets)
            {
                if (_sockets.TryRemove(id, out var removed))
                {
                    removed.CompleteOutbound();
                    try { removed.Socket.Abort(); } catch { }
                }
            }
            foreach (var (id, _) in _hardwareSockets)
            {
                if (_hardwareSockets.TryRemove(id, out var removedHw))
                {
                    removedHw.CompleteOutbound();
                    try { removedHw.Socket.Abort(); } catch { }
                }
            }
            if (!locked)
            {
                // An in-flight StartCoreAsync/StopCoreAsync owns _app and the cert lease and will clean up on exit.
                deferredCertRelease = true;
                return;
            }
            var appToDispose = Interlocked.Exchange(ref _app, null);
            if (appToDispose is not null)
            {
                deferredCertRelease = true;
                var disposeTask = Task.Run(async () =>
                {
                    try
                    {
                        using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        try { await appToDispose.StopAsync(stopTimeout.Token); } catch { }
                        try { await appToDispose.DisposeAsync(); } catch { }
                    }
                    finally
                    {
                        _certificate = null;
        _cachedCertificateFingerprint = null;
                        ReleaseCertLease();
                    }
                });
                disposeTask.Wait(TimeSpan.FromSeconds(2));
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("WebServer", $"Dispose stop warning: {ex.Message}");
        }
        finally
        {
            if (!deferredCertRelease)
            {
                _certificate = null;
        _cachedCertificateFingerprint = null;
                ReleaseCertLease();
            }
            if (locked)
            {
                try { Interlocked.Exchange(ref _cts, null)?.Dispose(); } catch { }
                try { _lifecycleLock.Release(); } catch { }
            }
        }
    }

}
