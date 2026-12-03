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
using System.Net;
using System.Net.Http;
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

    private static readonly FrozenDictionary<string, string> EddnJournalSchemas = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["FSDJump"] = "https://eddn.edcd.io/schemas/journal/1",
        ["Docked"] = "https://eddn.edcd.io/schemas/journal/1",
        ["Scan"] = "https://eddn.edcd.io/schemas/journal/1",
        ["Location"] = "https://eddn.edcd.io/schemas/journal/1",
        ["CarrierJump"] = "https://eddn.edcd.io/schemas/journal/1",
        ["SAASignalsFound"] = "https://eddn.edcd.io/schemas/journal/1",
        ["FSSDiscoveryScan"] = "https://eddn.edcd.io/schemas/fssdiscoveryscan/1",
        ["FSSAllBodiesFound"] = "https://eddn.edcd.io/schemas/fssallbodiesfound/1",
        ["FSSBodySignals"] = "https://eddn.edcd.io/schemas/fssbodysignals/1",
        ["ApproachSettlement"] = "https://eddn.edcd.io/schemas/approachsettlement/1",
        ["CodexEntry"] = EddnCodexSchema,
        ["ScanBaryCentre"] = "https://eddn.edcd.io/schemas/scanbarycentre/1",
        ["NavBeaconScan"] = "https://eddn.edcd.io/schemas/navbeaconscan/1",
        ["DockingGranted"] = "https://eddn.edcd.io/schemas/dockinggranted/1"
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> EddnSchemasAllowingStarPos = new[]
    {
        "https://eddn.edcd.io/schemas/journal/1",
        "https://eddn.edcd.io/schemas/approachsettlement/1",
        "https://eddn.edcd.io/schemas/scanbarycentre/1",
        "https://eddn.edcd.io/schemas/fssdiscoveryscan/1"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly HttpClient _httpClient;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly Func<bool> _isDisposed;
    private readonly Action<string, bool> _reportStatus;
    private readonly Lock _stateLock = new();
    private readonly Dictionary<string, string> _lastSnapshotFingerprints = new(StringComparer.OrdinalIgnoreCase);

    private long _cooldownUntilTicks;
    private int _uploadedCount;
    private string _lastStatus = "";

    public EddnSyncClient(
        HttpClient httpClient,
        EliteFileWatcherService fileWatcher,
        Func<bool> isDisposed,
        Action<string, bool> reportStatus)
    {
        _httpClient = httpClient;
        _fileWatcher = fileWatcher;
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

        if (string.Equals(schemaRef, EddnCodexSchema, StringComparison.OrdinalIgnoreCase))
        {
            if (!message.ContainsKey("System") && hasValidSystem)
                message["System"] = state.CurrentSystem;
            if (!message.ContainsKey("StarPos") && hasValidPos)
                message["StarPos"] = state.StarPos;
        }
        else if (EddnSchemasAllowingStarPos.Contains(schemaRef))
        {
            if (!message.ContainsKey("StarSystem") && hasValidSystem)
                message["StarSystem"] = state.CurrentSystem;
            if (!message.ContainsKey("StarPos") && hasValidPos)
                message["StarPos"] = state.StarPos;
        }

        if (!message.ContainsKey("SystemAddress") && long.TryParse(state.SystemAddress, out long sysAddr))
            message["SystemAddress"] = sysAddr;
    }

    public async Task SendJournalEventAsync(GameJournalEvent gameEvent, string schemaRef, ShipState state, CancellationToken ct)
    {
        try
        {
            bool preserveLatLon = string.Equals(gameEvent.EventType, "ApproachSettlement", StringComparison.OrdinalIgnoreCase);
            var message = CommunitySyncHelpers.SanitizeElementToDictionary(gameEvent.Data, preserveLatLon);
            AugmentJournalMessage(message, schemaRef, state);

            await PostAsync(schemaRef, BuildHeader(state), message, gameEvent.EventType, ct);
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
            _reportStatus($"EDDN: {ex.Message}", false);
        }
    }

    public async Task SendSnapshotAsync(string snapshotName, JsonElement root, ShipState state, CancellationToken ct)
    {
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
                // Deduplicate identical snapshots, committing fingerprint only after confirmed 2xx POST
                string payloadJson = JsonSerializer.Serialize(message);
                string fp = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payloadJson)));
                lock (_stateLock)
                {
                    if (_lastSnapshotFingerprints.TryGetValue(snapshotName, out string? prev) && prev == fp)
                        return;
                }
                bool uploaded = await PostAsync(schemaRef, BuildHeader(state), message, snapshotName, ct);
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
            _reportStatus($"EDDN ({snapshotName}): {ex.Message}", false);
        }
    }

    private static string BuildAnonymousUploaderId(string? commanderName)
    {
        string clean = HttpClientHeaderDefaults.CleanCommanderName(commanderName);
        if (string.IsNullOrWhiteSpace(clean))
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

    private async Task<bool> PostAsync(string schemaRef, Dictionary<string, object> header, Dictionary<string, object?> message, string label, CancellationToken ct)
    {
        if (_isDisposed())
            return false;

        if (Interlocked.Read(ref _cooldownUntilTicks) > DateTimeOffset.UtcNow.UtcTicks)
            return false;

        bool isBeta = CommunitySyncHelpers.IsBetaVersion(_fileWatcher.State);
        string targetSchema = isBeta && !schemaRef.EndsWith("/test", StringComparison.OrdinalIgnoreCase)
            ? schemaRef + "/test"
            : schemaRef;

        var envelope = new Dictionary<string, object>
        {
            ["$schemaRef"] = targetSchema,
            ["header"] = header,
            ["message"] = message
        };

        string json = JsonSerializer.Serialize(envelope);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync(EddnEndpoint, content, ct);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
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
            _reportStatus($"EDDN {status}", true);
            return true;
        }
        else
        {
            string status;
            lock (_stateLock)
            {
                _lastStatus = $"HTTP {(int)response.StatusCode} ({label})";
                status = _lastStatus;
            }
            _reportStatus($"EDDN {status}", false);
            return false;
        }
    }
}
