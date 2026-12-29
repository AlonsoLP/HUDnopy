// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Telemetry/CarrierState.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Fleet Carrier state snapshot and multi-carrier Journal tracker.
// -----------------------------------------------------------------------------

using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using HUDnopy.Localization;

namespace HUDnopy.Models;

/// <summary>
/// Fleet Carrier state snapshot and multi-carrier Journal tracker.
/// </summary>
public sealed class CarrierState
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Callsign { get; set; } = "";
    public string System { get; set; } = "";
    public string Body { get; set; } = "";
    public string Destination { get; set; } = "";
    public string DestinationBody { get; set; } = "";
    public DateTimeOffset? DepartureTime { get; set; }
    public string DockingAccess { get; set; } = "";
    public bool? AllowNotorious { get; set; }
    public bool? PendingDecommission { get; set; }
    public long? Fuel { get; set; }
    public double? JumpRange { get; set; }
    public double? JumpRangeMax { get; set; }
    public long? Capacity { get; set; }
    public long? FreeSpace { get; set; }
    public long? Cargo { get; set; }
    public long? Balance { get; set; }
    public long? Reserve { get; set; }
    public long? Available { get; set; }
    public double? ReservePercent { get; set; }
    public double? TaxRate { get; set; }
    public long? WeeklyUpkeep { get; set; }
    public List<CarrierCrewServiceInfo> CrewServices { get; set; } = new();
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>
    /// True only when a scheduled Fleet Carrier jump is currently pending in the future.
    /// </summary>
    public bool HasActiveJump =>
        DepartureTime is DateTimeOffset dep &&
        dep > DateTimeOffset.UtcNow &&
        (!string.IsNullOrWhiteSpace(Destination) || !string.IsNullOrWhiteSpace(DestinationBody));

    /// <summary>
    /// Clears stale scheduled jump fields once the departure timestamp has already elapsed.
    /// </summary>
    public bool ClearExpiredJump(DateTimeOffset referenceUtc)
    {
        if (!DepartureTime.HasValue && string.IsNullOrWhiteSpace(Destination) && string.IsNullOrWhiteSpace(DestinationBody))
            return false;

        if (!DepartureTime.HasValue || DepartureTime.Value <= referenceUtc)
        {
            Destination = "";
            DestinationBody = "";
            DepartureTime = null;
            return true;
        }

        return false;
    }

    internal CarrierState Snapshot()
    {
        var copy = (CarrierState)MemberwiseClone();
        copy.CrewServices = CrewServices is { Count: > 0 }
            ? new List<CarrierCrewServiceInfo>(CrewServices)
            : new List<CarrierCrewServiceInfo>();
        return copy;
    }
}

internal static class CarrierJournal
{
    private static readonly Lock CarriersLock = new();
    private static readonly Dictionary<long, CarrierState> CarriersById = new();

    private static string? Text(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static long? Long(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out long number) ? number : null;

    private static double? Number(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out double number) && double.IsFinite(number) ? number : null;

    private static bool? Boolean(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty(key, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : null;

    private static long ComputeWeeklyUpkeep(IReadOnlyList<CarrierCrewServiceInfo> services)
    {
        long total = CarrierCrewCatalog.CoreBaseWeeklyUpkeep;
        foreach (var s in services)
            total = HUDnopy.Services.JournalEventHelpers.SaturatingAdd(total, Math.Max(0L, s.CurrentWeeklyCost), 0, 0);
        return total;
    }

    public static void Reset()
    {
        lock (CarriersLock)
            CarriersById.Clear();
    }

    public static void SyncFromExternal(CarrierState? carrier)
    {
        if (carrier is null || carrier.Id <= 0)
            return;
        lock (CarriersLock)
            CarriersById[carrier.Id] = carrier.Snapshot();
    }

    public static CarrierState? GetMostRecent()
    {
        lock (CarriersLock)
        {
            return CarriersById.Values
                .OrderByDescending(static c => c.UpdatedAt ?? DateTimeOffset.MinValue)
                .FirstOrDefault()
                ?.Snapshot();
        }
    }

    public static bool Apply(ShipState state, string type, JsonElement data, bool updateCache = true)
    {
        if (type is not ("CarrierBuy" or "CarrierStats" or "CarrierLocation" or "CarrierJumpRequest" or
            "CarrierJumpCancelled" or "CarrierJump" or "CarrierFinance" or "CarrierBankTransfer" or
            "CarrierDepositFuel" or "CarrierDockingPermission" or "CarrierNameChange" or "CarrierNameChanged" or
            "CarrierDecommission" or "CarrierCancelDecommission" or "CarrierCrewServices"))
            return false;

        // Ignore Squadron Carriers (or any non-personal carrier type) so they never overwrite the commander's personal Fleet Carrier
        string? carrierType = Text(data, "CarrierType");
        if (!string.IsNullOrWhiteSpace(carrierType) &&
            !string.Equals(carrierType, "FleetCarrier", StringComparison.OrdinalIgnoreCase))
            return false;

        long? id = Long(data, type == "CarrierJump" ? "MarketID" : "CarrierID");
        if (!id.HasValue) return false;

        CarrierState? stored = null;
        if (updateCache)
        {
            lock (CarriersLock)
                CarriersById.TryGetValue(id.Value, out stored);
        }

        CarrierState existing;
        if (stored is null)
        {
            string? evtCallsign = Text(data, "Callsign");
            if (state.Carrier is not null &&
                (state.Carrier.Id == id.Value ||
                 state.Carrier.Id <= 0 ||
                 (!string.IsNullOrWhiteSpace(evtCallsign) &&
                  string.Equals(state.Carrier.Callsign, evtCallsign, StringComparison.OrdinalIgnoreCase))))
            {
                existing = state.Carrier.Snapshot();
                existing.Id = id.Value;
            }
            else
            {
                if (type is not ("CarrierBuy" or "CarrierStats" or "CarrierLocation"))
                    return false;
                // Never allow a bare CarrierLocation for a different/unknown ID to wipe an already populated Fleet Carrier
                if (type == "CarrierLocation" && state.Carrier is not null &&
                    (!string.IsNullOrWhiteSpace(state.Carrier.Name) ||
                     !string.IsNullOrWhiteSpace(state.Carrier.Callsign) ||
                     state.Carrier.Fuel.HasValue ||
                     state.Carrier.Balance.HasValue))
                    return false;
                existing = new CarrierState { Id = id.Value };
            }
        }
        else
        {
            existing = stored.Snapshot();
            // If Frontier cAPI already populated richer fields on state.Carrier for this same carrier, preserve them
            if (state.Carrier is not null &&
                (state.Carrier.Id == id.Value ||
                 (!string.IsNullOrWhiteSpace(existing.Callsign) &&
                  string.Equals(state.Carrier.Callsign, existing.Callsign, StringComparison.OrdinalIgnoreCase))))
            {
                if (string.IsNullOrWhiteSpace(existing.Name)) existing.Name = state.Carrier.Name;
                if (string.IsNullOrWhiteSpace(existing.Callsign)) existing.Callsign = state.Carrier.Callsign;
                existing.Fuel ??= state.Carrier.Fuel;
                existing.Balance ??= state.Carrier.Balance;
                existing.Reserve ??= state.Carrier.Reserve;
                existing.Available ??= state.Carrier.Available;
                existing.ReservePercent ??= state.Carrier.ReservePercent;
                existing.TaxRate ??= state.Carrier.TaxRate;
                existing.WeeklyUpkeep ??= state.Carrier.WeeklyUpkeep;
                if (existing.CrewServices.Count == 0 && state.Carrier.CrewServices.Count > 0)
                    existing.CrewServices = new List<CarrierCrewServiceInfo>(state.Carrier.CrewServices);
                existing.Capacity ??= state.Carrier.Capacity;
                existing.FreeSpace ??= state.Carrier.FreeSpace;
                existing.Cargo ??= state.Carrier.Cargo;
            }
        }

        // If the commander is docked at this carrier and its system is not yet known, fall back to CurrentSystem
        if (string.IsNullOrWhiteSpace(existing.System) &&
            !string.IsNullOrWhiteSpace(state.CurrentSystem) &&
            !string.IsNullOrWhiteSpace(state.StationName) &&
            !string.IsNullOrWhiteSpace(existing.Callsign) &&
            string.Equals(state.StationName, existing.Callsign, StringComparison.OrdinalIgnoreCase))
        {
            existing.System = state.CurrentSystem;
        }

        var carrier = existing;
        carrier.UpdatedAt = DateTimeOffset.TryParse(
            Text(data, "timestamp"),
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var timestamp)
            ? timestamp
            : carrier.UpdatedAt;
        carrier.Name = Text(data, "Name") ?? carrier.Name;
        carrier.Callsign = Text(data, "Callsign") ?? carrier.Callsign;

        if (type is "CarrierBuy" or "CarrierLocation" or "CarrierJump")
        {
            string prevSystem = carrier.System;
            carrier.System = Text(data, "StarSystem") ?? Text(data, "Location") ?? carrier.System;
            string? body = Text(data, "Body");
            if (!string.IsNullOrWhiteSpace(body))
                carrier.Body = body;
            else if (!string.Equals(carrier.System, prevSystem, StringComparison.OrdinalIgnoreCase))
                carrier.Body = "";
            if (!string.IsNullOrWhiteSpace(carrier.Destination) &&
                string.Equals(carrier.System, carrier.Destination, StringComparison.OrdinalIgnoreCase))
            {
                carrier.Destination = "";
                carrier.DestinationBody = "";
                carrier.DepartureTime = null;
            }
        }
        DateTimeOffset effectiveNow = !updateCache && timestamp != default
            ? timestamp
            : (timestamp != default && timestamp > DateTimeOffset.UtcNow
                ? timestamp
                : DateTimeOffset.UtcNow);

        if (type == "CarrierJumpRequest")
        {
            DateTimeOffset? departure = DateTimeOffset.TryParse(
                Text(data, "DepartureTime") ?? Text(data, "JumpTime"),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsedDep)
                ? parsedDep
                : null;
            if (departure.HasValue && departure.Value > effectiveNow)
            {
                carrier.Destination = Text(data, "SystemName") ?? "";
                carrier.DestinationBody = Text(data, "Body") ?? "";
                carrier.DepartureTime = departure;
            }
            else
            {
                carrier.Destination = "";
                carrier.DestinationBody = "";
                carrier.DepartureTime = null;
            }
        }
        if (type is "CarrierJumpCancelled" or "CarrierJump")
        {
            carrier.Destination = "";
            carrier.DestinationBody = "";
            carrier.DepartureTime = null;
        }
        if (carrier.DepartureTime.HasValue)
            carrier.ClearExpiredJump(effectiveNow);
        if (type is "CarrierStats" or "CarrierDockingPermission")
        {
            carrier.DockingAccess = Text(data, "DockingAccess") ?? carrier.DockingAccess;
            carrier.AllowNotorious = Boolean(data, "AllowNotorious") ?? carrier.AllowNotorious;
        }
        if (type == "CarrierStats")
        {
            carrier.Fuel = Long(data, "FuelLevel") ?? carrier.Fuel;
            carrier.JumpRange = Number(data, "JumpRangeCurr") ?? carrier.JumpRange;
            carrier.JumpRangeMax = Number(data, "JumpRangeMax") ?? carrier.JumpRangeMax;
            carrier.PendingDecommission = Boolean(data, "PendingDecommission") ?? carrier.PendingDecommission;
            if (data.TryGetProperty("SpaceUsage", out var space) && space.ValueKind == JsonValueKind.Object)
            {
                carrier.Capacity = Long(space, "TotalCapacity") ?? carrier.Capacity;
                carrier.FreeSpace = Long(space, "FreeSpace") ?? carrier.FreeSpace;
                carrier.Cargo = Long(space, "Cargo") ?? carrier.Cargo;
            }
            if (data.TryGetProperty("Crew", out var crewArr) && crewArr.ValueKind == JsonValueKind.Array)
            {
                var parsedCrew = new List<CarrierCrewServiceInfo>();
                foreach (var crewEl in crewArr.EnumerateArray())
                {
                    if (crewEl.ValueKind != JsonValueKind.Object)
                        continue;
                    string? role = Text(crewEl, "CrewRole");
                    if (string.IsNullOrWhiteSpace(role))
                        continue;
                    bool activated = Boolean(crewEl, "Activated") ?? false;
                    bool enabled = Boolean(crewEl, "Enabled") ?? false;
                    if (!activated)
                        continue;
                    parsedCrew.Add(CarrierCrewCatalog.Resolve(role, installed: true, active: enabled));
                }
                carrier.CrewServices = parsedCrew;
                carrier.WeeklyUpkeep = ComputeWeeklyUpkeep(parsedCrew);
            }
        }
        if (type == "CarrierCrewServices")
        {
            string? role = Text(data, "CrewRole");
            string op = (Text(data, "Operation") ?? "").Trim().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(role))
            {
                carrier.CrewServices ??= new List<CarrierCrewServiceInfo>();
                int idx = carrier.CrewServices.FindIndex(c => string.Equals(c.Role, role, StringComparison.OrdinalIgnoreCase));
                if (op is "deactivate" or "remove")
                {
                    if (idx >= 0) carrier.CrewServices.RemoveAt(idx);
                }
                else
                {
                    bool active = op != "pause";
                    var entry = CarrierCrewCatalog.Resolve(role, installed: true, active: active);
                    if (idx >= 0) carrier.CrewServices[idx] = entry;
                    else carrier.CrewServices.Add(entry);
                }
                carrier.WeeklyUpkeep = ComputeWeeklyUpkeep(carrier.CrewServices);
            }
        }
        if (type == "CarrierDepositFuel")
            carrier.Fuel = Long(data, "Total") ?? carrier.Fuel;
        if (type == "CarrierDecommission") carrier.PendingDecommission = true;
        if (type == "CarrierCancelDecommission") carrier.PendingDecommission = false;

        JsonElement finance = data;
        bool hasFinance = type != "CarrierStats" ||
            (data.TryGetProperty("Finance", out finance) && finance.ValueKind == JsonValueKind.Object);
        if (hasFinance && type is "CarrierStats" or "CarrierFinance" or "CarrierBankTransfer")
        {
            long? incomingBalance = Long(finance, "CarrierBalance");
            long? incomingAvailable = Long(finance, "AvailableBalance");
            double? incomingReservePercent = Number(finance, "ReservePercent");
            carrier.Balance = incomingBalance ?? carrier.Balance;
            carrier.Reserve = Long(finance, "ReserveBalance") ?? carrier.Reserve;
            carrier.Available = incomingAvailable ?? carrier.Available;
            carrier.ReservePercent = incomingReservePercent ?? carrier.ReservePercent;
            carrier.TaxRate = Number(finance, "TaxRate") ?? carrier.TaxRate;

            if (incomingBalance.HasValue && !incomingAvailable.HasValue && carrier.Balance.HasValue && carrier.Reserve.HasValue)
            {
                carrier.Available = Math.Max(0L, Math.Max(0L, carrier.Balance.Value) - Math.Max(0L, carrier.Reserve.Value));
            }
            if (incomingBalance.HasValue && !incomingReservePercent.HasValue && carrier.Balance is > 0 && carrier.Reserve is >= 0)
            {
                carrier.ReservePercent = Math.Round(100.0 * carrier.Reserve.Value / carrier.Balance.Value, 1);
            }
        }

        if (string.IsNullOrWhiteSpace(carrier.System) &&
            !string.IsNullOrWhiteSpace(state.CurrentSystem) &&
            !string.IsNullOrWhiteSpace(state.StationName) &&
            !string.IsNullOrWhiteSpace(carrier.Callsign) &&
            string.Equals(state.StationName, carrier.Callsign, StringComparison.OrdinalIgnoreCase))
        {
            carrier.System = state.CurrentSystem;
        }

        state.Carrier = carrier;
        if (updateCache)
        {
            lock (CarriersLock)
                CarriersById[carrier.Id] = carrier.Snapshot();
        }
        return true;
    }
}

internal sealed record CarrierRow(string Label, string Value);
internal sealed record CarrierMetric(string Title, CarrierRow Left, CarrierRow Right, double? Percent);
internal sealed record CarrierDisplay(
    string Title, string Status, string FieldHeader, string ValueHeader,
    CarrierMetric Space, CarrierMetric Finance, CarrierMetric Fuel, string JumpTitle,
    IReadOnlyList<CarrierRow> Jump, bool HasCarrier, bool HasJump, IReadOnlyList<CarrierRow> Rows);

internal static class CarrierTranslations
{
    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Catalog =
        DictionaryTranslationCatalog.Load("carrier");

    public static CarrierDisplay Present(CarrierState? carrier, string? language)
    {
        var text = DictionaryTranslationCatalog.GetOrFallback(Catalog, language);
        string T(string key) => text.TryGetValue(key, out var val) ? val : throw new InvalidDataException(key);
        var culture = LanguageCatalog.GetCulture(language);
        string Value(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value;
        string Num(double? value, string suffix = "") => value.HasValue && double.IsFinite(value.Value)
            ? value.Value.ToString("N2", culture).TrimEnd('0').TrimEnd(culture.NumberFormat.NumberDecimalSeparator.ToCharArray()) + suffix
            : "—";
        string Int(long? value, string suffix = "") => value.HasValue ? value.Value.ToString("N0", culture) + suffix : "—";
        string Bool(bool? value) => value.HasValue ? T(value.Value ? "yes" : "no") : "—";
        string Date(DateTimeOffset? value) => value.HasValue ? value.Value.ToLocalTime().ToString("g", culture) : "—";
        CarrierRow Row(string key, string value) => new(T(key), value);
        const long fuelCapacity = 1000;
        if (carrier is null)
            return new(T("title"), T("waiting"), T("field"), T("value"),
                new(T("cargo"), Row("used", "—"), Row("free", "—"), null),
                new(T("financeTitle"), Row("reserve", "—"), Row("balance", "—"), null),
                new(T("fuel"), Row("fuel", "—"), Row("capacity", Int(fuelCapacity, " t")), null),
                T("jumpTitle"), Array.Empty<CarrierRow>(), false, false, Array.Empty<CarrierRow>());
        long? used = carrier.Capacity.HasValue && carrier.FreeSpace.HasValue &&
            carrier.Capacity.Value >= 0 && carrier.FreeSpace.Value >= 0 && carrier.FreeSpace.Value <= carrier.Capacity.Value
            ? carrier.Capacity.Value - carrier.FreeSpace.Value : null;
        double? spacePercent = used.HasValue && carrier.Capacity > 0
            ? 100d * used.Value / carrier.Capacity.Value : null;
        double? financePercent = carrier.Balance > 0 && carrier.Reserve >= 0 && carrier.Reserve <= carrier.Balance
            ? 100d * carrier.Reserve.Value / carrier.Balance.Value : null;
        double? fuelPercent = carrier.Fuel >= 0 && carrier.Fuel <= fuelCapacity
            ? 100d * carrier.Fuel.Value / fuelCapacity : null;
        var space = new CarrierMetric(T("cargo"), Row("used", Int(used, " t")), Row("free", Int(carrier.FreeSpace, " t")), spacePercent);
        var finance = new CarrierMetric(T("financeTitle"), Row("reserve", Int(carrier.Reserve, " CR")), Row("balance", Int(carrier.Balance, " CR")), financePercent);
        var fuel = new CarrierMetric(T("fuel"), Row("fuel", Int(carrier.Fuel, " t")), Row("capacity", Int(fuelCapacity, " t")), fuelPercent);
        bool hasJump = carrier.HasActiveJump;
        var jump = hasJump
            ? new[] { Row("destination", Value(carrier.Destination)), Row("destinationBody", Value(carrier.DestinationBody)), Row("departure", Date(carrier.DepartureTime)) }
            : Array.Empty<CarrierRow>();
        var rows = new List<CarrierRow>();
        void Add(string key, string value) => rows.Add(new(T(key), value));
        Add("id", carrier.Id.ToString(culture)); Add("system", Value(carrier.System)); Add("body", Value(carrier.Body));
        Add("range", Num(carrier.JumpRange, " ly"));
        Add("rangeMax", Num(carrier.JumpRangeMax, " ly"));
        Add("capacity", Int(carrier.Capacity, " t"));
        Add("cargo", Int(carrier.Cargo, " t"));
        Add("available", Int(carrier.Available, " CR"));
        Add("reservePercent", Num(carrier.ReservePercent, " %"));
        Add("tax", Num(carrier.TaxRate, " %"));
        string dockingAccess = carrier.DockingAccess ?? "";
        string accessKey = "access." + dockingAccess.ToLowerInvariant();
        Add("access", text.TryGetValue(accessKey, out var access) ? access : Value(dockingAccess));
        Add("notorious", Bool(carrier.AllowNotorious)); Add("decommission", Bool(carrier.PendingDecommission));
        Add("updated", Date(carrier.UpdatedAt));
        return new($"{Value(carrier.Name)} ({Value(carrier.Callsign)})", T("note"), T("field"), T("value"),
            space, finance, fuel, T("jumpTitle"), jump, true, hasJump, rows);
    }
}
