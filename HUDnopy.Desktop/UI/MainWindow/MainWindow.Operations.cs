// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/MainWindow/MainWindow.Operations.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: UI binding and operations for cargo, materials, engineers, mining, combat, surface navigation, and missions.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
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
using HUDnopy.UI.Controls;
using HUDnopy.Localization;

namespace HUDnopy;

/// <summary>
/// UI binding and operations for cargo, materials, engineers, mining, combat, surface navigation, and missions.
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

    private bool _wasFlightDistressActive;
    private int _badgeCombatFactionsCount;
    private int _badgeCombatMassacresCount;
    private int _badgeAxKillsCount;
    private bool _badgeAxAlert;
    private bool _badgeGczActive;
    private int _badgeSlfCrewCount;
    private bool _badgeSlfWarning;
    private int _badgeNotorietyLevel;
    private bool _badgeAfkAlarm;
    private bool _badgeAfkEnabled;
    private int _badgePostMortemCount;
    private bool _badgePostMortemHasReport;
    private int _badgeCqcMatchesCount;

    private static void UpdateDeckTabBadge(Border? badge, TextBlock? label, int count, bool isAlert = false, string? customText = null)
    {
        if (badge is null || label is null)
            return;

        string text = customText ?? count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        bool visible = count > 0 || isAlert || !string.IsNullOrEmpty(customText);
        badge.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
            return;

        label.Text = text;
        if (isAlert)
        {
            badge.SetResourceReference(Border.BackgroundProperty, "HudDangerBrush");
            badge.SetResourceReference(Border.BorderBrushProperty, "HudDangerBrush");
            label.SetResourceReference(TextBlock.ForegroundProperty, "HudBgBrush");
        }
        else if (count > 0)
        {
            badge.SetResourceReference(Border.BackgroundProperty, "HudAccentDimBrush");
            badge.SetResourceReference(Border.BorderBrushProperty, "HudAccentBrush");
            label.SetResourceReference(TextBlock.ForegroundProperty, "HudAccentBrush");
        }
        else
        {
            badge.SetResourceReference(Border.BackgroundProperty, "HudPanelBrush");
            badge.SetResourceReference(Border.BorderBrushProperty, "HudBorderBrush");
            label.SetResourceReference(TextBlock.ForegroundProperty, "HudMutedBrush");
        }
    }

    private void RefreshCombatCompositeBadges()
    {
        UpdateDeckTabBadge(BadgeCombatFactions, TxtBadgeCombatFactions, _badgeCombatFactionsCount + _badgeCombatMassacresCount);
        int axGczCount = _badgeAxKillsCount + (_badgeGczActive ? 1 : 0);
        UpdateDeckTabBadge(BadgeCombatAxGcz, TxtBadgeCombatAxGcz, axGczCount, isAlert: _badgeAxAlert, customText: _badgeAxAlert ? "!" : null);
        int slfSecCount = _badgeSlfCrewCount + _badgeNotorietyLevel + (_badgeAfkEnabled ? 1 : 0);
        bool slfAlert = _badgeSlfWarning || _badgeAfkAlarm || _badgeNotorietyLevel > 0;
        UpdateDeckTabBadge(BadgeCombatSlfSecurity, TxtBadgeCombatSlfSecurity, slfSecCount, isAlert: slfAlert, customText: _badgeAfkAlarm ? "!" : null);
        int pmCqcCount = _badgePostMortemCount + _badgeCqcMatchesCount;
        UpdateDeckTabBadge(BadgeCombatPostMortemCqc, TxtBadgeCombatPostMortemCqc, pmCqcCount, isAlert: _badgePostMortemHasReport);
    }

    private void RefreshNavigationDeckBadges()
    {
        if (ViewNavigation is null)
            return;

        static int CountItems(System.Windows.Controls.DataGrid? grid) => grid?.Items.Count ?? 0;

        int bgsCount = CountItems(ViewNavigation.GridSystemFactions)
            + CountItems(ViewNavigation.GridBgsWatchDeltas)
            + CountItems(ViewNavigation.GridSpanshFactionSearch);
        UpdateDeckTabBadge(ViewNavigation.BadgeNavBgs, ViewNavigation.TxtBadgeNavBgs, bgsCount);
        UpdateDeckTabBadge(ViewNavigation.BadgeNavPowerplay, ViewNavigation.TxtBadgeNavPowerplay, CountItems(ViewNavigation.GridPowerplaySuggestions));
        UpdateDeckTabBadge(ViewNavigation.BadgeNavStationsWing, ViewNavigation.TxtBadgeNavStationsWing,
            CountItems(ViewNavigation.GridSpanshStations) + CountItems(ViewNavigation.GridWingMembers));

        UpdateDeckTabBadge(ViewNavigation.BadgeNavCarrierUpkeep, ViewNavigation.TxtBadgeNavCarrierUpkeep, CountItems(ViewNavigation.GridCarrierUpkeepServices));
        UpdateDeckTabBadge(ViewNavigation.BadgeNavCarrierMarket, ViewNavigation.TxtBadgeNavCarrierMarket,
            CountItems(ViewNavigation.GridCarrierMarketOrders) + CountItems(ViewNavigation.GridCarrierCargo));
        UpdateDeckTabBadge(ViewNavigation.BadgeNavCarrierBartender, ViewNavigation.TxtBadgeNavCarrierBartender, CountItems(ViewNavigation.GridCarrierMaterials));

        UpdateDeckTabBadge(ViewNavigation.BadgeNavActiveRoute, ViewNavigation.TxtBadgeNavActiveRoute, CountItems(ViewNavigation.GridNavRoute));
        UpdateDeckTabBadge(ViewNavigation.BadgeNavSpanshRoute, ViewNavigation.TxtBadgeNavSpanshRoute, CountItems(ViewNavigation.GridSpanshRoute));
        UpdateDeckTabBadge(ViewNavigation.BadgeNavBuckyball, ViewNavigation.TxtBadgeNavBuckyball,
            CountItems(ViewNavigation.GridBuckyballSplits) + CountItems(ViewNavigation.GridDockingPbs));
        int padConflicts = CountItems(ViewNavigation.GridPadConflicts);
        UpdateDeckTabBadge(ViewNavigation.BadgeNavSandboxPads, ViewNavigation.TxtBadgeNavSandboxPads,
            padConflicts, isAlert: padConflicts > 0, customText: padConflicts > 0 ? padConflicts.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);

        UpdateDeckTabBadge(ViewNavigation.BadgeNavBodiesMap, ViewNavigation.TxtBadgeNavBodiesMap, CountItems(ViewNavigation.GridExplorationBodies));
        UpdateDeckTabBadge(ViewNavigation.BadgeNavBoxelAstro, ViewNavigation.TxtBadgeNavBoxelAstro,
            CountItems(ViewNavigation.GridBoxelCandidates) + CountItems(ViewNavigation.GridAstrophotography));
        UpdateDeckTabBadge(ViewNavigation.BadgeNavCodex, ViewNavigation.TxtBadgeNavCodex, CountItems(ViewNavigation.GridCodexRegions));
        bool loreAlert = ViewNavigation.TxtLoreAlertBanner?.Visibility == Visibility.Visible &&
                         !string.IsNullOrWhiteSpace(ViewNavigation.TxtLoreAlertBanner.Text);
        UpdateDeckTabBadge(ViewNavigation.BadgeNavLore, ViewNavigation.TxtBadgeNavLore,
            CountItems(ViewNavigation.GridLoreRadar), isAlert: loreAlert, customText: loreAlert ? "!" : null);

        UpdateDeckTabBadge(ViewNavigation.BadgeNavBookmarks, ViewNavigation.TxtBadgeNavBookmarks, CountItems(ViewNavigation.GridSurfaceBookmarks));
        UpdateDeckTabBadge(ViewNavigation.BadgeNavSurfaceEvents, ViewNavigation.TxtBadgeNavSurfaceEvents, CountItems(ViewNavigation.GridSurfaceEvents));

        UpdateDeckTabBadge(ViewNavigation.BadgeNavSpanshServices, ViewNavigation.TxtBadgeNavSpanshServices, CountItems(ViewNavigation.GridSpanshServices));
        UpdateDeckTabBadge(ViewNavigation.BadgeNavSpanshDeep, ViewNavigation.TxtBadgeNavSpanshDeep,
            CountItems(ViewNavigation.GridSpanshBodiesSearch) + CountItems(ViewNavigation.GridSupportCarriers));
    }

    private void RefreshInventoryDeckBadges()
    {
        if (ViewInventory is null)
            return;

        static int CountItems(System.Windows.Controls.DataGrid? grid) => grid?.Items.Count ?? 0;

        string smuggleBadge = ViewInventory.TxtSmugglingRiskBadge?.Text ?? "";
        bool cargoAlert = ViewInventory.BulkSalesTaxCard?.Visibility == Visibility.Visible
            || smuggleBadge.Contains("HIGH", StringComparison.OrdinalIgnoreCase)
            || smuggleBadge.Contains("CRITICAL", StringComparison.OrdinalIgnoreCase);
        UpdateDeckTabBadge(ViewInventory.BadgeInvCargoHold, ViewInventory.TxtBadgeInvCargoHold,
            CountItems(ViewInventory.GridCargo), isAlert: cargoAlert);
        UpdateDeckTabBadge(ViewInventory.BadgeInvCargoRaresActive, ViewInventory.TxtBadgeInvCargoRaresActive,
            CountItems(ViewInventory.GridRareGoods));
        UpdateDeckTabBadge(ViewInventory.BadgeInvCargoRaresFinder, ViewInventory.TxtBadgeInvCargoRaresFinder,
            CountItems(ViewInventory.GridNearbyRareGoods));

        UpdateDeckTabBadge(ViewInventory.BadgeInvMatInventory, ViewInventory.TxtBadgeInvMatInventory,
            CountItems(ViewInventory.GridMaterials));
        UpdateDeckTabBadge(ViewInventory.BadgeInvMatFarming, ViewInventory.TxtBadgeInvMatFarming,
            CountItems(ViewInventory.GridMaterialCheatsheet));
        bool synthAlert = ViewInventory.TxtSynthesisEdgeWarning?.Visibility == Visibility.Visible
            && !string.IsNullOrWhiteSpace(ViewInventory.TxtSynthesisEdgeWarning.Text);
        UpdateDeckTabBadge(ViewInventory.BadgeInvMatSynthesis, ViewInventory.TxtBadgeInvMatSynthesis,
            CountItems(ViewInventory.GridSynthesisAdvisor), isAlert: synthAlert);

        UpdateDeckTabBadge(ViewInventory.BadgeInvEngProgress, ViewInventory.TxtBadgeInvEngProgress,
            CountItems(ViewInventory.GridEngineers));
        UpdateDeckTabBadge(ViewInventory.BadgeInvEngWishlist, ViewInventory.TxtBadgeInvEngWishlist,
            CountItems(ViewInventory.GridEngineeringWishlist) + CountItems(ViewInventory.GridShoppingTripStops));
        UpdateDeckTabBadge(ViewInventory.BadgeInvEngRoadmap, ViewInventory.TxtBadgeInvEngRoadmap,
            CountItems(ViewInventory.GridUnlockRoadmap));

        UpdateDeckTabBadge(ViewInventory.BadgeInvMarketStation, ViewInventory.TxtBadgeInvMarketStation,
            CountItems(ViewInventory.GridMarket));
        UpdateDeckTabBadge(ViewInventory.BadgeInvMarketQuickFlip, ViewInventory.TxtBadgeInvMarketQuickFlip,
            CountItems(ViewInventory.GridQuickFlips));
        UpdateDeckTabBadge(ViewInventory.BadgeInvMarketSpanshTrade, ViewInventory.TxtBadgeInvMarketSpanshTrade,
            CountItems(ViewInventory.GridSpanshTrade));
        UpdateDeckTabBadge(ViewInventory.BadgeInvMarketArdent, ViewInventory.TxtBadgeInvMarketArdent,
            CountItems(ViewInventory.GridArdentMarket));

        UpdateDeckTabBadge(ViewInventory.BadgeInvOutfittingStation, ViewInventory.TxtBadgeInvOutfittingStation,
            CountItems(ViewInventory.GridOutfitting));
        UpdateDeckTabBadge(ViewInventory.BadgeInvOutfittingComparator, ViewInventory.TxtBadgeInvOutfittingComparator,
            CountItems(ViewInventory.GridOutfittingMatches));
        UpdateDeckTabBadge(ViewInventory.BadgeInvOutfittingStored, ViewInventory.TxtBadgeInvOutfittingStored,
            CountItems(ViewInventory.GridStoredModules));

        UpdateDeckTabBadge(ViewInventory.BadgeInvShipyardStation, ViewInventory.TxtBadgeInvShipyardStation,
            CountItems(ViewInventory.GridShipyard));
        UpdateDeckTabBadge(ViewInventory.BadgeInvShipyardStored, ViewInventory.TxtBadgeInvShipyardStored,
            CountItems(ViewInventory.GridStoredShips));
    }

    private void RefreshOperationsAndActivityDeckBadges()
    {
        static int CountItems(System.Windows.Controls.DataGrid? grid) => grid?.Items.Count ?? 0;

        if (ViewOperations is not null)
        {
            UpdateDeckTabBadge(ViewOperations.BadgeOpsMissionsActive, ViewOperations.TxtBadgeOpsMissionsActive,
                CountItems(ViewOperations.GridMissions));
            UpdateDeckTabBadge(ViewOperations.BadgeOpsMissionsCg, ViewOperations.TxtBadgeOpsMissionsCg,
                CountItems(ViewOperations.GridCommunityGoals));
            UpdateDeckTabBadge(ViewOperations.BadgeOpsPaxMissions, ViewOperations.TxtBadgeOpsPaxMissions,
                CountItems(ViewOperations.GridPassengers));
            bool paxAlert = ViewOperations.TxtPassengerRiskBanner?.Visibility == Visibility.Visible
                && !string.IsNullOrWhiteSpace(ViewOperations.TxtPassengerRiskBanner.Text);
            UpdateDeckTabBadge(ViewOperations.BadgeOpsPaxAdvisor, ViewOperations.TxtBadgeOpsPaxAdvisor,
                CountItems(ViewOperations.GridPassengerStops), isAlert: paxAlert);
            UpdateDeckTabBadge(ViewOperations.BadgeOpsMiningSession, ViewOperations.TxtBadgeOpsMiningSession,
                CountItems(ViewOperations.GridMiningRefined));
            UpdateDeckTabBadge(ViewOperations.BadgeOpsMiningRings, ViewOperations.TxtBadgeOpsMiningRings,
                CountItems(ViewOperations.GridSpanshMiningRings));
            UpdateDeckTabBadge(ViewOperations.BadgeOpsMiningRespawns, ViewOperations.TxtBadgeOpsMiningRespawns,
                CountItems(ViewOperations.GridAsteroidRespawns));
            UpdateDeckTabBadge(ViewOperations.BadgeOpsColResources, ViewOperations.TxtBadgeOpsColResources,
                CountItems(ViewOperations.GridColonisationResources));
            UpdateDeckTabBadge(ViewOperations.BadgeOpsColSuppliers, ViewOperations.TxtBadgeOpsColSuppliers,
                CountItems(ViewOperations.GridColonisationSuppliers));
        }

        if (ViewActivity is not null)
        {
            UpdateDeckTabBadge(ViewActivity.BadgeActAiVision, ViewActivity.TxtBadgeActAiVision,
                CountItems(ViewActivity.GridMissionBoardScan) + CountItems(ViewActivity.GridPioneerFinds));
            UpdateDeckTabBadge(ViewActivity.BadgeActAiComms, ViewActivity.TxtBadgeActAiComms,
                CountItems(ViewActivity.GridCommsFeed));
            UpdateDeckTabBadge(ViewActivity.BadgeActAiCadet, ViewActivity.TxtBadgeActAiCadet,
                CountItems(ViewActivity.GridCadetTips));
            UpdateDeckTabBadge(ViewActivity.BadgeActLogbookScreenshots, ViewActivity.TxtBadgeActLogbookScreenshots,
                CountItems(ViewActivity.GridRecentScreenshots));
            UpdateDeckTabBadge(ViewActivity.BadgeActJournalEvents, ViewActivity.TxtBadgeActJournalEvents,
                CountItems(ViewActivity.GridJournal));
            UpdateDeckTabBadge(ViewActivity.BadgeActJournalTrophies, ViewActivity.TxtBadgeActJournalTrophies,
                CountItems(ViewActivity.GridCareerTrophies));
            UpdateDeckTabBadge(ViewActivity.BadgeActProfileStats, ViewActivity.TxtBadgeActProfileStats,
                CountItems(ViewActivity.GridCommanderProfile));
            UpdateDeckTabBadge(ViewActivity.BadgeActProfileNotes, ViewActivity.TxtBadgeActProfileNotes,
                CountItems(ViewActivity.GridFieldNotes));
        }

        if (BadgeControlsTrainer is not null && TxtBadgeControlsTrainer is not null)
            UpdateDeckTabBadge(BadgeControlsTrainer, TxtBadgeControlsTrainer, CountItems(GridBindsTrainer));
    }

    private void FilterBindingsDeck()
    {
        RenderResolvedDesktopDeck();
        if (ControlsDeckTabs?.SelectedIndex == 1)
            RefreshDesktopBindsTrainer();
    }

    internal async void ChkHideUnassignedBindings_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Hide Unassigned Bindings", async () =>
        {
            if (_settingsView is not { } sv)
                return;

            lock (ConfigService.StateSyncRoot)
                _configService.Current.HideUnassignedBindings = sv.ChkHideUnassignedBindings.IsChecked == true;
            if (NavControls.IsChecked == true)
                BuildBindingCategoryNavigation();
            else
                FilterBindingsDeck();
            TrySaveConfig("Hide Unassigned Bindings");
            await _webServer.BroadcastStateAsync();
        });

    private List<BackpackItem>? _lastBackpackSource;
    private List<BackpackItem>? _lastShipLockerSource;
    private string _lastShipLockerQuery = "";
    private string _lastOnFootFilter = "all";
    private string _lastBartenderFilter = "all";
    private string[] _lastBartenderWishlistIds = [];
    private string _lastShipLockerLang = "";

    private void UpdateShipLockerUi(ShipState s)
    {
        if (ViewInventory.GridBackpack is null || ViewInventory.TxtShipLockerStatus is null)
            return;

        string query = ViewInventory.TxtShipLockerSearch?.Text.Trim() ?? "";
        string locFilter = (ViewInventory.CmbOnFootLocationFilter?.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag as string ?? "all";
        string bartFilter = (ViewInventory.CmbOnFootBartenderFilter?.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag as string ?? "all";

        bool inputsMatch = ReferenceEquals(_lastBackpackSource, s.BackpackInventory) &&
                           ReferenceEquals(_lastShipLockerSource, s.ShipLockerInventory) &&
                           string.Equals(_lastShipLockerQuery, query, StringComparison.Ordinal) &&
                           string.Equals(_lastOnFootFilter, locFilter, StringComparison.Ordinal) &&
                           string.Equals(_lastBartenderFilter, bartFilter, StringComparison.Ordinal) &&
                           string.Equals(_lastShipLockerLang, _uiLanguage, StringComparison.Ordinal);

        List<string> wishlistCopy;
        lock (ConfigService.StateSyncRoot)
        {
            var wl = _configService.Current.EngineeringWishlistBlueprints;
            int wlCount = wl?.Count ?? 0;
            bool wlMatches = wlCount == _lastBartenderWishlistIds.Length;
            if (wlMatches && wl is not null)
            {
                for (int i = 0; i < wlCount; i++)
                {
                    if (!string.Equals(wl[i], _lastBartenderWishlistIds[i], StringComparison.Ordinal))
                    {
                        wlMatches = false;
                        break;
                    }
                }
            }
            if (inputsMatch && wlMatches)
                return;

            wishlistCopy = wlCount > 0 && wl is not null ? wl.ToList() : [];
            if (!wlMatches)
                _lastBartenderWishlistIds = wishlistCopy.Count > 0 ? wishlistCopy.ToArray() : [];
        }

        var missingWishlist = EngineeringWishlistService
            .Evaluate(wishlistCopy, s)
            .Where(static r => r.Missing > 0)
            .Select(static r => r.MaterialName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        _lastBackpackSource = s.BackpackInventory;
        _lastShipLockerSource = s.ShipLockerInventory;
        _lastShipLockerQuery = query;
        _lastOnFootFilter = locFilter;
        _lastBartenderFilter = bartFilter;
        _lastShipLockerLang = _uiLanguage;

        var text = OperationsTranslations.ForLanguage(_uiLanguage);
        var unified = UnifiedDataMerger.BuildUnifiedOnFootInventory(s.BackpackInventory, s.ShipLockerInventory, locFilter, missingWishlist);
        if (!string.Equals(bartFilter, "all", StringComparison.OrdinalIgnoreCase))
            unified = unified.Where(i => string.Equals(i.BartenderCategory, bartFilter, StringComparison.OrdinalIgnoreCase)).ToList();

        var items = string.IsNullOrEmpty(query)
            ? unified
            : unified.Where(item =>
                item.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                item.Type.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                item.BartenderReason.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();

        ViewInventory.GridBackpack.ItemsSource = items;
        ViewInventory.TxtShipLockerStatus.Text = s.ShipLockerInventory.Count == 0
            ? text["shipLockerWaiting"]
            : string.Format(UiCulture, text["shipLockerCount"], s.ShipLockerInventory.Count);
    }

    internal void TxtShipLockerSearch_TextChanged(object sender, TextChangedEventArgs e) =>
        DebounceSearch(() => UpdateShipLockerUi(_fileWatcher.State));

    internal void CmbOnFootLocationFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_fileWatcher is null) return;
        UpdateShipLockerUi(_fileWatcher.State);
    }

    private IReadOnlyList<EngineerProgressItem>? _lastEngineersSource;
    private string? _lastEngineersLang;

    private void UpdateEngineersUi(ShipState s)
    {
        if (ViewInventory.GridEngineers is null || ViewInventory.TxtEngineersStatus is null)
            return;

        if (ReferenceEquals(_lastEngineersSource, s.Engineers) &&
            string.Equals(_lastEngineersLang, _uiLanguage, StringComparison.Ordinal))
            return;

        _lastEngineersSource = s.Engineers;
        _lastEngineersLang = _uiLanguage;

        var text = OperationsTranslations.ForLanguage(_uiLanguage);
        if (!ReferenceEquals(ViewInventory.GridEngineers.ItemsSource, s.Engineers))
            ViewInventory.GridEngineers.ItemsSource = s.Engineers;
        ViewInventory.TxtEngineersStatus.Text = s.Engineers.Count == 0
            ? text["engineersWaiting"]
            : string.Format(UiCulture, text["engineersCount"], s.Engineers.Count);
    }

    private string _lastMiningUiSig = "";

    private void UpdateMiningUi(ShipState s)
    {
        if (ViewOperations.TxtProspectorSummary is null || ViewOperations.TxtMiningSessionStats is null || ViewOperations.GridMiningRefined is null)
            return;

        string targetMinerals;
        string targetCores;
        int minPct;
        lock (ConfigService.StateSyncRoot)
        {
            targetMinerals = _configService.Current.MiningTargetMinerals ?? "";
            targetCores = _configService.Current.MiningTargetCores ?? "";
            minPct = _configService.Current.MiningMinPercent;
        }
        var session = s.MiningSession;
        string miningSig = $"{_uiLanguage}|{RuntimeHelpers.GetHashCode(s.LastProspectedAsteroid)}|{s.LastProspectedAsteroid?.Timestamp}|{s.LastProspectedAsteroid?.Remaining:0.#}|{session.TotalRefinedTons}|{session.TonsPerHour:0.0}|{session.AsteroidsProspected}|{RuntimeHelpers.GetHashCode(session.RefinedByMineral)}|{s.CargoUsed}|{s.CargoCapacity}|{s.LimpetCount}|{targetMinerals}|{targetCores}|{minPct}";
        if (string.Equals(miningSig, _lastMiningUiSig, StringComparison.Ordinal))
            return;
        _lastMiningUiSig = miningSig;

        var text = OperationsTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;
        ViewOperations.TxtProspectorSummary.Text = s.LastProspectedAsteroid is { } asteroid
            ? $"{asteroid.Timestamp} · {asteroid.SummaryDisplay} ({asteroid.Remaining.ToString("0.#", culture)}%)"
            : text["prospectorWaiting"];

        if (ViewOperations.TxtProspectorVerdict is not null)
        {
            if (s.LastProspectedAsteroid is { } ast)
            {
                var miningCfg = new AppConfig
                {
                    MiningTargetMinerals = targetMinerals,
                    MiningTargetCores = targetCores,
                    MiningMinPercent = minPct
                };
                var eval = MiningProspectorEvaluator.Evaluate(ast, miningCfg);
                string badge = eval.VerdictCode switch
                {
                    "CORE" => $"★ CORE: {eval.MatchedCore}",
                    "JACKPOT" => $"★ {string.Join(" · ", eval.MaterialMatches.Select(m => $"{m.DisplayName} {m.Proportion:0.#}% >= {m.Threshold}%"))}",
                    "DEPLETED" => "DEPLETED",
                    _ => "SKIP"
                };
                ViewOperations.TxtProspectorVerdict.Text = badge;
                ViewOperations.TxtProspectorVerdict.SetResourceReference(
                    TextBlock.ForegroundProperty,
                    eval.IsJackpot ? "HudAccentBrush" : (eval.IsDepleted ? "HudDangerBrush" : "HudMutedBrush"));
                ViewOperations.TxtProspectorVerdict.Visibility = Visibility.Visible;
            }
            else
            {
                ViewOperations.TxtProspectorVerdict.Visibility = Visibility.Collapsed;
            }
        }

        int nonLimpetCargo = Math.Max(0, s.CargoUsed - s.LimpetCount);
        int cargoFillPct = s.CargoCapacity > 0
            ? (int)Math.Clamp(Math.Round(nonLimpetCargo * 100.0 / s.CargoCapacity), 0, 100)
            : 0;
        ViewOperations.TxtMiningSessionStats.Text = string.Format(
            culture,
            text["miningSessionSummary"],
            session.TotalRefinedTons,
            session.TonsPerHour.ToString("0.0", culture),
            session.AsteroidsProspected,
            cargoFillPct);

        if (!ReferenceEquals(ViewOperations.GridMiningRefined.ItemsSource, session.RefinedByMineral))
            ViewOperations.GridMiningRefined.ItemsSource = session.RefinedByMineral;
    }

    internal void BtnSaveMiningFilter_Click(object sender, RoutedEventArgs e)
    {
        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.MiningTargetMinerals = ViewOperations.TxtMiningTargets.Text.Trim();
            _configService.Current.MiningTargetCores = ViewOperations.TxtMiningTargetCores?.Text.Trim() ?? "";
            if (int.TryParse(ViewOperations.TxtMiningMinPercent.Text.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int pct))
                _configService.Current.MiningMinPercent = Math.Clamp(pct, 1, 100);
            ViewOperations.TxtMiningMinPercent.Text = _configService.Current.MiningMinPercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        bool saved = TrySaveConfig("Mining Filter");
        UpdateMiningUi(_fileWatcher.State);
        _webServer?.RequestImmediateBroadcast();
        if (saved)
            SetStatusBarMessage(OperationsTranslations.ForLanguage(_uiLanguage)["miningFilterSaved"]);
    }

    internal void BtnResetMiningSession_Click(object sender, RoutedEventArgs e)
    {
        _fileWatcher.ResetMiningSession();
    }

    private AsteroidRespawnSnapshot? _lastAsteroidRespawnsSnap;
    private string _lastAsteroidRespawnsLang = "";
    private bool _lastAsteroidRespawnsHideLoc;
    private string _lastAsteroidRespawnsUiSig = "";

    private void UpdateAsteroidRespawnsUi()
    {
        if (ViewOperations.GridAsteroidRespawns is null || ViewOperations.TxtAsteroidRespawnSummary is null)
            return;

        bool privacyHide = GetDesktopPrivacyFlags().HideLocation;
        var snap = _asteroidRespawns.GetSnapshot(language: _uiLanguage, hideSensitiveLocation: privacyHide);
        if (ReferenceEquals(snap, _lastAsteroidRespawnsSnap) &&
            string.Equals(_uiLanguage, _lastAsteroidRespawnsLang, StringComparison.Ordinal) &&
            privacyHide == _lastAsteroidRespawnsHideLoc)
            return;
        _lastAsteroidRespawnsSnap = snap;
        _lastAsteroidRespawnsLang = _uiLanguage;
        _lastAsteroidRespawnsHideLoc = privacyHide;
        string sig = $"{_uiLanguage}|{(privacyHide ? 1 : 0)}|{snap.Summary}|" +
            string.Join('|', snap.Entries.Select(static e => $"{e.Id}:{e.StatusBadge}:{e.RemainingDisplay}:{e.SystemName}"));
        if (string.Equals(sig, _lastAsteroidRespawnsUiSig, StringComparison.Ordinal))
            return;
        _lastAsteroidRespawnsUiSig = sig;

        ViewOperations.TxtAsteroidRespawnSummary.Text = snap.Summary;
        ViewOperations.GridAsteroidRespawns.ItemsSource = snap.Entries;
        RefreshOperationsAndActivityDeckBadges();

        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        if (ViewOperations.TxtRespawnRing is not null && ops.TryGetValue("asteroidRespawnRingPh", out var ringPh))
            ViewOperations.TxtRespawnRing.ToolTip = ringPh;
        if (ViewOperations.TxtRespawnMineral is not null && ops.TryGetValue("asteroidRespawnMineralPh", out var minPh))
            ViewOperations.TxtRespawnMineral.ToolTip = minPh;
    }

    internal void BtnMarkLaserRespawn_Click(object sender, RoutedEventArgs e)
    {
        _asteroidRespawns.MarkRingMined("laser", ViewOperations.TxtRespawnRing?.Text, ViewOperations.TxtRespawnMineral?.Text);
        if (ViewOperations.TxtRespawnRing is not null) ViewOperations.TxtRespawnRing.Text = "";
        if (ViewOperations.TxtRespawnMineral is not null) ViewOperations.TxtRespawnMineral.Text = "";
        SetStatusBarMessage(OperationsTranslations.ForLanguage(_uiLanguage)["asteroidRespawnSavedToast"]);
    }

    internal void BtnMarkCoreRespawn_Click(object sender, RoutedEventArgs e)
    {
        _asteroidRespawns.MarkRingMined("core", ViewOperations.TxtRespawnRing?.Text, ViewOperations.TxtRespawnMineral?.Text);
        if (ViewOperations.TxtRespawnRing is not null) ViewOperations.TxtRespawnRing.Text = "";
        if (ViewOperations.TxtRespawnMineral is not null) ViewOperations.TxtRespawnMineral.Text = "";
        SetStatusBarMessage(OperationsTranslations.ForLanguage(_uiLanguage)["asteroidRespawnSavedToast"]);
    }

    internal void BtnDeleteRespawn_Click(object sender, RoutedEventArgs e)
    {
        if (ViewOperations.GridAsteroidRespawns?.SelectedItem is AsteroidRespawnRow row)
            _asteroidRespawns.RemoveEntry(row.Id);
    }

    internal void BtnClearReadyRespawns_Click(object sender, RoutedEventArgs e)
    {
        _asteroidRespawns.ClearReady();
    }

    private CommsHubSnapshot? _lastCommsSnap;
    private string _lastCommsLang = "";
    private bool _lastCommsMaskSender;
    private bool _lastCommsMaskBody;
    private string _lastCommsMessagesSig = "";
    private string _lastCommsPresetsSig = "";

    private void UpdateCommsHubUi()
    {
        if (ViewActivity.GridCommsFeed is null || ViewActivity.CommsQuickReplyButtonsPanel is null)
            return;

        var privacy = GetDesktopPrivacyFlags();
        bool maskSender = privacy.HideTargetsAndCmdr;
        bool maskBody = privacy.Active && (privacy.HideLocation || privacy.HideCarrier || privacy.HideTargetsAndCmdr);
        var snap = _commsHub.GetSnapshot(maskSender, _fileWatcher.State, maskBody);
        if (ReferenceEquals(snap, _lastCommsSnap) &&
            string.Equals(_uiLanguage, _lastCommsLang, StringComparison.Ordinal) &&
            maskSender == _lastCommsMaskSender &&
            maskBody == _lastCommsMaskBody)
            return;
        _lastCommsSnap = snap;
        _lastCommsLang = _uiLanguage;
        _lastCommsMaskSender = maskSender;
        _lastCommsMaskBody = maskBody;

        if (ViewActivity.ChkCommsTranslator is not null && ViewActivity.ChkCommsTranslator.IsChecked != snap.TranslatorEnabled)
            ViewActivity.ChkCommsTranslator.IsChecked = snap.TranslatorEnabled;
        if (ViewActivity.ChkCommsSpeakTts is not null && ViewActivity.ChkCommsSpeakTts.IsChecked != snap.SpeakTranslations)
            ViewActivity.ChkCommsSpeakTts.IsChecked = snap.SpeakTranslations;

        string msgSig = $"{_uiLanguage}|{(maskSender ? 1 : 0)}|{(maskBody ? 1 : 0)}|{snap.Messages.Count}|" +
            (snap.Messages.Count > 0
                ? $"{snap.Messages[0].TimestampDisplay}:{snap.Messages[0].Sender}:{snap.Messages[0].TranslatedText}:{snap.Messages[^1].TimestampDisplay}:{snap.Messages[^1].Sender}:{snap.Messages[^1].TranslatedText}"
                : "");
        if (!string.Equals(msgSig, _lastCommsMessagesSig, StringComparison.Ordinal))
        {
            _lastCommsMessagesSig = msgSig;
            ViewActivity.GridCommsFeed.ItemsSource = snap.Messages;
        RefreshOperationsAndActivityDeckBadges();
        }

        string presetsSig = $"{_uiLanguage}|" + string.Join('|', snap.QuickReplies.Select(static p => $"{p.Id}:{p.Channel}:{p.Label}:{p.Message}"));
        if (!string.Equals(presetsSig, _lastCommsPresetsSig, StringComparison.Ordinal))
        {
            _lastCommsPresetsSig = presetsSig;
            ViewActivity.CommsQuickReplyButtonsPanel.Children.Clear();
            var btnStyle = TryFindResource("HudButtonStyle") as Style;
            foreach (var preset in snap.QuickReplies)
            {
                var btn = new System.Windows.Controls.Button
                {
                    Content = $"{preset.Channel} {preset.Label}",
                    Tag = preset.Id,
                    ToolTip = preset.Message,
                    Focusable = false,
                    MinHeight = 38,
                    Padding = new Thickness(10, 4, 10, 4),
                    Margin = new Thickness(0, 0, 6, 4)
                };
                if (btnStyle is not null)
                    btn.Style = btnStyle;
                btn.Click += BtnCommsPreset_Click;
                ViewActivity.CommsQuickReplyButtonsPanel.Children.Add(btn);
            }
        }

        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        if (ViewActivity.TxtCommsCustomMsg is not null && ops.TryGetValue("commsCustomMsgPh", out var msgPh))
            ViewActivity.TxtCommsCustomMsg.ToolTip = msgPh;
    }

    private async void BtnCommsPreset_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Comms Quick Reply", async () =>
        {
            if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string presetId)
                return;
            btn.IsEnabled = false;
            try
            {
                var (ok, status) = await _commsHub.SendQuickReplyByIdAsync(presetId, _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                var ops = OperationsTranslations.ForLanguage(_uiLanguage);
                SetStatusBarMessage(ok ? string.Format(ops["commsSentToast"], status) : status);
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                    btn.IsEnabled = true;
            }
        });

    internal void ChkCommsTranslator_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = ViewActivity.ChkCommsTranslator?.IsChecked == true;
        _commsHub.UpdateSettings(translatorEnabled: enabled);
    }

    internal void ChkCommsSpeakTts_Click(object sender, RoutedEventArgs e)
    {
        bool speak = ViewActivity.ChkCommsSpeakTts?.IsChecked == true;
        _commsHub.UpdateSettings(speakTranslations: speak);
    }

    internal void BtnClearCommsFeed_Click(object sender, RoutedEventArgs e)
    {
        _commsHub.ClearMessages();
    }

    internal async void BtnSendCommsCustom_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Comms Custom Chat", async () =>
        {
            if (ViewActivity.BtnSendCommsCustom is not null)
                ViewActivity.BtnSendCommsCustom.IsEnabled = false;
            try
            {
                string channel = (ViewActivity.CmbCommsChannel?.SelectedValue as string) ?? "/l";
                string msg = ViewActivity.TxtCommsCustomMsg?.Text ?? "";
                var (ok, status) = await _commsHub.SendCustomChatAsync(channel, msg, _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                if (ok && ViewActivity.TxtCommsCustomMsg is not null)
                    ViewActivity.TxtCommsCustomMsg.Text = "";
                var ops = OperationsTranslations.ForLanguage(_uiLanguage);
                SetStatusBarMessage(ok ? string.Format(ops["commsSentToast"], status) : status);
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && ViewActivity.BtnSendCommsCustom is not null)
                    ViewActivity.BtnSendCommsCustom.IsEnabled = true;
            }
        });

    internal void BtnSaveCommsPreset_Click(object sender, RoutedEventArgs e)
    {
        string channel = (ViewActivity.CmbCommsChannel?.SelectedValue as string) ?? "/l";
        string msg = (ViewActivity.TxtCommsCustomMsg?.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(msg))
            return;
        string label = msg.Length > 18 ? msg[..18] : msg;
        _commsHub.SaveQuickReplyPreset(null, label, channel, msg);
        if (ViewActivity.TxtCommsCustomMsg is not null)
            ViewActivity.TxtCommsCustomMsg.Text = "";
        SetStatusBarMessage(OperationsTranslations.ForLanguage(_uiLanguage)["commsPresetSavedToast"]);
    }

    private string _lastSynthesisUiSig = "";
    private string _lastUnlockRoadmapUiSig = "";
    private string _lastQuickFlipUiSig = "";

    private void UpdateSynthesisAdvisorUi(ShipState state)
    {
        if (ViewInventory.GridSynthesisAdvisor is null || ViewInventory.TxtSynthesisSummary is null)
            return;
        string sig = $"{_uiLanguage}|{RuntimeHelpers.GetHashCode(state.MaterialsInventory)}|{state.MaterialsInventory.Count}|{state.CurrentSystem}";
        if (string.Equals(sig, _lastSynthesisUiSig, StringComparison.Ordinal))
            return;
        _lastSynthesisUiSig = sig;
        var snap = SynthesisAdvisorService.Evaluate(state, _uiLanguage);
        ViewInventory.TxtSynthesisSummary.Text = snap.Summary;
        if (ViewInventory.TxtSynthesisEdgeWarning is not null)
        {
            ViewInventory.TxtSynthesisEdgeWarning.Text = snap.EdgeWarningBanner;
            ViewInventory.TxtSynthesisEdgeWarning.Visibility = snap.LowJumponiumEdgeWarning ? Visibility.Visible : Visibility.Collapsed;
        }
        ViewInventory.GridSynthesisAdvisor.ItemsSource = snap.Recipes;
    }

    private void UpdateUnlockRoadmapUi(ShipState state)
    {
        if (ViewInventory.GridUnlockRoadmap is null || ViewInventory.TxtUnlockRoadmapSummary is null)
            return;
        string sig = $"{_uiLanguage}|{RuntimeHelpers.GetHashCode(state.Engineers)}|{RuntimeHelpers.GetHashCode(state.MaterialsInventory)}|{RuntimeHelpers.GetHashCode(state.CargoInventory)}|{RuntimeHelpers.GetHashCode(state.ShipLockerInventory)}";
        if (string.Equals(sig, _lastUnlockRoadmapUiSig, StringComparison.Ordinal))
            return;
        _lastUnlockRoadmapUiSig = sig;
        var snap = UnlockRoadmapService.Evaluate(state, _uiLanguage);
        ViewInventory.TxtUnlockRoadmapSummary.Text = snap.Summary;
        ViewInventory.GridUnlockRoadmap.ItemsSource = snap.Rows;
    }

    private bool _updatingSandboxControls;
    private StationQuickFlipItem? _topQuickFlipItem;

    private void UpdateStationQuickFlipUi(ShipState state)
    {
        if (ViewInventory.GridQuickFlips is null || ViewInventory.TxtQuickFlipSummary is null)
            return;
        bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
        string sig = $"{_uiLanguage}|{(hideLocation ? 1 : 0)}|{state.Market.Timestamp?.Ticks ?? 0}|{RuntimeHelpers.GetHashCode(state.Market.Items)}|{state.CargoUsed}|{state.CargoCapacity}";
        if (string.Equals(sig, _lastQuickFlipUiSig, StringComparison.Ordinal))
            return;
        _lastQuickFlipUiSig = sig;
        var snap = StationQuickFlipEvaluator.Evaluate(state, _uiLanguage, hideLocation);
        _topQuickFlipItem = snap.Items.FirstOrDefault();
        ViewInventory.TxtQuickFlipSummary.Text = snap.Summary;
        ViewInventory.GridQuickFlips.ItemsSource = snap.Items;
        if (ViewInventory.BtnQuickFlipFindArdent is not null)
        {
            ViewInventory.BtnQuickFlipFindArdent.Visibility = _configService.Current.EnableArdentMarketApi ? Visibility.Visible : Visibility.Collapsed;
            ViewInventory.BtnQuickFlipFindArdent.IsEnabled = _topQuickFlipItem is not null;
        }
    }

    internal async void BtnQuickFlipFindArdent_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Ardent Quick-Flip Buyer Search", async () =>
        {
            if (!_configService.Current.EnableArdentMarketApi)
            {
                SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["ardentDisabledMsg"]}");
                return;
            }
            var item = ViewInventory.GridQuickFlips?.SelectedItem as StationQuickFlipItem ?? _topQuickFlipItem;
            if (item is null)
                return;

            if (ViewInventory.TxtArdentCommodity is not null)
                ViewInventory.TxtArdentCommodity.Text = item.DisplayName;
            if (ViewInventory.CmbArdentMode is not null)
                ViewInventory.CmbArdentMode.SelectedIndex = 0;
            if (ViewInventory.TabInvMarketArdent?.Visibility == Visibility.Visible && ViewInventory.InvMarketDeckTabs is not null)
                ViewInventory.InvMarketDeckTabs.SelectedIndex = 3;

            await SearchArdentMarketAsync(item.RecommendedMinDemand);
        });

    private TargetShipState? _lastTargetUiRef;
    private int _lastTargetEncountersCount = -1;
    private string _lastTargetUiLang = "";
    private (int Kills, long Pending, double Cph, IReadOnlyList<CombatFactionItem> Factions, bool HideCredits, string Lang)? _lastCombatSessionKey;
    private IReadOnlyList<MassacreStackItem>? _lastMassacreStacksSource;
    private string? _lastMassacreLang;
    private bool _lastMassacreHideCredits;
    private bool _lastCombatHideCredits;
    private string _lastCombatFactionsMaskedSig = "";

    private void UpdateTargetAndCombatUi(ShipState s)
    {
        var flight = FlightTranslations.ForLanguage(_uiLanguage);
        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;

        if (TargetShipCard is not null && TxtTargetHeader is not null && TxtTargetStatus is not null && TxtTargetVitals is not null)
        {
            int encCount = _tacticalEncounters.Count;
            if (!ReferenceEquals(s.CurrentTarget, _lastTargetUiRef) ||
                encCount != _lastTargetEncountersCount ||
                !string.Equals(_uiLanguage, _lastTargetUiLang, StringComparison.Ordinal))
            {
                _lastTargetUiRef = s.CurrentTarget;
                _lastTargetEncountersCount = encCount;
                _lastTargetUiLang = _uiLanguage;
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

                    if (TxtTargetTacticalBadge is not null)
                    {
                        var badges = new List<string>();
                        if (t.IsMassacreTarget)
                            badges.Add("🎯 MASSACRE TARGET");
                        if (!string.IsNullOrWhiteSpace(t.PilotName) && _tacticalEncounters.Lookup(t.PilotName) is { } rec)
                        {
                            if (!string.IsNullOrWhiteSpace(rec.WatchlistTag))
                                badges.Add($"🏷 {rec.WatchlistTag.ToUpper(culture)}");
                            if (rec.InterdictionsByPilot > 0)
                                badges.Add($"⚠ INTERDICTOR ×{rec.InterdictionsByPilot}");
                            if (rec.TimesSeen > 1)
                                badges.Add($"👁 ×{rec.TimesSeen}");
                        }
                        TxtTargetTacticalBadge.Text = string.Join("  ·  ", badges);
                        TxtTargetTacticalBadge.Visibility = badges.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                    }
                    UpdateDeckTabBadge(BadgeFlightTactical, TxtBadgeFlightTactical, 1, isAlert: t.IsWanted);
                }
                else
                {
                    TargetShipCard.Visibility = Visibility.Collapsed;
                    if (TxtTargetTacticalBadge is not null)
                        TxtTargetTacticalBadge.Visibility = Visibility.Collapsed;
                    UpdateDeckTabBadge(BadgeFlightTactical, TxtBadgeFlightTactical, 0);
                }
            }
        }

        bool hideCredits = GetDesktopPrivacyFlags().HideCredits;
        if (TxtCombatSessionStats is not null && GridCombatFactions is not null)
        {
            var combat = s.CombatSession;
            var combatKey = (combat.TotalKills, combat.PendingCredits, combat.CreditsPerHour, combat.ByFaction, hideCredits, _uiLanguage);
            if (_lastCombatSessionKey is not { } prevCombat ||
                prevCombat.Kills != combatKey.Item1 ||
                prevCombat.Pending != combatKey.Item2 ||
                !prevCombat.Cph.Equals(combatKey.Item3) ||
                !ReferenceEquals(prevCombat.Factions, combatKey.Item4) ||
                prevCombat.HideCredits != combatKey.Item5 ||
                !string.Equals(prevCombat.Lang, combatKey.Item6, StringComparison.Ordinal))
            {
                _lastCombatSessionKey = combatKey;
                TxtCombatSessionStats.Text = hideCredits
                    ? $"{combat.TotalKills} kills · {StreamerPrivacyService.RedactedTag}"
                    : string.Format(
                        culture,
                        ops["combatSessionSummary"],
                        combat.TotalKills,
                        combat.PendingCredits,
                        combat.CreditsPerHour);
                if (hideCredits)
                {
                    string maskedSig = $"{combat.TotalKills}|{combat.ByFaction.Count}|" +
                        string.Join("|", combat.ByFaction.Select(static f => $"{f.Faction}:{f.Kills}"));
                    if (!_lastCombatHideCredits || !string.Equals(maskedSig, _lastCombatFactionsMaskedSig, StringComparison.Ordinal))
                    {
                        _lastCombatFactionsMaskedSig = maskedSig;
                        GridCombatFactions.ItemsSource = combat.ByFaction
                            .Select(static f => new CombatFactionItem { Faction = f.Faction, Kills = f.Kills, PendingCredits = 0 })
                            .ToList();
                    }
                }
                else if (_lastCombatHideCredits || !ReferenceEquals(GridCombatFactions.ItemsSource, combat.ByFaction))
                {
                    _lastCombatFactionsMaskedSig = "";
                    GridCombatFactions.ItemsSource = combat.ByFaction;
                }
                _lastCombatHideCredits = hideCredits;
                _badgeCombatFactionsCount = combat.ByFaction.Count;
                RefreshCombatCompositeBadges();
            }
        }

        if (TxtMassacreSummary is not null && GridMassacreStacks is not null &&
            (!ReferenceEquals(_lastMassacreStacksSource, s.MassacreStacks) ||
             !string.Equals(_lastMassacreLang, _uiLanguage, StringComparison.Ordinal) ||
             _lastMassacreHideCredits != hideCredits))
        {
            _lastMassacreStacksSource = s.MassacreStacks;
            _lastMassacreLang = _uiLanguage;
            _lastMassacreHideCredits = hideCredits;

            if (s.MassacreStacks.Count == 0)
            {
                TxtMassacreSummary.Text = ops["massacreEmpty"];
            }
            else
            {
                int totalMissions = s.MassacreStacks.Sum(static m => m.MissionCount);
                int effectiveKills = s.MassacreStacks.GroupBy(static m => m.TargetFaction, StringComparer.OrdinalIgnoreCase)
                    .Sum(static g => g.Max(static x => x.RequiredKills));
                long totalReward = hideCredits ? 0 : s.MassacreStacks.Sum(static m => m.TotalReward);
                TxtMassacreSummary.Text = hideCredits
                    ? $"{totalMissions} missions · {effectiveKills} kills · {StreamerPrivacyService.RedactedTag}"
                    : string.Format(
                        culture,
                        ops["massacreSummary"],
                        totalMissions,
                        effectiveKills,
                        totalReward);
            }

            if (hideCredits)
            {
                GridMassacreStacks.ItemsSource = s.MassacreStacks
                    .Select(static m => new MassacreStackItem
                    {
                        IssuingFaction = m.IssuingFaction,
                        TargetFaction = m.TargetFaction,
                        MissionCount = m.MissionCount,
                        RequiredKills = m.RequiredKills,
                        TotalReward = 0
                    })
                    .ToList();
            }
            else if (!ReferenceEquals(GridMassacreStacks.ItemsSource, s.MassacreStacks))
            {
                GridMassacreStacks.ItemsSource = s.MassacreStacks;
            }
            _badgeCombatMassacresCount = s.MassacreStacks.Count;
            RefreshCombatCompositeBadges();
        }
    }

    private void BtnResetCombatSession_Click(object sender, RoutedEventArgs e)
    {
        _fileWatcher.ResetCombatSession();
    }

    private int _pipPresetInFlight;

    private async void BtnPipPreset_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("PIP Preset", async () =>
        {
            if (sender is not FrameworkElement { Tag: string preset } || string.IsNullOrWhiteSpace(preset))
                return;
            if (Interlocked.CompareExchange(ref _pipPresetInFlight, 1, 0) != 0)
                return;

            try
            {
                IReadOnlyList<string> seq = PipAdvisorEngine.GetPresetSequence(preset);
                foreach (string step in seq)
                {
                    _windowLifetimeCts.Token.ThrowIfCancellationRequested();
                    await _inputSimulator.ExecuteActionAsync(step, _windowLifetimeCts.Token);
                    await Task.Delay(55, _windowLifetimeCts.Token);
                }
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                    SetStatusBarMessage($"⚡ PIP: {preset}");
            }
            catch (OperationCanceledException) when (_isExplicitExit || _windowLifetimeCts.IsCancellationRequested)
            {
            }
            finally
            {
                Interlocked.Exchange(ref _pipPresetInFlight, 0);
            }
        });

    private void RefreshTacticalEncountersUi()
    {
        _lastTargetUiRef = null;
        _lastTargetEncountersCount = -1;
        if (GridTacticalEncounters is null)
            return;
        var p = GetDesktopPrivacyFlags();
        var recent = _tacticalEncounters.GetRecent(30, p.HideLocation, p.HideTargetsAndCmdr);
        GridTacticalEncounters.ItemsSource = recent;
        bool hasHostile = recent.Any(static r =>
            string.Equals(r.WatchlistTag, "Hostile", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(r.WatchlistTag, "Ganker", StringComparison.OrdinalIgnoreCase));
        UpdateDeckTabBadge(BadgeCombatWatchlist, TxtBadgeCombatWatchlist, recent.Count, isAlert: hasHostile);
    }

    private void GridTacticalEncounters_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GridTacticalEncounters?.SelectedItem is not TacticalEncounterRecord rec || IsRedactedText(rec.PilotName))
            return;
        if (TxtWatchlistPilot is not null)
            TxtWatchlistPilot.Text = rec.PilotName;
        if (TxtWatchlistNotes is not null)
            TxtWatchlistNotes.Text = rec.WatchlistNotes;
        if (CmbWatchlistTag is not null)
        {
            foreach (var item in CmbWatchlistTag.Items.OfType<ComboBoxItem>())
            {
                string itemTag = item.Tag?.ToString() ?? item.Content?.ToString() ?? "";
                if (string.Equals(itemTag, rec.WatchlistTag ?? "", StringComparison.OrdinalIgnoreCase))
                {
                    CmbWatchlistTag.SelectedItem = item;
                    break;
                }
            }
        }
    }

    private void BtnSaveWatchlistTag_Click(object sender, RoutedEventArgs e)
    {
        string pilot = TxtWatchlistPilot?.Text.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(pilot))
            return;
        string tag = (CmbWatchlistTag?.SelectedItem as ComboBoxItem) is { } selectedItem
            ? (selectedItem.Tag?.ToString() ?? selectedItem.Content?.ToString() ?? "")
            : "";
        string notes = TxtWatchlistNotes?.Text.Trim() ?? "";
        if (_tacticalEncounters.SetWatchlistTag(pilot, tag, notes))
        {
            RefreshTacticalEncountersUi();
            UpdateTargetAndCombatUi(GetDesktopSanitizedState());
            string shownPilot = GetDesktopPrivacyFlags().HideTargetsAndCmdr ? StreamerPrivacyService.RedactedTag : pilot;
            var st = SettingsTranslations.ForLanguage(_uiLanguage);
            SetStatusBarMessage($"🏷 {string.Format(UiCulture, st["statusWatchlistUpdatedFmt"], shownPilot, string.IsNullOrEmpty(tag) ? st["statusWatchlistClearedTag"] : tag)}");
        }
    }

    private void BtnExportEncountersCsv_Click(object sender, RoutedEventArgs e) =>
        RunUi("Export Tactical Encounters", () =>
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                FileName = $"hudnopy-tactical-encounters-{DateTime.Now:yyyyMMdd-HHmm}.csv",
                Filter = "CSV (*.csv)|*.csv"
            };
            if (dlg.ShowDialog(this) != true)
                return;
            if (JournalEventHelpers.HasReparsePointInPath(dlg.FileName))
            {
                SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["statusSymlinkWriteBlocked"]}");
                return;
            }
            var p = GetDesktopPrivacyFlags();
            JournalEventHelpers.AtomicWriteUtf8File(dlg.FileName, _tacticalEncounters.ExportCsv(p.HideLocation, p.HideTargetsAndCmdr));
            SetStatusBarMessage($"⬇ {string.Format(UiCulture, SettingsTranslations.ForLanguage(_uiLanguage)["statusExportedCsvFmt"], Path.GetFileName(dlg.FileName))}");
        });

    private async void ChkAutoContextDeck_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Toggle Auto-Context Deck", async () =>
        {
            if (_suppressEvents)
                return;
            lock (ConfigService.StateSyncRoot)
                _configService.Current.AutoContextDeck = ChkAutoContextDeck.IsChecked == true;
            TrySaveConfig("Auto-Context Deck");
            if (_configService.Current.AutoContextDeck)
                RefreshDesktopDeckLiveStatesIfVisible(_fileWatcher.State);
            await _webServer.BroadcastStateAsync();
        });

    private bool _syncingSurfaceTargetUi;

    private IReadOnlyList<MissionItem>? _lastMissionsGroupedSource;
    private IReadOnlyList<CargoItem>? _lastMissionsCargoSource;
    private string? _lastMissionsGroupedLang;
    private bool _lastMissionsGroupedHideCredits;

    /// <summary>
    /// Displays active missions grouped by destination star system and warns about missing delivery cargo.
    /// </summary>
    private void UpdateMissionsGroupedSummary(ShipState s)
    {
        if (ViewOperations.TxtMissionsGroupedSummary is null || ViewOperations.TxtMissionsCargoWarning is null)
            return;

        bool hideCredits = GetDesktopPrivacyFlags().HideCredits;
        if (ReferenceEquals(_lastMissionsGroupedSource, s.ActiveMissions) &&
            ReferenceEquals(_lastMissionsCargoSource, s.CargoInventory) &&
            string.Equals(_lastMissionsGroupedLang, _uiLanguage, StringComparison.Ordinal) &&
            _lastMissionsGroupedHideCredits == hideCredits)
            return;

        _lastMissionsGroupedSource = s.ActiveMissions;
        _lastMissionsCargoSource = s.CargoInventory;
        _lastMissionsGroupedLang = _uiLanguage;
        _lastMissionsGroupedHideCredits = hideCredits;

        if (s.ActiveMissions.Count == 0)
        {
            ViewOperations.TxtMissionsGroupedSummary.Visibility = Visibility.Collapsed;
            ViewOperations.TxtMissionsCargoWarning.Visibility = Visibility.Collapsed;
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
                string crText = hideCredits
                    ? StreamerPrivacyService.RedactedTag
                    : (totalCr >= 1_000_000 ? $"{(totalCr / 1_000_000.0).ToString("0.0", culture)}M CR" : $"{totalCr.ToString("N0", culture)} CR");
                return tons > 0 ? $"{g.Key} ({g.Count()} · {crText} · {tons} t)" : $"{g.Key} ({g.Count()} · {crText})";
            })
            .ToList();

        if (groups.Count > 0)
        {
            ViewOperations.TxtMissionsGroupedSummary.Text = string.Format(ops["missionsBySystem"], string.Join("  |  ", groups));
            ViewOperations.TxtMissionsGroupedSummary.Visibility = Visibility.Visible;
        }
        else
        {
            ViewOperations.TxtMissionsGroupedSummary.Visibility = Visibility.Collapsed;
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
            ViewOperations.TxtMissionsCargoWarning.Text = string.Format(ops["missionsMissingCargo"], string.Join(", ", missing.Take(4)));
            ViewOperations.TxtMissionsCargoWarning.Visibility = Visibility.Visible;
        }
        else
        {
            ViewOperations.TxtMissionsCargoWarning.Visibility = Visibility.Collapsed;
        }
    }

    private IReadOnlyList<CargoItem>? _lastTradeCargoSource;
    private IReadOnlyList<MarketCommodityItem>? _lastTradeMarketSource;
    private IReadOnlyList<ColonisationResourceItem>? _lastTradeColSource;
    private int _lastTradeColCount = -1;
    private string? _lastTradeLang;
    private bool _lastTradeHideCredits;

    /// <summary>
    /// Cross-references carried cargo against the current station market, colonisation needs, and Fleet Carrier cargo.
    /// </summary>
    private void UpdateCargoTradeProfitUi(ShipState s)
    {
        if (ViewInventory.TxtCargoTradeProfitSummary is null)
            return;

        bool hideCredits = GetDesktopPrivacyFlags().HideCredits;
        var marketItems = s.Market?.Items;
        var colResources = s.Colonisation?.Resources;
        int colCount = colResources?.Count ?? 0;
        if (ReferenceEquals(_lastTradeCargoSource, s.CargoInventory) &&
            ReferenceEquals(_lastTradeMarketSource, marketItems) &&
            ReferenceEquals(_lastTradeColSource, colResources) &&
            _lastTradeColCount == colCount &&
            _lastTradeHideCredits == hideCredits &&
            string.Equals(_lastTradeLang, _uiLanguage, StringComparison.Ordinal))
            return;

        _lastTradeCargoSource = s.CargoInventory;
        _lastTradeMarketSource = marketItems;
        _lastTradeColSource = colResources;
        _lastTradeColCount = colCount;
        _lastTradeHideCredits = hideCredits;
        _lastTradeLang = _uiLanguage;

        if (s.CargoInventory.Count == 0)
        {
            ViewInventory.TxtCargoTradeProfitSummary.Visibility = Visibility.Collapsed;
            return;
        }

        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;
        var notes = new List<string>();

        if (!hideCredits && s.Market?.Items is { Count: > 0 })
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
            ViewInventory.TxtCargoTradeProfitSummary.Text = string.Join("  |  ", notes);
            ViewInventory.TxtCargoTradeProfitSummary.Visibility = Visibility.Visible;
        }
        else
        {
            ViewInventory.TxtCargoTradeProfitSummary.Visibility = Visibility.Collapsed;
        }
    }

    private BulkSalesTaxItem? _topBulkTaxItem;
    private (bool Docked, string DockedStationType, IReadOnlyList<CargoItem> Cargo, MarketSnapshot? Market, string Station, bool HideLoc, bool ArdentOn, string Lang)? _lastBulkTaxInputKey;
    private string _lastBulkTaxUiSig = "";

    private void UpdateBulkSalesTaxUi(ShipState rawState)
    {
        if (ViewInventory.BulkSalesTaxCard is null || ViewInventory.GridBulkSalesTax is null)
            return;

        bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
        bool ardentOn = _configService.Current.EnableArdentMarketApi;
        var inputKey = (
            Docked: rawState.Docked,
            DockedStationType: rawState.DockedStationType ?? "",
            Cargo: rawState.CargoInventory,
            Market: rawState.Market,
            Station: rawState.StationName ?? "",
            HideLoc: hideLocation,
            ArdentOn: ardentOn,
            Lang: _uiLanguage);
        if (_lastBulkTaxInputKey is { } prev &&
            prev.Docked == inputKey.Docked &&
            string.Equals(prev.DockedStationType, inputKey.DockedStationType, StringComparison.Ordinal) &&
            ReferenceEquals(prev.Cargo, inputKey.Cargo) &&
            ReferenceEquals(prev.Market, inputKey.Market) &&
            string.Equals(prev.Station, inputKey.Station, StringComparison.Ordinal) &&
            prev.HideLoc == inputKey.HideLoc &&
            prev.ArdentOn == inputKey.ArdentOn &&
            string.Equals(prev.Lang, inputKey.Lang, StringComparison.Ordinal))
        {
            return;
        }
        _lastBulkTaxInputKey = inputKey;

        var snap = BulkSalesTaxEvaluator.Evaluate(rawState, hideSensitiveLocation: hideLocation);
        string sig = snap.HasWarnings && snap.Items.Count > 0
            ? $"{_uiLanguage}|{hideLocation}|{ardentOn}|{snap.StationName}|{snap.AffectedCount}|" +
              string.Join('|', snap.Items.Select(static i => $"{i.CommodityKey}:{i.CargoCount}:{i.StationDemand}:{i.DemandPercent:0.0}"))
            : $"{_uiLanguage}|{hideLocation}|{ardentOn}";
        if (string.Equals(sig, _lastBulkTaxUiSig, StringComparison.Ordinal))
            return;
        _lastBulkTaxUiSig = sig;

        if (!snap.HasWarnings || snap.Items.Count == 0)
        {
            _topBulkTaxItem = null;
            ViewInventory.BulkSalesTaxCard.Visibility = Visibility.Collapsed;
            ViewInventory.GridBulkSalesTax.ItemsSource = null;
            if (ViewInventory.TxtMarketBulkTaxBanner is not null)
            {
                ViewInventory.TxtMarketBulkTaxBanner.Text = "";
                ViewInventory.TxtMarketBulkTaxBanner.Visibility = Visibility.Collapsed;
            }
            return;
        }

        _topBulkTaxItem = snap.Items[0];
        ViewInventory.BulkSalesTaxCard.Visibility = Visibility.Visible;
        ViewInventory.TxtBulkSalesTaxSummary.Text = snap.Summary;
        ViewInventory.GridBulkSalesTax.ItemsSource = snap.Items;
        if (ViewInventory.BtnBulkTaxFindArdent is not null)
            ViewInventory.BtnBulkTaxFindArdent.Visibility = _configService.Current.EnableArdentMarketApi ? Visibility.Visible : Visibility.Collapsed;
        if (ViewInventory.TxtMarketBulkTaxBanner is not null)
        {
            ViewInventory.TxtMarketBulkTaxBanner.Text = snap.Summary;
            ViewInventory.TxtMarketBulkTaxBanner.Visibility = Visibility.Visible;
        }
    }

    internal async void BtnBulkTaxFindArdent_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Ardent No-Bulk-Tax Search", async () =>
        {
            if (_topBulkTaxItem is not { } item)
                return;

            if (NavInventory is not null)
                NavInventory.IsChecked = true;
            if (SectionNavigationItems?.Children
                .OfType<System.Windows.Controls.Button>()
                .FirstOrDefault(b => ReferenceEquals(b.Tag, ViewInventory.OperationsMarketSection)) is { } marketBtn)
            {
                SectionNavigationButton_Click(marketBtn, new RoutedEventArgs());
            }
            if (ViewInventory.TxtArdentCommodity is not null)
                ViewInventory.TxtArdentCommodity.Text = item.DisplayName;
            if (ViewInventory.CmbArdentMode is not null)
                ViewInventory.CmbArdentMode.SelectedIndex = 0;
            if (ViewInventory.TabInvMarketArdent?.Visibility == Visibility.Visible && ViewInventory.InvMarketDeckTabs is not null)
                ViewInventory.InvMarketDeckTabs.SelectedIndex = 3;

            await SearchArdentMarketAsync(item.RecommendedMinDemand);
        });

    private string _lastStoredModsUiSig = "";
    private string _lastPassengerAdvisorUiSig = "";

    internal void StoredModulesFilter_Changed(object sender, EventArgs e)
    {
        _lastStoredModsUiSig = "";
        UpdateStoredModulesOptimizerUi(GetDesktopSanitizedState());
    }

    private void UpdateStoredModulesOptimizerUi(ShipState s)
    {
        if (ViewInventory.StoredModulesCard is null || ViewInventory.GridStoredModules is null)
            return;

        if (s.StoredModules.Count == 0)
        {
            _lastStoredModsUiSig = "";
            ViewInventory.StoredModulesCard.Visibility = Visibility.Visible;
            if (ViewInventory.TxtStoredModulesOptimizerSummary is not null)
                ViewInventory.TxtStoredModulesOptimizerSummary.Text = "";
            ViewInventory.GridStoredModules.ItemsSource = null;
            RefreshInventoryDeckBadges();
            return;
        }

        string q = (ViewInventory.TxtStoredModulesSearch?.Text ?? "").Trim();
        bool engOnly = ViewInventory.ChkStoredModulesEngineered?.IsChecked == true;
        bool dupOnly = ViewInventory.ChkStoredModulesDuplicates?.IsChecked == true;
        var privacy = GetDesktopPrivacyFlags();
        bool hideLocation = privacy.HideLocation;
        bool hideCarrier = privacy.HideCarrier;
        string sig = $"{_uiLanguage}|{hideLocation}|{hideCarrier}|{q}|{engOnly}|{dupOnly}|{s.CurrentSystem}|{RuntimeHelpers.GetHashCode(s.StoredModules)}|{s.StoredModules.Count}|{s.LastStoredModulesJournalUtc?.Ticks ?? 0}";
        if (string.Equals(sig, _lastStoredModsUiSig, StringComparison.Ordinal))
            return;
        _lastStoredModsUiSig = sig;

        var analysis = StoredModulesOptimizerService.Analyze(s, q, engOnly, dupOnly, hideSensitiveLocation: hideLocation || hideCarrier, language: _uiLanguage);
        ViewInventory.StoredModulesCard.Visibility = Visibility.Visible;
        if (ViewInventory.TxtStoredModulesOptimizerSummary is not null)
            ViewInventory.TxtStoredModulesOptimizerSummary.Text = analysis.Summary;
        ViewInventory.GridStoredModules.ItemsSource = analysis.FilteredRows;
        RefreshInventoryDeckBadges();
    }

    private (IReadOnlyList<PassengerItem> Pax, IReadOnlyList<ShipModuleItem> Mods, double[]? StarPos, IReadOnlyList<RouteWaypoint> NavRoute, int MinuteBucket, bool HideLoc, string Lang)? _lastPaxAdvisorInputKey;

    private void UpdatePassengerAdvisorUi(ShipState s)
    {
        if (ViewOperations.PassengerAdvisorCard is null || ViewOperations.GridPassengerStops is null)
            return;

        bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
        int minuteBucket = s.PassengerManifest.Count > 0 ? (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60) : 0;
        var inputKey = (s.PassengerManifest, s.ShipModules, s.StarPos, s.NavRoute, minuteBucket, hideLocation, _uiLanguage);
        if (_lastPaxAdvisorInputKey is { } prev &&
            ReferenceEquals(prev.Pax, inputKey.Item1) &&
            ReferenceEquals(prev.Mods, inputKey.Item2) &&
            ReferenceEquals(prev.StarPos, inputKey.Item3) &&
            ReferenceEquals(prev.NavRoute, inputKey.Item4) &&
            prev.MinuteBucket == inputKey.Item5 &&
            prev.HideLoc == inputKey.Item6 &&
            string.Equals(prev.Lang, inputKey.Item7, StringComparison.Ordinal))
        {
            return;
        }
        _lastPaxAdvisorInputKey = inputKey;

        var snap = PassengerAdvisorService.Evaluate(s, hideSensitiveLocation: hideLocation, language: _uiLanguage);
        bool visible = snap.CabinCount > 0 || snap.ActivePassengerMissions > 0;
        string stopsSig = visible
            ? string.Join('|', snap.GroupedStops.Select(static st => $"{st.DestinationSystem}:{st.DestinationStation}:{st.EstimatedDistanceLy}:{st.TimeRemainingDisplay}"))
            : "";
        string sig = visible
            ? $"{_uiLanguage}|{(hideLocation ? 1 : 0)}|{snap.CabinCount}|{snap.TotalSeats}|{snap.ActivePassengerMissions}|{snap.HasWanted}|{snap.HasSecretive}|{snap.UrgentCount}|{s.PassengerManifest.Count}|{stopsSig}"
            : $"{_uiLanguage}|{(hideLocation ? 1 : 0)}";
        if (string.Equals(sig, _lastPassengerAdvisorUiSig, StringComparison.Ordinal))
            return;
        _lastPassengerAdvisorUiSig = sig;

        ViewOperations.PassengerAdvisorCard.Visibility = Visibility.Visible;
        if (!visible)
        {
            if (ViewOperations.TxtPassengerCabinsSummary is not null)
                ViewOperations.TxtPassengerCabinsSummary.Text = "";
            if (ViewOperations.TxtPassengerRiskBanner is not null)
            {
                ViewOperations.TxtPassengerRiskBanner.Visibility = Visibility.Collapsed;
                ViewOperations.TxtPassengerRiskBanner.Text = "";
            }
            ViewOperations.GridPassengerStops.ItemsSource = null;
            RefreshOperationsAndActivityDeckBadges();
            return;
        }

        if (ViewOperations.TxtPassengerCabinsSummary is not null)
            ViewOperations.TxtPassengerCabinsSummary.Text = snap.Summary;
        if (ViewOperations.TxtPassengerRiskBanner is not null)
        {
            ViewOperations.TxtPassengerRiskBanner.Visibility = string.IsNullOrWhiteSpace(snap.RiskBanner) ? Visibility.Collapsed : Visibility.Visible;
            ViewOperations.TxtPassengerRiskBanner.Text = snap.RiskBanner;
        }
        ViewOperations.GridPassengerStops.ItemsSource = snap.GroupedStops;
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
        if (ViewInventory.GridEngineeringWishlist is null || ViewInventory.TxtEngineeringWishlistSummary is null)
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
        ViewInventory.GridEngineeringWishlist.ItemsSource = rows;

        if (selected.Count == 0)
        {
            ViewInventory.TxtEngineeringWishlistSummary.Text = ops["wishlistEmpty"];
            return;
        }

        int ready = rows.Count(static r => r.Missing == 0);
        int missing = rows.Count - ready;
        ViewInventory.TxtEngineeringWishlistSummary.Text = string.Format(ops["wishlistProgress"], selected.Count, ready, rows.Count, missing);
    }

    internal void BtnAddBlueprintToWishlist_Click(object sender, RoutedEventArgs e)
    {
        if (ViewInventory.CmbEngineeringBlueprint?.SelectedValue is not string bpId || string.IsNullOrWhiteSpace(bpId))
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
            TrySaveConfig("Add Wishlist Blueprint");
        _lastWishlistSignature = null;
        UpdateEngineeringWishlistUi(_fileWatcher.State);
        ObserveBackgroundTask("Wishlist Broadcast", _webServer.BroadcastStateAsync());
    }

    internal void BtnClearWishlist_Click(object sender, RoutedEventArgs e)
    {
        bool cleared;
        lock (ConfigService.StateSyncRoot)
        {
            cleared = (_configService.Current.EngineeringWishlistBlueprints?.Count ?? 0) > 0;
            _configService.Current.EngineeringWishlistBlueprints?.Clear();
        }
        if (cleared)
            TrySaveConfig("Clear Wishlist");
        _lastWishlistSignature = null;
        UpdateEngineeringWishlistUi(_fileWatcher.State);
        ObserveBackgroundTask("Wishlist Clear Broadcast", _webServer.BroadcastStateAsync());
    }

    internal async void BtnWishlistFindTrader_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Find Material Trader", async () =>
        {
            var s = _fileWatcher.State;
            var fl = FlightTranslations.ForLanguage(_uiLanguage);
            if (s.StarPos is not { Length: 3 })
            {
                SetStatusBarMessage($"⚠ {fl["spanshServicesEmpty"]}");
                return;
            }

            if (GetDesktopPrivacyFlags().HideLocation)
            {
                SetStatusBarMessage(StreamerPrivacyService.RedactedTag);
                return;
            }
            ViewInventory.BtnWishlistFindTrader.IsEnabled = false;
            try
            {
                var (success, results, message) = await _spanshSystemDataService.SearchNearestServicesAsync(
                    "material_trader", s.CurrentSystem, s.StarPos, _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                if (success && results.Count > 0)
                {
                    var best = results[0];
                    CopySystemToClipboard(best.SystemName);
                    SetStatusBarMessage(string.Format(
                        OperationsTranslations.ForLanguage(_uiLanguage)["wishlistTraderFound"],
                        best.SystemName,
                        best.StationName,
                        best.DistanceDisplay));
                }
                else
                {
                    SetStatusBarMessage(success
                        ? fl["spanshServicesEmpty"]
                        : $"⚠ {(string.IsNullOrWhiteSpace(message) ? fl["spanshServicesEmpty"] : message)}");
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled during shutdown
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && ViewInventory.BtnWishlistFindTrader is not null)
                    ViewInventory.BtnWishlistFindTrader.IsEnabled = true;
            }
        });

    private ShoppingTripPlan? _lastShoppingTripPlan;

    internal async void BtnPlanShoppingTrip_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Plan Shopping Trip", async () =>
        {
            if (ViewInventory.InvEngineersDeckTabs is not null)
                ViewInventory.InvEngineersDeckTabs.SelectedIndex = 1;
            var ops = OperationsTranslations.ForLanguage(_uiLanguage);
            if (GetDesktopPrivacyFlags().HideLocation)
            {
                ViewInventory.GridShoppingTripStops.ItemsSource = null;
                ViewInventory.GridShoppingTripStops.Visibility = Visibility.Collapsed;
                ViewInventory.BtnLoadShoppingTripRoute.Visibility = Visibility.Collapsed;
                ViewInventory.TxtShoppingTripSummary.Text = StreamerPrivacyService.RedactedTag;
                ViewInventory.TxtShoppingTripSummary.Visibility = Visibility.Visible;
                SetStatusBarMessage(StreamerPrivacyService.RedactedTag);
                return;
            }
            List<string> blueprintIds;
            lock (ConfigService.StateSyncRoot)
                blueprintIds = _configService.Current.EngineeringWishlistBlueprints?.ToList() ?? [];

            ViewInventory.BtnPlanShoppingTrip.IsEnabled = false;
            try
            {
                var plan = await EngineeringShoppingPlannerService.PlanShoppingTripAsync(
                    blueprintIds,
                    _fileWatcher.State,
                    _spanshSystemDataService,
                    _windowLifetimeCts.Token,
                    language: _uiLanguage);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                _lastShoppingTripPlan = plan;

                var summaryParts = new List<string> { plan.SummaryText };
                if (!string.IsNullOrWhiteSpace(plan.OdysseyWarning))
                    summaryParts.Add($"⚠ {plan.OdysseyWarning}");
                if (!string.IsNullOrWhiteSpace(plan.SpanshSkippedWarning))
                    summaryParts.Add($"ℹ {plan.SpanshSkippedWarning}");

                ViewInventory.TxtShoppingTripSummary.Text = string.Join(" · ", summaryParts);
                ViewInventory.TxtShoppingTripSummary.Visibility = Visibility.Visible;

                if (plan.Success && plan.Stops.Count > 0)
                {
                    ViewInventory.GridShoppingTripStops.ItemsSource = plan.Stops;
                    ViewInventory.GridShoppingTripStops.Visibility = Visibility.Visible;
                    ViewInventory.BtnLoadShoppingTripRoute.Visibility = Visibility.Visible;
                    SetStatusBarMessage($"✓ {plan.SummaryText}");
                }
                else
                {
                    ViewInventory.GridShoppingTripStops.ItemsSource = null;
                    ViewInventory.GridShoppingTripStops.Visibility = Visibility.Collapsed;
                    ViewInventory.BtnLoadShoppingTripRoute.Visibility = Visibility.Collapsed;
                    SetStatusBarMessage($"⚠ {(string.IsNullOrWhiteSpace(plan.SummaryText) ? ops["shoppingTripEmpty"] : plan.SummaryText)}");
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled during shutdown
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && ViewInventory.BtnPlanShoppingTrip is not null)
                    ViewInventory.BtnPlanShoppingTrip.IsEnabled = true;
                RefreshInventoryDeckBadges();
            }
        });

    internal void BtnLoadShoppingTripRoute_Click(object sender, RoutedEventArgs e)
    {
        if (_lastShoppingTripPlan is not { Success: true, Waypoints.Count: > 0 } plan)
            return;
        ApplySpanshRouteWaypoints(plan.Waypoints);
        SwitchView(2);
        var routeBtn = SectionNavigationItems.Children.OfType<System.Windows.Controls.Button>()
            .FirstOrDefault(b => ReferenceEquals(b.Tag, ViewNavigation.NavigationRouteSection));
        routeBtn?.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
    }

    private (string JumpTarget, string StarClass, bool Hazard, bool Scoop, double? ApproachG, bool HasLimpet, int Limpets, double? FsdHealth, bool Supercharged, bool Sco, bool HasStatusTelemetry, long RawFlags, string Lang)? _lastCopilotTacticalKey;

    private void UpdateCopilotTacticalUi(
        ShipState s,
        IReadOnlyDictionary<string, string> flight,
        System.Globalization.CultureInfo culture)
    {
        var key = (s.JumpTargetSystem ?? "", s.JumpTargetStarClass ?? "", s.JumpTargetIsHazardous, s.JumpTargetIsScoopable,
            s.ApproachBodyGravityG, s.HasLimpetController, s.LimpetCount, s.FsdHealthPercent, s.IsFsdSupercharged,
            s.SupercruiseOverdriveActive, s.HasStatusTelemetry, s.RawFlags, _uiLanguage);
        if (_lastCopilotTacticalKey == key)
            return;
        _lastCopilotTacticalKey = key;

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
            var titleBlock = new TextBlock
            {
                Text = $"{item.Icon}  {item.Title}",
                FontWeight = FontWeights.Bold,
                FontSize = 12,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch,
                TextAlignment = System.Windows.TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };
            titleBlock.SetResourceReference(TextBlock.ForegroundProperty, item.Active ? (item.IsAlert ? "HudDangerBrush" : "HudAccentBrush") : "HudTextBrush");
            sp.Children.Add(titleBlock);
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

    internal async void BtnAction_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Action", async () =>
        {
            if (sender is FrameworkElement el && el.Tag is string actionId && !string.IsNullOrEmpty(actionId))
            {
                AudioPlaybackHelper.PlayDeckClickSfx(_configService.Current);
                var radioRes = await _cockpitRadio.TryHandleDeckActionAsync(actionId);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                if (radioRes.Handled)
                {
                    SetStatusBarMessage(radioRes.Success ? $"✓ [{DateTime.Now:HH:mm:ss}] {radioRes.Message}" : $"⚠ [{DateTime.Now:HH:mm:ss}] {radioRes.Message}");
                    return;
                }
                var (success, message) = await _inputSimulator.ExecuteActionAsync(actionId, _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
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
        if (index == 7)
            EnsureSettingsViewLoaded();
        ViewConfigHost.Visibility = index == 7 ? Visibility.Visible : Visibility.Collapsed;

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
            7 => (FrameworkElement?)_settingsView ?? ViewConfigHost,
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
        ["commander-logbook"] = "📓",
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
            if (DashboardCardsGrid is not null)
                DashboardCardsGrid.Visibility = Visibility.Visible;
            SectionNavigationPanel.Visibility = Visibility.Collapsed;
            TxtActiveSectionTitle.Visibility = Visibility.Collapsed;
            return;
        }

        var text = SectionTranslations.ForLanguage(_uiLanguage);
        IReadOnlyList<(string Key, FrameworkElement Element)> sections = viewIndex switch
        {
            1 => new[]
            {
                ("status-resources", (FrameworkElement)CockpitResourcesSection),
                ("ship-systems", CockpitSystemsSection),
                ("ship-modules", CockpitModulesSection),
                ("on-foot", CockpitOnFootSection),
                ("combat", OperationsCombatSection)
            },
            2 => ViewNavigation.GetSections(),
            3 => ViewOperations.GetSections(),
            4 => ViewInventory.GetSections(),
            5 => ViewActivity.GetSections(),
            7 => _settingsView is { } sv ? sv.GetSections() : Array.Empty<(string, FrameworkElement)>(),
            _ => Array.Empty<(string, FrameworkElement)>()
        };

        SectionNavigationPanel.Visibility = sections.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        TxtActiveSectionTitle.Visibility = sections.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (sections.Count <= 1)
            return;

        bool hasPreviousSection = sections.Any(section => ReferenceEquals(section.Element, previousSection));
        for (int i = 0; i < sections.Count; i++)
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
        _lastDesktopDeckRefreshKey = null;
        SectionNavigationItems.Children.Clear();
        TxtActiveSectionTitle.Visibility = Visibility.Collapsed;

        bool hideUnassigned = _settingsView is { } sv
            ? sv.ChkHideUnassignedBindings.IsChecked == true
            : _configService.Current.HideUnassignedBindings;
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
                Focusable = false,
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

    internal void BtnReloadFiles_Click(object sender, RoutedEventArgs e) =>
        RunUi("Reload Game Files", () =>
        {
            _bindingsService.ReloadBindings();
            _fileWatcher.RefreshState();
            SetStatusBarMessage($"[{DateTime.Now:HH:mm:ss}] {SettingsTranslations.ForLanguage(_uiLanguage)["reloaded"]}");
        });

}
