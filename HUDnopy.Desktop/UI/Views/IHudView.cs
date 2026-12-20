// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Views/IHudView.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Shared contract for modular WPF views exposing section navigation
//              entries, localizable DataGrids, and font-scale width adapters.
// -----------------------------------------------------------------------------

using System.Collections.Generic;
using System.Windows;
using WpfDataGrid = System.Windows.Controls.DataGrid;

namespace HUDnopy.UI.Views;

/// <summary>
/// Shared contract implemented by extracted WPF HUD views hosted inside <see cref="MainWindow"/>.
/// </summary>
internal interface IHudView
{
    /// <summary>Returns ordered section navigation keys and target panels for this view.</summary>
    IReadOnlyList<(string Key, FrameworkElement Element)> GetSections();

    /// <summary>Returns all <see cref="WpfDataGrid"/> instances owned by this view.</summary>
    IEnumerable<WpfDataGrid> GetTables();

    /// <summary>Updates view-specific scaled control widths after a font-scale change.</summary>
    void ApplyControlWidths(double scale);
}
