// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Views/InventoryView.xaml.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Eager-loaded Inventory HUD view enclosing cargo, materials,
//              engineers, on-foot backpack, station market, outfitting, and shipyard.
// -----------------------------------------------------------------------------

using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HUDnopy.UI.Views;

/// <summary>
/// Eager-loaded WPF view encapsulating cargo, materials, engineering, backpack, market, and shipyard sections.
/// </summary>
public partial class InventoryView : System.Windows.Controls.UserControl, IHudView
{
    private MainWindow? _host;

    /// <summary>Initializes the Inventory view.</summary>
    public InventoryView()
    {
        InitializeComponent();
    }

    internal void AttachHost(MainWindow host) => _host = host;

    /// <inheritdoc/>
    public IReadOnlyList<(string Key, FrameworkElement Element)> GetSections() =>
    [
        ("cargo", OperationsCargoSection),
        ("materials", OperationsMaterialsSection),
        ("engineers", OperationsEngineersSection),
        ("backpack", OperationsBackpackSection),
        ("market", OperationsMarketSection),
        ("outfitting", OperationsOutfittingSection),
        ("shipyard", OperationsShipyardSection)
    ];

    /// <inheritdoc/>
    public IEnumerable<System.Windows.Controls.DataGrid> GetTables() =>
    [
        GridCargo, GridBulkSalesTax, GridRareGoods, GridNearbyRareGoods, GridMaterials, GridMaterialCheatsheet, GridSynthesisAdvisor, GridEngineeringWishlist, GridShoppingTripStops, GridEngineers, GridUnlockRoadmap,
        GridBackpack, GridMarket, GridQuickFlips, GridSpanshTrade, GridArdentMarket,
        GridOutfittingMatches, GridStoredModules, GridOutfitting, GridStoredShips, GridShipyard
    ];

    /// <inheritdoc/>
    public void ApplyControlWidths(double scale)
    {
        TxtMaterialSearch.Width = 190 * scale;
        CmbMaterialCategory.Width = 180 * scale;
        CmbMaterialRarity.Width = 175 * scale;
        TxtMarketSearch.Width = 190 * scale;
        CmbMarketCategory.Width = 180 * scale;
        TxtShipLockerSearch.Width = 210 * scale;
        TxtWishlistTarget.Width = 62 * scale;
        CmbEngineeringBlueprint.Width = 300 * scale;
        CmbOnFootLocationFilter.Width = 165 * scale;
        CmbOnFootBartenderFilter.Width = 195 * scale;
        TxtArdentCommodity.Width = 200 * scale;
        CmbArdentMode.Width = 135 * scale;
        TxtNearbyRareSearch.Width = 190 * scale;
        CmbNearbyRareMaxLy.Width = 115 * scale;
        CmbNearbyRareMaxLs.Width = 135 * scale;
    }

    private void MaterialFilter_Changed(object sender, EventArgs e) => _host?.MaterialFilter_Changed(sender, e);
    private void BtnToggleWishlist_Click(object sender, RoutedEventArgs e) => _host?.BtnToggleWishlist_Click(sender, e);
    private void ResponsiveSplit_SizeChanged(object sender, SizeChangedEventArgs e) => _host?.ResponsiveSplit_SizeChanged(sender, e);
    private void BtnAddBlueprintToWishlist_Click(object sender, RoutedEventArgs e) => _host?.BtnAddBlueprintToWishlist_Click(sender, e);
    private void BtnClearWishlist_Click(object sender, RoutedEventArgs e) => _host?.BtnClearWishlist_Click(sender, e);
    private void BtnWishlistFindTrader_Click(object sender, RoutedEventArgs e) => _host?.BtnWishlistFindTrader_Click(sender, e);
    private void BtnPlanShoppingTrip_Click(object sender, RoutedEventArgs e) => _host?.BtnPlanShoppingTrip_Click(sender, e);
    private void BtnLoadShoppingTripRoute_Click(object sender, RoutedEventArgs e) => _host?.BtnLoadShoppingTripRoute_Click(sender, e);
    private void TxtShipLockerSearch_TextChanged(object sender, TextChangedEventArgs e) => _host?.TxtShipLockerSearch_TextChanged(sender, e);
    private void CmbOnFootLocationFilter_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host?.CmbOnFootLocationFilter_SelectionChanged(sender, e);
    private void TableFilter_Changed(object sender, EventArgs e) => _host?.TableFilter_Changed(sender, e);
    private void BtnPlotSpanshTrade_Click(object sender, RoutedEventArgs e) => _host?.BtnPlotSpanshTrade_Click(sender, e);
    private void GridSpanshTrade_MouseDoubleClick(object sender, MouseButtonEventArgs e) => _host?.GridSpanshTrade_MouseDoubleClick(sender, e);
    private void BtnSearchArdentMarket_Click(object sender, RoutedEventArgs e) => _host?.BtnSearchArdentMarket_Click(sender, e);
    private void BtnBulkTaxFindArdent_Click(object sender, RoutedEventArgs e) => _host?.BtnBulkTaxFindArdent_Click(sender, e);
    private void BtnQuickFlipFindArdent_Click(object sender, RoutedEventArgs e) => _host?.BtnQuickFlipFindArdent_Click(sender, e);
    private void BtnImportTargetBuild_Click(object sender, RoutedEventArgs e) => _host?.BtnImportTargetBuild_Click(sender, e);
    private void BtnClearTargetBuild_Click(object sender, RoutedEventArgs e) => _host?.BtnClearTargetBuild_Click(sender, e);
    private void BtnClearRareGoods_Click(object sender, RoutedEventArgs e) => _host?.BtnClearRareGoods_Click(sender, e);
    private void NearbyRareFilter_Changed(object sender, EventArgs e) => _host?.NearbyRareFilter_Changed(sender, e);
    private void BtnCopyNearbyRareSystem_Click(object sender, RoutedEventArgs e) => _host?.BtnCopyNearbyRareSystem_Click(sender, e);
    private void GridNearbyRareGoods_MouseDoubleClick(object sender, MouseButtonEventArgs e) => _host?.GridNearbyRareGoods_MouseDoubleClick(sender, e);
    private void CheatsheetFilter_Changed(object sender, EventArgs e) => _host?.CheatsheetFilter_Changed(sender, e);
    private void BtnCopyCheatsheetSystem_Click(object sender, RoutedEventArgs e) => _host?.BtnCopyCheatsheetSystem_Click(sender, e);
    private void StoredModulesFilter_Changed(object sender, EventArgs e) => _host?.StoredModulesFilter_Changed(sender, e);
}
