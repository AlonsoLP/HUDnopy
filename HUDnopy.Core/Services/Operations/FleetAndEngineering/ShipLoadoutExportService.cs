// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Operations/FleetAndEngineering/ShipLoadoutExportService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Generates compressed import URLs for EDSY and Coriolis from the
//              latest Elite Dangerous Journal Loadout JSON event.
// -----------------------------------------------------------------------------

using System;
using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace HUDnopy.Services;

/// <summary>
/// Builds compressed EDSY and Coriolis ship-import URLs from raw Journal Loadout JSON.
/// </summary>
public static class ShipLoadoutExportService
{
    private const string EdsyImportPrefix = "https://edsy.org/#/I=";
    private const string CoriolisImportPrefix = "https://coriolis.io/import?data=";

    /// <summary>
    /// Builds an EDSY import URL for the given raw Loadout Journal JSON line.
    /// </summary>
    public static string? BuildEdsyUrl(string? loadoutJson)
    {
        string? encoded = CompressAndEncodeLoadout(loadoutJson);
        return encoded is null ? null : EdsyImportPrefix + encoded;
    }

    /// <summary>
    /// Builds a Coriolis import URL for the given raw Loadout Journal JSON line.
    /// </summary>
    public static string? BuildCoriolisUrl(string? loadoutJson)
    {
        string? encoded = CompressAndEncodeLoadout(loadoutJson);
        return encoded is null ? null : CoriolisImportPrefix + encoded;
    }

    /// <summary>
    /// Builds both EDSY and Coriolis import URLs in a single JSON parse and GZip compression pass.
    /// </summary>
    public static (string? EdsyUrl, string? CoriolisUrl) BuildExportUrls(string? loadoutJson)
    {
        string? encoded = CompressAndEncodeLoadout(loadoutJson);
        return encoded is null
            ? (null, null)
            : (EdsyImportPrefix + encoded, CoriolisImportPrefix + encoded);
    }

    /// <summary>
    /// Minifies, GZip-compresses, Base64-encodes, and URI-escapes the raw Loadout JSON payload.
    /// </summary>
    private static string? CompressAndEncodeLoadout(string? loadoutJson)
    {
        if (string.IsNullOrWhiteSpace(loadoutJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(loadoutJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                (!root.TryGetProperty("Ship", out _) && !root.TryGetProperty("Modules", out _)))
            {
                return null;
            }

            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            using (var writer = new Utf8JsonWriter(gzip))
            {
                WriteCompactLoadout(writer, root);
            }

            string base64 = output.TryGetBuffer(out ArraySegment<byte> seg)
                ? Convert.ToBase64String(seg.AsSpan())
                : Convert.ToBase64String(output.ToArray());
            return Uri.EscapeDataString(base64);
        }
        catch
        {
            return null;
        }
    }

    private static void WriteCompactLoadout(Utf8JsonWriter writer, JsonElement root)
    {
        writer.WriteStartObject();
        foreach (var prop in root.EnumerateObject())
        {
            if (string.Equals(prop.Name, "Modules", StringComparison.Ordinal) &&
                prop.Value.ValueKind == JsonValueKind.Array)
            {
                writer.WritePropertyName(prop.Name);
                writer.WriteStartArray();
                foreach (var mod in prop.Value.EnumerateArray())
                {
                    if (mod.ValueKind == JsonValueKind.Object &&
                        mod.TryGetProperty("Slot", out var slotProp) &&
                        slotProp.ValueKind == JsonValueKind.String &&
                        IsCosmeticSlot(slotProp.GetString()))
                    {
                        continue;
                    }
                    mod.WriteTo(writer);
                }
                writer.WriteEndArray();
            }
            else
            {
                prop.WriteTo(writer);
            }
        }
        writer.WriteEndObject();
    }

    internal static bool IsCosmeticSlot(string? slot)
    {
        if (string.IsNullOrWhiteSpace(slot))
            return false;

        return slot.Equals("PaintJob", StringComparison.OrdinalIgnoreCase) ||
               slot.StartsWith("Decal", StringComparison.OrdinalIgnoreCase) ||
               slot.StartsWith("ShipKit", StringComparison.OrdinalIgnoreCase) ||
               slot.StartsWith("Bobble", StringComparison.OrdinalIgnoreCase) ||
               slot.StartsWith("ShipName", StringComparison.OrdinalIgnoreCase) ||
               slot.StartsWith("ShipID", StringComparison.OrdinalIgnoreCase) ||
               slot.StartsWith("ShipCockpit", StringComparison.OrdinalIgnoreCase) ||
               slot.Equals("WeaponColour", StringComparison.OrdinalIgnoreCase) ||
               slot.Equals("EngineColour", StringComparison.OrdinalIgnoreCase) ||
               slot.Equals("Voicepack", StringComparison.OrdinalIgnoreCase) ||
               slot.Equals("VesselVoice", StringComparison.OrdinalIgnoreCase) ||
               slot.Equals("StringLights", StringComparison.OrdinalIgnoreCase) ||
               slot.StartsWith("Cockpit", StringComparison.OrdinalIgnoreCase);
    }
}
