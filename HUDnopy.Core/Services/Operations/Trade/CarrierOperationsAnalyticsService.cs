// -----------------------------------------------------------------------------
// Project:     HUDnopy â€” Elite Dangerous Telemetry HUD & Copilot
// File:        Services/Operations/Trade/CarrierOperationsAnalyticsService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Fleet Carrier financial upkeep forecaster (service breakdown,
//              depletion date, low-runway alert, mass-adjusted tritium jump cost)
//              and market order / arbitrage spread monitor.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;
using HUDnopy.Services.Integrations;

namespace HUDnopy.Services;

/// <summary>
/// Analyzes Fleet Carrier weekly upkeep runway, active service savings, jump tritium economics,
/// and active Buy/Sell market order progress &amp; nearby station arbitrage spreads.
/// </summary>
public sealed class CarrierOperationsAnalyticsService : IDisposable
{
    private const long TritiumGalacticAvgPrice = 51_000;
    private const long ArbitrageHighlightThresholdCredits = 10_000;

    private sealed class TrackedOrderState
    {
        public string Commodity { get; set; } = "";
        public string OrderType { get; set; } = ""; // "Buy" | "Sell"
        public int InitialQuantity { get; set; }
        public int RemainingQuantity { get; set; }
        public long CarrierPrice { get; set; }
        public long? NearbyReferencePrice { get; set; }
        public string NearbyStationName { get; set; } = "";
        public bool WasPositive { get; set; }
        public bool FilledAlertSent { get; set; }
        public bool LowStockAlertSent { get; set; }
    }

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly ArdentMarketService? _ardentMarket;
    private readonly Lock _sync = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private readonly Dictionary<string, TrackedOrderState> _orders = new(StringComparer.OrdinalIgnoreCase);
    private bool _hasSeenCapiOrders;
    private bool _lowRunwayAlertSent;
    private int _disposed;

    private volatile CarrierUpkeepForecastSnapshot _upkeepForecast = CarrierUpkeepForecastSnapshot.Empty;
    private volatile CarrierMarketMonitorSnapshot _marketMonitor = CarrierMarketMonitorSnapshot.Empty;

    public CarrierUpkeepForecastSnapshot UpkeepForecast => _upkeepForecast;
    public CarrierMarketMonitorSnapshot MarketMonitor => _marketMonitor;

    public event Action? SnapshotUpdated;
    public event Action<string, string, bool>? CarrierAlertRaised;

    public CarrierOperationsAnalyticsService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents,
        ArdentMarketService? ardentMarket = null)
    {
        _configService = configService;
        _fileWatcher = fileWatcher;
        _gameEvents = gameEvents;
        _ardentMarket = ardentMarket;

        _fileWatcher.StateUpdated += OnShipStateUpdated;
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
        EvaluateNow();
    }

    /// <summary>
    /// Computes Fleet Carrier upkeep runway, service breakdown, and tritium jump cost deterministically.
    /// </summary>
    public static CarrierUpkeepForecastSnapshot ComputeUpkeepForecast(
        CarrierState? carrier,
        IReadOnlyList<string>? fallbackActiveServices,
        int warningThresholdWeeks,
        DateTimeOffset? utcNow = null)
    {
        int safeWarnWeeks = Math.Clamp(warningThresholdWeeks, 1, 104);
        if (carrier is null)
            return CarrierUpkeepForecastSnapshot.Empty with { SafetyThresholdWeeks = safeWarnWeeks };

        var services = new List<CarrierCrewServiceInfo>();
        if (carrier.CrewServices is { Count: > 0 })
        {
            services.AddRange(carrier.CrewServices);
        }
        else if (fallbackActiveServices is { Count: > 0 })
        {
            foreach (string role in fallbackActiveServices)
            {
                if (!string.IsNullOrWhiteSpace(role))
                    services.Add(CarrierCrewCatalog.Resolve(role, installed: true, active: true));
            }
        }

        long baseWeekly = CarrierCrewCatalog.CoreBaseWeeklyUpkeep;
        long servicesWeekly = services.Sum(static s => s.CurrentWeeklyCost);
        long computedWeekly = baseWeekly + servicesWeekly;
        long totalWeekly = carrier.WeeklyUpkeep is > 0 && services.Count == 0
            ? carrier.WeeklyUpkeep.Value
            : (carrier.WeeklyUpkeep is > 0 ? Math.Max(computedWeekly, carrier.WeeklyUpkeep.Value) : computedWeekly);

        if (totalWeekly <= 0)
            totalWeekly = baseWeekly;

        long balance = Math.Max(0, carrier.Balance ?? 0);
        long reserve = Math.Max(0, carrier.Reserve ?? 0);
        long available = Math.Max(0, carrier.Available ?? Math.Max(0, balance - reserve));
        long potentialSavings = services.Sum(static s => s.PotentialWeeklySavings);

        double runwayWeeks = balance > 0 ? balance / (double)totalWeekly : 0.0;
        double runwayMonths = runwayWeeks / 4.345;
        DateTimeOffset now = utcNow ?? DateTimeOffset.UtcNow;
        string depletionUtc = balance > 0
            ? now.AddDays(Math.Min(36500.0, runwayWeeks * 7.0)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : "â€”";
        bool isLowWarning = carrier.Balance.HasValue && runwayWeeks < safeWarnWeeks;

        long cap = carrier.Capacity ?? 0;
        long free = carrier.FreeSpace ?? 0;
        long usedCargoMass = cap > 0 && free >= 0 && free <= cap
            ? cap - free
            : Math.Max(0, carrier.Cargo ?? 0);
        long depotFuel = Math.Max(0, carrier.Fuel ?? 0);

        int tritiumPerMaxJump = (int)Math.Round(5.0 + (500.0 / 8.0) * (1.0 + (usedCargoMass + depotFuel) / 25_000.0));
        long tritiumCostPerMaxJump = tritiumPerMaxJump * TritiumGalacticAvgPrice;

        int depotJumps = 0;
        long simFuel = depotFuel;
        while (simFuel > 0 && depotJumps < 10_000)
        {
            long stepCost = (long)Math.Round(5.0 + (500.0 / 8.0) * (1.0 + (usedCargoMass + simFuel) / 25_000.0));
            if (stepCost <= 0 || simFuel < stepCost)
                break;
            simFuel -= stepCost;
            depotJumps++;
        }

        string runwayText = balance > 0
            ? $"{runwayWeeks.ToString("0.0", CultureInfo.InvariantCulture)} wk ({runwayMonths.ToString("0.0", CultureInfo.InvariantCulture)} mo Â· until {depletionUtc})"
            : (carrier.Balance.HasValue ? "0.0 wk (0.0 mo Â· depleted)" : "Balance unknown");
        string summary = $"Upkeep {totalWeekly:N0} CR/wk Â· Runway {runwayText}" +
                         (potentialSavings > 0 ? $" Â· Suspend saves {potentialSavings:N0} CR/wk" : "");

        return new CarrierUpkeepForecastSnapshot(
            true,
            balance,
            available,
            reserve,
            baseWeekly,
            servicesWeekly,
            totalWeekly,
            potentialSavings,
            Math.Round(runwayWeeks, 1),
            Math.Round(runwayMonths, 1),
            depletionUtc,
            safeWarnWeeks,
            isLowWarning,
            tritiumPerMaxJump,
            tritiumCostPerMaxJump,
            depotJumps,
            summary,
            services.OrderByDescending(static s => s.CurrentWeeklyCost).ToArray());
    }

    public void EvaluateNow() => EvaluateFromState(_fileWatcher.State);

    public string BuildVoiceSummary()
    {
        var up = _upkeepForecast;
        var mkt = _marketMonitor;
        if (!up.HasCarrier)
            return "No Fleet Carrier telemetry available yet.";

        string upkeepPart = $"{up.TotalWeeklyUpkeep.ToString("N0", CultureInfo.InvariantCulture)} credits weekly upkeep, runway {up.RunwayWeeks.ToString("0.0", CultureInfo.InvariantCulture)} weeks, 500 light year jump takes {up.TritiumPerMaxJumpTons} tons of tritium.";
        string ordersPart = mkt.HasOrders
            ? $" {mkt.ActiveBuyOrders} buy and {mkt.ActiveSellOrders} sell market orders active."
            : "";
        return upkeepPart + ordersPart;
    }

    /// <summary>
    /// Refreshes nearby station price spreads for active Fleet Carrier orders using Ardent Insight (strictly opt-in).
    /// </summary>
    public async Task<(bool Success, string Message)> RefreshArbitrageAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Service disposed.");

        bool ardentEnabled;
        lock (ConfigService.StateSyncRoot)
            ardentEnabled = _configService.Current.EnableArdentMarketApi;

        if (_ardentMarket is null || !ardentEnabled)
        {
            EvaluateNow();
            return (false, "Ardent Insight Market API is disabled (opt-in). Local docked market still checked.");
        }

        List<(string Key, string Commodity, string OrderType)> activeList;
        lock (_sync)
        {
            activeList = _orders
                .Where(static kv => kv.Value.RemainingQuantity > 0 && kv.Value.CarrierPrice > 0)
                .Select(static kv => (kv.Key, kv.Value.Commodity, kv.Value.OrderType))
                .Take(8)
                .ToList();
        }

        if (activeList.Count == 0)
            return (false, "No active carrier orders to check.");

        string? refSys = _fileWatcher.State.Carrier?.System;
        if (string.IsNullOrWhiteSpace(refSys))
            refSys = _fileWatcher.State.CurrentSystem;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        var effectiveCt = linkedCts.Token;

        int updatedCount = 0;
        foreach (var (key, commodity, orderType) in activeList)
        {
            effectiveCt.ThrowIfCancellationRequested();
            // Carrier Buy order wants stations exporting cheaply ("buy"); Carrier Sell order wants stations importing high ("sell")
            string ardentMode = string.Equals(orderType, "Buy", StringComparison.OrdinalIgnoreCase) ? "buy" : "sell";
            var (ok, offers, _) = await _ardentMarket
                .SearchCommodityAsync(commodity, ardentMode, refSys, includeCarriers: false, effectiveCt, updateShipState: false)
                .ConfigureAwait(false);
            if (!ok || offers.Count == 0)
                continue;

            var best = ardentMode == "buy"
                ? offers.OrderBy(static o => o.Price).ThenBy(static o => o.DistanceLy).First()
                : offers.OrderByDescending(static o => o.Price).ThenBy(static o => o.DistanceLy).First();

            lock (_sync)
            {
                if (_orders.TryGetValue(key, out var entry))
                {
                    entry.NearbyReferencePrice = best.Price;
                    entry.NearbyStationName = $"{best.StationName} ({best.SystemName})";
                    updatedCount++;
                }
            }
        }

        EvaluateNow();
        return (true, $"Checked Ardent spreads for {updatedCount}/{activeList.Count} carrier order(s).");
    }

    /// <summary>
    /// Clears tracked carrier orders and alert state when switching to a different commander.
    /// </summary>
    public void ResetForCommanderSwitch()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_sync)
        {
            _orders.Clear();
            _hasSeenCapiOrders = false;
            _lowRunwayAlertSent = false;
            _upkeepForecast = CarrierUpkeepForecastSnapshot.Empty;
            _marketMonitor = CarrierMarketMonitorSnapshot.Empty;
        }

        SnapshotUpdated?.Invoke();
    }

    private void OnShipStateUpdated(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0 || state is null || _fileWatcher.IsReplayMode)
            return;
        EvaluateFromState(state);
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (ev.IsHistorical ||
            ev.IsReplay ||
            _fileWatcher.IsReplayMode ||
            Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (!string.Equals(ev.EventType, "CarrierTradeOrder", StringComparison.OrdinalIgnoreCase))
            return;

        string? carrierType = JsonElementExtensions.GetStr(ev.Data, "CarrierType");
        if (!string.IsNullOrWhiteSpace(carrierType) &&
            !string.Equals(carrierType, "FleetCarrier", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (_fileWatcher.State.Carrier?.Id is long knownCarrierId &&
            knownCarrierId > 0 &&
            JsonElementExtensions.GetLong(ev.Data, "CarrierID") is long evCarrierId &&
            evCarrierId > 0 &&
            evCarrierId != knownCarrierId)
        {
            return;
        }

        string rawName = JsonElementExtensions.GetStr(ev.Data, "Commodity_Localised")
                         ?? JsonElementExtensions.GetStr(ev.Data, "Commodity")
                         ?? "";
        if (string.IsNullOrWhiteSpace(rawName))
            return;

        bool cancel = ev.Data.TryGetProperty("CancelTrade", out var ctEl) && ctEl.ValueKind == JsonValueKind.True;
        int? purchaseOrder = JsonElementExtensions.GetInt(ev.Data, "PurchaseOrder");
        int? saleOrder = JsonElementExtensions.GetInt(ev.Data, "SaleOrder");
        long price = JsonElementExtensions.GetLong(ev.Data, "Price") ?? 0;

        string? orderType = purchaseOrder.HasValue ? "Buy" : (saleOrder.HasValue ? "Sell" : null);
        int qty = purchaseOrder ?? saleOrder ?? 0;

        lock (_sync)
        {
            if (cancel || (qty <= 0 && orderType is not null))
            {
                if (orderType is not null)
                    _orders.Remove(MakeOrderKey(rawName, orderType));
                else
                {
                    _orders.Remove(MakeOrderKey(rawName, "Buy"));
                    _orders.Remove(MakeOrderKey(rawName, "Sell"));
                }
            }
            else if (orderType is not null && qty > 0)
            {
                string key = MakeOrderKey(rawName, orderType);
                _orders[key] = new TrackedOrderState
                {
                    Commodity = rawName.Trim(),
                    OrderType = orderType,
                    InitialQuantity = qty,
                    RemainingQuantity = qty,
                    CarrierPrice = price,
                    WasPositive = true
                };
            }
        }

        EvaluateNow();
    }

    private void EvaluateFromState(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0 || state is null)
            return;

        int warnWeeks;
        int lowStockThreshold;
        lock (ConfigService.StateSyncRoot)
        {
            warnWeeks = _configService.Current.CarrierUpkeepWarningWeeks;
            lowStockThreshold = _configService.Current.CarrierLowStockThresholdTons;
        }

        var upkeep = ComputeUpkeepForecast(state.Carrier, state.CarrierServices, warnWeeks);
        var pendingAlerts = new List<(string Title, string Message, bool Critical)>();
        CarrierMarketMonitorSnapshot marketSnap;
        bool snapshotChanged;

        lock (_sync)
        {
            if (upkeep.IsLowRunwayWarning && !_lowRunwayAlertSent)
            {
                _lowRunwayAlertSent = true;
                pendingAlerts.Add((
                    "Fleet Carrier Low Runway",
                    $"Carrier funds cover ~{upkeep.RunwayWeeks.ToString("0.0", CultureInfo.InvariantCulture)} weeks (threshold {warnWeeks} wk). Weekly upkeep: {upkeep.TotalWeeklyUpkeep:N0} CR.",
                    upkeep.RunwayWeeks < 2.0));
            }
            else if (!upkeep.IsLowRunwayWarning && upkeep.HasCarrier)
            {
                _lowRunwayAlertSent = false;
            }

            // Reconcile cAPI CarrierMarketOrders against tracked orders
            if (state.CarrierMarketOrders is { } cApiOrders && (cApiOrders.Count > 0 || _hasSeenCapiOrders))
            {
                _hasSeenCapiOrders = true;
                var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var o in cApiOrders)
                {
                    if (string.IsNullOrWhiteSpace(o.Commodity) || string.IsNullOrWhiteSpace(o.OrderType))
                        continue;

                    string key = MakeOrderKey(o.Commodity, o.OrderType);
                    seenKeys.Add(key);
                    if (!_orders.TryGetValue(key, out var tracked))
                    {
                        tracked = new TrackedOrderState
                        {
                            Commodity = o.Commodity.Trim(),
                            OrderType = o.OrderType,
                            InitialQuantity = Math.Max(0, o.Quantity),
                            RemainingQuantity = Math.Max(0, o.Quantity),
                            CarrierPrice = o.Price,
                            WasPositive = o.Quantity > 0
                        };
                        _orders[key] = tracked;
                    }
                    else
                    {
                        if (o.Quantity > tracked.InitialQuantity)
                            tracked.InitialQuantity = o.Quantity;
                        tracked.RemainingQuantity = Math.Max(0, o.Quantity);
                        if (o.Price > 0)
                            tracked.CarrierPrice = o.Price;
                        if (o.Quantity > 0)
                        {
                            tracked.WasPositive = true;
                            tracked.FilledAlertSent = false;
                            if (o.Quantity > lowStockThreshold)
                                tracked.LowStockAlertSent = false;
                        }
                    }
                }

                // Any previously positive order omitted from latest authoritative cAPI snapshot is now filled
                foreach (var (key, tracked) in _orders)
                {
                    if (!seenKeys.Contains(key) && tracked.WasPositive)
                        tracked.RemainingQuantity = 0;
                }
            }

            // Overlay free local station Market.json prices if docked elsewhere
            if (state.Market is { Items.Count: > 0 } mkt && !string.IsNullOrWhiteSpace(mkt.StationName))
            {
                foreach (var tracked in _orders.Values)
                {
                    var match = mkt.Items.FirstOrDefault(m =>
                        string.Equals(m.DisplayName, tracked.Commodity, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(m.Name, tracked.Commodity, StringComparison.OrdinalIgnoreCase));
                    if (match is null)
                        continue;

                    if (string.Equals(tracked.OrderType, "Buy", StringComparison.OrdinalIgnoreCase) && match.BuyPrice > 0 && match.Stock > 0)
                    {
                        if (tracked.NearbyReferencePrice is null ||
                            string.Equals(tracked.NearbyStationName, mkt.StationName, StringComparison.OrdinalIgnoreCase) ||
                            match.BuyPrice < tracked.NearbyReferencePrice.Value)
                        {
                            tracked.NearbyReferencePrice = match.BuyPrice;
                            tracked.NearbyStationName = mkt.StationName;
                        }
                    }
                    else if (string.Equals(tracked.OrderType, "Sell", StringComparison.OrdinalIgnoreCase) && match.SellPrice > 0 && match.Demand > 0)
                    {
                        if (tracked.NearbyReferencePrice is null ||
                            string.Equals(tracked.NearbyStationName, mkt.StationName, StringComparison.OrdinalIgnoreCase) ||
                            match.SellPrice > tracked.NearbyReferencePrice.Value)
                        {
                            tracked.NearbyReferencePrice = match.SellPrice;
                            tracked.NearbyStationName = mkt.StationName;
                        }
                    }
                }
            }

            var built = new List<CarrierOrderMonitorItem>(_orders.Count);
            int buyCount = 0;
            int sellCount = 0;
            int filledCount = 0;
            int lowStockCount = 0;
            int arbCount = 0;

            foreach (var t in _orders.Values)
            {
                int filledQty = Math.Max(0, t.InitialQuantity - t.RemainingQuantity);
                double fillPct = t.InitialQuantity > 0
                    ? Math.Clamp((filledQty * 100.0) / t.InitialQuantity, 0.0, 100.0)
                    : 0.0;

                long? unitSpread = null;
                if (t.NearbyReferencePrice is long refPrice && refPrice > 0 && t.CarrierPrice > 0)
                {
                    unitSpread = string.Equals(t.OrderType, "Buy", StringComparison.OrdinalIgnoreCase)
                        ? (t.CarrierPrice - refPrice)
                        : (refPrice - t.CarrierPrice);
                }
                long? profitEst = unitSpread.HasValue && t.RemainingQuantity > 0
                    ? unitSpread.Value * t.RemainingQuantity
                    : null;

                string alertState = "ok";
                string badge = "Active";
                if (t.RemainingQuantity == 0 && t.WasPositive)
                {
                    alertState = "filled";
                    badge = "âœ“ Filled (Ready to jump)";
                    filledCount++;
                    if (!t.FilledAlertSent)
                    {
                        t.FilledAlertSent = true;
                        pendingAlerts.Add((
                            "Carrier Order Filled",
                            $"{t.OrderType} order for {t.Commodity} is 100% filled ({t.InitialQuantity:N0} t).",
                            false));
                    }
                }
                else if (string.Equals(t.OrderType, "Sell", StringComparison.OrdinalIgnoreCase) &&
                         t.RemainingQuantity > 0 &&
                         t.RemainingQuantity <= lowStockThreshold)
                {
                    alertState = "low-stock";
                    badge = $"âš  Low stock ({t.RemainingQuantity:N0}t)";
                    lowStockCount++;
                    if (!t.LowStockAlertSent)
                    {
                        t.LowStockAlertSent = true;
                        pendingAlerts.Add((
                            "Carrier Low Stock",
                            $"Selling stock for {t.Commodity} is down to {t.RemainingQuantity:N0} t.",
                            false));
                    }
                }
                else if (unitSpread >= ArbitrageHighlightThresholdCredits)
                {
                    alertState = "arbitrage";
                    badge = $"ðŸ’¹ +{unitSpread.Value:N0} CR/t";
                    arbCount++;
                }

                if (t.RemainingQuantity > 0)
                {
                    if (string.Equals(t.OrderType, "Buy", StringComparison.OrdinalIgnoreCase))
                        buyCount++;
                    else
                        sellCount++;
                }

                built.Add(new CarrierOrderMonitorItem(
                    t.Commodity,
                    t.OrderType,
                    t.InitialQuantity,
                    t.RemainingQuantity,
                    filledQty,
                    Math.Round(fillPct, 1),
                    t.CarrierPrice,
                    t.NearbyReferencePrice,
                    t.NearbyStationName,
                    unitSpread,
                    profitEst,
                    alertState,
                    badge));
            }

            built.Sort((a, b) =>
            {
                int pa = a.AlertState == "filled" ? 0 : (a.AlertState == "low-stock" ? 1 : (a.AlertState == "arbitrage" ? 2 : 3));
                int pb = b.AlertState == "filled" ? 0 : (b.AlertState == "low-stock" ? 1 : (b.AlertState == "arbitrage" ? 2 : 3));
                int c = pa.CompareTo(pb);
                return c != 0 ? c : string.Compare(a.Commodity, b.Commodity, StringComparison.OrdinalIgnoreCase);
            });

            string summary = built.Count == 0
                ? "No active carrier market orders tracked."
                : $"Buy: {buyCount} Â· Sell: {sellCount}" +
                  (filledCount > 0 ? $" Â· Filled: {filledCount}" : "") +
                  (lowStockCount > 0 ? $" Â· Low Stock: {lowStockCount}" : "") +
                  (arbCount > 0 ? $" Â· Arbitrage: {arbCount}" : "");

            marketSnap = new CarrierMarketMonitorSnapshot(
                built.Count > 0,
                buyCount,
                sellCount,
                filledCount,
                lowStockCount,
                arbCount,
                summary,
                built);

            snapshotChanged = !UpkeepEquals(_upkeepForecast, upkeep) || !MarketEquals(_marketMonitor, marketSnap);
            _upkeepForecast = upkeep;
            _marketMonitor = marketSnap;
        }

        if (snapshotChanged)
            SnapshotUpdated?.Invoke();
        foreach (var (title, msg, critical) in pendingAlerts)
            CarrierAlertRaised?.Invoke(title, msg, critical);
    }

    private static bool UpkeepEquals(CarrierUpkeepForecastSnapshot a, CarrierUpkeepForecastSnapshot b)
    {
        if (a.HasCarrier != b.HasCarrier ||
            a.BalanceCredits != b.BalanceCredits ||
            a.AvailableCredits != b.AvailableCredits ||
            a.ReserveCredits != b.ReserveCredits ||
            a.TotalWeeklyUpkeep != b.TotalWeeklyUpkeep ||
            a.PotentialWeeklySavingsIfSuspended != b.PotentialWeeklySavingsIfSuspended ||
            a.SafetyThresholdWeeks != b.SafetyThresholdWeeks ||
            a.IsLowRunwayWarning != b.IsLowRunwayWarning ||
            a.TritiumPerMaxJumpTons != b.TritiumPerMaxJumpTons ||
            a.MaxJumpsWithDepotFuel != b.MaxJumpsWithDepotFuel ||
            !string.Equals(a.SummaryText, b.SummaryText, StringComparison.Ordinal) ||
            a.Services.Count != b.Services.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Services.Count; i++)
        {
            if (a.Services[i] != b.Services[i])
                return false;
        }
        return true;
    }

    private static bool MarketEquals(CarrierMarketMonitorSnapshot a, CarrierMarketMonitorSnapshot b)
    {
        if (a.HasOrders != b.HasOrders ||
            a.ActiveBuyOrders != b.ActiveBuyOrders ||
            a.ActiveSellOrders != b.ActiveSellOrders ||
            a.FilledAlertCount != b.FilledAlertCount ||
            a.LowStockAlertCount != b.LowStockAlertCount ||
            a.ArbitrageOpportunityCount != b.ArbitrageOpportunityCount ||
            !string.Equals(a.SummaryText, b.SummaryText, StringComparison.Ordinal) ||
            a.Orders.Count != b.Orders.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Orders.Count; i++)
        {
            if (a.Orders[i] != b.Orders[i])
                return false;
        }
        return true;
    }

    private static string MakeOrderKey(string commodity, string orderType) =>
        $"{orderType.Trim().ToUpperInvariant()}:{commodity.Trim()}";

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        try { _disposeCts.Cancel(); } catch { }
        _disposeCts.Dispose();
    }
}
