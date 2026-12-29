// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Operations/UniversalCsvExportService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Safe universal CSV exporter (UTF-8 BOM, RFC 4180, CWE-1236
//              formula neutralization) for jumps, exobiology, carrier, mining,
//              and cargo tables with strict Streamer Privacy redaction.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Text;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Exports live HUDnopy telemetry tables to Excel-friendly UTF-8 BOM CSV files using
/// <see cref="JournalEventHelpers.EscapeCsvCell"/> (<c>CWE-1236</c> safe) and respecting
/// Streamer Privacy redaction flags.
/// </summary>
public static class UniversalCsvExportService
{
    public const string DatasetJumps = "jumps";
    public const string DatasetExobiology = "exobiology";
    public const string DatasetCarrier = "carrier";
    public const string DatasetMining = "mining";
    public const string DatasetCargo = "cargo";

    public static readonly string[] SupportedDatasets =
    [
        DatasetJumps,
        DatasetExobiology,
        DatasetCarrier,
        DatasetMining,
        DatasetCargo
    ];

    /// <summary>
    /// Builds a privacy-safe CSV export for the requested allowlisted <paramref name="dataset"/>.
    /// Returns <c>Ok = false</c> for unrecognized dataset identifiers.
    /// </summary>
    public static (bool Ok, string FileName, string CsvContent) TryExport(
        string? dataset,
        ShipState state,
        bool hideLocation,
        bool hideCarrier,
        bool hideCredits)
    {
        ArgumentNullException.ThrowIfNull(state);
        string key = (dataset ?? "").Trim().ToLowerInvariant();
        if (key.EndsWith(".csv", StringComparison.Ordinal))
            key = key[..^4];

        string? csv = key switch
        {
            DatasetJumps => BuildJumpsCsv(state, hideLocation),
            DatasetExobiology => BuildExobiologyCsv(state, hideLocation, hideCredits),
            DatasetCarrier => BuildCarrierCsv(state, hideLocation, hideCarrier, hideCredits),
            DatasetMining => BuildMiningCsv(state),
            DatasetCargo => BuildCargoCsv(state, hideCredits),
            _ => null
        };

        if (csv is null)
            return (false, "", "");

        return (true, $"hudnopy-{key}.csv", csv);
    }

    private static string BuildJumpsCsv(ShipState state, bool hideLocation)
    {
        var sb = new StringBuilder();
        sb.Append('\uFEFF');
        sb.Append("Index,System,StarClass,X,Y,Z\n");

        var points = state.RecentVisitedSystems;
        for (int i = 0; i < points.Count; i++)
        {
            var pt = points[i];
            string sys = hideLocation ? StreamerPrivacyService.RedactedTag : pt.SystemName;
            sb.Append(Escape((i + 1).ToString(CultureInfo.InvariantCulture))).Append(',')
              .Append(Escape(sys)).Append(',')
              .Append(Escape(pt.StarClass)).Append(',')
              .Append(hideLocation ? "\"\"" : FormatFiniteNumber(pt.X)).Append(',')
              .Append(hideLocation ? "\"\"" : FormatFiniteNumber(pt.Y)).Append(',')
              .Append(hideLocation ? "\"\"" : FormatFiniteNumber(pt.Z))
              .Append('\n');
        }
        return sb.ToString();
    }

    private static string FormatFiniteNumber(double value) =>
        double.IsFinite(value)
            ? (value == 0.0 ? 0.0 : value).ToString("0.##", CultureInfo.InvariantCulture)
            : "";

    private static string BuildExobiologyCsv(ShipState state, bool hideLocation, bool hideCredits)
    {
        var sb = new StringBuilder();
        sb.Append('\uFEFF');
        sb.Append("System,Body,PlanetClass,Genuses,AnalysedSpecies,BioSignals,EstimatedValueCredits,Mapped\n");

        foreach (var body in state.ExplorationBodies)
        {
            if (body.BiologicalSignalCount <= 0 && body.Genuses.Count == 0 && body.AnalysedSpecies.Count == 0)
                continue;

            string sys = hideLocation ? StreamerPrivacyService.RedactedTag : body.SystemName;
            string bodyName = hideLocation ? StreamerPrivacyService.RedactedTag : body.BodyName;
            string genuses = string.Join("; ", body.Genuses);
            string species = string.Join("; ", body.AnalysedSpecies);
            long value = hideCredits ? 0 : Math.Max(0, body.EstimatedExobiologyCredits ?? 0);

            sb.Append(Escape(sys)).Append(',')
              .Append(Escape(bodyName)).Append(',')
              .Append(Escape(body.PlanetClass)).Append(',')
              .Append(Escape(genuses)).Append(',')
              .Append(Escape(species)).Append(',')
              .Append(Escape(body.BiologicalSignalCount.ToString(CultureInfo.InvariantCulture))).Append(',')
              .Append(Escape(value.ToString(CultureInfo.InvariantCulture))).Append(',')
              .Append(Escape(body.HasCompletedMapping ? "Yes" : "No"))
              .Append('\n');
        }
        return sb.ToString();
    }

    private static string BuildCarrierCsv(ShipState state, bool hideLocation, bool hideCarrier, bool hideCredits)
    {
        var sb = new StringBuilder();
        sb.Append('\uFEFF');
        sb.Append("RecordType,NameOrCommodity,Quantity,PriceOrBalanceCredits,StolenOrOrderType,OriginSystem\n");

        if (state.Carrier is { } carrier)
        {
            string rawLabel = string.IsNullOrWhiteSpace(carrier.Callsign)
                ? carrier.Name
                : (string.IsNullOrWhiteSpace(carrier.Name) ? carrier.Callsign : $"{carrier.Name} ({carrier.Callsign})");
            string label = hideCarrier ? StreamerPrivacyService.RedactedTag : rawLabel;
            string loc = hideLocation || hideCarrier ? StreamerPrivacyService.RedactedTag : carrier.System;
            long balance = hideCredits ? 0 : Math.Max(0, carrier.Balance ?? 0);
            long fuel = hideCarrier ? 0 : Math.Max(0, carrier.Fuel ?? 0);
            sb.Append(Escape("Summary")).Append(',')
              .Append(Escape(label)).Append(',')
              .Append(Escape(fuel.ToString(CultureInfo.InvariantCulture))).Append(',')
              .Append(Escape(balance.ToString(CultureInfo.InvariantCulture))).Append(',')
              .Append(Escape("Tritium")).Append(',')
              .Append(Escape(loc))
              .Append('\n');
        }

        // Skip carrier cargo and market orders under HideCarrier to match StreamerPrivacyService and prevent carrier fingerprinting.
        if (!hideCarrier)
        {
            foreach (var item in state.CarrierCargo)
            {
                string origin = hideLocation ? StreamerPrivacyService.RedactedTag : item.OriginSystem;
                sb.Append(Escape("Cargo")).Append(',')
                  .Append(Escape(item.Commodity)).Append(',')
                  .Append(Escape(item.Quantity.ToString(CultureInfo.InvariantCulture))).Append(',')
                  .Append(Escape("0")).Append(',')
                  .Append(Escape(item.Stolen ? "Stolen" : "Legal")).Append(',')
                  .Append(Escape(origin))
                  .Append('\n');
            }

            foreach (var order in state.CarrierMarketOrders)
            {
                long price = hideCredits ? 0 : Math.Max(0, order.Price);
                sb.Append(Escape("MarketOrder")).Append(',')
                  .Append(Escape(order.Commodity)).Append(',')
                  .Append(Escape(order.Quantity.ToString(CultureInfo.InvariantCulture))).Append(',')
                  .Append(Escape(price.ToString(CultureInfo.InvariantCulture))).Append(',')
                  .Append(Escape(order.OrderType)).Append(',')
                  .Append(Escape(""))
                  .Append('\n');
            }
        }
        return sb.ToString();
    }

    private static string BuildMiningCsv(ShipState state)
    {
        var sb = new StringBuilder();
        sb.Append('\uFEFF');
        sb.Append("Mineral,Tons,SessionStartedUtc,AsteroidsProspected,TonsPerHour\n");

        var session = state.MiningSession;
        string started = session.StartedAtUtc?.ToString("O", CultureInfo.InvariantCulture) ?? "";
        string tph = double.IsFinite(session.TonsPerHour) ? session.TonsPerHour.ToString("0.##", CultureInfo.InvariantCulture) : "0";
        if (session.RefinedByMineral.Count == 0 && session.AsteroidsProspected > 0)
        {
            sb.Append(Escape("(None)")).Append(',')
              .Append(Escape("0")).Append(',')
              .Append(Escape(started)).Append(',')
              .Append(Escape(session.AsteroidsProspected.ToString(CultureInfo.InvariantCulture))).Append(',')
              .Append(Escape(tph))
              .Append('\n');
        }
        else
        {
            foreach (var row in session.RefinedByMineral)
            {
                sb.Append(Escape(row.Mineral)).Append(',')
                  .Append(Escape(row.Tons.ToString(CultureInfo.InvariantCulture))).Append(',')
                  .Append(Escape(started)).Append(',')
                  .Append(Escape(session.AsteroidsProspected.ToString(CultureInfo.InvariantCulture))).Append(',')
                  .Append(Escape(tph))
                  .Append('\n');
            }
        }
        return sb.ToString();
    }

    private static string BuildCargoCsv(ShipState state, bool hideCredits)
    {
        var sb = new StringBuilder();
        sb.Append('\uFEFF');
        sb.Append("Name,DisplayName,Count,Stolen,Vessel,MissionId,AtRiskValueCredits\n");

        long atRisk = hideCredits ? 0 : Math.Max(0, state.CargoValueAtRiskCredits);
        for (int i = 0; i < state.CargoInventory.Count; i++)
        {
            var c = state.CargoInventory[i];
            sb.Append(Escape(c.Name)).Append(',')
              .Append(Escape(c.DisplayName)).Append(',')
              .Append(Escape(c.Count.ToString(CultureInfo.InvariantCulture))).Append(',')
              .Append(Escape(c.Stolen.ToString(CultureInfo.InvariantCulture))).Append(',')
              .Append(Escape(c.Vessel)).Append(',')
              .Append(Escape(c.MissionId)).Append(',')
              .Append(Escape(i == 0 ? atRisk.ToString(CultureInfo.InvariantCulture) : ""))
              .Append('\n');
        }
        return sb.ToString();
    }

    private static string Escape(string? value) => JournalEventHelpers.EscapeCsvCell(value);
}
