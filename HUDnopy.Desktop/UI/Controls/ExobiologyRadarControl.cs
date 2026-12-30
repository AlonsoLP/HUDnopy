// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Controls/ExobiologyRadarControl.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Heading-up 2D Exobiology sample radius radar rendered on a WPF Canvas.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using HUDnopy.Models;

namespace HUDnopy.UI.Controls;

/// <summary>
/// Lightweight 2D heading-up radar showing collected exobiology samples and their minimum
/// genetic diversity radius circles relative to the commander's live position.
/// </summary>
public sealed class ExobiologyRadarControl : Border
{
    private static readonly SolidColorBrush GridBrush = CreateFrozenBrush(45, 255, 255, 255);
    private static readonly SolidColorBrush ClearFillBrush = CreateFrozenBrush(24, 0, 230, 118);
    private static readonly SolidColorBrush DangerFillBrush = CreateFrozenBrush(36, 255, 46, 76);
    private static readonly System.Windows.Media.FontFamily MonoFont = new("Consolas");
    private static readonly DoubleCollection RefDash = CreateFrozenDash(3, 3);
    private static readonly EllipseGeometry CanvasClipGeometry = CreateFrozenClip();
    private static readonly PointCollection CenterArrowPoints = CreateFrozenArrow(85, 85);

    private readonly record struct RadarRenderKey(
        System.Windows.Media.Color Accent,
        System.Windows.Media.Color Ok,
        System.Windows.Media.Color Danger,
        int ReqRounded,
        int SamplesCollected,
        int HeadingRounded,
        int PointsCount,
        int PointsHash);

    public string SampleLabel { get; set; } = "Sample";

    private readonly Canvas _canvas;
    private bool _hasRenderedKey;
    private RadarRenderKey _lastKey;

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static DoubleCollection CreateFrozenDash(params double[] values)
    {
        var col = new DoubleCollection(values);
        col.Freeze();
        return col;
    }

    private static EllipseGeometry CreateFrozenClip()
    {
        var g = new EllipseGeometry(new System.Windows.Point(85, 85), 85, 85);
        g.Freeze();
        return g;
    }

    private static PointCollection CreateFrozenArrow(double cx, double cy)
    {
        var pts = new PointCollection { new(cx, cy - 8), new(cx - 5, cy + 6), new(cx, cy + 3), new(cx + 5, cy + 6) };
        pts.Freeze();
        return pts;
    }

    public ExobiologyRadarControl()
    {
        Width = 173;
        Height = 173;
        CornerRadius = new CornerRadius(86.5);
        SetResourceReference(BackgroundProperty, "HudBgBrush");
        BorderThickness = new Thickness(1.5);
        SetResourceReference(BorderBrushProperty, "HudBorderBrush");
        ClipToBounds = true;

        _canvas = new Canvas
        {
            Width = 170,
            Height = 170,
            Clip = CanvasClipGeometry
        };
        Child = _canvas;
    }

    public void UpdateRadar(ExobiologyTrackerState? tracker)
    {
        if (tracker is null || tracker.SamplesCollected <= 0)
        {
            if (_canvas.Children.Count > 0)
                _canvas.Children.Clear();
            _hasRenderedKey = false;
            return;
        }

        var okBrush = TryFindResource("HudOkBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.LimeGreen;
        var dangerBrush = TryFindResource("HudDangerBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.OrangeRed;
        var accentBrush = TryFindResource("HudAccentBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Orange;
        var accentCol = accentBrush is SolidColorBrush scb ? scb.Color : Colors.Orange;
        var okCol = okBrush is SolidColorBrush okScb ? okScb.Color : Colors.LimeGreen;
        var dangerCol = dangerBrush is SolidColorBrush dngScb ? dngScb.Color : Colors.OrangeRed;

        double safeReq = double.IsFinite(tracker.RequiredDistanceMeters) ? Math.Max(100, tracker.RequiredDistanceMeters) : 500;
        double safeHeading = double.IsFinite(tracker.PlayerHeadingDegrees) ? tracker.PlayerHeadingDegrees : 0;

        int reqRounded = (int)Math.Round(safeReq);
        int headingRounded = (int)Math.Round(safeHeading);
        var ptsHash = new HashCode();
        var pts = tracker.SamplePoints;
        for (int i = 0; i < pts.Count; i++)
        {
            var pt = pts[i];
            double rx = double.IsFinite(pt.RelativeX) ? pt.RelativeX : 0;
            double ry = double.IsFinite(pt.RelativeY) ? pt.RelativeY : 0;
            double dist = double.IsFinite(pt.DistanceMeters) ? pt.DistanceMeters : 0;
            ptsHash.Add(pt.Index);
            ptsHash.Add((int)Math.Round(rx * 10.0));
            ptsHash.Add((int)Math.Round(ry * 10.0));
            ptsHash.Add((int)Math.Round(dist));
        }

        var key = new RadarRenderKey(
            accentCol, okCol, dangerCol,
            reqRounded, tracker.SamplesCollected, headingRounded,
            pts.Count, ptsHash.ToHashCode());
        if (_hasRenderedKey && key == _lastKey)
            return;
        _hasRenderedKey = true;
        _lastKey = key;

        _canvas.Children.Clear();

        const double cx = 85;
        const double cy = 85;
        double req = safeReq;
        double maxDist = req * 1.65;
        foreach (var pt in tracker.SamplePoints)
        {
            if (double.IsFinite(pt.DistanceMeters))
                maxDist = Math.Max(maxDist, pt.DistanceMeters + req * 0.4);
        }
        double pxPerMeter = 74.0 / maxDist;

        // Crosshair & reference range ring
        _canvas.Children.Add(new Line { X1 = cx, Y1 = 6, X2 = cx, Y2 = 164, Stroke = GridBrush, StrokeThickness = 1, IsHitTestVisible = false });
        _canvas.Children.Add(new Line { X1 = 6, Y1 = cy, X2 = 164, Y2 = cy, Stroke = GridBrush, StrokeThickness = 1, IsHitTestVisible = false });

        double refR = Math.Min(76, req * pxPerMeter);
        var refRing = new Ellipse
        {
            Width = refR * 2,
            Height = refR * 2,
            Stroke = GridBrush,
            StrokeThickness = 1,
            StrokeDashArray = RefDash,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(refRing, cx - refR);
        Canvas.SetTop(refRing, cy - refR);
        _canvas.Children.Add(refRing);

        // Rotated compass N indicator (heading-up) matching Web HUD parity
        double headingRad = safeHeading * Math.PI / 180.0;
        double nx = cx - Math.Sin(headingRad) * 74.0;
        double ny = cy - Math.Cos(headingRad) * 74.0;
        var northLbl = new TextBlock
        {
            Text = "N",
            Foreground = accentBrush,
            FontFamily = MonoFont,
            FontSize = 9.5,
            FontWeight = FontWeights.Bold,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(northLbl, nx - 3.5);
        Canvas.SetTop(northLbl, ny - 6.0);
        _canvas.Children.Add(northLbl);

        // Pass 1: Minimum diversity exclusion circles (non-hit-testable so later circles never block earlier sample tooltips)
        double radPx = req * pxPerMeter;
        foreach (var pt in tracker.SamplePoints)
        {
            double safeRx = double.IsFinite(pt.RelativeX) ? pt.RelativeX : 0;
            double safeRy = double.IsFinite(pt.RelativeY) ? pt.RelativeY : 0;
            double safeDist = double.IsFinite(pt.DistanceMeters) ? pt.DistanceMeters : 0;
            double sx = cx + safeRx * pxPerMeter;
            double sy = cy - safeRy * pxPerMeter;
            bool clear = safeDist >= req;
            var ringBrush = clear ? okBrush : dangerBrush;

            var circle = new Ellipse
            {
                Width = radPx * 2,
                Height = radPx * 2,
                Stroke = ringBrush,
                StrokeThickness = 1.4,
                Fill = clear ? ClearFillBrush : DangerFillBrush,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(circle, sx - radPx);
            Canvas.SetTop(circle, sy - radPx);
            _canvas.Children.Add(circle);
        }

        // Pass 2: Sample points & labels above all exclusion rings
        foreach (var pt in tracker.SamplePoints)
        {
            double safeRx = double.IsFinite(pt.RelativeX) ? pt.RelativeX : 0;
            double safeRy = double.IsFinite(pt.RelativeY) ? pt.RelativeY : 0;
            double safeDist = double.IsFinite(pt.DistanceMeters) ? pt.DistanceMeters : 0;
            double sx = cx + safeRx * pxPerMeter;
            double sy = cy - safeRy * pxPerMeter;
            bool clear = safeDist >= req;
            var ringBrush = clear ? okBrush : dangerBrush;

            var dot = new Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = ringBrush,
                ToolTip = $"{SampleLabel} #{pt.Index}: {safeDist:0} m / {req:0} m"
            };
            Canvas.SetLeft(dot, sx - 4);
            Canvas.SetTop(dot, sy - 4);
            _canvas.Children.Add(dot);

            var lbl = new TextBlock
            {
                Text = $"#{pt.Index}",
                Foreground = ringBrush,
                FontSize = 9.5,
                FontWeight = FontWeights.Bold,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(lbl, sx + 5);
            Canvas.SetTop(lbl, sy - 7);
            _canvas.Children.Add(lbl);
        }

        // Player heading arrow at center (heading-up)
        var arrow = new Polygon
        {
            Points = CenterArrowPoints,
            Fill = accentBrush,
            Stroke = System.Windows.Media.Brushes.White,
            StrokeThickness = 0.8,
            IsHitTestVisible = false
        };
        _canvas.Children.Add(arrow);
    }
}
