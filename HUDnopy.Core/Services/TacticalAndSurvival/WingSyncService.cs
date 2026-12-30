// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/TacticalAndSurvival/WingSyncService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Opt-in encrypted Wingman/Squadron live telemetry synchronization
//              supporting Kestrel Host (/ws/wing) and Private WSS Relay modes
//              using HKDF-SHA256 + AES-256-GCM end-to-end encryption.
// -----------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Application-layer authenticated encryption (HKDF-SHA256 + AES-256-GCM) for Wingman Sync frames.
/// </summary>
internal static class WingSyncCrypto
{
    public const int MaxEnvelopeBytes = 4096;
    private const int EnvelopeVersion = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int MaxClockSkewSeconds = 90;
    private static readonly byte[] HkdfInfo = "hudnopy-wing-aes256gcm"u8.ToArray();

    private sealed class WireEnvelope
    {
        public int v { get; set; }
        public string room { get; set; } = "";
        public long ts { get; set; }
        public string nonce { get; set; } = "";
        public string ct { get; set; } = "";
        public string tag { get; set; } = "";
    }

    /// <summary>
    /// Generates a cryptographically random URL-safe room pre-shared secret key.
    /// </summary>
    public static string GenerateRoomSecretKey()
    {
        Span<byte> random = stackalloc byte[24];
        RandomNumberGenerator.Fill(random);
        return Convert.ToBase64String(random)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    private static byte[] DeriveKey(string secretKey, string roomId)
    {
        byte[] ikm = Encoding.UTF8.GetBytes(secretKey);
        byte[] salt = SHA256.HashData(Encoding.UTF8.GetBytes("HUDnopy-Wing-v1|" + roomId.Trim().ToLowerInvariant()));
        try
        {
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, KeySize, salt, HkdfInfo);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ikm);
        }
    }

    public static byte[] EncryptEnvelope(
        string secretKey,
        string roomId,
        string payloadJson,
        DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(secretKey) || secretKey.Length < 12)
            throw new ArgumentException("Room secret key must be at least 12 characters.", nameof(secretKey));
        if (string.IsNullOrWhiteSpace(roomId))
            throw new ArgumentException("Room ID is required.", nameof(roomId));

        string cleanRoom = roomId.Trim();
        long tsUnix = (nowUtc ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        byte[] key = DeriveKey(secretKey, cleanRoom);
        byte[] nonce = new byte[NonceSize];
        RandomNumberGenerator.Fill(nonce);

        byte[] plaintext = Encoding.UTF8.GetBytes(payloadJson);
        byte[] ciphertext = new byte[plaintext.Length];
        byte[] tag = new byte[TagSize];
        byte[] aad = BuildEnvelopeAad(EnvelopeVersion, cleanRoom, tsUnix);

        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }

        var env = new WireEnvelope
        {
            v = EnvelopeVersion,
            room = cleanRoom,
            ts = tsUnix,
            nonce = Convert.ToBase64String(nonce),
            ct = Convert.ToBase64String(ciphertext),
            tag = Convert.ToBase64String(tag)
        };
        return JsonSerializer.SerializeToUtf8Bytes(env, HttpClientHeaderDefaults.CamelCaseJsonOptions);
    }

    private static byte[] BuildEnvelopeAad(int version, string room, long tsUnix) =>
        Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"v{version}|{room.ToLowerInvariant()}|{tsUnix}"));

    public static bool TryDecryptEnvelope(
        string secretKey,
        string expectedRoomId,
        ReadOnlySpan<byte> envelopeUtf8,
        out string payloadJson,
        out string nonceKey,
        out string error,
        DateTimeOffset? nowUtc = null)
    {
        payloadJson = "";
        nonceKey = "";
        error = "";

        if (string.IsNullOrWhiteSpace(secretKey) || secretKey.Length < 12 || string.IsNullOrWhiteSpace(expectedRoomId))
        {
            error = "Wing sync credentials not configured.";
            return false;
        }
        if (envelopeUtf8.IsEmpty || envelopeUtf8.Length > MaxEnvelopeBytes)
        {
            error = "Envelope exceeds size limit.";
            return false;
        }

        WireEnvelope? env;
        try
        {
            env = JsonSerializer.Deserialize<WireEnvelope>(envelopeUtf8, HttpClientHeaderDefaults.CamelCaseJsonOptions);
        }
        catch (JsonException)
        {
            error = "Malformed envelope JSON.";
            return false;
        }

        if (env is null || env.v != EnvelopeVersion)
        {
            error = "Unsupported envelope version.";
            return false;
        }

        string cleanExpectedRoom = expectedRoomId.Trim();
        if (!string.Equals(env.room?.Trim(), cleanExpectedRoom, StringComparison.OrdinalIgnoreCase))
        {
            error = "Room mismatch.";
            return false;
        }

        long nowUnix = (nowUtc ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        if (Math.Abs(nowUnix - env.ts) > MaxClockSkewSeconds)
        {
            error = "Envelope timestamp outside allowed window.";
            return false;
        }

        byte[] nonce;
        byte[] ciphertext;
        byte[] tag;
        try
        {
            nonce = Convert.FromBase64String(env.nonce ?? "");
            ciphertext = Convert.FromBase64String(env.ct ?? "");
            tag = Convert.FromBase64String(env.tag ?? "");
        }
        catch (FormatException)
        {
            error = "Invalid Base64 fields.";
            return false;
        }

        if (nonce.Length != NonceSize || tag.Length != TagSize || ciphertext.Length == 0 || ciphertext.Length > 3072)
        {
            error = "Invalid cryptographic field lengths.";
            return false;
        }

        byte[] key = DeriveKey(secretKey, cleanExpectedRoom);
        byte[] plaintext = new byte[ciphertext.Length];
        byte[] aad = BuildEnvelopeAad(env.v, cleanExpectedRoom, env.ts);
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
            payloadJson = Encoding.UTF8.GetString(plaintext);
            // Canonicalize Base64 nonce so whitespace mutations cannot bypass replay protection.
            nonceKey = Convert.ToBase64String(nonce);
            return true;
        }
        catch (CryptographicException)
        {
            error = "Authentication failed.";
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}

/// <summary>
/// Manages opt-in encrypted Wingman/Squadron live telemetry exchange in Host or Private Relay mode.
/// </summary>
public sealed class WingSyncService : IDisposable
{
    public const int MaxHostPeers = 8;
    private const int MaxTrackedPeers = 32;
    private const int MaxReplayNonces = 2048;
    private const int MaxPeerStringLength = 80;
    private const int MaxFrameFragments = 32;
    private static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HostAuthHandshakeTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HostReceiveIdleTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PeerSendTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(4);

    private sealed class HostPeerClient(Guid id, WebSocket socket)
    {
        public Guid Id { get; } = id;
        public WebSocket Socket { get; } = socket;
        public Channel<byte[]> Outbound { get; } = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(16)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
    }

    private sealed class WingWirePayload
    {
        public string Commander { get; set; } = "";
        public string ShipName { get; set; } = "";
        public string StarSystem { get; set; } = "";
        public string BodyName { get; set; } = "";
        public double ShieldPercent { get; set; }
        public double HullPercent { get; set; }
        public double FuelPercent { get; set; }
        public bool UnderAttack { get; set; }
        public bool HardpointsDeployed { get; set; }
        public bool InSupercruise { get; set; }
        public string TargetName { get; set; } = "";
        public WingExobioSighting? LastExobio { get; set; }
        public DateTimeOffset SentAtUtc { get; set; }
    }

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Lock _syncLock = new();
    private readonly ConcurrentDictionary<Guid, HostPeerClient> _hostClients = new();
    private readonly Dictionary<string, WingMemberTelemetry> _peers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _replayNonceQueue = new();
    private readonly HashSet<string> _replayNonces = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _workerWake = new(0, 1);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly Task _workerTask;

    private WingSyncSnapshot _current = WingSyncSnapshot.Empty;
    private WingExobioSighting? _localLastExobio;
    private long _lastUnderAttackUtcTicks = DateTimeOffset.MinValue.UtcTicks;
    private DateTimeOffset _lastBroadcastUtc = DateTimeOffset.MinValue;
    private string _lastPayloadDigest = "";
    private string _hostWsUrl = "";
    private string _hostCertFingerprint = "";
    private bool _clientConnected;
    private string? _runtimeStatus;
    private string _lastRoomKey = "";

    private string SettingsLoc(string key)
    {
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;
        return SettingsTranslations.ForLanguage(lang)[key];
    }

    private string SettingsLocFmt(string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, SettingsLoc(key), args);
    private volatile bool _enabled;
    private CancellationTokenSource? _activeSessionCts;
    private CancellationTokenSource _hostSessionCts = new();
    private int _reconnectNonce;
    private int _disposed;

    private sealed record WingConfigSnapshot(
        bool EnableWingSync,
        string Mode,
        string RoomId,
        string SecretKey,
        string RelayUrl,
        string CertFingerprint,
        bool AllowPrivateSelfSigned);

    public WingSyncSnapshot Current => Volatile.Read(ref _current);

    public WingSyncSnapshot GetSnapshot(bool hideLocation, bool hideTargetsAndCmdr)
    {
        var snap = Volatile.Read(ref _current);
        if ((!hideLocation && !hideTargetsAndCmdr) ||
            (snap.Members.Count == 0 &&
             string.IsNullOrWhiteSpace(snap.RoomId) &&
             string.IsNullOrWhiteSpace(snap.LocalHostUrl)))
            return snap;

        var members = new List<WingMemberTelemetry>(snap.Members.Count);
        foreach (var m in snap.Members)
        {
            WingExobioSighting? exobio = m.LastExobio;
            if (exobio is not null && hideLocation)
            {
                exobio = exobio with
                {
                    BodyName = !string.IsNullOrWhiteSpace(exobio.BodyName) ? StreamerPrivacyService.RedactedTag : exobio.BodyName,
                    Latitude = null,
                    Longitude = null
                };
            }
            members.Add(m with
            {
                Commander = hideTargetsAndCmdr ? StreamerPrivacyService.RedactedTag : m.Commander,
                ShipName = hideTargetsAndCmdr ? StreamerPrivacyService.RedactedTag : m.ShipName,
                StarSystem = hideLocation && !string.IsNullOrWhiteSpace(m.StarSystem) ? StreamerPrivacyService.RedactedTag : m.StarSystem,
                BodyName = hideLocation && !string.IsNullOrWhiteSpace(m.BodyName) ? StreamerPrivacyService.RedactedTag : m.BodyName,
                TargetName = hideTargetsAndCmdr && !string.IsNullOrWhiteSpace(m.TargetName) ? StreamerPrivacyService.RedactedTag : m.TargetName,
                LastExobio = exobio
            });
        }

        return snap with
        {
            RoomId = (hideLocation || hideTargetsAndCmdr) && !string.IsNullOrWhiteSpace(snap.RoomId) ? StreamerPrivacyService.RedactedTag : snap.RoomId,
            LocalHostUrl = hideLocation && !string.IsNullOrWhiteSpace(snap.LocalHostUrl) ? StreamerPrivacyService.RedactedTag : snap.LocalHostUrl,
            Members = members
        };
    }

    /// <summary>
    /// Raised outside internal locks when wing membership, connection state, or member vitals change.
    /// </summary>
    public event Action<WingSyncSnapshot>? SnapshotUpdated;

    public WingSyncService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));

        _fileWatcher.StateUpdated += OnShipStateUpdated;
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
        ConfigureFromConfig();
        _workerTask = Task.Run(RunWorkerLoopAsync);
    }

    /// <summary>
    /// Validates a Host or Relay WebSocket URL: allows plaintext ws:// only on loopback/private LAN/VPN; requires wss:// otherwise.
    /// </summary>
    public static bool IsAllowedWingEndpointUrl(string? rawUrl, out bool isPrivateNetwork, out string reason)
    {
        isPrivateNetwork = false;
        reason = "";
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            reason = "WebSocket URL is empty.";
            return false;
        }

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
        {
            reason = "Malformed WebSocket URL.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            reason = "Userinfo credentials inside URLs are forbidden.";
            return false;
        }

        bool isWs = string.Equals(uri.Scheme, "ws", StringComparison.OrdinalIgnoreCase);
        bool isWss = string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase);
        if (!isWs && !isWss)
        {
            reason = "Scheme must be wss:// (or ws:// on private LAN/VPN only).";
            return false;
        }

        string host = uri.DnsSafeHost;
        if (string.IsNullOrWhiteSpace(host))
        {
            reason = "URL host is missing.";
            return false;
        }

        isPrivateNetwork = IsPrivateOrLoopbackHost(host);
        if (isWs && !isPrivateNetwork)
        {
            reason = "Plain ws:// is allowed only on localhost, RFC1918 LAN, or Tailscale/CGNAT subnets; use wss:// for remote relays.";
            return false;
        }

        return true;
    }

    private static bool IsPrivateOrLoopbackHost(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!IPAddress.TryParse(host, out var ip))
        {
            if (host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var addrs = Dns.GetHostAddresses(host);
                    return addrs.Length > 0 && addrs.All(IsPrivateOrLoopbackIp);
                }
                catch
                {
                    return false;
                }
            }
            return false;
        }

        return IsPrivateOrLoopbackIp(ip);
    }

    private static bool IsPrivateOrLoopbackIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip))
            return true;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            if (b[0] == 10)
                return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                return true;
            if (b[0] == 192 && b[1] == 168)
                return true;
            if (b[0] == 169 && b[1] == 254)
                return true;
            // CGNAT / Tailscale 100.64.0.0/10
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                return true;
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal;

        return false;
    }

    public static string GenerateSecretKey() => WingSyncCrypto.GenerateRoomSecretKey();

    public void SetHostEndpointInfo(string wsHostUrl, string certSha256Fingerprint)
    {
        var cfg = SnapshotWingConfig();
        bool changed = false;
        WingSyncSnapshot? snap = null;
        lock (_syncLock)
        {
            string cleanUrl = wsHostUrl ?? "";
            string cleanFp = ConfigService.NormalizeSha256Fingerprint(certSha256Fingerprint);
            if (!string.Equals(_hostWsUrl, cleanUrl, StringComparison.Ordinal) ||
                !string.Equals(_hostCertFingerprint, cleanFp, StringComparison.Ordinal))
            {
                _hostWsUrl = cleanUrl;
                _hostCertFingerprint = cleanFp;
                snap = BuildSnapshotLocked(cfg, DateTimeOffset.UtcNow);
                Volatile.Write(ref _current, snap);
                changed = true;
            }
        }

        if (changed && snap is not null)
            PublishSnapshot(snap);
    }

    public void ConfigureFromConfig()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var cfg = SnapshotWingConfig();
        _enabled = cfg.EnableWingSync;
        string roomKey = $"{cfg.Mode}|{cfg.RoomId}|{cfg.RelayUrl}|{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cfg.SecretKey ?? "")))}";
        bool closeHostClients = !cfg.EnableWingSync || !string.Equals(cfg.Mode, "host", StringComparison.OrdinalIgnoreCase);
        CancellationTokenSource? prevSessionCts;
        CancellationTokenSource? prevHostSessionCts = null;

        WingSyncSnapshot snap;
        lock (_syncLock)
        {
            Interlocked.Increment(ref _reconnectNonce);
            prevSessionCts = _activeSessionCts;
            _activeSessionCts = null;

            bool roomChanged = !string.Equals(_lastRoomKey, roomKey, StringComparison.Ordinal);
            if (roomChanged)
            {
                _lastRoomKey = roomKey;
                _peers.Clear();
                _replayNonces.Clear();
                _replayNonceQueue.Clear();
                closeHostClients = true;
            }

            if (closeHostClients)
            {
                prevHostSessionCts = _hostSessionCts;
                _hostSessionCts = new CancellationTokenSource();
            }

            if (!cfg.EnableWingSync)
            {
                _peers.Clear();
                _replayNonces.Clear();
                _replayNonceQueue.Clear();
                _clientConnected = false;
                _runtimeStatus = SettingsLoc("wingStatusDisabled");
            }
            else if (!HasValidCredentials(cfg))
            {
                _peers.Clear();
                _clientConnected = false;
                _runtimeStatus = SettingsLoc("wingStatusCredsRequired");
            }
            else if (string.Equals(cfg.Mode, "host", StringComparison.OrdinalIgnoreCase))
            {
                _clientConnected = false;
                _runtimeStatus = _hostClients.IsEmpty ? SettingsLoc("wingStatusHostListening") : SettingsLocFmt("wingStatusHostActiveFmt", _hostClients.Count);
            }
            else
            {
                _runtimeStatus = SettingsLoc("wingStatusConnecting");
            }

            snap = BuildSnapshotLocked(cfg, DateTimeOffset.UtcNow);
            Volatile.Write(ref _current, snap);
        }

        try { prevSessionCts?.Cancel(); } catch { }
        if (prevHostSessionCts is not null)
        {
            try { prevHostSessionCts.Cancel(); } catch { }
            try { prevHostSessionCts.Dispose(); } catch { }
        }
        if (closeHostClients)
        {
            foreach (var (_, client) in _hostClients.ToArray())
                client.Outbound.Writer.TryComplete();
        }

        SignalWorker();
        PublishSnapshot(snap);
    }

    /// <summary>
    /// Clears cached commander-specific local sightings and combat timers when switching commander profile.
    /// </summary>
    public void ResetForCommanderSwitch()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        Volatile.Write(ref _localLastExobio, null);
        Volatile.Write(ref _lastUnderAttackUtcTicks, DateTimeOffset.MinValue.UtcTicks);
        _lastPayloadDigest = "";
        PublishUpdatedSnapshot();
    }

    public async Task HandleHostSocketAsync(WebSocket socket, CancellationToken requestCt)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var cfg = SnapshotWingConfig();
        if (!cfg.EnableWingSync ||
            !string.Equals(cfg.Mode, "host", StringComparison.OrdinalIgnoreCase) ||
            !HasValidCredentials(cfg))
        {
            await CloseWebSocketQuietlyAsync(socket, WebSocketCloseStatus.PolicyViolation, "Wing host disabled").ConfigureAwait(false);
            return;
        }

        if (_hostClients.Count >= MaxHostPeers)
        {
            await CloseWebSocketQuietlyAsync(socket, WebSocketCloseStatus.PolicyViolation, "Wing room full").ConfigureAwait(false);
            return;
        }

        CancellationTokenSource? linked = null;
        HostPeerClient? client = null;
        Task? sendPumpTask = null;
        int invalidFrames = 0;

        try
        {
            lock (_syncLock)
                linked = CancellationTokenSource.CreateLinkedTokenSource(requestCt, _lifetimeCts.Token, _hostSessionCts.Token);

            // Require a valid authenticated envelope before enrolling the peer or transmitting local state.
            byte[]? authFrame;
            using (var authTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(linked.Token))
            {
                authTimeoutCts.CancelAfter(HostAuthHandshakeTimeout);
                authFrame = await ReceiveBoundedTextFrameAsync(socket, WingSyncCrypto.MaxEnvelopeBytes, authTimeoutCts.Token).ConfigureAwait(false);
            }
            if (authFrame is null)
            {
                await CloseWebSocketQuietlyAsync(socket, WebSocketCloseStatus.PolicyViolation, "Authentication required").ConfigureAwait(false);
                return;
            }

            cfg = SnapshotWingConfig();
            if (!cfg.EnableWingSync || !string.Equals(cfg.Mode, "host", StringComparison.OrdinalIgnoreCase) || !HasValidCredentials(cfg))
                return;

            if (!WingSyncCrypto.TryDecryptEnvelope(cfg.SecretKey, cfg.RoomId, authFrame, out string authPayloadJson, out string authNonceKey, out string authErr) ||
                !TryAcceptVerifiedPeerPayload(authNonceKey, authPayloadJson, isHostMode: true))
            {
                AppDiagnosticsLogger.Warn("WingSync", $"Host rejected unauthenticated peer handshake: {(string.IsNullOrEmpty(authErr) ? "invalid payload" : authErr)}");
                await CloseWebSocketQuietlyAsync(socket, WebSocketCloseStatus.PolicyViolation, "Invalid authentication").ConfigureAwait(false);
                return;
            }

            lock (_syncLock)
            {
                if (_hostClients.Count >= MaxHostPeers)
                {
                    client = null;
                }
                else
                {
                    client = new HostPeerClient(Guid.NewGuid(), socket);
                    _hostClients[client.Id] = client;
                    if (string.Equals(cfg.Mode, "host", StringComparison.OrdinalIgnoreCase))
                        _runtimeStatus = SettingsLocFmt("wingStatusHostActiveFmt", _hostClients.Count);
                    var joinSnap = BuildSnapshotLocked(cfg, DateTimeOffset.UtcNow);
                    Volatile.Write(ref _current, joinSnap);
                }
            }

            if (client is null)
            {
                await CloseWebSocketQuietlyAsync(socket, WebSocketCloseStatus.PolicyViolation, "Wing room full").ConfigureAwait(false);
                return;
            }

            PublishSnapshot(Volatile.Read(ref _current));
            sendPumpTask = Task.Run(() => RunHostPeerSendPumpAsync(client, linked.Token), linked.Token);

            // Queue initial local state and relay the authenticated opening frame to other peers.
            if (TryBuildLocalEncryptedEnvelope(cfg, out byte[] initialFrame))
                client.Outbound.Writer.TryWrite(initialFrame);
            RelayToOtherHostPeers(client.Id, authFrame);

            while (socket.State == WebSocketState.Open && !linked.Token.IsCancellationRequested)
            {
                byte[]? frame;
                using (var idleCts = CancellationTokenSource.CreateLinkedTokenSource(linked.Token))
                {
                    idleCts.CancelAfter(HostReceiveIdleTimeout);
                    frame = await ReceiveBoundedTextFrameAsync(socket, WingSyncCrypto.MaxEnvelopeBytes, idleCts.Token).ConfigureAwait(false);
                }
                if (frame is null)
                    break;

                cfg = SnapshotWingConfig();
                if (!cfg.EnableWingSync || !string.Equals(cfg.Mode, "host", StringComparison.OrdinalIgnoreCase) || !HasValidCredentials(cfg))
                    break;

                if (!WingSyncCrypto.TryDecryptEnvelope(
                        cfg.SecretKey,
                        cfg.RoomId,
                        frame,
                        out string payloadJson,
                        out string nonceKey,
                        out string err))
                {
                    AppDiagnosticsLogger.Warn("WingSync", $"Host rejected peer frame: {err}");
                    if (++invalidFrames >= 2)
                    {
                        await CloseWebSocketQuietlyAsync(socket, WebSocketCloseStatus.PolicyViolation, "Invalid authentication").ConfigureAwait(false);
                        break;
                    }
                    continue;
                }

                if (!TryAcceptVerifiedPeerPayload(nonceKey, payloadJson, isHostMode: true))
                {
                    if (++invalidFrames >= 5)
                    {
                        await CloseWebSocketQuietlyAsync(socket, WebSocketCloseStatus.PolicyViolation, "Rejected frames").ConfigureAwait(false);
                        break;
                    }
                    continue;
                }

                invalidFrames = 0;
                RelayToOtherHostPeers(client.Id, frame);
            }
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown or timeout
        }
        catch (ObjectDisposedException)
        {
            // Disposed during shutdown
        }
        catch (WebSocketException)
        {
            // Peer disconnected
        }
        finally
        {
            if (client is not null)
            {
                _hostClients.TryRemove(client.Id, out _);
                client.Outbound.Writer.TryComplete();
            }
            linked?.Dispose();
            if (sendPumpTask is not null)
            {
                try { await Task.WhenAny(sendPumpTask, Task.Delay(500)).ConfigureAwait(false); } catch { }
            }
            await CloseWebSocketQuietlyAsync(socket, WebSocketCloseStatus.NormalClosure, "Closed").ConfigureAwait(false);
            PublishUpdatedSnapshot();
        }
    }

    private static async Task RunHostPeerSendPumpAsync(HostPeerClient peer, CancellationToken ct)
    {
        try
        {
            await foreach (var frame in peer.Outbound.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (peer.Socket.State != WebSocketState.Open)
                    break;
                using var sendTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                sendTimeout.CancelAfter(PeerSendTimeout);
                await peer.Socket.SendAsync(frame, WebSocketMessageType.Text, endOfMessage: true, sendTimeout.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // Peer send failed/timed out; receive loop handles teardown.
        }
    }

    private async Task RunWorkerLoopAsync()
    {
        CancellationToken token = _lifetimeCts.Token;
        int backoffMs = 1500;

        try
        {
            while (!token.IsCancellationRequested)
            {
                var cfg = SnapshotWingConfig();
                if (!cfg.EnableWingSync || !HasValidCredentials(cfg))
                {
                    await WaitWakeAsync(5000, token).ConfigureAwait(false);
                    backoffMs = 1500;
                    continue;
                }

                if (string.Equals(cfg.Mode, "host", StringComparison.OrdinalIgnoreCase))
                {
                    BroadcastLocalToHostClients(cfg, forceHeartbeat: false);
                    PruneStalePeersAndRefresh();
                    await WaitWakeAsync(1500, token).ConfigureAwait(false);
                    backoffMs = 1500;
                    continue;
                }

                // Client / Private Relay mode
                if (!IsAllowedWingEndpointUrl(cfg.RelayUrl, out bool isPrivateNet, out string urlErr))
                {
                    UpdateClientState(connected: false, SettingsLocFmt("wingStatusBlockedUrlFmt", urlErr));
                    await WaitWakeAsync(5000, token).ConfigureAwait(false);
                    continue;
                }

                int sessionNonce = Volatile.Read(ref _reconnectNonce);
                bool cleanDisconnect = await RunClientSessionAsync(cfg, isPrivateNet, sessionNonce, token).ConfigureAwait(false);
                backoffMs = cleanDisconnect ? 1500 : Math.Min(backoffMs * 2, 30000);
                await WaitWakeAsync(backoffMs, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown
        }
        catch (ObjectDisposedException)
        {
            // Disposed during shutdown
        }
    }

    private async Task<bool> RunClientSessionAsync(WingConfigSnapshot cfg, bool isPrivateNet, int expectedNonce, CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        string pinnedFp = ConfigService.NormalizeSha256Fingerprint(cfg.CertFingerprint);
        if (!string.IsNullOrWhiteSpace(cfg.CertFingerprint) && string.IsNullOrEmpty(pinnedFp))
        {
            UpdateClientState(connected: false, SettingsLoc("wingStatusInvalidCertFp"));
            return false;
        }
        bool allowPrivateSelfSigned = cfg.AllowPrivateSelfSigned && isPrivateNet;

        ws.Options.RemoteCertificateValidationCallback = (_, certificate, _, sslPolicyErrors) =>
        {
            if (!string.IsNullOrEmpty(pinnedFp))
            {
                if (certificate is null)
                    return false;
                string actualFp = certificate.GetCertHashString(HashAlgorithmName.SHA256).ToUpperInvariant();
                return actualFp.Length == pinnedFp.Length &&
                       CryptographicOperations.FixedTimeEquals(
                           Encoding.ASCII.GetBytes(actualFp),
                           Encoding.ASCII.GetBytes(pinnedFp));
            }

            if (sslPolicyErrors == SslPolicyErrors.None)
                return true;

            return allowPrivateSelfSigned;
        };

        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_syncLock)
            _activeSessionCts = sessionCts;

        try
        {
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            await ws.ConnectAsync(new Uri(cfg.RelayUrl.Trim()), connectTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || Volatile.Read(ref _reconnectNonce) != expectedNonce)
        {
            lock (_syncLock)
            {
                if (ReferenceEquals(_activeSessionCts, sessionCts))
                    _activeSessionCts = null;
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            lock (_syncLock)
            {
                if (ReferenceEquals(_activeSessionCts, sessionCts))
                    _activeSessionCts = null;
            }
            AppDiagnosticsLogger.Warn("WingSync", "Relay connect timed out.");
            UpdateClientState(connected: false, SettingsLoc("wingStatusTimedOut"));
            return false;
        }
        catch (Exception ex)
        {
            lock (_syncLock)
            {
                if (ReferenceEquals(_activeSessionCts, sessionCts))
                    _activeSessionCts = null;
            }
            AppDiagnosticsLogger.Warn("WingSync", $"Relay connect failed: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
            UpdateClientState(connected: false, SettingsLoc("wingStatusConnFailed"));
            return false;
        }

        UpdateClientState(connected: true, SettingsLoc("wingStatusConnectedE2ee"));

        var receiveTask = Task.Run(() => ClientReceiveLoopAsync(ws, sessionCts), sessionCts.Token);

        try
        {
            DateTimeOffset lastHeartbeat = DateTimeOffset.MinValue;
            string lastSentDigest = "";

            while (ws.State == WebSocketState.Open &&
                   !sessionCts.Token.IsCancellationRequested &&
                   Volatile.Read(ref _reconnectNonce) == expectedNonce)
            {
                var currentCfg = SnapshotWingConfig();
                if (!currentCfg.EnableWingSync ||
                    string.Equals(currentCfg.Mode, "host", StringComparison.OrdinalIgnoreCase) ||
                    !HasValidCredentials(currentCfg))
                {
                    break;
                }

                var (localMember, digest) = BuildLocalMemberSnapshot();
                DateTimeOffset now = DateTimeOffset.UtcNow;
                if (!string.Equals(digest, lastSentDigest, StringComparison.Ordinal) ||
                    (now - lastHeartbeat) >= HeartbeatInterval)
                {
                    byte[] envelope = EncryptMemberPayload(currentCfg, localMember, now);
                    using var sendTimeout = CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token);
                    sendTimeout.CancelAfter(PeerSendTimeout);
                    await ws.SendAsync(envelope, WebSocketMessageType.Text, endOfMessage: true, sendTimeout.Token).ConfigureAwait(false);
                    lastSentDigest = digest;
                    lastHeartbeat = now;
                }

                PruneStalePeersAndRefresh();
                await WaitWakeAsync(1500, sessionCts.Token).ConfigureAwait(false);
            }

            sessionCts.Cancel();
            try { await receiveTask.ConfigureAwait(false); } catch { }
            await CloseWebSocketQuietlyAsync(ws, WebSocketCloseStatus.NormalClosure, "Client closed").ConfigureAwait(false);
            UpdateClientState(connected: false, SnapshotWingConfig().EnableWingSync ? SettingsLoc("wingStatusDisconnected") : SettingsLoc("wingStatusDisabled"));
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || Volatile.Read(ref _reconnectNonce) != expectedNonce)
        {
            sessionCts.Cancel();
            try { await receiveTask.ConfigureAwait(false); } catch { }
            return true;
        }
        catch (Exception ex)
        {
            sessionCts.Cancel();
            try { await receiveTask.ConfigureAwait(false); } catch { }
            AppDiagnosticsLogger.Warn("WingSync", $"Client loop ended: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
            UpdateClientState(connected: false, SettingsLoc("wingStatusReconnecting"));
            return false;
        }
        finally
        {
            lock (_syncLock)
            {
                if (ReferenceEquals(_activeSessionCts, sessionCts))
                    _activeSessionCts = null;
            }
        }
    }

    private async Task ClientReceiveLoopAsync(WebSocket ws, CancellationTokenSource sessionCts)
    {
        var ct = sessionCts.Token;
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                byte[]? frame = await ReceiveBoundedTextFrameAsync(ws, WingSyncCrypto.MaxEnvelopeBytes, ct).ConfigureAwait(false);
                if (frame is null)
                    break;

                var cfg = SnapshotWingConfig();
                if (!cfg.EnableWingSync || !HasValidCredentials(cfg))
                    break;

                if (WingSyncCrypto.TryDecryptEnvelope(
                        cfg.SecretKey,
                        cfg.RoomId,
                        frame,
                        out string payloadJson,
                        out string nonceKey,
                        out _))
                {
                    TryAcceptVerifiedPeerPayload(nonceKey, payloadJson, isHostMode: false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected cancellation
        }
        catch (WebSocketException)
        {
            // Socket dropped
        }
        finally
        {
            try { sessionCts.Cancel(); } catch { }
        }
    }

    internal bool TryAcceptVerifiedPeerEnvelopeForTest(ReadOnlySpan<byte> envelopeUtf8, string secretKey, string roomId) =>
        WingSyncCrypto.TryDecryptEnvelope(secretKey, roomId, envelopeUtf8, out string payloadJson, out string nonceKey, out _) &&
        TryAcceptVerifiedPeerPayload(nonceKey, payloadJson, isHostMode: true);

    private bool TryAcceptVerifiedPeerPayload(string nonceKey, string payloadJson, bool isHostMode)
    {
        WingWirePayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<WingWirePayload>(payloadJson, HttpClientHeaderDefaults.CamelCaseJsonOptions);
        }
        catch (JsonException)
        {
            return false;
        }

        if (payload is null || string.IsNullOrWhiteSpace(payload.Commander))
            return false;

        var cfg = SnapshotWingConfig();
        string localCommander = (_fileWatcher.State.CommanderName ?? "").Trim();
        string peerCommander = JournalEventHelpers.TruncateSafe(payload.Commander, MaxPeerStringLength);
        string shipName = JournalEventHelpers.TruncateSafe(payload.ShipName, MaxPeerStringLength);
        string starSystem = JournalEventHelpers.TruncateSafe(payload.StarSystem, MaxPeerStringLength);
        string bodyName = JournalEventHelpers.TruncateSafe(payload.BodyName, MaxPeerStringLength);
        string targetName = JournalEventHelpers.TruncateSafe(payload.TargetName, MaxPeerStringLength);
        WingExobioSighting? exobio = payload.LastExobio is null
            ? null
            : new WingExobioSighting(
                JournalEventHelpers.TruncateSafe(payload.LastExobio.Species, MaxPeerStringLength),
                JournalEventHelpers.TruncateSafe(payload.LastExobio.BodyName, MaxPeerStringLength),
                payload.LastExobio.Latitude is double lat && double.IsFinite(lat) && lat is >= -90.0 and <= 90.0 ? Math.Round(lat, 2) : null,
                payload.LastExobio.Longitude is double lon && double.IsFinite(lon) && lon is >= -180.0 and <= 180.0 ? Math.Round(lon, 2) : null,
                payload.LastExobio.TimestampUtc == default ? DateTimeOffset.UtcNow : payload.LastExobio.TimestampUtc.ToUniversalTime());

        double shieldPct = double.IsFinite(payload.ShieldPercent) ? Math.Clamp(Math.Round(payload.ShieldPercent, 1), 0, 100) : 0.0;
        double hullPct = double.IsFinite(payload.HullPercent) ? Math.Clamp(Math.Round(payload.HullPercent, 1), 0, 100) : 0.0;
        double fuelPct = double.IsFinite(payload.FuelPercent) ? Math.Clamp(Math.Round(payload.FuelPercent, 1), 0, 100) : 0.0;

        WingSyncSnapshot snap;
        lock (_syncLock)
        {
            if (!_replayNonces.Add(nonceKey))
                return false;

            _replayNonceQueue.Enqueue(nonceKey);
            while (_replayNonceQueue.Count > MaxReplayNonces)
            {
                string oldest = _replayNonceQueue.Dequeue();
                _replayNonces.Remove(oldest);
            }

            if (string.Equals(peerCommander, localCommander, StringComparison.OrdinalIgnoreCase))
                return true; // Do not duplicate local pilot into remote peer dictionary

            if (!_peers.ContainsKey(peerCommander) && _peers.Count >= MaxTrackedPeers)
                return false;

            _peers[peerCommander] = new WingMemberTelemetry(
                peerCommander,
                shipName,
                starSystem,
                bodyName,
                shieldPct,
                hullPct,
                fuelPct,
                payload.UnderAttack,
                payload.HardpointsDeployed,
                payload.InSupercruise,
                targetName,
                exobio,
                DateTimeOffset.UtcNow,
                IsLocal: false);

            if (isHostMode)
                _runtimeStatus = SettingsLocFmt("wingStatusHostActiveFmt", _hostClients.Count);

            snap = BuildSnapshotLocked(cfg, DateTimeOffset.UtcNow);
            Volatile.Write(ref _current, snap);
        }

        PublishSnapshot(snap);
        return true;
    }

    private void BroadcastLocalToHostClients(WingConfigSnapshot cfg, bool forceHeartbeat)
    {
        if (_hostClients.IsEmpty)
            return;

        var (localMember, digest) = BuildLocalMemberSnapshot();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (!forceHeartbeat &&
            string.Equals(digest, _lastPayloadDigest, StringComparison.Ordinal) &&
            (now - _lastBroadcastUtc) < HeartbeatInterval)
        {
            return;
        }

        byte[] frame = EncryptMemberPayload(cfg, localMember, now);
        _lastPayloadDigest = digest;
        _lastBroadcastUtc = now;

        foreach (var (_, peer) in _hostClients)
            peer.Outbound.Writer.TryWrite(frame);
    }

    private void RelayToOtherHostPeers(Guid senderId, byte[] frame)
    {
        foreach (var (id, peer) in _hostClients)
        {
            if (id != senderId)
                peer.Outbound.Writer.TryWrite(frame);
        }
    }

    private bool TryBuildLocalEncryptedEnvelope(WingConfigSnapshot cfg, out byte[] frame)
    {
        if (!HasValidCredentials(cfg))
        {
            frame = [];
            return false;
        }

        var (member, _) = BuildLocalMemberSnapshot();
        frame = EncryptMemberPayload(cfg, member, DateTimeOffset.UtcNow);
        return true;
    }

    private static byte[] EncryptMemberPayload(WingConfigSnapshot cfg, WingMemberTelemetry m, DateTimeOffset nowUtc)
    {
        var wire = new WingWirePayload
        {
            Commander = m.Commander,
            ShipName = m.ShipName,
            StarSystem = m.StarSystem,
            BodyName = m.BodyName,
            ShieldPercent = m.ShieldPercent,
            HullPercent = m.HullPercent,
            FuelPercent = m.FuelPercent,
            UnderAttack = m.UnderAttack,
            HardpointsDeployed = m.HardpointsDeployed,
            InSupercruise = m.InSupercruise,
            TargetName = m.TargetName,
            LastExobio = m.LastExobio,
            SentAtUtc = nowUtc
        };
        string json = JsonSerializer.Serialize(wire, HttpClientHeaderDefaults.CamelCaseJsonOptions);
        return WingSyncCrypto.EncryptEnvelope(cfg.SecretKey, cfg.RoomId, json, nowUtc);
    }

    private (WingMemberTelemetry Member, string Digest) BuildLocalMemberSnapshot()
    {
        var s = _fileWatcher.State;
        double shieldPct = s.ShieldsUp ? 100.0 : 0.0;
        double rawHull = double.IsFinite(s.HullHealth) ? s.HullHealth : 100.0;
        double hullPct = s.HasHullTelemetry ? Math.Clamp(Math.Round(rawHull, 1), 0.0, 100.0) : 100.0;
        double fuelPct;
        if (s.InSRV)
        {
            if (s.HasFuelTelemetry && double.IsFinite(s.FuelMain) && s.FuelMain >= 0 && s.FuelMain <= 1.0)
            {
                double srvTank = s.HasFuelCapacity && double.IsFinite(s.FuelMax) && s.FuelMax is > 0.1 and <= 1.0
                    ? s.FuelMax
                    : FlightSafetyCopilotService.SrvDefaultTankTons;
                fuelPct = Math.Clamp(Math.Round(s.FuelMain * 100.0 / srvTank, 1), 0.0, 100.0);
            }
            else
            {
                fuelPct = 0.0;
            }
        }
        else
        {
            fuelPct = s.HasFuelCapacity && double.IsFinite(s.FuelMax) && s.FuelMax > 0 && double.IsFinite(s.FuelMain)
                ? Math.Clamp(Math.Round(s.FuelMain * 100.0 / s.FuelMax, 1), 0.0, 100.0)
                : (s.HasFuelTelemetry ? 100.0 : 0.0);
        }

        var lastAttack = new DateTimeOffset(Volatile.Read(ref _lastUnderAttackUtcTicks), TimeSpan.Zero);
        bool underAttack = (DateTimeOffset.UtcNow - lastAttack) <= TimeSpan.FromSeconds(10) || s.BeingInterdicted;
        string targetName = s.CurrentTarget is null
            ? ""
            : (!string.IsNullOrWhiteSpace(s.CurrentTarget.PilotName)
                ? s.CurrentTarget.PilotName
                : s.CurrentTarget.Ship);
        if (s.CurrentTarget is { } t && t.Bounty > 0 && !string.IsNullOrWhiteSpace(targetName))
            targetName = $"{targetName} ({t.LegalStatus})";

        WingExobioSighting? exobio = Volatile.Read(ref _localLastExobio);

        string cmdr = string.IsNullOrWhiteSpace(s.CommanderName) ? "CMDR" : s.CommanderName.Trim();
        string ship = !string.IsNullOrWhiteSpace(s.ShipName) &&
                      !string.Equals(s.ShipName, "---", StringComparison.Ordinal) &&
                      !string.Equals(s.ShipName, "NO SIGNAL", StringComparison.Ordinal) &&
                      !string.Equals(s.ShipName, "SIN SEÑAL", StringComparison.Ordinal)
            ? s.ShipName
            : (s.ShipType ?? "");

        var member = new WingMemberTelemetry(
            cmdr,
            ship,
            s.CurrentSystem ?? "",
            s.BodyName ?? "",
            shieldPct,
            hullPct,
            fuelPct,
            underAttack,
            s.HardpointsDeployed,
            s.Supercruise,
            targetName,
            exobio,
            DateTimeOffset.UtcNow,
            IsLocal: true);

        string digest = $"{cmdr}|{ship}|{member.StarSystem}|{member.BodyName}|{shieldPct}|{hullPct}|{fuelPct}|{underAttack}|{s.HardpointsDeployed}|{s.Supercruise}|{targetName}|{exobio?.Species}|{exobio?.TimestampUtc.ToUnixTimeSeconds()}";
        return (member, digest);
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 || gameEvent.IsHistorical || gameEvent.IsReplay || _fileWatcher.IsReplayMode)
            return;

        if (string.Equals(gameEvent.EventType, "ScanOrganic", StringComparison.OrdinalIgnoreCase))
        {
            string species = JsonElementExtensions.GetStr(gameEvent.Data, "Species_Localised")
                ?? JsonElementExtensions.GetStr(gameEvent.Data, "Species")
                ?? "";
            if (!string.IsNullOrWhiteSpace(species))
            {
                var st = _fileWatcher.State;
                string body = !string.IsNullOrWhiteSpace(st.BodyName)
                    ? st.BodyName
                    : (JsonElementExtensions.GetStr(gameEvent.Data, "BodyName") ?? "");
                double? lat = st.HasLatLong && double.IsFinite(st.Latitude) ? Math.Round(st.Latitude, 2) : null;
                double? lon = st.HasLatLong && double.IsFinite(st.Longitude) ? Math.Round(st.Longitude, 2) : null;

                Volatile.Write(ref _localLastExobio, new WingExobioSighting(species, body, lat, lon, DateTimeOffset.UtcNow));

                if (_enabled)
                    SignalWorker();
            }
        }
        else if (string.Equals(gameEvent.EventType, "UnderAttack", StringComparison.OrdinalIgnoreCase))
        {
            Volatile.Write(ref _lastUnderAttackUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
            if (_enabled)
                SignalWorker();
        }
    }

    private void OnShipStateUpdated(ShipState _)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_enabled || _fileWatcher.IsReplayMode)
            return;
        SignalWorker();
    }

    private void UpdateClientState(bool connected, string statusText)
    {
        var cfg = SnapshotWingConfig();
        WingSyncSnapshot snap;
        lock (_syncLock)
        {
            _clientConnected = connected;
            _runtimeStatus = statusText;
            snap = BuildSnapshotLocked(cfg, DateTimeOffset.UtcNow);
            Volatile.Write(ref _current, snap);
        }

        PublishSnapshot(snap);
    }

    private void PruneStalePeersAndRefresh()
    {
        var cfg = SnapshotWingConfig();
        bool removedAny = false;
        WingSyncSnapshot? snap = null;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        lock (_syncLock)
        {
            foreach (var key in _peers.Where(kv => (now - kv.Value.LastSeenUtc) > PeerTimeout).Select(kv => kv.Key).ToList())
            {
                _peers.Remove(key);
                removedAny = true;
            }

            if (removedAny)
            {
                if (string.Equals(cfg.Mode, "host", StringComparison.OrdinalIgnoreCase))
                    _runtimeStatus = _hostClients.IsEmpty ? SettingsLoc("wingStatusHostListening") : SettingsLocFmt("wingStatusHostActiveFmt", _hostClients.Count);
                snap = BuildSnapshotLocked(cfg, now);
                Volatile.Write(ref _current, snap);
            }
        }

        if (removedAny && snap is not null)
            PublishSnapshot(snap);
    }

    private void PublishUpdatedSnapshot()
    {
        var cfg = SnapshotWingConfig();
        WingSyncSnapshot snap;
        lock (_syncLock)
        {
            if (string.Equals(cfg.Mode, "host", StringComparison.OrdinalIgnoreCase))
                _runtimeStatus = _hostClients.IsEmpty ? SettingsLoc("wingStatusHostListening") : SettingsLocFmt("wingStatusHostActiveFmt", _hostClients.Count);
            snap = BuildSnapshotLocked(cfg, DateTimeOffset.UtcNow);
            Volatile.Write(ref _current, snap);
        }

        PublishSnapshot(snap);
    }

    private void PublishSnapshot(WingSyncSnapshot snap)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(SnapshotUpdated))
        {
            try { handler(snap); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("WingSync", $"Snapshot subscriber failed: {ex.Message}"); }
        }
    }

    private WingConfigSnapshot SnapshotWingConfig()
    {
        lock (ConfigService.StateSyncRoot)
        {
            var c = _configService.Current;
            return new WingConfigSnapshot(
                c.EnableWingSync,
                c.WingSyncMode,
                c.WingSyncRoomId,
                c.WingSyncSecretKey,
                c.WingSyncRelayUrl,
                c.WingSyncCertFingerprint,
                c.WingSyncAllowPrivateSelfSigned);
        }
    }

    private WingSyncSnapshot BuildSnapshotLocked(WingConfigSnapshot cfg, DateTimeOffset now)
    {
        var members = new List<WingMemberTelemetry>(1 + _peers.Count);
        if (cfg.EnableWingSync)
        {
            var (localMember, _) = BuildLocalMemberSnapshot();
            members.Add(localMember);
        }
        members.AddRange(_peers.Values.OrderBy(static m => m.Commander, StringComparer.OrdinalIgnoreCase));

        bool isHost = string.Equals(cfg.Mode, "host", StringComparison.OrdinalIgnoreCase);
        bool connected = cfg.EnableWingSync && (isHost ? (!string.IsNullOrEmpty(_hostWsUrl) || !_hostClients.IsEmpty) : _clientConnected);
        int peerCount = _peers.Count;

        return new WingSyncSnapshot(
            cfg.EnableWingSync,
            cfg.Mode,
            connected,
            cfg.RoomId,
            _runtimeStatus ?? SettingsLoc("wingStatusDisabled"),
            _hostWsUrl,
            _hostCertFingerprint,
            peerCount,
            members,
            now);
    }

    private static bool HasValidCredentials(WingConfigSnapshot cfg) =>
        !string.IsNullOrWhiteSpace(cfg.RoomId) &&
        !string.IsNullOrWhiteSpace(cfg.SecretKey) &&
        cfg.SecretKey.Length >= 12;

    internal static async Task<byte[]?> ReceiveBoundedTextFrameAsync(WebSocket ws, int maxBytes, CancellationToken ct)
    {
        int chunkSize = Math.Min(maxBytes, 4096);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            using var ms = new MemoryStream();
            int fragments = 0;
            while (true)
            {
                if (++fragments > MaxFrameFragments)
                    return null;
                var result = await ws.ReceiveAsync(buffer.AsMemory(0, chunkSize), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                    return null;
                if (result.MessageType != WebSocketMessageType.Text)
                    return null;
                if (ms.Length + result.Count > maxBytes)
                    return null;
                ms.Write(buffer, 0, result.Count);
                if (result.EndOfMessage)
                    return ms.ToArray();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task CloseWebSocketQuietlyAsync(WebSocket ws, WebSocketCloseStatus status, string reason)
    {
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
                await ws.CloseOutputAsync(status, reason, timeout.Token).ConfigureAwait(false);
            }
        }
        catch { }
    }

    private void SignalWorker()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        try
        {
            if (_workerWake.CurrentCount == 0)
                _workerWake.Release();
        }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task WaitWakeAsync(int ms, CancellationToken ct)
    {
        try
        {
            await _workerWake.WaitAsync(ms, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Timeout elapsed normally
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        try { _lifetimeCts.Cancel(); } catch { }
        CancellationTokenSource hostCts;
        lock (_syncLock)
            hostCts = _hostSessionCts;
        try { hostCts.Cancel(); } catch { }
        if (_workerWake.CurrentCount == 0)
        {
            try { _workerWake.Release(); }
            catch (SemaphoreFullException) { }
            catch (ObjectDisposedException) { }
        }
        foreach (var (id, client) in _hostClients.ToArray())
        {
            if (_hostClients.TryRemove(id, out _))
                client.Outbound.Writer.TryComplete();
        }
        try { Task.WhenAny(_workerTask, Task.Delay(400)).GetAwaiter().GetResult(); } catch { }
        if (_workerTask.IsCompleted)
        {
            try { hostCts.Dispose(); } catch { }
            try { _workerWake.Dispose(); } catch { }
            try { _lifetimeCts.Dispose(); } catch { }
        }
    }
}
