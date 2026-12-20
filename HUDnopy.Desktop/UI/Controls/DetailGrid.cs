// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Controls/DetailGrid.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Attached property identifying row-detail inspector semantics for
//              DataGrid controls across decoupled WPF views.
// -----------------------------------------------------------------------------

using System.Windows;
using System.Windows.Controls;

namespace HUDnopy.UI.Controls;

/// <summary>Semantic inspection role used by the touch detail popup without view-specific field coupling.</summary>
public enum DetailGridKind
{
    None,
    JournalEvent,
    ExplorationBodies,
    GalnetArticles,
    Diagnostic
}

/// <summary>Attached property helpers for tagging <see cref="DataGrid"/> controls with <see cref="DetailGridKind"/>.</summary>
public static class DetailGrid
{
    /// <summary>Identifies the <c>DetailGrid.Kind</c> attached dependency property.</summary>
    public static readonly DependencyProperty KindProperty = DependencyProperty.RegisterAttached(
        "Kind",
        typeof(DetailGridKind),
        typeof(DetailGrid),
        new PropertyMetadata(DetailGridKind.None));

    /// <summary>Gets the inspection kind attached to <paramref name="element"/>.</summary>
    public static DetailGridKind GetKind(DependencyObject element) =>
        (DetailGridKind)element.GetValue(KindProperty);

    /// <summary>Sets the inspection kind attached to <paramref name="element"/>.</summary>
    public static void SetKind(DependencyObject element, DetailGridKind value) =>
        element.SetValue(KindProperty, value);
}
