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

public class WebServerService : IDisposable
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

    private sealed class WebSocketClient(WebSocket socket, string remoteAddress, string deviceLabel, string? sessionToken)
    {
        public WebSocket Socket { get; } = socket;
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public string RemoteAddress { get; } = remoteAddress;
        public string DeviceLabel { get; } = deviceLabel;
        public string? SessionToken { get; } = sessionToken;
        public DateTimeOffset ConnectedAtUtc { get; } = DateTimeOffset.UtcNow;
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
    /// <summary>
    /// Optional Galpedia historical/lore lookup service for stations.
    /// </summary>
    public GalpediaService? Galpedia { get; set; }

    private bool _galpediaSubscribed;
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

    public bool TryTrustCertificate(out string message)
    {
        if (_certificate is null)
        {
            message = "Start the Web HUD server first to generate the HTTPS certificate.";
            return false;
        }
        return WebHttpsCertificate.TrustInCurrentUserRoot(_certificate, out message);
    }

    public bool TryUntrustCertificate(out string message)
    {
        if (_certificate is null)
        {
            message = "No active HTTPS certificate.";
            return false;
        }
        return WebHttpsCertificate.UntrustFromCurrentUserRoot(_certificate, out message);
    }

    /// <summary>
    /// Exports only the public X.509 certificate (.cer, no private key) for installation on mobile/tablet devices.
    /// </summary>
    public bool TryExportCertificateCer(string destinationPath, out string message)
    {
        if (_certificate is null)
        {
            message = "No active HTTPS certificate.";
            return false;
        }
        try
        {
            byte[] derBytes = _certificate.Export(X509ContentType.Cert);
            File.WriteAllBytes(destinationPath, derBytes);
            message = destinationPath;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            message = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Regenerates the 8-digit session code without restarting Kestrel and disconnects active WebSocket clients.
    /// </summary>
    public async Task<string?> RegenerateSessionCodeAsync()
    {
        if (_accessControl is null)
            return null;

        string newCode = _accessControl.RegenerateCode();
        await DisconnectAllClientsAsync().ConfigureAwait(false);
        ServerStatusChanged?.Invoke();
        return newCode;
    }

    /// <summary>
    /// Returns a snapshot of all currently connected WebSocket HUD clients ordered by connection time.
    /// </summary>
    public IReadOnlyList<WebClientInfo> GetConnectedClients() =>
        _sockets
            .OrderBy(kv => kv.Value.ConnectedAtUtc)
            .Select(kv => new WebClientInfo(kv.Key, kv.Value.RemoteAddress, kv.Value.DeviceLabel, kv.Value.ConnectedAtUtc))
            .ToArray();

    /// <summary>
    /// Returns all currently blocked IP addresses for this server session.
    /// </summary>
    public IReadOnlyList<string> GetBlockedIps() =>
        _blockedIps.Keys.OrderBy(static ip => ip, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>
    /// Blocks a non-loopback IP address for the current session and disconnects all active sockets from that IP.
    /// </summary>
    public async Task<bool> BlockIpAsync(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip) || IsLoopbackIp(ip))
            return false;

        _blockedIps[ip.Trim()] = 0;
        var matching = _sockets
            .Where(kv => string.Equals(kv.Value.RemoteAddress, ip.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Key)
            .ToArray();
        foreach (Guid id in matching)
            await DisconnectClientAsync(id).ConfigureAwait(false);

        ServerStatusChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// Removes a single IP address from the session blocklist.
    /// </summary>
    public bool UnblockIp(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip) || !_blockedIps.TryRemove(ip.Trim(), out _))
            return false;
        ServerStatusChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// Clears all blocked IP addresses for the current session.
    /// </summary>
    public int UnblockAllIps()
    {
        int count = _blockedIps.Count;
        if (count == 0)
            return 0;
        _blockedIps.Clear();
        ServerStatusChanged?.Invoke();
        return count;
    }

    /// <summary>
    /// Gracefully disconnects a single WebSocket HUD client by its identifier and revokes its session token.
    /// </summary>
    public async Task<bool> DisconnectClientAsync(Guid clientId)
    {
        if (!_sockets.TryRemove(clientId, out var client))
            return false;

        _accessControl?.RevokeToken(client.SessionToken);
        try
        {
            if (client.Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await client.Socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Disconnected by host", cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // Ignore socket close races
        }

        ServerStatusChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// Gracefully disconnects all currently connected WebSocket HUD clients and revokes all active session tokens.
    /// </summary>
    public async Task<int> DisconnectAllClientsAsync()
    {
        _accessControl?.RevokeAllSessions();
        var snapshot = _sockets.ToArray();
        int closed = 0;
        foreach (var (id, client) in snapshot)
        {
            _sockets.TryRemove(id, out _);
            try
            {
                if (client.Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await client.Socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Disconnected by host", cts.Token).ConfigureAwait(false);
                }
                closed++;
            }
            catch
            {
                // Ignore socket close races
            }
        }
        ServerStatusChanged?.Invoke();
        return closed;
    }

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

    private static Task WriteJsonAsync<T>(HttpContext context, T payload, bool camelCase = false)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        string json = camelCase
            ? JsonSerializer.Serialize(payload, CamelCaseJsonOptions)
            : JsonSerializer.Serialize(payload);
        return context.Response.WriteAsync(json);
    }

    private static async Task<JsonDocument?> TryReadJsonBodyAsync(HttpContext context)
    {
        try
        {
            return await JsonDocument.ParseAsync(context.Request.Body);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsValidHexColor(string? hex) => ConfigService.IsValidHexColor(hex);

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
            app.Use(async (context, next) =>
            {
                string remoteIp = NormalizeRemoteIp(context.Connection.RemoteIpAddress);
                if (!IsLoopbackIp(remoteIp) && _blockedIps.ContainsKey(remoteIp))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                string host = context.Request.Host.Host;
                if (!string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) && !IPAddress.TryParse(host, out _))
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers.XContentTypeOptions = "nosniff";
                context.Response.Headers.ContentSecurityPolicy =
                    "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; connect-src 'self' wss:; base-uri 'none'; frame-ancestors 'none'";
                if ((!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method)) ||
                    context.WebSockets.IsWebSocketRequest)
                {
                    string origin = context.Request.Headers.Origin.ToString();
                    if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
                        uri.Scheme != Uri.UriSchemeHttps ||
                        !string.Equals(uri.Authority, context.Request.Host.Value, StringComparison.OrdinalIgnoreCase))
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return;
                    }
                }
                if (access is not null && context.Request.Path != "/login" && context.Request.Path != "/favicon.ico" &&
                    context.Request.Path != "/manifest.json" && context.Request.Path != "/sw.js" && context.Request.Path != "/icon.svg" &&
                    access.GetExpiry(context.Request.Cookies["hudnopy-session"]) is null)
                {
                    if (HttpMethods.IsGet(context.Request.Method) && context.Request.Path == "/")
                        context.Response.Redirect("/login");
                    else
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                try
                {
                    await next(context);
                }
                catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested)
                {
                    // Log only Method + Path (never QueryString, Body, or Cookies) to protect privacy
                    AppDiagnosticsLogger.Error("WebServer.HTTP", $"Unhandled error on {context.Request.Method} {context.Request.Path}.", ex);
                    if (!context.Response.HasStarted)
                    {
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await WriteJsonAsync(context, new { ok = false, message = "Internal server error." });
                    }
                }
            });

            app.MapGet("/login", async context =>
            {
                if (access is null)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                await WriteLoginPageAsync(context, null);
            });
            app.MapPost("/login", async context =>
            {
                if (access is null)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                if (!context.Request.HasFormContentType)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }
                var form = await context.Request.ReadFormAsync(context.RequestAborted);
                if (!access.TryLogin(form["code"].ToString(), out string? token, out bool blocked))
                {
                    context.Response.StatusCode = blocked ? StatusCodes.Status429TooManyRequests : StatusCodes.Status401Unauthorized;
                    await WriteLoginPageAsync(context, blocked ? "accessBlocked" : "accessInvalid");
                    return;
                }
                context.Response.Cookies.Append("hudnopy-session", token!, new CookieOptions
                {
                    HttpOnly = true,
                    Secure = true,
                    SameSite = SameSiteMode.Strict,
                    IsEssential = true,
                    Path = "/",
                    MaxAge = TimeSpan.FromHours(12)
                });
                context.Response.Redirect("/");
            });

            byte[]? faviconBytes = LoadFaviconBytes();
            app.MapGet("/favicon.ico", async context =>
            {
                if (faviconBytes is null)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                context.Response.ContentType = "image/x-icon";
                await context.Response.Body.WriteAsync(faviconBytes, context.RequestAborted);
            });

            app.MapGet("/", context => webUiHtml.WriteAsync(context));

            app.MapGet("/styles.css", context => webUiCss.WriteAsync(context));

            app.MapGet("/app.js", context => webUiJs.WriteAsync(context));

            string webDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Web");
            app.MapGet("/manifest.json", async context =>
            {
                if (_cachedManifestTemplate is null)
                {
                    string path = Path.Combine(webDir, "manifest.json");
                    if (!File.Exists(path)) { context.Response.StatusCode = 404; return; }
                    _cachedManifestTemplate = await File.ReadAllTextAsync(path, context.RequestAborted);
                }
                context.Response.ContentType = "application/manifest+json; charset=utf-8";
                string text = _cachedManifestTemplate.Replace("#FF7100", _configService.Current.ThemeAccentHex ?? "#FF7100", StringComparison.OrdinalIgnoreCase);
                await context.Response.WriteAsync(text, context.RequestAborted);
            });
            app.MapGet("/sw.js", async context =>
            {
                string path = Path.Combine(webDir, "sw.js");
                if (!File.Exists(path)) { context.Response.StatusCode = 404; return; }
                context.Response.ContentType = "application/javascript; charset=utf-8";
                context.Response.Headers["Service-Worker-Allowed"] = "/";
                await context.Response.SendFileAsync(path, context.RequestAborted);
            });
            app.MapGet("/icon.svg", async context =>
            {
                string path = Path.Combine(webDir, "icon.svg");
                if (!File.Exists(path)) { context.Response.StatusCode = 404; return; }
                context.Response.ContentType = "image/svg+xml; charset=utf-8";
                await context.Response.SendFileAsync(path, context.RequestAborted);
            });

            app.MapPost("/api/radio", async (HttpContext context) =>
            {
                if (CockpitRadio is null)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Cockpit Radio unavailable." });
                    return;
                }
                string action = "stop";
                string stationId = "";
                int? volume = null;
                string dspMode = "";
                int? sleepMinutes = null;
                bool? optAutoDuck = null, optSquelch = null, optCombatDuck = null, optWitchspace = null;
                string customName = "";
                string customUrl = "";
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is not null)
                    {
                        action = (JsonElementExtensions.GetStr(doc.RootElement, "action") ?? "stop").Trim().ToLowerInvariant();
                        stationId = (JsonElementExtensions.GetStr(doc.RootElement, "stationId") ?? "").Trim();
                        volume = JsonElementExtensions.GetInt(doc.RootElement, "volume");
                        dspMode = (JsonElementExtensions.GetStr(doc.RootElement, "dspMode") ?? "").Trim();
                        sleepMinutes = JsonElementExtensions.GetInt(doc.RootElement, "sleepMinutes");
                        if (doc.RootElement.TryGetProperty("autoDuck", out var ad) && (ad.ValueKind == JsonValueKind.True || ad.ValueKind == JsonValueKind.False)) optAutoDuck = ad.GetBoolean();
                        if (doc.RootElement.TryGetProperty("squelch", out var sq) && (sq.ValueKind == JsonValueKind.True || sq.ValueKind == JsonValueKind.False)) optSquelch = sq.GetBoolean();
                        if (doc.RootElement.TryGetProperty("combatDuck", out var cd) && (cd.ValueKind == JsonValueKind.True || cd.ValueKind == JsonValueKind.False)) optCombatDuck = cd.GetBoolean();
                        if (doc.RootElement.TryGetProperty("witchspaceStatic", out var ws) && (ws.ValueKind == JsonValueKind.True || ws.ValueKind == JsonValueKind.False)) optWitchspace = ws.GetBoolean();
                        customName = (JsonElementExtensions.GetStr(doc.RootElement, "name") ?? "").Trim();
                        customUrl = (JsonElementExtensions.GetStr(doc.RootElement, "url") ?? "").Trim();
                    }
                }
                if (action == "play")
                {
                    var (ok, msg) = await CockpitRadio.PlayAsync(stationId);
                    await BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = ok, message = msg, status = CockpitRadio.GetStatus() }, camelCase: true);
                }
                else if (action == "next")
                {
                    var (ok, msg) = await CockpitRadio.PlayNextAsync();
                    await BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = ok, message = msg, status = CockpitRadio.GetStatus() }, camelCase: true);
                }
                else if (action == "prev")
                {
                    var (ok, msg) = await CockpitRadio.PlayPreviousAsync();
                    await BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = ok, message = msg, status = CockpitRadio.GetStatus() }, camelCase: true);
                }
                else if (action == "favorite")
                {
                    bool isFav = CockpitRadio.ToggleFavorite(stationId);
                    await BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = true, isFavorite = isFav, status = CockpitRadio.GetStatus(), presets = CockpitRadio.GetPresetStations() }, camelCase: true);
                }
                else if (action == "dsp" && !string.IsNullOrWhiteSpace(dspMode))
                {
                    CockpitRadio.SetDspMode(dspMode);
                    await BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = true, status = CockpitRadio.GetStatus() }, camelCase: true);
                }
                else if (action == "sleep" && sleepMinutes.HasValue)
                {
                    CockpitRadio.SetSleepTimerMinutes(sleepMinutes.Value);
                    await BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = true, status = CockpitRadio.GetStatus() }, camelCase: true);
                }
                else if (action == "options")
                {
                    if (optAutoDuck.HasValue) _configService.Current.RadioAutoDuckEnabled = optAutoDuck.Value;
                    if (optSquelch.HasValue) _configService.Current.RadioSquelchEnabled = optSquelch.Value;
                    if (optCombatDuck.HasValue) _configService.Current.RadioCombatDuckEnabled = optCombatDuck.Value;
                    if (optWitchspace.HasValue) _configService.Current.RadioWitchspaceStaticEnabled = optWitchspace.Value;
                    _configService.Save();
                    await BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = true, status = CockpitRadio.GetStatus() }, camelCase: true);
                }
                else if (action == "volume" && volume.HasValue)
                {
                    CockpitRadio.SetVolumePercent(volume.Value);
                    _configService.Save();
                    await BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = true, status = CockpitRadio.GetStatus() }, camelCase: true);
                }
                else if (action == "add" && !string.IsNullOrWhiteSpace(customName) && CockpitRadioService.IsValidStreamUrl(customUrl))
                {
                    _configService.Current.CustomRadioStations ??= new List<RadioStationItem>();
                    _configService.Current.CustomRadioStations.Add(new RadioStationItem
                    {
                        Id = $"custom_{Guid.NewGuid():N}"[..14],
                        Name = customName,
                        StreamUrl = customUrl,
                        Genre = "Custom"
                    });
                    _configService.Save();
                    await BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = true, stations = CockpitRadio.GetAllStations() }, camelCase: true);
                }
                else
                {
                    CockpitRadio.Stop();
                    await BroadcastStateAsync();
                    await WriteJsonAsync(context, new { success = true, status = CockpitRadio.GetStatus() }, camelCase: true);
                }
            });

            app.MapPost("/api/audio/mixer", async (HttpContext context) =>
            {
                using var doc = await TryReadJsonBodyAsync(context);
                if (doc is not null)
                {
                    var root = doc.RootElement;
                    var cfg = _configService.Current;
                    if (JsonElementExtensions.GetInt(root, "masterVolume") is int mv) cfg.AudioMasterVolumePercent = Math.Clamp(mv, 0, 100);
                    if (JsonElementExtensions.GetInt(root, "voiceVolume") is int vv) cfg.AudioVoiceVolumePercent = Math.Clamp(vv, 0, 100);
                    if (JsonElementExtensions.GetInt(root, "alertsVolume") is int av) cfg.AlertSoundVolumePercent = Math.Clamp(av, 0, 100);
                    if (JsonElementExtensions.GetInt(root, "radioVolume") is int rv) cfg.RadioVolumePercent = Math.Clamp(rv, 0, 100);
                    if (root.TryGetProperty("masterMuted", out var mm) && (mm.ValueKind == JsonValueKind.True || mm.ValueKind == JsonValueKind.False)) cfg.AudioMasterMuted = mm.GetBoolean();
                    if (root.TryGetProperty("voiceMuted", out var vm) && (vm.ValueKind == JsonValueKind.True || vm.ValueKind == JsonValueKind.False)) cfg.AudioVoiceMuted = vm.GetBoolean();
                    if (root.TryGetProperty("alertsMuted", out var am) && (am.ValueKind == JsonValueKind.True || am.ValueKind == JsonValueKind.False)) cfg.AudioAlertsMuted = am.GetBoolean();
                    if (root.TryGetProperty("radioMuted", out var rm) && (rm.ValueKind == JsonValueKind.True || rm.ValueKind == JsonValueKind.False)) cfg.AudioRadioMuted = rm.GetBoolean();
                    if (JsonElementExtensions.GetStr(root, "voiceDspMode") is string vd && !string.IsNullOrWhiteSpace(vd)) cfg.AudioVoiceDspMode = AudioPlaybackHelper.NormalizeVoiceDspMode(vd);
                    if (root.TryGetProperty("rogerBeep", out var rb) && (rb.ValueKind == JsonValueKind.True || rb.ValueKind == JsonValueKind.False)) cfg.AudioRogerBeepEnabled = rb.GetBoolean();
                    if (root.TryGetProperty("deckClick", out var dc) && (dc.ValueKind == JsonValueKind.True || dc.ValueKind == JsonValueKind.False)) cfg.AudioDeckClickEnabled = dc.GetBoolean();
                    _configService.Save();
                    CockpitRadio?.RefreshMixerGain();
                    await BroadcastStateAsync();
                }
                await WriteJsonAsync(context, new { success = true }, camelCase: true);
            });

            app.MapGet("/api/state", async context =>
            {
                context.Response.ContentType = "application/json; charset=utf-8";
                var payload = BuildFullPayload();
                await context.Response.WriteAsync(JsonSerializer.Serialize(payload));
            });

            app.MapPost("/api/command/{actionId}", async (HttpContext context, string actionId) =>
            {
                if (CockpitRadio is not null)
                {
                    var radioRes = await CockpitRadio.TryHandleDeckActionAsync(actionId);
                    if (radioRes.Handled)
                    {
                        await BroadcastStateAsync();
                        await WriteJsonAsync(context, new { success = radioRes.Success, message = radioRes.Message });
                        return;
                    }
                }
                var (success, message) = await _inputSimulator.ExecuteActionAsync(actionId);
                if (!string.IsNullOrWhiteSpace(message))
                    SetStatusBarMessage(success ? $"✓ {message}" : $"⚠ {message}", notifyDesktop: true);
                context.Response.ContentType = "application/json; charset=utf-8";
                var state = _fileWatcher.State;
                string language = _configService.Current.InterfaceLanguage;
                await context.Response.WriteAsync(JsonSerializer.Serialize(new
                {
                    success,
                    message,
                    state,
                    sectionLanguage = language,
                    onFootStatus = FlightTranslations.OnFootStatus(state, language),
                    operationsView = BuildOperationsView(state, language),
                    carrierView = GetCarrierView(state.Carrier, language)
                }));
            });

            app.MapGet("/api/spansh/nearest", async (HttpContext context) =>
            {
                context.Response.ContentType = "application/json; charset=utf-8";
                string serviceKey = context.Request.Query["service"].ToString();
                var st = _fileWatcher.State;
                var (ok, results, msg) = await _spanshSystemDataService.SearchNearestServicesAsync(serviceKey, st.CurrentSystem, st.StarPos);
                await context.Response.WriteAsync(JsonSerializer.Serialize(new { success = ok, message = msg, results }, CamelCaseJsonOptions));
            });

            app.MapGet("/api/spansh/bodies", async (HttpContext context) =>
            {
                context.Response.ContentType = "application/json; charset=utf-8";
                string query = context.Request.Query["query"].ToString();
                var st = _fileWatcher.State;
                var (ok, results, msg) = await _spanshSystemDataService.SearchBodiesAsync(query, st.CurrentSystem, st.StarPos);
                await context.Response.WriteAsync(JsonSerializer.Serialize(new { success = ok, message = msg, results }, CamelCaseJsonOptions));
            });

            app.MapGet("/api/spansh/carriers", async (HttpContext context) =>
            {
                context.Response.ContentType = "application/json; charset=utf-8";
                string service = context.Request.Query["service"].ToString();
                var st = _fileWatcher.State;
                var (ok, results, msg) = await _spanshSystemDataService.SearchFleetCarriersAsync(service, st.CurrentSystem, st.StarPos);
                await context.Response.WriteAsync(JsonSerializer.Serialize(new { success = ok, message = msg, results }, CamelCaseJsonOptions));
            });

            app.MapGet("/api/ardent/market", async (HttpContext context) =>
            {
                context.Response.ContentType = "application/json; charset=utf-8";
                if (_ardentMarket is null)
                {
                    await context.Response.WriteAsync(JsonSerializer.Serialize(new { success = false, message = "Ardent Market service unavailable.", offers = Array.Empty<object>() }));
                    return;
                }
                string commodity = context.Request.Query["commodity"].ToString();
                string mode = context.Request.Query["mode"].ToString();
                var (ok, offers, msg) = await _ardentMarket.SearchCommodityAsync(commodity, string.IsNullOrWhiteSpace(mode) ? "sell" : mode);
                await context.Response.WriteAsync(JsonSerializer.Serialize(new { success = ok, message = msg, offers }, CamelCaseJsonOptions));
            });

            app.MapGet("/api/dssa/nearest", async (HttpContext context) =>
            {
                context.Response.ContentType = "application/json; charset=utf-8";
                if (_edastroCanonn is null)
                {
                    await context.Response.WriteAsync(JsonSerializer.Serialize(new { success = false, message = "EDAstro DSSA service unavailable.", carriers = Array.Empty<object>() }));
                    return;
                }
                var (ok, carriers, msg) = await _edastroCanonn.GetNearestDssaCarriersAsync();
                await context.Response.WriteAsync(JsonSerializer.Serialize(new { success = ok, message = msg, carriers }, CamelCaseJsonOptions));
            });

            app.MapPost("/api/bgs/refresh", async (HttpContext context) =>
            {
                context.Response.ContentType = "application/json; charset=utf-8";
                if (_eliteBgsWatchlist is null)
                {
                    await context.Response.WriteAsync(JsonSerializer.Serialize(new { success = false, message = "EliteBGS Watchlist unavailable." }));
                    return;
                }
                var (ok, items, msg) = await _eliteBgsWatchlist.RefreshAsync();
                await context.Response.WriteAsync(JsonSerializer.Serialize(new { success = ok, message = msg, count = items.Count }));
            });

            app.MapPost("/api/services/refresh", async (HttpContext context) =>
            {
                var cfg = _configService.Current;
                var s = _fileWatcher.State;
                var tasks = new List<Task>();

                if (cfg.EnableFrontierCapi && _frontierCapi is not null && _frontierCapi.IsConnected)
                    tasks.Add(_frontierCapi.SyncAllAsync(includeDockedEndpoints: s.Docked));

                if (cfg.EnableEliteBgsWatchlist && _eliteBgsWatchlist is not null)
                    tasks.Add(_eliteBgsWatchlist.RefreshAsync());

                if (cfg.EnableEdsmSync && _communitySync is not null && !string.IsNullOrWhiteSpace(s.CurrentSystem) && s.CurrentSystem != "---")
                {
                    tasks.Add(_communitySync.FetchEdsmDiscoveryAndFactionsAsync(s.CurrentSystem));
                    tasks.Add(_communitySync.FetchEdsmSystemIntelAsync(s.CurrentSystem));
                }

                if (cfg.EnableInaraSync && _communitySync is not null)
                {
                    tasks.Add(_communitySync.FetchInaraCommanderProfileAsync());
                    if (s.CommunityGoals.Count == 0)
                        tasks.Add(_communitySync.FetchInaraCommunityGoalsAsync());
                    if (!string.IsNullOrWhiteSpace(cfg.InaraApiKey))
                        tasks.Add(_communitySync.SyncCommanderAsync());
                }

                if (cfg.EnableEdastroDssa && _edastroCanonn is not null)
                    tasks.Add(_edastroCanonn.GetNearestDssaCarriersAsync(s.StarPos));

                if (cfg.EnableDiscord && _discord is not null)
                    tasks.Add(_discord.RefreshPresenceAsync());

                tasks.Add(_galnetService.RefreshAsync(cfg.InterfaceLanguage));

                if (tasks.Count > 0)
                {
                    try { await Task.WhenAll(tasks); } catch { }
                }

                SetStatusBarMessage("✓ External services synced.", notifyDesktop: true);
                await BroadcastStateAsync();
                await WriteJsonAsync(context, new { success = true });
            });

            app.MapGet("/api/edsm/intel", async (HttpContext context) =>
            {
                if (_communitySync is null || !_configService.Current.EnableEdsmSync)
                {
                    await WriteJsonAsync(context, new { success = false, message = "EDSM integration is disabled." });
                    return;
                }
                string sys = _fileWatcher.State.CurrentSystem;
                var intel = await _communitySync.FetchEdsmSystemIntelAsync(sys);
                await WriteJsonAsync(context, new { success = intel is not null, intel }, camelCase: true);
            });

            app.MapGet("/api/route/system-intel", async (HttpContext context) =>
            {
                string systemName = context.Request.Query["system"].ToString().Trim();
                if (string.IsNullOrWhiteSpace(systemName))
                {
                    await WriteJsonAsync(context, new { success = false, fields = Array.Empty<object>(), sources = new[] { "NavRoute.json" } });
                    return;
                }

                var (localFields, allSources) = UnifiedDataMerger.BuildRouteSystemLocalFields(
                    systemName,
                    _fileWatcher.State,
                    _configService.Current);

                var spanshTask = _spanshSystemDataService.LookupRouteSystemSpanshAsync(systemName, context.RequestAborted);
                var edsmTask = _communitySync is not null
                    ? _communitySync.LookupRouteSystemEdsmAsync(systemName, context.RequestAborted)
                    : Task.FromResult<RouteSystemEdsmSummary?>(null);

                await Task.WhenAll(spanshTask, edsmTask);
                var (remoteFields, remoteSources) = UnifiedDataMerger.MergeRouteSystemRemoteFields(await spanshTask, await edsmTask);

                foreach (var src in remoteSources)
                {
                    if (!allSources.Contains(src, StringComparer.OrdinalIgnoreCase))
                        allSources.Add(src);
                }

                var combined = localFields.Concat(remoteFields)
                    .Select(static f => new { label = f.Label, value = f.Value })
                    .ToArray();

                await WriteJsonAsync(context, new
                {
                    success = true,
                    system = systemName,
                    fields = combined,
                    sources = allSources
                });
            });

            app.MapPost("/api/system-note", async (HttpContext context) =>
            {
                string note = "";
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is not null)
                        note = JsonElementExtensions.GetStr(doc.RootElement, "note") ?? "";
                }

                string sys = _fileWatcher.State.CurrentSystem;
                if (string.IsNullOrWhiteSpace(sys) || sys == "---")
                {
                    await WriteJsonAsync(context, new { success = false, message = "No active star system." });
                    return;
                }
                if (string.IsNullOrWhiteSpace(note))
                    _configService.Current.SystemNotes.Remove(sys);
                else
                    _configService.Current.SystemNotes[sys] = note.Trim();
                _configService.Save();
                _fileWatcher.SyncCurrentSystemNote();
                if (_communitySync is not null && _configService.Current.EnableEdsmSync)
                    _ = _communitySync.SetEdsmSystemCommentAsync(sys, note.Trim());
                await WriteJsonAsync(context, new { success = true, system = sys });
            });

            app.MapGet("/api/spansh/route", async (HttpContext context) =>
            {
                string mode = context.Request.Query["mode"].ToString();
                string toSys = context.Request.Query["to"].ToString();
                double range = double.TryParse(context.Request.Query["range"].ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double r) ? r : 50;
                var st = _fileWatcher.State;
                long usedMass = st.Carrier is { Capacity: > 0, FreeSpace: >= 0 } fc ? Math.Max(0, fc.Capacity.Value - fc.FreeSpace.Value) : 0;
                var (ok, waypoints, msg) = await _spanshSystemDataService.PlotSpanshRouteAsync(string.IsNullOrWhiteSpace(mode) ? "neutron" : mode, st.CurrentSystem, toSys, range, usedMass);
                await WriteJsonAsync(context, new { success = ok, message = msg, waypoints }, camelCase: true);
            });

            app.MapGet("/api/spansh/item", async (HttpContext context) =>
            {
                string query = context.Request.Query["query"].ToString();
                bool isShip = string.Equals(context.Request.Query["isShip"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
                bool lyr = string.Equals(context.Request.Query["lyr"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
                var st = _fileWatcher.State;
                var (ok, results, msg) = await _spanshSystemDataService.SearchShipOrModuleAsync(query, isShip, lyr, st.CurrentSystem, st.StarPos);
                await WriteJsonAsync(context, new { success = ok, message = msg, results }, camelCase: true);
            });

            app.MapGet("/api/spansh/trade", async (HttpContext context) =>
            {
                var st = _fileWatcher.State;
                var (ok, hops, msg) = await _spanshSystemDataService.PlotTradeRouteAsync(st.CurrentSystem, st.StationName, st.CargoCapacity, st.Credits, 30, st.CargoCapacity >= 200);
                await WriteJsonAsync(context, new { success = ok, message = msg, hops }, camelCase: true);
            });

            app.MapGet("/api/spansh/mining", async (HttpContext context) =>
            {
                string mineral = context.Request.Query["mineral"].ToString();
                var st = _fileWatcher.State;
                var (ok, results, msg) = await _spanshSystemDataService.SearchMiningRingsAsync(string.IsNullOrWhiteSpace(mineral) ? "Platinum" : mineral, st.CurrentSystem, st.StarPos);
                await WriteJsonAsync(context, new { success = ok, message = msg, results }, camelCase: true);
            });

            app.MapGet("/api/spansh/colonisation", async (HttpContext context) =>
            {
                string commodity = context.Request.Query["commodity"].ToString();
                var st = _fileWatcher.State;
                long minSupply = 100;
                if (string.IsNullOrWhiteSpace(commodity))
                {
                    var nextRes = st.Colonisation.Resources.FirstOrDefault(static x => x.RequiredAmount > x.ProvidedAmount);
                    if (nextRes is not null)
                    {
                        commodity = nextRes.DisplayName;
                        minSupply = Math.Min(Math.Max(1, nextRes.RequiredAmount - nextRes.ProvidedAmount), 500);
                    }
                }
                var (ok, results, msg) = await _spanshSystemDataService.SearchCommoditySupplierAsync(commodity, minSupply, true, st.CurrentSystem, st.StarPos);
                await WriteJsonAsync(context, new { success = ok, commodity, message = msg, results }, camelCase: true);
            });

            app.MapPost("/api/surface/bookmarks", async (HttpContext context) =>
            {
                string action = "add";
                string label = "";
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is not null)
                    {
                        action = JsonElementExtensions.GetStr(doc.RootElement, "action") ?? "add";
                        label = (JsonElementExtensions.GetStr(doc.RootElement, "label") ?? "").Trim();
                    }
                }

                var st = _fileWatcher.State;
                _configService.Current.SurfaceBookmarks ??= new List<SurfaceBookmarkItem>();
                if (action.Equals("delete", StringComparison.OrdinalIgnoreCase))
                {
                    _configService.Current.SurfaceBookmarks.RemoveAll(b => string.Equals(b.Label, label, StringComparison.OrdinalIgnoreCase));
                    _configService.Save();
                    await WriteJsonAsync(context, new { success = true, bookmarks = _configService.Current.SurfaceBookmarks }, camelCase: true);
                    return;
                }

                if (!st.HasLatLong)
                {
                    await WriteJsonAsync(context, new { success = false, message = "No active planetary coordinates." });
                    return;
                }
                string fallbackLabel = string.IsNullOrWhiteSpace(st.BodyName) ? st.CurrentSystem : st.BodyName;
                _configService.Current.SurfaceBookmarks.Insert(0, new SurfaceBookmarkItem
                {
                    SystemName = st.CurrentSystem,
                    BodyName = st.BodyName,
                    Label = string.IsNullOrWhiteSpace(label) ? fallbackLabel : label,
                    Latitude = Math.Round(st.Latitude, 4),
                    Longitude = Math.Round(st.Longitude, 4),
                    CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm")
                });
                _configService.Save();
                await WriteJsonAsync(context, new { success = true, bookmarks = _configService.Current.SurfaceBookmarks }, camelCase: true);
            });

            app.MapPost("/api/ai/quick", async (HttpContext context) =>
            {
                string action = "";
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is not null)
                        action = (JsonElementExtensions.GetStr(doc.RootElement, "action") ?? "").Trim().ToLowerInvariant();
                }

                if (action == "clear")
                {
                    _aiCopilot.ClearHistory();
                    await WriteJsonAsync(context, new { success = true, reply = "" });
                    return;
                }

                var (ok, reply) = action switch
                {
                    "preflight" => await _aiCopilot.RunPreFlightCheckAsync(),
                    "galnet" => await _aiCopilot.SummarizeGalnetAsync(),
                    "session" => await _aiCopilot.SummarizeSessionAsync(),
                    _ => await _aiCopilot.AskAsync(OperationsTranslations.ForLanguage(_configService.Current.InterfaceLanguage)["aiQuickStatusPrompt"])
                };
                await WriteJsonAsync(context, new { success = ok, reply });
            });

            app.MapPost("/api/galnet/speak", async (HttpContext context) =>
            {
                if (_alertSpeech is null)
                {
                    await WriteJsonAsync(context, new { success = false, message = "Speech service unavailable." });
                    return;
                }
                bool stop = false;
                int index = 0;
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is not null)
                    {
                        if (doc.RootElement.TryGetProperty("stop", out var sp) && sp.ValueKind == JsonValueKind.True)
                            stop = true;
                        index = JsonElementExtensions.GetInt(doc.RootElement, "index") ?? 0;
                    }
                }

                if (stop)
                {
                    _alertSpeech.StopSpeaking();
                    await WriteJsonAsync(context, new { success = true });
                    return;
                }

                var articles = _galnetService.Articles;
                if (index >= 0 && index < articles.Count)
                {
                    var a = articles[index];
                    _alertSpeech.SpeakCustomText($"{a.Title}. {a.Body}");
                    await WriteJsonAsync(context, new { success = true });
                    return;
                }
                await WriteJsonAsync(context, new { success = false, message = "Article not found." });
            });

            app.MapPost("/api/expedition/analyze", async (HttpContext context) =>
            {
                var stats = await ExpeditionAnalyticsService.AnalyzeFolderAsync(_configService.Current.JournalFolderPath, maxFiles: 100);
                await WriteJsonAsync(context, new
                {
                    success = true,
                    stats,
                    markdown = stats.ToMarkdownReport(_fileWatcher.State.CommanderName)
                }, camelCase: true);
            });

            app.MapPost("/api/session/reset", async (HttpContext context) =>
            {
                _fileWatcher.ResetSessionStats();
                await WriteJsonAsync(context, new { success = true });
            });

            app.MapGet("/api/journal/files", async (HttpContext context) =>
            {
                string folder = _configService.Current.JournalFolderPath;
                var files = new List<object>();
                if (Directory.Exists(folder))
                {
                    try
                    {
                        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("Journal.*.log")
                            .OrderByDescending(static f => f.LastWriteTimeUtc)
                            .Take(30))
                        {
                            files.Add(new { name = file.Name, label = $"{file.Name} ({file.LastWriteTime:dd/MM HH:mm})" });
                        }
                    }
                    catch
                    {
                    }
                }
                await WriteJsonAsync(context, new { success = true, files });
            });

            app.MapGet("/api/journal/events", async (HttpContext context) =>
            {
                string fileName = context.Request.Query["file"].ToString().Trim();
                string language = _configService.Current.InterfaceLanguage;
                if (string.IsNullOrWhiteSpace(fileName))
                {
                    var liveEvents = _fileWatcher.State.RecentEvents
                        .Select(entry => JournalTranslations.Present(entry, language))
                        .ToList();
                    await WriteJsonAsync(context, new { success = true, events = liveEvents });
                    return;
                }

                if (!string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal)
                    || !fileName.StartsWith("Journal.", StringComparison.OrdinalIgnoreCase)
                    || !fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = 400;
                    await WriteJsonAsync(context, new { success = false, message = "Invalid journal filename." });
                    return;
                }

                string fullPath = Path.Combine(_configService.Current.JournalFolderPath, fileName);
                if (!File.Exists(fullPath))
                {
                    context.Response.StatusCode = 404;
                    await WriteJsonAsync(context, new { success = false, message = "Journal file not found." });
                    return;
                }

                var entries = EliteFileWatcherService.LoadHistoricalJournal(fullPath)
                    .Select(entry => JournalTranslations.Present(entry, language))
                    .ToList();
                await WriteJsonAsync(context, new { success = true, events = entries });
            });

            app.MapPost("/api/combat/reset", async (HttpContext context) =>
            {
                _fileWatcher.ResetCombatSession();
                await WriteJsonAsync(context, new { success = true });
            });

            app.MapPost("/api/mining/reset", async (HttpContext context) =>
            {
                _fileWatcher.ResetMiningSession();
                await WriteJsonAsync(context, new { success = true });
            });

            app.MapPost("/api/mining/filter", async (HttpContext context) =>
            {
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is not null)
                    {
                        string? targets = JsonElementExtensions.GetStr(doc.RootElement, "targets");
                        if (targets is not null)
                            _configService.Current.MiningTargetMinerals = targets.Trim();
                        int? minPct = JsonElementExtensions.GetInt(doc.RootElement, "minPercent");
                        if (minPct is not null)
                            _configService.Current.MiningMinPercent = Math.Clamp(minPct.Value, 1, 100);
                        _configService.Save();
                    }
                }
                await BroadcastStateAsync();
                await WriteJsonAsync(context, new
                {
                    success = true,
                    targets = _configService.Current.MiningTargetMinerals,
                    minPercent = _configService.Current.MiningMinPercent
                });
            });

            app.MapPost("/api/materials/wishlist/toggle", async (HttpContext context) =>
            {
                string materialId = "";
                int target = 50;
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is not null)
                    {
                        materialId = (JsonElementExtensions.GetStr(doc.RootElement, "materialId") ?? "").Trim();
                        if (doc.RootElement.TryGetProperty("target", out var tEl) && tEl.TryGetInt32(out int parsed) && parsed > 0)
                            target = parsed;
                    }
                }
                if (string.IsNullOrWhiteSpace(materialId))
                {
                    context.Response.StatusCode = 400;
                    await WriteJsonAsync(context, new { success = false });
                    return;
                }

                var wishlist = _configService.Current.MaterialWishlist ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var item = _fileWatcher.State.MaterialsInventory.FirstOrDefault(m =>
                    string.Equals(m.Id, materialId, StringComparison.OrdinalIgnoreCase));
                if (wishlist.ContainsKey(materialId))
                {
                    wishlist.Remove(materialId);
                    if (item is not null) item.WishlistTarget = 0;
                }
                else
                {
                    int clamped = item is not null ? Math.Min(target, item.MaxCapacity) : target;
                    wishlist[materialId] = clamped;
                    if (item is not null) item.WishlistTarget = clamped;
                }
                _configService.Save();
                await BroadcastStateAsync();
                await WriteJsonAsync(context, new { success = true });
            });

            app.MapPost("/api/deck/auto-context", async (HttpContext context) =>
            {
                bool enabled = false;
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is not null && doc.RootElement.TryGetProperty("enabled", out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        enabled = el.GetBoolean();
                }
                _configService.Current.AutoContextDeck = enabled;
                _configService.Save();
                await BroadcastStateAsync();
                await WriteJsonAsync(context, new { success = true, enabled });
            });

            app.MapPost("/api/wishlist/update", async (HttpContext context) =>
            {
                string action = "";
                string blueprintId = "";
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is not null)
                    {
                        action = (JsonElementExtensions.GetStr(doc.RootElement, "action") ?? "").Trim().ToLowerInvariant();
                        blueprintId = (JsonElementExtensions.GetStr(doc.RootElement, "blueprintId") ?? "").Trim();
                    }
                }

                _configService.Current.EngineeringWishlistBlueprints ??= new List<string>();
                if (action == "clear")
                {
                    _configService.Current.EngineeringWishlistBlueprints.Clear();
                    _configService.Save();
                }
                else if (action == "add" && !string.IsNullOrWhiteSpace(blueprintId))
                {
                    var match = EngineeringWishlistService.Catalog.FirstOrDefault(b =>
                        string.Equals(b.Id, blueprintId, StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                    {
                        if (!_configService.Current.EngineeringWishlistBlueprints.Contains(match.Id, StringComparer.OrdinalIgnoreCase))
                            _configService.Current.EngineeringWishlistBlueprints.Add(match.Id);
                        _configService.Save();
                    }
                }
                await BroadcastStateAsync();
                var rows = EngineeringWishlistService.Evaluate(_configService.Current.EngineeringWishlistBlueprints, _fileWatcher.State);
                await WriteJsonAsync(context, new { success = true, rows }, camelCase: true);
            });

            app.MapPost("/api/ai/vision", async (HttpContext context) =>
            {
                string prompt = "";
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is not null)
                        prompt = JsonElementExtensions.GetStr(doc.RootElement, "prompt") ?? "";
                }

                var (success, reply) = await _aiCopilot.AskWithScreenVisionAsync(prompt);
                await WriteJsonAsync(context, new
                {
                    success,
                    reply,
                    provider = _aiCopilot.GetActiveProviderSummary()
                });
            });

            app.MapPost("/api/ai/ask", async (HttpContext context) =>
            {
                string prompt = "";
                using (var doc = await TryReadJsonBodyAsync(context))
                {
                    if (doc is not null)
                        prompt = JsonElementExtensions.GetStr(doc.RootElement, "prompt") ?? "";
                }

                var (success, reply) = await _aiCopilot.AskAsync(prompt);
                var proposals = _aiCopilot.TakeLastTurnConfigProposals();
                await WriteJsonAsync(context, new
                {
                    success,
                    reply,
                    proposals,
                    provider = _aiCopilot.GetActiveProviderSummary()
                });
            });

            app.MapPost("/api/ai/config-proposal/apply", async (HttpContext context) =>
            {
                using var doc = await TryReadJsonBodyAsync(context);
                string id = doc is not null && doc.RootElement.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                    ? idEl.GetString() ?? ""
                    : "";
                var (ok, msg) = _aiCopilot.ApplyConfigProposal(id);
                if (ok) await BroadcastStateAsync();
                await WriteJsonAsync(context, new { success = ok, message = msg });
            });

            app.MapPost("/api/ai/config-proposal/dismiss", async (HttpContext context) =>
            {
                using var doc = await TryReadJsonBodyAsync(context);
                string id = doc is not null && doc.RootElement.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                    ? idEl.GetString() ?? ""
                    : "";
                bool ok = _aiCopilot.DismissConfigProposal(id);
                if (ok) await BroadcastStateAsync();
                await WriteJsonAsync(context, new { success = ok });
            });

            app.MapPost("/api/galnet/refresh", async (HttpContext context) =>
            {
                var (ok, message) = await _galnetService.RefreshAsync(_configService.Current.InterfaceLanguage);
                await WriteJsonAsync(context, new { ok, message, count = _galnetService.Articles.Count });
            });

            app.MapPost("/api/galpedia/lookup", async (HttpContext context) =>
            {
                if (Galpedia is null || !_configService.Current.EnableGalpedia)
                {
                    await WriteJsonAsync(context, new { ok = false, message = "Galpedia is disabled in Settings" });
                    return;
                }
                if (!_galpediaSubscribed)
                {
                    _galpediaSubscribed = true;
                    Galpedia.EntryUpdated += OnBroadcastRequested;
                }
                using var doc = await TryReadJsonBodyAsync(context);
                string station = "";
                if (doc is not null && doc.RootElement.TryGetProperty("station", out var stEl))
                    station = stEl.GetString()?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(station))
                    station = _fileWatcher.State.StationName;
                var entry = await Galpedia.LookupStationAsync(station, _configService.Current.InterfaceLanguage);
                await WriteJsonAsync(context, new { ok = true, entry });
            });

            app.MapPost("/api/galpedia/speak", async (HttpContext context) =>
            {
                if (_alertSpeech is null)
                {
                    await WriteJsonAsync(context, new { ok = false, speaking = false });
                    return;
                }
                using var doc = await TryReadJsonBodyAsync(context);
                bool stop = doc is not null && doc.RootElement.TryGetProperty("stop", out var sEl) && sEl.ValueKind == JsonValueKind.True;
                if (stop)
                {
                    _alertSpeech.StopSpeaking();
                    await WriteJsonAsync(context, new { ok = true, speaking = false });
                    return;
                }
                var entry = Galpedia?.CurrentEntry;
                if (entry is null || !entry.Found || string.IsNullOrWhiteSpace(entry.Summary))
                {
                    await WriteJsonAsync(context, new { ok = false, speaking = false });
                    return;
                }
                string spoken = string.IsNullOrWhiteSpace(entry.Subtitle)
                    ? $"{entry.Title}. {entry.Summary}"
                    : $"{entry.Title}, {entry.Subtitle}. {entry.Summary}";
                _alertSpeech.SpeakCustomText(spoken);
                await WriteJsonAsync(context, new { ok = true, speaking = true });
            });

            app.MapPost("/api/galaxy-status/refresh", async (HttpContext context) =>
            {
                var snap = await _galaxyStatus.RefreshAsync();
                await WriteJsonAsync(context, new { ok = true, serverMessage = snap.ServerMessage });
            });

            app.MapPost("/api/theme", async (HttpContext context) =>
            {
                using var doc = await TryReadJsonBodyAsync(context);
                if (doc is null)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { ok = false, message = "Invalid JSON payload." });
                    return;
                }

                string? hex = JsonElementExtensions.GetStr(doc.RootElement, "accentHex")?.Trim();
                if (!IsValidHexColor(hex))
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { ok = false, message = "Invalid hex color." });
                    return;
                }

                _configService.Current.ThemeAccentHex = hex!;
                _configService.Current.ThemeSecondaryHex = hex!;
                _configService.Save();
                _fileWatcher.RefreshState();
                await WriteJsonAsync(context, new { ok = true });
            });

            app.MapPost("/api/alerts/dismiss", async (HttpContext context) =>
            {
                using var doc = await TryReadJsonBodyAsync(context);
                string? id = doc is not null ? JsonElementExtensions.GetStr(doc.RootElement, "id")?.Trim() : null;
                bool dismissed = !string.IsNullOrWhiteSpace(id)
                    ? _alertService.DismissActiveAlert(id)
                    : _alertService.DismissAllActiveAlerts() > 0;
                await WriteJsonAsync(context, new { ok = true, dismissed });
            });

            app.MapPost("/api/client-error", async (HttpContext context) =>
            {
                long currentMinute = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
                if (Interlocked.Exchange(ref _clientErrorWindowMinute, currentMinute) != currentMinute)
                    Interlocked.Exchange(ref _clientErrorWindowCount, 0);

                if (Interlocked.Increment(ref _clientErrorWindowCount) > 20)
                {
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    return;
                }

                using var doc = await TryReadJsonBodyAsync(context);
                if (doc is null)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                string msg = (JsonElementExtensions.GetStr(doc.RootElement, "message") ?? "Unknown Web HUD error").Trim();
                string source = (JsonElementExtensions.GetStr(doc.RootElement, "source") ?? "").Trim();
                string stack = (JsonElementExtensions.GetStr(doc.RootElement, "stack") ?? "").Trim();
                if (msg.Length > 300) msg = msg[..300];
                if (source.Length > 160) source = source[..160];
                if (stack.Length > 800) stack = stack[..800];

                AppDiagnosticsLogger.Warn(
                    "WebHUD",
                    string.IsNullOrEmpty(stack)
                        ? $"{msg} ({source})"
                        : $"{msg} ({source})\n  {stack.Replace("\n", "\n  ")}");
                await WriteJsonAsync(context, new { ok = true });
            });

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
                using var socketCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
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
                using var ws = await context.WebSockets.AcceptWebSocketAsync();
                var id = Guid.NewGuid();
                string remoteIp = NormalizeRemoteIp(context.Connection.RemoteIpAddress);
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
                            if (ws.State == WebSocketState.CloseReceived)
                                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closed", CancellationToken.None);
                            break;
                        }
                    }
                }
                catch
                {
                    // Client disconnected
                }
                finally
                {
                    if (_sockets.TryRemove(id, out _))
                        ServerStatusChanged?.Invoke();
                }
            });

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

    private object? GetCachedSystemMap(IReadOnlyList<ExplorationBodyItem> bodies, string currentSystem)
    {
        var cached = _cachedSystemMap;
        if (ReferenceEquals(cached.Source, bodies) && string.Equals(cached.System, currentSystem, StringComparison.Ordinal))
            return cached.View;

        object? view = BuildSystemMapWebView(bodies, currentSystem);
        _cachedSystemMap = (bodies, currentSystem, view);
        return view;
    }

    private object? GetCachedLoadoutLinks(string? loadoutJson)
    {
        if (string.IsNullOrWhiteSpace(loadoutJson))
            return null;

        var cached = _cachedLoadoutLinks;
        if (string.Equals(cached.LoadoutJson, loadoutJson, StringComparison.Ordinal))
            return cached.Links;

        object links = new
        {
            edsyUrl = ShipLoadoutExportService.BuildEdsyUrl(loadoutJson),
            coriolisUrl = ShipLoadoutExportService.BuildCoriolisUrl(loadoutJson)
        };
        _cachedLoadoutLinks = (loadoutJson, links);
        return links;
    }

    private IReadOnlyList<WishlistMaterialRow> GetCachedEngineeringWishlist(IReadOnlyList<string> blueprints, ShipState state)
    {
        string key = blueprints.Count == 0 ? "" : string.Join(",", blueprints);
        var cached = _cachedWishlist;
        if (cached.Rows is not null &&
            ReferenceEquals(cached.Mats, state.MaterialsInventory) &&
            ReferenceEquals(cached.Backpack, state.BackpackInventory) &&
            ReferenceEquals(cached.Locker, state.ShipLockerInventory) &&
            string.Equals(cached.BlueprintsKey, key, StringComparison.Ordinal))
            return cached.Rows;

        var rows = EngineeringWishlistService.Evaluate(blueprints, state);
        _cachedWishlist = (state.MaterialsInventory, state.BackpackInventory, state.ShipLockerInventory, key, rows);
        return rows;
    }

    private object BuildFullPayload()
    {
        string language = _configService.Current.InterfaceLanguage;
        var state = _fileWatcher.State;
        var blueprints = _configService.Current.EngineeringWishlistBlueprints ?? new List<string>();
        var radioStatus = CockpitRadio?.GetStatus();
        string? radioNow = radioStatus is { IsPlaying: true } ? radioStatus.StationName : null;
        return new
        {
            state,
            headerModules = HeaderTelemetry.Present(state, _configService.Current, language, radioNow),
            deckTranslations = DeckTranslations.ForLanguage(language),
            hideUnassignedBindings = _configService.Current.HideUnassignedBindings,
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
            surfaceBookmarks = _configService.Current.SurfaceBookmarks ?? new List<SurfaceBookmarkItem>(),
            miningTargets = _configService.Current.MiningTargetMinerals ?? "",
            miningMinPercent = _configService.Current.MiningMinPercent,
            autoContextDeck = _configService.Current.AutoContextDeck,
            deckTabs = DeckLayoutService.BuildResolvedTabs(_configService.Current, _bindingsService, state, language, _configService.Current.HideUnassignedBindings),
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
            engineeringWishlistBlueprints = blueprints,
            carrierView = GetCarrierView(state.Carrier, language),
            languageSettings = LanguageSettingsTranslations.ForLanguage(language),
            detailPopup = DetailPopupTranslations.ForLanguage(language),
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
            bannerAlertIds = _configService.Current.AlertPreferences
                .Where(kv => kv.Value.VisualEnabled &&
                             string.Equals(AlertChannelPreferences.NormalizeVisualStyle(kv.Value.VisualStyle), "banner", StringComparison.Ordinal))
                .Select(kv => kv.Key)
                .ToArray(),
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

    private object[] GetCachedGalnetArticles()
    {
        var source = _galnetService.Articles;
        var cached = _cachedGalnetArticles;
        if (cached.Views is not null && ReferenceEquals(cached.Source, source))
            return cached.Views;

        var views = source.Take(15).Select(static a => (object)new
        {
            a.Title,
            Date = a.DateDisplay,
            a.Body
        }).ToArray();
        _cachedGalnetArticles = (source, views);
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

        var marketFlagsCache = _cachedMarketFlags;
        if (!ReferenceEquals(marketFlagsCache.Source, state.Market.Items) ||
            !string.Equals(marketFlagsCache.Language, language, StringComparison.Ordinal))
        {
            marketFlagsCache = (state.Market.Items, language,
                state.Market.Items.Select(item => OperationsTranslations.MarketFlags(item, language)).ToArray());
            _cachedMarketFlags = marketFlagsCache;
        }

        var explorationCache = _cachedExplorationBodies;
        if (!ReferenceEquals(explorationCache.Source, state.ExplorationBodies) ||
            !string.Equals(explorationCache.Language, language, StringComparison.Ordinal))
        {
            explorationCache = (state.ExplorationBodies, language,
                state.ExplorationBodies.Select(body => ExplorationTranslations.Present(body, language)).ToArray());
            _cachedExplorationBodies = explorationCache;
        }

        var profileCache = _cachedProfile;
        if (!ReferenceEquals(profileCache.Source, state.CommanderProfile) ||
            !string.Equals(profileCache.Language, language, StringComparison.Ordinal))
        {
            profileCache = (state.CommanderProfile, language,
                state.CommanderProfile.Select(item => ProfileTranslations.Present(item, language)).ToArray());
            _cachedProfile = profileCache;
        }

        var journalCache = _cachedJournalEvents;
        if (!ReferenceEquals(journalCache.Source, state.RecentEvents) ||
            !string.Equals(journalCache.Language, language, StringComparison.Ordinal))
        {
            journalCache = (state.RecentEvents, language,
                state.RecentEvents.Select(entry => JournalTranslations.Present(entry, language)).ToArray());
            _cachedJournalEvents = journalCache;
        }

        var cargoCache = _cachedCargoStates;
        if (!ReferenceEquals(cargoCache.Source, state.CargoInventory) ||
            !string.Equals(cargoCache.Language, language, StringComparison.Ordinal))
        {
            cargoCache = (state.CargoInventory, language,
                state.CargoInventory.Select(item => OperationsTranslations.CargoState(item, language)).ToArray());
            _cachedCargoStates = cargoCache;
        }

        int currentMinute = DateTimeOffset.UtcNow.Minute;
        var missionsCache = _cachedMissionsView;
        if (!ReferenceEquals(missionsCache.Source, state.ActiveMissions) ||
            !string.Equals(missionsCache.Language, language, StringComparison.Ordinal) ||
            (state.ActiveMissions.Count > 0 && missionsCache.Minute != currentMinute))
        {
            missionsCache = (state.ActiveMissions, language, currentMinute,
                state.ActiveMissions.Select(item => (object)new
                {
                    name = OperationsTranslations.MissionName(item, language),
                    expiry = OperationsTranslations.Expiry(item.Expiry, language),
                    remaining = OperationsTranslations.Remaining(item.Expiry, language)
                }).ToArray());
            _cachedMissionsView = missionsCache;
        }

        var passengersCache = _cachedPassengersView;
        if (!ReferenceEquals(passengersCache.Source, state.PassengerManifest) ||
            !string.Equals(passengersCache.Language, language, StringComparison.Ordinal))
        {
            passengersCache = (state.PassengerManifest, language,
                state.PassengerManifest.Select(item => OperationsTranslations.Expiry(item.Expiry, language)).ToArray(),
                state.PassengerManifest.Select(item => OperationsTranslations.PassengerType(item, language)).ToArray());
            _cachedPassengersView = passengersCache;
        }

        var backpackCache = _cachedBackpackTypes;
        if (!ReferenceEquals(backpackCache.Source, state.BackpackInventory) ||
            !string.Equals(backpackCache.Language, language, StringComparison.Ordinal))
        {
            backpackCache = (state.BackpackInventory, language,
                state.BackpackInventory.Select(item => OperationsTranslations.BackpackType(item, language)).ToArray());
            _cachedBackpackTypes = backpackCache;
        }

        var snapStatuses = _cachedSnapshotStatuses;
        if (!ReferenceEquals(snapStatuses.Market, state.Market) ||
            !ReferenceEquals(snapStatuses.Outfitting, state.Outfitting) ||
            !ReferenceEquals(snapStatuses.Shipyard, state.Shipyard) ||
            !ReferenceEquals(snapStatuses.Colonisation, state.Colonisation) ||
            !string.Equals(snapStatuses.Language, language, StringComparison.Ordinal))
        {
            snapStatuses = (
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
            _cachedSnapshotStatuses = snapStatuses;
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

        try
        {
            while (Interlocked.Exchange(ref _broadcastRequested, 0) == 1)
            {
                if (!IsRunning || _sockets.IsEmpty) return;

                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(BuildFullPayload());
                if (_lastBroadcastBytes is not null && bytes.AsSpan().SequenceEqual(_lastBroadcastBytes))
                    continue;
                _lastBroadcastBytes = bytes;

                var snapshot = _sockets.ToArray();
                if (snapshot.Length == 0) return;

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
        finally
        {
            Interlocked.Exchange(ref _broadcastRunning, 0);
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
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new { type = "radio_spectrum", bands = pct });
                await Task.WhenAll(snapshot.Select(kv => SendBytesToClientAsync(kv.Key, kv.Value, bytes)));
            }

            if (aiBands is { Length: > 0 })
            {
                int[] pct = new int[aiBands.Length];
                for (int i = 0; i < aiBands.Length; i++)
                    pct[i] = Math.Clamp((int)Math.Round(aiBands[i] * 100f), 0, 100);
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new { type = "ai_spectrum", bands = pct });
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
            _sockets.TryRemove(id, out _);
            return;
        }

        using var sendTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        bool locked = false;
        try
        {
            await client.SendLock.WaitAsync(sendTimeout.Token);
            locked = true;
            if (client.Socket.State != WebSocketState.Open)
            {
                _sockets.TryRemove(id, out _);
                return;
            }
            await client.Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, sendTimeout.Token);
        }
        catch
        {
            _sockets.TryRemove(id, out _);
        }
        finally
        {
            if (locked)
                client.SendLock.Release();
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
            client.SendLock.Release();
        }
    }

    private async Task WriteLoginPageAsync(HttpContext context, string? errorKey)
    {
        var text = SettingsTranslations.ForLanguage(_configService.Current.InterfaceLanguage);
        string Encode(string value) => HtmlEncoder.Default.Encode(value);
        string error = errorKey is null ? "" : $"<p role=\"alert\">{Encode(text[errorKey])}</p>";
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync($$"""
            <!doctype html><html lang="{{Encode(_configService.Current.InterfaceLanguage)}}"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1"><link rel="icon" href="/favicon.ico" type="image/x-icon"><title>HUDnopy</title>
            <style>body{font:16px sans-serif;background:#090c10;color:#eee;display:grid;place-items:center;min-height:90vh}
            main{border:1px solid #ff7100;padding:24px;max-width:28rem}input,button{font:inherit;padding:10px;margin-top:12px}
            label{display:block}p{color:#ff8585}</style></head><body><main>
            <h1>{{Encode(text["accessLoginTitle"])}}</h1>{{error}}
            <form method="post" action="/login"><label for="code">{{Encode(text["accessCodeLabel"])}}</label>
            <input id="code" name="code" type="password" inputmode="numeric" pattern="[0-9]{8}" maxlength="8" required autocomplete="one-time-code" oninput="this.value=this.value.replace(/[^0-9]/g,'')">
            <button type="submit">{{Encode(text["accessLoginButton"])}}</button></form></main></body></html>
            """, context.RequestAborted);
    }

    private static byte[]? LoadFaviconBytes()
    {
        try
        {
            var streamInfo = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/HUDnopy.ico"));
            if (streamInfo?.Stream != null)
            {
                using var stream = streamInfo.Stream;
                using var ms = new System.IO.MemoryStream();
                stream.CopyTo(ms);
                return ms.ToArray();
            }
        }
        catch
        {
        }
        return null;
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
        if (Galpedia is not null && _galpediaSubscribed)
            Galpedia.EntryUpdated -= OnBroadcastRequested;
        if (_eliteBgsWatchlist is not null)
            _eliteBgsWatchlist.WatchlistUpdated -= OnBgsWatchlistUpdated;
        if (_edastroCanonn is not null)
            _edastroCanonn.StatusChanged -= OnBroadcastRequested;
        try
        {
            _cts?.Cancel();
            if (_app is not null)
                Task.Run(() => _app.StopAsync()).Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("WebServer", $"Dispose stop warning: {ex.Message}");
        }
    }

}
