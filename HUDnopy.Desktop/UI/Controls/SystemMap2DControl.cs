// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Controls/SystemMap2DControl.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Interactive 2D schematic orbital System Map rendered on a WPF Canvas
//              with semantic value coloring, barycentre tree bus, asteroid belts,
//              binary moon brackets, structural station icons, and quick inspection cards.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using HUDnopy.Models;
using HUDnopy.Services;

namespace HUDnopy.UI.Controls;

/// <summary>
/// Interactive 2D orbital schematic of the current system's unified ExplorationBodies.
/// Clicking any body raises BodySelected and displays its quick summary card.
/// </summary>
public sealed class SystemMap2DControl : Border
{
    private static readonly SolidColorBrush SpineBrush = CreateFrozenBrush(85, 255, 255, 255);
    private static readonly SolidColorBrush LeftTreeBrush = CreateFrozenBrush(145, 226, 232, 240);
    private static readonly SolidColorBrush BracketBrush = CreateFrozenBrush(145, 255, 195, 75);
    private static readonly SolidColorBrush RingOuterBrush = CreateFrozenBrush(230, 238, 222, 184);
    private static readonly SolidColorBrush RingInnerBrush = CreateFrozenBrush(145, 200, 182, 145);
    private static readonly SolidColorBrush CrossBrush = CreateFrozenBrush(225, 241, 245, 249);
    private static readonly SolidColorBrush RockBrush = CreateFrozenBrush(215, 203, 213, 225);
    private static readonly SolidColorBrush DimRockBrush = CreateFrozenBrush(150, 148, 163, 184);
    private static readonly SolidColorBrush FallbackGrayBrush = CreateFrozenBrush(255, Colors.Gray.R, Colors.Gray.G, Colors.Gray.B);
    private static readonly RotateTransform RingRotate = CreateFrozenRotate(-18);
    private static readonly DoubleCollection BioDash = CreateFrozenDash(2, 2);
    private static readonly ConcurrentDictionary<string, SolidColorBrush> ParsedBrushCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<uint, SolidColorBrush> AlphaBrushCache = new();
    private static readonly System.Windows.Media.FontFamily MicroBadgeFont = new("Consolas");
    private static readonly LinearGradientBrush EarthLikeGradientBrush = CreateEarthLikeBrush();

    private static LinearGradientBrush CreateEarthLikeBrush()
    {
        var b = new LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0.1, 0.1),
            EndPoint = new System.Windows.Point(0.9, 0.9),
            GradientStops =
            {
                new GradientStop(System.Windows.Media.Color.FromRgb(235, 245, 255), 0.0),
                new GradientStop(System.Windows.Media.Color.FromRgb(30, 107, 214), 0.25),
                new GradientStop(System.Windows.Media.Color.FromRgb(56, 142, 60), 0.58),
                new GradientStop(System.Windows.Media.Color.FromRgb(24, 90, 180), 0.82),
                new GradientStop(System.Windows.Media.Color.FromRgb(120, 105, 72), 1.0)
            }
        };
        b.Freeze();
        return b;
    }

    private readonly ScrollViewer _scroll;
    private readonly Canvas _canvas;
    private IReadOnlyList<ExplorationBodyItem> _lastBodies = Array.Empty<ExplorationBodyItem>();
    private string? _lastSystemName;
    private bool _isOrreryMode;
    private string _activeFilter = "all";
    private static readonly (double dx, double dy, double r, bool bright)[] AsteroidBeltRocks =
    [
        (-2.0, -13.0, 1.8, false),
        ( 1.2,  -9.0, 2.3, true),
        (-1.5,  -5.0, 1.9, true),
        ( 2.2,  -1.5, 2.6, true),
        (-1.0,   2.5, 2.2, true),
        ( 1.8,   6.5, 2.4, true),
        (-1.4,  10.0, 1.9, false),
        ( 0.8,  13.2, 1.6, false)
    ];

    private string _lastSignature = "";
    private IReadOnlyList<ExplorationBodyItem>? _lastRenderedBodies;
    private int _lastRenderedBodiesCount;
    private string? _lastRenderedSystemName;
    private bool _lastRenderedOrrery;
    private string _lastRenderedFilter = "";
    private System.Windows.Point? _pressPoint;
    private ExplorationBodyItem? _pressedBody;

    public bool IsOrreryMode => _isOrreryMode;

    public event Action<ExplorationBodyItem>? BodySelected;

    public void SetDisplayMode(bool orreryMode)
    {
        if (_isOrreryMode == orreryMode)
            return;
        _isOrreryMode = orreryMode;
        _lastSignature = "";
        _lastRenderedBodies = null;
        UpdateMap(_lastBodies, _lastSystemName);
    }

    public void SetFilter(string? filter)
    {
        string normalized = string.IsNullOrWhiteSpace(filter) ? "all" : filter.Trim().ToLowerInvariant();
        if (string.Equals(_activeFilter, normalized, StringComparison.Ordinal))
            return;
        _activeFilter = normalized;
        _lastSignature = "";
        _lastRenderedBodies = null;
        UpdateMap(_lastBodies, _lastSystemName);
    }

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static RotateTransform CreateFrozenRotate(double angle)
    {
        var rt = new RotateTransform(angle);
        rt.Freeze();
        return rt;
    }

    private static DoubleCollection CreateFrozenDash(params double[] values)
    {
        var col = new DoubleCollection(values);
        col.Freeze();
        return col;
    }

    private const int MaxBrushCacheEntries = 256;

    private static SolidColorBrush GetAlphaBrush(System.Windows.Media.Color c, byte alpha)
    {
        uint key = ((uint)alpha << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
        if (AlphaBrushCache.Count >= MaxBrushCacheEntries && !AlphaBrushCache.ContainsKey(key))
            AlphaBrushCache.Clear();
        return AlphaBrushCache.GetOrAdd(key, k => CreateFrozenBrush((byte)(k >> 24), (byte)(k >> 16), (byte)(k >> 8), (byte)k));
    }

    public SystemMap2DControl()
    {
        SetResourceReference(BackgroundProperty, "HudBgBrush");
        BorderThickness = new Thickness(1);
        SetResourceReference(BorderBrushProperty, "HudBorderBrush");
        Padding = new Thickness(8);

        var root = new StackPanel();
        _canvas = new Canvas { Height = 150, Background = System.Windows.Media.Brushes.Transparent };
        _scroll = new ScrollViewer
        {
            Content = _canvas,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            PanningMode = PanningMode.Both,
            MaxHeight = 280
        };
        root.Children.Add(_scroll);

        Child = root;
    }

    public void UpdateMap(IReadOnlyList<ExplorationBodyItem> bodies, string? systemName)
    {
        _lastBodies = bodies ?? Array.Empty<ExplorationBodyItem>();
        _lastSystemName = systemName;
        if (bodies is null || bodies.Count == 0)
        {
            _pressPoint = null;
            _pressedBody = null;
            _canvas.Children.Clear();
            _canvas.Width = double.NaN;
            _canvas.Height = 150;
            _lastSignature = "";
            _lastRenderedBodies = null;
            _lastRenderedBodiesCount = 0;
            return;
        }

        if (ReferenceEquals(bodies, _lastRenderedBodies) &&
            bodies.Count == _lastRenderedBodiesCount &&
            string.Equals(systemName, _lastRenderedSystemName, StringComparison.Ordinal) &&
            _isOrreryMode == _lastRenderedOrrery &&
            string.Equals(_activeFilter, _lastRenderedFilter, StringComparison.Ordinal) &&
            _lastSignature.Length > 0)
        {
            return;
        }

        var sigHash = new HashCode();
        sigHash.Add(systemName, StringComparer.Ordinal);
        sigHash.Add(_isOrreryMode);
        sigHash.Add(_activeFilter, StringComparer.Ordinal);
        sigHash.Add(bodies.Count);
        foreach (var b in bodies)
        {
            sigHash.Add(b.Id);
            sigHash.Add(b.BodyId);
            sigHash.Add(b.BodyName, StringComparer.Ordinal);
            sigHash.Add(b.BodyType, StringComparer.Ordinal);
            sigHash.Add(b.PlanetClass, StringComparer.Ordinal);
            sigHash.Add(b.StarType ?? "", StringComparer.Ordinal);
            sigHash.Add(b.SemiMajorAxisMeters);
            sigHash.Add(b.Periapsis);
            sigHash.Add(b.WasMapped);
            sigHash.Add(b.HasCompletedMapping);
            sigHash.Add(b.BiologicalSignalCount);
            sigHash.Add(b.GeologicalSignalCount);
            sigHash.Add(b.ReserveLevel, StringComparer.Ordinal);
            sigHash.Add(b.WasDiscovered);
            sigHash.Add(b.DataSource, StringComparer.Ordinal);
            sigHash.Add(b.Parents?.Count ?? 0);
            sigHash.Add(b.DirectParentBodyId);
            sigHash.Add(b.DirectParentType, StringComparer.Ordinal);
            sigHash.Add(b.HostStarBodyId);
            sigHash.Add(b.ParentPlanetBodyId);
            sigHash.Add(b.BarycentreId);
            sigHash.Add(b.Atmosphere, StringComparer.Ordinal);
            sigHash.Add(b.AtmosphereType, StringComparer.Ordinal);
            sigHash.Add(b.SurfaceGravity);
            sigHash.Add(b.Landable);
            sigHash.Add(b.TerraformState, StringComparer.Ordinal);
            sigHash.Add(b.Stations?.Count ?? 0);
            if (b.Stations is not null)
            {
                foreach (string st in b.Stations)
                    sigHash.Add(st, StringComparer.Ordinal);
            }
            sigHash.Add(b.Rings?.Count ?? 0);
            if (b.Rings is not null)
            {
                foreach (var rg in b.Rings)
                {
                    sigHash.Add(rg.Name, StringComparer.Ordinal);
                    sigHash.Add(rg.RingClass, StringComparer.Ordinal);
                }
            }
        }
        string sig = $"{systemName}|{bodies.Count}|{sigHash.ToHashCode()}";
        _lastRenderedBodies = bodies;
        _lastRenderedBodiesCount = bodies.Count;
        _lastRenderedSystemName = systemName;
        _lastRenderedOrrery = _isOrreryMode;
        _lastRenderedFilter = _activeFilter;
        if (string.Equals(sig, _lastSignature, StringComparison.Ordinal))
            return;
        _lastSignature = sig;

        var layout = SystemMapLayoutBuilder.Build(bodies, systemName);
        var nodes = layout.Nodes;
        _pressPoint = null;
        _pressedBody = null;
        _canvas.Children.Clear();
        if (_isOrreryMode)
        {
            RenderOrrery2D(layout);
            return;
        }
        _canvas.Width = layout.CanvasWidth;
        _canvas.Height = layout.CanvasHeight;

        // 1. Left-hand orthogonal stellar barycentre tree bus
        foreach (var sl in layout.SafeSpineLines)
        {
            _canvas.Children.Add(new Line
            {
                X1 = sl.X1,
                Y1 = sl.Y1,
                X2 = sl.X2,
                Y2 = sl.Y2,
                Stroke = LeftTreeBrush,
                StrokeThickness = 1.4,
                IsHitTestVisible = false
            });
        }

        // 2. Connect main horizontal bodies per band, and primary moons edge-to-edge along each vertical moon column
        var lastHorizByBand = new Dictionary<int, int>();
        var lastMoonByParent = new Dictionary<int, int>();

        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (n.IsRootStar || n.IsBarycentre)
            {
                lastHorizByBand[n.StarBandIndex] = i;
            }
            else if (n.IndentLevel == 0)
            {
                if (lastHorizByBand.TryGetValue(n.StarBandIndex, out int prevIdx))
                {
                    var prev = nodes[prevIdx];
                    double prevPad = prev.IsStar ? 4 : (prev.IsAsteroidBelt ? -3 : 0);
                    double curPad = n.IsStar ? 4 : (n.IsAsteroidBelt ? -3 : 0);
                    _canvas.Children.Add(new Line
                    {
                        X1 = prev.X + prev.RadiusPx + prevPad,
                        Y1 = prev.Y,
                        X2 = n.X - n.RadiusPx - curPad,
                        Y2 = n.Y,
                        Stroke = SpineBrush,
                        StrokeThickness = 1.2,
                        IsHitTestVisible = false
                    });
                }
                lastHorizByBand[n.StarBandIndex] = i;
                lastMoonByParent[i] = i;
            }
            else if (n.ParentIndex >= 0 && n.ParentIndex < nodes.Count)
            {
                var parent = nodes[n.ParentIndex];
                if (Math.Abs(n.X - parent.X) < 1.0)
                {
                    // Edge-to-edge vertical moon connector from the previous body in this column
                    // so the line never passes through the center/fill of intermediate moons!
                    int prevInColIdx = lastMoonByParent.GetValueOrDefault(n.ParentIndex, n.ParentIndex);
                    var prevInCol = nodes[prevInColIdx];
                    _canvas.Children.Add(new Line
                    {
                        X1 = prevInCol.X,
                        Y1 = prevInCol.Y + prevInCol.RadiusPx,
                        X2 = n.X,
                        Y2 = n.Y - n.RadiusPx,
                        Stroke = SpineBrush,
                        StrokeThickness = 1.1,
                        IsHitTestVisible = false
                    });
                    lastMoonByParent[n.ParentIndex] = i;
                }
                else if (Math.Abs(n.Y - parent.Y) < 1.0)
                {
                    // Straight horizontal sub-moon connector to the right of its parent moon (same Y)
                    _canvas.Children.Add(new Line
                    {
                        X1 = parent.X + parent.RadiusPx,
                        Y1 = parent.Y,
                        X2 = n.X - n.RadiusPx,
                        Y2 = n.Y,
                        Stroke = SpineBrush,
                        StrokeThickness = 1.1,
                        IsHitTestVisible = false
                    });
                    lastMoonByParent[n.ParentIndex] = i;
                }
                else
                {
                    // Additional sibling sub-moons (cIdx > 0) hanging vertically below the first sub-moon
                    int prevSubIdx = lastMoonByParent.GetValueOrDefault(n.ParentIndex, n.ParentIndex);
                    var prevSub = nodes[prevSubIdx];
                    _canvas.Children.Add(new Line
                    {
                        X1 = n.X,
                        Y1 = prevSub.Y + prevSub.RadiusPx,
                        X2 = n.X,
                        Y2 = n.Y - n.RadiusPx,
                        Stroke = SpineBrush,
                        StrokeThickness = 1.1,
                        IsHitTestVisible = false
                    });
                    lastMoonByParent[n.ParentIndex] = i;
                }
            }
        }

        // 3. Binary pair top brackets (┌───┐)
        foreach (var br in layout.Brackets)
        {
            _canvas.Children.Add(new Line { X1 = br.X1, Y1 = br.AnchorY1, X2 = br.X1, Y2 = br.TopY, Stroke = BracketBrush, StrokeThickness = 1.3, IsHitTestVisible = false });
            _canvas.Children.Add(new Line { X1 = br.X1, Y1 = br.TopY, X2 = br.X2, Y2 = br.TopY, Stroke = BracketBrush, StrokeThickness = 1.3, IsHitTestVisible = false });
            _canvas.Children.Add(new Line { X1 = br.X2, Y1 = br.TopY, X2 = br.X2, Y2 = br.AnchorY2, Stroke = BracketBrush, StrokeThickness = 1.3, IsHitTestVisible = false });
        }

        // 3b. Binary moon left-side vertical brackets
        foreach (var mb in layout.SafeMoonBrackets)
        {
            _canvas.Children.Add(new Line { X1 = mb.AnchorX1, Y1 = mb.Y1, X2 = mb.LeftX, Y2 = mb.Y1, Stroke = BracketBrush, StrokeThickness = 1.25, IsHitTestVisible = false });
            _canvas.Children.Add(new Line { X1 = mb.LeftX, Y1 = mb.Y1, X2 = mb.LeftX, Y2 = mb.Y2, Stroke = BracketBrush, StrokeThickness = 1.25, IsHitTestVisible = false });
            _canvas.Children.Add(new Line { X1 = mb.LeftX, Y1 = mb.Y2, X2 = mb.AnchorX2, Y2 = mb.Y2, Stroke = BracketBrush, StrokeThickness = 1.25, IsHitTestVisible = false });
        }

        // 4. Draw nodes (Barycentres ×, Asteroid Belts, Stars, Planets, Moons, Sub-moons, and Station icons)
        foreach (var n in nodes)
        {
            if (n.IsBarycentre)
            {
                DrawBarycentreNode(n);
                continue;
            }

            if (n.IsAsteroidBelt)
            {
                DrawAsteroidBeltNode(n);
                continue;
            }

            var fill = ParseBrush(n.FillHex);
            var stroke = ParseBrush(n.StrokeHex);
            bool matchesFilter = MatchesFilter(n, _activeFilter);
            double opacity = (n.IsSpanshOnly ? 0.58 : 1.0) * (matchesFilter ? 1.0 : 0.22);

            if (n.IsStar)
            {
                // Soft stellar corona / radial glow behind the star disc
                var glowColor = fill.Color;
                var coronaBrush = new RadialGradientBrush
                {
                    GradientStops =
                    {
                        new GradientStop(System.Windows.Media.Color.FromArgb(145, glowColor.R, glowColor.G, glowColor.B), 0.35),
                        new GradientStop(System.Windows.Media.Color.FromArgb(45, glowColor.R, glowColor.G, glowColor.B), 0.72),
                        new GradientStop(System.Windows.Media.Color.FromArgb(0, glowColor.R, glowColor.G, glowColor.B), 1.0)
                    }
                };
                coronaBrush.Freeze();
                double glowR = n.RadiusPx * 1.48;
                var corona = new Ellipse
                {
                    Width = glowR * 2,
                    Height = glowR * 2,
                    Fill = coronaBrush,
                    Opacity = opacity,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(corona, n.X - glowR);
                Canvas.SetTop(corona, n.Y - glowR);
                _canvas.Children.Add(corona);
            }

            if (!string.IsNullOrEmpty(n.AtmosphereHaloHex))
            {
                var atmColor = ParseBrush(n.AtmosphereHaloHex).Color;
                var atmHalo = new Ellipse
                {
                    Width = (n.RadiusPx + 3.2) * 2,
                    Height = (n.RadiusPx + 3.2) * 2,
                    Stroke = GetAlphaBrush(atmColor, 140),
                    StrokeThickness = 2.0,
                    Opacity = opacity,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(atmHalo, n.X - n.RadiusPx - 3.2);
                Canvas.SetTop(atmHalo, n.Y - n.RadiusPx - 3.2);
                _canvas.Children.Add(atmHalo);
            }

            if (n.HasBioHalo)
            {
                var halo = new Ellipse
                {
                    Width = (n.RadiusPx + 5.5) * 2,
                    Height = (n.RadiusPx + 5.5) * 2,
                    Stroke = ParseBrush("#00E676"),
                    StrokeThickness = 1.2,
                    StrokeDashArray = BioDash,
                    Opacity = 0.85 * opacity,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(halo, n.X - n.RadiusPx - 5.5);
                Canvas.SetTop(halo, n.Y - n.RadiusPx - 5.5);
                _canvas.Children.Add(halo);
            }

            System.Windows.Media.Brush orbFill = fill;
            if (n.IsStar && !n.FillHex.Equals("#0B0E17", StringComparison.OrdinalIgnoreCase))
            {
                var c = fill.Color;
                var starTypeUpper = (n.Body.StarType ?? "").ToUpperInvariant();
                var coreColor = starTypeUpper is "L" or "T" or "Y"
                    ? System.Windows.Media.Color.FromRgb((byte)Math.Min(255, c.R + 70), (byte)Math.Min(255, c.G + 45), (byte)Math.Min(255, c.B + 70))
                    : Colors.White;
                var starBrush = new RadialGradientBrush
                {
                    GradientOrigin = new System.Windows.Point(0.38, 0.38),
                    GradientStops =
                    {
                        new GradientStop(coreColor, 0.0),
                        new GradientStop(c, 0.52),
                        new GradientStop(System.Windows.Media.Color.FromRgb((byte)(c.R * 0.65), (byte)(c.G * 0.65), (byte)(c.B * 0.65)), 1.0)
                    }
                };
                starBrush.Freeze();
                orbFill = starBrush;
            }
            else if (n.IsEarthLike)
            {
                orbFill = EarthLikeGradientBrush;
            }

            string tipText = $"{n.Body.BodyName} ({n.Body.BodyType}) [{n.Body.DataSource}]";
            if (!string.IsNullOrWhiteSpace(n.StationsSummary))
                tipText += $"\n⬡ {n.StationsSummary}";

            var orb = new Ellipse
            {
                Width = n.RadiusPx * 2,
                Height = n.RadiusPx * 2,
                Fill = orbFill,
                Stroke = stroke,
                StrokeThickness = n.IsStar ? 1.0 : n.IsHighGravity ? 2.4 : 1.3,
                Opacity = opacity,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(orb, n.X - n.RadiusPx);
            Canvas.SetTop(orb, n.Y - n.RadiusPx);
            _canvas.Children.Add(orb);

            AddInteractiveHitTarget(n.X, n.Y, Math.Max(n.RadiusPx * 2, 38), tipText, n.Body);

            if (n.HasRings)
            {
                // Draw tilted planetary/brown-dwarf ring on top with inner + outer dust bands so it stands out clearly
                var outerRing = new Ellipse
                {
                    Width = n.RadiusPx * 3.3,
                    Height = n.RadiusPx * 0.95,
                    Stroke = RingOuterBrush,
                    StrokeThickness = n.IsStar ? 2.6 : 2.1,
                    Opacity = opacity,
                    RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
                    RenderTransform = RingRotate,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(outerRing, n.X - outerRing.Width / 2);
                Canvas.SetTop(outerRing, n.Y - outerRing.Height / 2);
                _canvas.Children.Add(outerRing);

                var innerRing = new Ellipse
                {
                    Width = n.RadiusPx * 2.65,
                    Height = n.RadiusPx * 0.72,
                    Stroke = RingInnerBrush,
                    StrokeThickness = 1.2,
                    Opacity = opacity,
                    RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
                    RenderTransform = RingRotate,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(innerRing, n.X - innerRing.Width / 2);
                Canvas.SetTop(innerRing, n.Y - innerRing.Height / 2);
                _canvas.Children.Add(innerRing);
            }

            if (n.StationCount > 0)
            {
                DrawStationBadge(n, tipText);
            }

            DrawSemanticMicroBadges(n, opacity);
        }
    }

    private static bool MatchesFilter(SystemMapNode n, string filter) => filter switch
    {
        "bio" => n.HasBioHalo,
        "geo" => n.HasGeoSignals,
        "tf" => n.IsTerraformable || n.IsEarthLike,
        "pristine" => n.IsPristineRing,
        "stations" => n.StationCount > 0,
        "highg" => n.IsHighGravity,
        _ => true
    };

    private void DrawSemanticMicroBadges(SystemMapNode n, double opacity)
    {
        int count = (n.HasGeoSignals ? 1 : 0) + (n.IsTerraformable ? 1 : 0) + (n.IsPristineRing ? 1 : 0);
        if (count == 0)
            return;

        double startX = n.X - ((count - 1) * 14.0);
        double y = n.Y + n.RadiusPx + 2.5;
        int idx = 0;
        void AddBadge(string label, string hex)
        {
            var tb = new TextBlock
            {
                Text = label,
                FontSize = 8.5,
                FontWeight = FontWeights.Bold,
                FontFamily = MicroBadgeFont,
                Foreground = ParseBrush(hex),
                Opacity = opacity,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(tb, startX + idx * 24.0 - 8.0);
            Canvas.SetTop(tb, y);
            _canvas.Children.Add(tb);
            idx++;
        }
        if (n.HasGeoSignals) AddBadge("GEO", "#F97316");
        if (n.IsTerraformable) AddBadge("TF", "#38BDF8");
        if (n.IsPristineRing) AddBadge("PRIS", "#FACC15");
    }

    private void RenderOrrery2D(SystemMapLayoutResult layout)
    {
        var nodes = layout.Nodes.Where(static n => !n.IsBarycentre && !n.IsAsteroidBelt).ToList();
        const double w = 680;
        const double h = 260;
        _canvas.Width = w;
        _canvas.Height = h;

        double cx = w * 0.5;
        double cy = h * 0.5;
        var indexByNode = new Dictionary<SystemMapNode, int>(layout.Nodes.Count, ReferenceEqualityComparer.Instance);
        for (int i = 0; i < layout.Nodes.Count; i++)
            indexByNode[layout.Nodes[i]] = i;

        var stars = nodes.Where(static n => n.IsStar).ToList();
        var primaryPlanets = nodes.Where(static n => !n.IsStar && n.IndentLevel == 0).ToList();
        var nodeCoords = new Dictionary<int, (double X, double Y)>();

        for (int s = 0; s < stars.Count; s++)
        {
            var star = stars[s];
            double sr = s == 0
                ? Math.Clamp(star.RadiusPx, 10, 18)
                : Math.Clamp(star.RadiusPx * 0.65, 6, 11);
            double sx = cx;
            double sy = cy;
            if (s > 0)
            {
                double sa = (-135.0 + (s - 1) * 48.0) * Math.PI / 180.0;
                double sdist = 20.0 + (s - 1) * 10.0;
                sx = cx + sdist * Math.Cos(sa);
                sy = cy + sdist * Math.Sin(sa);
            }
            if (indexByNode.TryGetValue(star, out int starIdx))
                nodeCoords[starIdx] = (sx, sy);

            var starOrb = new Ellipse
            {
                Width = sr * 2,
                Height = sr * 2,
                Fill = ParseBrush(star.FillHex),
                Stroke = ParseBrush(star.StrokeHex),
                StrokeThickness = 1.2,
                Opacity = MatchesFilter(star, _activeFilter) ? 1.0 : 0.25,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(starOrb, sx - sr);
            Canvas.SetTop(starOrb, sy - sr);
            _canvas.Children.Add(starOrb);
            string starTip = $"{star.Body.BodyName} ({star.Body.BodyType}) [{star.Body.DataSource}]";
            if (!string.IsNullOrWhiteSpace(star.StationsSummary))
                starTip += $"\n⬡ {star.StationsSummary}";
            AddInteractiveHitTarget(sx, sy, Math.Max(38, sr * 2.2), starTip, star.Body);
        }

        double maxOrbit = Math.Min(w, h) * 0.44;
        double minOrbit = 28;
        bool hasAnySemiMajor = primaryPlanets.Any(static x => x.SemiMajorAxisMeters is double sm && double.IsFinite(sm) && sm > 0);

        for (int i = 0; i < primaryPlanets.Count; i++)
        {
            var p = primaryPlanets[i];
            int idxInLayout = indexByNode.GetValueOrDefault(p, -1);
            double frac = primaryPlanets.Count <= 1 ? 0.55 : (i + 1.0) / (primaryPlanets.Count + 0.4);
            double orbitR = p.SemiMajorAxisMeters is double sma && double.IsFinite(sma) && sma > 0 && hasAnySemiMajor
                ? Math.Clamp(minOrbit + (Math.Log10(Math.Max(1e8, sma)) - 8.5) * ((maxOrbit - minOrbit) / 5.5), minOrbit, maxOrbit)
                : minOrbit + frac * (maxOrbit - minOrbit);

            var orbitRing = new Ellipse
            {
                Width = orbitR * 2,
                Height = orbitR * 1.44,
                Stroke = SpineBrush,
                StrokeThickness = 0.85,
                Opacity = 0.55,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(orbitRing, cx - orbitR);
            Canvas.SetTop(orbitRing, cy - orbitR * 0.72);
            _canvas.Children.Add(orbitRing);

            double angle = p.PeriapsisDeg is double pd && double.IsFinite(pd)
                ? pd * Math.PI / 180.0
                : ((i * 137.5) % 360.0) * Math.PI / 180.0;
            double px = cx + orbitR * Math.Cos(angle);
            double py = cy + orbitR * 0.72 * Math.Sin(angle);
            if (idxInLayout >= 0)
                nodeCoords[idxInLayout] = (px, py);

            double pr = Math.Clamp(p.RadiusPx * 0.72, 4.5, 11.0);
            double op = (p.IsSpanshOnly ? 0.58 : 1.0) * (MatchesFilter(p, _activeFilter) ? 1.0 : 0.22);
            var orb = new Ellipse
            {
                Width = pr * 2,
                Height = pr * 2,
                Fill = ParseBrush(p.FillHex),
                Stroke = ParseBrush(p.StrokeHex),
                StrokeThickness = p.IsHighGravity ? 2.0 : 1.2,
                Opacity = op,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(orb, px - pr);
            Canvas.SetTop(orb, py - pr);
            _canvas.Children.Add(orb);
            if (p.HasBioHalo)
            {
                var bioRing = new Ellipse
                {
                    Width = (pr + 3.5) * 2,
                    Height = (pr + 3.5) * 2,
                    Stroke = ParseBrush("#00E676"),
                    StrokeThickness = 1.2,
                    StrokeDashArray = BioDash,
                    Opacity = op,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(bioRing, px - pr - 3.5);
                Canvas.SetTop(bioRing, py - pr - 3.5);
                _canvas.Children.Add(bioRing);
            }
            string planetTip = $"{p.Body.BodyName} ({p.Body.BodyType}) [{p.Body.DataSource}]";
            if (!string.IsNullOrWhiteSpace(p.StationsSummary))
                planetTip += $"\n⬡ {p.StationsSummary}";
            AddInteractiveHitTarget(px, py, Math.Max(38, pr * 2.4), planetTip, p.Body);
        }

        // Render moons & sub-moons in ascending IndentLevel order so parent coordinates resolve cleanly
        var moonIndexByParent = new Dictionary<int, int>();
        foreach (var m in nodes.Where(static n => !n.IsStar && n.IndentLevel > 0).OrderBy(static n => n.IndentLevel))
        {
            if (!nodeCoords.TryGetValue(m.ParentIndex, out var parentPt))
                continue;
            int ord = moonIndexByParent.GetValueOrDefault(m.ParentIndex, 0);
            moonIndexByParent[m.ParentIndex] = ord + 1;
            double ma = (ord * 72.0 + (m.IndentLevel > 1 ? 15.0 : 25.0)) * Math.PI / 180.0;
            double mr = m.IndentLevel > 1 ? (9.0 + ord * 3.5) : (14.0 + ord * 4.5);
            double mx = parentPt.X + mr * Math.Cos(ma);
            double my = parentPt.Y + mr * Math.Sin(ma);
            if (indexByNode.TryGetValue(m, out int mIdx))
                nodeCoords[mIdx] = (mx, my);
            double dotSize = m.IndentLevel > 1 ? 4.5 : 6.0;
            double halfSize = dotSize * 0.5;
            double op = (m.IsSpanshOnly ? 0.58 : 1.0) * (MatchesFilter(m, _activeFilter) ? 1.0 : 0.22);
            var mOrb = new Ellipse
            {
                Width = dotSize,
                Height = dotSize,
                Fill = ParseBrush(m.FillHex),
                Stroke = ParseBrush(m.StrokeHex),
                StrokeThickness = 1.0,
                Opacity = op,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(mOrb, mx - halfSize);
            Canvas.SetTop(mOrb, my - halfSize);
            _canvas.Children.Add(mOrb);
            double moonHit = 38.0;
            string moonTip = $"{m.Body.BodyName} ({m.Body.BodyType}) [{m.Body.DataSource}]";
            if (!string.IsNullOrWhiteSpace(m.StationsSummary))
                moonTip += $"\n⬡ {m.StationsSummary}";
            AddInteractiveHitTarget(mx, my, moonHit, moonTip, m.Body);
        }
    }

    private void AddInteractiveHitTarget(double cx, double cy, double diameter, string tipText, ExplorationBodyItem body)
    {
        var hit = new Ellipse
        {
            Width = diameter,
            Height = diameter,
            Fill = System.Windows.Media.Brushes.Transparent,
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = tipText
        };
        hit.MouseLeftButtonDown += (_, e) =>
        {
            _pressPoint = e.GetPosition(_canvas);
            _pressedBody = body;
        };
        hit.MouseLeftButtonUp += (_, e) =>
        {
            if (ReferenceEquals(_pressedBody, body) && _pressPoint is { } start)
            {
                var end = e.GetPosition(_canvas);
                double dx = end.X - start.X;
                double dy = end.Y - start.Y;
                if (dx * dx + dy * dy <= 36.0) // <= 6 px drag tolerance
                {
                    e.Handled = true;
                    ShowBodyDetail(body);
                }
            }
            _pressPoint = null;
            _pressedBody = null;
        };
        Canvas.SetLeft(hit, cx - diameter / 2.0);
        Canvas.SetTop(hit, cy - diameter / 2.0);
        _canvas.Children.Add(hit);
    }

    private void DrawBarycentreNode(SystemMapNode n)
    {
        const double arm = 5.5;
        _canvas.Children.Add(new Line
        {
            X1 = n.X - arm,
            Y1 = n.Y - arm,
            X2 = n.X + arm,
            Y2 = n.Y + arm,
            Stroke = CrossBrush,
            StrokeThickness = 1.8,
            ToolTip = $"{n.Body.BodyName}"
        });
        _canvas.Children.Add(new Line
        {
            X1 = n.X - arm,
            Y1 = n.Y + arm,
            X2 = n.X + arm,
            Y2 = n.Y - arm,
            Stroke = CrossBrush,
            StrokeThickness = 1.8,
            ToolTip = $"{n.Body.BodyName}"
        });
    }

    private void DrawAsteroidBeltNode(SystemMapNode n)
    {
        foreach (var (dx, dy, r, bright) in AsteroidBeltRocks)
        {
            var dot = new Ellipse
            {
                Width = r * 2,
                Height = r * 2,
                Fill = bright ? RockBrush : DimRockBrush,
                ToolTip = $"{n.Body.BodyName} ({n.Body.BodyType})"
            };
            Canvas.SetLeft(dot, n.X + dx - r);
            Canvas.SetTop(dot, n.Y + dy - r);
            _canvas.Children.Add(dot);
        }
    }

    private void DrawStationBadge(SystemMapNode n, string tipText)
    {
        // Elite Dangerous-style structural orbital station / planetary settlement hexagon badge (amber/gold)
        double bx = n.X + n.RadiusPx * 0.78 + 4.5;
        double by = n.Y - n.RadiusPx * 0.78 - 3.5;
        const double r = 5.4;

        var hexPoints = new PointCollection(6);
        for (int i = 0; i < 6; i++)
        {
            double angle = (i * 60 - 30) * Math.PI / 180.0;
            hexPoints.Add(new System.Windows.Point(bx + r * Math.Cos(angle), by + r * Math.Sin(angle)));
        }
        hexPoints.Freeze();

        var hex = new Polygon
        {
            Points = hexPoints,
            Fill = ParseBrush("#0F172A"),
            Stroke = ParseBrush("#FBBF24"),
            StrokeThickness = 1.4,
            IsHitTestVisible = false
        };
        _canvas.Children.Add(hex);

        var coreDot = new Ellipse
        {
            Width = 3.6,
            Height = 3.6,
            Fill = ParseBrush("#FEF08A"),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(coreDot, bx - 1.8);
        Canvas.SetTop(coreDot, by - 1.8);
        _canvas.Children.Add(coreDot);

        AddInteractiveHitTarget(bx, by, 38, tipText, n.Body);
    }

    private void ShowBodyDetail(ExplorationBodyItem b)
    {
        BodySelected?.Invoke(b);
    }

    private static SolidColorBrush ParseBrush(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return FallbackGrayBrush;
        if (ParsedBrushCache.Count >= MaxBrushCacheEntries && !ParsedBrushCache.ContainsKey(hex))
            ParsedBrushCache.Clear();
        return ParsedBrushCache.GetOrAdd(hex, static h =>
        {
            try
            {
                if (System.Windows.Media.ColorConverter.ConvertFromString(h) is System.Windows.Media.Color c)
                    return CreateFrozenBrush(c.A, c.R, c.G, c.B);
            }
            catch
            {
                // Ignore invalid color string
            }
            return FallbackGrayBrush;
        });
    }
}
