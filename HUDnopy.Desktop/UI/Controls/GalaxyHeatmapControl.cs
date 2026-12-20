// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Controls/GalaxyHeatmapControl.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Lightweight zero-dependency WPF 2D Milky Way top-down heatmap
//              rendering visited 1,000 × 1,000 Ly sectors and key landmarks.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using HUDnopy.Models;

namespace HUDnopy.UI.Controls;

/// <summary>
/// Renders a 2D galactic XZ plane heatmap of visited systems from Journal logs.
/// </summary>
public sealed class GalaxyHeatmapControl : FrameworkElement
{
    private const double MinX = -45000.0;
    private const double MaxX = 45000.0;
    private const double MinZ = -25000.0;
    private const double MaxZ = 70000.0;

    private static readonly SolidColorBrush BgFallbackBrush = CreateFrozen(System.Windows.Media.Color.FromRgb(8, 11, 16));
    private static readonly SolidColorBrush AccentFallbackBrush = CreateFrozen(Colors.Orange);
    private static readonly SolidColorBrush SecondaryFallbackBrush = CreateFrozen(Colors.Gold);
    private static readonly SolidColorBrush TextFallbackBrush = CreateFrozen(Colors.White);
    private static readonly SolidColorBrush MutedFallbackBrush = CreateFrozen(Colors.Gray);
    private static readonly Pen GridPen = CreateFrozenPen(System.Windows.Media.Color.FromArgb(40, 255, 255, 255), 0.7);
    private static readonly Pen RingPen = CreateFrozenPen(System.Windows.Media.Color.FromArgb(55, 255, 255, 255), 1.0);
    private static readonly Typeface LandmarkTypeface = new("Consolas");
    private static readonly double[] GalacticRingRadiiLy = [15000.0, 30000.0, 45000.0];
    private const int RampBuckets = 32;

    private static readonly DependencyProperty BgThemeProperty =
        DependencyProperty.Register(nameof(BgTheme), typeof(System.Windows.Media.Brush), typeof(GalaxyHeatmapControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyProperty AccentThemeProperty =
        DependencyProperty.Register(nameof(AccentTheme), typeof(System.Windows.Media.Brush), typeof(GalaxyHeatmapControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyProperty SecondaryThemeProperty =
        DependencyProperty.Register(nameof(SecondaryTheme), typeof(System.Windows.Media.Brush), typeof(GalaxyHeatmapControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyProperty TextThemeProperty =
        DependencyProperty.Register(nameof(TextTheme), typeof(System.Windows.Media.Brush), typeof(GalaxyHeatmapControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyProperty MutedThemeProperty =
        DependencyProperty.Register(nameof(MutedTheme), typeof(System.Windows.Media.Brush), typeof(GalaxyHeatmapControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private System.Windows.Media.Brush? BgTheme => (System.Windows.Media.Brush?)GetValue(BgThemeProperty);
    private System.Windows.Media.Brush? AccentTheme => (System.Windows.Media.Brush?)GetValue(AccentThemeProperty);
    private System.Windows.Media.Brush? SecondaryTheme => (System.Windows.Media.Brush?)GetValue(SecondaryThemeProperty);
    private System.Windows.Media.Brush? TextTheme => (System.Windows.Media.Brush?)GetValue(TextThemeProperty);
    private System.Windows.Media.Brush? MutedTheme => (System.Windows.Media.Brush?)GetValue(MutedThemeProperty);

    private CareerTrophyAndHeatmapSnapshot? _snapshot;
    private SolidColorBrush[]? _rampBrushes;
    private System.Windows.Media.Color _rampBaseColor;
    private System.Windows.Media.Color _rampHotColor;

    public GalaxyHeatmapControl()
    {
        SetResourceReference(BgThemeProperty, "HudBgBrush");
        SetResourceReference(AccentThemeProperty, "HudAccentBrush");
        SetResourceReference(SecondaryThemeProperty, "HudSecondaryBrush");
        SetResourceReference(TextThemeProperty, "HudTextBrush");
        SetResourceReference(MutedThemeProperty, "HudMutedBrush");
    }

    public void SetHeatmap(CareerTrophyAndHeatmapSnapshot? snapshot)
    {
        if (ReferenceEquals(_snapshot, snapshot))
            return;
        _snapshot = snapshot;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 60 || h < 60)
            return;

        var bgBrush = BgTheme as SolidColorBrush ?? BgFallbackBrush;
        dc.DrawRectangle(bgBrush, null, new Rect(0, 0, w, h));

        var accent = AccentTheme as SolidColorBrush ?? AccentFallbackBrush;
        var secondary = SecondaryTheme as SolidColorBrush ?? SecondaryFallbackBrush;
        var textBrush = TextTheme as SolidColorBrush ?? TextFallbackBrush;
        var mutedBrush = MutedTheme as SolidColorBrush ?? MutedFallbackBrush;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        System.Windows.Point Project(double gx, double gz)
        {
            double nx = (gx - MinX) / (MaxX - MinX);
            double nz = 1.0 - (gz - MinZ) / (MaxZ - MinZ);
            return new System.Windows.Point(
                Math.Clamp(nx * w, 2, w - 2),
                Math.Clamp(nz * h, 2, h - 2));
        }

        // Subtle coordinate grid + galactic rings centered on Sagittarius A* (25, 25900)
        for (double x = -40000; x <= 40000; x += 20000)
        {
            var p1 = Project(x, MinZ);
            var p2 = Project(x, MaxZ);
            dc.DrawLine(GridPen, p1, p2);
        }
        for (double z = -20000; z <= 60000; z += 20000)
        {
            var p1 = Project(MinX, z);
            var p2 = Project(MaxX, z);
            dc.DrawLine(GridPen, p1, p2);
        }

        var sag = Project(25, 25900);
        double pxPerLyX = w / (MaxX - MinX);
        double pxPerLyZ = h / (MaxZ - MinZ);
        foreach (double radLy in GalacticRingRadiiLy)
        {
            dc.DrawEllipse(null, RingPen, sag, radLy * pxPerLyX, radLy * pxPerLyZ);
        }

        // Render heat cells with log intensity
        if (_snapshot is { HeatmapCells.Count: > 0 } snap)
        {
            int maxVisits = 1;
            foreach (var c in snap.HeatmapCells)
            {
                if (c.Visits > maxVisits)
                    maxVisits = c.Visits;
            }

            double cellW = Math.Max(3.5, 1000.0 * pxPerLyX);
            double cellH = Math.Max(3.5, 1000.0 * pxPerLyZ);
            double denom = Math.Log(1.0 + maxVisits);
            var ramp = EnsureHeatRamp(accent.Color, secondary.Color);

            foreach (var cell in snap.HeatmapCells)
            {
                if (cell.Visits <= 0)
                    continue;
                double t = denom > 0 ? Math.Clamp(Math.Log(1.0 + cell.Visits) / denom, 0.0, 1.0) : 1.0;
                int bucket = Math.Clamp((int)Math.Round(t * (RampBuckets - 1)), 0, RampBuckets - 1);
                var pt = Project(cell.GridX * 1000.0, cell.GridZ * 1000.0);
                dc.DrawRectangle(ramp[bucket], null, new Rect(pt.X - cellW * 0.5, pt.Y - cellH * 0.5, cellW, cellH));
            }
        }

        // Key Milky Way reference landmarks
        void DrawLandmark(string label, double x, double z, SolidColorBrush b)
        {
            var pt = Project(x, z);
            dc.DrawEllipse(b, null, pt, 3.5, 3.5);
            var ft = new FormattedText(
                label,
                CultureInfo.InvariantCulture,
                System.Windows.FlowDirection.LeftToRight,
                LandmarkTypeface,
                10,
                textBrush,
                dpi);
            dc.DrawText(ft, new System.Windows.Point(Math.Min(w - ft.Width - 4, pt.X + 5), Math.Max(2, pt.Y - 6)));
        }

        DrawLandmark("Sol", 0, 0, secondary);
        DrawLandmark("Sag A*", 25, 25900, accent);
        DrawLandmark("Colonia", -9530, 19808, textBrush);
        DrawLandmark("Beagle", -1111, 65269, mutedBrush);
    }

    private SolidColorBrush[] EnsureHeatRamp(System.Windows.Media.Color baseCol, System.Windows.Media.Color hotCol)
    {
        if (_rampBrushes is not null && _rampBaseColor == baseCol && _rampHotColor == hotCol)
            return _rampBrushes;

        var ramp = new SolidColorBrush[RampBuckets];
        for (int i = 0; i < RampBuckets; i++)
        {
            double t = (double)i / (RampBuckets - 1);
            byte alpha = (byte)Math.Clamp((int)(75 + t * 180), 60, 255);
            var col = System.Windows.Media.Color.FromArgb(
                alpha,
                (byte)(baseCol.R + (hotCol.R - baseCol.R) * t),
                (byte)(baseCol.G + (hotCol.G - baseCol.G) * t),
                (byte)(baseCol.B + (hotCol.B - baseCol.B) * t));
            ramp[i] = CreateFrozen(col);
        }
        _rampBaseColor = baseCol;
        _rampHotColor = hotCol;
        _rampBrushes = ramp;
        return ramp;
    }

    private static SolidColorBrush CreateFrozen(System.Windows.Media.Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private static System.Windows.Media.Pen CreateFrozenPen(System.Windows.Media.Color color, double thickness)
    {
        var p = new System.Windows.Media.Pen(CreateFrozen(color), thickness);
        p.Freeze();
        return p;
    }
}
