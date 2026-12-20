// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Views/NavigationView.xaml.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Eager-loaded Navigation HUD view enclosing current system, route,
//              exploration, surface nav/exobiology, Fleet Carrier, and Spansh.
// -----------------------------------------------------------------------------

using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HUDnopy.UI.Views;

/// <summary>
/// Eager-loaded WPF view encapsulating all system, route, exploration, surface, and carrier sections.
/// </summary>
public partial class NavigationView : System.Windows.Controls.UserControl, IHudView
{
    private MainWindow? _host;

    /// <summary>Initializes the Navigation view.</summary>
    public NavigationView()
    {
        InitializeComponent();
    }

    internal void AttachHost(MainWindow host) => _host = host;

    /// <inheritdoc/>
    public IReadOnlyList<(string Key, FrameworkElement Element)> GetSections() =>
    [
        ("current-system", NavigationSystemSection),
        ("route", NavigationRouteSection),
        ("exploration", NavigationBodiesSection),
        ("surface-nav", NavigationSurfaceSection),
        ("carrier", NavigationCarrierSection),
        ("spansh-services", NavigationSpanshServicesSection)
    ];

    /// <inheritdoc/>
    public IEnumerable<System.Windows.Controls.DataGrid> GetTables() =>
    [
        GridNavRoute, GridExplorationBodies, GridSurfaceBookmarks, GridSurfaceEvents,
        GridSystemFactions, GridBgsWatchDeltas, GridSpanshFactionSearch, GridPowerplaySuggestions, GridWingMembers,
        GridCarrierMaterials, GridCarrierUpkeepServices, GridCarrierMarketOrders,
        GridSpanshServices, GridSpanshRoute,
        GridCarrierCargo, GridSpanshBodiesSearch, GridSupportCarriers, GridBoxelCandidates, GridAstrophotography,
        GridCodexRegions, GridLoreRadar,
        GridBuckyballSplits, GridDockingPbs, GridPadConflicts
    ];

    /// <inheritdoc/>
    public void ApplyControlWidths(double scale)
    {
        TxtTargetLat.Width = TxtTargetLon.Width = 90 * scale;
        TxtBookmarkLabel.Width = 210 * scale;
        CmbSpanshRouteMode.Width = 180 * scale;
        TxtSpanshRouteDest.Width = 180 * scale;
        TxtSpanshRouteRange.Width = 56 * scale;
        CmbSpanshItemType.Width = 105 * scale;
        TxtSpanshItemQuery.Width = 210 * scale;
        TxtSpanshBodyQuery.Width = 180 * scale;
        CmbSpanshCarrierService.Width = 155 * scale;
    }

    private void ResponsiveSplit_SizeChanged(object sender, SizeChangedEventArgs e) => _host?.ResponsiveSplit_SizeChanged(sender, e);
    private void NavigationActionsGrid_SizeChanged(object sender, SizeChangedEventArgs e) => _host?.NavigationActionsGrid_SizeChanged(sender, e);
    private void BtnAction_Click(object sender, RoutedEventArgs e) => _host?.BtnAction_Click(sender, e);
    private void BtnOpenInaraSystem_Click(object sender, RoutedEventArgs e) => _host?.BtnOpenInaraSystem_Click(sender, e);
    private void BtnFetchEdsmIntel_Click(object sender, RoutedEventArgs e) => _host?.BtnFetchEdsmIntel_Click(sender, e);
    private void BtnSaveSystemNote_Click(object sender, RoutedEventArgs e) => _host?.BtnSaveSystemNote_Click(sender, e);
    private void BtnSpeakGalpedia_Click(object sender, RoutedEventArgs e) => _host?.BtnSpeakGalpedia_Click(sender, e);
    private void BtnOpenGalpediaWiki_Click(object sender, RoutedEventArgs e) => _host?.BtnOpenGalpediaWiki_Click(sender, e);
    private void BtnOpenGalpediaInara_Click(object sender, RoutedEventArgs e) => _host?.BtnOpenGalpediaInara_Click(sender, e);
    private void BtnSearchGalpedia_Click(object sender, RoutedEventArgs e) => _host?.BtnSearchGalpedia_Click(sender, e);
    private void TxtGalpediaSearch_KeyDown(object sender, System.Windows.Input.KeyEventArgs e) => _host?.TxtGalpediaSearch_KeyDown(sender, e);
    private void BtnRefreshEliteBgs_Click(object sender, RoutedEventArgs e) => _host?.BtnRefreshEliteBgs_Click(sender, e);
    private void BtnSearchSpanshFactions_Click(object sender, RoutedEventArgs e) => _host?.BtnSearchSpanshFactions_Click(sender, e);
    private void TxtSpanshFactionSearch_KeyDown(object sender, System.Windows.Input.KeyEventArgs e) => _host?.TxtSpanshFactionSearch_KeyDown(sender, e);
    private void BtnWatchSpanshFaction_Click(object sender, RoutedEventArgs e) => _host?.BtnWatchSpanshFaction_Click(sender, e);
    private void TxtCarrierRouteLy_TextChanged(object sender, TextChangedEventArgs e) => _host?.TxtCarrierRouteLy_TextChanged(sender, e);
    private void BtnPlotSpanshRoute_Click(object sender, RoutedEventArgs e) => _host?.BtnPlotSpanshRoute_Click(sender, e);
    private void BtnImportSpanshCsv_Click(object sender, RoutedEventArgs e) => _host?.BtnImportSpanshCsv_Click(sender, e);
    private void BtnPasteRouteList_Click(object sender, RoutedEventArgs e) => _host?.BtnPasteRouteList_Click(sender, e);
    private void BtnRouteFeederPrev_Click(object sender, RoutedEventArgs e) => _host?.BtnRouteFeederPrev_Click(sender, e);
    private void BtnRouteFeederCopyNext_Click(object sender, RoutedEventArgs e) => _host?.BtnRouteFeederCopyNext_Click(sender, e);
    private void BtnRouteFeederSkip_Click(object sender, RoutedEventArgs e) => _host?.BtnRouteFeederSkip_Click(sender, e);
    private void BtnRouteFeederClear_Click(object sender, RoutedEventArgs e) => _host?.BtnRouteFeederClear_Click(sender, e);
    private void ChkSpanshAutoCopy_Click(object sender, RoutedEventArgs e) => _host?.ChkSpanshAutoCopy_Click(sender, e);
    private void ChkRouteFeederVoice_Click(object sender, RoutedEventArgs e) => _host?.ChkRouteFeederVoice_Click(sender, e);
    private void GridSpanshRoute_MouseDoubleClick(object sender, MouseButtonEventArgs e) => _host?.GridSpanshRoute_MouseDoubleClick(sender, e);
    private void BtnToggleSystemMap_Click(object sender, RoutedEventArgs e) => _host?.BtnToggleSystemMap_Click(sender, e);
    private void BtnSystemMapMode_Click(object sender, RoutedEventArgs e) => _host?.BtnSystemMapMode_Click(sender, e);
    private void BtnSystemMapFilter_Click(object sender, RoutedEventArgs e) => _host?.BtnSystemMapFilter_Click(sender, e);
    private void BtnRouteMapMode_Click(object sender, RoutedEventArgs e) => _host?.BtnRouteMapMode_Click(sender, e);
    private void BtnRouteMapZoomIn_Click(object sender, RoutedEventArgs e) => _host?.BtnRouteMapZoomIn_Click(sender, e);
    private void BtnRouteMapZoomOut_Click(object sender, RoutedEventArgs e) => _host?.BtnRouteMapZoomOut_Click(sender, e);
    private void BtnRouteMapReset_Click(object sender, RoutedEventArgs e) => _host?.BtnRouteMapReset_Click(sender, e);
    private void BtnCopyNextBoxel_Click(object sender, RoutedEventArgs e) => _host?.BtnCopyNextBoxel_Click(sender, e);
    private void BtnCheckBoxelSpansh_Click(object sender, RoutedEventArgs e) => _host?.BtnCheckBoxelSpansh_Click(sender, e);
    private void SurfaceTarget_TextChanged(object sender, TextChangedEventArgs e) => _host?.SurfaceTarget_TextChanged(sender, e);
    private void BtnTargetLastExoSample_Click(object sender, RoutedEventArgs e) => _host?.BtnTargetLastExoSample_Click(sender, e);
    private void BtnClearSurfaceTarget_Click(object sender, RoutedEventArgs e) => _host?.BtnClearSurfaceTarget_Click(sender, e);
    private void ChkSurfaceVoiceGuidance_Click(object sender, RoutedEventArgs e) => _host?.ChkSurfaceVoiceGuidance_Click(sender, e);
    private void ChkGlideHelperAudio_Click(object sender, RoutedEventArgs e) => _host?.ChkGlideHelperAudio_Click(sender, e);
    private void BtnSaveSurfaceBookmark_Click(object sender, RoutedEventArgs e) => _host?.BtnSaveSurfaceBookmark_Click(sender, e);
    private void BtnNavigateBookmark_Click(object sender, RoutedEventArgs e) => _host?.BtnNavigateBookmark_Click(sender, e);
    private void BtnDeleteSurfaceBookmark_Click(object sender, RoutedEventArgs e) => _host?.BtnDeleteSurfaceBookmark_Click(sender, e);
    private void CmbSurfaceSiteLayout_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host?.CmbSurfaceSiteLayout_SelectionChanged(sender, e);
    private void BtnResetSurfaceSite_Click(object sender, RoutedEventArgs e) => _host?.BtnResetSurfaceSite_Click(sender, e);
    private void BtnSearchSpanshService_Click(object sender, RoutedEventArgs e) => _host?.BtnSearchSpanshService_Click(sender, e);
    private void BtnSearchSpanshItem_Click(object sender, RoutedEventArgs e) => _host?.BtnSearchSpanshItem_Click(sender, e);
    private void GridSpanshServices_MouseDoubleClick(object sender, MouseButtonEventArgs e) => _host?.GridSpanshServices_MouseDoubleClick(sender, e);
    private void BtnSearchSpanshBodies_Click(object sender, RoutedEventArgs e) => _host?.BtnSearchSpanshBodies_Click(sender, e);
    private void BtnSearchSpanshCarriers_Click(object sender, RoutedEventArgs e) => _host?.BtnSearchSpanshCarriers_Click(sender, e);
    private void BtnFetchNearestDssa_Click(object sender, RoutedEventArgs e) => _host?.BtnFetchNearestDssa_Click(sender, e);
    private void BtnRefreshCarrierArbitrage_Click(object sender, RoutedEventArgs e) => _host?.BtnRefreshCarrierArbitrage_Click(sender, e);
    private void BtnBuckyballStart_Click(object sender, RoutedEventArgs e) => _host?.BtnBuckyballStart_Click(sender, e);
    private void BtnBuckyballReset_Click(object sender, RoutedEventArgs e) => _host?.BtnBuckyballReset_Click(sender, e);
    private void BtnBuckyballExportCsv_Click(object sender, RoutedEventArgs e) => _host?.BtnBuckyballExportCsv_Click(sender, e);
    private void JumpSandbox_Changed(object sender, EventArgs e) => _host?.JumpSandbox_Changed(sender, e);
    private void BtnJumpSandboxPreset_Click(object sender, RoutedEventArgs e) => _host?.BtnJumpSandboxPreset_Click(sender, e);
    private void BtnScanCodexHistory_Click(object sender, RoutedEventArgs e) => _host?.BtnScanCodexHistory_Click(sender, e);
    private void BtnMarkLoreVisited_Click(object sender, RoutedEventArgs e) => _host?.BtnMarkLoreVisited_Click(sender, e);
}
