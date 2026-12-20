// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Views/OperationsView.xaml.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Eager-loaded Operations HUD view enclosing active missions,
//              passengers, mining/asteroid respawns, and colonisation.
// -----------------------------------------------------------------------------

using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HUDnopy.UI.Views;

/// <summary>
/// Eager-loaded WPF view encapsulating active missions, passenger advisor, mining, and colonisation sections.
/// </summary>
public partial class OperationsView : System.Windows.Controls.UserControl, IHudView
{
    private MainWindow? _host;

    /// <summary>Initializes the Operations view.</summary>
    public OperationsView()
    {
        InitializeComponent();
    }

    internal void AttachHost(MainWindow host) => _host = host;

    /// <inheritdoc/>
    public IReadOnlyList<(string Key, FrameworkElement Element)> GetSections() =>
    [
        ("missions", OperationsMissionsSection),
        ("passengers", OperationsPassengersSection),
        ("mining", OperationsMiningSection),
        ("colonisation", ActivityColonisationSection)
    ];

    /// <inheritdoc/>
    public IEnumerable<System.Windows.Controls.DataGrid> GetTables() =>
    [
        GridMissions,
        GridCommunityGoals,
        GridPassengers,
        GridPassengerStops,
        GridMiningRefined,
        GridAsteroidRespawns,
        GridSpanshMiningRings,
        GridColonisationResources,
        GridColonisationSuppliers
    ];

    /// <inheritdoc/>
    public void ApplyControlWidths(double scale)
    {
        TxtMiningTargets.Width = 260 * scale;
        TxtMiningMinPercent.Width = 56 * scale;
        TxtMiningTargetCores.Width = 170 * scale;
    }

    private void ResponsiveSplit_SizeChanged(object sender, SizeChangedEventArgs e) => _host?.ResponsiveSplit_SizeChanged(sender, e);
    private void BtnOpenExternalUrl_Click(object sender, RoutedEventArgs e) => _host?.BtnOpenExternalUrl_Click(sender, e);
    private void BtnSaveMiningFilter_Click(object sender, RoutedEventArgs e) => _host?.BtnSaveMiningFilter_Click(sender, e);
    private void BtnResetMiningSession_Click(object sender, RoutedEventArgs e) => _host?.BtnResetMiningSession_Click(sender, e);
    private void BtnMarkLaserRespawn_Click(object sender, RoutedEventArgs e) => _host?.BtnMarkLaserRespawn_Click(sender, e);
    private void BtnMarkCoreRespawn_Click(object sender, RoutedEventArgs e) => _host?.BtnMarkCoreRespawn_Click(sender, e);
    private void BtnDeleteRespawn_Click(object sender, RoutedEventArgs e) => _host?.BtnDeleteRespawn_Click(sender, e);
    private void BtnClearReadyRespawns_Click(object sender, RoutedEventArgs e) => _host?.BtnClearReadyRespawns_Click(sender, e);
    private void BtnSearchMiningRings_Click(object sender, RoutedEventArgs e) => _host?.BtnSearchMiningRings_Click(sender, e);
    private void GridSpanshMiningRings_MouseDoubleClick(object sender, MouseButtonEventArgs e) => _host?.GridSpanshMiningRings_MouseDoubleClick(sender, e);
    private void BtnSyncRavenColonial_Click(object sender, RoutedEventArgs e) => _host?.BtnSyncRavenColonial_Click(sender, e);
    private void BtnFindColonisationSupplier_Click(object sender, RoutedEventArgs e) => _host?.BtnFindColonisationSupplier_Click(sender, e);
    private void GridColonisationSuppliers_MouseDoubleClick(object sender, MouseButtonEventArgs e) => _host?.GridColonisationSuppliers_MouseDoubleClick(sender, e);
}
