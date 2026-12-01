// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/WebServerService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Embedded Kestrel HTTPS/WebSocket server powering the local Web HUD and remote controls.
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

/// <summary>
/// Embedded Kestrel HTTPS/WebSocket server powering the local Web HUD and remote controls.
/// </summary>
public sealed record WebNetworkInterfaceOption(string Id, string DisplayName, IPAddress[] Addresses);

public partial class WebServerService : IDisposable
{
    private static readonly JsonSerializerOptions CamelCaseJsonOptions = HttpClientHeaderDefaults.CamelCaseJsonOptions;
    private static readonly object[] StaticEngineeringCatalog = EngineeringWishlistService.Catalog
        .Select(static b => (object)new { b.Id, b.DisplayName })
        .ToArray();
    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly BindingsService _bindingsService;
    private readonly InputSimulatorService _inputSimulator;
    private readonly AlertService _alertService;
    private readonly SpanshSystemDataService _spanshSystemDataService;
    private readonly AiCopilotService _aiCopilot;
    private readonly GalaxyStatusService _galaxyStatus;
    private (IReadOnlyList<GalnetArticle>? Source, object[] Views) _cachedGalnetArticles;
    private readonly GalnetService _galnetService;
    private readonly EliteBgsWatchlistService? _eliteBgsWatchlist;
    private readonly ArdentMarketService? _ardentMarket;
    private readonly EdastroCanonnService? _edastroCanonn;
    private readonly CommunitySyncService? _communitySync;
    private readonly AlertSpeechService? _alertSpeech;
    private readonly FrontierCapiService? _frontierCapi;
    private readonly DiscordIntegrationService? _discord;
    public CockpitRadioService? CockpitRadio { get; set; }

    /// <summary>
    /// Snapshot of a currently connected Web HUD WebSocket client for management in Settings.
    /// </summary>
    /// <summary>
    /// Tracks whether the desktop COVAS hands-free microphone mode is currently active so the Web HUD can synchronize touch UI hints.
    /// </summary>
    public bool IsDesktopAiHandsFreeActive { get; set; }

    public sealed record WebClientInfo(Guid Id, string RemoteAddress, string DeviceLabel, DateTimeOffset ConnectedAtUtc);

    private sealed class WebSocketClient(WebSocket socket, string remoteAddress, string deviceLabel, string? sessionToken) : IDisposable
    {
        public WebSocket Socket { get; } = socket;
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public string RemoteAddress { get; } = remoteAddress;
        public string DeviceLabel { get; } = deviceLabel;
        public string? SessionToken { get; } = sessionToken;
        public DateTimeOffset ConnectedAtUtc { get; } = DateTimeOffset.UtcNow;

        public void Dispose()
        {
            try { SendLock.Dispose(); } catch { }
        }
    }

    private static string NormalizeRemoteIp(IPAddress? address)
    {
        if (address is null)
            return "unknown";
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString();
    }

    public static bool IsLoopbackIp(string? ip) =>
        !string.IsNullOrWhiteSpace(ip) && IPAddress.TryParse(ip, out var parsed) && IPAddress.IsLoopback(parsed);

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
            if (accept.Contains("br", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.Headers.ContentEncoding = "br";
                return context.Response.Body.WriteAsync(Brotli, context.RequestAborted).AsTask();
            }
            if (accept.Contains("gzip", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.Headers.ContentEncoding = "gzip";
                return context.Response.Body.WriteAsync(Gzip, context.RequestAborted).AsTask();
            }
            return context.Response.Body.WriteAsync(Raw, context.RequestAborted).AsTask();
        }
    }

    private static (PrecompressedAsset Html, PrecompressedAsset Css, PrecompressedAsset Js)? _cachedStaticAssets;
    private static string? _cachedManifestTemplate;

    private static (PrecompressedAsset Html, PrecompressedAsset Css, PrecompressedAsset Js) GetOrLoadPrecompressedAssets() =>
        _cachedStaticAssets ??= (
            new PrecompressedAsset(WebUiDocument.Load(), "text/html; charset=utf-8"),
            new PrecompressedAsset(WebUiDocument.LoadAsset("styles.css"), "text/css; charset=utf-8"),
            new PrecompressedAsset(WebUiDocument.LoadAsset("app.js"), "application/javascript; charset=utf-8"));

    private WebApplication? _app;
    private CancellationTokenSource? _cts;
    private readonly ConcurrentDictionary<Guid, WebSocketClient> _sockets = new();
    private readonly ConcurrentDictionary<string, byte> _blockedIps = new(StringComparer.OrdinalIgnoreCase);
    private byte[]? _lastBroadcastBytes;
    private int _broadcastRequested;
    private int _broadcastRunning;
    private long _clientErrorWindowMinute;
    private int _clientErrorWindowCount;
    private (SpanshSystemDataState? Source, string Language, SpanshSystemDisplay View) _cachedSpanshView;
    private (CarrierState? Source, string Language, CarrierDisplay View)? _cachedCarrierView;
    private (IReadOnlyList<MarketCommodityItem>? Source, string Language, string[] Flags) _cachedMarketFlags;
    private (IReadOnlyList<ExplorationBodyItem>? Source, string Language, ExplorationBodyView[] Views) _cachedExplorationBodies;
    private (IReadOnlyList<ProfileValueItem>? Source, string Language, ProfileValueView[] Views) _cachedProfile;
    private (IReadOnlyList<JournalEntryItem>? Source, string Language, JournalEntryView[] Views) _cachedJournalEvents;
    private (IReadOnlyList<ExplorationBodyItem>? Source, string System, object? View) _cachedSystemMap;
    private (string? LoadoutJson, object? Links) _cachedLoadoutLinks;
    private (IReadOnlyList<MaterialItem>? Mats, IReadOnlyList<BackpackItem>? Backpack, IReadOnlyList<BackpackItem>? Locker, string BlueprintsKey, IReadOnlyList<WishlistMaterialRow> Rows) _cachedWishlist;
    private GalpediaService? _galpedia;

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
            if (_galpedia is not null)
                _galpedia.EntryUpdated += OnBroadcastRequested;
        }
    }
    private bool _radioSubscribed;
    private System.Threading.Timer? _radioSpectrumTimer;
    private int _spectrumBroadcastBusy;
    private (IReadOnlyList<CargoItem>? Source, string Language, string[] States) _cachedCargoStates;
    private (IReadOnlyList<MissionItem>? Source, string Language, int Minute, object[] Views) _cachedMissionsView;
    private (IReadOnlyList<PassengerItem>? Source, string Language, string[] Expiries, string[] Types) _cachedPassengersView;
    private (IReadOnlyList<BackpackItem>? Source, string Language, string[] Types) _cachedBackpackTypes;
    private (MarketSnapshot? Market, OutfittingSnapshot? Outfitting, ShipyardSnapshot? Shipyard, ColonisationSnapshot? Colonisation, string Language, string MarketStatus, string OutfittingStatus, string ShipyardStatus, string ConstructionStatus, string ConstructionProgress) _cachedSnapshotStatuses;
    private X509Certificate2? _certificate;
    private WebAccessControl? _accessControl;
    private string[] _activeUrls = [];

    public bool IsRunning { get; private set; }
    public int CurrentPort { get; private set; }
    public string StatusMessage { get; private set; } = "Detenido";
    public int ConnectedClientsCount => _sockets.Count;
    public string? SessionCode => _accessControl?.Code;
    public string? CertificateFingerprint => _certificate is null ? null : Convert.ToHexString(_certificate.GetCertHash(HashAlgorithmName.SHA256));
    public bool IsCertificateTrusted => WebHttpsCertificate.IsTrustedInCurrentUserRoot(_certificate);


    public event Action? ServerStatusChanged;
    public event Action<string>? StatusBarMessageReceived;

    private volatile string _statusBarMessage = "";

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
            StatusBarMessageReceived?.Invoke(normalized);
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
        _alertService.AlertsChanged += OnBroadcastRequested;
        _spanshSystemDataService.StateChanged += OnSpanshStateChanged;
        _configService.ConfigChanged += OnConfigChanged;
        _galaxyStatus.StatusUpdated += OnGalaxyStatusUpdated;
        _galnetService.ArticlesUpdated += OnBroadcastRequested;
        if (_eliteBgsWatchlist is not null)
            _eliteBgsWatchlist.WatchlistUpdated += OnBgsWatchlistUpdated;
        if (_edastroCanonn is not null)
            _edastroCanonn.StatusChanged += OnBroadcastRequested;
    }

    private void OnBroadcastRequested() => _ = BroadcastStateAsync();
    private void OnShipStateUpdated(ShipState state) => OnBroadcastRequested();
    private void OnBindingsUpdated(List<GameBinding> bindings) => OnBroadcastRequested();
    private void OnSpanshStateChanged(SpanshSystemDataState state) => OnBroadcastRequested();
    private void OnConfigChanged(AppConfig config) => OnBroadcastRequested();
    private void OnGalaxyStatusUpdated(GalaxyStatusSnapshot snapshot) => OnBroadcastRequested();
    private void OnBgsWatchlistUpdated(IReadOnlyList<EliteBgsFactionWatchItem> items) => OnBroadcastRequested();


    public async Task StartAsync()
    {
        if (IsRunning) return;

        int port = _configService.Current.WebServerPort;
        CurrentPort = port;
        _cts = new CancellationTokenSource();

        try
        {
            var (webUiHtml, webUiCss, webUiJs) = GetOrLoadPrecompressedAssets();
            string mode = _configService.Current.WebAccessMode;
            if (mode is not ("local" or "open" or "code" or "vpn"))
                throw new InvalidOperationException("Modo de acceso web no válido.");
            var interfaces = GetNetworkInterfaces();
            var selectedInterface = mode == "vpn"
                ? interfaces.FirstOrDefault(item => item.Id == _configService.Current.WebVpnInterfaceId)
                : null;
            if (mode == "vpn" && selectedInterface is null)
                throw new InvalidOperationException("La interfaz VPN seleccionada no está disponible.");

            var allAddresses = interfaces.SelectMany(item => item.Addresses).Distinct().ToArray();
            _certificate = WebHttpsCertificate.LoadOrCreate(allAddresses);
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
                    options.ListenAnyIP(port, endpoint => endpoint.UseHttps(_certificate));
                else
                {
                    options.ListenLocalhost(port, endpoint => endpoint.UseHttps(_certificate));
                    if (selectedInterface is not null)
                        foreach (var address in selectedInterface.Addresses.Distinct())
                            options.Listen(address, port, endpoint => endpoint.UseHttps(_certificate));
                }
            });

            var app = builder.Build();
            _app = app;
            app.UseWebSockets();
            ConfigureSecurityMiddleware(app, access);
            MapWebEndpoints(app, access, webUiHtml, webUiCss, webUiJs);
            MapWebSocketEndpoint(app, access);

            await _app.StartAsync(_cts.Token);
            IsRunning = true;
            StartRadioSpectrumTimer();
            StatusMessage = $"Activo en puerto {port}";
            ServerStatusChanged?.Invoke();
        }
        catch (Exception ex)
        {
            if (_app is not null)
            {
                await _app.DisposeAsync();
                _app = null;
            }
            _certificate = null;
            _accessControl = null;
            _activeUrls = [];
            _cts?.Dispose();
            _cts = null;
            IsRunning = false;
            StatusMessage = $"Error en puerto {port}: {ex.Message}";
            AppDiagnosticsLogger.Error("WebServer", $"Failed to start Kestrel on port {port}.", ex);
            ServerStatusChanged?.Invoke();
        }
    }

    public async Task StopAsync()
    {
        StopRadioSpectrumTimer();
        if (!IsRunning || _app == null) return;
        try
        {
            _cts?.Cancel();
            using var closeTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
            var closeTasks = _sockets.Values.Select(async client =>
            {
                try
                {
                    await client.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Server stopping", closeTimeout.Token);
                }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
                {
                    client.Socket.Abort();
                }
            });
            await Task.WhenAll(closeTasks);
            foreach (var client in _sockets.Values)
                client.Dispose();
            _sockets.Clear();
            _lastBroadcastBytes = null;
            using var stopTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
            await _app.StopAsync(stopTimeout.Token);
            await _app.DisposeAsync();
        }
        catch
        {
            // Ignorar errores al cerrar
        }
        finally
        {
            _app = null;
            _certificate = null;
            _accessControl = null;
            _activeUrls = [];
            _cts?.Dispose();
            _cts = null;
            IsRunning = false;
            StatusMessage = "Detenido";
            ServerStatusChanged?.Invoke();
        }
    }

    public async Task RestartAsync()
    {
        await StopAsync();
        await StartAsync();
    }

    private SpanshSystemDisplay GetSpanshView(string language)
    {
        var source = _spanshSystemDataService.State;
        var cached = _cachedSpanshView;
        if (ReferenceEquals(cached.Source, source) && string.Equals(cached.Language, language, StringComparison.Ordinal))
            return cached.View;

        var view = SpanshTranslations.Present(source, language);
        _cachedSpanshView = (source, language, view);
        return view;
    }

    private CarrierDisplay GetCarrierView(CarrierState? carrier, string language)
    {
        if (_cachedCarrierView is { } cached &&
            ReferenceEquals(cached.Source, carrier) &&
            string.Equals(cached.Language, language, StringComparison.Ordinal))
            return cached.View;

        var view = CarrierTranslations.Present(carrier, language);
        _cachedCarrierView = (carrier, language, view);
        return view;
    }


    public static IReadOnlyList<WebNetworkInterfaceOption> GetNetworkInterfaces()
    {
        var interfaces = new List<WebNetworkInterfaceOption>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            var addresses = ni.GetIPProperties().UnicastAddresses.Select(item => item.Address)
                .Where(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
                .Distinct().ToArray();
            if (addresses.Length > 0)
                interfaces.Add(new WebNetworkInterfaceOption(ni.Id, $"{ni.Name} ({string.Join(", ", addresses.Select(a => a.ToString()))})", addresses));
        }
        return interfaces;
    }

    public IReadOnlyList<string> GetAccessUrls() => _activeUrls;

    public void Dispose()
    {
        StopRadioSpectrumTimer();
        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        _bindingsService.BindingsUpdated -= OnBindingsUpdated;
        _alertService.AlertsChanged -= OnBroadcastRequested;
        _spanshSystemDataService.StateChanged -= OnSpanshStateChanged;
        _configService.ConfigChanged -= OnConfigChanged;
        _galaxyStatus.StatusUpdated -= OnGalaxyStatusUpdated;
        _galnetService.ArticlesUpdated -= OnBroadcastRequested;
        if (_galpedia is not null)
            _galpedia.EntryUpdated -= OnBroadcastRequested;
        if (_eliteBgsWatchlist is not null)
            _eliteBgsWatchlist.WatchlistUpdated -= OnBgsWatchlistUpdated;
        if (_edastroCanonn is not null)
            _edastroCanonn.StatusChanged -= OnBroadcastRequested;
        try
        {
            _cts?.Cancel();
            if (_app is not null)
            {
                var appToDispose = _app;
                _app = null;
                Task.Run(async () =>
                {
                    await appToDispose.StopAsync();
                    await appToDispose.DisposeAsync();
                }).Wait(TimeSpan.FromSeconds(2));
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("WebServer", $"Dispose stop warning: {ex.Message}");
        }
        finally
        {
            foreach (var client in _sockets.Values)
                client.Dispose();
            _sockets.Clear();
            _certificate = null;
            _cts?.Dispose();
            _cts = null;
        }
    }

}
