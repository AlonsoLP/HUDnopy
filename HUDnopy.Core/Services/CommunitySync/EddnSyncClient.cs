// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/CommunitySync/EddnSyncClient.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Dedicated EDDN real-time schema uploader with PII sanitization and snapshot deduplication.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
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
        ["FSSAllBodiesFound"] = "https://eddn.edcd.io/schemas/fssallbodiesfound/1",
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
        "https://eddn.edcd.io/schemas/fssallbodiesfound/1",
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
        bool hasValidPos = state.StarPos is { Length: 3 } sp && sp.All(double.IsFinite);

        bool systemMismatch = false;
        if (message.TryGetValue("SystemAddress", out object? rawAddr) &&
            rawAddr is long msgAddr &&
            long.TryParse(state.SystemAddress, out long stateAddr) &&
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
            long.TryParse(state.SystemAddress, out long sysAddr))
        {
            message["SystemAddress"] = sysAddr;
        }
    }

    private static bool HasRequiredJournalFields(Dictionary<string, object?> message, string schemaRef)
    {
        if (string.Equals(schemaRef, EddnDockingGrantedSchema, StringComparison.OrdinalIgnoreCase))
            return HasNonEmptyString(message, "StationName") || message.ContainsKey("MarketID");

        if (!HasValidStarPos(message))
            return false;

        if (string.Equals(schemaRef, EddnCodexSchema, StringComparison.OrdinalIgnoreCase))
            return HasValidSystemKey(message, "System");

        if (string.Equals(schemaRef, EddnFssDiscoverySchema, StringComparison.OrdinalIgnoreCase))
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
                double[] arr => arr.Length == 3 && arr.All(double.IsFinite),
                IReadOnlyList<object?> list => list.Count == 3 && list.All(IsFiniteNumericObject),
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
            await PostAsync(schemaRef, BuildHeader(state), message, gameEvent.EventType, isBeta, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _isDisposed())
        {
        }
        catch (ObjectDisposedException) when (_isDisposed())
        {
        }
        catch (Exception ex)
        {
            lock (_stateLock)
                _lastStatus = $"Error: {ex.Message}";
            AppDiagnosticsLogger.ExternalFailure("EDDN", $"Upload failed for '{gameEvent.EventType}'", ex);
            _reportStatus($"EDDN: {ex.Message}");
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
                bool uploaded = await PostAsync(schemaRef, BuildHeader(state), message, snapshotName, isBeta, ct).ConfigureAwait(false);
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
            AppDiagnosticsLogger.ExternalFailure("EDDN", $"Snapshot upload failed for '{snapshotName}'", ex);
            _reportStatus($"EDDN ({snapshotName}): {ex.Message}");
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

    private static string BuildAnonymousUploaderId(string? commanderName)
    {
        string clean = HttpClientHeaderDefaults.CleanCommanderName(commanderName);
        if (string.IsNullOrWhiteSpace(clean) || !HttpClientHeaderDefaults.IsValidCommanderName(clean))
            clean = CommunitySyncHelpers.SoftwareName;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(clean));
        return Convert.ToHexString(hash).ToLowerInvariant()[..24];
    }

    private static Dictionary<string, object> BuildHeader(ShipState state)
    {
        var header = new Dictionary<string, object>
        {
            ["uploaderID"] = BuildAnonymousUploaderId(state.CommanderName),
            ["softwareName"] = CommunitySyncHelpers.SoftwareName,
            ["softwareVersion"] = CommunitySyncHelpers.SoftwareVersion
        };
        if (!string.IsNullOrWhiteSpace(state.GameVersion))
            header["gameversion"] = state.GameVersion;
        if (!string.IsNullOrWhiteSpace(state.GameBuild))
            header["gamebuild"] = state.GameBuild;
        return header;
    }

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

        var modules = itemsProp.EnumerateArray()
            .Select(static i => GetStr(i, "Name"))
            .Where(static n => !string.IsNullOrWhiteSpace(n) &&
                               (n!.StartsWith("hpt_", StringComparison.OrdinalIgnoreCase) ||
                                n.StartsWith("int_", StringComparison.OrdinalIgnoreCase) ||
                                n.Contains("_armour_", StringComparison.OrdinalIgnoreCase)))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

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

        var ships = listProp.EnumerateArray()
            .Select(static i => GetStr(i, "ShipType"))
            .Where(static n => !string.IsNullOrWhiteSpace(n))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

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

    private async Task<bool> PostAsync(string schemaRef, Dictionary<string, object> header, Dictionary<string, object?> message, string label, bool isBeta, CancellationToken ct)
    {
        if (_isDisposed())
            return false;

        if (Interlocked.Read(ref _cooldownUntilTicks) > DateTimeOffset.UtcNow.UtcTicks)
            return false;

        string targetSchema = isBeta && !schemaRef.EndsWith("/test", StringComparison.OrdinalIgnoreCase)
            ? schemaRef + "/test"
            : schemaRef;

        var envelope = new Dictionary<string, object>
        {
            ["$schemaRef"] = targetSchema,
            ["header"] = header,
            ["message"] = message
        };

        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(envelope);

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
                AppDiagnosticsLogger.Warn("EDDN", $"EDDN rejected '{label}' with HTTP {code}: {errSnippet}");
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
