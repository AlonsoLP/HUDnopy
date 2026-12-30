// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Controls/RouteStarMapControl.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Lightweight zero-dependency 3D star-route projector displaying
//              NavRoute / Spansh waypoints, KGBFOAM fuel stars, Neutrons, recent trail,
//              and nearby DSSA Carriers with drag-to-rotate and zoom support.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using HUDnopy.Models;
using HUDnopy.Services;

namespace HUDnopy.UI.Controls;

/// <summary>
/// Interactive lightweight 3D projection of active route waypoints, visited history, and DSSA carriers.
/// </summary>
public sealed class RouteStarMapControl : Border
{
    private static readonly SolidColorBrush RouteLineBrush = CreateFrozenBrush(150, 56, 189, 248);
    private static readonly SolidColorBrush TrailLineBrush = CreateFrozenBrush(85, 148, 163, 184);
    private static readonly SolidColorBrush ScoopBrush = CreateFrozenBrush(255, 34, 197, 94);
    private static readonly SolidColorBrush DryBrush = CreateFrozenBrush(255, 239, 68, 68);
    private static readonly SolidColorBrush NeutronBrush = CreateFrozenBrush(255, 56, 189, 248);
    private static readonly SolidColorBrush DssaBrush = CreateFrozenBrush(255, 251, 191, 36);
    private static readonly SolidColorBrush UnknownBrush = CreateFrozenBrush(255, 203, 213, 225);
    private static readonly SolidColorBrush CurrentRingBrush = CreateFrozenBrush(255, 255, 255, 255);
    private static readonly DoubleCollection DashTrail = CreateFrozenDash(3, 3);
    private static readonly PointCollection DssaDiamondPoints = CreateFrozenDssaDiamond();

    private static PointCollection CreateFrozenDssaDiamond()
    {
        const double s = 4.5;
        var pts = new PointCollection(4)
        {
            new System.Windows.Point(0, -s),
            new System.Windows.Point(s, 0),
            new System.Windows.Point(0, s),
            new System.Windows.Point(-s, 0)
        };
        pts.Freeze();
        return pts;
    }

    private string _emptyLabel = "No 3D star coordinates yet (jump or load NavRoute).";

    public string EmptyText
    {
        get => _emptyLabel;
        set
        {
            string next = string.IsNullOrWhiteSpace(value)
                ? "No 3D star coordinates yet (jump or load NavRoute)."
                : value;
            if (string.Equals(_emptyLabel, next, StringComparison.Ordinal))
                return;
            _emptyLabel = next;
            if (_cachedPoints.Count == 0 && _emptyText is not null)
                _emptyText.Text = _emptyLabel;
        }
    }

    private readonly Canvas _canvas;
    private readonly TextBlock _summaryText;
    private readonly TextBlock _emptyText;

    private IReadOnlyList<RouteWaypoint> _navRoute = Array.Empty<RouteWaypoint>();
    private IReadOnlyList<SpanshRouteWaypoint> _spanshRoute = Array.Empty<SpanshRouteWaypoint>();
    private IReadOnlyList<VisitedSystemPoint> _recentVisited = Array.Empty<VisitedSystemPoint>();
    private IReadOnlyList<DssaCarrierItem> _dssa = Array.Empty<DssaCarrierItem>();
    private string _currentSystem = "";
    private bool _useSpansh;
    private double _yaw = 0.55;
    private double _pitch = 0.35;
    private double _zoom = 1.0;
    private System.Windows.Point? _dragStart;
    private int _cachedDataHash;
    private List<StarPoint> _cachedPoints = new();
    private List<StarPoint> _cachedRoutePts = new();
    private List<StarPoint> _cachedTrailPts = new();
    private readonly List<(StarPoint Point, double Px, double Py, double Depth)> _projectedScratch = new();
    private double _cachedCx, _cachedCy, _cachedCz, _cachedSpan;
    private string _cachedSummaryText = "";
    private bool _cachedWarn;
    private bool? _lastSummaryWarnState;

    public bool UseSpanshRoute => _useSpansh;

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }

    private static DoubleCollection CreateFrozenDash(params double[] v)
    {
        var c = new DoubleCollection(v);
        c.Freeze();
        return c;
    }

    public RouteStarMapControl()
    {
        SetResourceReference(BackgroundProperty, "HudBgBrush");
        BorderThickness = new Thickness(1);
        SetResourceReference(BorderBrushProperty, "HudBorderBrush");
        Padding = new Thickness(6);
        ClipToBounds = true;

        var grid = new Grid();
        _canvas = new Canvas { Background = System.Windows.Media.Brushes.Transparent, ClipToBounds = true };
        _summaryText = new TextBlock
        {
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 11,
            Margin = new Thickness(6, 4, 6, 4),
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            IsHitTestVisible = false
        };
        _summaryText.SetResourceReference(TextBlock.ForegroundProperty, "HudTextBrush");
        _emptyText = new TextBlock
        {
            Opacity = 0.65,
            FontSize = 11.5,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        _emptyText.SetResourceReference(TextBlock.ForegroundProperty, "HudMutedBrush");

        grid.Children.Add(_canvas);
        grid.Children.Add(_summaryText);
        grid.Children.Add(_emptyText);
        Child = grid;

        SizeChanged += (_, _) => Render();
        MouseLeftButtonDown += (_, e) =>
        {
            _dragStart = e.GetPosition(this);
            CaptureMouse();
        };
        MouseMove += (_, e) =>
        {
            if (_dragStart is not { } start || e.LeftButton != MouseButtonState.Pressed || _cachedPoints.Count == 0)
                return;
            var cur = e.GetPosition(this);
            _yaw += (cur.X - start.X) * 0.012;
            _pitch = Math.Clamp(_pitch + (cur.Y - start.Y) * 0.012, -1.35, 1.35);
            _dragStart = cur;
            Render();
        };
        MouseLeftButtonUp += (_, _) =>
        {
            _dragStart = null;
            ReleaseMouseCapture();
        };
        LostMouseCapture += (_, _) => _dragStart = null;
        MouseWheel += (_, e) =>
        {
            if (_cachedPoints.Count == 0)
                return;
            _zoom = Math.Clamp(_zoom * (e.Delta > 0 ? 1.15 : 0.87), 0.5, 3.5);
            e.Handled = true;
            Render();
        };
    }

    public void SetSourceMode(bool useSpansh)
    {
        if (_useSpansh == useSpansh)
            return;
        _useSpansh = useSpansh;
        int nextHash = ComputeDataHash(_navRoute, _spanshRoute, _recentVisited, _dssa, _currentSystem, _useSpansh);
        RebuildCachedPoints(nextHash);
        Render();
    }

    public void ZoomIn()
    {
        if (_cachedPoints.Count == 0)
            return;
        _zoom = Math.Clamp(_zoom * 1.25, 0.5, 3.5);
        Render();
    }

    public void ZoomOut()
    {
        if (_cachedPoints.Count == 0)
            return;
        _zoom = Math.Clamp(_zoom / 1.25, 0.5, 3.5);
        Render();
    }

    public void ResetView()
    {
        _yaw = 0.55;
        _pitch = 0.35;
        _zoom = 1.0;
        Render();
    }

    public void UpdateData(
        IReadOnlyList<RouteWaypoint> navRoute,
        IReadOnlyList<SpanshRouteWaypoint> spanshRoute,
        IReadOnlyList<VisitedSystemPoint> recentVisited,
        IReadOnlyList<DssaCarrierItem> dssaCarriers,
        string currentSystem)
    {
        var nextNav = navRoute ?? Array.Empty<RouteWaypoint>();
        var nextSpansh = spanshRoute ?? Array.Empty<SpanshRouteWaypoint>();
        var nextVisited = recentVisited ?? Array.Empty<VisitedSystemPoint>();
        var nextDssa = dssaCarriers ?? Array.Empty<DssaCarrierItem>();
        string nextSys = currentSystem ?? "";

        int hash = ComputeDataHash(nextNav, nextSpansh, nextVisited, nextDssa, nextSys, _useSpansh);
        if (hash == _cachedDataHash && _cachedPoints.Count > 0)
            return;
        if (hash == _cachedDataHash && nextNav.Count == 0 && nextSpansh.Count == 0 && nextVisited.Count == 0 && nextDssa.Count == 0)
            return;

        _navRoute = nextNav;
        _spanshRoute = nextSpansh;
        _recentVisited = nextVisited;
        _dssa = nextDssa;
        _currentSystem = nextSys;
        RebuildCachedPoints(hash);
        Render();
    }

    private static int ComputeDataHash(
        IReadOnlyList<RouteWaypoint> navRoute,
        IReadOnlyList<SpanshRouteWaypoint> spanshRoute,
        IReadOnlyList<VisitedSystemPoint> recentVisited,
        IReadOnlyList<DssaCarrierItem> dssa,
        string currentSystem,
        bool useSpansh)
    {
        var hc = new HashCode();
        hc.Add(useSpansh);
        hc.Add(currentSystem, StringComparer.OrdinalIgnoreCase);
        hc.Add(navRoute.Count);
        foreach (var wp in navRoute)
        {
            hc.Add(wp.StarSystem, StringComparer.Ordinal);
            hc.Add(wp.StarClass, StringComparer.Ordinal);
            hc.Add(wp.IsCurrentSystem);
            hc.Add(wp.IsFuelStar);
            hc.Add(wp.X);
            hc.Add(wp.Y);
            hc.Add(wp.Z);
        }
        hc.Add(spanshRoute.Count);
        foreach (var wp in spanshRoute)
        {
            hc.Add(wp.SystemName, StringComparer.Ordinal);
            hc.Add(wp.StarClass, StringComparer.Ordinal);
            hc.Add(wp.Completed);
            hc.Add(wp.IsNeutron);
            hc.Add(wp.X);
            hc.Add(wp.Y);
            hc.Add(wp.Z);
        }
        hc.Add(recentVisited.Count);
        foreach (var v in recentVisited)
        {
            hc.Add(v.SystemName, StringComparer.Ordinal);
            hc.Add(v.X);
            hc.Add(v.Y);
            hc.Add(v.Z);
        }
        int dssaLimit = Math.Min(5, dssa.Count);
        hc.Add(dssaLimit);
        for (int i = 0; i < dssaLimit; i++)
        {
            var d = dssa[i];
            hc.Add(d.Callsign, StringComparer.Ordinal);
            hc.Add(d.SystemName, StringComparer.Ordinal);
            hc.Add(double.IsFinite(d.DistanceLy) ? Math.Round(d.DistanceLy, 1) : -1);
            hc.Add(d.X);
            hc.Add(d.Y);
            hc.Add(d.Z);
        }
        return hc.ToHashCode();
    }

    private const double MaxSafeCoordinateLy = 1_000_000_000.0;

    private static bool IsSafeCoordinate(double value) =>
        double.IsFinite(value) && Math.Abs(value) <= MaxSafeCoordinateLy;

    private void RebuildCachedPoints(int dataHash)
    {
        _cachedDataHash = dataHash;
        var points = new List<StarPoint>();
        var routePts = new List<StarPoint>();
        var trailPts = new List<StarPoint>();
        int dryStreak = 0;
        int maxDryStreak = 0;

        if (_useSpansh)
        {
            for (int i = 0; i < _spanshRoute.Count; i++)
            {
                var wp = _spanshRoute[i];
                if (wp.X is not double wx || wp.Y is not double wy || wp.Z is not double wz ||
                    !IsSafeCoordinate(wx) || !IsSafeCoordinate(wy) || !IsSafeCoordinate(wz))
                {
                    continue;
                }
                bool isScoop = !string.IsNullOrWhiteSpace(wp.StarClass) && EliteFileWatcherService.IsScoopableStarClass(wp.StarClass);
                string kind = wp.IsNeutron ? "route-neutron" : isScoop ? "route-scoop" : "route-other";
                var pt = new StarPoint(
                    wp.SystemName, wx, wy, wz, kind,
                    string.Equals(wp.SystemName, _currentSystem, StringComparison.OrdinalIgnoreCase),
                    $"#{wp.Index} {wp.SystemName} ({wp.DistanceDisplay})");
                routePts.Add(pt);
                points.Add(pt);
            }
        }
        else
        {
            for (int i = 0; i < _navRoute.Count; i++)
            {
                var wp = _navRoute[i];
                if (wp.X is not double wx || wp.Y is not double wy || wp.Z is not double wz ||
                    !IsSafeCoordinate(wx) || !IsSafeCoordinate(wy) || !IsSafeCoordinate(wz))
                {
                    continue;
                }
                bool isNeutron = wp.StarClass.Equals("N", StringComparison.OrdinalIgnoreCase);
                string kind = isNeutron ? "route-neutron" : wp.IsFuelStar ? "route-scoop" : "route-dry";
                if (!isNeutron && !wp.IsFuelStar)
                {
                    dryStreak++;
                    if (dryStreak > maxDryStreak) maxDryStreak = dryStreak;
                }
                else
                {
                    dryStreak = 0;
                }

                var pt = new StarPoint(
                    wp.StarSystem, wx, wy, wz, kind, wp.IsCurrentSystem,
                    $"#{wp.Index} {wp.StarSystem} [{wp.StarClass}] {wp.StepDistanceLy.ToString("0.0", CultureInfo.InvariantCulture)} LY");
                routePts.Add(pt);
                points.Add(pt);
            }
        }

        foreach (var v in _recentVisited)
        {
            if (!IsSafeCoordinate(v.X) || !IsSafeCoordinate(v.Y) || !IsSafeCoordinate(v.Z))
                continue;
            var pt = new StarPoint(v.SystemName, v.X, v.Y, v.Z, "trail", false, $"History: {v.SystemName}");
            trailPts.Add(pt);
            points.Add(pt);
        }

        int dssaAdded = 0;
        foreach (var d in _dssa)
        {
            if (dssaAdded >= 5)
                break;
            if (!IsSafeCoordinate(d.X) || !IsSafeCoordinate(d.Y) || !IsSafeCoordinate(d.Z))
                continue;
            string distTxt = double.IsFinite(d.DistanceLy)
                ? d.DistanceLy.ToString("0", CultureInfo.InvariantCulture)
                : "?";
            points.Add(new StarPoint(d.SystemName, d.X, d.Y, d.Z, "dssa", false, $"DSSA {d.Name} · {d.SystemName} ({distTxt} LY)"));
            dssaAdded++;
        }

        _cachedPoints = points;
        _cachedRoutePts = routePts;
        _cachedTrailPts = trailPts;
        _cachedWarn = maxDryStreak >= 2;
        string srcLabel = _useSpansh ? "Spansh" : "NavRoute";
        string warn = maxDryStreak >= 2 ? $"  ⚠ {maxDryStreak}× No-Scoop" : "";
        _cachedSummaryText = points.Count == 0
            ? ""
            : $"{srcLabel}: {routePts.Count} · Trail: {trailPts.Count} · DSSA: {dssaAdded}{warn}";

        if (points.Count > 0)
        {
            double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
            double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
            double minZ = double.PositiveInfinity, maxZ = double.NegativeInfinity;
            foreach (var p in points)
            {
                if (p.X < minX) minX = p.X; if (p.X > maxX) maxX = p.X;
                if (p.Y < minY) minY = p.Y; if (p.Y > maxY) maxY = p.Y;
                if (p.Z < minZ) minZ = p.Z; if (p.Z > maxZ) maxZ = p.Z;
            }
            _cachedCx = minX * 0.5 + maxX * 0.5;
            _cachedCy = minY * 0.5 + maxY * 0.5;
            _cachedCz = minZ * 0.5 + maxZ * 0.5;
            double rawSpan = Math.Max(maxX - minX, Math.Max(maxY - minY, maxZ - minZ));
            _cachedSpan = double.IsFinite(rawSpan) && rawSpan > 10.0 ? rawSpan : 10.0;
        }
    }

    private sealed record StarPoint(
        string Label,
        double X,
        double Y,
        double Z,
        string Kind, // "route-scoop" | "route-dry" | "route-neutron" | "route-other" | "trail" | "dssa"
        bool IsCurrent,
        string Tooltip);

    private void Render()
    {
        _canvas.Children.Clear();
        double w = ActualWidth > 40 ? ActualWidth - 12 : 420;
        double h = ActualHeight > 40 ? ActualHeight - 12 : 190;

        var points = _cachedPoints;
        var routePts = _cachedRoutePts;
        var trailPts = _cachedTrailPts;

        if (points.Count == 0)
        {
            _summaryText.Text = "";
            _emptyText.Text = _emptyLabel;
            return;
        }

        _emptyText.Text = "";
        _summaryText.Text = _cachedSummaryText;
        if (_lastSummaryWarnState != _cachedWarn)
        {
            _lastSummaryWarnState = _cachedWarn;
            _summaryText.SetResourceReference(TextBlock.ForegroundProperty, _cachedWarn ? "HudDangerBrush" : "HudTextBrush");
        }

        double cx = _cachedCx, cy = _cachedCy, cz = _cachedCz;
        double span = double.IsFinite(_cachedSpan) && _cachedSpan > 0 ? _cachedSpan : 10.0;
        double scale = Math.Min(w, h) * 0.72 / span * _zoom;
        double cosY = Math.Cos(_yaw), sinY = Math.Sin(_yaw);
        double cosP = Math.Cos(_pitch), sinP = Math.Sin(_pitch);

        (double Px, double Py, double Depth) Project(StarPoint p)
        {
            double dx = p.X - cx, dy = p.Y - cy, dz = p.Z - cz;
            double rx = dx * cosY - dz * sinY;
            double rz1 = dx * sinY + dz * cosY;
            double ry = dy * cosP - rz1 * sinP;
            double rz = dy * sinP + rz1 * cosP;
            return (w * 0.5 + rx * scale, h * 0.5 - ry * scale, rz);
        }

        if (trailPts.Count >= 2)
        {
            var poly = new Polyline
            {
                Stroke = TrailLineBrush,
                StrokeThickness = 1.1,
                StrokeDashArray = DashTrail,
                IsHitTestVisible = false
            };
            foreach (var tp in trailPts)
            {
                var (px, py, _) = Project(tp);
                if (double.IsFinite(px) && double.IsFinite(py))
                    poly.Points.Add(new System.Windows.Point(px, py));
            }
            _canvas.Children.Add(poly);
        }

        if (routePts.Count >= 2)
        {
            var poly = new Polyline
            {
                Stroke = RouteLineBrush,
                StrokeThickness = 1.6,
                IsHitTestVisible = false
            };
            foreach (var rp in routePts)
            {
                var (px, py, _) = Project(rp);
                if (double.IsFinite(px) && double.IsFinite(py))
                    poly.Points.Add(new System.Windows.Point(px, py));
            }
            _canvas.Children.Add(poly);
        }

        _projectedScratch.Clear();
        if (_projectedScratch.Capacity < points.Count)
            _projectedScratch.Capacity = points.Count;
        foreach (var p in points)
        {
            var (px, py, depth) = Project(p);
            if (double.IsFinite(px) && double.IsFinite(py))
                _projectedScratch.Add((p, px, py, depth));
        }
        _projectedScratch.Sort(static (a, b) => a.Depth.CompareTo(b.Depth));

        foreach (var (pt, projPx, projPy, _) in _projectedScratch)
        {
            if (pt.Kind == "dssa")
            {
                var diamond = new Polygon
                {
                    Points = DssaDiamondPoints,
                    Fill = DssaBrush,
                    ToolTip = pt.Tooltip
                };
                Canvas.SetLeft(diamond, projPx);
                Canvas.SetTop(diamond, projPy);
                _canvas.Children.Add(diamond);
                continue;
            }

            double r = pt.IsCurrent ? 5.0 : pt.Kind == "trail" ? 2.4 : 3.8;
            var brush = pt.Kind switch
            {
                "route-neutron" => NeutronBrush,
                "route-scoop" => ScoopBrush,
                "route-dry" => DryBrush,
                "route-other" => UnknownBrush,
                _ => TrailLineBrush
            };
            var dot = new Ellipse
            {
                Width = r * 2,
                Height = r * 2,
                Fill = brush,
                ToolTip = pt.Tooltip
            };
            Canvas.SetLeft(dot, projPx - r);
            Canvas.SetTop(dot, projPy - r);
            _canvas.Children.Add(dot);

            if (pt.IsCurrent)
            {
                var ring = new Ellipse
                {
                    Width = (r + 3.2) * 2,
                    Height = (r + 3.2) * 2,
                    Stroke = CurrentRingBrush,
                    StrokeThickness = 1.4,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(ring, projPx - r - 3.2);
                Canvas.SetTop(ring, projPy - r - 3.2);
                _canvas.Children.Add(ring);
            }
        }
    }
}
