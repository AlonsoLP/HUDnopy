// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Controls/SurfaceSiteSchematicControl.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Interactive schematic map for Guardian Structures, Ancient Ruins,
//              and Odyssey Settlement tactical infiltration layouts with click-to-mark nodes.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using HUDnopy.Services;

namespace HUDnopy.UI.Controls;

/// <summary>
/// Interactive 2D tactical schematic canvas for Guardian sites and Odyssey settlements.
/// Clicking any node toggles its completed checkmark state locally.
/// </summary>
public sealed class SurfaceSiteSchematicControl : Border
{
    private static readonly SolidColorBrush GridBrush = CreateFrozenBrush(28, 255, 255, 255);
    private static readonly SolidColorBrush DoneBrush = CreateFrozenBrush(255, 34, 197, 94);
    private static readonly SolidColorBrush PylonBrush = CreateFrozenBrush(255, 56, 189, 248);
    private static readonly SolidColorBrush ObeliskBrush = CreateFrozenBrush(255, 168, 85, 247);
    private static readonly SolidColorBrush RelicBrush = CreateFrozenBrush(255, 250, 204, 21);
    private static readonly SolidColorBrush TerminalBrush = CreateFrozenBrush(255, 255, 255, 255);
    private static readonly SolidColorBrush PwrBrush = CreateFrozenBrush(255, 249, 115, 22);
    private static readonly SolidColorBrush CmdBrush = CreateFrozenBrush(255, 239, 68, 68);
    private static readonly SolidColorBrush SecBrush = CreateFrozenBrush(255, 234, 179, 8);
    private static readonly SolidColorBrush LootBrush = CreateFrozenBrush(255, 45, 212, 191);
    private static readonly System.Windows.Media.FontFamily MonoFont = new("Consolas");

    private readonly Canvas _canvas;
    private readonly HashSet<string> _completedNodes = new(StringComparer.OrdinalIgnoreCase);
    private SurfaceSiteProfile? _site;

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }

    public SurfaceSiteSchematicControl()
    {
        SetResourceReference(BackgroundProperty, "HudBgBrush");
        BorderThickness = new Thickness(1);
        SetResourceReference(BorderBrushProperty, "HudBorderBrush");
        Padding = new Thickness(6);
        ClipToBounds = true;

        _canvas = new Canvas { Background = System.Windows.Media.Brushes.Transparent, ClipToBounds = true };
        Child = _canvas;
        SizeChanged += (_, _) => Render();
    }

    public void SetSite(SurfaceSiteProfile? site, bool resetChecklist = false)
    {
        if (resetChecklist || !string.Equals(_site?.Id, site?.Id, StringComparison.Ordinal))
            _completedNodes.Clear();
        _site = site;
        Render();
    }

    public void ResetChecklist()
    {
        _completedNodes.Clear();
        Render();
    }

    private void Render()
    {
        _canvas.Children.Clear();
        if (_site is null)
            return;

        double w = ActualWidth > 40 ? ActualWidth - 12 : 340;
        double h = ActualHeight > 40 ? ActualHeight - 12 : 165;

        // Faint schematic perimeter & crosshairs
        var borderRect = new System.Windows.Shapes.Rectangle
        {
            Width = Math.Max(40, w - 24),
            Height = Math.Max(40, h - 24),
            Stroke = GridBrush,
            StrokeThickness = 1,
            RadiusX = 6,
            RadiusY = 6,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(borderRect, 12);
        Canvas.SetTop(borderRect, 12);
        _canvas.Children.Add(borderRect);

        foreach (var node in _site.Nodes)
        {
            double px = 16 + (node.X / 100.0) * (w - 32);
            double py = 16 + (node.Y / 100.0) * (h - 32);
            bool done = _completedNodes.Contains(node.Id);
            var fill = done ? DoneBrush : ResolveKindBrush(node.Kind);

            var nodeLabel = new TextBlock
            {
                Text = done ? $"✓ {node.Label}" : node.Label,
                FontFamily = MonoFont,
                FontSize = 10.5,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (done)
                nodeLabel.Foreground = DoneBrush;
            else
                nodeLabel.SetResourceReference(TextBlock.ForegroundProperty, "HudTextBrush");

            var badge = new Border
            {
                MinWidth = 38,
                MinHeight = 38,
                BorderBrush = fill,
                BorderThickness = new Thickness(done ? 2.2 : 1.5),
                CornerRadius = node.Kind is "pylon" or "terminal" or "relic" ? new CornerRadius(19) : new CornerRadius(5),
                Padding = new Thickness(6, 3, 6, 3),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = node.Details,
                Child = nodeLabel
            };
            badge.SetResourceReference(Border.BackgroundProperty, "HudBgBrush");
            string nodeId = node.Id;
            badge.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                if (!_completedNodes.Remove(nodeId))
                    _completedNodes.Add(nodeId);
                Render();
            };

            badge.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            double left = Math.Clamp(px - badge.DesiredSize.Width * 0.5, 4.0, Math.Max(4.0, w - badge.DesiredSize.Width - 4.0));
            double top = Math.Clamp(py - badge.DesiredSize.Height * 0.5, 4.0, Math.Max(4.0, h - badge.DesiredSize.Height - 4.0));
            Canvas.SetLeft(badge, left);
            Canvas.SetTop(badge, top);
            _canvas.Children.Add(badge);
        }
    }

    private static SolidColorBrush ResolveKindBrush(string kind) => kind switch
    {
        "pylon" => PylonBrush,
        "obelisk" => ObeliskBrush,
        "relic" => RelicBrush,
        "terminal" => TerminalBrush,
        "building-pwr" => PwrBrush,
        "building-cmd" => CmdBrush,
        "building-sec" => SecBrush,
        "building-loot" => LootBrush,
        _ => PylonBrush
    };
}
