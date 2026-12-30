// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Controls/AvionicsVisualControls.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Theme-adaptive vector avionics instruments (Glass Cockpit vitals,
//              Master Caution annunciator, Surface HSI compass, Route flight
//              strip, segmented proportional charts, and live audio spectrum
//              visualizer for Cockpit Streaming Radio & COVAS AI).
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using HUDnopy.Models;
using HUDnopy.Services;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using Point = System.Windows.Point;
using Rectangle = System.Windows.Shapes.Rectangle;
using Size = System.Windows.Size;

namespace HUDnopy.UI.Controls;

internal static class AvionicsBrushHelper
{
    public static readonly FontFamily MonoFont = new("Consolas");
    public static readonly DoubleCollection Dash22 = CreateFrozenDash(2, 2);
    public static readonly DoubleCollection Dash33 = CreateFrozenDash(3, 3);

    private static readonly DependencyProperty ThemeChangedCallbackProperty = DependencyProperty.RegisterAttached(
        "ThemeChangedCallback", typeof(Action), typeof(AvionicsBrushHelper), new PropertyMetadata(null));

    private static readonly DependencyProperty ThemeRefreshPendingProperty = DependencyProperty.RegisterAttached(
        "ThemeRefreshPending", typeof(bool), typeof(AvionicsBrushHelper), new PropertyMetadata(false));

    private static readonly (DependencyProperty Property, string ResourceKey)[] ThemeBrushHooks =
    [
        (CreateThemeHook("HudAccentBrushHook"), "HudAccentBrush"),
        (CreateThemeHook("HudSecondaryBrushHook"), "HudSecondaryBrush"),
        (CreateThemeHook("HudOkBrushHook"), "HudOkBrush"),
        (CreateThemeHook("HudDangerBrushHook"), "HudDangerBrush"),
        (CreateThemeHook("HudMutedBrushHook"), "HudMutedBrush"),
        (CreateThemeHook("HudTextBrushHook"), "HudTextBrush"),
        (CreateThemeHook("HudBgBrushHook"), "HudBgBrush")
    ];

    private static DependencyProperty CreateThemeHook(string name) =>
        DependencyProperty.RegisterAttached(name, typeof(Brush), typeof(AvionicsBrushHelper), new PropertyMetadata(null, OnThemeBrushHookChanged));

    private static void OnThemeBrushHookChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d.GetValue(ThemeChangedCallbackProperty) is not Action callback)
            return;
        if ((bool)d.GetValue(ThemeRefreshPendingProperty))
            return;
        d.SetValue(ThemeRefreshPendingProperty, true);
        var dispatcher = d.Dispatcher;
        if (dispatcher is not null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
        {
            dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                d.SetValue(ThemeRefreshPendingProperty, false);
                if (d.GetValue(ThemeChangedCallbackProperty) is Action cb)
                    cb();
            });
        }
        else
        {
            d.SetValue(ThemeRefreshPendingProperty, false);
            callback();
        }
    }

    public static void RegisterThemeHooks(FrameworkElement element, Action onThemeChanged)
    {
        element.SetValue(ThemeChangedCallbackProperty, onThemeChanged);
        foreach (var (property, resourceKey) in ThemeBrushHooks)
            element.SetResourceReference(property, resourceKey);
    }

    public static DoubleCollection CreateFrozenDash(params double[] values)
    {
        var d = new DoubleCollection(values);
        d.Freeze();
        return d;
    }

    public static Geometry FreezeGeometry(string pathData)
    {
        var g = Geometry.Parse(pathData);
        if (g.CanFreeze)
            g.Freeze();
        return g;
    }

    public static Color ResolveColor(FrameworkElement el, string resourceKey, Color fallback)
    {
        if (el.TryFindResource(resourceKey) is SolidColorBrush scb)
            return scb.Color;
        return fallback;
    }

    private static readonly System.Threading.Lock AlphaBrushLock = new();
    private static readonly Dictionary<uint, SolidColorBrush> AlphaBrushCache = new();
    private const int MaxAlphaBrushCacheEntries = 128;

    public static SolidColorBrush AlphaBrush(Color c, byte alpha)
    {
        uint key = ((uint)alpha << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
        lock (AlphaBrushLock)
        {
            if (AlphaBrushCache.TryGetValue(key, out var cached))
                return cached;
            var b = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
            b.Freeze();
            if (AlphaBrushCache.Count >= MaxAlphaBrushCacheEntries)
                AlphaBrushCache.Clear();
            AlphaBrushCache[key] = b;
            return b;
        }
    }

    public static Path BuildArcPath(double cx, double cy, double radius, double startDeg, double sweepDeg, Brush stroke, double thickness)
    {
        double clampedSweep = Math.Clamp(sweepDeg, 0, 359.5);
        double startRad = (startDeg - 90) * Math.PI / 180.0;
        double endRad = (startDeg + clampedSweep - 90) * Math.PI / 180.0;
        var p1 = new Point(cx + radius * Math.Cos(startRad), cy + radius * Math.Sin(startRad));
        var p2 = new Point(cx + radius * Math.Cos(endRad), cy + radius * Math.Sin(endRad));
        bool largeArc = clampedSweep > 180.0;

        var fig = new PathFigure { StartPoint = p1, IsClosed = false };
        fig.Segments.Add(new ArcSegment(p2, new Size(radius, radius), 0, largeArc, SweepDirection.Clockwise, true));
        var geo = new PathGeometry();
        geo.Figures.Add(fig);
        geo.Freeze();
        return new Path
        {
            Data = geo,
            Stroke = stroke,
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
    }
}

/// <summary>
/// Concentric Glass Cockpit vitals instrument: Shield + Hull arcs with tactical mode silhouette
/// (Ship / SRV / On-Foot) alongside a Fuel + Cargo radial gauge pair.
/// </summary>
public sealed class ShipVitalsGaugeControl : Canvas
{
    private static readonly DropShadowEffect TextContrastHalo = CreateTextContrastHalo();
    private static readonly Geometry ShipSilhouette = AvionicsBrushHelper.FreezeGeometry("M 60,39 L 76,65 L 65,62 L 60,67 L 55,62 L 44,65 Z");
    private static readonly Geometry SrvSilhouette = AvionicsBrushHelper.FreezeGeometry("M 48,62 L 54,50 L 66,50 L 72,62 Z M 46,64 L 52,64 L 52,68 L 46,68 Z M 68,64 L 74,64 L 74,68 L 68,68 Z");
    private static readonly Geometry FootSilhouette = AvionicsBrushHelper.FreezeGeometry("M 60,44 A 6,6 0 1 1 59.9,44 Z M 51,68 C 51,57 69,57 69,68 Z");
    private static readonly Geometry FuelDropletGeometry = AvionicsBrushHelper.FreezeGeometry("M 166,37 C 166,37 179,52 179,60 A 13,13 0 1 1 153,60 C 153,52 166,37 166,37 Z");
    private static readonly Geometry CargoCanisterGeometry = AvionicsBrushHelper.FreezeGeometry("M 262,40 L 276,48 L 276,64 L 262,72 L 248,64 L 248,48 Z M 248,48 L 262,56 L 276,48 M 262,56 L 262,72");
    private readonly record struct VitalsRenderKey(
        Color Accent, Color Secondary, Color Ok, Color Danger, Color Muted, Color Text,
        int HullTenths, bool ShieldsUp, int FuelTenths, int CargoTenths,
        string ModeTag, string FuelLabel, string CargoLabel, string ShdOn, string FuelTitle, string CargoTitle);
    private bool _hasRenderedKey;
    private VitalsRenderKey _lastKey;
    private bool _hasState;
    private double _lastHullPct;
    private bool _lastShieldsUp;
    private double _lastFuelPct;
    private double _lastCargoPct;
    private string _lastModeTag = "";
    private string _lastFuelLabel = "";
    private string _lastCargoLabel = "";
    private IReadOnlyDictionary<string, string>? _lastLabels;

    private static DropShadowEffect CreateTextContrastHalo()
    {
        var effect = new DropShadowEffect
        {
            Color = Color.FromRgb(4, 8, 14),
            BlurRadius = 6,
            ShadowDepth = 0,
            Opacity = 0.98
        };
        effect.Freeze();
        return effect;
    }

    public ShipVitalsGaugeControl()
    {
        Width = 320;
        Height = 116;
        ClipToBounds = false;
        AvionicsBrushHelper.RegisterThemeHooks(this, () =>
        {
            if (_hasState)
                Update(_lastHullPct, _lastShieldsUp, _lastFuelPct, _lastCargoPct, _lastModeTag, _lastFuelLabel, _lastCargoLabel, _lastLabels);
        });
    }

    public void Update(
        double hullPct,
        bool shieldsUp,
        double fuelPct,
        double cargoPct,
        string modeTag,
        string fuelLabel,
        string cargoLabel,
        IReadOnlyDictionary<string, string>? labels = null)
    {
        hullPct = double.IsFinite(hullPct) ? Math.Clamp(hullPct, 0.0, 100.0) : 0.0;
        fuelPct = double.IsFinite(fuelPct) ? Math.Clamp(fuelPct, 0.0, 100.0) : 0.0;
        cargoPct = double.IsFinite(cargoPct) ? Math.Clamp(cargoPct, 0.0, 100.0) : 0.0;
        _hasState = true;
        _lastHullPct = hullPct;
        _lastShieldsUp = shieldsUp;
        _lastFuelPct = fuelPct;
        _lastCargoPct = cargoPct;
        _lastModeTag = modeTag;
        _lastFuelLabel = fuelLabel;
        _lastCargoLabel = cargoLabel;
        _lastLabels = labels;

        Color accent = AvionicsBrushHelper.ResolveColor(this, "HudAccentBrush", Color.FromRgb(255, 113, 0));
        Color secondary = AvionicsBrushHelper.ResolveColor(this, "HudSecondaryBrush", Color.FromRgb(0, 212, 255));
        Color ok = AvionicsBrushHelper.ResolveColor(this, "HudOkBrush", Color.FromRgb(0, 230, 118));
        Color danger = AvionicsBrushHelper.ResolveColor(this, "HudDangerBrush", Color.FromRgb(255, 46, 76));
        Color muted = AvionicsBrushHelper.ResolveColor(this, "HudMutedBrush", Color.FromRgb(138, 150, 168));
        Color text = AvionicsBrushHelper.ResolveColor(this, "HudTextBrush", Colors.White);
        string shdOn = labels is not null && labels.TryGetValue("gaugeShieldOn", out var sOn) ? sOn : "SHD ON";
        string fuelTitle = labels is not null && labels.TryGetValue("gaugeFuel", out var fLbl) ? fLbl : "FUEL";
        string cargoTitle = labels is not null && labels.TryGetValue("gaugeCargo", out var cLbl) ? cLbl : "CARGO";
        var key = new VitalsRenderKey(
            accent, secondary, ok, danger, muted, text,
            (int)Math.Round(hullPct * 10.0), shieldsUp,
            (int)Math.Round(fuelPct * 10.0), (int)Math.Round(cargoPct * 10.0),
            modeTag, fuelLabel, cargoLabel, shdOn, fuelTitle, cargoTitle);
        if (_hasRenderedKey && key == _lastKey)
            return;
        _hasRenderedKey = true;
        _lastKey = key;

        Children.Clear();

        // 1. Primary concentric Shield + Hull gauge (center at 60, 58)
        double cx1 = 60, cy = 58;
        Children.Add(AvionicsBrushHelper.BuildArcPath(cx1, cy, 46, 0, 359.5, AvionicsBrushHelper.AlphaBrush(muted, 42), 5));
        Children.Add(AvionicsBrushHelper.BuildArcPath(cx1, cy, 37, 0, 359.5, AvionicsBrushHelper.AlphaBrush(muted, 42), 6));

        var shieldBrush = shieldsUp ? AvionicsBrushHelper.AlphaBrush(secondary, 235) : AvionicsBrushHelper.AlphaBrush(danger, 140);
        var shieldArc = AvionicsBrushHelper.BuildArcPath(cx1, cy, 46, 210, 300, shieldBrush, shieldsUp ? 5 : 3);
        if (!shieldsUp)
            shieldArc.StrokeDashArray = AvionicsBrushHelper.Dash33;
        Children.Add(shieldArc);

        Color hullCol = hullPct <= 30 ? danger : (hullPct <= 65 ? accent : ok);
        if (hullPct > 0.5)
            Children.Add(AvionicsBrushHelper.BuildArcPath(cx1, cy, 37, 210, 300 * hullPct / 100.0, AvionicsBrushHelper.AlphaBrush(hullCol, 240), 6));

        // Tactical vector silhouette (Ship delta-wing / SRV / CMDR) as a subtle backdrop
        var silPath = new Path
        {
            Fill = AvionicsBrushHelper.AlphaBrush(accent, 52),
            Stroke = AvionicsBrushHelper.AlphaBrush(text, 72),
            StrokeThickness = 0.85,
            Data = modeTag switch
            {
                "SRV" => SrvSilhouette,
                "FOOT" => FootSilhouette,
                _ => ShipSilhouette
            }
        };
        Children.Add(silPath);

        int hullDisplay = hullPct > 0 && hullPct < 1 ? 1 : (int)Math.Floor(hullPct);
        AddCenteredLabel(cx1, 46, $"{hullDisplay}%", 13, FontWeights.Black, AvionicsBrushHelper.AlphaBrush(text, 255), withHalo: true);
        if (shieldsUp)
            AddCenteredLabel(cx1, 95, shdOn, 8.5, FontWeights.Bold, shieldBrush);

        // 2. Fuel radial gauge (center at 166, 58)
        double cx2 = 166;
        Children.Add(AvionicsBrushHelper.BuildArcPath(cx2, cy, 38, 210, 300, AvionicsBrushHelper.AlphaBrush(muted, 45), 6));
        Color fuelCol = fuelPct <= 15 ? danger : (fuelPct <= 35 ? accent : secondary);
        if (fuelPct > 0.5)
            Children.Add(AvionicsBrushHelper.BuildArcPath(cx2, cy, 38, 210, 300 * fuelPct / 100.0, AvionicsBrushHelper.AlphaBrush(fuelCol, 235), 6));

        // Thematic fuel droplet backdrop icon
        Children.Add(new Path
        {
            Fill = AvionicsBrushHelper.AlphaBrush(fuelCol, 48),
            Stroke = AvionicsBrushHelper.AlphaBrush(text, 68),
            StrokeThickness = 0.85,
            Data = FuelDropletGeometry
        });

        AddCenteredLabel(cx2, 46, $"{fuelPct:0}%", 13, FontWeights.Black, AvionicsBrushHelper.AlphaBrush(text, 255), withHalo: true);
        AddCenteredLabel(cx2, 66, fuelTitle, 8.5, FontWeights.Bold, AvionicsBrushHelper.AlphaBrush(muted, 240), withHalo: true);
        AddCenteredLabel(cx2, 95, fuelLabel, 8.5, FontWeights.SemiBold, AvionicsBrushHelper.AlphaBrush(fuelCol, 230));

        // 3. Cargo radial gauge (center at 262, 58)
        double cx3 = 262;
        Children.Add(AvionicsBrushHelper.BuildArcPath(cx3, cy, 38, 210, 300, AvionicsBrushHelper.AlphaBrush(muted, 45), 6));
        Color cargoCol = cargoPct >= 95 ? accent : ok;
        if (cargoPct > 0.5)
            Children.Add(AvionicsBrushHelper.BuildArcPath(cx3, cy, 38, 210, 300 * cargoPct / 100.0, AvionicsBrushHelper.AlphaBrush(cargoCol, 225), 6));

        // Thematic isometric cargo canister/crate backdrop icon
        Children.Add(new Path
        {
            Fill = AvionicsBrushHelper.AlphaBrush(cargoCol, 48),
            Stroke = AvionicsBrushHelper.AlphaBrush(text, 68),
            StrokeThickness = 0.85,
            Data = CargoCanisterGeometry
        });

        AddCenteredLabel(cx3, 46, $"{cargoPct:0}%", 13, FontWeights.Black, AvionicsBrushHelper.AlphaBrush(text, 255), withHalo: true);
        AddCenteredLabel(cx3, 66, cargoTitle, 8.5, FontWeights.Bold, AvionicsBrushHelper.AlphaBrush(muted, 240), withHalo: true);
        AddCenteredLabel(cx3, 95, cargoLabel, 8.5, FontWeights.SemiBold, AvionicsBrushHelper.AlphaBrush(muted, 230));
    }

    private void AddCenteredLabel(double cx, double top, string text, double fontSize, FontWeight weight, Brush fg, bool withHalo = false)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            FontWeight = weight,
            Foreground = fg,
            FontFamily = AvionicsBrushHelper.MonoFont,
            TextAlignment = TextAlignment.Center,
            Width = 88,
            Effect = withHalo ? TextContrastHalo : null
        };
        SetLeft(tb, cx - 44);
        SetTop(tb, top);
        Children.Add(tb);
    }
}

/// <summary>
/// Compact 44x44 circular vitals mini-gauge for the application header bar (Hull+Shield or Fuel),
/// matching the visual style of <see cref="ShipVitalsGaugeControl"/>.
/// </summary>
public sealed class HeaderMiniGaugeControl : Canvas
{
    public static readonly DependencyProperty ModuleProperty = DependencyProperty.Register(
        nameof(Module),
        typeof(HeaderModule),
        typeof(HeaderMiniGaugeControl),
        new PropertyMetadata(null, OnModuleChanged));

    private static readonly DropShadowEffect MiniTextHalo = CreateMiniTextHalo();
    private static readonly Geometry MiniShipGeo = AvionicsBrushHelper.FreezeGeometry("M 22,13 L 30,27 L 24.5,25.5 L 22,28 L 19.5,25.5 L 14,27 Z");
    private static readonly Geometry MiniSrvGeo = AvionicsBrushHelper.FreezeGeometry("M 15,25 L 18,18 L 26,18 L 29,25 Z M 14,26 L 17,26 L 17,28 L 14,28 Z M 27,26 L 30,26 L 30,28 L 27,28 Z");
    private static readonly Geometry MiniFootGeo = AvionicsBrushHelper.FreezeGeometry("M 22,15 A 3,3 0 1 1 21.9,15 Z M 17,28 C 17,22 27,22 27,28 Z");
    private static readonly Geometry MiniFuelGeo = AvionicsBrushHelper.FreezeGeometry("M 22,12 C 22,12 29,19.5 29,23.5 A 7,7 0 1 1 15,23.5 C 15,19.5 22,12 22,12 Z");
    private static readonly Geometry MiniCargoGeo = AvionicsBrushHelper.FreezeGeometry("M 22,13 L 29.5,17 L 29.5,26 L 22,30 L 14.5,26 L 14.5,17 Z M 14.5,17 L 22,21.5 L 29.5,17 M 22,21.5 L 22,30");
    private readonly record struct MiniGaugeRenderKey(
        Color Accent, Color Secondary, Color Ok, Color Danger, Color Muted, Color Text,
        string GaugeKind, int PctTenths, bool SecondaryActive, string? ModeTag);
    private bool _hasRenderedKey;
    private MiniGaugeRenderKey _lastKey;

    private static DropShadowEffect CreateMiniTextHalo()
    {
        var effect = new DropShadowEffect
        {
            Color = Color.FromRgb(4, 8, 14),
            BlurRadius = 4,
            ShadowDepth = 0,
            Opacity = 0.98
        };
        effect.Freeze();
        return effect;
    }

    public HeaderModule? Module
    {
        get => (HeaderModule?)GetValue(ModuleProperty);
        set => SetValue(ModuleProperty, value);
    }

    public HeaderMiniGaugeControl()
    {
        Width = 44;
        Height = 44;
        ClipToBounds = false;
        AvionicsBrushHelper.RegisterThemeHooks(this, () => Redraw(force: false));
        Loaded += (_, _) => Redraw(force: true);
    }

    private static void OnModuleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is HeaderMiniGaugeControl gauge)
            gauge.Redraw(force: false);
    }

    private void Redraw(bool force)
    {
        var module = Module;
        if (module is null || string.IsNullOrEmpty(module.GaugeKind))
        {
            Children.Clear();
            _hasRenderedKey = false;
            return;
        }

        Color accent = AvionicsBrushHelper.ResolveColor(this, "HudAccentBrush", Color.FromRgb(255, 113, 0));
        Color secondary = AvionicsBrushHelper.ResolveColor(this, "HudSecondaryBrush", Color.FromRgb(0, 212, 255));
        Color ok = AvionicsBrushHelper.ResolveColor(this, "HudOkBrush", Color.FromRgb(0, 230, 118));
        Color danger = AvionicsBrushHelper.ResolveColor(this, "HudDangerBrush", Color.FromRgb(255, 46, 76));
        Color muted = AvionicsBrushHelper.ResolveColor(this, "HudMutedBrush", Color.FromRgb(138, 150, 168));
        Color text = AvionicsBrushHelper.ResolveColor(this, "HudTextBrush", Colors.White);
        double rawPct = double.IsFinite(module.Percent) ? module.Percent : 0.0;
        var key = new MiniGaugeRenderKey(
            accent, secondary, ok, danger, muted, text,
            module.GaugeKind, (int)Math.Round(rawPct * 10.0), module.SecondaryActive, module.ModeTag);
        if (!force && _hasRenderedKey && key == _lastKey)
            return;
        _hasRenderedKey = true;
        _lastKey = key;

        Children.Clear();

        const double cx = 22, cy = 22;
        double pct = Math.Clamp(rawPct, 0, 100);

        if (string.Equals(module.GaugeKind, "pips", StringComparison.Ordinal))
        {
            Width = 62;
            Height = 44;
            double[] pips = [0, 0, 0];
            string[] pipLabels = ["SYS", "ENG", "WEP"];
            if (!string.IsNullOrEmpty(module.ModeTag))
            {
                string[] parts = module.ModeTag.Split('|');
                for (int i = 0; i < Math.Min(3, parts.Length); i++)
                {
                    if (double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
                        pips[i] = Math.Clamp(val, 0, 4);
                }
                for (int i = 0; i < 3 && i + 3 < parts.Length; i++)
                {
                    if (!string.IsNullOrWhiteSpace(parts[i + 3]))
                        pipLabels[i] = parts[i + 3];
                }
            }

            (string Label, double Value, Color Col)[] cols =
            [
                (pipLabels[0], pips[0], secondary),
                (pipLabels[1], pips[1], ok),
                (pipLabels[2], pips[2], accent)
            ];

            for (int c = 0; c < 3; c++)
            {
                double colX = 4 + c * 20;
                for (int slot = 0; slot < 4; slot++)
                {
                    // Stack 4 pip blocks from bottom (slot 0) to top (slot 3), matching Elite Dangerous
                    double fillRatio = Math.Clamp(cols[c].Value - slot, 0, 1);
                    double sy = 25.5 - slot * 7.5;
                    var trackRect = new Rectangle
                    {
                        Width = 14,
                        Height = 5.5,
                        RadiusX = 1.2,
                        RadiusY = 1.2,
                        Fill = AvionicsBrushHelper.AlphaBrush(muted, 38),
                        Stroke = AvionicsBrushHelper.AlphaBrush(muted, 70),
                        StrokeThickness = 0.6
                    };
                    SetLeft(trackRect, colX);
                    SetTop(trackRect, sy);
                    Children.Add(trackRect);

                    if (fillRatio > 0.05)
                    {
                        double fillH = 5.5 * fillRatio;
                        var fillRect = new Rectangle
                        {
                            Width = 14,
                            Height = fillH,
                            RadiusX = 1.2,
                            RadiusY = 1.2,
                            Fill = AvionicsBrushHelper.AlphaBrush(cols[c].Col, 235)
                        };
                        SetLeft(fillRect, colX);
                        SetTop(fillRect, sy + (5.5 - fillH));
                        Children.Add(fillRect);
                    }
                }

                var lbl = new TextBlock
                {
                    Text = cols[c].Label,
                    FontSize = 7.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = AvionicsBrushHelper.AlphaBrush(muted, 235),
                    FontFamily = AvionicsBrushHelper.MonoFont,
                    TextAlignment = TextAlignment.Center,
                    Width = 18
                };
                SetLeft(lbl, colX - 2);
                SetTop(lbl, 33);
                Children.Add(lbl);
            }
            return;
        }

        Width = 44;
        Height = 44;

        if (string.Equals(module.GaugeKind, "hullShield", StringComparison.Ordinal))
        {
            Children.Add(AvionicsBrushHelper.BuildArcPath(cx, cy, 19.5, 0, 359.5, AvionicsBrushHelper.AlphaBrush(muted, 42), 2.5));
            Children.Add(AvionicsBrushHelper.BuildArcPath(cx, cy, 15.2, 0, 359.5, AvionicsBrushHelper.AlphaBrush(muted, 42), 3.0));

            bool shieldsUp = module.SecondaryActive;
            var shieldBrush = shieldsUp ? AvionicsBrushHelper.AlphaBrush(secondary, 235) : AvionicsBrushHelper.AlphaBrush(danger, 145);
            var shieldArc = AvionicsBrushHelper.BuildArcPath(cx, cy, 19.5, 210, 300, shieldBrush, shieldsUp ? 2.5 : 1.8);
            if (!shieldsUp)
                shieldArc.StrokeDashArray = AvionicsBrushHelper.Dash22;
            Children.Add(shieldArc);

            Color hullCol = pct <= 30 ? danger : (pct <= 65 ? accent : ok);
            if (pct > 0.5)
                Children.Add(AvionicsBrushHelper.BuildArcPath(cx, cy, 15.2, 210, 300 * pct / 100.0, AvionicsBrushHelper.AlphaBrush(hullCol, 240), 3.0));

            Children.Add(new Path
            {
                Fill = AvionicsBrushHelper.AlphaBrush(accent, 52),
                Stroke = AvionicsBrushHelper.AlphaBrush(text, 72),
                StrokeThickness = 0.65,
                Data = module.ModeTag switch
                {
                    "SRV" => MiniSrvGeo,
                    "FOOT" => MiniFootGeo,
                    _ => MiniShipGeo
                }
            });
        }
        else if (string.Equals(module.GaugeKind, "fuel", StringComparison.Ordinal))
        {
            Children.Add(AvionicsBrushHelper.BuildArcPath(cx, cy, 17.5, 210, 300, AvionicsBrushHelper.AlphaBrush(muted, 45), 3.2));
            Color fuelCol = pct <= 15 ? danger : (pct <= 35 ? accent : secondary);
            if (pct > 0.5)
                Children.Add(AvionicsBrushHelper.BuildArcPath(cx, cy, 17.5, 210, 300 * pct / 100.0, AvionicsBrushHelper.AlphaBrush(fuelCol, 235), 3.2));

            Children.Add(new Path
            {
                Fill = AvionicsBrushHelper.AlphaBrush(fuelCol, 48),
                Stroke = AvionicsBrushHelper.AlphaBrush(text, 68),
                StrokeThickness = 0.65,
                Data = MiniFuelGeo
            });
        }
        else if (string.Equals(module.GaugeKind, "cargo", StringComparison.Ordinal))
        {
            Children.Add(AvionicsBrushHelper.BuildArcPath(cx, cy, 17.5, 210, 300, AvionicsBrushHelper.AlphaBrush(muted, 45), 3.2));
            Color cargoCol = pct >= 95 ? accent : ok;
            if (pct > 0.5)
                Children.Add(AvionicsBrushHelper.BuildArcPath(cx, cy, 17.5, 210, 300 * pct / 100.0, AvionicsBrushHelper.AlphaBrush(cargoCol, 225), 3.2));

            Children.Add(new Path
            {
                Fill = AvionicsBrushHelper.AlphaBrush(cargoCol, 48),
                Stroke = AvionicsBrushHelper.AlphaBrush(text, 68),
                StrokeThickness = 0.65,
                Data = MiniCargoGeo
            });
        }

        string pctLabel = string.Equals(module.GaugeKind, "hullShield", StringComparison.Ordinal)
            ? $"{(pct > 0 && pct < 1 ? 1 : (int)Math.Floor(pct))}%"
            : $"{pct:0}%";
        var pctText = new TextBlock
        {
            Text = pctLabel,
            FontSize = 9.5,
            FontWeight = FontWeights.Black,
            Foreground = AvionicsBrushHelper.AlphaBrush(text, 255),
            FontFamily = AvionicsBrushHelper.MonoFont,
            TextAlignment = TextAlignment.Center,
            Width = 44,
            Effect = MiniTextHalo
        };
        SetLeft(pctText, 0);
        SetTop(pctText, 16);
        Children.Add(pctText);
    }
}

/// <summary>
/// Real-avionics Master Caution / Annunciator illuminated tile matrix driven by Status.json flags.
/// </summary>
public sealed class AnnunciatorPanelControl : System.Windows.Controls.Primitives.UniformGrid
{
    private uint _lastFlags = uint.MaxValue;
    private string _lastLangKey = "";
    private bool _initialized;
    private ShipState? _lastState;
    private IReadOnlyDictionary<string, string>? _lastLabels;

    public AnnunciatorPanelControl()
    {
        Columns = 5;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        AvionicsBrushHelper.RegisterThemeHooks(this, () =>
        {
            if (_lastState is not null)
                Update(_lastState, _lastLabels, _lastLangKey);
        });
    }

    private Color _lastAccent;
    private Color _lastOk;
    private Color _lastDanger;
    private Color _lastMuted;
    private Color _lastText;

    public void Update(ShipState s, IReadOnlyDictionary<string, string>? labels = null, string langKey = "")
    {
        _lastState = s;
        _lastLabels = labels;
        Color accent = AvionicsBrushHelper.ResolveColor(this, "HudAccentBrush", Color.FromRgb(255, 113, 0));
        Color ok = AvionicsBrushHelper.ResolveColor(this, "HudOkBrush", Color.FromRgb(0, 230, 118));
        Color danger = AvionicsBrushHelper.ResolveColor(this, "HudDangerBrush", Color.FromRgb(255, 46, 76));
        Color muted = AvionicsBrushHelper.ResolveColor(this, "HudMutedBrush", Color.FromRgb(138, 150, 168));
        Color text = AvionicsBrushHelper.ResolveColor(this, "HudTextBrush", Colors.White);
        if (_initialized && s.RawFlags == _lastFlags && accent == _lastAccent && ok == _lastOk &&
            danger == _lastDanger && muted == _lastMuted && text == _lastText &&
            string.Equals(langKey, _lastLangKey, StringComparison.Ordinal))
        {
            return;
        }
        _initialized = true;
        _lastFlags = s.RawFlags;
        _lastAccent = accent;
        _lastOk = ok;
        _lastDanger = danger;
        _lastMuted = muted;
        _lastText = text;
        _lastLangKey = langKey;

        string T(string key, string fb) => labels is not null && labels.TryGetValue(key, out var v) ? v : fb;

        Children.Clear();

        var tiles = new (string Label, bool Active, Color ActiveColor)[]
        {
            (T("annGear", "GEAR"), s.LandingGearDown, ok),
            (T("annCargo", "CARGO"), s.CargoScoopDeployed, accent),
            (T("annHardpoints", "HARDPTS"), s.HardpointsDeployed, danger),
            (T("annSilent", "SILENT"), s.SilentRunning, danger),
            (T("annFaOff", "FA-OFF"), s.FlightAssistOff, accent),
            (T("annNight", "NIGHT"), s.NightVision, ok),
            (T("annLights", "LIGHTS"), s.LightsOn, ok),
            (T("annScoop", "SCOOP"), s.ScoopingFuel, ok),
            (T("annMassLock", "MASS LCK"), s.FsdMassLocked, accent),
            (T("annOverheat", "OVERHEAT"), s.OverHeating, danger)
        };

        foreach (var (label, active, col) in tiles)
        {
            var tile = new Border
            {
                Height = 28,
                Margin = new Thickness(2.5),
                CornerRadius = new CornerRadius(3),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Background = active ? AvionicsBrushHelper.AlphaBrush(col, 62) : AvionicsBrushHelper.AlphaBrush(muted, 16),
                BorderBrush = active ? AvionicsBrushHelper.AlphaBrush(col, 220) : AvionicsBrushHelper.AlphaBrush(muted, 55),
                Child = new TextBlock
                {
                    Text = label,
                    FontFamily = AvionicsBrushHelper.MonoFont,
                    FontSize = 9.5,
                    FontWeight = active ? FontWeights.Black : FontWeights.SemiBold,
                    Foreground = active ? AvionicsBrushHelper.AlphaBrush(text, 255) : AvionicsBrushHelper.AlphaBrush(muted, 150),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Children.Add(tile);
        }
    }
}

/// <summary>
/// Circular Horizontal Situation Indicator (HSI) compass rose for planetary surface navigation.
/// </summary>
public sealed class SurfaceHsiCompassControl : Canvas
{
    private readonly record struct HsiRenderKey(
        Color Accent, Color Secondary, Color Ok, Color Muted, Color Text, Color Bg,
        int? DisplayHdg, int? DisplayBrg, string DistanceText, string CN, string CE, string CS, string CW);
    private bool _hasRenderedKey;
    private HsiRenderKey _lastKey;
    private bool _hasState;
    private double? _lastHeadingDeg;
    private double? _lastTargetBearingDeg;
    private string _lastDistanceText = "";
    private IReadOnlyDictionary<string, string>? _lastLabels;

    private static readonly PointCollection FrozenLubberPoints = CreateFrozenLubberPoints();

    private static PointCollection CreateFrozenLubberPoints()
    {
        const double cx = 74, cy = 74, r = 62;
        var pts = new PointCollection { new(cx, cy - r - 3), new(cx - 5, cy - r + 5), new(cx + 5, cy - r + 5) };
        pts.Freeze();
        return pts;
    }

    public SurfaceHsiCompassControl()
    {
        Width = 148;
        Height = 148;
        ClipToBounds = true;
        AvionicsBrushHelper.RegisterThemeHooks(this, () =>
        {
            if (_hasState)
                Update(_lastHeadingDeg, _lastTargetBearingDeg, _lastDistanceText, _lastLabels);
        });
    }

    public void Update(double? headingDeg, double? targetBearingDeg, string distanceText, IReadOnlyDictionary<string, string>? labels = null)
    {
        _hasState = true;
        _lastHeadingDeg = headingDeg;
        _lastTargetBearingDeg = targetBearingDeg;
        _lastDistanceText = distanceText;
        _lastLabels = labels;
        double? normHeading = headingDeg is double h && double.IsFinite(h) ? ((h % 360.0) + 360.0) % 360.0 : null;
        double? normBearing = targetBearingDeg is double b && double.IsFinite(b) ? ((b % 360.0) + 360.0) % 360.0 : null;
        int? displayHdg = normHeading is double nh ? ((int)Math.Round(nh)) % 360 : null;
        int? displayBrg = normBearing is double nb ? ((int)Math.Round(nb)) % 360 : null;

        Color accent = AvionicsBrushHelper.ResolveColor(this, "HudAccentBrush", Color.FromRgb(255, 113, 0));
        Color secondary = AvionicsBrushHelper.ResolveColor(this, "HudSecondaryBrush", Color.FromRgb(0, 212, 255));
        Color ok = AvionicsBrushHelper.ResolveColor(this, "HudOkBrush", Color.FromRgb(0, 230, 118));
        Color muted = AvionicsBrushHelper.ResolveColor(this, "HudMutedBrush", Color.FromRgb(138, 150, 168));
        Color text = AvionicsBrushHelper.ResolveColor(this, "HudTextBrush", Colors.White);
        Color bg = AvionicsBrushHelper.ResolveColor(this, "HudBgBrush", Color.FromRgb(7, 10, 15));
        string cN = labels is not null && labels.TryGetValue("compassNorth", out var vN) ? vN : "N";
        string cE = labels is not null && labels.TryGetValue("compassEast", out var vE) ? vE : "E";
        string cS = labels is not null && labels.TryGetValue("compassSouth", out var vS) ? vS : "S";
        string cW = labels is not null && labels.TryGetValue("compassWest", out var vW) ? vW : "W";
        var key = new HsiRenderKey(accent, secondary, ok, muted, text, bg, displayHdg, displayBrg, distanceText, cN, cE, cS, cW);
        if (_hasRenderedKey && key == _lastKey)
            return;
        _hasRenderedKey = true;
        _lastKey = key;

        Children.Clear();

        double cx = 74, cy = 74, r = 62;
        var ring = new Ellipse
        {
            Width = r * 2,
            Height = r * 2,
            Stroke = AvionicsBrushHelper.AlphaBrush(accent, 140),
            StrokeThickness = 1.4,
            Fill = AvionicsBrushHelper.AlphaBrush(bg, 255)
        };
        SetLeft(ring, cx - r);
        SetTop(ring, cy - r);
        Children.Add(ring);

        double hdg = normHeading ?? 0;
        for (int deg = 0; deg < 360; deg += 30)
        {
            double relRad = (deg - hdg - 90) * Math.PI / 180.0;
            bool major = deg % 90 == 0;
            double r1 = r - (major ? 10 : 6);
            Children.Add(new Line
            {
                X1 = cx + r1 * Math.Cos(relRad),
                Y1 = cy + r1 * Math.Sin(relRad),
                X2 = cx + r * Math.Cos(relRad),
                Y2 = cy + r * Math.Sin(relRad),
                Stroke = AvionicsBrushHelper.AlphaBrush(major ? accent : muted, major ? (byte)220 : (byte)130),
                StrokeThickness = major ? 1.6 : 1.0
            });
            if (major)
            {
                string card = deg switch { 0 => cN, 90 => cE, 180 => cS, _ => cW };
                var lbl = new TextBlock
                {
                    Text = card,
                    FontFamily = AvionicsBrushHelper.MonoFont,
                    FontSize = 10,
                    FontWeight = FontWeights.Bold,
                    Foreground = AvionicsBrushHelper.AlphaBrush(deg == 0 ? accent : text, 230),
                    Width = 14,
                    TextAlignment = TextAlignment.Center
                };
                SetLeft(lbl, cx + (r - 19) * Math.Cos(relRad) - 7);
                SetTop(lbl, cy + (r - 19) * Math.Sin(relRad) - 7);
                Children.Add(lbl);
            }
        }

        // Fixed top lubber triangle (ship nose)
        Children.Add(new Polygon
        {
            Points = FrozenLubberPoints,
            Fill = AvionicsBrushHelper.AlphaBrush(secondary, 255)
        });

        // Target bearing arrow needle
        if (normBearing.HasValue)
        {
            double brgRad = (normBearing.Value - hdg - 90) * Math.PI / 180.0;
            double tipX = cx + (r - 14) * Math.Cos(brgRad);
            double tipY = cy + (r - 14) * Math.Sin(brgRad);
            Children.Add(new Line
            {
                X1 = cx,
                Y1 = cy,
                X2 = tipX,
                Y2 = tipY,
                Stroke = AvionicsBrushHelper.AlphaBrush(ok, 240),
                StrokeThickness = 2.2
            });
            var dot = new Ellipse { Width = 7, Height = 7, Fill = AvionicsBrushHelper.AlphaBrush(ok, 255) };
            SetLeft(dot, tipX - 3.5);
            SetTop(dot, tipY - 3.5);
            Children.Add(dot);
        }

        // Center readout
        var hdgTb = new TextBlock
        {
            Text = displayHdg.HasValue ? $"{displayHdg.Value:000}°" : "---°",
            FontFamily = AvionicsBrushHelper.MonoFont,
            FontSize = 12,
            FontWeight = FontWeights.Black,
            Foreground = AvionicsBrushHelper.AlphaBrush(text, 255),
            Width = 64,
            TextAlignment = TextAlignment.Center
        };
        SetLeft(hdgTb, cx - 32);
        SetTop(hdgTb, cy - 11);
        Children.Add(hdgTb);

        if (!string.IsNullOrWhiteSpace(distanceText))
        {
            var dTb = new TextBlock
            {
                Text = distanceText,
                FontFamily = AvionicsBrushHelper.MonoFont,
                FontSize = 9,
                FontWeight = FontWeights.SemiBold,
                Foreground = AvionicsBrushHelper.AlphaBrush(ok, 235),
                Width = 76,
                TextAlignment = TextAlignment.Center
            };
            SetLeft(dTb, cx - 38);
            SetTop(dTb, cy + 5);
            Children.Add(dTb);
        }
    }
}

/// <summary>
/// Horizontal spectral Flight Plan timeline for NavRoute.json jumps showing scoopable fuel stars and neutrons.
/// </summary>
public sealed class RouteFlightStripControl : Canvas
{
    private string _lastSig = "";
    private IReadOnlyList<RouteWaypoint>? _lastRoute;
    private IReadOnlyDictionary<string, string>? _lastLabels;

    public RouteFlightStripControl()
    {
        Height = 58;
        ClipToBounds = true;
        AvionicsBrushHelper.RegisterThemeHooks(this, () =>
        {
            if (_lastRoute is { Count: > 0 })
                Update(_lastRoute, _lastLabels);
        });
    }

    public void Update(IReadOnlyList<RouteWaypoint>? route, IReadOnlyDictionary<string, string>? labels = null)
    {
        _lastRoute = route;
        _lastLabels = labels;
        if (route is null || route.Count == 0)
        {
            _lastRoute = null;
            if (_lastSig != "")
            {
                _lastSig = "";
                Children.Clear();
            }
            Visibility = Visibility.Collapsed;
            return;
        }

        Color accent = AvionicsBrushHelper.ResolveColor(this, "HudAccentBrush", Color.FromRgb(255, 113, 0));
        Color ok = AvionicsBrushHelper.ResolveColor(this, "HudOkBrush", Color.FromRgb(0, 230, 118));
        Color danger = AvionicsBrushHelper.ResolveColor(this, "HudDangerBrush", Color.FromRgb(255, 46, 76));
        Color muted = AvionicsBrushHelper.ResolveColor(this, "HudMutedBrush", Color.FromRgb(138, 150, 168));
        Color text = AvionicsBrushHelper.ResolveColor(this, "HudTextBrush", Colors.White);
        string fuelTip = labels is not null && labels.TryGetValue("routeFuelStar", out var fTip) ? fTip : "Fuel star";
        string noFuelTip = labels is not null && labels.TryGetValue("routeNonScoopable", out var nfTip) ? nfTip : "Non-scoopable";
        Visibility = Visibility.Visible;
        int currentIdx = 0;
        for (int i = 0; i < route.Count; i++)
        {
            if (route[i].IsCurrentSystem)
            {
                currentIdx = i;
                break;
            }
        }
        int startIdx = route.Count <= 14 ? 0 : Math.Clamp(currentIdx - 2, 0, route.Count - 14);
        int sliceCount = Math.Min(14, route.Count - startIdx);

        var sigBuilder = new System.Text.StringBuilder(160);
        sigBuilder.Append(accent).Append('|').Append(ok).Append('|').Append(danger).Append('|')
                  .Append(muted).Append('|').Append(text).Append('|')
                  .Append(fuelTip).Append('|').Append(noFuelTip).Append('|')
                  .Append(startIdx).Append(':').Append(sliceCount);
        for (int i = 0; i < sliceCount; i++)
        {
            var r = route[startIdx + i];
            sigBuilder.Append('|').Append(r.Index).Append(':').Append(r.StarSystem).Append(':')
                      .Append(r.StarClass).Append(':').Append(r.IsCurrentSystem ? '1' : '0')
                      .Append(':').Append(r.IsFuelStar ? '1' : '0');
        }
        string sig = sigBuilder.ToString();
        if (string.Equals(sig, _lastSig, StringComparison.Ordinal))
            return;
        _lastSig = sig;

        Children.Clear();

        double stepX = 56;
        Width = Math.Max(320, sliceCount * stepX + 24);
        double cy = 24;

        for (int i = 0; i < sliceCount; i++)
        {
            var wp = route[startIdx + i];
            double cx = 24 + i * stepX;

            if (i > 0)
            {
                Children.Add(new Line
                {
                    X1 = cx - stepX + 10,
                    Y1 = cy,
                    X2 = cx - 10,
                    Y2 = cy,
                    Stroke = AvionicsBrushHelper.AlphaBrush(muted, 110),
                    StrokeThickness = 1.5
                });
            }

            Color starCol = wp.StarClass switch
            {
                "O" or "B" => Color.FromRgb(130, 195, 255),
                "A" => Color.FromRgb(225, 240, 255),
                "F" => Color.FromRgb(255, 246, 190),
                "G" => Color.FromRgb(255, 214, 92),
                "K" => Color.FromRgb(255, 154, 56),
                "M" => Color.FromRgb(255, 92, 64),
                "N" or "D" => Color.FromRgb(0, 229, 255),
                _ => Color.FromRgb(150, 95, 125)
            };

            if (wp.IsCurrentSystem)
            {
                var halo = new Ellipse
                {
                    Width = 26,
                    Height = 26,
                    Stroke = AvionicsBrushHelper.AlphaBrush(accent, 230),
                    StrokeThickness = 2
                };
                SetLeft(halo, cx - 13);
                SetTop(halo, cy - 13);
                Children.Add(halo);
            }

            var node = new Ellipse
            {
                Width = 18,
                Height = 18,
                Fill = AvionicsBrushHelper.AlphaBrush(starCol, 225),
                Stroke = AvionicsBrushHelper.AlphaBrush(wp.IsFuelStar ? ok : danger, 220),
                StrokeThickness = 1.5,
                ToolTip = $"#{wp.Index} {wp.StarSystem} ({wp.StarClass}) · {(wp.IsFuelStar ? fuelTip : noFuelTip)}"
            };
            SetLeft(node, cx - 9);
            SetTop(node, cy - 9);
            Children.Add(node);

            string shortStarClass = wp.StarClass switch
            {
                null or "" => "?",
                "Neutron" => "N",
                "BlackHole" => "BH",
                "SupermassiveBlackHole" => "BH",
                "WhiteDwarf" => "D",
                _ => wp.StarClass.Length > 3 ? wp.StarClass[..3] : wp.StarClass
            };
            var clsTb = new TextBlock
            {
                Text = shortStarClass,
                FontFamily = AvionicsBrushHelper.MonoFont,
                FontSize = shortStarClass.Length >= 3 ? 7.5 : 9,
                FontWeight = FontWeights.Black,
                Foreground = Brushes.Black,
                Width = 18,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsHitTestVisible = false
            };
            SetLeft(clsTb, cx - 9);
            SetTop(clsTb, shortStarClass.Length >= 3 ? cy - 5 : cy - 6);
            Children.Add(clsTb);

            var idxTb = new TextBlock
            {
                Text = wp.IsFuelStar ? $"#{wp.Index}⛽" : $"#{wp.Index}",
                FontFamily = AvionicsBrushHelper.MonoFont,
                FontSize = 8.5,
                Foreground = AvionicsBrushHelper.AlphaBrush(wp.IsFuelStar ? text : muted, 215),
                Width = 44,
                TextAlignment = TextAlignment.Center
            };
            SetLeft(idxTb, cx - 22);
            SetTop(idxTb, cy + 14);
            Children.Add(idxTb);
        }
    }
}

/// <summary>
/// Reusable theme-adaptive horizontal segmented proportional bar with compact legend
/// (used for BGS influence, Carrier space, Mining refined, Cargo hold, and Colonisation progress).
/// </summary>
public sealed class SegmentedBarControl : StackPanel
{
    private readonly record struct SegmentedBarThemeKey(
        Color Accent, Color Secondary, Color Ok, Color Danger, Color Muted, Color Text, Color Bg,
        long TotalHundredths, int ValidCount);

    private bool _hasRenderedKey;
    private SegmentedBarThemeKey _lastThemeKey;
    private readonly List<(string Label, long ValueHundredths, Color? CustomColor)> _lastRenderedSegments = new();
    private IReadOnlyList<(string Label, double Value, Color? CustomColor)>? _lastSegments;
    private double? _lastTotalOverride;

    public SegmentedBarControl()
    {
        AvionicsBrushHelper.RegisterThemeHooks(this, () =>
        {
            if (_lastSegments is { Count: > 0 })
                Update(_lastSegments, _lastTotalOverride);
        });
    }

    public void Update(IReadOnlyList<(string Label, double Value, Color? CustomColor)> segments, double? totalOverride = null)
    {
        _lastSegments = segments;
        _lastTotalOverride = totalOverride;
        if (segments is null || segments.Count == 0)
        {
            _lastSegments = null;
            if (Children.Count > 0)
                Children.Clear();
            Visibility = Visibility.Collapsed;
            _hasRenderedKey = false;
            _lastRenderedSegments.Clear();
            return;
        }

        double sum = 0;
        int validCount = 0;
        for (int i = 0; i < segments.Count; i++)
        {
            double val = segments[i].Value;
            if (double.IsFinite(val) && val > 0)
            {
                sum += val;
                validCount++;
            }
        }
        double total = totalOverride is double ov && double.IsFinite(ov) && ov > sum ? ov : sum;
        if (validCount == 0 || !double.IsFinite(total) || total <= 0)
        {
            _lastSegments = null;
            if (Children.Count > 0)
                Children.Clear();
            Visibility = Visibility.Collapsed;
            _hasRenderedKey = false;
            _lastRenderedSegments.Clear();
            return;
        }

        Color accent = AvionicsBrushHelper.ResolveColor(this, "HudAccentBrush", Color.FromRgb(255, 113, 0));
        Color secondary = AvionicsBrushHelper.ResolveColor(this, "HudSecondaryBrush", Color.FromRgb(0, 212, 255));
        Color ok = AvionicsBrushHelper.ResolveColor(this, "HudOkBrush", Color.FromRgb(0, 230, 118));
        Color danger = AvionicsBrushHelper.ResolveColor(this, "HudDangerBrush", Color.FromRgb(255, 46, 76));
        Color muted = AvionicsBrushHelper.ResolveColor(this, "HudMutedBrush", Color.FromRgb(138, 150, 168));
        Color text = AvionicsBrushHelper.ResolveColor(this, "HudTextBrush", Colors.White);
        Color bg = AvionicsBrushHelper.ResolveColor(this, "HudBgBrush", Color.FromRgb(8, 10, 14));
        var themeKey = new SegmentedBarThemeKey(
            accent, secondary, ok, danger, muted, text, bg,
            (long)Math.Round(total * 100.0), validCount);
        if (_hasRenderedKey && themeKey == _lastThemeKey && _lastRenderedSegments.Count == validCount)
        {
            int matchIdx = 0;
            bool allSame = true;
            for (int i = 0; i < segments.Count; i++)
            {
                var seg = segments[i];
                if (!double.IsFinite(seg.Value) || seg.Value <= 0)
                    continue;
                var prev = _lastRenderedSegments[matchIdx++];
                if (!string.Equals(prev.Label, seg.Label, StringComparison.Ordinal) ||
                    prev.ValueHundredths != (long)Math.Round(seg.Value * 100.0) ||
                    prev.CustomColor != seg.CustomColor)
                {
                    allSame = false;
                    break;
                }
            }
            if (allSame)
                return;
        }

        _hasRenderedKey = true;
        _lastThemeKey = themeKey;
        _lastRenderedSegments.Clear();
        for (int i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if (!double.IsFinite(seg.Value) || seg.Value <= 0)
                continue;
            _lastRenderedSegments.Add((seg.Label, (long)Math.Round(seg.Value * 100.0), seg.CustomColor));
        }
        Visibility = Visibility.Visible;
        Children.Clear();

        Color[] palette =
        {
            accent,
            secondary,
            ok,
            Color.FromRgb(255, 204, 0),
            Color.FromRgb(186, 104, 200),
            danger,
            muted
        };

        var barGrid = new Grid { Height = 12, Margin = new Thickness(0, 0, 0, 5) };
        var legend = new WrapPanel { Orientation = Orientation.Horizontal };
        var sepBrush = AvionicsBrushHelper.AlphaBrush(bg, 255);

        int idx = 0;
        for (int i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if (!double.IsFinite(seg.Value) || seg.Value <= 0)
                continue;
            Color col = seg.CustomColor ?? palette[idx % palette.Length];
            barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(seg.Value, GridUnitType.Star) });
            var rect = new Border
            {
                Background = AvionicsBrushHelper.AlphaBrush(col, 220),
                BorderBrush = sepBrush,
                BorderThickness = new Thickness(0, 0, 1, 0),
                ToolTip = $"{seg.Label}: {seg.Value:0.#} ({seg.Value / total * 100:0.#}%)"
            };
            Grid.SetColumn(rect, idx);
            barGrid.Children.Add(rect);

            if (idx < 6)
            {
                var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 10, 2) };
                item.Children.Add(new Border
                {
                    Width = 8,
                    Height = 8,
                    CornerRadius = new CornerRadius(2),
                    Background = AvionicsBrushHelper.AlphaBrush(col, 230),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 4, 0)
                });
                item.Children.Add(new TextBlock
                {
                    Text = $"{seg.Label} ({seg.Value / total * 100:0}%)",
                    FontSize = 10,
                    Foreground = AvionicsBrushHelper.AlphaBrush(text, 220),
                    FontFamily = AvionicsBrushHelper.MonoFont
                });
                legend.Children.Add(item);
            }
            idx++;
        }

        if (total > sum)
        {
            barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(total - sum, GridUnitType.Star) });
            var rem = new Border { Background = AvionicsBrushHelper.AlphaBrush(muted, 35) };
            Grid.SetColumn(rem, idx);
            barGrid.Children.Add(rem);
        }

        Children.Add(new Border
        {
            CornerRadius = new CornerRadius(3),
            ClipToBounds = true,
            BorderBrush = AvionicsBrushHelper.AlphaBrush(muted, 70),
            BorderThickness = new Thickness(1),
            Child = barGrid
        });
        Children.Add(legend);
    }
}

/// <summary>
/// Live animated multi-bar spectrum equalizer & on-air beacon for Cockpit Streaming Radio and COVAS AI.
/// Runs its DispatcherTimer only while active (0% CPU when idle/stopped).
/// </summary>
public sealed class AudioSpectrumVisualizerControl : Border
{
    private static readonly SolidColorBrush SpectrumDefaultBorderBrush = AvionicsBrushHelper.AlphaBrush(Color.FromRgb(255, 255, 255), 60);

    private const double MaxBarHeight = 32.0;
    private const double IdleScaleY = 4.0 / MaxBarHeight;
    private readonly record struct SpectrumStateKey(
        Color Accent, Color Secondary, Color Ok, Color Muted,
        bool Active, bool Ducked, string BeaconLabel, string Subtitle, int GainMilli);

    private readonly Canvas _canvas;
    private readonly TextBlock _beaconText;
    private readonly TextBlock _subText;
    private readonly Rectangle[] _bars;
    private readonly ScaleTransform[] _barTransforms;
    private readonly double[] _lastScaleY;
    private readonly Brush?[] _lastBarFills;
    private readonly double[] _phases;
    private readonly DispatcherTimer _timer;
    private readonly int _barCount;
    private bool _active;
    private bool _ducked;
    private double _gain = 0.75;
    private double _tick;
    private bool _hasStateKey;
    private SpectrumStateKey _lastStateKey;
    private string _lastBeaconLabel = "● STANDBY";
    private string _lastSubtitle = "No active stream";
    private string _standbyText = "● STANDBY";
    private string _noStreamText = "No active stream";
    private Color _cachedAccentCol;
    private Color _cachedSecondaryCol;
    private Color _cachedOkCol;
    private SolidColorBrush? _accentBarBrush;
    private SolidColorBrush? _secondaryBarBrush;
    private SolidColorBrush? _okBarBrush;

    /// <summary>
    /// Optional real-time spectrum band provider (24 values in 0..1 from NAudio FFT).
    /// When provided and non-null, bars render the live PCM spectrum instead of synthetic waves.
    /// </summary>
    public Func<float[]?>? LiveBandsProvider { get; set; }

    public AudioSpectrumVisualizerControl()
    {
        _barCount = 24;
        _bars = new Rectangle[_barCount];
        _barTransforms = new ScaleTransform[_barCount];
        _lastScaleY = new double[_barCount];
        _lastBarFills = new Brush?[_barCount];
        _phases = new double[_barCount];
        for (int i = 0; i < _barCount; i++)
            _phases[i] = i * 0.48;

        CornerRadius = new CornerRadius(4);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(10, 6, 10, 6);
        SetResourceReference(BackgroundProperty, "HudBgBrush");
        BorderBrush = SpectrumDefaultBorderBrush;

        var root = new DockPanel();
        var meta = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0), MinWidth = 110 };
        _beaconText = new TextBlock
        {
            Text = "● STANDBY",
            FontFamily = AvionicsBrushHelper.MonoFont,
            FontSize = 10.5,
            FontWeight = FontWeights.Black,
            Foreground = Brushes.Gray
        };
        _subText = new TextBlock
        {
            Text = "No active stream",
            FontSize = 10,
            Foreground = Brushes.Gray,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 170
        };
        meta.Children.Add(_beaconText);
        meta.Children.Add(_subText);
        DockPanel.SetDock(meta, Dock.Left);
        root.Children.Add(meta);

        _canvas = new Canvas { Height = 34, MinWidth = _barCount * 7, ClipToBounds = true };
        for (int i = 0; i < _barCount; i++)
        {
            var st = new ScaleTransform(1.0, IdleScaleY);
            var bar = new Rectangle
            {
                Width = 4.5,
                Height = MaxBarHeight,
                RadiusX = 1.5,
                RadiusY = 1.5,
                Fill = Brushes.DimGray,
                RenderTransformOrigin = new Point(0.5, 1.0),
                RenderTransform = st
            };
            Canvas.SetLeft(bar, i * 7);
            Canvas.SetTop(bar, 2);
            _barTransforms[i] = st;
            _lastScaleY[i] = IdleScaleY;
            _lastBarFills[i] = Brushes.DimGray;
            _bars[i] = bar;
            _canvas.Children.Add(bar);
        }
        root.Children.Add(_canvas);
        Child = root;

        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(75) };
        _timer.Tick += (_, _) => StepAnimation();
        AvionicsBrushHelper.RegisterThemeHooks(this, () => ApplyVisualState(force: true));
        Loaded += (_, _) =>
        {
            if (IsVisible && _active && !_timer.IsEnabled)
                _timer.Start();
        };
        Unloaded += (_, _) => _timer.Stop();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && IsLoaded && _active)
            {
                if (!_timer.IsEnabled)
                    _timer.Start();
            }
            else
            {
                _timer.Stop();
            }
        };
    }

    public void SetLocalization(string standbyText, string noStreamText)
    {
        _standbyText = string.IsNullOrWhiteSpace(standbyText) ? "● STANDBY" : standbyText;
        _noStreamText = string.IsNullOrWhiteSpace(noStreamText) ? "No active stream" : noStreamText;
        if (!_active)
        {
            _lastBeaconLabel = _standbyText;
            _lastSubtitle = _noStreamText;
            ApplyVisualState(force: true);
        }
    }

    public void SetState(bool isActive, bool isDucked, string beaconLabel, string subtitle, double volume01 = 0.75)
    {
        _active = isActive;
        _ducked = isDucked;
        _gain = double.IsFinite(volume01) ? Math.Clamp(volume01, 0.15, 1.0) : 0.75;
        _lastBeaconLabel = beaconLabel;
        _lastSubtitle = subtitle;
        ApplyVisualState(force: false);
    }

    private void ApplyVisualState(bool force)
    {
        Color accent = AvionicsBrushHelper.ResolveColor(this, "HudAccentBrush", Color.FromRgb(255, 113, 0));
        Color secondary = AvionicsBrushHelper.ResolveColor(this, "HudSecondaryBrush", Color.FromRgb(0, 212, 255));
        Color ok = AvionicsBrushHelper.ResolveColor(this, "HudOkBrush", Color.FromRgb(0, 230, 118));
        Color muted = AvionicsBrushHelper.ResolveColor(this, "HudMutedBrush", Color.FromRgb(138, 150, 168));

        var stateKey = new SpectrumStateKey(
            accent, secondary, ok, muted,
            _active, _ducked, _lastBeaconLabel, _lastSubtitle,
            (int)Math.Round(_gain * 1000.0));
        if (!force && _hasStateKey && stateKey == _lastStateKey)
            return;
        _hasStateKey = true;
        _lastStateKey = stateKey;

        if (_accentBarBrush is null || accent != _cachedAccentCol)
        {
            _cachedAccentCol = accent;
            _accentBarBrush = AvionicsBrushHelper.AlphaBrush(accent, 230);
        }
        if (_secondaryBarBrush is null || secondary != _cachedSecondaryCol)
        {
            _cachedSecondaryCol = secondary;
            _secondaryBarBrush = AvionicsBrushHelper.AlphaBrush(secondary, 230);
        }
        if (_okBarBrush is null || ok != _cachedOkCol)
        {
            _cachedOkCol = ok;
            _okBarBrush = AvionicsBrushHelper.AlphaBrush(ok, 230);
        }

        _beaconText.Text = _lastBeaconLabel;
        _subText.Text = _lastSubtitle;

        Color activeCol = _ducked ? secondary : (_active ? ok : muted);
        _beaconText.Foreground = AvionicsBrushHelper.AlphaBrush(activeCol, 245);
        _subText.Foreground = AvionicsBrushHelper.AlphaBrush(muted, 220);
        BorderBrush = AvionicsBrushHelper.AlphaBrush(_active ? accent : muted, _active ? (byte)160 : (byte)55);

        if (_active)
        {
            if (IsLoaded && IsVisible && !_timer.IsEnabled)
                _timer.Start();
            if (IsVisible)
                StepAnimation();
        }
        else
        {
            _timer.Stop();
            var idleBrush = AvionicsBrushHelper.AlphaBrush(muted, 80);
            for (int i = 0; i < _barCount; i++)
            {
                if (Math.Abs(_lastScaleY[i] - IdleScaleY) >= 0.001)
                {
                    _barTransforms[i].ScaleY = IdleScaleY;
                    _lastScaleY[i] = IdleScaleY;
                }
                if (!ReferenceEquals(_lastBarFills[i], idleBrush))
                {
                    _bars[i].Fill = idleBrush;
                    _lastBarFills[i] = idleBrush;
                }
            }
        }
    }

    private void EnsureBarBrushes(out SolidColorBrush accentBrush, out SolidColorBrush secondaryBrush, out SolidColorBrush okBrush)
    {
        Color accent = AvionicsBrushHelper.ResolveColor(this, "HudAccentBrush", Color.FromRgb(255, 113, 0));
        Color secondary = AvionicsBrushHelper.ResolveColor(this, "HudSecondaryBrush", Color.FromRgb(0, 212, 255));
        Color ok = AvionicsBrushHelper.ResolveColor(this, "HudOkBrush", Color.FromRgb(0, 230, 118));

        if (_accentBarBrush is null || accent != _cachedAccentCol)
        {
            _cachedAccentCol = accent;
            _accentBarBrush = AvionicsBrushHelper.AlphaBrush(accent, 230);
        }
        if (_secondaryBarBrush is null || secondary != _cachedSecondaryCol)
        {
            _cachedSecondaryCol = secondary;
            _secondaryBarBrush = AvionicsBrushHelper.AlphaBrush(secondary, 230);
        }
        if (_okBarBrush is null || ok != _cachedOkCol)
        {
            _cachedOkCol = ok;
            _okBarBrush = AvionicsBrushHelper.AlphaBrush(ok, 230);
        }

        accentBrush = _accentBarBrush;
        secondaryBrush = _secondaryBarBrush;
        okBrush = _okBarBrush;
    }

    private void StepAnimation()
    {
        try
        {
            if (!IsVisible || !IsLoaded)
            {
                _timer.Stop();
                return;
            }

            _tick = (_tick + 0.34) % (20.0 * Math.PI);
            SolidColorBrush accentBrush;
            SolidColorBrush secondaryBrush;
            SolidColorBrush okBrush;
            if (_accentBarBrush is null || _secondaryBarBrush is null || _okBarBrush is null)
            {
                EnsureBarBrushes(out accentBrush, out secondaryBrush, out okBrush);
            }
            else
            {
                accentBrush = _accentBarBrush;
                secondaryBrush = _secondaryBarBrush;
                okBrush = _okBarBrush;
            }
            double duckScale = _ducked ? 0.38 : 1.0;
            float[]? liveBands = LiveBandsProvider?.Invoke();

            for (int i = 0; i < _barCount; i++)
            {
                double h;
                if (liveBands is not null && liveBands.Length > 0)
                {
                    float rawBand = liveBands[i * liveBands.Length / _barCount];
                    float bandVal = float.IsFinite(rawBand) ? Math.Clamp(rawBand, 0f, 1f) : 0f;
                    h = Math.Clamp(4 + 28 * bandVal, 4, MaxBarHeight);
                }
                else
                {
                    double env = 1.0 - Math.Abs((i - (_barCount - 1) / 2.0) / ((_barCount + 1) / 2.0)) * 0.45;
                    double wave = 0.5 + 0.32 * Math.Sin(_tick * 1.4 + _phases[i]) + 0.18 * Math.Cos(_tick * 2.7 - _phases[i] * 1.3);
                    h = Math.Clamp(4 + 28 * wave * env * _gain * duckScale, 4, MaxBarHeight);
                }
                double scaleY = h / MaxBarHeight;
                if (Math.Abs(scaleY - _lastScaleY[i]) >= 0.012)
                {
                    _barTransforms[i].ScaleY = scaleY;
                    _lastScaleY[i] = scaleY;
                }
                var targetFill = h > 23 ? accentBrush : (h > 14 ? secondaryBrush : okBrush);
                if (!ReferenceEquals(_lastBarFills[i], targetFill))
                {
                    _bars[i].Fill = targetFill;
                    _lastBarFills[i] = targetFill;
                }
            }
        }
        catch (Exception ex) when (!AppDiagnosticsLogger.IsCorruptedStateException(ex))
        {
            _timer.Stop();
            AppDiagnosticsLogger.Warn("Avionics.Spectrum", $"Spectrum animation tick failed: {ex.Message}");
        }
    }
}
