// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Integrations/EdastroCanonnService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Integrates EDAstro Deep Space Support Array (DSSA) Fleet Carrier
//              lookup and opt-in Canonn R&D scientific telemetry uploads.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;
using static HUDnopy.Services.JsonElementExtensions;

namespace HUDnopy.Services.Integrations;

/// <summary>
/// Provides EDAstro DSSA Fleet Carrier discovery (sorted by 3D distance) and opt-in Canonn R&D event uploads.
/// </summary>
public sealed class EdastroCanonnService : IDisposable
{
    private const string EdastroDssaUrl = "https://edastro.com/mapcharts/files/edsmPOI.csv";
    private const string CanonnPostEventUrl = "https://us-central1-canonn-api-236217.cloudfunctions.net/postEvent";
    private static readonly TimeSpan DssaCacheTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan DssaFailureCooldown = TimeSpan.FromMinutes(2);
    private static readonly FrozenSet<string> CanonnSupportedEvents = new[]
    {
        "CodexEntry",
        "ScanOrganic",
        "FSSSignalDiscovered",
        "SAASignalsFound"
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _dssaLock = new(1, 1);
    private readonly SemaphoreSlim _canonnGate = new(2, 2);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _lifetimeToken;

    private string Loc(string key)
    {
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;
        return SettingsTranslations.ForLanguage(lang)[key];
    }

    private string LocFmt(string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, Loc(key), args);
    private readonly Lock _dedupLock = new();
    private readonly HashSet<string> _uploadedCanonnKeys = new(StringComparer.Ordinal);
    private readonly Queue<string> _uploadedCanonnQueue = new();

    private List<DssaCarrierItem> _cachedDssa = new();
    private long _dssaFetchedAtUtcTicks;
    private long _dssaRetryAfterUtcTicks;
    private long _canonnCooldownUntilTicks;
    private int _canonnPendingCount;
    private int _canonnUploadedCount;
    private volatile string _lastStatus = "";
    private int _disposed;

    public int CanonnUploadedCount => Volatile.Read(ref _canonnUploadedCount);
    public string LastStatus { get => _lastStatus; private set => _lastStatus = value; }
    public event Action? StatusChanged;

    public EdastroCanonnService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents)
    {
        _configService = configService;
        _fileWatcher = fileWatcher;
        _gameEvents = gameEvents;

        _lifetimeToken = _disposeCts.Token;
        _httpClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(15), allowAutoRedirect: false);

        _gameEvents.JournalEventReceived += OnJournalEventReceived;
        _configService.ConfigChanged += OnConfigChanged;
    }

    private void OnConfigChanged(AppConfig cfg)
    {
        if (Volatile.Read(ref _disposed) != 0 || cfg.EnableEdastroDssa)
            return;

        Volatile.Write(ref _cachedDssa, new List<DssaCarrierItem>());
        Interlocked.Exchange(ref _dssaFetchedAtUtcTicks, 0L);
        if (!_fileWatcher.IsReplayMode && _fileWatcher.State.NearestDssaCarriers.Count > 0)
        {
            _fileWatcher.ApplyCapiEnrichment(s =>
            {
                if (!_fileWatcher.IsReplayMode && !_configService.Current.EnableEdastroDssa)
                    s.NearestDssaCarriers = new List<DssaCarrierItem>();
            });
        }
        RaiseStatusChanged();
    }

    private bool IsCanonnUploadPausedByPrivacy()
    {
        var (hideLoc, _, hideCmdr, _) = CommunitySyncHelpers.CaptureGlobalPrivacyFlags(_configService);
        return hideLoc || hideCmdr;
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 || gameEvent.IsHistorical || gameEvent.IsReplay || _fileWatcher.IsReplayMode)
            return;

        if (!_configService.Current.EnableCanonnUpload)
            return;

        if (!CanonnSupportedEvents.Contains(gameEvent.EventType))
            return;

        if (gameEvent.EventType == "FSSSignalDiscovered" && !IsScientificFssSignal(gameEvent.Data))
            return;

        if (IsCanonnUploadPausedByPrivacy())
            return;

        var state = _fileWatcher.State;
        if (state.IsLegacyGalaxy || CommunitySyncHelpers.IsBetaVersion(state))
            return;

        if (!HttpClientHeaderDefaults.IsValidCommanderName(state.CommanderName) ||
            !HttpClientHeaderDefaults.IsValidSystemName(state.CurrentSystem) ||
            state.StarPos is not { Length: 3 } starPos ||
            !starPos.All(double.IsFinite))
            return;

        if (Interlocked.Increment(ref _canonnPendingCount) > 20)
        {
            Interlocked.Decrement(ref _canonnPendingCount);
            return;
        }

        string dedupKey = BuildCanonnDedupKey(gameEvent, state);
        lock (_dedupLock)
        {
            if (!_uploadedCanonnKeys.Add(dedupKey))
            {
                Interlocked.Decrement(ref _canonnPendingCount);
                return;
            }
            _uploadedCanonnQueue.Enqueue(dedupKey);
            while (_uploadedCanonnQueue.Count > 512)
                _uploadedCanonnKeys.Remove(_uploadedCanonnQueue.Dequeue());
        }

        _ = Task.Run(() => UploadCanonnEventAsync(gameEvent, state, dedupKey));
    }

    private static bool IsScientificFssSignal(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
            return false;

        if (data.TryGetProperty("IsStation", out var st) && st.ValueKind == JsonValueKind.True)
            return false;

        if (data.TryGetProperty("USSType", out var uss) && uss.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(uss.GetString()))
            return false;

        string? signalType = GetStr(data, "SignalType");
        if (!string.IsNullOrEmpty(signalType) &&
            (signalType.Equals("FleetCarrier", StringComparison.OrdinalIgnoreCase) ||
             signalType.Equals("SquadronCarrier", StringComparison.OrdinalIgnoreCase) ||
             signalType.Contains("Station", StringComparison.OrdinalIgnoreCase) ||
             signalType.Equals("Outpost", StringComparison.OrdinalIgnoreCase) ||
             signalType.Equals("MegaShip", StringComparison.OrdinalIgnoreCase) ||
             signalType.Equals("USS", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return true;
    }

    private static string BuildCanonnDedupKey(GameJournalEvent gameEvent, ShipState state)
    {
        string timestamp = GetStr(gameEvent.Data, "timestamp") ?? gameEvent.Timestamp.ToString("O");
        string name = GetStr(gameEvent.Data, "Name") ?? GetStr(gameEvent.Data, "SignalName") ?? GetStr(gameEvent.Data, "BodyName") ?? "";
        return $"{gameEvent.EventType}|{state.SystemAddress}|{timestamp}|{name}";
    }

    /// <summary>
    /// Finds the nearest operational DSSA Fleet Carriers relative to the commander's 3D StarPos.
    /// </summary>
    public async Task<(bool Success, List<DssaCarrierItem> Carriers, string Message)> GetNearestDssaCarriersAsync(
        double[]? starPos = null,
        int limit = 15,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<DssaCarrierItem>(), "Service disposed");

        if (!_configService.Current.EnableEdastroDssa)
        {
            LastStatus = Loc("dssaDisabledMsg");
            return (false, new List<DssaCarrierItem>(), LastStatus);
        }

        string? fetchError = null;
        try
        {
            fetchError = await EnsureDssaDirectoryLoadedAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, new List<DssaCarrierItem>(), "Service disposed");
        }
        catch (ObjectDisposedException)
        {
            return (false, new List<DssaCarrierItem>(), "Service disposed");
        }

        if (Volatile.Read(ref _disposed) != 0)
            return (false, new List<DssaCarrierItem>(), "Service disposed");
        if (!_configService.Current.EnableEdastroDssa)
        {
            LastStatus = Loc("dssaDisabledMsg");
            return (false, new List<DssaCarrierItem>(), LastStatus);
        }

        var snapshot = Volatile.Read(ref _cachedDssa);
        if (snapshot.Count == 0 && !string.IsNullOrWhiteSpace(fetchError))
        {
            LastStatus = fetchError;
            RaiseStatusChanged();
            return (false, new List<DssaCarrierItem>(), fetchError);
        }

        double[] rawPos = starPos is { Length: 3 }
            ? starPos
            : (_fileWatcher.State.StarPos is { Length: 3 } sp ? sp : [0.0, 0.0, 0.0]);
        double rx = double.IsFinite(rawPos[0]) ? rawPos[0] : 0.0;
        double ry = double.IsFinite(rawPos[1]) ? rawPos[1] : 0.0;
        double rz = double.IsFinite(rawPos[2]) ? rawPos[2] : 0.0;

        var sorted = SortByDistance(snapshot, rx, ry, rz, Math.Clamp(limit, 1, 50));
        if (starPos is null && !_fileWatcher.IsReplayMode && _configService.Current.EnableEdastroDssa && Volatile.Read(ref _disposed) == 0)
        {
            var copyForState = new List<DssaCarrierItem>(sorted);
            _fileWatcher.ApplyCapiEnrichment(state =>
            {
                if (!_fileWatcher.IsReplayMode && _configService.Current.EnableEdastroDssa)
                    state.NearestDssaCarriers = copyForState;
            });
        }
        LastStatus = LocFmt("dssaNearestCarriersFmt", sorted.Count);
        RaiseStatusChanged();
        return (sorted.Count > 0, sorted, LastStatus);
    }

    private async Task<string?> EnsureDssaDirectoryLoadedAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return "Service disposed";

        long nowPreTicks = DateTimeOffset.UtcNow.UtcTicks;
        var cachedPre = Volatile.Read(ref _cachedDssa);
        long fetchedPreTicks = Interlocked.Read(ref _dssaFetchedAtUtcTicks);
        long retryPreTicks = Interlocked.Read(ref _dssaRetryAfterUtcTicks);
        if (cachedPre.Count > 0 && fetchedPreTicks > 0 && nowPreTicks - fetchedPreTicks < DssaCacheTtl.Ticks)
            return null;
        if (nowPreTicks < retryPreTicks)
            return cachedPre.Count > 0 ? null : "DSSA directory temporarily unavailable (retry cooldown active).";

        CancellationTokenSource? linkedCts = null;
        bool acquired = false;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            await _dssaLock.WaitAsync(effectiveCt).ConfigureAwait(false);
            acquired = true;
            long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
            var cached = Volatile.Read(ref _cachedDssa);
            long fetchedTicks = Interlocked.Read(ref _dssaFetchedAtUtcTicks);
            long retryTicks = Interlocked.Read(ref _dssaRetryAfterUtcTicks);
            if (Volatile.Read(ref _disposed) != 0)
                return "Service disposed";
            if (!_configService.Current.EnableEdastroDssa)
                return "EDAstro DSSA integration is disabled.";
            if (cached.Count > 0 && fetchedTicks > 0 && nowTicks - fetchedTicks < DssaCacheTtl.Ticks)
                return null;
            if (nowTicks < retryTicks)
                return cached.Count > 0 ? null : "DSSA directory temporarily unavailable (retry cooldown active).";

            using var resp = await _httpClient.GetAsync(EdastroDssaUrl, HttpCompletionOption.ResponseHeadersRead, effectiveCt).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Interlocked.Exchange(ref _dssaRetryAfterUtcTicks, DateTimeOffset.UtcNow.UtcTicks + DssaFailureCooldown.Ticks);
                return $"DSSA fetch failed: HTTP {(int)resp.StatusCode}";
            }

            string body = await HttpClientHeaderDefaults.ReadBoundedStringAsync(resp.Content, 10 * 1024 * 1024, effectiveCt).ConfigureAwait(false);
            ReadOnlySpan<char> trimmed = body.AsSpan().TrimStart('\uFEFF').TrimStart();
            var parsed = trimmed.Length > 0 && (trimmed[0] == '[' || trimmed[0] == '{')
                ? ParseDssaJson(body)
                : ParseDssaPoiCsv(body);
            if (Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableEdastroDssa)
                return "EDAstro DSSA integration is disabled.";
            if (parsed.Count > 0)
            {
                Volatile.Write(ref _cachedDssa, parsed);
                Interlocked.Exchange(ref _dssaFetchedAtUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
                Interlocked.Exchange(ref _dssaRetryAfterUtcTicks, 0L);
                return null;
            }
            else
            {
                Interlocked.Exchange(ref _dssaRetryAfterUtcTicks, DateTimeOffset.UtcNow.UtcTicks + DssaFailureCooldown.Ticks);
                return "DSSA fetch returned no carrier entries.";
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (!_lifetimeToken.IsCancellationRequested)
        {
            Interlocked.Exchange(ref _dssaRetryAfterUtcTicks, DateTimeOffset.UtcNow.UtcTicks + DssaFailureCooldown.Ticks);
            return "DSSA fetch timed out.";
        }
        catch (OperationCanceledException)
        {
            return "DSSA fetch cancelled.";
        }
        catch (ObjectDisposedException)
        {
            return "Service disposed";
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _dssaRetryAfterUtcTicks, DateTimeOffset.UtcNow.UtcTicks + DssaFailureCooldown.Ticks);
            string safeErr = AppDiagnosticsLogger.SanitizeText(ex.Message);
            AppDiagnosticsLogger.Warn("EDAstro", $"DSSA directory fetch failed: {safeErr}");
            return $"DSSA fetch error: {safeErr}";
        }
        finally
        {
            if (acquired)
            {
                try { _dssaLock.Release(); } catch (ObjectDisposedException) { }
            }
            linkedCts?.Dispose();
        }
    }

    internal static List<DssaCarrierItem> SortByDistance(
        IEnumerable<DssaCarrierItem> carriers,
        double refX,
        double refY,
        double refZ,
        int limit = 15)
    {
        if (!double.IsFinite(refX) || !double.IsFinite(refY) || !double.IsFinite(refZ) || limit <= 0)
            return new List<DssaCarrierItem>();

        var scored = new List<(DssaCarrierItem Carrier, double DistSq)>();
        foreach (var c in carriers)
        {
            if (!double.IsFinite(c.X) || !double.IsFinite(c.Y) || !double.IsFinite(c.Z))
                continue;
            double dx = c.X - refX;
            double dy = c.Y - refY;
            double dz = c.Z - refZ;
            double distSq = dx * dx + dy * dy + dz * dz;
            if (double.IsFinite(distSq))
                scored.Add((c, distSq));
        }

        scored.Sort(static (a, b) => a.DistSq.CompareTo(b.DistSq));
        int take = Math.Min(limit, scored.Count);
        var result = new List<DssaCarrierItem>(take);
        for (int i = 0; i < take; i++)
        {
            double dist = Math.Round(Math.Sqrt(scored[i].DistSq), 1);
            result.Add(scored[i].Carrier with { DistanceLy = dist });
        }
        return result;
    }

    internal static List<DssaCarrierItem> ParseDssaPoiCsv(string? csv)
    {
        var list = new List<DssaCarrierItem>();
        if (string.IsNullOrWhiteSpace(csv))
            return list;

        var fields = new List<string>(8);
        var sb = new StringBuilder(128);
        foreach (ReadOnlySpan<char> rawLine in csv.AsSpan().TrimStart('\uFEFF').EnumerateLines())
        {
            ReadOnlySpan<char> line = rawLine.Trim();
            if (line.IsEmpty ||
                (!line.StartsWith("DSSA", StringComparison.OrdinalIgnoreCase) &&
                 !line.StartsWith("\"DSSA", StringComparison.OrdinalIgnoreCase)))
                continue;

            ParseCsvLine(line, fields, sb);
            if (fields.Count < 7)
                continue;

            string poiType = fields[0].Trim();
            if (!poiType.StartsWith("DSSA", StringComparison.OrdinalIgnoreCase) ||
                poiType.Equals("DSSAunknown", StringComparison.OrdinalIgnoreCase))
                continue;

            string system = fields[6].Trim();
            if (string.IsNullOrWhiteSpace(system))
                continue;

            if (!double.TryParse(fields[3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double x) ||
                !double.TryParse(fields[4].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double y) ||
                !double.TryParse(fields[5].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double z) ||
                !double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
                continue;

            string id = fields[1].Trim();
            string rawName = fields[2].Trim();
            string callsign = id;
            int openBracket = rawName.IndexOf('[');
            int closeBracket = openBracket >= 0 ? rawName.IndexOf(']', openBracket + 1) : -1;
            if (closeBracket > openBracket + 1)
            {
                string bracketed = rawName.AsSpan(openBracket + 1, closeBracket - openBracket - 1).Trim().ToString();
                if (!string.IsNullOrEmpty(bracketed))
                    callsign = bracketed;
            }

            string region = "";
            int openParen = rawName.LastIndexOf('(');
            int closeParen = openParen >= 0 ? rawName.IndexOf(')', openParen + 1) : -1;
            if (openParen > closeBracket && closeParen == rawName.Length - 1 && closeParen > openParen + 1)
                region = rawName.AsSpan(openParen + 1, closeParen - openParen - 1).Trim().ToString();

            string name = openBracket > 0
                ? rawName[..openBracket].Trim()
                : (openParen > 0 && closeParen == rawName.Length - 1 ? rawName[..openParen].Trim() : rawName);
            if (string.IsNullOrWhiteSpace(name))
                name = string.IsNullOrWhiteSpace(rawName) ? callsign : rawName;

            string status = poiType.ToUpperInvariant() switch
            {
                "DSSACARRIER" or "DSSASEEN" => "Operational",
                "DSSATMP" => "Temporary",
                "DSSASUSPEND" => "Suspended",
                "DSSAUNDEPLOY" => "Undeployed",
                _ => "Operational"
            };

            list.Add(new DssaCarrierItem(callsign, name, system, region, status, 0, x, y, z));
        }

        return list;
    }

    private static void ParseCsvLine(ReadOnlySpan<char> line, List<string> fields, StringBuilder sb)
    {
        fields.Clear();
        sb.Clear();
        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == ',')
            {
                fields.Add(sb.ToString());
                sb.Clear();
            }
            else
            {
                sb.Append(c);
            }
        }

        fields.Add(sb.ToString());
    }

    internal static List<DssaCarrierItem> ParseDssaJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return ParseDssaJsonElement(doc.RootElement);
        }
        catch
        {
            return new List<DssaCarrierItem>();
        }
    }

    internal static List<DssaCarrierItem> ParseDssaJsonElement(JsonElement root)
    {
        var list = new List<DssaCarrierItem>();
        try
        {
            JsonElement arr = root;
            if (arr.ValueKind == JsonValueKind.Object && arr.TryGetProperty("carriers", out var inner))
                arr = inner;
            if (arr.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                string callsign = GetStr(item, "callsign") ?? GetStr(item, "id") ?? "";
                string name = GetStr(item, "name") ?? callsign;
                string system = GetStr(item, "system") ?? GetStr(item, "starSystem") ?? "";
                string region = GetStr(item, "region") ?? "";
                string status = GetStr(item, "status") ?? "Operational";

                if (string.IsNullOrWhiteSpace(system))
                    continue;

                double? xOpt, yOpt, zOpt;
                if (item.TryGetProperty("coords", out var coords) && coords.ValueKind == JsonValueKind.Object)
                {
                    xOpt = GetDouble(coords, "x");
                    yOpt = GetDouble(coords, "y");
                    zOpt = GetDouble(coords, "z");
                }
                else
                {
                    xOpt = GetDouble(item, "x");
                    yOpt = GetDouble(item, "y");
                    zOpt = GetDouble(item, "z");
                }

                if (!xOpt.HasValue || !yOpt.HasValue || !zOpt.HasValue)
                    continue;

                list.Add(new DssaCarrierItem(callsign, name, system, region, status, 0, xOpt.Value, yOpt.Value, zOpt.Value));
            }
        }
        catch
        {
            // Return whatever parsed cleanly.
        }

        return list;
    }

    private async Task UploadCanonnEventAsync(GameJournalEvent gameEvent, ShipState state, string dedupKey)
    {
        bool gateAcquired = false;
        bool notifyStatus = false;
        bool succeeded = false;
        try
        {
            await _canonnGate.WaitAsync(_lifetimeToken).ConfigureAwait(false);
            gateAcquired = true;
            if (Volatile.Read(ref _disposed) != 0 ||
                _fileWatcher.IsReplayMode ||
                !_configService.Current.EnableCanonnUpload ||
                IsCanonnUploadPausedByPrivacy())
                return;

            if (Interlocked.Read(ref _canonnCooldownUntilTicks) > DateTimeOffset.UtcNow.UtcTicks)
                return;

            string cmdr = HttpClientHeaderDefaults.CleanCommanderName(state.CommanderName);
            if (state.StarPos is not { Length: 3 } sp)
                return;

            var sanitizedEvent = CommunitySyncHelpers.SanitizeElementToDictionary(gameEvent.Data);
            var payload = new
            {
                gameState = new
                {
                    systemName = state.CurrentSystem,
                    systemAddress = state.SystemAddress,
                    systemCoordinates = sp,
                    bodyName = state.BodyName,
                    clientVersion = $"{HttpClientHeaderDefaults.ProductName} {HttpClientHeaderDefaults.ProductVersion}",
                    isBeta = CommunitySyncHelpers.IsBetaVersion(state),
                    isOdyssey = state.IsOdyssey
                },
                rawEvent = sanitizedEvent,
                cmdrName = cmdr
            };

            using var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var resp = await HttpClientHeaderDefaults.PostHeadersReadAsync(_httpClient, CanonnPostEventUrl, content, _lifetimeToken).ConfigureAwait(false);
            if (CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
            {
                CommunitySyncHelpers.ApplyRetryAfterCooldown(resp, ref _canonnCooldownUntilTicks, TimeSpan.FromSeconds(15));
                return;
            }
            if (resp.IsSuccessStatusCode)
            {
                succeeded = true;
                int count = Interlocked.Increment(ref _canonnUploadedCount);
                LastStatus = $"Canonn: uploaded {gameEvent.EventType} (#{count})";
                notifyStatus = true;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            // Ignore transient Canonn API failures.
            AppDiagnosticsLogger.Warn("Canonn", $"Canonn event upload failed ({gameEvent.EventType}): {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
        finally
        {
            if (!succeeded)
            {
                lock (_dedupLock)
                    _uploadedCanonnKeys.Remove(dedupKey);
            }
            if (gateAcquired)
            {
                try { _canonnGate.Release(); } catch (ObjectDisposedException) { }
            }
            Interlocked.Decrement(ref _canonnPendingCount);
            if (notifyStatus)
                RaiseStatusChanged();
        }
    }

    private void RaiseStatusChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        foreach (var handler in Delegate.EnumerateInvocationList(StatusChanged))
        {
            try
            {
                handler.Invoke();
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("EDAstro", $"StatusChanged handler failed: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        _configService.ConfigChanged -= OnConfigChanged;
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _disposeCts.Dispose(); } catch { }
        _httpClient.Dispose();
    }
}
