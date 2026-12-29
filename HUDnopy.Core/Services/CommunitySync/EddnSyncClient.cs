// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/CommunitySync/EddnSyncClient.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Dedicated EDDN real-time schema uploader with PII sanitization and snapshot deduplication.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;
using static HUDnopy.Services.JsonElementExtensions;

namespace HUDnopy.Services;

/// <summary>
/// Dedicated EDDN real-time schema uploader with PII sanitization and snapshot deduplication.
/// </summary>
internal sealed class EddnSyncClient
{
    private const string EddnEndpoint = "https://eddn.edcd.io:4430/upload/";
    private const string EddnCodexSchema = "https://eddn.edcd.io/schemas/codexentry/1";
    private const string EddnFssDiscoverySchema = "https://eddn.edcd.io/schemas/fssdiscoveryscan/1";
    private const string EddnFssAllBodiesFoundSchema = "https://eddn.edcd.io/schemas/fssallbodiesfound/1";
    private const string EddnDockingGrantedSchema = "https://eddn.edcd.io/schemas/dockinggranted/1";
    private const string EddnApproachSettlementSchema = "https://eddn.edcd.io/schemas/approachsettlement/1";
    private const int MaxQueuedUploads = 64;
    private static readonly string[] SystemPropertyNames = ["StarSystem", "System", "SystemName"];

    private static readonly FrozenDictionary<string, string> EddnJournalSchemas = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["FSDJump"] = "https://eddn.edcd.io/schemas/journal/1",
        ["Docked"] = "https://eddn.edcd.io/schemas/journal/1",
        ["Scan"] = "https://eddn.edcd.io/schemas/journal/1",
        ["Location"] = "https://eddn.edcd.io/schemas/journal/1",
        ["CarrierJump"] = "https://eddn.edcd.io/schemas/journal/1",
        ["SAASignalsFound"] = "https://eddn.edcd.io/schemas/journal/1",
        ["FSSDiscoveryScan"] = EddnFssDiscoverySchema,
        ["FSSAllBodiesFound"] = EddnFssAllBodiesFoundSchema,
        ["FSSBodySignals"] = "https://eddn.edcd.io/schemas/fssbodysignals/1",
        ["ApproachSettlement"] = EddnApproachSettlementSchema,
        ["CodexEntry"] = EddnCodexSchema,
        ["ScanBaryCentre"] = "https://eddn.edcd.io/schemas/scanbarycentre/1",
        ["NavBeaconScan"] = "https://eddn.edcd.io/schemas/navbeaconscan/1",
        ["DockingGranted"] = EddnDockingGrantedSchema
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> EddnSchemasAllowingStarPos = new[]
    {
        "https://eddn.edcd.io/schemas/journal/1",
        EddnApproachSettlementSchema,
        "https://eddn.edcd.io/schemas/scanbarycentre/1",
        "https://eddn.edcd.io/schemas/fssbodysignals/1",
        "https://eddn.edcd.io/schemas/navbeaconscan/1"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly HttpClient _httpClient;
    private readonly Func<bool> _isDisposed;
    private readonly Action<string> _reportStatus;
    private readonly Lock _stateLock = new();
    private readonly Dictionary<string, string> _lastSnapshotFingerprints = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _inFlightSnapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _uploadGate = new(2, 2);

    private long _cooldownUntilTicks;
    private int _queuedUploads;
    private int _uploadedCount;
    private string _lastStatus = "";
    private string _cachedUploaderSource = "";
    private string _cachedUploaderId = "";

    public EddnSyncClient(
        HttpClient httpClient,
        Func<bool> isDisposed,
        Action<string> reportStatus)
    {
        _httpClient = httpClient;
        _isDisposed = isDisposed;
        _reportStatus = reportStatus;
    }

    public int UploadedCount { get { lock (_stateLock) return _uploadedCount; } }
    public string LastStatus { get { lock (_stateLock) return _lastStatus; } }

    public static bool TryGetJournalSchema(string eventType, out string? schemaRef) =>
        EddnJournalSchemas.TryGetValue(eventType, out schemaRef);

    public static void AugmentJournalMessage(
        Dictionary<string, object?> message,
        string schemaRef,
        ShipState state)
    {
        message["horizons"] = state.IsHorizons;
        message["odyssey"] = state.IsOdyssey;

        bool hasValidSystem = HttpClientHeaderDefaults.IsValidSystemName(state.CurrentSystem);
        bool hasValidPos = CommunitySyncHelpers.HasFiniteStarPos(state.StarPos);

        bool systemMismatch = false;
        if (message.TryGetValue("SystemAddress", out object? rawAddr) &&
            rawAddr is long msgAddr &&
            long.TryParse(state.SystemAddress, NumberStyles.Integer, CultureInfo.InvariantCulture, out long stateAddr) &&
            msgAddr != stateAddr)
        {
            systemMismatch = true;
        }
        if (!systemMismatch && hasValidSystem)
        {
            foreach (string sysKey in SystemPropertyNames)
            {
                if (message.TryGetValue(sysKey, out object? rawSys) &&
                    rawSys is string msgSys &&
                    !string.IsNullOrWhiteSpace(msgSys) &&
                    !string.Equals(msgSys.Trim(), state.CurrentSystem, StringComparison.OrdinalIgnoreCase))
                {
                    systemMismatch = true;
                    break;
                }
            }
        }

        if (string.Equals(schemaRef, EddnCodexSchema, StringComparison.OrdinalIgnoreCase))
        {
            if (!systemMismatch && !message.ContainsKey("System") && hasValidSystem)
                message["System"] = state.CurrentSystem;
            if (!systemMismatch && !message.ContainsKey("StarPos") && hasValidPos)
                message["StarPos"] = state.StarPos;
        }
        else if (string.Equals(schemaRef, EddnFssDiscoverySchema, StringComparison.OrdinalIgnoreCase))
        {
            message.Remove("Progress");
            if (!systemMismatch && !message.ContainsKey("SystemName") && hasValidSystem)
                message["SystemName"] = state.CurrentSystem;
            if (!systemMismatch && !message.ContainsKey("StarPos") && hasValidPos)
                message["StarPos"] = state.StarPos;
        }
        else if (string.Equals(schemaRef, EddnFssAllBodiesFoundSchema, StringComparison.OrdinalIgnoreCase))
        {
            // fssallbodiesfound/1 requires "SystemName" (not "StarSystem") and enforces additionalProperties: false.
            if (!systemMismatch && !message.ContainsKey("SystemName") && hasValidSystem)
                message["SystemName"] = state.CurrentSystem;
            if (!systemMismatch && !message.ContainsKey("StarPos") && hasValidPos)
                message["StarPos"] = state.StarPos;
        }
        else if (EddnSchemasAllowingStarPos.Contains(schemaRef))
        {
            if (!systemMismatch && !message.ContainsKey("StarSystem") && hasValidSystem)
                message["StarSystem"] = state.CurrentSystem;
            if (!systemMismatch && !message.ContainsKey("StarPos") && hasValidPos)
                message["StarPos"] = state.StarPos;
        }

        if (!systemMismatch &&
            !string.Equals(schemaRef, EddnDockingGrantedSchema, StringComparison.OrdinalIgnoreCase) &&
            !message.ContainsKey("SystemAddress") &&
            long.TryParse(state.SystemAddress, NumberStyles.Integer, CultureInfo.InvariantCulture, out long sysAddr))
        {
            message["SystemAddress"] = sysAddr;
        }
    }

    private static bool HasRequiredJournalFields(Dictionary<string, object?> message, string schemaRef)
    {
        if (string.Equals(schemaRef, EddnDockingGrantedSchema, StringComparison.OrdinalIgnoreCase))
            return HasNonEmptyString(message, "StationName") || message.ContainsKey("MarketID");

        if (!message.TryGetValue("SystemAddress", out object? addr) || addr is not long)
            return false;

        if (!HasValidStarPos(message))
            return false;

        if (string.Equals(schemaRef, EddnCodexSchema, StringComparison.OrdinalIgnoreCase))
            return HasValidSystemKey(message, "System");

        if (string.Equals(schemaRef, EddnFssDiscoverySchema, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(schemaRef, EddnFssAllBodiesFoundSchema, StringComparison.OrdinalIgnoreCase))
            return HasValidSystemKey(message, "SystemName");

        if (string.Equals(schemaRef, EddnApproachSettlementSchema, StringComparison.OrdinalIgnoreCase) &&
            (!message.ContainsKey("Latitude") || !message.ContainsKey("Longitude")))
            return false;

        return HasValidSystemKey(message, "StarSystem");

        static bool HasNonEmptyString(Dictionary<string, object?> dict, string key) =>
            dict.TryGetValue(key, out object? v) && v is string s && !string.IsNullOrWhiteSpace(s);

        static bool HasValidSystemKey(Dictionary<string, object?> dict, string key) =>
            dict.TryGetValue(key, out object? v) && v is string s && HttpClientHeaderDefaults.IsValidSystemName(s);

        static bool HasValidStarPos(Dictionary<string, object?> dict)
        {
            if (!dict.TryGetValue("StarPos", out object? v))
                return false;
            return v switch
            {
                double[] arr => CommunitySyncHelpers.HasFiniteStarPos(arr),
                IReadOnlyList<object?> list => list.Count == 3 &&
                    IsFiniteNumericObject(list[0]) &&
                    IsFiniteNumericObject(list[1]) &&
                    IsFiniteNumericObject(list[2]),
                _ => false
            };

            static bool IsFiniteNumericObject(object? item) => item switch
            {
                double d => double.IsFinite(d),
                float f => float.IsFinite(f),
                long or int or short or byte or sbyte or uint or ushort or ulong or decimal => true,
                _ => false
            };
        }
    }

    public async Task SendJournalEventAsync(GameJournalEvent gameEvent, string schemaRef, ShipState state, CancellationToken ct)
    {
        if (Interlocked.Increment(ref _queuedUploads) > MaxQueuedUploads)
        {
            Interlocked.Decrement(ref _queuedUploads);
            return;
        }

        try
        {
            bool preserveLatLon = string.Equals(gameEvent.EventType, "ApproachSettlement", StringComparison.OrdinalIgnoreCase);
            var message = CommunitySyncHelpers.SanitizeElementToDictionary(gameEvent.Data, preserveLatLon);
            AugmentJournalMessage(message, schemaRef, state);
            if (!HasRequiredJournalFields(message, schemaRef))
                return;

            bool isBeta = CommunitySyncHelpers.IsBetaVersion(state);
            byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(message);
            await PostAsync(schemaRef, BuildHeader(state), payloadBytes, gameEvent.EventType, isBeta, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _isDisposed())
        {
        }
        catch (ObjectDisposedException) when (_isDisposed())
        {
        }
        catch (Exception ex)
        {
            string safeErr = AppDiagnosticsLogger.SanitizeText(ex.Message);
            lock (_stateLock)
                _lastStatus = $"Error: {safeErr}";
            AppDiagnosticsLogger.ExternalFailure("EDDN", $"Upload failed for '{gameEvent.EventType}'", ex);
            _reportStatus($"EDDN: {safeErr}");
        }
        finally
        {
            Interlocked.Decrement(ref _queuedUploads);
        }
    }

    public async Task SendSnapshotAsync(string snapshotName, JsonElement root, ShipState state, CancellationToken ct)
    {
        if (Interlocked.Increment(ref _queuedUploads) > MaxQueuedUploads)
        {
            Interlocked.Decrement(ref _queuedUploads);
            return;
        }

        string? inFlightKey = null;
        try
        {
            string? schemaRef = null;
            Dictionary<string, object?>? message = null;

            switch (snapshotName)
            {
                case "Market":
                    schemaRef = "https://eddn.edcd.io/schemas/commodity/3";
                    message = BuildCommodityMessage(root, state);
                    break;
                case "Outfitting":
                    schemaRef = "https://eddn.edcd.io/schemas/outfitting/2";
                    message = BuildOutfittingMessage(root, state);
                    break;
                case "Shipyard":
                    schemaRef = "https://eddn.edcd.io/schemas/shipyard/2";
                    message = BuildShipyardMessage(root, state);
                    break;
                case "FCMaterials":
                    if (root.ValueKind != JsonValueKind.Object ||
                        !root.TryGetProperty("Items", out var fcItems) ||
                        fcItems.ValueKind != JsonValueKind.Array ||
                        !GetLong(root, "MarketID").HasValue ||
                        string.IsNullOrWhiteSpace(GetStr(root, "CarrierID")) ||
                        string.IsNullOrWhiteSpace(GetStr(root, "CarrierName")))
                        return;
                    schemaRef = "https://eddn.edcd.io/schemas/fcmaterials_journal/1";
                    message = CommunitySyncHelpers.SanitizeElementToDictionary(root);
                    message["horizons"] = state.IsHorizons;
                    message["odyssey"] = state.IsOdyssey;
                    break;
                case "NavRoute":
                    if (root.ValueKind != JsonValueKind.Object ||
                        !root.TryGetProperty("Route", out var routeProp) ||
                        routeProp.ValueKind != JsonValueKind.Array ||
                        routeProp.GetArrayLength() == 0)
                        return;
                    schemaRef = "https://eddn.edcd.io/schemas/navroute/1";
                    message = CommunitySyncHelpers.SanitizeElementToDictionary(root);
                    message["horizons"] = state.IsHorizons;
                    message["odyssey"] = state.IsOdyssey;
                    break;
            }

            if (schemaRef is not null && message is not null)
            {
                // Deduplicate identical snapshots (both committed and in-flight), committing only after confirmed 2xx POST
                byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(message);
                string fp = Convert.ToHexString(SHA256.HashData(payloadBytes));
                string flightKey = $"{snapshotName}|{fp}";
                lock (_stateLock)
                {
                    if (_lastSnapshotFingerprints.TryGetValue(snapshotName, out string? prev) && prev == fp)
                        return;
                    if (!_inFlightSnapshots.Add(flightKey))
                        return;
                    inFlightKey = flightKey;
                }

                bool isBeta = CommunitySyncHelpers.IsBetaVersion(state);
                bool uploaded = await PostAsync(schemaRef, BuildHeader(state), payloadBytes, snapshotName, isBeta, ct).ConfigureAwait(false);
                if (uploaded)
                {
                    lock (_stateLock)
                        _lastSnapshotFingerprints[snapshotName] = fp;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _isDisposed())
        {
        }
        catch (ObjectDisposedException) when (_isDisposed())
        {
        }
        catch (Exception ex)
        {
            string safeErr = AppDiagnosticsLogger.SanitizeText(ex.Message);
            lock (_stateLock)
                _lastStatus = $"Error ({snapshotName}): {safeErr}";
            AppDiagnosticsLogger.ExternalFailure("EDDN", $"Snapshot upload failed for '{snapshotName}'", ex);
            _reportStatus($"EDDN ({snapshotName}): {safeErr}");
        }
        finally
        {
            if (inFlightKey is not null)
            {
                lock (_stateLock)
                    _inFlightSnapshots.Remove(inFlightKey);
            }
            Interlocked.Decrement(ref _queuedUploads);
        }
    }

    private string BuildAnonymousUploaderId(string? commanderName)
    {
        string clean = HttpClientHeaderDefaults.CleanCommanderName(commanderName);
        if (string.IsNullOrWhiteSpace(clean) || !HttpClientHeaderDefaults.IsValidCommanderName(clean))
            clean = CommunitySyncHelpers.SoftwareName;

        lock (_stateLock)
        {
            if (string.Equals(_cachedUploaderSource, clean, StringComparison.Ordinal) &&
                _cachedUploaderId.Length > 0)
            {
                return _cachedUploaderId;
            }
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(clean));
        string uploaderId = Convert.ToHexStringLower(hash.AsSpan(0, 12));
        lock (_stateLock)
        {
            _cachedUploaderSource = clean;
            _cachedUploaderId = uploaderId;
        }
        return uploaderId;
    }

    private readonly record struct EddnHeader(
        string UploaderId,
        string SoftwareName,
        string SoftwareVersion,
        string? GameVersion,
        string? GameBuild);

    private EddnHeader BuildHeader(ShipState state) => new(
        BuildAnonymousUploaderId(state.CommanderName),
        CommunitySyncHelpers.SoftwareName,
        CommunitySyncHelpers.SoftwareVersion,
        string.IsNullOrWhiteSpace(state.GameVersion) ? null : state.GameVersion,
        string.IsNullOrWhiteSpace(state.GameBuild) ? null : state.GameBuild);

    private static Dictionary<string, object?>? BuildCommodityMessage(JsonElement root, ShipState state)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("Items", out var itemsProp) ||
            itemsProp.ValueKind != JsonValueKind.Array)
            return null;

        string systemName = GetStr(root, "StarSystem") ?? state.CurrentSystem;
        string stationName = GetStr(root, "StationName") ?? state.StationName;
        long? marketId = GetLong(root, "MarketID");
        if (!HttpClientHeaderDefaults.IsValidSystemName(systemName) || string.IsNullOrWhiteSpace(stationName) || !marketId.HasValue)
            return null;

        var commodities = new List<Dictionary<string, object>>();
        foreach (var item in itemsProp.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            string? rawName = GetStr(item, "Name");
            if (string.IsNullOrWhiteSpace(rawName))
                continue;
            string cleanName = rawName.Trim().TrimStart('$').Replace("_name;", "", StringComparison.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(cleanName))
                continue;
            string category = GetStr(item, "Category") ?? "";
            if (category.Contains("NonMarketable", StringComparison.OrdinalIgnoreCase))
                continue;

            commodities.Add(new Dictionary<string, object>
            {
                ["name"] = cleanName,
                ["meanPrice"] = GetLong(item, "MeanPrice") ?? 0,
                ["buyPrice"] = GetLong(item, "BuyPrice") ?? 0,
                ["stock"] = GetLong(item, "Stock") ?? 0,
                ["stockBracket"] = GetLong(item, "StockBracket") ?? 0,
                ["sellPrice"] = GetLong(item, "SellPrice") ?? 0,
                ["demand"] = GetLong(item, "Demand") ?? 0,
                ["demandBracket"] = GetLong(item, "DemandBracket") ?? 0
            });
        }

        if (commodities.Count == 0)
            return null;

        return new Dictionary<string, object?>
        {
            ["systemName"] = systemName,
            ["stationName"] = stationName,
            ["marketId"] = marketId.Value,
            ["horizons"] = state.IsHorizons,
            ["odyssey"] = state.IsOdyssey,
            ["timestamp"] = GetStr(root, "timestamp") ?? DateTimeOffset.UtcNow.ToString("O"),
            ["commodities"] = commodities
        };
    }

    private static Dictionary<string, object?>? BuildOutfittingMessage(JsonElement root, ShipState state)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("Items", out var itemsProp) ||
            itemsProp.ValueKind != JsonValueKind.Array)
            return null;

        string systemName = GetStr(root, "StarSystem") ?? state.CurrentSystem;
        string stationName = GetStr(root, "StationName") ?? state.StationName;
        long? marketId = GetLong(root, "MarketID");
        if (!HttpClientHeaderDefaults.IsValidSystemName(systemName) || string.IsNullOrWhiteSpace(stationName) || !marketId.HasValue)
            return null;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var modules = new List<string>();
        foreach (var item in itemsProp.EnumerateArray())
        {
            string? n = GetStr(item, "Name");
            if (!string.IsNullOrWhiteSpace(n) &&
                (n.StartsWith("hpt_", StringComparison.OrdinalIgnoreCase) ||
                 n.StartsWith("int_", StringComparison.OrdinalIgnoreCase) ||
                 n.Contains("_armour_", StringComparison.OrdinalIgnoreCase)) &&
                seen.Add(n))
            {
                modules.Add(n);
            }
        }

        if (modules.Count == 0)
            return null;

        return new Dictionary<string, object?>
        {
            ["systemName"] = systemName,
            ["stationName"] = stationName,
            ["marketId"] = marketId.Value,
            ["horizons"] = state.IsHorizons,
            ["odyssey"] = state.IsOdyssey,
            ["timestamp"] = GetStr(root, "timestamp") ?? DateTimeOffset.UtcNow.ToString("O"),
            ["modules"] = modules
        };
    }

    private static Dictionary<string, object?>? BuildShipyardMessage(JsonElement root, ShipState state)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("PriceList", out var listProp) ||
            listProp.ValueKind != JsonValueKind.Array)
            return null;

        string systemName = GetStr(root, "StarSystem") ?? state.CurrentSystem;
        string stationName = GetStr(root, "StationName") ?? state.StationName;
        long? marketId = GetLong(root, "MarketID");
        if (!HttpClientHeaderDefaults.IsValidSystemName(systemName) || string.IsNullOrWhiteSpace(stationName) || !marketId.HasValue)
            return null;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ships = new List<string>();
        foreach (var item in listProp.EnumerateArray())
        {
            string? n = GetStr(item, "ShipType");
            if (!string.IsNullOrWhiteSpace(n) && seen.Add(n))
                ships.Add(n);
        }

        if (ships.Count == 0)
            return null;

        return new Dictionary<string, object?>
        {
            ["systemName"] = systemName,
            ["stationName"] = stationName,
            ["marketId"] = marketId.Value,
            ["horizons"] = state.IsHorizons,
            ["odyssey"] = state.IsOdyssey,
            ["timestamp"] = GetStr(root, "timestamp") ?? DateTimeOffset.UtcNow.ToString("O"),
            ["ships"] = ships
        };
    }

    private async Task<bool> PostAsync(string schemaRef, EddnHeader header, ReadOnlyMemory<byte> messageJsonBytes, string label, bool isBeta, CancellationToken ct)
    {
        if (_isDisposed())
            return false;

        if (Interlocked.Read(ref _cooldownUntilTicks) > DateTimeOffset.UtcNow.UtcTicks)
            return false;

        string targetSchema = isBeta && !schemaRef.EndsWith("/test", StringComparison.OrdinalIgnoreCase)
            ? schemaRef + "/test"
            : schemaRef;

        byte[] jsonBytes;
        using (var ms = new System.IO.MemoryStream(messageJsonBytes.Length + 256))
        {
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartObject();
                writer.WriteString("$schemaRef", targetSchema);
                writer.WritePropertyName("header");
                writer.WriteStartObject();
                writer.WriteString("uploaderID", header.UploaderId);
                writer.WriteString("softwareName", header.SoftwareName);
                writer.WriteString("softwareVersion", header.SoftwareVersion);
                if (header.GameVersion is not null)
                    writer.WriteString("gameversion", header.GameVersion);
                if (header.GameBuild is not null)
                    writer.WriteString("gamebuild", header.GameBuild);
                writer.WriteEndObject();
                writer.WritePropertyName("message");
                writer.WriteRawValue(messageJsonBytes.Span, skipInputValidation: true);
                writer.WriteEndObject();
            }
            jsonBytes = ms.ToArray();
        }

        bool gateAcquired = false;
        try
        {
            await _uploadGate.WaitAsync(ct).ConfigureAwait(false);
            gateAcquired = true;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (_isDisposed())
                    return false;

                if (Interlocked.Read(ref _cooldownUntilTicks) > DateTimeOffset.UtcNow.UtcTicks)
                    return false;

                using var content = new ByteArrayContent(jsonBytes);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                using var response = await _httpClient.PostHeadersReadAsync(EddnEndpoint, content, ct).ConfigureAwait(false);

                bool isRetryableRateLimit = CommunitySyncHelpers.IsRetryableHttpStatus(response.StatusCode);
                if (isRetryableRateLimit)
                    CommunitySyncHelpers.ApplyRetryAfterCooldown(response, ref _cooldownUntilTicks, TimeSpan.FromSeconds(30));

                if (response.IsSuccessStatusCode)
                {
                    string status;
                    lock (_stateLock)
                    {
                        _uploadedCount++;
                        _lastStatus = $"OK ({label} · {DateTime.Now:HH:mm:ss})";
                        status = _lastStatus;
                    }
                    _reportStatus($"EDDN {status}");
                    return true;
                }

                int code = (int)response.StatusCode;
                if (!isRetryableRateLimit && attempt == 0 && code >= 500)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
                    continue;
                }

                string errSnippet = "";
                try
                {
                    errSnippet = await HttpClientHeaderDefaults.ReadBoundedStringAsync(response.Content, 512, ct).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort diagnostic snippet
                }

                string failStatus;
                lock (_stateLock)
                {
                    _lastStatus = $"HTTP {code} ({label})";
                    failStatus = _lastStatus;
                }
                AppDiagnosticsLogger.Warn("EDDN", $"EDDN rejected '{label}' with HTTP {code}: {AppDiagnosticsLogger.SanitizeText(errSnippet)}");
                _reportStatus($"EDDN {failStatus}");
                return false;
            }
        }
        finally
        {
            if (gateAcquired)
                _uploadGate.Release();
        }
        return false;
    }
}
