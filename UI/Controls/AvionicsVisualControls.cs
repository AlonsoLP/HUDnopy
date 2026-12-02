// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        UI/Controls/AvionicsVisualControls.cs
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
    public static Color ResolveColor(FrameworkElement el, string resourceKey, Color fallback)
    {
        if (el.TryFindResource(resourceKey) is SolidColorBrush scb)
            return scb.Color;
        return fallback;
    }

    public static SolidColorBrush AlphaBrush(Color c, byte alpha)
    {
        var b = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        b.Freeze();
        return b;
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
    private string _lastSig = "";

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
        hullPct = double.IsFinite(hullPct) ? hullPct : 0.0;
        fuelPct = double.IsFinite(fuelPct) ? fuelPct : 0.0;
        cargoPct = double.IsFinite(cargoPct) ? cargoPct : 0.0;

        Color accent = AvionicsBrushHelper.ResolveColor(this, "HudAccentBrush", Color.FromRgb(255, 113, 0));
        Color secondary = AvionicsBrushHelper.ResolveColor(this, "HudSecondaryBrush", Color.FromRgb(0, 212, 255));
        string shdOn = labels is not null && labels.TryGetValue("gaugeShieldOn", out var sOn) ? sOn : "SHD ON";
        string fuelTitle = labels is not null && labels.TryGetValue("gaugeFuel", out var fLbl) ? fLbl : "FUEL";
        string cargoTitle = labels is not null && labels.TryGetValue("gaugeCargo", out var cLbl) ? cLbl : "CARGO";
        string sig = $"{accent}|{secondary}|{hullPct:0.0}|{shieldsUp}|{fuelPct:0.0}|{cargoPct:0.0}|{modeTag}|{fuelLabel}|{cargoLabel}|{shdOn}|{fuelTitle}|{cargoTitle}";
        if (string.Equals(sig, _lastSig, StringComparison.Ordinal))
            return;
        _lastSig = sig;

        Children.Clear();
        Color ok = AvionicsBrushHelper.ResolveColor(this, "HudOkBrush", Color.FromRgb(0, 230, 118));
        Color danger = AvionicsBrushHelper.ResolveColor(this, "HudDangerBrush", Color.FromRgb(255, 46, 76));
        Color muted = AvionicsBrushHelper.ResolveColor(this, "HudMutedBrush", Color.FromRgb(138, 150, 168));
        Color text = AvionicsBrushHelper.ResolveColor(this, "HudTextBrush", Colors.White);

        // 1. Primary concentric Shield + Hull gauge (center at 60, 58)
        double cx1 = 60, cy = 58;
        Children.Add(AvionicsBrushHelper.BuildArcPath(cx1, cy, 46, 0, 359.5, AvionicsBrushHelper.AlphaBrush(muted, 42), 5));
        Children.Add(AvionicsBrushHelper.BuildArcPath(cx1, cy, 37, 0, 359.5, AvionicsBrushHelper.AlphaBrush(muted, 42), 6));

        var shieldBrush = shieldsUp ? AvionicsBrushHelper.AlphaBrush(secondary, 235) : AvionicsBrushHelper.AlphaBrush(danger, 140);
        var shieldArc = AvionicsBrushHelper.BuildArcPath(cx1, cy, 46, 210, 300, shieldBrush, shieldsUp ? 5 : 3);
        if (!shieldsUp)
            shieldArc.StrokeDashArray = new DoubleCollection { 3, 3 };
        Children.Add(shieldArc);

        Color hullCol = hullPct <= 30 ? danger : (hullPct <= 65 ? accent : ok);
        if (hullPct > 0.5)
            Children.Add(AvionicsBrushHelper.BuildArcPath(cx1, cy, 37, 210, 300 * Math.Clamp(hullPct, 0, 100) / 100.0, AvionicsBrushHelper.AlphaBrush(hullCol, 240), 6));

        // Tactical vector silhouette (Ship delta-wing / SRV / CMDR) as a subtle backdrop
        var silPath = new Path
        {
            Fill = AvionicsBrushHelper.AlphaBrush(accent, 52),
            Stroke = AvionicsBrushHelper.AlphaBrush(text, 72),
            StrokeThickness = 0.85,
            Data = Geometry.Parse(modeTag switch
            {
                "SRV" => "M 48,62 L 54,50 L 66,50 L 72,62 Z M 46,64 L 52,64 L 52,68 L 46,68 Z M 68,64 L 74,64 L 74,68 L 68,68 Z",
                "FOOT" => "M 60,44 A 6,6 0 1 1 59.9,44 Z M 51,68 C 51,57 69,57 69,68 Z",
                _ => "M 60,39 L 76,65 L 65,62 L 60,67 L 55,62 L 44,65 Z"
            })
        };
        Children.Add(silPath);

        AddCenteredLabel(cx1, 46, $"{hullPct:0}%", 13, FontWeights.Black, AvionicsBrushHelper.AlphaBrush(text, 255), withHalo: true);
        if (shieldsUp)
            AddCenteredLabel(cx1, 95, shdOn, 8.5, FontWeights.Bold, shieldBrush);

        // 2. Fuel radial gauge (center at 166, 58)
        double cx2 = 166;
        Children.Add(AvionicsBrushHelper.BuildArcPath(cx2, cy, 38, 210, 300, AvionicsBrushHelper.AlphaBrush(muted, 45), 6));
        Color fuelCol = fuelPct <= 15 ? danger : (fuelPct <= 35 ? accent : secondary);
        if (fuelPct > 0.5)
            Children.Add(AvionicsBrushHelper.BuildArcPath(cx2, cy, 38, 210, 300 * Math.Clamp(fuelPct, 0, 100) / 100.0, AvionicsBrushHelper.AlphaBrush(fuelCol, 235), 6));

        // Thematic fuel droplet backdrop icon
        Children.Add(new Path
        {
            Fill = AvionicsBrushHelper.AlphaBrush(fuelCol, 48),
            Stroke = AvionicsBrushHelper.AlphaBrush(text, 68),
            StrokeThickness = 0.85,
            Data = Geometry.Parse("M 166,37 C 166,37 179,52 179,60 A 13,13 0 1 1 153,60 C 153,52 166,37 166,37 Z")
        });

        AddCenteredLabel(cx2, 46, $"{fuelPct:0}%", 13, FontWeights.Black, AvionicsBrushHelper.AlphaBrush(text, 255), withHalo: true);
        AddCenteredLabel(cx2, 66, fuelTitle, 8.5, FontWeights.Bold, AvionicsBrushHelper.AlphaBrush(muted, 240), withHalo: true);
        AddCenteredLabel(cx2, 95, fuelLabel, 8.5, FontWeights.SemiBold, AvionicsBrushHelper.AlphaBrush(fuelCol, 230));

        // 3. Cargo radial gauge (center at 262, 58)
        double cx3 = 262;
        Children.Add(AvionicsBrushHelper.BuildArcPath(cx3, cy, 38, 210, 300, AvionicsBrushHelper.AlphaBrush(muted, 45), 6));
        Color cargoCol = cargoPct >= 95 ? accent : ok;
        if (cargoPct > 0.5)
            Children.Add(AvionicsBrushHelper.BuildArcPath(cx3, cy, 38, 210, 300 * Math.Clamp(cargoPct, 0, 100) / 100.0, AvionicsBrushHelper.AlphaBrush(cargoCol, 225), 6));

        // Thematic isometric cargo canister/crate backdrop icon
        Children.Add(new Path
        {
            Fill = AvionicsBrushHelper.AlphaBrush(cargoCol, 48),
            Stroke = AvionicsBrushHelper.AlphaBrush(text, 68),
            StrokeThickness = 0.85,
            Data = Geometry.Parse("M 262,40 L 276,48 L 276,64 L 262,72 L 248,64 L 248,48 Z M 248,48 L 262,56 L 276,48 M 262,56 L 262,72")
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
            FontFamily = new FontFamily("Consolas"),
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
    private string _lastSig = "";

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
            _lastSig = "";
            return;
        }

        Color accent = AvionicsBrushHelper.ResolveColor(this, "HudAccentBrush", Color.FromRgb(255, 113, 0));
        Color secondary = AvionicsBrushHelper.ResolveColor(this, "HudSecondaryBrush", Color.FromRgb(0, 212, 255));
        double rawPct = double.IsFinite(module.Percent) ? module.Percent : 0.0;
        string sig = $"{accent}|{secondary}|{module.GaugeKind}|{rawPct:0.0}|{module.SecondaryActive}|{module.ModeTag}";
        if (!force && string.Equals(sig, _lastSig, StringComparison.Ordinal))
            return;
        _lastSig = sig;

        Children.Clear();
        Color ok = AvionicsBrushHelper.ResolveColor(this, "HudOkBrush", Color.FromRgb(0, 230, 118));
        Color danger = AvionicsBrushHelper.ResolveColor(this, "HudDangerBrush", Color.FromRgb(255, 46, 76));
        Color muted = AvionicsBrushHelper.ResolveColor(this, "HudMutedBrush", Color.FromRgb(138, 150, 168));
        Color text = AvionicsBrushHelper.ResolveColor(this, "HudTextBrush", Colors.White);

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
                    FontFamily = new FontFamily("Consolas"),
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
                shieldArc.StrokeDashArray = new DoubleCollection { 2, 2 };
            Children.Add(shieldArc);

            Color hullCol = pct <= 30 ? danger : (pct <= 65 ? accent : ok);
            if (pct > 0.5)
                Children.Add(AvionicsBrushHelper.BuildArcPath(cx, cy, 15.2, 210, 300 * pct / 100.0, AvionicsBrushHelper.AlphaBrush(hullCol, 240), 3.0));

            Children.Add(new Path
            {
                Fill = AvionicsBrushHelper.AlphaBrush(accent, 52),
                Stroke = AvionicsBrushHelper.AlphaBrush(text, 72),
                StrokeThickness = 0.65,
                Data = Geometry.Parse(module.ModeTag switch
                {
                    "SRV" => "M 15,25 L 18,18 L 26,18 L 29,25 Z M 14,26 L 17,26 L 17,28 L 14,28 Z M 27,26 L 30,26 L 30,28 L 27,28 Z",
                    "FOOT" => "M 22,15 A 3,3 0 1 1 21.9,15 Z M 17,28 C 17,22 27,22 27,28 Z",
                    _ => "M 22,13 L 30,27 L 24.5,25.5 L 22,28 L 19.5,25.5 L 14,27 Z"
                })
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
                Data = Geometry.Parse("M 22,12 C 22,12 29,19.5 29,23.5 A 7,7 0 1 1 15,23.5 C 15,19.5 22,12 22,12 Z")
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
                Data = Geometry.Parse("M 22,13 L 29.5,17 L 29.5,26 L 22,30 L 14.5,26 L 14.5,17 Z M 14.5,17 L 22,21.5 L 29.5,17 M 22,21.5 L 22,30")
            });
        }

        var pctText = new TextBlock
        {
            Text = $"{pct:0}%",
            FontSize = 9.5,
            FontWeight = FontWeights.Black,
            Foreground = AvionicsBrushHelper.AlphaBrush(text, 255),
            FontFamily = new FontFamily("Consolas"),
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

    public AnnunciatorPanelControl()
    {
        Columns = 5;
        HorizontalAlignment = HorizontalAlignment.Stretch;
    }

    private Color _lastAccent;

    public void Update(ShipState s, IReadOnlyDictionary<string, string>? labels = null, string langKey = "")
    {
        Color accent = AvionicsBrushHelper.ResolveColor(this, "HudAccentBrush", Color.FromRgb(255, 113, 0));
        if (_initialized && s.RawFlags == _lastFlags && accent == _lastAccent && string.Equals(langKey, _lastLangKey, StringComparison.Ordinal))
            return;
        _initialized = true;
        _lastFlags = s.RawFlags;
        _lastAccent = accent;
        _lastLangKey = langKey;

        string T(string key, string fb) => labels is not null && labels.TryGetValue(key, out var v) ? v : fb;

        Children.Clear();
        Color ok = AvionicsBrushHelper.ResolveColor(this, "HudOkBrush", Color.FromRgb(0, 230, 118));
        Color danger = AvionicsBrushHelper.ResolveColor(this, "HudDangerBrush", Color.FromRgb(255, 46, 76));
        Color muted = AvionicsBrushHelper.ResolveColor(this, "HudMutedBrush", Color.FromRgb(138, 150, 168));
        Color text = AvionicsBrushHelper.ResolveColor(this, "HudTextBrush", Colors.White);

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
                    FontFamily = new FontFamily("Consolas"),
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
    private string _lastSig = "";

    public SurfaceHsiCompassControl()
    {
        Width = 148;
        Height = 148;
        ClipToBounds = true;
    }

    public void Update(double? headingDeg, double? targetBearingDeg, string distanceText, IReadOnlyDictionary<string, string>? labels = null)
    {
        headingDeg = headingDeg is double h && double.IsFinite(h) ? h : null;
        targetBearingDeg = targetBearingDeg is double b && double.IsFinite(b) ? b : null;

        Color accent = AvionicsBrushHelper.ResolveColor(this, "HudAccentBrush", Color.FromRgb(255, 113, 0));
        Color secondary = AvionicsBrushHelper.ResolveColor(this, "HudSecondaryBrush", Color.FromRgb(0, 212, 255));
        string cN = labels is not null && labels.TryGetValue("compassNorth", out var vN) ? vN : "N";
        string cE = labels is not null && labels.TryGetValue("compassEast", out var vE) ? vE : "E";
        string cS = labels is not null && labels.TryGetValue("compassSouth", out var vS) ? vS : "S";
        string cW = labels is not null && labels.TryGetValue("compassWest", out var vW) ? vW : "W";
        string sig = $"{accent}|{secondary}|{headingDeg:0}|{targetBearingDeg:0}|{distanceText}|{cN}{cE}{cS}{cW}";
        if (string.Equals(sig, _lastSig, StringComparison.Ordinal))
            return;
        _lastSig = sig;

        Children.Clear();
        Color ok = AvionicsBrushHelper.ResolveColor(this, "HudOkBrush", Color.FromRgb(0, 230, 118));
        Color muted = AvionicsBrushHelper.ResolveColor(this, "HudMutedBrush", Color.FromRgb(138, 150, 168));
        Color text = AvionicsBrushHelper.ResolveColor(this, "HudTextBrush", Colors.White);

        double cx = 74, cy = 74, r = 62;
        var ring = new Ellipse
        {
            Width = r * 2,
            Height = r * 2,
            Stroke = AvionicsBrushHelper.AlphaBrush(accent, 140),
            StrokeThickness = 1.4,
            Fill = AvionicsBrushHelper.AlphaBrush(Color.FromRgb(7, 10, 15), 255)
        };
        SetLeft(ring, cx - r);
        SetTop(ring, cy - r);
        Children.Add(ring);

        double hdg = headingDeg ?? 0;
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
                    FontFamily = new FontFamily("Consolas"),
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
            Points = new PointCollection { new(cx, cy - r - 3), new(cx - 5, cy - r + 5), new(cx + 5, cy - r + 5) },
            Fill = AvionicsBrushHelper.AlphaBrush(secondary, 255)
        });

        // Target bearing arrow needle
        if (targetBearingDeg.HasValue)
        {
            double brgRad = (targetBearingDeg.Value - hdg - 90) * Math.PI / 180.0;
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
            Text = headingDeg.HasValue ? $"{headingDeg.Value:000}°" : "---°",
            FontFamily = new FontFamily("Consolas"),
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
                FontFamily = new FontFamily("Consolas"),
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

    public RouteFlightStripControl()
    {
        Height = 58;
        ClipToBounds = true;
    }

    public void Update(IReadOnlyList<RouteWaypoint>? route, IReadOnlyDictionary<string, string>? labels = null)
    {
        if (route is null || route.Count == 0)
        {
            if (_lastSig != "")
            {
                _lastSig = "";
                Children.Clear();
            }
            Visibility = Visibility.Collapsed;
            return;
        }

        Color accent = AvionicsBrushHelper.ResolveColor(this, "HudAccentBrush", Color.FromRgb(255, 113, 0));
        string fuelTip = labels is not null && labels.TryGetValue("routeFuelStar", out var fTip) ? fTip : "Fuel star";
        string noFuelTip = labels is not null && labels.TryGetValue("routeNonScoopable", out var nfTip) ? nfTip : "Non-scoopable";
        Visibility = Visibility.Visible;
        var slice = route.Count > 14 ? route.Take(14).ToList() : route.ToList();
        string sig = $"{accent}|{fuelTip}|" + string.Join("|", slice.Select(static r => $"{r.Index}:{r.StarClass}:{r.IsCurrentSystem}"));
        if (string.Equals(sig, _lastSig, StringComparison.Ordinal))
            return;
        _lastSig = sig;

        Children.Clear();
        Color ok = AvionicsBrushHelper.ResolveColor(this, "HudOkBrush", Color.FromRgb(0, 230, 118));
        Color danger = AvionicsBrushHelper.ResolveColor(this, "HudDangerBrush", Color.FromRgb(255, 46, 76));
        Color muted = AvionicsBrushHelper.ResolveColor(this, "HudMutedBrush", Color.FromRgb(138, 150, 168));
        Color text = AvionicsBrushHelper.ResolveColor(this, "HudTextBrush", Colors.White);

        double stepX = 56;
        Width = Math.Max(320, slice.Count * stepX + 24);
        double cy = 24;

        for (int i = 0; i < slice.Count; i++)
        {
            var wp = slice[i];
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

            var clsTb = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(wp.StarClass) ? "?" : wp.StarClass,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 9,
                FontWeight = FontWeights.Black,
                Foreground = Brushes.Black,
                Width = 18,
                TextAlignment = TextAlignment.Center
            };
            SetLeft(clsTb, cx - 9);
            SetTop(clsTb, cy - 6);
            Children.Add(clsTb);

            var idxTb = new TextBlock
            {
                Text = wp.IsFuelStar ? $"#{wp.Index}⛽" : $"#{wp.Index}",
                FontFamily = new FontFamily("Consolas"),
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
    private string _lastSig = "";

    public void Update(IReadOnlyList<(string Label, double Value, Color? CustomColor)> segments, double? totalOverride = null)
    {
        if (segments is null || segments.Count == 0)
        {
            Visibility = Visibility.Collapsed;
            _lastSig = "";
            return;
        }

        var validSegments = segments.Where(static s => double.IsFinite(s.Value) && s.Value > 0).ToList();
        double sum = validSegments.Sum(static s => s.Value);
        double total = totalOverride is double ov && double.IsFinite(ov) && ov > sum ? ov : sum;
        if (!double.IsFinite(total) || total <= 0)
        {
            Visibility = Visibility.Collapsed;
            _lastSig = "";
            return;
        }

        Color accent = AvionicsBrushHelper.ResolveColor(this, "HudAccentBrush", Color.FromRgb(255, 113, 0));
        Color secondary = AvionicsBrushHelper.ResolveColor(this, "HudSecondaryBrush", Color.FromRgb(0, 212, 255));
        string sig = $"{accent}|{secondary}|{total:0.##}|" + string.Join("|", validSegments.Select(static s => $"{s.Label}:{s.Value:0.##}"));
        if (string.Equals(sig, _lastSig, StringComparison.Ordinal))
            return;
        _lastSig = sig;
        Visibility = Visibility.Visible;
        Children.Clear();

        Color ok = AvionicsBrushHelper.ResolveColor(this, "HudOkBrush", Color.FromRgb(0, 230, 118));
        Color danger = AvionicsBrushHelper.ResolveColor(this, "HudDangerBrush", Color.FromRgb(255, 46, 76));
        Color muted = AvionicsBrushHelper.ResolveColor(this, "HudMutedBrush", Color.FromRgb(138, 150, 168));
        Color text = AvionicsBrushHelper.ResolveColor(this, "HudTextBrush", Colors.White);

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

        int idx = 0;
        foreach (var seg in validSegments)
        {
            Color col = seg.CustomColor ?? palette[idx % palette.Length];
            barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(seg.Value, GridUnitType.Star) });
            var rect = new Border
            {
                Background = AvionicsBrushHelper.AlphaBrush(col, 220),
                BorderBrush = AvionicsBrushHelper.AlphaBrush(Color.FromRgb(8, 10, 14), 255),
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
                    FontFamily = new FontFamily("Consolas")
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
    private readonly Canvas _canvas;
    private readonly TextBlock _beaconText;
    private readonly TextBlock _subText;
    private readonly Rectangle[] _bars;
    private readonly double[] _phases;
    private readonly DispatcherTimer _timer;
    private readonly int _barCount;
    private bool _active;
    private bool _ducked;
    private double _gain = 0.75;
    private double _tick;

    /// <summary>
    /// Optional real-time spectrum band provider (24 values in 0..1 from NAudio FFT).
    /// When provided and non-null, bars render the live PCM spectrum instead of synthetic waves.
    /// </summary>
    public Func<float[]?>? LiveBandsProvider { get; set; }

    public AudioSpectrumVisualizerControl() : this(24) { }

    public AudioSpectrumVisualizerControl(int barCount)
    {
        _barCount = Math.Clamp(barCount, 12, 36);
        _bars = new Rectangle[_barCount];
        _phases = new double[_barCount];
        for (int i = 0; i < _barCount; i++)
            _phases[i] = i * 0.48;

        CornerRadius = new CornerRadius(4);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(10, 6, 10, 6);
        Background = new SolidColorBrush(Color.FromRgb(7, 10, 15));
        BorderBrush = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255));

        var root = new DockPanel();
        var meta = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0), MinWidth = 110 };
        _beaconText = new TextBlock
        {
            Text = "● STANDBY",
            FontFamily = new FontFamily("Consolas"),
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
            var bar = new Rectangle
            {
                Width = 4.5,
                Height = 4,
                RadiusX = 1.5,
                RadiusY = 1.5,
                Fill = Brushes.DimGray
            };
            Canvas.SetLeft(bar, i * 7);
            Canvas.SetTop(bar, 30);
            _bars[i] = bar;
            _canvas.Children.Add(bar);
        }
        root.Children.Add(_canvas);
        Child = root;

        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(75) };
        _timer.Tick += (_, _) => StepAnimation();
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

    public void SetState(bool isActive, bool isDucked, string beaconLabel, string subtitle, double volume01 = 0.75)
    {
        _active = isActive;
        _ducked = isDucked;
        _gain = double.IsFinite(volume01) ? Math.Clamp(volume01, 0.15, 1.0) : 0.75;
        _beaconText.Text = beaconLabel;
        _subText.Text = subtitle;

        Color accent = AvionicsBrushHelper.ResolveColor(this, "HudAccentBrush", Color.FromRgb(255, 113, 0));
        Color secondary = AvionicsBrushHelper.ResolveColor(this, "HudSecondaryBrush", Color.FromRgb(0, 212, 255));
        Color ok = AvionicsBrushHelper.ResolveColor(this, "HudOkBrush", Color.FromRgb(0, 230, 118));
        Color muted = AvionicsBrushHelper.ResolveColor(this, "HudMutedBrush", Color.FromRgb(138, 150, 168));

        Color activeCol = isDucked ? secondary : (isActive ? ok : muted);
        _beaconText.Foreground = AvionicsBrushHelper.AlphaBrush(activeCol, 245);
        _subText.Foreground = AvionicsBrushHelper.AlphaBrush(muted, 220);
        BorderBrush = AvionicsBrushHelper.AlphaBrush(isActive ? accent : muted, isActive ? (byte)160 : (byte)55);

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
                _bars[i].Height = 4;
                Canvas.SetTop(_bars[i], 30);
                _bars[i].Fill = idleBrush;
            }
        }
    }

    private void StepAnimation()
    {
        if (!IsVisible || !IsLoaded)
        {
            _timer.Stop();
            return;
        }

        _tick += 0.34;
        Color accent = AvionicsBrushHelper.ResolveColor(this, "HudAccentBrush", Color.FromRgb(255, 113, 0));
        Color secondary = AvionicsBrushHelper.ResolveColor(this, "HudSecondaryBrush", Color.FromRgb(0, 212, 255));
        Color ok = AvionicsBrushHelper.ResolveColor(this, "HudOkBrush", Color.FromRgb(0, 230, 118));
        var accentBrush = AvionicsBrushHelper.AlphaBrush(accent, 230);
        var secondaryBrush = AvionicsBrushHelper.AlphaBrush(secondary, 230);
        var okBrush = AvionicsBrushHelper.AlphaBrush(ok, 230);
        double duckScale = _ducked ? 0.38 : 1.0;
        float[]? liveBands = LiveBandsProvider?.Invoke();

        for (int i = 0; i < _barCount; i++)
        {
            double h;
            if (liveBands is not null && liveBands.Length > 0)
            {
                float rawBand = liveBands[i * liveBands.Length / _barCount];
                float bandVal = float.IsFinite(rawBand) ? Math.Clamp(rawBand, 0f, 1f) : 0f;
                h = Math.Clamp(4 + 28 * bandVal, 4, 32);
            }
            else
            {
                double env = 1.0 - Math.Abs((i - (_barCount - 1) / 2.0) / ((_barCount + 1) / 2.0)) * 0.45;
                double wave = 0.5 + 0.32 * Math.Sin(_tick * 1.4 + _phases[i]) + 0.18 * Math.Cos(_tick * 2.7 - _phases[i] * 1.3);
                h = Math.Clamp(4 + 28 * wave * env * _gain * duckScale, 4, 32);
            }
            _bars[i].Height = h;
            Canvas.SetTop(_bars[i], 34 - h);
            _bars[i].Fill = h > 23 ? accentBrush : (h > 14 ? secondaryBrush : okBrush);
        }
    }
}
