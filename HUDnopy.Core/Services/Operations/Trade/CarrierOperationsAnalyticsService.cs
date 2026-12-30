// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Operations/Trade/CarrierOperationsAnalyticsService.cs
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
using HUDnopy.Localization;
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
    private readonly CancellationToken _lifetimeToken;

    private readonly Dictionary<string, TrackedOrderState> _orders = new(StringComparer.OrdinalIgnoreCase);
    private bool _hasSeenCapiOrders;
    private bool _lowRunwayAlertSent;
    private long _generation;
    private long _ordersVersion;
    private CarrierState? _lastCarrierRef;
    private IReadOnlyList<string>? _lastServicesRef;
    private int _lastServicesCount = -1;
    private IReadOnlyList<CarrierMarketOrderItem>? _lastCapiOrdersRef;
    private int _lastCapiOrdersCount = -1;
    private MarketSnapshot? _lastMarketRef;
    private int _lastWarnWeeks = -1;
    private int _lastLowStockThreshold = -1;
    private long _lastEvaluatedOrdersVersion = -1;
    private int _disposed;

    private volatile CarrierUpkeepForecastSnapshot _upkeepForecast = CarrierUpkeepForecastSnapshot.Empty;
    private volatile CarrierMarketMonitorSnapshot _marketMonitor = CarrierMarketMonitorSnapshot.Empty;

    public CarrierUpkeepForecastSnapshot UpkeepForecast => _upkeepForecast;
    public CarrierMarketMonitorSnapshot MarketMonitor => _marketMonitor;

    private string SettingsLoc(string key)
    {
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;
        return SettingsTranslations.ForLanguage(lang)[key];
    }

    private string SettingsLocFmt(string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, SettingsLoc(key), args);

    public CarrierUpkeepForecastSnapshot GetUpkeepForecast(bool hideCredits, bool hideCarrier)
    {
        var snap = _upkeepForecast;
        if (!snap.HasCarrier || (!hideCredits && !hideCarrier))
            return snap;
        if (hideCarrier)
            return CarrierUpkeepForecastSnapshot.Empty with { SafetyThresholdWeeks = snap.SafetyThresholdWeeks };
        return snap with
        {
            BalanceCredits = 0,
            AvailableCredits = 0,
            ReserveCredits = 0,
            BaseWeeklyUpkeep = 0,
            ServicesWeeklyUpkeep = 0,
            TotalWeeklyUpkeep = 0,
            PotentialWeeklySavingsIfSuspended = 0,
            RunwayWeeks = 0,
            RunwayMonths = 0,
            ProjectedDepletionDateUtc = StreamerPrivacyService.RedactedTag,
            TritiumCostPerMaxJumpCredits = 0,
            SummaryText = StreamerPrivacyService.RedactedTag
        };
    }

    public CarrierMarketMonitorSnapshot GetMarketMonitor(bool hideLocation, bool hideCredits, bool hideCarrier = false)
    {
        var snap = _marketMonitor;
        if (hideCarrier)
            return CarrierMarketMonitorSnapshot.Empty;
        if (!snap.HasOrders || (!hideLocation && !hideCredits))
            return snap;
        var masked = new List<CarrierOrderMonitorItem>(snap.Orders.Count);
        foreach (var o in snap.Orders)
        {
            masked.Add(o with
            {
                NearbyStationName = hideLocation && !string.IsNullOrWhiteSpace(o.NearbyStationName)
                    ? StreamerPrivacyService.RedactedTag
                    : o.NearbyStationName,
                CarrierPrice = hideCredits ? 0 : o.CarrierPrice,
                NearbyReferencePrice = hideCredits ? null : o.NearbyReferencePrice,
                UnitSpreadCredits = hideCredits ? null : o.UnitSpreadCredits,
                TotalProfitEstimate = hideCredits ? null : o.TotalProfitEstimate,
                StatusBadge = hideCredits && o.AlertState == "arbitrage" ? "Arbitrage" : o.StatusBadge
            });
        }
        return snap with { Orders = masked };
    }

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
        _lifetimeToken = _disposeCts.Token;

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
            foreach (var s in carrier.CrewServices)
            {
                if (s is not null)
                    services.Add(s);
            }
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
        long servicesWeekly = 0;
        long potentialSavings = 0;
        foreach (var s in services)
        {
            servicesWeekly = JournalEventHelpers.SaturatingAdd(servicesWeekly, Math.Max(0L, s.CurrentWeeklyCost), 0, 0);
            potentialSavings = JournalEventHelpers.SaturatingAdd(potentialSavings, Math.Max(0L, s.PotentialWeeklySavings), 0, 0);
        }
        long computedWeekly = JournalEventHelpers.SaturatingAdd(baseWeekly, servicesWeekly, 0, 0);
        long totalWeekly = carrier.WeeklyUpkeep is > 0 && services.Count == 0
            ? carrier.WeeklyUpkeep.Value
            : (carrier.WeeklyUpkeep is > 0 ? Math.Max(computedWeekly, carrier.WeeklyUpkeep.Value) : computedWeekly);

        if (totalWeekly <= 0)
            totalWeekly = baseWeekly;

        long balance = Math.Max(0, carrier.Balance ?? 0);
        long reserve = Math.Max(0, carrier.Reserve ?? 0);
        long available = Math.Max(0, carrier.Available ?? Math.Max(0, balance - reserve));

        double runwayWeeks = balance > 0 ? balance / (double)totalWeekly : 0.0;
        double runwayMonths = runwayWeeks / 4.345;
        DateTimeOffset now = utcNow ?? DateTimeOffset.UtcNow;
        double maxDays = Math.Max(0.0, (DateTimeOffset.MaxValue - now).TotalDays);
        double rawDays = runwayWeeks * 7.0;
        double addDays = double.IsFinite(rawDays)
            ? Math.Clamp(rawDays, 0.0, Math.Min(36500.0, maxDays))
            : Math.Min(36500.0, maxDays);
        string depletionUtc = balance > 0
            ? now.AddDays(addDays).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : "—";
        bool isLowWarning = carrier.Balance.HasValue && runwayWeeks < safeWarnWeeks;

        long cap = carrier.Capacity ?? 0;
        long free = carrier.FreeSpace ?? 0;
        long usedCargoMass = cap > 0 && free >= 0 && free <= cap
            ? cap - free
            : Math.Max(0, carrier.Cargo ?? 0);
        long depotFuel = Math.Max(0, carrier.Fuel ?? 0);

        double rawTritium = 5.0 + (500.0 / 8.0) * (1.0 + ((double)usedCargoMass + depotFuel) / 25_000.0);
        int tritiumPerMaxJump = double.IsFinite(rawTritium)
            ? (int)Math.Clamp(Math.Round(rawTritium), 0.0, int.MaxValue)
            : int.MaxValue;
        long tritiumCostPerMaxJump = JournalEventHelpers.SaturatingMultiply(tritiumPerMaxJump, TritiumGalacticAvgPrice);

        int depotJumps = 0;
        long simFuel = depotFuel;
        while (simFuel > 0 && depotJumps < 10_000)
        {
            double rawStep = 5.0 + (500.0 / 8.0) * (1.0 + ((double)usedCargoMass + simFuel) / 25_000.0);
            long stepCost = double.IsFinite(rawStep)
                ? Math.Max(0L, JournalEventHelpers.ClampDoubleToInt64(rawStep))
                : long.MaxValue;
            if (stepCost <= 0 || simFuel < stepCost)
                break;
            simFuel -= stepCost;
            depotJumps++;
        }

        string runwayText = balance > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{runwayWeeks:0.0} wk ({runwayMonths:0.0} mo · until {depletionUtc})")
            : (carrier.Balance.HasValue ? "0.0 wk (0.0 mo · depleted)" : "Balance unknown");
        string summary = string.Create(CultureInfo.InvariantCulture, $"Upkeep {totalWeekly:N0} CR/wk · Runway {runwayText}") +
                         (potentialSavings > 0 ? string.Create(CultureInfo.InvariantCulture, $" · Suspend saves {potentialSavings:N0} CR/wk") : "");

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
        StreamerPrivacySettings privacy;
        lock (ConfigService.StateSyncRoot)
            privacy = StreamerPrivacyService.CaptureSettings(_configService.Current);
        bool hideCredits = StreamerPrivacyService.ShouldRedact(privacy, "tts") && privacy.HideCredits;
        bool hideCarrier = StreamerPrivacyService.ShouldRedact(privacy, "tts") && privacy.HideCarrier;

        var up = GetUpkeepForecast(hideCredits, hideCarrier);
        var mkt = _marketMonitor;
        if (!up.HasCarrier)
            return hideCarrier ? "Carrier details are hidden by Streamer Privacy mode." : "No Fleet Carrier telemetry available yet.";

        string upkeepPart = hideCredits
            ? $"Fleet Carrier runway and upkeep amounts are hidden by Streamer Privacy mode. 500 light year jump takes {up.TritiumPerMaxJumpTons} tons of tritium."
            : string.Create(CultureInfo.InvariantCulture, $"{up.TotalWeeklyUpkeep:N0} credits weekly upkeep, runway {up.RunwayWeeks:0.0} weeks, 500 light year jump takes {up.TritiumPerMaxJumpTons} tons of tritium.");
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
            return (false, SettingsLoc("carrierArdentDisabledMsg"));
        }

        var (hideLoc, hideCarrier, _, _) = CommunitySyncHelpers.CaptureGlobalPrivacyFlags(_configService);
        if (hideLoc || hideCarrier)
        {
            EvaluateNow();
            return (false, SettingsLoc("carrierArbitragePrivacyPausedMsg"));
        }

        List<(string Key, string Commodity, string OrderType)> activeList;
        long gen;
        lock (_sync)
        {
            gen = _generation;
            activeList = _orders
                .Where(static kv => kv.Value.RemainingQuantity > 0 && kv.Value.CarrierPrice > 0)
                .Select(static kv => (kv.Key, kv.Value.Commodity, kv.Value.OrderType))
                .Take(8)
                .ToList();
        }

        if (activeList.Count == 0)
            return (false, SettingsLoc("carrierNoActiveOrdersMsg"));

        string? refSys = _fileWatcher.State.Carrier?.System;
        if (string.IsNullOrWhiteSpace(refSys))
            refSys = _fileWatcher.State.CurrentSystem;

        CancellationTokenSource? linkedCts = null;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
        }
        catch (ObjectDisposedException)
        {
            return (false, "Service disposed.");
        }

        using (linkedCts)
        {
            var effectiveCt = linkedCts.Token;
            int updatedCount = 0;
            try
            {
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
                        if (gen != _generation || Volatile.Read(ref _disposed) != 0)
                            return (false, SettingsLoc("carrierCmdrSwitchedMsg"));
                        if (_orders.TryGetValue(key, out var entry))
                        {
                            entry.NearbyReferencePrice = best.Price;
                            entry.NearbyStationName = $"{best.StationName} ({best.SystemName})";
                            _ordersVersion++;
                            updatedCount++;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && _lifetimeToken.IsCancellationRequested)
            {
                return (false, "Service disposed.");
            }

            EvaluateNow();
            return (true, SettingsLocFmt("carrierCheckedSpreadsFmt", updatedCount, activeList.Count));
        }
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
            _generation++;
            _ordersVersion++;
            _orders.Clear();
            _hasSeenCapiOrders = false;
            _lowRunwayAlertSent = false;
            _lastCarrierRef = null;
            _lastServicesRef = null;
            _lastServicesCount = -1;
            _lastCapiOrdersRef = null;
            _lastCapiOrdersCount = -1;
            _lastMarketRef = null;
            _lastEvaluatedOrdersVersion = -1;
            _upkeepForecast = CarrierUpkeepForecastSnapshot.Empty;
            _marketMonitor = CarrierMarketMonitorSnapshot.Empty;
        }

        PublishSnapshotUpdated();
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
        if (ev.Data.ValueKind != JsonValueKind.Object)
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
        long price = Math.Max(0, JsonElementExtensions.GetLong(ev.Data, "Price") ?? 0);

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
            _ordersVersion++;
        }

        EvaluateNow();
    }

    private void EvaluateFromState(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0 || state is null)
            return;

        int warnWeeks;
        int lowStockThreshold;
        StreamerPrivacySettings privacy;
        lock (ConfigService.StateSyncRoot)
        {
            warnWeeks = _configService.Current.CarrierUpkeepWarningWeeks;
            lowStockThreshold = _configService.Current.CarrierLowStockThresholdTons;
            privacy = StreamerPrivacyService.CaptureSettings(_configService.Current);
        }
        bool redactAlert = StreamerPrivacyService.ShouldRedact(privacy, "alert");
        bool redactRunwayAlert = redactAlert && (privacy.HideCarrier || privacy.HideCredits);
        bool redactCarrierAlert = redactAlert && privacy.HideCarrier;

        int servicesCount = state.CarrierServices?.Count ?? -1;
        int cApiCount = state.CarrierMarketOrders?.Count ?? -1;
        lock (_sync)
        {
            if (ReferenceEquals(state.Carrier, _lastCarrierRef) &&
                ReferenceEquals(state.CarrierServices, _lastServicesRef) &&
                servicesCount == _lastServicesCount &&
                ReferenceEquals(state.CarrierMarketOrders, _lastCapiOrdersRef) &&
                cApiCount == _lastCapiOrdersCount &&
                ReferenceEquals(state.Market, _lastMarketRef) &&
                warnWeeks == _lastWarnWeeks &&
                lowStockThreshold == _lastLowStockThreshold &&
                _ordersVersion == _lastEvaluatedOrdersVersion)
            {
                return;
            }
        }

        var upkeep = ComputeUpkeepForecast(state.Carrier, state.CarrierServices, warnWeeks);
        var pendingAlerts = new List<(string Title, string Message, bool Critical)>();
        CarrierMarketMonitorSnapshot marketSnap;
        bool snapshotChanged;

        lock (_sync)
        {
            _lastCarrierRef = state.Carrier;
            _lastServicesRef = state.CarrierServices;
            _lastServicesCount = servicesCount;
            _lastCapiOrdersRef = state.CarrierMarketOrders;
            _lastCapiOrdersCount = cApiCount;
            _lastMarketRef = state.Market;
            _lastWarnWeeks = warnWeeks;
            _lastLowStockThreshold = lowStockThreshold;
            _lastEvaluatedOrdersVersion = _ordersVersion;

            if (upkeep.IsLowRunwayWarning && !_lowRunwayAlertSent)
            {
                _lowRunwayAlertSent = true;
                string runwayAlertMsg = redactRunwayAlert
                    ? "Fleet Carrier fuel/upkeep runway is below the configured safety threshold."
                    : string.Create(CultureInfo.InvariantCulture, $"Carrier funds cover ~{upkeep.RunwayWeeks:0.0} weeks (threshold {warnWeeks} wk). Weekly upkeep: {upkeep.TotalWeeklyUpkeep:N0} CR.");
                pendingAlerts.Add((
                    "Fleet Carrier Low Runway",
                    runwayAlertMsg,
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
                    if (o is null || string.IsNullOrWhiteSpace(o.Commodity) || string.IsNullOrWhiteSpace(o.OrderType))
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

            // Overlay free local station Market.json prices if docked elsewhere (never own Fleet Carrier)
            bool isDockedAtCarrier = string.Equals(state.DockedStationType, "FleetCarrier", StringComparison.OrdinalIgnoreCase);
            if (!isDockedAtCarrier && state.Market is { Items.Count: > 0 } mkt && !string.IsNullOrWhiteSpace(mkt.StationName))
            {
                bool isOwnCarrierMarket =
                    (state.Carrier?.Id is long ownId && ownId > 0 && mkt.MarketId == ownId) ||
                    (!string.IsNullOrWhiteSpace(state.Carrier?.Callsign) &&
                     mkt.StationName.Contains(state.Carrier.Callsign, StringComparison.OrdinalIgnoreCase));
                if (!isOwnCarrierMarket)
                {
                    var marketByKey = new Dictionary<string, MarketCommodityItem>(mkt.Items.Count * 2, StringComparer.OrdinalIgnoreCase);
                    foreach (var m in mkt.Items)
                    {
                        if (m is null) continue;
                        string nk = TelemetryStateEngine.NormalizeCommodityKey(m.Name);
                        if (!string.IsNullOrEmpty(nk)) marketByKey.TryAdd(nk, m);
                        string dk = TelemetryStateEngine.NormalizeCommodityKey(m.DisplayName);
                        if (!string.IsNullOrEmpty(dk)) marketByKey.TryAdd(dk, m);
                    }

                    foreach (var tracked in _orders.Values)
                    {
                        string tk = TelemetryStateEngine.NormalizeCommodityKey(tracked.Commodity);
                        if (string.IsNullOrEmpty(tk) || !marketByKey.TryGetValue(tk, out var match))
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
                long? profitEst = null;
                if (unitSpread.HasValue && t.RemainingQuantity > 0)
                {
                    decimal prod = (decimal)unitSpread.Value * t.RemainingQuantity;
                    profitEst = prod >= long.MaxValue
                        ? long.MaxValue
                        : (prod <= long.MinValue ? long.MinValue : (long)prod);
                }

                string alertState = "ok";
                string badge = "Active";
                if (t.RemainingQuantity == 0 && t.WasPositive)
                {
                    alertState = "filled";
                    badge = "✓ Filled (Ready to jump)";
                    filledCount++;
                    if (!t.FilledAlertSent)
                    {
                        t.FilledAlertSent = true;
                        string filledMsg = redactCarrierAlert
                            ? "A Fleet Carrier market order is 100% filled."
                            : string.Create(CultureInfo.InvariantCulture, $"{t.OrderType} order for {t.Commodity} is 100% filled ({t.InitialQuantity:N0} t).");
                        pendingAlerts.Add((
                            "Carrier Order Filled",
                            filledMsg,
                            false));
                    }
                }
                else if (string.Equals(t.OrderType, "Sell", StringComparison.OrdinalIgnoreCase) &&
                         t.RemainingQuantity > 0 &&
                         t.RemainingQuantity <= lowStockThreshold)
                {
                    alertState = "low-stock";
                    badge = string.Create(CultureInfo.InvariantCulture, $"⚠ Low stock ({t.RemainingQuantity:N0}t)");
                    lowStockCount++;
                    if (!t.LowStockAlertSent)
                    {
                        t.LowStockAlertSent = true;
                        string lowStockMsg = redactCarrierAlert
                            ? "A Fleet Carrier sell order is running low on stock."
                            : string.Create(CultureInfo.InvariantCulture, $"Selling stock for {t.Commodity} is down to {t.RemainingQuantity:N0} t.");
                        pendingAlerts.Add((
                            "Carrier Low Stock",
                            lowStockMsg,
                            false));
                    }
                }
                else if (unitSpread >= ArbitrageHighlightThresholdCredits)
                {
                    alertState = "arbitrage";
                    badge = string.Create(CultureInfo.InvariantCulture, $"💹 +{unitSpread.Value:N0} CR/t");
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
                : $"Buy: {buyCount} · Sell: {sellCount}" +
                  (filledCount > 0 ? $" · Filled: {filledCount}" : "") +
                  (lowStockCount > 0 ? $" · Low Stock: {lowStockCount}" : "") +
                  (arbCount > 0 ? $" · Arbitrage: {arbCount}" : "");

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
            PublishSnapshotUpdated();
        foreach (var (title, msg, critical) in pendingAlerts)
            PublishCarrierAlert(title, msg, critical);
    }

    private void PublishSnapshotUpdated()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(SnapshotUpdated))
        {
            try { handler(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("CarrierOps", $"Snapshot subscriber failed: {ex.Message}"); }
        }
    }

    private void PublishCarrierAlert(string title, string msg, bool critical)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(CarrierAlertRaised))
        {
            try { handler(title, msg, critical); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("CarrierOps", $"CarrierAlert subscriber failed: {ex.Message}"); }
        }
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

    private static string MakeOrderKey(string commodity, string orderType)
    {
        string norm = TelemetryStateEngine.NormalizeCommodityKey(commodity);
        if (string.IsNullOrEmpty(norm))
            norm = commodity.Trim().ToLowerInvariant();
        return $"{orderType.Trim().ToUpperInvariant()}:{norm}";
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        try { _disposeCts.Cancel(); } catch { }
        // Do not dispose _disposeCts concurrently while RefreshArbitrageAsync may still link against it.
    }
}
