// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/WingSyncService.cs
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
using System.Threading.Tasks;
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
            // Nonce is random 96-bit per frame and ts is authenticated by AAD.
            nonceKey = env.nonce ?? "";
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
    private const int MaxReplayNonces = 256;
    private static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(4);

    private sealed class HostPeerClient(Guid id, WebSocket socket)
    {
        public Guid Id { get; } = id;
        public WebSocket Socket { get; } = socket;
        public SemaphoreSlim SendLock { get; } = new(1, 1);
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
    private string _runtimeStatus = "Disabled";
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
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(host, out var ip))
            return false;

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
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal)
                return true;
        }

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

        if (changed && snap is not null && Volatile.Read(ref _disposed) == 0)
            SnapshotUpdated?.Invoke(snap);
    }

    public void ConfigureFromConfig()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var cfg = SnapshotWingConfig();
        bool closeHostClients = !cfg.EnableWingSync || !string.Equals(cfg.Mode, "host", StringComparison.OrdinalIgnoreCase);

        WingSyncSnapshot snap;
        lock (_syncLock)
        {
            Interlocked.Increment(ref _reconnectNonce);
            if (!cfg.EnableWingSync)
            {
                _peers.Clear();
                _clientConnected = false;
                _runtimeStatus = "Disabled";
            }
            else if (!HasValidCredentials(cfg))
            {
                _peers.Clear();
                _clientConnected = false;
                _runtimeStatus = "Room ID and >=12-char secret key required";
            }
            else if (string.Equals(cfg.Mode, "host", StringComparison.OrdinalIgnoreCase))
            {
                _clientConnected = false;
                _runtimeStatus = _hostClients.IsEmpty ? "Host listening (/ws/wing)" : $"Host active ({_hostClients.Count} peers)";
            }
            else
            {
                _runtimeStatus = "Connecting to relay...";
            }

            snap = BuildSnapshotLocked(cfg, DateTimeOffset.UtcNow);
            Volatile.Write(ref _current, snap);
        }

        if (closeHostClients)
            _ = CloseAllHostClientsAsync("Wing Sync host mode disabled");

        SignalWorker();
        if (Volatile.Read(ref _disposed) == 0)
            SnapshotUpdated?.Invoke(snap);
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

        HostPeerClient client;
        WingSyncSnapshot joinSnap;
        lock (_syncLock)
        {
            if (_hostClients.Count >= MaxHostPeers)
            {
                client = null!;
                joinSnap = null!;
            }
            else
            {
                client = new HostPeerClient(Guid.NewGuid(), socket);
                _hostClients[client.Id] = client;
                if (string.Equals(cfg.Mode, "host", StringComparison.OrdinalIgnoreCase))
                    _runtimeStatus = $"Host active ({_hostClients.Count} peers)";
                joinSnap = BuildSnapshotLocked(cfg, DateTimeOffset.UtcNow);
                Volatile.Write(ref _current, joinSnap);
            }
        }

        if (client is null)
        {
            await CloseWebSocketQuietlyAsync(socket, WebSocketCloseStatus.PolicyViolation, "Wing room full").ConfigureAwait(false);
            return;
        }

        if (Volatile.Read(ref _disposed) == 0)
            SnapshotUpdated?.Invoke(joinSnap);

        CancellationTokenSource? linked = null;
        int invalidFrames = 0;

        try
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(requestCt, _lifetimeCts.Token);

            // Push initial local encrypted state to the newly joined wingmate.
            if (TryBuildLocalEncryptedEnvelope(cfg, out byte[] initialFrame))
                await SendFrameAsync(client, initialFrame, linked.Token).ConfigureAwait(false);

            while (socket.State == WebSocketState.Open && !linked.Token.IsCancellationRequested)
            {
                byte[]? frame = await ReceiveBoundedTextFrameAsync(socket, WingSyncCrypto.MaxEnvelopeBytes, linked.Token).ConfigureAwait(false);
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
                    continue;

                invalidFrames = 0;
                await RelayToOtherHostPeersAsync(client.Id, frame, linked.Token).ConfigureAwait(false);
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
        catch (WebSocketException)
        {
            // Peer disconnected
        }
        finally
        {
            linked?.Dispose();
            _hostClients.TryRemove(client.Id, out _);
            try { client.SendLock.Dispose(); } catch { }
            await CloseWebSocketQuietlyAsync(socket, WebSocketCloseStatus.NormalClosure, "Closed").ConfigureAwait(false);
            PublishUpdatedSnapshot();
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
                    await BroadcastLocalToHostClientsAsync(cfg, forceHeartbeat: false, token).ConfigureAwait(false);
                    PruneStalePeersAndRefresh();
                    await WaitWakeAsync(1500, token).ConfigureAwait(false);
                    backoffMs = 1500;
                    continue;
                }

                // Client / Private Relay mode
                if (!IsAllowedWingEndpointUrl(cfg.RelayUrl, out bool isPrivateNet, out string urlErr))
                {
                    UpdateClientState(connected: false, $"Blocked URL: {urlErr}");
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

        try
        {
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            await ws.ConnectAsync(new Uri(cfg.RelayUrl.Trim()), connectTimeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppDiagnosticsLogger.Warn("WingSync", $"Relay connect failed: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
            UpdateClientState(connected: false, "Connection failed (retrying)");
            return false;
        }

        UpdateClientState(connected: true, "Connected (E2EE AES-256-GCM)");

        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var receiveTask = Task.Run(() => ClientReceiveLoopAsync(ws, sessionCts.Token), sessionCts.Token);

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
                    await ws.SendAsync(envelope, WebSocketMessageType.Text, endOfMessage: true, sessionCts.Token).ConfigureAwait(false);
                    lastSentDigest = digest;
                    lastHeartbeat = now;
                }

                PruneStalePeersAndRefresh();
                await WaitWakeAsync(1500, sessionCts.Token).ConfigureAwait(false);
            }

            sessionCts.Cancel();
            try { await receiveTask.ConfigureAwait(false); } catch { }
            await CloseWebSocketQuietlyAsync(ws, WebSocketCloseStatus.NormalClosure, "Client closed").ConfigureAwait(false);
            UpdateClientState(connected: false, SnapshotWingConfig().EnableWingSync ? "Disconnected" : "Disabled");
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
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
            UpdateClientState(connected: false, "Reconnecting...");
            return false;
        }
    }

    private async Task ClientReceiveLoopAsync(WebSocket ws, CancellationToken ct)
    {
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
        string peerCommander = payload.Commander.Trim();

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

            _peers[peerCommander] = new WingMemberTelemetry(
                peerCommander,
                payload.ShipName ?? "",
                payload.StarSystem ?? "",
                payload.BodyName ?? "",
                shieldPct,
                hullPct,
                fuelPct,
                payload.UnderAttack,
                payload.HardpointsDeployed,
                payload.InSupercruise,
                payload.TargetName ?? "",
                payload.LastExobio,
                DateTimeOffset.UtcNow,
                IsLocal: false);

            if (isHostMode)
                _runtimeStatus = $"Host active ({_hostClients.Count} peers)";

            snap = BuildSnapshotLocked(cfg, DateTimeOffset.UtcNow);
            Volatile.Write(ref _current, snap);
        }

        if (Volatile.Read(ref _disposed) == 0)
            SnapshotUpdated?.Invoke(snap);
        return true;
    }

    private async Task BroadcastLocalToHostClientsAsync(WingConfigSnapshot cfg, bool forceHeartbeat, CancellationToken ct)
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
            await SendFrameAsync(peer, frame, ct).ConfigureAwait(false);
    }

    private async Task RelayToOtherHostPeersAsync(Guid senderId, byte[] frame, CancellationToken ct)
    {
        foreach (var (id, peer) in _hostClients)
        {
            if (id != senderId)
                await SendFrameAsync(peer, frame, ct).ConfigureAwait(false);
        }
    }

    private static async Task SendFrameAsync(HostPeerClient peer, byte[] frame, CancellationToken ct)
    {
        if (peer.Socket.State != WebSocketState.Open)
            return;

        try
        {
            await peer.SendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (peer.Socket.State == WebSocketState.Open)
                    await peer.Socket.SendAsync(frame, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
            }
            finally
            {
                peer.SendLock.Release();
            }
        }
        catch
        {
            // Ignore dropped peer send errors; receive loop cleans up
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
        double fuelPct = s.HasFuelCapacity && double.IsFinite(s.FuelMax) && s.FuelMax > 0 && double.IsFinite(s.FuelMain)
            ? Math.Clamp(Math.Round(s.FuelMain * 100.0 / s.FuelMax, 1), 0.0, 100.0)
            : (s.HasFuelTelemetry ? 100.0 : 0.0);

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
        string ship = !string.IsNullOrWhiteSpace(s.ShipName) && !string.Equals(s.ShipName, "SIN SEÑAL", StringComparison.Ordinal)
            ? s.ShipName
            : s.ShipType;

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

                if (SnapshotWingConfig().EnableWingSync)
                    SignalWorker();
            }
        }
        else if (string.Equals(gameEvent.EventType, "UnderAttack", StringComparison.OrdinalIgnoreCase))
        {
            Volatile.Write(ref _lastUnderAttackUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
            if (SnapshotWingConfig().EnableWingSync)
                SignalWorker();
        }
    }

    private void OnShipStateUpdated(ShipState _)
    {
        if (Volatile.Read(ref _disposed) != 0 || _fileWatcher.IsReplayMode || !SnapshotWingConfig().EnableWingSync)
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

        if (Volatile.Read(ref _disposed) == 0)
            SnapshotUpdated?.Invoke(snap);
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
                    _runtimeStatus = _hostClients.IsEmpty ? "Host listening (/ws/wing)" : $"Host active ({_hostClients.Count} peers)";
                snap = BuildSnapshotLocked(cfg, now);
                Volatile.Write(ref _current, snap);
            }
        }

        if (removedAny && snap is not null && Volatile.Read(ref _disposed) == 0)
            SnapshotUpdated?.Invoke(snap);
    }

    private void PublishUpdatedSnapshot()
    {
        var cfg = SnapshotWingConfig();
        WingSyncSnapshot snap;
        lock (_syncLock)
        {
            if (string.Equals(cfg.Mode, "host", StringComparison.OrdinalIgnoreCase))
                _runtimeStatus = _hostClients.IsEmpty ? "Host listening (/ws/wing)" : $"Host active ({_hostClients.Count} peers)";
            snap = BuildSnapshotLocked(cfg, DateTimeOffset.UtcNow);
            Volatile.Write(ref _current, snap);
        }

        if (Volatile.Read(ref _disposed) == 0)
            SnapshotUpdated?.Invoke(snap);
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
            _runtimeStatus,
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

    private static async Task<byte[]?> ReceiveBoundedTextFrameAsync(WebSocket ws, int maxBytes, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Min(maxBytes, 4096));
        try
        {
            using var ms = new MemoryStream();
            while (true)
            {
                var result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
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

    private async Task CloseAllHostClientsAsync(string reason)
    {
        var snapshot = _hostClients.ToArray();
        foreach (var (id, client) in snapshot)
        {
            if (_hostClients.TryRemove(id, out _))
                await CloseWebSocketQuietlyAsync(client.Socket, WebSocketCloseStatus.NormalClosure, reason).ConfigureAwait(false);
        }
    }

    private void SignalWorker()
    {
        if (Volatile.Read(ref _disposed) != 0 || _workerWake.CurrentCount > 0)
            return;
        try { _workerWake.Release(); }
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
        if (_workerWake.CurrentCount == 0)
        {
            try { _workerWake.Release(); }
            catch (SemaphoreFullException) { }
            catch (ObjectDisposedException) { }
        }
        foreach (var (id, client) in _hostClients.ToArray())
        {
            if (_hostClients.TryRemove(id, out _))
            {
                try { client.Socket.Dispose(); } catch { }
                try { client.SendLock.Dispose(); } catch { }
            }
        }
        try { Task.WhenAny(_workerTask, Task.Delay(400)).GetAwaiter().GetResult(); } catch { }
        if (_workerTask.IsCompleted)
        {
            try { _workerWake.Dispose(); } catch { }
            try { _lifetimeCts.Dispose(); } catch { }
        }
    }
}
