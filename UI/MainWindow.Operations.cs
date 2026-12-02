// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        UI/MainWindow.Operations.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: UI binding and filtering for cargo, materials, markets, mining, combat, and control deck.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Documents;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using HUDnopy.Models;
using HUDnopy.Services;
using Forms = System.Windows.Forms;
using WpfBinding = System.Windows.Data.Binding;
using WpfControl = System.Windows.Controls.Control;
using HUDnopy.Localization;

namespace HUDnopy;

/// <summary>
/// UI binding and filtering for cargo, materials, markets, mining, combat, and control deck.
/// </summary>
public partial class MainWindow
{
    private void RefreshBindingsUi()
    {
        UpdateBindingsProfileInfo();
        if (NavControls.IsChecked == true)
            BuildBindingCategoryNavigation();
        else
            FilterBindingsDeck();
    }

    private void FilterBindingsDeck()
    {
        RenderResolvedDesktopDeck();
    }

    private async void ChkHideUnassignedBindings_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Hide Unassigned Bindings", async () =>
        {
            if (NavControls.IsChecked == true)
                BuildBindingCategoryNavigation();
            else
                FilterBindingsDeck();
            _configService.Current.HideUnassignedBindings = ChkHideUnassignedBindings.IsChecked == true;
            _configService.Save();
            await _webServer.BroadcastStateAsync();
        });


    private List<BackpackItem>? _lastBackpackSource;
    private List<BackpackItem>? _lastShipLockerSource;
    private string _lastShipLockerQuery = "";
    private string _lastOnFootFilter = "all";
    private string _lastShipLockerLang = "";

    private void UpdateShipLockerUi(ShipState s)
    {
        if (GridBackpack is null || TxtShipLockerStatus is null)
            return;

        string query = TxtShipLockerSearch?.Text.Trim() ?? "";
        string locFilter = (CmbOnFootLocationFilter?.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag as string ?? "all";
        if (ReferenceEquals(_lastBackpackSource, s.BackpackInventory) &&
            ReferenceEquals(_lastShipLockerSource, s.ShipLockerInventory) &&
            string.Equals(_lastShipLockerQuery, query, StringComparison.Ordinal) &&
            string.Equals(_lastOnFootFilter, locFilter, StringComparison.Ordinal) &&
            string.Equals(_lastShipLockerLang, _uiLanguage, StringComparison.Ordinal))
        {
            return;
        }

        _lastBackpackSource = s.BackpackInventory;
        _lastShipLockerSource = s.ShipLockerInventory;
        _lastShipLockerQuery = query;
        _lastOnFootFilter = locFilter;
        _lastShipLockerLang = _uiLanguage;

        var text = OperationsTranslations.ForLanguage(_uiLanguage);
        var unified = UnifiedDataMerger.BuildUnifiedOnFootInventory(s.BackpackInventory, s.ShipLockerInventory, locFilter);
        var items = string.IsNullOrEmpty(query)
            ? unified
            : unified.Where(item =>
                item.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                item.Type.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();

        GridBackpack.ItemsSource = items;
        TxtShipLockerStatus.Text = s.ShipLockerInventory.Count == 0
            ? text["shipLockerWaiting"]
            : string.Format(UiCulture, text["shipLockerCount"], s.ShipLockerInventory.Count);
    }

    private void TxtShipLockerSearch_TextChanged(object sender, TextChangedEventArgs e) =>
        DebounceSearch(() => UpdateShipLockerUi(_fileWatcher.State));

    private void CmbOnFootLocationFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_fileWatcher is null) return;
        UpdateShipLockerUi(_fileWatcher.State);
    }

    private IReadOnlyList<EngineerProgressItem>? _lastEngineersSource;
    private string? _lastEngineersLang;

    private void UpdateEngineersUi(ShipState s)
    {
        if (GridEngineers is null || TxtEngineersStatus is null)
            return;

        if (ReferenceEquals(_lastEngineersSource, s.Engineers) &&
            string.Equals(_lastEngineersLang, _uiLanguage, StringComparison.Ordinal))
            return;

        _lastEngineersSource = s.Engineers;
        _lastEngineersLang = _uiLanguage;

        var text = OperationsTranslations.ForLanguage(_uiLanguage);
        if (!ReferenceEquals(GridEngineers.ItemsSource, s.Engineers))
            GridEngineers.ItemsSource = s.Engineers;
        TxtEngineersStatus.Text = s.Engineers.Count == 0
            ? text["engineersWaiting"]
            : string.Format(UiCulture, text["engineersCount"], s.Engineers.Count);
    }

    private void UpdateMiningUi(ShipState s)
    {
        if (TxtProspectorSummary is null || TxtMiningSessionStats is null || GridMiningRefined is null)
            return;

        var text = OperationsTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;
        TxtProspectorSummary.Text = s.LastProspectedAsteroid is { } asteroid
            ? $"{asteroid.Timestamp} · {asteroid.SummaryDisplay} ({asteroid.Remaining.ToString("0.#", culture)}%)"
            : text["prospectorWaiting"];

        var session = s.MiningSession;
        int nonLimpetCargo = Math.Max(0, s.CargoUsed - s.LimpetCount);
        int cargoFillPct = s.CargoCapacity > 0
            ? (int)Math.Clamp(Math.Round(nonLimpetCargo * 100.0 / s.CargoCapacity), 0, 100)
            : 0;
        TxtMiningSessionStats.Text = string.Format(
            culture,
            text["miningSessionSummary"],
            session.TotalRefinedTons,
            session.TonsPerHour.ToString("0.0", culture),
            session.AsteroidsProspected,
            cargoFillPct);

        if (!ReferenceEquals(GridMiningRefined.ItemsSource, session.RefinedByMineral))
            GridMiningRefined.ItemsSource = session.RefinedByMineral;
    }

    private void BtnSaveMiningFilter_Click(object sender, RoutedEventArgs e)
    {
        _configService.Current.MiningTargetMinerals = TxtMiningTargets.Text.Trim();
        if (int.TryParse(TxtMiningMinPercent.Text.Trim(), out int pct))
            _configService.Current.MiningMinPercent = Math.Clamp(pct, 1, 100);
        TxtMiningMinPercent.Text = _configService.Current.MiningMinPercent.ToString();
        _configService.Save();
        SetStatusBarMessage(OperationsTranslations.ForLanguage(_uiLanguage)["miningFilterSaved"]);
    }

    private void BtnResetMiningSession_Click(object sender, RoutedEventArgs e)
    {
        _fileWatcher.ResetMiningSession();
    }

    private IReadOnlyList<MassacreStackItem>? _lastMassacreStacksSource;
    private string? _lastMassacreLang;

    private void UpdateTargetAndCombatUi(ShipState s)
    {
        var flight = FlightTranslations.ForLanguage(_uiLanguage);
        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;

        if (TargetShipCard is not null && TxtTargetHeader is not null && TxtTargetStatus is not null && TxtTargetVitals is not null)
        {
            if (s.CurrentTarget is { } t && !string.IsNullOrWhiteSpace(t.Ship))
            {
                TargetShipCard.Visibility = Visibility.Visible;
                string rankPart = string.IsNullOrWhiteSpace(t.PilotRank) ? "" : $" [{t.PilotRank}]";
                string pilotPart = string.IsNullOrWhiteSpace(t.PilotName) ? "" : $" · {t.PilotName}{rankPart}";
                TxtTargetHeader.Text = $"{t.Ship}{pilotPart}";

                string legalBadge = t.IsWanted
                    ? flight["targetWanted"]
                    : string.IsNullOrWhiteSpace(t.LegalStatus) ? flight["targetClean"] : t.LegalStatus;
                string bountyPart = t.Bounty > 0
                    ? $" · {string.Format(culture, flight["targetBounty"], t.Bounty)}"
                    : "";
                string factionPart = string.IsNullOrWhiteSpace(t.Faction) ? "" : $" · {t.Faction}";
                TxtTargetStatus.Text = $"{legalBadge}{bountyPart}{factionPart}";
                TxtTargetStatus.SetResourceReference(
                    TextBlock.ForegroundProperty,
                    t.IsWanted ? "HudDangerBrush" : "HudTextBrush");

                string shText = t.ShieldHealth.HasValue ? $"{t.ShieldHealth.Value.ToString("0.0", culture)}%" : "—";
                string huText = t.HullHealth.HasValue ? $"{t.HullHealth.Value.ToString("0.0", culture)}%" : "—";
                string vitals = string.Format(culture, flight["targetShieldHull"], shText, huText);
                if (!string.IsNullOrWhiteSpace(t.Subsystem))
                {
                    string subHealth = t.SubsystemHealth.HasValue ? $"{t.SubsystemHealth.Value.ToString("0.0", culture)}%" : "—";
                    vitals += $" · {string.Format(culture, flight["targetSubsystem"], t.Subsystem, subHealth)}";
                }
                TxtTargetVitals.Text = vitals;
            }
            else
            {
                TargetShipCard.Visibility = Visibility.Collapsed;
            }
        }

        if (TxtCombatSessionStats is not null && GridCombatFactions is not null)
        {
            var combat = s.CombatSession;
            TxtCombatSessionStats.Text = string.Format(
                culture,
                ops["combatSessionSummary"],
                combat.TotalKills,
                combat.PendingCredits,
                combat.CreditsPerHour);
            if (!ReferenceEquals(GridCombatFactions.ItemsSource, combat.ByFaction))
                GridCombatFactions.ItemsSource = combat.ByFaction;
        }

        if (TxtMassacreSummary is not null && GridMassacreStacks is not null &&
            (!ReferenceEquals(_lastMassacreStacksSource, s.MassacreStacks) ||
             !string.Equals(_lastMassacreLang, _uiLanguage, StringComparison.Ordinal)))
        {
            _lastMassacreStacksSource = s.MassacreStacks;
            _lastMassacreLang = _uiLanguage;

            if (s.MassacreStacks.Count == 0)
            {
                TxtMassacreSummary.Text = ops["massacreEmpty"];
            }
            else
            {
                int totalMissions = s.MassacreStacks.Sum(static m => m.MissionCount);
                int effectiveKills = s.MassacreStacks.GroupBy(static m => m.TargetFaction, StringComparer.OrdinalIgnoreCase)
                    .Sum(static g => g.Max(static x => x.RequiredKills));
                long totalReward = s.MassacreStacks.Sum(static m => m.TotalReward);
                TxtMassacreSummary.Text = string.Format(
                    culture,
                    ops["massacreSummary"],
                    totalMissions,
                    effectiveKills,
                    totalReward);
            }

            if (!ReferenceEquals(GridMassacreStacks.ItemsSource, s.MassacreStacks))
                GridMassacreStacks.ItemsSource = s.MassacreStacks;
        }
    }

    private void BtnResetCombatSession_Click(object sender, RoutedEventArgs e)
    {
        _fileWatcher.ResetCombatSession();
    }

    private async void ChkAutoContextDeck_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Toggle Auto-Context Deck", async () =>
        {
            if (_suppressEvents)
                return;
            _configService.Current.AutoContextDeck = ChkAutoContextDeck.IsChecked == true;
            _configService.Save();
            if (_configService.Current.AutoContextDeck)
                RefreshDesktopDeckLiveStatesIfVisible(_fileWatcher.State);
            await _webServer.BroadcastStateAsync();
        });

    private void UpdateSurfaceNavigationUi(ShipState s)
    {
        if (TxtSurfaceLiveCoords is null || TxtSurfaceGuidance is null || GridSurfaceEvents is null)
            return;

        var flight = FlightTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;
        TxtSurfaceLiveCoords.Text = s.HasLatLong
            ? $"{(string.IsNullOrWhiteSpace(s.BodyName) ? s.CurrentSystem : s.BodyName)} · LAT: {s.Latitude.ToString("0.0000", culture)}° · LON: {s.Longitude.ToString("0.0000", culture)}° · ALT: {s.Altitude.ToString("0.0", culture)} m · {flight["heading"]}: {s.Heading.ToString("0", culture)}°"
            : flight["noSurface"];

        if (!ReferenceEquals(GridSurfaceEvents.ItemsSource, s.RecentSurfaceEvents))
            GridSurfaceEvents.ItemsSource = s.RecentSurfaceEvents;

        UpdateSurfaceGuidance(s);
    }

    private void UpdateSurfaceGuidance(ShipState s)
    {
        if (TxtSurfaceGuidance is null || TxtTargetLat is null || TxtTargetLon is null)
            return;

        var flight = FlightTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;
        if (!double.TryParse(TxtTargetLat.Text.Trim().Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double targetLat) ||
            !double.TryParse(TxtTargetLon.Text.Trim().Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double targetLon) ||
            !double.IsFinite(targetLat) || targetLat < -90.0 || targetLat > 90.0 ||
            !double.IsFinite(targetLon) || targetLon < -180.0 || targetLon > 180.0)
        {
            if (TxtSurfaceCompassTape is not null)
                TxtSurfaceCompassTape.Visibility = Visibility.Collapsed;
            SurfaceHsiCompass?.Update(s.HasLatLong ? s.Heading : null, null, "", flight);
            TxtSurfaceGuidance.Text = flight["surfaceGuidancePrompt"];
            return;
        }

        if (!s.HasLatLong)
        {
            if (TxtSurfaceCompassTape is not null)
                TxtSurfaceCompassTape.Visibility = Visibility.Collapsed;
            SurfaceHsiCompass?.Update(null, null, "", flight);
            TxtSurfaceGuidance.Text = flight["noSurface"];
            return;
        }

        var solution = SurfaceNavigationService.Compute(s.Latitude, s.Longitude, s.Heading, targetLat, targetLon, s.PlanetRadius);
        if (TxtSurfaceCompassTape is not null)
        {
            TxtSurfaceCompassTape.Text = $"{solution.SteeringArrow}  {solution.CompassTape}";
            TxtSurfaceCompassTape.Visibility = Visibility.Visible;
        }

        string distDisplay = SurfaceNavigationService.FormatDistance(solution.DistanceMeters);
        SurfaceHsiCompass?.Update(s.Heading, solution.BearingDegrees, distDisplay, flight);
        TxtSurfaceGuidance.Text = $"{solution.SteeringArrow} " + string.Format(culture, flight["surfaceGuidanceResult"], solution.BearingDegrees.ToString("0", culture), distDisplay);
    }

    private void BtnTargetLastExoSample_Click(object sender, RoutedEventArgs e)
    {
        var tracker = _fileWatcher.State.ExobiologyTracker;
        if (tracker?.LastSampleLatitude is double lat && tracker.LastSampleLongitude is double lon)
        {
            TxtTargetLat.Text = lat.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);
            TxtTargetLon.Text = lon.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);
            UpdateSurfaceGuidance(_fileWatcher.State);
            return;
        }
        SetStatusBarMessage(FlightTranslations.ForLanguage(_uiLanguage)["noExoSampleCoords"]);
    }

    private IReadOnlyList<MissionItem>? _lastMissionsGroupedSource;
    private IReadOnlyList<CargoItem>? _lastMissionsCargoSource;
    private string? _lastMissionsGroupedLang;

    /// <summary>
    /// Displays active missions grouped by destination star system and warns about missing delivery cargo.
    /// </summary>
    private void UpdateMissionsGroupedSummary(ShipState s)
    {
        if (TxtMissionsGroupedSummary is null || TxtMissionsCargoWarning is null)
            return;

        if (ReferenceEquals(_lastMissionsGroupedSource, s.ActiveMissions) &&
            ReferenceEquals(_lastMissionsCargoSource, s.CargoInventory) &&
            string.Equals(_lastMissionsGroupedLang, _uiLanguage, StringComparison.Ordinal))
            return;

        _lastMissionsGroupedSource = s.ActiveMissions;
        _lastMissionsCargoSource = s.CargoInventory;
        _lastMissionsGroupedLang = _uiLanguage;

        if (s.ActiveMissions.Count == 0)
        {
            TxtMissionsGroupedSummary.Visibility = Visibility.Collapsed;
            TxtMissionsCargoWarning.Visibility = Visibility.Collapsed;
            return;
        }

        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;

        var groups = s.ActiveMissions
            .Where(static m => !string.IsNullOrWhiteSpace(m.DestinationSystem))
            .GroupBy(static m => m.DestinationSystem, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(static g => g.Count())
            .ThenByDescending(static g => g.Sum(static m => m.Reward ?? 0))
            .Take(5)
            .Select(g =>
            {
                long totalCr = g.Sum(static m => m.Reward ?? 0);
                int tons = g.Where(static m => !string.IsNullOrWhiteSpace(m.Commodity) && m.Count.HasValue).Sum(static m => m.Count!.Value);
                string crText = totalCr >= 1_000_000 ? $"{(totalCr / 1_000_000.0).ToString("0.0", culture)}M CR" : $"{totalCr.ToString("N0", culture)} CR";
                return tons > 0 ? $"{g.Key} ({g.Count()} · {crText} · {tons} t)" : $"{g.Key} ({g.Count()} · {crText})";
            })
            .ToList();

        if (groups.Count > 0)
        {
            TxtMissionsGroupedSummary.Text = string.Format(ops["missionsBySystem"], string.Join("  |  ", groups));
            TxtMissionsGroupedSummary.Visibility = Visibility.Visible;
        }
        else
        {
            TxtMissionsGroupedSummary.Visibility = Visibility.Collapsed;
        }

        // Check if active commodity haulage missions require more tons than currently carried.
        var requiredByCommodity = s.ActiveMissions
            .Where(static m => !string.IsNullOrWhiteSpace(m.Commodity) && m.Count is > 0 && m.PassengerMission != true)
            .GroupBy(static m => m.Commodity.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.Key, Required: g.Sum(static m => m.Count!.Value)))
            .ToList();

        var missing = new List<string>();
        foreach (var req in requiredByCommodity)
        {
            int carried = s.CargoInventory
                .Where(c => EliteFileWatcherService.CommodityMatches(c.Name, c.DisplayName, req.Name))
                .Sum(static c => c.Count);
            if (carried < req.Required)
                missing.Add($"{req.Name} ({carried}/{req.Required} t)");
        }

        if (missing.Count > 0)
        {
            TxtMissionsCargoWarning.Text = string.Format(ops["missionsMissingCargo"], string.Join(", ", missing.Take(4)));
            TxtMissionsCargoWarning.Visibility = Visibility.Visible;
        }
        else
        {
            TxtMissionsCargoWarning.Visibility = Visibility.Collapsed;
        }
    }

    private IReadOnlyList<CargoItem>? _lastTradeCargoSource;
    private IReadOnlyList<MarketCommodityItem>? _lastTradeMarketSource;
    private IReadOnlyList<ColonisationResourceItem>? _lastTradeColSource;
    private int _lastTradeColCount = -1;
    private string? _lastTradeLang;

    /// <summary>
    /// Cross-references carried cargo against the current station market, colonisation needs, and Fleet Carrier cargo.
    /// </summary>
    private void UpdateCargoTradeProfitUi(ShipState s)
    {
        if (TxtCargoTradeProfitSummary is null)
            return;

        var marketItems = s.Market?.Items;
        var colResources = s.Colonisation?.Resources;
        int colCount = colResources?.Count ?? 0;
        if (ReferenceEquals(_lastTradeCargoSource, s.CargoInventory) &&
            ReferenceEquals(_lastTradeMarketSource, marketItems) &&
            ReferenceEquals(_lastTradeColSource, colResources) &&
            _lastTradeColCount == colCount &&
            string.Equals(_lastTradeLang, _uiLanguage, StringComparison.Ordinal))
            return;

        _lastTradeCargoSource = s.CargoInventory;
        _lastTradeMarketSource = marketItems;
        _lastTradeColSource = colResources;
        _lastTradeColCount = colCount;
        _lastTradeLang = _uiLanguage;

        if (s.CargoInventory.Count == 0)
        {
            TxtCargoTradeProfitSummary.Visibility = Visibility.Collapsed;
            return;
        }

        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;
        var notes = new List<string>();

        if (s.Market?.Items is { Count: > 0 })
        {
            long totalSell = 0;
            long totalEstProfit = 0;
            var bestItems = new List<(string Name, long Profit)>();

            foreach (var cargo in s.CargoInventory)
            {
                if (cargo.Count <= 0 || (string.IsNullOrWhiteSpace(cargo.Name) && string.IsNullOrWhiteSpace(cargo.DisplayName)))
                    continue;
                var mkt = s.Market.Items.FirstOrDefault(m =>
                    EliteFileWatcherService.CommodityMatches(m.Name, m.DisplayName, cargo.Name, cargo.DisplayName));
                if (mkt is null || mkt.SellPrice <= 0)
                    continue;

                string label = string.IsNullOrWhiteSpace(cargo.DisplayName) ? cargo.Name : cargo.DisplayName;
                long sellVal = mkt.SellPrice * cargo.Count;
                totalSell += sellVal;
                long unitProfit = mkt.MeanPrice > 0 ? mkt.SellPrice - mkt.MeanPrice : 0;
                if (unitProfit > 0)
                {
                    long p = unitProfit * cargo.Count;
                    totalEstProfit += p;
                    bestItems.Add((label, p));
                }
            }

            if (totalSell > 0)
            {
                string bestStr = bestItems.Count > 0
                    ? " · " + string.Join(", ", bestItems.OrderByDescending(static x => x.Profit).Take(3).Select(x => $"{x.Name} (+{x.Profit.ToString("N0", culture)} CR)"))
                    : "";
                notes.Add(string.Format(culture, ops["cargoMarketSummary"], totalSell.ToString("N0", culture), totalEstProfit.ToString("N0", culture), bestStr));
            }
        }

        if (s.Colonisation?.Resources is { Count: > 0 })
        {
            var colMatches = s.CargoInventory
                .Where(c => s.Colonisation.Resources.Any(r =>
                    r.RequiredAmount > r.ProvidedAmount &&
                    EliteFileWatcherService.CommodityMatches(r.Name, r.DisplayName, c.Name, c.DisplayName)))
                .Select(static c => $"{(string.IsNullOrWhiteSpace(c.DisplayName) ? c.Name : c.DisplayName)} ({c.Count} t)")
                .ToList();
            if (colMatches.Count > 0)
                notes.Add(string.Format(ops["cargoColonisationMatches"], string.Join(", ", colMatches)));
        }

        if (notes.Count > 0)
        {
            TxtCargoTradeProfitSummary.Text = string.Join("  |  ", notes);
            TxtCargoTradeProfitSummary.Visibility = Visibility.Visible;
        }
        else
        {
            TxtCargoTradeProfitSummary.Visibility = Visibility.Collapsed;
        }
    }

    private string? _lastWishlistSignature;
    private IReadOnlyList<MaterialItem>? _lastWishlistMatsSource;
    private IReadOnlyList<BackpackItem>? _lastWishlistBackpackSource;
    private IReadOnlyList<BackpackItem>? _lastWishlistLockerSource;
    private string? _lastWishlistLang;

    /// <summary>
    /// Refreshes the Engineering Blueprint Wishlist grid against live ship and Odyssey material inventories.
    /// </summary>
    private void UpdateEngineeringWishlistUi(ShipState s)
    {
        if (GridEngineeringWishlist is null || TxtEngineeringWishlistSummary is null)
            return;

        if (_lastWishlistSignature is not null &&
            ReferenceEquals(_lastWishlistMatsSource, s.MaterialsInventory) &&
            ReferenceEquals(_lastWishlistBackpackSource, s.BackpackInventory) &&
            ReferenceEquals(_lastWishlistLockerSource, s.ShipLockerInventory) &&
            string.Equals(_lastWishlistLang, _uiLanguage, StringComparison.Ordinal))
            return;

        _lastWishlistMatsSource = s.MaterialsInventory;
        _lastWishlistBackpackSource = s.BackpackInventory;
        _lastWishlistLockerSource = s.ShipLockerInventory;
        _lastWishlistLang = _uiLanguage;

        List<string> selected;
        lock (ConfigService.StateSyncRoot)
        {
            selected = _configService.Current.EngineeringWishlistBlueprints?.ToList() ?? new List<string>();
        }
        var rows = EngineeringWishlistService.Evaluate(selected, s);
        string signature = $"{_uiLanguage}|{string.Join(",", selected)}|{string.Join(";", rows.Select(static r => $"{r.MaterialName}:{r.Owned}/{r.Required}"))}";
        if (string.Equals(_lastWishlistSignature, signature, StringComparison.Ordinal))
            return;

        _lastWishlistSignature = signature;
        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        GridEngineeringWishlist.ItemsSource = rows;

        if (selected.Count == 0)
        {
            TxtEngineeringWishlistSummary.Text = ops["wishlistEmpty"];
            return;
        }

        int ready = rows.Count(static r => r.Missing == 0);
        int missing = rows.Count - ready;
        TxtEngineeringWishlistSummary.Text = string.Format(ops["wishlistProgress"], selected.Count, ready, rows.Count, missing);
    }

    private void BtnAddBlueprintToWishlist_Click(object sender, RoutedEventArgs e)
    {
        if (CmbEngineeringBlueprint?.SelectedValue is not string bpId || string.IsNullOrWhiteSpace(bpId))
            return;
        bool added = false;
        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.EngineeringWishlistBlueprints ??= new List<string>();
            if (!_configService.Current.EngineeringWishlistBlueprints.Contains(bpId, StringComparer.OrdinalIgnoreCase))
            {
                _configService.Current.EngineeringWishlistBlueprints.Add(bpId);
                added = true;
            }
        }
        if (added)
            _configService.Save();
        _lastWishlistSignature = null;
        UpdateEngineeringWishlistUi(_fileWatcher.State);
        ObserveBackgroundTask("Wishlist Broadcast", _webServer.BroadcastStateAsync());
    }

    private void BtnClearWishlist_Click(object sender, RoutedEventArgs e)
    {
        bool cleared;
        lock (ConfigService.StateSyncRoot)
        {
            cleared = (_configService.Current.EngineeringWishlistBlueprints?.Count ?? 0) > 0;
            _configService.Current.EngineeringWishlistBlueprints?.Clear();
        }
        if (cleared)
            _configService.Save();
        _lastWishlistSignature = null;
        UpdateEngineeringWishlistUi(_fileWatcher.State);
        ObserveBackgroundTask("Wishlist Clear Broadcast", _webServer.BroadcastStateAsync());
    }

    private async void BtnWishlistFindTrader_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Find Material Trader", async () =>
        {
            var s = _fileWatcher.State;
            if (s.StarPos is not { Length: 3 })
            {
                SetStatusBarMessage(FlightTranslations.ForLanguage(_uiLanguage)["spanshServicesEmpty"]);
                return;
            }

            BtnWishlistFindTrader.IsEnabled = false;
            try
            {
                var (_, results, _) = await _spanshSystemDataService.SearchNearestServicesAsync("material_trader", s.CurrentSystem, s.StarPos);
                if (results.Count > 0)
                {
                    var best = results[0];
                    CopySystemToClipboard(best.SystemName);
                    SetStatusBarMessage($"Material Trader: {best.SystemName} / {best.StationName} ({best.DistanceDisplay})");
                }
                else
                {
                    SetStatusBarMessage(FlightTranslations.ForLanguage(_uiLanguage)["spanshServicesEmpty"]);
                }
            }
            finally
            {
                BtnWishlistFindTrader.IsEnabled = true;
            }
        });

    private void SurfaceTarget_TextChanged(object sender, TextChangedEventArgs e) =>
        UpdateSurfaceGuidance(_fileWatcher.State);

    private void RefreshSurfaceBookmarksUi()
    {
        if (GridSurfaceBookmarks is null)
            return;
        List<SurfaceBookmarkItem>? snapshot;
        lock (ConfigService.StateSyncRoot)
        {
            snapshot = _configService.Current.SurfaceBookmarks?.ToList();
        }
        GridSurfaceBookmarks.ItemsSource = null;
        GridSurfaceBookmarks.ItemsSource = snapshot;
    }

    private void BtnSaveSurfaceBookmark_Click(object sender, RoutedEventArgs e)
    {
        var s = _fileWatcher.State;
        if (!s.HasLatLong)
            return;

        string label = TxtBookmarkLabel.Text.Trim();
        if (string.IsNullOrWhiteSpace(label))
            label = string.IsNullOrWhiteSpace(s.BodyName) ? s.CurrentSystem : s.BodyName;

        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.SurfaceBookmarks ??= new List<SurfaceBookmarkItem>();
            _configService.Current.SurfaceBookmarks.Insert(0, new SurfaceBookmarkItem
            {
                SystemName = s.CurrentSystem,
                BodyName = s.BodyName,
                Label = label,
                Latitude = s.Latitude,
                Longitude = s.Longitude,
                CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm")
            });
        }
        _configService.Save();
        TxtBookmarkLabel.Text = "";
        RefreshSurfaceBookmarksUi();
    }

    private void BtnNavigateBookmark_Click(object sender, RoutedEventArgs e)
    {
        if (GridSurfaceBookmarks.SelectedItem is not SurfaceBookmarkItem bookmark)
            return;

        TxtTargetLat.Text = bookmark.Latitude.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);
        TxtTargetLon.Text = bookmark.Longitude.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);
        UpdateSurfaceGuidance(_fileWatcher.State);
    }

    private void BtnDeleteSurfaceBookmark_Click(object sender, RoutedEventArgs e)
    {
        if (GridSurfaceBookmarks.SelectedItem is not SurfaceBookmarkItem bookmark)
            return;

        bool removed;
        lock (ConfigService.StateSyncRoot)
        {
            removed = _configService.Current.SurfaceBookmarks?.Remove(bookmark) ?? false;
        }
        if (removed)
            _configService.Save();
        RefreshSurfaceBookmarksUi();
    }

    private void UpdateCopilotTacticalUi(
        ShipState s,
        IReadOnlyDictionary<string, string> flight,
        System.Globalization.CultureInfo culture)
    {
        var items = new List<string>();
        if (!string.IsNullOrWhiteSpace(s.JumpTargetSystem))
        {
            string starNote = s.JumpTargetIsHazardous
                ? flight["copilotJumpHazard"]
                : s.JumpTargetIsScoopable
                    ? flight["copilotJumpScoopable"]
                    : flight["copilotJumpNonScoopable"];
            items.Add(string.Format(culture, flight["copilotJumpTarget"], s.JumpTargetSystem, s.JumpTargetStarClass, starNote));
        }

        if (s.ApproachBodyGravityG is >= 1.5)
            items.Add(string.Format(culture, flight["copilotHighGravity"], s.ApproachBodyGravityG.Value.ToString("0.0", culture)));

        if (s.HasLimpetController)
        {
            items.Add(s.LimpetCount == 0
                ? flight["copilotNoLimpets"]
                : string.Format(culture, flight["copilotLimpets"], s.LimpetCount));
        }

        if (s.FsdHealthPercent is double fsd)
        {
            if (fsd < 80)
                items.Add(string.Format(culture, flight["copilotFsdWear"], Math.Round(fsd)));
            else if (s.IsFsdSupercharged)
                items.Add(string.Format(culture, flight["copilotFsdSupercharged"], Math.Round(fsd)));
        }

        if (s.SupercruiseOverdriveActive)
            items.Add(flight["copilotScoActive"]);

        if (!s.Docked && !s.Landed && !s.Supercruise && s.HasStatusTelemetry)
        {
            var blockers = new List<string>();
            if (s.LandingGearDown) blockers.Add(flight["gear"]);
            if (s.CargoScoopDeployed) blockers.Add(flight["scoop"]);
            if (s.HardpointsDeployed) blockers.Add(flight["hardpoints"]);
            if (blockers.Count > 0)
                items.Add(string.Format(culture, flight["copilotBlockers"], string.Join(", ", blockers)));
        }

        TxtCopilotTacticalStatus.Text = items.Count == 0
            ? flight["copilotNominal"]
            : string.Join("  ·  ", items);
    }

    private static readonly SolidColorBrush CockpitAlertCardBackgroundBrush = CreateFrozenBrush(System.Windows.Media.Color.FromArgb(65, 255, 46, 76));
    private static readonly SolidColorBrush CockpitInactiveCardBorderBrush = CreateFrozenBrush(System.Windows.Media.Color.FromArgb(45, 255, 255, 255));

    private static SolidColorBrush CreateFrozenBrush(System.Windows.Media.Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private void RenderCockpitSystemCards(ShipState s)
    {
        var accentBrush = (System.Windows.Media.Brush)FindResource("HudAccentBrush");
        var dimBrush = (System.Windows.Media.Brush)FindResource("HudAccentDimBrush");
        var dangerBrush = (System.Windows.Media.Brush)FindResource("HudDangerBrush");
        var mutedBrush = (System.Windows.Media.Brush)FindResource("HudMutedBrush");
        var panelAltBrush = (System.Windows.Media.Brush)FindResource("HudPanelAltBrush");
        var key = (s.RawFlags, _desktopFontScale, accentBrush, dimBrush, dangerBrush, mutedBrush, panelAltBrush);
        if (_cockpitCardsKey == key) return;
        _cockpitCardsKey = key;
        var flight = FlightTranslations.ForLanguage(_uiLanguage);

        var items = new (string Title, string Icon, bool Active, bool IsAlert)[]
        {
            (flight["gear"], "🛬", s.LandingGearDown, false),
            (flight["lights"], "💡", s.LightsOn, false),
            (flight["nightVision"], "👁", s.NightVision, false),
            (flight["scoop"], "📦", s.CargoScoopDeployed, false),
            (flight["hardpoints"], "⚔", s.HardpointsDeployed, false),
            (flight["supercruiseStatus"], "🚀", s.Supercruise, false),
            (flight["flightAssist"], "🔄", s.FlightAssistOff, true),
            (flight["analysisMode"], "🎛", s.AnalysisMode, false),
            (flight["silentRunning"], "🔇", s.SilentRunning, true),
            (flight["shieldsOnline"], "🛡", s.ShieldsUp, false),
            (flight["massLock"], "⚓", s.FsdMassLocked, true),
            (flight["overheating"], "🔥", s.OverHeating, true)
        };

        CockpitSystemsGrid.Children.Clear();

        foreach (var item in items)
        {
            var card = new Border
            {
                Margin = new Thickness(5),
                Padding = new Thickness(10, 12, 10, 12),
                BorderThickness = new Thickness(1),
                Background = item.Active
                    ? (item.IsAlert ? CockpitAlertCardBackgroundBrush : dimBrush)
                    : panelAltBrush,
                BorderBrush = item.Active
                    ? (item.IsAlert ? dangerBrush : accentBrush)
                    : CockpitInactiveCardBorderBrush
            };

            var sp = new StackPanel { HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch };
            sp.Children.Add(new TextBlock
            {
                Text = $"{item.Icon}  {item.Title}",
                FontWeight = FontWeights.Bold,
                FontSize = 12,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch,
                TextAlignment = System.Windows.TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Foreground = item.Active ? (item.IsAlert ? dangerBrush : accentBrush) : System.Windows.Media.Brushes.White
            });
            sp.Children.Add(new TextBlock
            {
                Text = item.Active ? $"● {flight["active"]}" : $"○ {flight["inactive"]}",
                FontSize = 10.5,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 5, 0, 4),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch,
                TextAlignment = System.Windows.TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Foreground = item.Active ? (item.IsAlert ? dangerBrush : accentBrush) : mutedBrush
            });
            card.Child = sp;
            CockpitSystemsGrid.Children.Add(card);
        }

        ApplyDesktopFontScale(_desktopFontScale, CockpitSystemsGrid);
    }

    private async void BtnAction_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Action", async () =>
        {
            if (sender is FrameworkElement el && el.Tag is string actionId && !string.IsNullOrEmpty(actionId))
            {
                AudioPlaybackHelper.PlayDeckClickSfx(_configService.Current);
                var radioRes = await _cockpitRadio.TryHandleDeckActionAsync(actionId);
                if (radioRes.Handled)
                {
                    SetStatusBarMessage(radioRes.Success ? $"✓ [{DateTime.Now:HH:mm:ss}] {radioRes.Message}" : $"⚠ [{DateTime.Now:HH:mm:ss}] {radioRes.Message}");
                    return;
                }
                var (success, message) = await _inputSimulator.ExecuteActionAsync(actionId);
                SetStatusBarMessage(success ? $"✓ [{DateTime.Now:HH:mm:ss}] {message}" : $"⚠ [{DateTime.Now:HH:mm:ss}] {message}");
            }
        });

    private bool _switchingView;

    private void NavRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (ViewDashboard == null || _switchingView) return;
        if (sender is System.Windows.Controls.RadioButton rb && rb.Tag is string tagStr && int.TryParse(tagStr, out int idx))
        {
            SwitchView(idx);
        }
    }

    private void SwitchView(int index)
    {
        if (_switchingView) return;
        _switchingView = true;
        try
        {
        ViewDashboard.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        ViewCockpit.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        ViewNavigation.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        ViewOperations.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
        ViewInventory.Visibility = index == 4 ? Visibility.Visible : Visibility.Collapsed;
        ViewActivity.Visibility = index == 5 ? Visibility.Visible : Visibility.Collapsed;
        ViewControls.Visibility = index == 6 ? Visibility.Visible : Visibility.Collapsed;
        ViewConfig.Visibility = index == 7 ? Visibility.Visible : Visibility.Collapsed;

        NavDashboard.IsChecked = index == 0;
        NavCockpit.IsChecked = index == 1;
        NavNavigation.IsChecked = index == 2;
        NavOperations.IsChecked = index == 3;
        NavInventory.IsChecked = index == 4;
        NavActivity.IsChecked = index == 5;
        NavControls.IsChecked = index == 6;
        NavConfig.IsChecked = index == 7;
        BuildSectionNavigation(index);

        FrameworkElement activeView = index switch
        {
            0 => ViewDashboard,
            1 => ViewCockpit,
            2 => ViewNavigation,
            3 => ViewOperations,
            4 => ViewInventory,
            5 => ViewActivity,
            6 => ViewControls,
            7 => ViewConfig,
            _ => ViewDashboard
        };

        Dispatcher.BeginInvoke(
            new Action(() =>
            {
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                ApplyDesktopFontScale(_desktopFontScale, SectionNavigationPanel);
                ApplyDesktopFontScale(_desktopFontScale, activeView);
            }),
            System.Windows.Threading.DispatcherPriority.Loaded);
        }
        finally
        {
            _switchingView = false;
        }
    }

    private static readonly Dictionary<string, string> SectionIcons = new(StringComparer.Ordinal)
    {
        ["status-resources"] = "🚀",
        ["ship-systems"] = "⚡",
        ["ship-modules"] = "🔧",
        ["on-foot"] = "🧑‍🚀",
        ["combat"] = "⚔️",
        ["current-system"] = "🌌",
        ["route"] = "🧭",
        ["exploration"] = "🔭",
        ["surface-nav"] = "🪐",
        ["carrier"] = "🛸",
        ["spansh-services"] = "🛰️",
        ["missions"] = "📜",
        ["passengers"] = "👥",
        ["mining"] = "⛏️",
        ["colonisation"] = "🏗️",
        ["cargo"] = "📦",
        ["materials"] = "💎",
        ["engineers"] = "⚙️",
        ["backpack"] = "🎒",
        ["market"] = "🏪",
        ["outfitting"] = "🔩",
        ["shipyard"] = "🚢",
        ["ai-copilot"] = "🤖",
        ["galnet"] = "📰",
        ["cockpit-radio"] = "📻",
        ["exploration-milestones"] = "🏆",
        ["journal"] = "📖",
        ["commander-profile"] = "🪪",
        ["interface"] = "🎨",
        ["paths"] = "📂",
        ["web-server"] = "🌐",
        ["integrations"] = "🔌",
        ["ai-settings"] = "🤖",
        ["voice-audio"] = "🔊",
        ["alerts"] = "🚨",
        ["deck-editor"] = "🎛️",
        ["diagnostics"] = "🩺",
        ["about"] = "ℹ️"
    };

    private void BuildSectionNavigation(int viewIndex, bool preserveSelection = false)
    {
        var previousSection = preserveSelection
            ? SectionNavigationItems.Children.OfType<System.Windows.Controls.Button>()
                .Select(button => button.Tag as FrameworkElement)
                .FirstOrDefault(element => element?.Visibility == Visibility.Visible)
            : null;
        SectionNavigationItems.Children.Clear();
        if (viewIndex == 6)
        {
            BuildBindingCategoryNavigation();
            return;
        }

        if (viewIndex == 0)
        {
            DashboardSummarySection.Visibility = Visibility.Visible;
            DashboardOverviewSection.Visibility = Visibility.Visible;
            SectionNavigationPanel.Visibility = Visibility.Collapsed;
            TxtActiveSectionTitle.Visibility = Visibility.Collapsed;
            return;
        }

        var text = SectionTranslations.ForLanguage(_uiLanguage);
        (string Key, FrameworkElement Element)[] sections = viewIndex switch
        {
            1 => new[]
            {
                ("status-resources", (FrameworkElement)CockpitResourcesSection),
                ("ship-systems", CockpitSystemsSection),
                ("ship-modules", CockpitModulesSection),
                ("on-foot", CockpitOnFootSection),
                ("combat", OperationsCombatSection)
            },
            2 => new[]
            {
                ("current-system", (FrameworkElement)NavigationSystemSection),
                ("route", NavigationRouteSection),
                ("exploration", NavigationBodiesSection),
                ("surface-nav", NavigationSurfaceSection),
                ("carrier", NavigationCarrierSection),
                ("spansh-services", NavigationSpanshServicesSection)
            },
            3 => new[]
            {
                ("missions", (FrameworkElement)OperationsMissionsSection),
                ("passengers", OperationsPassengersSection),
                ("mining", OperationsMiningSection),
                ("colonisation", ActivityColonisationSection)
            },
            4 => new[]
            {
                ("cargo", (FrameworkElement)OperationsCargoSection),
                ("materials", OperationsMaterialsSection),
                ("engineers", OperationsEngineersSection),
                ("backpack", OperationsBackpackSection),
                ("market", OperationsMarketSection),
                ("outfitting", OperationsOutfittingSection),
                ("shipyard", OperationsShipyardSection)
            },
            5 => new[]
            {
                ("ai-copilot", (FrameworkElement)ActivityAiSection),
                ("galnet", ActivityGalnetSection),
                ("cockpit-radio", ActivityRadioSection),
                ("exploration-milestones", ActivityMilestonesSection),
                ("journal", ActivityJournalSection),
                ("commander-profile", ActivityProfileSection)
            },
            7 => new[]
            {
                ("interface", (FrameworkElement)ConfigInterfaceSection),
                ("paths", ConfigPathsSection),
                ("web-server", ConfigWebSection),
                ("integrations", ConfigIntegrationsSection),
                ("ai-settings", ConfigAiSection),
                ("voice-audio", ConfigVoiceSection),
                ("alerts", ConfigAlertsSection),
                ("deck-editor", ConfigDeckEditorSection),
                ("diagnostics", ConfigDiagnosticsSection),
                ("about", ConfigAboutSection),
            },
            _ => Array.Empty<(string, FrameworkElement)>()
        };

        SectionNavigationPanel.Visibility = sections.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        TxtActiveSectionTitle.Visibility = sections.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (sections.Length <= 1)
            return;

        bool hasPreviousSection = sections.Any(section => ReferenceEquals(section.Element, previousSection));
        for (int i = 0; i < sections.Length; i++)
        {
            var (key, element) = sections[i];
            string title = text[key];
            string icon = SectionIcons.TryGetValue(key, out string? mapped) ? mapped : "•";
            bool selected = hasPreviousSection ? ReferenceEquals(element, previousSection) : i == 0;
            element.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            if (selected)
                TxtActiveSectionTitle.Text = title.ToUpper(UiCulture);

            var button = new System.Windows.Controls.Button
            {
                Content = icon,
                ToolTip = title,
                Language = System.Windows.Markup.XmlLanguage.GetLanguage(_uiLanguage),
                FontFamily = new System.Windows.Media.FontFamily("Segoe UI Emoji, Segoe UI Symbol, Segoe UI"),
                Tag = element,
                Style = (Style)FindResource("HudButtonStyle"),
                MinWidth = 42,
                MinHeight = 40,
                Margin = new Thickness(3, 2, 3, 2),
                Padding = new Thickness(12, 6, 12, 6)
            };
            System.Windows.Automation.AutomationProperties.SetName(button, title);
            button.SetResourceReference(BorderBrushProperty, selected ? "HudAccentBrush" : "HudBorderBrush");
            button.SetResourceReference(ForegroundProperty, selected ? "HudAccentBrush" : "HudMutedBrush");
            button.SetResourceReference(BackgroundProperty, selected ? "HudAccentDimBrush" : "HudPanelAltBrush");
            button.Click += SectionNavigationButton_Click;
            SectionNavigationItems.Children.Add(button);
        }
    }

    private void BuildBindingCategoryNavigation()
    {
        SectionNavigationItems.Children.Clear();
        TxtActiveSectionTitle.Visibility = Visibility.Collapsed;

        bool hideUnassigned = ChkHideUnassignedBindings.IsChecked == true;
        var resolvedTabs = DeckLayoutService.BuildResolvedTabs(
            _configService.Current, _bindingsService, _fileWatcher.State, _uiLanguage, hideUnassigned);

        SectionNavigationPanel.Visibility = resolvedTabs.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        TxtActiveSectionTitle.Visibility = resolvedTabs.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (resolvedTabs.Count == 0)
        {
            _selectedBindingCategory = null;
            FilterBindingsDeck();
            return;
        }

        if (_selectedBindingCategory == null ||
            !resolvedTabs.Any(t => string.Equals(t.Id, _selectedBindingCategory, StringComparison.OrdinalIgnoreCase)))
            _selectedBindingCategory = resolvedTabs[0].Id;

        int nonFavNumber = 0;
        for (int i = 0; i < resolvedTabs.Count; i++)
        {
            var tab = resolvedTabs[i];
            string categoryLabel = tab.IsFavoritesTab ? $"★ {tab.Name}" : $"{tab.Icon} {tab.Name}";
            bool isSelected = string.Equals(
                tab.Id, _selectedBindingCategory, StringComparison.OrdinalIgnoreCase);
            if (isSelected)
                TxtActiveSectionTitle.Text = categoryLabel.ToUpper(UiCulture);

            string btnContent = tab.IsFavoritesTab ? "★" : (++nonFavNumber).ToString();
            var button = new System.Windows.Controls.Button
            {
                Content = btnContent,
                ToolTip = categoryLabel,
                Language = System.Windows.Markup.XmlLanguage.GetLanguage(_uiLanguage),
                Tag = tab.Id,
                Style = (Style)FindResource("HudButtonStyle"),
                MinWidth = 38,
                MinHeight = 38,
                Margin = new Thickness(2),
                Padding = new Thickness(10, 5, 10, 5)
            };
            System.Windows.Automation.AutomationProperties.SetName(button, categoryLabel);
            button.SetResourceReference(BorderBrushProperty, isSelected ? "HudAccentBrush" : "HudBorderBrush");
            button.SetResourceReference(ForegroundProperty, isSelected ? "HudAccentBrush" : "HudMutedBrush");
            button.Click += BindingCategoryButton_Click;
            SectionNavigationItems.Children.Add(button);
        }

        FilterBindingsDeck();
    }

    private void BindingCategoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string category })
            return;

        _selectedBindingCategory = category;
        BuildBindingCategoryNavigation();
    }

    private void SectionNavigationButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: FrameworkElement selectedSection })
            return;

        foreach (var button in SectionNavigationItems.Children.OfType<System.Windows.Controls.Button>())
        {
            bool isSelected = ReferenceEquals(button, sender);
            ((FrameworkElement)button.Tag).Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed;
            button.SetResourceReference(BorderBrushProperty, isSelected ? "HudAccentBrush" : "HudBorderBrush");
            button.SetResourceReference(ForegroundProperty, isSelected ? "HudAccentBrush" : "HudMutedBrush");
            button.SetResourceReference(BackgroundProperty, isSelected ? "HudAccentDimBrush" : "HudPanelAltBrush");
            if (isSelected && button.ToolTip is string title)
                TxtActiveSectionTitle.Text = title.ToUpper(UiCulture);
        }

        // Apply the active desktop font scale to the newly visible sub-section because
        // EnumerateVisualElements skips collapsed subtrees during startup and zoom updates.
        ScheduleDesktopFontScale(selectedSection);
    }

    private void TxtSearchBinds_TextChanged(object sender, TextChangedEventArgs e) =>
        DebounceSearch(FilterBindingsDeck);

    private void BtnReloadFiles_Click(object sender, RoutedEventArgs e)
    {
        _bindingsService.ReloadBindings();
        _fileWatcher.RefreshState();
        SetStatusBarMessage($"[{DateTime.Now:HH:mm:ss}] {SettingsTranslations.ForLanguage(_uiLanguage)["reloaded"]}");
    }

    private void BtnBrowseJournalFolder_Click(object sender, RoutedEventArgs e)
    {
        string? selected = BrowseForFolder(TxtConfigJournalPath.Text, "browseJournal");
        if (selected is not null && ApplySelectedPaths(selected, _configService.Current.BindingsFolderPath,
            _configService.Current.SelectedBindsFile, reloadBindings: false))
            TxtConfigJournalPath.Text = selected;
    }

    private void BtnBrowseBindingsFolder_Click(object sender, RoutedEventArgs e)
    {
        string? selected = BrowseForFolder(TxtConfigBindingsPath.Text, "browseBindings");
        if (selected is null)
            return;
        string profile = string.Equals(selected, _configService.Current.BindingsFolderPath, StringComparison.OrdinalIgnoreCase)
            ? _configService.Current.SelectedBindsFile : "";
        if (ApplySelectedPaths(_configService.Current.JournalFolderPath, selected, profile, reloadBindings: true))
            TxtConfigBindingsPath.Text = selected;
    }

    private string? BrowseForFolder(string currentPath, string descriptionKey)
    {
        using var dialog = new Forms.FolderBrowserDialog
        {
            Description = SettingsTranslations.ForLanguage(_uiLanguage)[descriptionKey],
            SelectedPath = Directory.Exists(currentPath)
                ? currentPath
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        return dialog.ShowDialog() == Forms.DialogResult.OK ? dialog.SelectedPath : null;
    }

    private void BtnBrowseBindsProfile_Click(object sender, RoutedEventArgs e)
    {
        string selectedFile = TxtConfigSelectedBindsFile.Text.Trim();
        string bindsFolder = TxtConfigBindingsPath.Text.Trim();
        string initialDirectory = File.Exists(selectedFile)
            ? Path.GetDirectoryName(selectedFile)!
            : Directory.Exists(bindsFolder) ? bindsFolder : "";

        using var dialog = new Forms.OpenFileDialog
        {
            Title = SettingsTranslations.ForLanguage(_uiLanguage)["browseProfile"],
            Filter = "Elite Dangerous bindings (*.binds)|*.binds|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
            InitialDirectory = initialDirectory,
            FileName = File.Exists(selectedFile) ? selectedFile : ""
        };
        if (dialog.ShowDialog() != Forms.DialogResult.OK)
            return;

        string? selectedDirectory = Path.GetDirectoryName(dialog.FileName);
        if (string.IsNullOrEmpty(selectedDirectory))
            return;
        if (ApplySelectedPaths(_configService.Current.JournalFolderPath, selectedDirectory, dialog.FileName, reloadBindings: false))
        {
            TxtConfigSelectedBindsFile.Text = dialog.FileName;
            TxtConfigBindingsPath.Text = selectedDirectory;
            _displayedBindsFile = null;
            _bindingsService.ReloadBindings();
        }
    }

    private bool ApplySelectedPaths(string journalFolder, string bindingsFolder, string profile, bool reloadBindings)
    {
        try
        {
            _configService.SetGamePaths(journalFolder, bindingsFolder, profile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
        {
            AppDiagnosticsLogger.Warn("Paths", $"Failed to save game paths: {ex.Message}");
            SetStatusBarMessage($"⚠ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["pathsSaveError"], ex.Message)}");
            return false;
        }
        if (reloadBindings)
            _bindingsService.ReloadBindings();
        SetStatusBarMessage($"✓ {SettingsTranslations.ForLanguage(_uiLanguage)["pathsSaved"]}");
        return true;
    }

    private void BtnOpenWeb_Click(object sender, RoutedEventArgs e) =>
        RunUi("Open Web HUD Browser", () =>
        {
            if (!_webServer.IsRunning)
            {
                var text = SettingsTranslations.ForLanguage(_uiLanguage);
                SetStatusBarMessage($"⚠ {text["webDisabled"]}: {text["webDisabledMessage"]}");
                return;
            }

            string url = $"https://localhost:{_webServer.CurrentPort}";
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        });

    private void BtnCopyWebUrl_Click(object sender, RoutedEventArgs e)
    {
        string url = LstWebUrls.SelectedItem as string ?? $"https://localhost:{_webServer.CurrentPort}";
        if (!string.IsNullOrEmpty(url))
        {
            try
            {
                System.Windows.Clipboard.SetText(url);
                SetStatusBarMessage($"✓ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["urlCopied"], url)}");
            }
            catch (System.Runtime.InteropServices.ExternalException ex)
            {
                SetStatusBarMessage($"⚠ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["clipboardError"], ex.Message)}");
            }
        }
    }

    private void LstWebUrls_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        BtnCopyWebUrl_Click(sender, e);
    }

    private void BtnCopyWebSessionCode_Click(object sender, RoutedEventArgs e)
    {
        if (_webServer.SessionCode is not string code)
            return;
        try
        {
            System.Windows.Clipboard.SetText(code);
            SetStatusBarMessage($"✓ {SettingsTranslations.ForLanguage(_uiLanguage)["sessionCodeCopied"]}");
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            SetStatusBarMessage($"⚠ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["clipboardError"], ex.Message)}");
        }
    }

    private void TxtConfigPort_TextChanged(object sender, TextChangedEventArgs e) =>
        UpdatePendingPortIndicator();

    private async void BtnRegenerateWebCode_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Regenerate Web Session Code", async () =>
        {
            string? newCode = await _webServer.RegenerateSessionCodeAsync();
            if (!string.IsNullOrEmpty(newCode))
            {
                RefreshWebServerUi();
                SetStatusBarMessage($"✓ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["webCodeRegenerated"], newCode)}");
            }
        });

    private async void BtnDisconnectWebClients_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Disconnect Web Clients", async () =>
        {
            int closed = await _webServer.DisconnectAllClientsAsync();
            RefreshWebServerUi();
            SetStatusBarMessage($"✓ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["webDisconnectedCount"], closed)}");
        });

    private async void BtnDisconnectSingleWebClient_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Disconnect Web Client", async () =>
        {
            if (sender is not System.Windows.Controls.Button { Tag: Guid clientId })
                return;
            if (await _webServer.DisconnectClientAsync(clientId))
            {
                RefreshWebServerUi();
                SetStatusBarMessage($"✓ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["webDisconnectedCount"], 1)}");
            }
        });

    private async void BtnBlockWebIp_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Block Web Client IP", async () =>
        {
            if (sender is not System.Windows.Controls.Button { Tag: string ip })
                return;
            if (await _webServer.BlockIpAsync(ip))
            {
                RefreshWebServerUi();
                SetStatusBarMessage($"✓ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["webIpBlockedMsg"], ip)}");
            }
        });

    private void BtnUnblockWebIp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string ip })
            return;
        if (_webServer.UnblockIp(ip))
        {
            RefreshWebServerUi();
            SetStatusBarMessage($"✓ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["webIpUnblockedMsg"], ip)}");
        }
    }

    private void BtnUnblockAllWebIps_Click(object sender, RoutedEventArgs e)
    {
        int count = _webServer.UnblockAllIps();
        if (count > 0)
        {
            RefreshWebServerUi();
            SetStatusBarMessage($"✓ {SettingsTranslations.ForLanguage(_uiLanguage)["webUnblockAll"]} ({count})");
        }
    }

    private void BtnExportWebCertificate_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = "HUDnopy-WebHUD.cer",
            DefaultExt = ".cer",
            Filter = "X.509 Certificate (*.cer)|*.cer|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog() != true)
            return;

        if (_webServer.TryExportCertificateCer(dialog.FileName, out string result))
            SetStatusBarMessage($"✓ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["webCertExported"], result)}");
        else
            SetStatusBarMessage($"⚠ {result}");
    }

    private async void BtnRestartWebServer_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Web Server Restart", () => ApplyWebSettingsAsync(useEditedPort: true));

    private async Task ApplyWebSettingsAsync(bool useEditedPort)
    {
        if (_applyingWebSettings)
            return;
        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        int port = _configService.Current.WebServerPort;
        if (useEditedPort && (!int.TryParse(TxtConfigPort.Text.Trim(), out port) || port < 1024 || port > 65535))
        {
            AppDiagnosticsLogger.Warn("WebHUD", $"Invalid port entered in Settings: '{TxtConfigPort.Text.Trim()}'.");
            SetStatusBarMessage($"⚠ {text["invalidPort"]}: {text["invalidPortMessage"]}");
            return;
        }
        string? mode = CmbWebAccessMode.SelectedValue as string;
        string vpnInterfaceId = CmbWebVpnInterface.SelectedValue as string ?? "";
        if (mode is not ("local" or "open" or "code" or "vpn"))
        {
            SetStatusBarMessage($"⚠ {string.Format(text["webSaveError"], text["webMode"])}");
            return;
        }

        _applyingWebSettings = true;
        CmbWebAccessMode.IsEnabled = false;
        CmbWebVpnInterface.IsEnabled = false;
        BtnRefreshVpnInterfaces.IsEnabled = false;
        BtnRestartWebServer.IsEnabled = false;
        ChkEnableWebServer.IsEnabled = false;
        try
        {
            if (mode == "vpn" && vpnInterfaceId.Length == 0)
            {
                await _webServer.StopAsync();
                SetStatusBarMessage($"⚠ {text["vpnRequired"]}");
                return;
            }
            try
            {
                _configService.SetWebSettings(port, mode, vpnInterfaceId);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
            {
                _suppressEvents = true;
                try { CmbWebAccessMode.SelectedValue = _configService.Current.WebAccessMode; }
                finally { _suppressEvents = false; }
                AppDiagnosticsLogger.Warn("WebHUD", $"Failed to save web settings: {ex.Message}");
                SetStatusBarMessage($"⚠ {string.Format(text["webSaveError"], ex.Message)}");
                return;
            }
            if (_configService.Current.AutoStartWebServer)
                await _webServer.RestartAsync();
            RefreshWebServerUi();
            SetStatusBarMessage(_configService.Current.AutoStartWebServer && !_webServer.IsRunning
                ? $"⚠ {string.Format(text["webError"], _webServer.StatusMessage)}"
                : $"✓ {string.Format(text[_webServer.IsRunning ? "webRestarted" : "portSaved"], port)}");
        }
        finally
        {
            CmbWebAccessMode.IsEnabled = true;
            CmbWebVpnInterface.IsEnabled = true;
            BtnRefreshVpnInterfaces.IsEnabled = true;
            BtnRestartWebServer.IsEnabled = true;
            ChkEnableWebServer.IsEnabled = true;
            _applyingWebSettings = false;
        }
    }


    private sealed record FilterOption(string Key, string Label)
    {
        public override string ToString() => Label;
    }

    private static string CategoryKey(string? category) => string.IsNullOrWhiteSpace(category) ? "\u0001" : category;
    private static string MarketCategoryKey(MarketCommodityItem item) =>
        CategoryKey(string.IsNullOrWhiteSpace(item.Category) ? item.DisplayCategory : item.Category);

    private void UpdateFilterCategories(System.Windows.Controls.ComboBox selector, IEnumerable<FilterOption> categories)
    {
        string selected = selector.SelectedValue as string ?? "";
        var oldOption = selector.SelectedItem as FilterOption;
        var options = categories.GroupBy(option => option.Key, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(option => option.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (selected.Length > 0 && options.All(option => option.Key != selected) && oldOption is not null)
            options.Add(oldOption);
        options.Insert(0, new FilterOption("", MaterialTranslations.ForLanguage(_uiLanguage)["allCategories"]));
        if (selector.ItemsSource is IEnumerable<FilterOption> current && current.SequenceEqual(options))
            return;
        _updatingTableFilters = true;
        try
        {
            selector.ItemsSource = options;
            selector.SelectedValue = selected;
        }
        finally { _updatingTableFilters = false; }
    }

    private void UpdateMarketUi(ShipState state)
    {
        GridMarket.ItemsSource = state.Market.Items;
        UpdateFilterCategories(CmbMarketCategory, state.Market.Items.Select(item =>
            new FilterOption(MarketCategoryKey(item), string.IsNullOrWhiteSpace(item.DisplayCategory) ? "—" : item.DisplayCategory)));
        ApplyTableFilters();

        if (TxtMarketColonisationSummary is not null)
        {
            var needed = state.Market.Items
                .Where(static item => item.ColonisationNeeded > 0 && item.Stock > 0)
                .OrderByDescending(static item => item.ColonisationNeeded)
                .Take(6)
                .ToList();
            if (needed.Count > 0)
            {
                var ops = OperationsTranslations.ForLanguage(_uiLanguage);
                var culture = UiCulture;
                string itemsText = string.Join(" · ", needed.Select(i => $"{i.DisplayName}: {i.ColonisationNeeded.ToString("N0", culture)} t"));
                TxtMarketColonisationSummary.Text = string.Format(culture, ops["marketColonisationMatch"], needed.Count, itemsText);
                TxtMarketColonisationSummary.Visibility = Visibility.Visible;
            }
            else
            {
                TxtMarketColonisationSummary.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void TableFilter_Changed(object sender, EventArgs e)
    {
        if (!_materialFilterControlsReady || _updatingTableFilters)
            return;

        if (ReferenceEquals(sender, TxtProfileSearch))
            DebounceSearch(ApplyProfileFilter);
        else if (ReferenceEquals(sender, CmbProfileCategory))
            ApplyProfileFilter();
        else if (ReferenceEquals(sender, TxtMarketSearch))
            DebounceSearch(ApplyMarketFilter);
        else if (ReferenceEquals(sender, CmbMarketCategory))
            ApplyMarketFilter();
        else
            ApplyTableFilters();
    }

    private void ApplyTableFilters()
    {
        ApplyMarketFilter();
        ApplyProfileFilter();
    }

    private void ApplyMarketFilter()
    {
        if (!_materialFilterControlsReady || _updatingTableFilters)
            return;
        if (GridMarket.ItemsSource is not IEnumerable<MarketCommodityItem> market)
            return;

        static bool Contains(string? value, string search) =>
            (value ?? "").IndexOf(search, StringComparison.CurrentCultureIgnoreCase) >= 0;
        string format = OperationsTranslations.ForLanguage(_uiLanguage)["filterCount"];
        string search = TxtMarketSearch.Text.Trim();
        string category = CmbMarketCategory.SelectedValue as string ?? "";
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(GridMarket.ItemsSource);
        view.Filter = item => item is MarketCommodityItem commodity &&
            (search.Length == 0 || Contains(commodity.DisplayName, search) || Contains(commodity.Name, search)) &&
            (category.Length == 0 || MarketCategoryKey(commodity) == category);
        TxtMarketFilterStatus.Text = string.Format(UiCulture, format, GridMarket.Items.Count, market.Count());
    }

    private void ApplyProfileFilter()
    {
        if (!_materialFilterControlsReady || _updatingTableFilters)
            return;
        if (GridCommanderProfile.ItemsSource is not IEnumerable<ProfileValueView> profile)
            return;

        static bool Contains(string? value, string search) =>
            (value ?? "").IndexOf(search, StringComparison.CurrentCultureIgnoreCase) >= 0;
        string format = OperationsTranslations.ForLanguage(_uiLanguage)["filterCount"];
        string search = TxtProfileSearch.Text.Trim();
        string category = CmbProfileCategory.SelectedValue as string ?? "";
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(GridCommanderProfile.ItemsSource);
        view.Filter = item => item is ProfileValueView row &&
            (search.Length == 0 || Contains(row.Category, search) || Contains(row.Name, search) ||
             Contains(row.Value, search) || Contains(row.Item.Name, search)) &&
            (category.Length == 0 || CategoryKey(row.CategoryId) == category);
        TxtProfileFilterStatus.Text = string.Format(UiCulture, format, GridCommanderProfile.Items.Count, profile.Count());
    }

    private void ApplyMaterialFilters()
    {
        if (!_materialFilterControlsReady)
            return;
        if (GridMaterials.ItemsSource is null)
        {
            TxtMaterialFilterStatus.Text = "";
            return;
        }

        string search = TxtMaterialSearch.Text.Trim();
        int categoryIndex = CmbMaterialCategory.SelectedIndex;
        int rarityIndex = CmbMaterialRarity.SelectedIndex;
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(GridMaterials.ItemsSource);
        view.Filter = item =>
        {
            if (item is not MaterialItem material)
                return false;

            if (search.Length > 0 &&
                material.DisplayName.IndexOf(search, StringComparison.CurrentCultureIgnoreCase) < 0 &&
                material.Name.IndexOf(search, StringComparison.CurrentCultureIgnoreCase) < 0)
                return false;

            if (categoryIndex > 0 &&
                !string.Equals(material.Category, ((System.Windows.Controls.ComboBoxItem)CmbMaterialCategory.Items[categoryIndex]).Tag?.ToString(), StringComparison.Ordinal))
                return false;

            if (rarityIndex is >= 1 and <= 5 && material.Grade != rarityIndex)
                return false;
            if (rarityIndex == 6 && material.Grade.HasValue)
                return false;

            return true;
        };
        view.Refresh();
        TxtMaterialFilterStatus.Text = string.Format(UiCulture,
            MaterialTranslations.ForLanguage(_uiLanguage)["filtered"], GridMaterials.Items.Count, _fileWatcher.State.MaterialsInventory.Count);
    }

    private sealed record AlertPreferenceTag(string AlertId, string Channel);
    private sealed record AlertSoundPreviewTag(
        string AlertId,
        System.Windows.Controls.ComboBox ProfileSelector);
    private sealed record SpeechVoiceOption(string VoiceName, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    private sealed record ThemePresetOption(HudThemePreset Preset, string Name)
    {
        public override string ToString() => Name;
    }

    private static void SizeComboBoxToLongestItem(System.Windows.Controls.ComboBox comboBox, IEnumerable<string> labels)
    {
        double longestTextWidth = labels
            .Select(label =>
            {
                var measure = new TextBlock
                {
                    Text = label,
                    FontFamily = comboBox.FontFamily,
                    FontSize = comboBox.FontSize,
                    FontStretch = comboBox.FontStretch,
                    FontStyle = comboBox.FontStyle,
                    FontWeight = comboBox.FontWeight,
                    Language = comboBox.Language
                };
                measure.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
                return measure.DesiredSize.Width;
            })
            .DefaultIfEmpty(0)
            .Max();

        comboBox.Width = Math.Max(comboBox.MinWidth, Math.Ceiling(longestTextWidth + 40));
    }

    private void UpdateThemePresetOptions()
    {
        string selectedAccent = _configService.Current.ThemeAccentHex;
        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        var options = ConfigService.Presets.Select(preset =>
            new ThemePresetOption(preset, text["theme." + preset.AccentHex])).ToList();
        bool previousSuppression = _suppressEvents;
        _suppressEvents = true;
        try
        {
            CmbThemePresets.ItemsSource = options;
            CmbThemePresets.SelectedItem = options.FirstOrDefault(option =>
                string.Equals(option.Preset.AccentHex, selectedAccent, StringComparison.OrdinalIgnoreCase));
            SizeComboBoxToLongestItem(CmbThemePresets, options.Select(option => option.Name));
        }
        finally
        {
            _suppressEvents = previousSuppression;
        }
    }

    private void CmbThemePresets_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (CmbThemePresets.SelectedItem is ThemePresetOption option)
        {
            var preset = option.Preset;
            _configService.Current.ThemeName = preset.Name;
            _configService.Current.ThemeAccentHex = preset.AccentHex;
            _configService.Current.ThemeSecondaryHex = preset.SecondaryHex;
            TxtCustomAccentHex.Text = preset.AccentHex;
            TxtCustomSecondaryHex.Text = preset.SecondaryHex;
            _configService.Save();
            _fileWatcher.RefreshState();
            RenderCockpitSystemCards(_fileWatcher.State);
        }
    }

    private void BtnPickCustomColor_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new Forms.ColorDialog
        {
            AnyColor = true,
            FullOpen = true,
            CustomColors = ConfigService.Presets
                .Select(preset =>
                {
                    var mediaColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(preset.AccentHex);
                    return mediaColor.R | (mediaColor.G << 8) | (mediaColor.B << 16);
                })
                .ToArray()
        };

        string currentHex = TxtCustomAccentHex.Text.Trim();
        if (!currentHex.StartsWith('#'))
            currentHex = "#" + currentHex;
        try
        {
            var currentMediaColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(currentHex);
            dialog.Color = System.Drawing.Color.FromArgb(currentMediaColor.R, currentMediaColor.G, currentMediaColor.B);
        }
        catch
        {
            string fallbackHex = ConfigService.NormalizeHex6(_configService.Current.ThemeAccentHex) ?? "#FF7100";
            try
            {
                var fallbackMediaColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(fallbackHex);
                dialog.Color = System.Drawing.Color.FromArgb(fallbackMediaColor.R, fallbackMediaColor.G, fallbackMediaColor.B);
            }
            catch
            {
                dialog.Color = System.Drawing.Color.FromArgb(255, 113, 0);
            }
        }

        if (dialog.ShowDialog() != Forms.DialogResult.OK)
            return;

        string selectedHex = $"#{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}";
        TxtCustomAccentHex.Text = selectedHex;
        ApplyCustomAccentHex(selectedHex);
    }

    private void BtnPickSecondaryColor_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new Forms.ColorDialog
        {
            AnyColor = true,
            FullOpen = true
        };
        string currentHex = TxtCustomSecondaryHex.Text.Trim();
        if (!currentHex.StartsWith('#'))
            currentHex = "#" + currentHex;
        try
        {
            var c = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(currentHex);
            dialog.Color = System.Drawing.Color.FromArgb(c.R, c.G, c.B);
        }
        catch
        {
        }
        if (dialog.ShowDialog() != Forms.DialogResult.OK)
            return;

        string selectedHex = $"#{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}";
        TxtCustomSecondaryHex.Text = selectedHex;
        ApplyCustomAccentHex(TxtCustomAccentHex.Text, selectedHex);
    }

    private void BtnImportGameHudTheme_Click(object sender, RoutedEventArgs e)
    {
        bool ok = GameHudThemeImportService.TryImportGameTheme(out string primary, out string secondary, out string sourceLabel);
        string message = ok
            ? $"✓ Imported HUD theme ({primary} / {secondary}) from {sourceLabel}."
            : $"⚠ {(string.IsNullOrWhiteSpace(sourceLabel) ? "No Elite Dangerous XML override or EDHM theme found." : sourceLabel)}";
        SetStatusBarMessage(message);
        if (!ok || string.IsNullOrWhiteSpace(primary))
            return;

        bool prevSuppress = _suppressEvents;
        _suppressEvents = true;
        try
        {
            TxtCustomAccentHex.Text = primary;
            TxtCustomSecondaryHex.Text = secondary;
        }
        finally
        {
            _suppressEvents = prevSuppress;
        }
        ApplyCustomAccentHex(primary, secondary);
    }

    private void BtnToggleSystemMap_Click(object sender, RoutedEventArgs e)
    {
        if (SystemMapControl is null || BtnToggleSystemMap is null)
            return;
        bool visible = SystemMapControl.Visibility == Visibility.Visible;
        SystemMapControl.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        BtnToggleSystemMap.Content = visible ? "🗺 2D SYSTEM MAP  ▾" : "🗺 2D SYSTEM MAP  ▴";
    }

    private void OnSystemMapBodySelected(ExplorationBodyItem body)
    {
        if (GridExplorationBodies?.ItemsSource is not IEnumerable<ExplorationBodyView> rows)
            return;
        var list = rows.ToList();
        int idx = list.FindIndex(r =>
            ReferenceEquals(r.Body, body) ||
            (!string.IsNullOrEmpty(body.Id) && r.Body.Id == body.Id) ||
            string.Equals(r.Body.BodyName, body.BodyName, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            var match = list[idx];
            GridExplorationBodies.SelectedItem = match;
            ShowDataGridRowDetailOverlay(GridExplorationBodies, match, idx);
        }
    }

    private void ChkEnableAutoUpdateCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _configService is null || ChkEnableAutoUpdateCheck is null)
            return;
        _configService.Current.EnableAutoUpdateCheck = ChkEnableAutoUpdateCheck.IsChecked == true;
        _configService.Save();
    }

    private async void BtnCheckUpdates_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Check Updates", () => CheckForUpdatesInBackgroundAsync(manualTrigger: true));

    private int _checkingUpdates;

    public async Task CheckForUpdatesInBackgroundAsync(bool manualTrigger = false)
    {
        if (Interlocked.Exchange(ref _checkingUpdates, 1) != 0)
            return;
        if (BtnCheckUpdates is not null && manualTrigger)
            BtnCheckUpdates.IsEnabled = false;
        if (manualTrigger)
            SetStatusBarMessage("🔄 Checking GitHub Releases...");

        try
        {
            var result = await UpdateCheckService.CheckLatestReleaseAsync();
            if (BtnOpenLatestRelease is not null)
            {
                if (result.UpdateAvailable && !string.IsNullOrWhiteSpace(result.ReleaseUrl))
                {
                    BtnOpenLatestRelease.Tag = result.ReleaseUrl;
                    BtnOpenLatestRelease.Content = $"⬇ {result.LatestVersion}";
                    BtnOpenLatestRelease.Visibility = Visibility.Visible;
                    SetStatusBarMessage($"⬆ {result.Message}");
                }
                else
                {
                    BtnOpenLatestRelease.Visibility = Visibility.Collapsed;
                    if (manualTrigger)
                        SetStatusBarMessage(result.Success ? $"✓ {result.Message}" : $"⚠ {result.Message}");
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _checkingUpdates, 0);
            if (BtnCheckUpdates is not null && manualTrigger)
                BtnCheckUpdates.IsEnabled = true;
        }
    }

    private void BtnRunFirstRunWizard_Click(object sender, RoutedEventArgs e) =>
        RunUi("First-Run Wizard", () =>
        {
            var wizard = new HUDnopy.UI.FirstRunWizardWindow(_configService, this, _webServer);
            if (wizard.ShowDialog() == true)
                RefreshAfterWizard();
        }, showModalOnError: true);

    public void RefreshAfterWizard()
    {
        _configService.ApplyThemeToApplication();
        _uiLanguage = _configService.Current.InterfaceLanguage;
        LoadConfigToUi();
        ApplyAllLocalizedLabels();
        _bindingsService.ReloadBindings();
        _fileWatcher.RefreshState();
        ObserveBackgroundTask("Wizard Web HUD Sync", SyncWebServerAfterWizardAsync());
    }

    private async Task SyncWebServerAfterWizardAsync()
    {
        try
        {
            if (_configService.Current.AutoStartWebServer && !_webServer.IsRunning)
                await _webServer.StartAsync();
            else if (!_configService.Current.AutoStartWebServer && _webServer.IsRunning)
                await _webServer.StopAsync();
            else if (_webServer.IsRunning)
                await _webServer.BroadcastStateAsync();
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Wizard.WebHUD", $"Failed to sync Web HUD state after wizard: {ex.Message}");
        }
        finally
        {
            RefreshWebServerUi();
        }
    }

    private void TxtCustomThemeColor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents || _configService is null || TxtCustomAccentHex is null || TxtCustomSecondaryHex is null)
            return;

        string? primary = NormalizeCompleteHex(TxtCustomAccentHex.Text);
        if (primary is null)
            return;

        string rawSec = TxtCustomSecondaryHex.Text.Trim();
        string? secondary = string.IsNullOrEmpty(rawSec) ? null : NormalizeCompleteHex(rawSec);
        if (!string.IsNullOrEmpty(rawSec) && secondary is null)
            return;

        if (string.Equals(_configService.Current.ThemeAccentHex, primary, StringComparison.OrdinalIgnoreCase) &&
            (secondary is null || string.Equals(_configService.Current.ThemeSecondaryHex, secondary, StringComparison.OrdinalIgnoreCase)))
            return;

        ApplyCustomAccentHex(primary, secondary);
    }

    private static string? NormalizeCompleteHex(string raw) => ConfigService.NormalizeHex6(raw);

    private void BtnOpenExternalUrl_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string rawUrl })
            return;
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
            return;
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("UI.ExternalUrl", $"Failed to open external URL '{uri.AbsoluteUri}': {ex.Message}");
            SetStatusBarMessage($"⚠ {ex.Message}");
        }
    }

    private void ApplyCustomAccentHex(string rawHex, string? rawSecondaryHex = null)
    {
        string hex = rawHex.Trim();
        if (!hex.StartsWith("#", StringComparison.Ordinal))
            hex = "#" + hex;
        try
        {
            var color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
            hex = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
            var matchedPreset = ConfigService.Presets.FirstOrDefault(p =>
                string.Equals(p.AccentHex, hex, StringComparison.OrdinalIgnoreCase));

            string secondaryHex = matchedPreset?.SecondaryHex ?? hex;
            if (!string.IsNullOrWhiteSpace(rawSecondaryHex))
            {
                string sec = rawSecondaryHex.Trim();
                if (!sec.StartsWith("#", StringComparison.Ordinal))
                    sec = "#" + sec;
                var secColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(sec);
                secondaryHex = $"#{secColor.R:X2}{secColor.G:X2}{secColor.B:X2}";
            }

            bool prevSuppress = _suppressEvents;
            _suppressEvents = true;
            try
            {
                if (!string.Equals(TxtCustomAccentHex.Text, hex, StringComparison.Ordinal))
                    TxtCustomAccentHex.Text = hex;
                if (!string.Equals(TxtCustomSecondaryHex.Text, secondaryHex, StringComparison.Ordinal))
                    TxtCustomSecondaryHex.Text = secondaryHex;
            }
            finally
            {
                _suppressEvents = prevSuppress;
            }

            bool exactPreset = matchedPreset is not null &&
                string.Equals(matchedPreset.SecondaryHex, secondaryHex, StringComparison.OrdinalIgnoreCase);
            _configService.Current.ThemeName = exactPreset ? matchedPreset!.Name : "Personalizado";
            _configService.Current.ThemeAccentHex = hex;
            _configService.Current.ThemeSecondaryHex = secondaryHex;
            UpdateThemePresetOptions();
            _configService.Save();
            _fileWatcher.RefreshState();
            RenderCockpitSystemCards(_fileWatcher.State);
            SetStatusBarMessage(string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["colorChanged"], hex));
        }
        catch (Exception ex)
        {
            var text = SettingsTranslations.ForLanguage(_uiLanguage);
            AppDiagnosticsLogger.Warn("Theme", $"Invalid custom theme color '{rawHex}': {ex.Message}");
            SetStatusBarMessage($"⚠ {text["invalidColor"]}: {text["invalidColorMessage"]}");
        }
    }

    private void BtnToggleFullscreen_Click(object sender, RoutedEventArgs e)
    {
        ToggleFullscreen();
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (RowDetailOverlay?.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                CloseRowDetailOverlay();
                e.Handled = true;
                return;
            }
            if (e.Key is Key.Left or Key.Up)
            {
                StepRowDetail(-1);
                e.Handled = true;
                return;
            }
            if (e.Key is Key.Right or Key.Down)
            {
                StepRowDetail(1);
                e.Handled = true;
                return;
            }
        }

        if (e.Key != Key.F11)
            return;

        e.Handled = true;
        ToggleFullscreen();
    }

    private void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _windowedBounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;
            _windowedState = WindowState;
            _windowedStyle = WindowStyle;
            _windowedResizeMode = ResizeMode;

            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            _isFullscreen = true;
            BtnToggleFullscreen.SetResourceReference(BackgroundProperty, "HudAccentBrush");
            BtnToggleFullscreen.SetResourceReference(ForegroundProperty, "HudBgBrush");
            BtnToggleFullscreen.ToolTip = SettingsTranslations.ForLanguage(_uiLanguage)["windowed"];
            return;
        }

        WindowState = WindowState.Normal;
        WindowStyle = _windowedStyle;
        ResizeMode = _windowedResizeMode;
        Left = _windowedBounds.Left;
        Top = _windowedBounds.Top;
        Width = _windowedBounds.Width;
        Height = _windowedBounds.Height;
        WindowState = _windowedState;
        _isFullscreen = false;
        BtnToggleFullscreen.SetResourceReference(BackgroundProperty, "HudPanelAltBrush");
        BtnToggleFullscreen.SetResourceReference(ForegroundProperty, "HudTextBrush");
        BtnToggleFullscreen.ToolTip = SettingsTranslations.ForLanguage(_uiLanguage)["fullscreen"];
    }

    private void RefreshUnhandledMessagesUi()
    {
        if (GridUnhandledEvents is null || TxtUnhandledStatus is null)
            return;

        bool grouped = ChkGroupUnhandledEvents?.IsChecked != false;
        var (items, distinctCount, totalCount) = _fileWatcher.GetUnhandledMessagesSnapshot(grouped);
        string query = TxtUnhandledSearch?.Text.Trim() ?? "";
        IReadOnlyList<UnhandledGameMessageItem> filtered = string.IsNullOrEmpty(query)
            ? items
            : items.Where(item =>
                item.EventType.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                item.Source.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                item.RawJson.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();

        GridUnhandledEvents.ItemsSource = filtered;
        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;
        TxtUnhandledStatus.Text = distinctCount == 0
            ? text["unhandledEmpty"]
            : string.Format(culture, text["unhandledStatus"], distinctCount, totalCount, filtered.Count);
        if (LblExpDiagUnhandled is not null)
            LblExpDiagUnhandled.Text = $"{text["diagnosticsTitle"]} ({distinctCount})";
    }

    private void ChkCaptureUnhandledEvents_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents)
            return;

        bool enabled = ChkCaptureUnhandledEvents.IsChecked == true;
        _configService.Current.CaptureUnhandledEvents = enabled;
        _configService.Save();
        if (enabled)
            _fileWatcher.ScanCurrentFolderForUnhandledMessages();
        else
            RefreshUnhandledMessagesUi();
    }

    private void ChkWriteUnhandledEventsFile_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents)
            return;

        bool enabled = ChkWriteUnhandledEventsFile.IsChecked == true;
        _configService.Current.WriteUnhandledEventsToFile = enabled;
        _configService.Save();
        if (enabled)
            _fileWatcher.SaveUnhandledEventsToFile();
    }

    private void ChkGroupUnhandledEvents_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents)
            return;

        _configService.Current.GroupUnhandledEvents = ChkGroupUnhandledEvents.IsChecked == true;
        _configService.Save();
        RefreshUnhandledMessagesUi();
    }

    private void TxtUnhandledSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (BtnClearUnhandledSearch is not null)
            BtnClearUnhandledSearch.Visibility = string.IsNullOrEmpty(TxtUnhandledSearch?.Text) ? Visibility.Collapsed : Visibility.Visible;
        DebounceSearch(RefreshUnhandledMessagesUi);
    }

    private void BtnClearUnhandledSearch_Click(object sender, RoutedEventArgs e)
    {
        if (TxtUnhandledSearch is null)
            return;
        TxtUnhandledSearch.Text = string.Empty;
        TxtUnhandledSearch.Focus();
    }

    private void BtnScanUnhandledFiles_Click(object sender, RoutedEventArgs e)
    {
        int count = _fileWatcher.ScanCurrentFolderForUnhandledMessages();
        RefreshUnhandledMessagesUi();
        SetStatusBarMessage(string.Format(
            UiCulture,
            SettingsTranslations.ForLanguage(_uiLanguage)["unhandledScanned"],
            count));
    }

    private void BtnCopyUnhandledJson_Click(object sender, RoutedEventArgs e)
    {
        CopySelectedOrAllUnhandledJson();
    }

    private void GridUnhandledEvents_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (GridUnhandledEvents.SelectedItem is UnhandledGameMessageItem)
            CopySelectedOrAllUnhandledJson();
    }

    private void CopySelectedOrAllUnhandledJson()
    {
        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        string payload;
        if (GridUnhandledEvents.SelectedItem is UnhandledGameMessageItem selected)
        {
            payload = selected.RawJson;
        }
        else if (GridUnhandledEvents.ItemsSource is IEnumerable<UnhandledGameMessageItem> visible)
        {
            payload = string.Join(Environment.NewLine, visible.Select(static item => item.RawJson));
        }
        else
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(payload))
            return;

        try
        {
            System.Windows.Clipboard.SetText(payload);
            SetStatusBarMessage(text["unhandledCopied"]);
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            SetStatusBarMessage($"⚠ {string.Format(text["clipboardError"], ex.Message)}");
        }
    }

    private void BtnOpenUnhandledFile_Click(object sender, RoutedEventArgs e)
    {
        _fileWatcher.SaveUnhandledEventsToFile();
        string path = _fileWatcher.UnhandledEventsFilePath;
        if (!File.Exists(path))
            return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("UnhandledEvents", $"Failed to open unhandled events file: {ex.Message}");
            SetStatusBarMessage($"⚠ {ex.Message}");
        }
    }

    private void BtnOpenLogsFolder_Click(object sender, RoutedEventArgs e) =>
        RunUi("Open Logs Folder", () =>
        {
            string dir = AppDiagnosticsLogger.LogsDirectory;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
        });

    private void BtnExportSupportBundle_Click(object sender, RoutedEventArgs e) =>
        RunUi("Export Support Bundle", () =>
        {
            string zipPath = AppDiagnosticsLogger.ExportSupportBundle(_configService.Current);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{zipPath}\"",
                UseShellExecute = true
            });
            SetStatusBarMessage($"✓ 📦 {Path.GetFileName(zipPath)}");
        });

    private void BtnClearUnhandledEvents_Click(object sender, RoutedEventArgs e)
    {
        _fileWatcher.ClearUnhandledMessages();
        RefreshUnhandledMessagesUi();
        SetStatusBarMessage(SettingsTranslations.ForLanguage(_uiLanguage)["unhandledCleared"]);
    }

    private void RefreshDiagnosticIssuesUi()
    {
        var issues = AppDiagnosticsLogger.GetRecentIssuesSnapshot();
        int totalOccurrences = issues.Sum(static i => Math.Max(1, i.Occurrences));

        if (BtnStatusBarIssuesPill is not null)
        {
            if (issues.Count == 0)
            {
                BtnStatusBarIssuesPill.Visibility = Visibility.Collapsed;
            }
            else
            {
                bool hasError = issues.Any(static i => string.Equals(i.Level, "ERROR", StringComparison.OrdinalIgnoreCase));
                string brushKey = hasError ? "HudDangerBrush" : "HudSecondaryBrush";
                BtnStatusBarIssuesPill.SetResourceReference(BorderBrushProperty, brushKey);
                BtnStatusBarIssuesPill.SetResourceReference(ForegroundProperty, brushKey);
                BtnStatusBarIssuesPill.Content = totalOccurrences > issues.Count
                    ? $"🐛 {issues.Count} ({totalOccurrences})"
                    : $"🐛 {issues.Count}";
                BtnStatusBarIssuesPill.ToolTip = $"{issues[0].Level} [{issues[0].Category}]: {issues[0].Message}";
                BtnStatusBarIssuesPill.Visibility = Visibility.Visible;
            }
        }

        if (GridDiagnosticIssues is null || TxtDiagnosticIssuesStatus is null)
            return;

        GridDiagnosticIssues.ItemsSource = issues;
        var diagText = SettingsTranslations.ForLanguage(_uiLanguage);
        if (LblExpDiagIssues is not null)
            LblExpDiagIssues.Text = $"{diagText["diagIssuesTitle"]} ({issues.Count})";
        TxtDiagnosticIssuesStatus.Text = issues.Count == 0
            ? "✓ 0 incidencias registradas en esta sesión."
            : $"⚠ {issues.Count} incidencia(s) única(s) ({totalOccurrences} total) en esta sesión (doble clic para copiar).";
        RefreshDiagSystemSummary();
    }

    private void BtnCopyDiagnosticIssue_Click(object sender, RoutedEventArgs e) =>
        CopySelectedOrLastDiagnosticIssue();

    private void GridDiagnosticIssues_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (GridDiagnosticIssues?.SelectedItem is DiagnosticIssueEntry)
            CopySelectedOrLastDiagnosticIssue();
    }

    private void CopySelectedOrLastDiagnosticIssue()
    {
        var entry = GridDiagnosticIssues?.SelectedItem as DiagnosticIssueEntry
                    ?? AppDiagnosticsLogger.GetRecentIssuesSnapshot().FirstOrDefault();
        if (entry is null)
            return;

        string payload = $"[{entry.TimestampUtc}] [{entry.Level}] {entry.Category}: {entry.Message}";
        if (!string.IsNullOrWhiteSpace(entry.Details))
            payload += Environment.NewLine + entry.Details;

        try
        {
            System.Windows.Clipboard.SetText(payload);
            SetStatusBarMessage("✓ Incidencia copiada al portapapeles.");
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            var text = SettingsTranslations.ForLanguage(_uiLanguage);
            SetStatusBarMessage($"⚠ {string.Format(text["clipboardError"], ex.Message)}");
        }
    }

    private string BuildDiagnosticEnvironmentSummary()
    {
        var cfg = _configService.Current;
        var state = _fileWatcher.State;
        return string.Join(Environment.NewLine,
            $"HUDnopy {HttpClientHeaderDefaults.ProductVersion} · .NET {Environment.Version} · {Environment.OSVersion}",
            $"Lang: {_uiLanguage} · Scale: {Math.Round(_desktopFontScale * 100):0}% · GameDetected: {state.IsGameDetected}",
            $"WebHUD: {(_webServer.IsRunning ? "ON" : "OFF")} ({cfg.WebAccessMode}:{cfg.WebServerPort}) · AI: {(cfg.EnableAiCopilot ? cfg.AiActiveProvider : "OFF")}",
            $"Logs: {AppDiagnosticsLogger.SanitizeText(AppDiagnosticsLogger.LogsDirectory)}");
    }

    private void RefreshDiagSystemSummary()
    {
        if (TxtDiagSystemSummary is not null)
            TxtDiagSystemSummary.Text = BuildDiagnosticEnvironmentSummary();
    }

    private void BtnCopyDiagEnvSummary_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText(BuildDiagnosticEnvironmentSummary());
            SetStatusBarMessage("✓ Resumen del entorno copiado al portapapeles.");
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            var text = SettingsTranslations.ForLanguage(_uiLanguage);
            SetStatusBarMessage($"⚠ {string.Format(text["clipboardError"], ex.Message)}");
        }
    }

    private void BtnReportLastError_Click(object sender, RoutedEventArgs e)
    {
        if (GridDiagnosticIssues?.SelectedItem is DiagnosticIssueEntry selected)
        {
            var ex = selected.ExceptionObject ?? new InvalidOperationException($"[{selected.Level}] {selected.Category}: {selected.Message}\n\n{selected.Details}");
            App.ShowExceptionDialog(ex, selected.Category, _configService.Current, isFatal: false);
            return;
        }

        var (lastEx, source) = AppDiagnosticsLogger.GetLastReportableException();
        App.ShowExceptionDialog(lastEx, source, _configService.Current, isFatal: false);
    }

    private void BtnClearDiagnosticIssues_Click(object sender, RoutedEventArgs e)
    {
        AppDiagnosticsLogger.ClearRecentIssues();
        RefreshDiagnosticIssuesUi();
        SetStatusBarMessage("✓ Registro de incidencias recientes limpiado.");
    }

    // =========================================================================
    // Settings -> About (Holographic Hero, Low-CPU 24 FPS Animations & Accordions)
    // =========================================================================

    private System.Windows.Media.Animation.Storyboard? _aboutOrbitalStoryboard;
    private bool _aboutOrbitalRunning;

    private void RefreshAboutRuntimeInfo()
    {
        if (TxtAboutRuntime is not null)
            TxtAboutRuntime.Text = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
        if (TxtAboutOs is not null)
            TxtAboutOs.Text = $"{System.Runtime.InteropServices.RuntimeInformation.OSDescription} ({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture})";
        if (TxtAboutFontScale is not null)
            TxtAboutFontScale.Text = $"{_configService.Current.DesktopFontScalePercent}%";
        if (TxtAboutConfigPath is not null)
            TxtAboutConfigPath.Text = AppDiagnosticsLogger.SanitizeText(Path.Combine(AppContext.BaseDirectory, "config.json"));
    }

    private void ConfigAboutSection_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        bool visible = ConfigAboutSection?.IsVisible == true;
        if (visible)
        {
            RefreshAboutRuntimeInfo();
            UpdateAboutVisualEffectsState(playEntrance: true);
        }
        else
        {
            StopAboutOrbitalAnimation();
        }
    }

    private void ChkAboutVisualEffects_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || ChkAboutVisualEffects is null)
            return;
        _configService.Current.EnableUiVisualEffects = ChkAboutVisualEffects.IsChecked == true;
        _configService.Save();
        UpdateAboutVisualEffectsState(playEntrance: false);
    }

    private void UpdateAboutVisualEffectsState(bool playEntrance)
    {
        bool enabled = _configService.Current.EnableUiVisualEffects && ConfigAboutSection?.IsVisible == true;
        if (!enabled)
        {
            StopAboutOrbitalAnimation();
            return;
        }

        if (_aboutOrbitalStoryboard is null &&
            AboutOuterRingRotate is not null &&
            AboutInnerRingRotate is not null &&
            AboutPulseHalo is not null)
        {
            var sb = new System.Windows.Media.Animation.Storyboard
            {
                RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever
            };
            System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(sb, 24);

            var outerAnim = new System.Windows.Media.Animation.DoubleAnimation(0, 360, TimeSpan.FromSeconds(28));
            System.Windows.Media.Animation.Storyboard.SetTarget(outerAnim, AboutOuterRing);
            System.Windows.Media.Animation.Storyboard.SetTargetProperty(outerAnim,
                new PropertyPath("(UIElement.RenderTransform).(RotateTransform.Angle)"));
            sb.Children.Add(outerAnim);

            var innerAnim = new System.Windows.Media.Animation.DoubleAnimation(360, 0, TimeSpan.FromSeconds(42));
            System.Windows.Media.Animation.Storyboard.SetTarget(innerAnim, AboutInnerRing);
            System.Windows.Media.Animation.Storyboard.SetTargetProperty(innerAnim,
                new PropertyPath("(UIElement.RenderTransform).(RotateTransform.Angle)"));
            sb.Children.Add(innerAnim);

            var haloAnim = new System.Windows.Media.Animation.DoubleAnimation(0.28, 0.58, TimeSpan.FromSeconds(3.6))
            {
                AutoReverse = true,
                EasingFunction = new System.Windows.Media.Animation.SineEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut }
            };
            System.Windows.Media.Animation.Storyboard.SetTarget(haloAnim, AboutPulseHalo);
            System.Windows.Media.Animation.Storyboard.SetTargetProperty(haloAnim, new PropertyPath(UIElement.OpacityProperty));
            sb.Children.Add(haloAnim);

            _aboutOrbitalStoryboard = sb;
        }

        if (_aboutOrbitalStoryboard is not null && !_aboutOrbitalRunning)
        {
            _aboutOrbitalStoryboard.Begin(this, isControllable: true);
            _aboutOrbitalRunning = true;
        }

        if (playEntrance && ConfigAboutSection is not null && AboutEntranceTransform is not null)
        {
            var fade = new System.Windows.Media.Animation.DoubleAnimation(0.75, 1.0, TimeSpan.FromMilliseconds(180));
            System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(fade, 30);
            ConfigAboutSection.BeginAnimation(UIElement.OpacityProperty, fade);

            var slide = new System.Windows.Media.Animation.DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };
            System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(slide, 30);
            AboutEntranceTransform.BeginAnimation(TranslateTransform.YProperty, slide);
        }
    }

    private void StopAboutOrbitalAnimation()
    {
        if (_aboutOrbitalStoryboard is not null && _aboutOrbitalRunning)
        {
            _aboutOrbitalStoryboard.Stop(this);
            _aboutOrbitalRunning = false;
        }
        if (AboutOuterRingRotate is not null) AboutOuterRingRotate.Angle = 0;
        if (AboutInnerRingRotate is not null) AboutInnerRingRotate.Angle = 0;
        if (AboutPulseHalo is not null) AboutPulseHalo.Opacity = 0.45;
    }

    private void BtnAboutCopyEnv_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string info =
                $"HUDnopy v{HttpClientHeaderDefaults.ProductVersion} ({HttpClientHeaderDefaults.License})\n" +
                $"Runtime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}\n" +
                $"OS: {System.Runtime.InteropServices.RuntimeInformation.OSDescription} ({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture})\n" +
                $"Language: {_uiLanguage} | UI Scale: {_configService.Current.DesktopFontScalePercent}%";
            System.Windows.Clipboard.SetText(info);
            SetStatusBarMessage("✓ System info copied to clipboard.");
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("About", $"Failed to copy environment info: {ex.Message}");
            SetStatusBarMessage($"⚠ {ex.Message}");
        }
    }

}
