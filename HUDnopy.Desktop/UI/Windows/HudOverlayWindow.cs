// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        UI/HudOverlayWindow.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Transparent always-on-top Win32 click-through tactical HUD overlay
//              for Elite Dangerous Borderless Windowed mode.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using HUDnopy.Models;
using HUDnopy.Services;

namespace HUDnopy.UI;

/// <summary>
/// Frameless translucent tactical HUD strip rendered over Elite Dangerous (Borderless Windowed).
/// Supports Win32 WS_EX_TRANSPARENT click-through locking and unlockable drag repositioning.
/// </summary>
public sealed partial class HudOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExLayered = 0x00080000;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private unsafe struct MonitorVisibilitySearch
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int MinOverlapW;
        public int MinOverlapH;
        public bool Visible;
    }

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForSystem();

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EnumDisplayMonitors(
        IntPtr hdc,
        IntPtr lprcClip,
        delegate* unmanaged[Stdcall]<IntPtr, IntPtr, RECT*, IntPtr, int> lpfnEnum,
        IntPtr dwData);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static partial int GetWindowLong32(IntPtr hWnd, int nIndex);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static partial IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static partial int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static partial IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private static readonly System.Windows.Media.FontFamily MonoFont = new("Consolas");
    private static readonly SolidColorBrush OverlayBgBrush = CreateFrozenBrush(System.Windows.Media.Color.FromArgb(205, 10, 14, 20));
    private static readonly SolidColorBrush OverlayVrBgBrush = CreateFrozenBrush(System.Windows.Media.Color.FromArgb(240, 6, 9, 14));
    private readonly StackPanel _contentStack;

    private static SolidColorBrush CreateFrozenBrush(System.Windows.Media.Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private readonly ConfigService _configService;
    private readonly Border _shellBorder;
    private readonly TextBlock _txtHeader;
    private readonly TextBlock _txtVitals;
    private readonly TextBlock _txtContext;
    private readonly TextBlock _txtLockHint;
    private bool _clickThrough;
    private double _headTrackingOpacityFactor = 1.0;
    private bool _headTrackingCollapseContext;
    private string? _canopyContextOverride;
    private string? _lastHeaderText;
    private string? _lastVitalsText;
    private string? _lastContextText;
    private string? _lastTelemetrySignature;

    public bool IsClickThrough => _clickThrough;

    public HudOverlayWindow(ConfigService configService)
    {
        _configService = configService;
        _clickThrough = configService.Current.OverlayClickThrough;

        Title = "HUDnopy Overlay";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = configService.Current.OverlayVrCaptureMode;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        double rawOpacity = configService.Current.OverlayOpacity;
        Opacity = double.IsFinite(rawOpacity) ? Math.Clamp(rawOpacity, 0.25, 1.0) : 0.9;

        WindowStartupLocation = WindowStartupLocation.Manual;
        if (configService.Current.OverlayLeft is double savedLeft &&
            configService.Current.OverlayTop is double savedTop &&
            IsPointVisibleOnAnyMonitor(savedLeft, savedTop))
        {
            Left = savedLeft;
            Top = savedTop;
        }
        else
        {
            Left = 24;
            Top = 24;
        }

        _txtHeader = new TextBlock
        {
            FontFamily = MonoFont,
            FontWeight = FontWeights.Bold,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Text = "HUDNOPY // OVERLAY"
        };
        _txtHeader.SetResourceReference(TextBlock.ForegroundProperty, "HudAccentBrush");

        _txtLockHint = new TextBlock
        {
            FontFamily = MonoFont,
            FontSize = 10,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        _txtLockHint.SetResourceReference(TextBlock.ForegroundProperty, "HudMutedBrush");

        var headerRow = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(_txtLockHint, Dock.Right);
        headerRow.Children.Add(_txtLockHint);
        headerRow.Children.Add(_txtHeader);

        _txtVitals = new TextBlock
        {
            FontFamily = MonoFont,
            FontWeight = FontWeights.SemiBold,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Text = "SHD --- · HULL --- · FUEL ---"
        };
        _txtVitals.SetResourceReference(TextBlock.ForegroundProperty, "HudTextBrush");

        _txtContext = new TextBlock
        {
            FontFamily = MonoFont,
            FontSize = 11.5,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        _txtContext.SetResourceReference(TextBlock.ForegroundProperty, "HudSecondaryBrush");

        var stack = new StackPanel { MinWidth = 340, MaxWidth = 560 };
        _contentStack = stack;
        stack.Children.Add(headerRow);
        stack.Children.Add(_txtVitals);
        stack.Children.Add(_txtContext);

        _shellBorder = new Border
        {
            Background = configService.Current.OverlayVrCaptureMode ? OverlayVrBgBrush : OverlayBgBrush,
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12, 8, 12, 8),
            Child = stack
        };
        _shellBorder.SetResourceReference(Border.BorderBrushProperty, "HudAccentBrush");

        Content = _shellBorder;
        ApplyVisualPreferences();

        MouseLeftButtonDown += (_, _) =>
        {
            if (!_clickThrough)
            {
                try { DragMove(); } catch { }
            }
        };

        LocationChanged += (_, _) =>
        {
            if (IsLoaded && !_clickThrough)
            {
                _configService.Current.OverlayLeft = Left;
                _configService.Current.OverlayTop = Top;
            }
        };

        SourceInitialized += (_, _) => ApplyWin32ExtendedStyle();
        UpdateLockVisuals();
    }

    public void SetClickThrough(bool enabled)
    {
        _clickThrough = enabled;
        _configService.Current.OverlayClickThrough = enabled;
        ApplyWin32ExtendedStyle();
        UpdateLockVisuals();
    }

    /// <summary>
    /// Applies Overlay opacity, font scaling, VR capture window flags, and click-through state live.
    /// </summary>
    public void ApplyVisualPreferences()
    {
        var cfg = _configService.Current;
        _clickThrough = cfg.OverlayClickThrough;
        ApplyEffectiveOpacity();

        double scale = Math.Clamp(cfg.OverlayFontScalePercent, 80, 200) / 100.0;
        _txtHeader.FontSize = Math.Round(13.0 * scale, 1);
        _txtVitals.FontSize = Math.Round(12.0 * scale, 1);
        _txtContext.FontSize = Math.Round(11.5 * scale, 1);
        _txtLockHint.FontSize = Math.Round(10.0 * scale, 1);
        _contentStack.MinWidth = 340.0 * scale;
        _contentStack.MaxWidth = 560.0 * scale;
        _shellBorder.Background = cfg.OverlayVrCaptureMode ? OverlayVrBgBrush : OverlayBgBrush;
        if (ShowInTaskbar != cfg.OverlayVrCaptureMode)
            ShowInTaskbar = cfg.OverlayVrCaptureMode;

        ApplyWin32ExtendedStyle();
        UpdateLockVisuals();
    }

    public void UpdateTelemetry(ShipState s, string uiLanguage)
    {
        int fuelPct = s.FuelMax > 0 ? (int)Math.Round(Math.Clamp(s.FuelMain / s.FuelMax * 100.0, 0, 100)) : -1;
        int hullPct = s.HasHullTelemetry ? (int)Math.Round(Math.Clamp(s.HullHealth, 0, 100)) : -1;

        int curIdx = -1;
        RouteWaypoint? nextWp = null;
        if (s.NavRoute.Count > 1 &&
            s.AssignedLandingPad is not (> 0) &&
            !(s.ApproachBodyGravityG is >= 1.5 && !string.IsNullOrWhiteSpace(s.ApproachBodyName)) &&
            s.ExobiologyTracker is not { SamplesCollected: > 0 and < 3 })
        {
            for (int i = 0; i < s.NavRoute.Count; i++)
            {
                if (s.NavRoute[i].IsCurrentSystem)
                {
                    curIdx = i;
                    break;
                }
            }
            if (curIdx >= 0 && curIdx + 1 < s.NavRoute.Count)
            {
                nextWp = s.NavRoute[curIdx + 1];
            }
            else
            {
                for (int i = 0; i < s.NavRoute.Count; i++)
                {
                    if (!s.NavRoute[i].IsCurrentSystem)
                    {
                        nextWp = s.NavRoute[i];
                        break;
                    }
                }
            }
        }

        var watchedFaction = s.SystemFactions.FirstOrDefault(static f => f.IsWatched);
        CargoItem? topCargo = null;
        if (s.CargoUsed > 0 && s.CargoInventory.Count > 0)
        {
            foreach (var c in s.CargoInventory)
            {
                if (topCargo is null || c.Count > topCargo.Count)
                    topCargo = c;
            }
        }

        string sig = string.Concat(
            s.CurrentSystem, "|", s.ShipName, "|", s.ShipType, "|",
            fuelPct.ToString(CultureInfo.InvariantCulture), "|",
            hullPct.ToString(CultureInfo.InvariantCulture), "|",
            s.ShieldsUp ? "1" : "0", "|",
            s.PipsSys.ToString("0.#", CultureInfo.InvariantCulture), "/",
            s.PipsEng.ToString("0.#", CultureInfo.InvariantCulture), "/",
            s.PipsWep.ToString("0.#", CultureInfo.InvariantCulture), "|",
            s.AssignedLandingPad?.ToString(CultureInfo.InvariantCulture) ?? "", "|",
            s.AssignedLandingStationType ?? "", "|",
            s.ApproachBodyName ?? "", "|",
            s.ApproachBodyGravityG?.ToString("0.00", CultureInfo.InvariantCulture) ?? "", "|",
            s.ExobiologyTracker is { SamplesCollected: > 0 and < 3 } ex
                ? $"{ex.Species}:{ex.SamplesCollected}:{(ex.CanSampleNext ? 1 : 0)}:{ex.CurrentDistanceMeters:0}:{ex.RequiredDistanceMeters}"
                : "", "|",
            s.UnsoldExobiologyCredits.ToString(CultureInfo.InvariantCulture), "|",
            watchedFaction is not null ? $"{watchedFaction.Name}:{watchedFaction.InfluencePercent:0.0}:{watchedFaction.FactionState}" : "", "|",
            s.CargoUsed.ToString(CultureInfo.InvariantCulture), "/", s.CargoCapacity.ToString(CultureInfo.InvariantCulture), ":",
            topCargo?.Name ?? "", ":", topCargo?.Count.ToString(CultureInfo.InvariantCulture) ?? "", ":",
            s.Market?.Timestamp?.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) ?? "", "|",
            nextWp is not null ? $"{nextWp.StarSystem}:{curIdx}:{s.NavRoute.Count}" : "", "|",
            uiLanguage);

        if (string.Equals(sig, _lastTelemetrySignature, StringComparison.Ordinal))
            return;
        _lastTelemetrySignature = sig;

        string sys = string.IsNullOrWhiteSpace(s.CurrentSystem) ? "NO SIGNAL" : s.CurrentSystem.ToUpperInvariant();
        string ship = string.IsNullOrWhiteSpace(s.ShipName) ? s.ShipType : s.ShipName;
        string header = string.IsNullOrWhiteSpace(ship) ? $"◈ {sys}" : $"◈ {sys} · {ship}";
        if (!string.Equals(header, _lastHeaderText, StringComparison.Ordinal))
        {
            _lastHeaderText = header;
            _txtHeader.Text = header;
        }

        string fuel = fuelPct >= 0 ? $"{fuelPct}%" : "---";
        string hull = hullPct >= 0 ? $"{hullPct}%" : "---";
        string shd = s.ShieldsUp ? "UP" : "DOWN";
        string pips = $"S{s.PipsSys:0.#} E{s.PipsEng:0.#} W{s.PipsWep:0.#}";
        string vitals = $"SHD {shd} · HULL {hull} · FUEL {fuel} · {pips}";
        if (!string.Equals(vitals, _lastVitalsText, StringComparison.Ordinal))
        {
            _lastVitalsText = vitals;
            _txtVitals.Text = vitals;
        }

        string context = "";
        if (s.AssignedLandingPad is int pad && pad > 0)
        {
            var padInfo = LandingPadLocatorService.Resolve(pad, s.AssignedLandingStationType);
            context = $"🛬 {padInfo.FormatGuidance(uiLanguage)}";
        }
        else if (s.ApproachBodyGravityG is >= 1.5 && !string.IsNullOrWhiteSpace(s.ApproachBodyName))
        {
            context = $"⚠ HIGH-G {s.ApproachBodyName}: {s.ApproachBodyGravityG.Value.ToString("0.00", CultureInfo.InvariantCulture)} G";
        }
        else if (s.ExobiologyTracker is { SamplesCollected: > 0 and < 3 } exo)
        {
            string ready = exo.CanSampleNext ? "✓ READY" : $"{exo.CurrentDistanceMeters:N0}/{exo.RequiredDistanceMeters} m";
            context = $"🧬 {exo.Species} ({exo.SamplesCollected}/3) · {ready}";
        }
        else if (nextWp is not null)
        {
            int remJumps = Math.Max(0, s.NavRoute.Count - 1 - Math.Max(0, curIdx));
            if (remJumps > 0)
                context = $"🧭 NEXT: {nextWp.StarSystem} ({remJumps} jumps)";
        }
        else if (s.UnsoldExobiologyCredits >= 1_000_000)
        {
            context = $"🧬 EXO UNSOLD: {s.UnsoldExobiologyCredits.ToString("N0", CultureInfo.InvariantCulture)} CR";
        }
        else if (watchedFaction is not null)
        {
            string fState = string.IsNullOrWhiteSpace(watchedFaction.FactionState) ? "" : $" · {watchedFaction.FactionState}";
            context = $"⚖ BGS {watchedFaction.Name}: {watchedFaction.InfluencePercent.ToString("0.0", CultureInfo.InvariantCulture)}%{fState}";
        }
        else if (topCargo is not null)
        {
            long estValue = 0;
            if (s.Market is { Available: true, Items.Count: > 0 })
            {
                var prices = s.Market.Items
                    .Where(static m => m.SellPrice > 0 && !string.IsNullOrWhiteSpace(m.Name))
                    .GroupBy(static m => EliteFileWatcherService.NormalizeCommodityKey(m.Name), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(static g => g.Key, static g => g.First().SellPrice, StringComparer.OrdinalIgnoreCase);
                foreach (var c in s.CargoInventory)
                {
                    if (c.Count <= 0) continue;
                    string ck = EliteFileWatcherService.NormalizeCommodityKey(c.Name);
                    if (prices.TryGetValue(ck, out long sellPrice))
                        estValue += sellPrice * c.Count;
                }
            }
            string topName = string.IsNullOrWhiteSpace(topCargo.DisplayName) ? topCargo.Name : topCargo.DisplayName;
            string valPart = estValue > 0 ? $" · ~{estValue.ToString("N0", CultureInfo.InvariantCulture)} CR" : "";
            context = $"📦 CARGO: {s.CargoUsed}/{s.CargoCapacity} t · {topName} ×{topCargo.Count}{valPart}";
        }

        if (!string.Equals(context, _lastContextText, StringComparison.Ordinal))
        {
            _lastContextText = context;
            UpdateContextVisibility();
        }
    }

    /// <summary>
    /// Applies smooth head-tracking / GuiFocus dimming and optional secondary context collapse.
    /// </summary>
    public void ApplyHeadTrackingDim(double opacityFactor, bool collapseSecondaryContext)
    {
        _headTrackingOpacityFactor = double.IsFinite(opacityFactor)
            ? Math.Clamp(opacityFactor, 0.05, 1.0)
            : 1.0;
        _headTrackingCollapseContext = collapseSecondaryContext;
        ApplyEffectiveOpacity();
        UpdateContextVisibility();
    }

    /// <summary>
    /// Surfaces critical Canopy Breach O2 countdown, synthesis charges, and repair dock guidance on the overlay.
    /// </summary>
    public void UpdateCanopyProtocol(CanopyBreachSnapshot? canopy)
    {
        string? next = canopy is { Active: true }
            ? (string.IsNullOrWhiteSpace(canopy.NearestRepairStation)
                ? $"⚠ CANOPY O₂ {canopy.RemainingDisplay} ({canopy.LifeSupportGrade}) · SYNTH ×{canopy.SynthesisChargesAvailable}"
                : $"⚠ CANOPY O₂ {canopy.RemainingDisplay} · SYNTH ×{canopy.SynthesisChargesAvailable} · 🔧 {canopy.NearestRepairStation}")
            : null;
        if (string.Equals(_canopyContextOverride, next, StringComparison.Ordinal))
            return;
        _canopyContextOverride = next;
        UpdateContextVisibility();
    }

    private void ApplyEffectiveOpacity()
    {
        double rawOpacity = _configService.Current.OverlayOpacity;
        double baseOpacity = double.IsFinite(rawOpacity) ? Math.Clamp(rawOpacity, 0.25, 1.0) : 0.84;
        Opacity = Math.Clamp(baseOpacity * _headTrackingOpacityFactor, 0.05, 1.0);
    }

    private void UpdateContextVisibility()
    {
        if (!string.IsNullOrWhiteSpace(_canopyContextOverride))
        {
            _txtContext.Text = _canopyContextOverride;
            _txtContext.Visibility = Visibility.Visible;
            return;
        }
        _txtContext.Text = _lastContextText ?? "";
        bool hasContext = !string.IsNullOrWhiteSpace(_lastContextText);
        _txtContext.Visibility = (hasContext && !_headTrackingCollapseContext)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateLockVisuals()
    {
        string hk = string.IsNullOrWhiteSpace(_configService.Current.OverlayToggleHotkey)
            ? "Ctrl+Alt+O"
            : _configService.Current.OverlayToggleHotkey;
        _txtLockHint.Text = _clickThrough ? $"🔒 {hk}" : $"🔓 DRAG · {hk}";
        _shellBorder.BorderThickness = _clickThrough ? new Thickness(1) : new Thickness(2);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe int MonitorVisibilityEnumCallback(IntPtr hMonitor, IntPtr hdcMonitor, RECT* lprcMonitor, IntPtr dwData)
    {
        var search = (MonitorVisibilitySearch*)dwData;
        var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(hMonitor, ref mi))
            return 1;

        var b = mi.rcMonitor;
        int overlapW = Math.Min(search->Right, b.Right) - Math.Max(search->Left, b.Left);
        int overlapH = Math.Min(search->Bottom, b.Bottom) - Math.Max(search->Top, b.Top);
        if (overlapW >= search->MinOverlapW && overlapH >= search->MinOverlapH)
        {
            search->Visible = true;
            return 0;
        }
        return 1;
    }

    private static unsafe bool IsPointVisibleOnAnyMonitor(double dipLeft, double dipTop)
    {
        if (!double.IsFinite(dipLeft) || !double.IsFinite(dipTop))
            return false;

        try
        {
            uint sysDpi = 96;
            try { sysDpi = GetDpiForSystem(); } catch { }
            double scale = sysDpi > 0 ? sysDpi / 96.0 : 1.0;

            int px = (int)Math.Round(dipLeft * scale);
            int py = (int)Math.Round(dipTop * scale);
            var search = new MonitorVisibilitySearch
            {
                Left = px,
                Top = py,
                Right = px + Math.Max(1, (int)Math.Round(340 * scale)),
                Bottom = py + Math.Max(1, (int)Math.Round(80 * scale)),
                MinOverlapW = Math.Max(1, (int)Math.Round(60 * scale)),
                MinOverlapH = Math.Max(1, (int)Math.Round(40 * scale)),
                Visible = false
            };

            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, &MonitorVisibilityEnumCallback, (IntPtr)(&search));
            return search.Visible;
        }
        catch
        {
            return dipLeft + 340 >= SystemParameters.VirtualScreenLeft + 60 &&
                   dipLeft <= SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 60 &&
                   dipTop + 80 >= SystemParameters.VirtualScreenTop + 40 &&
                   dipTop <= SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 40;
        }
    }

    private static bool TryGetWindowLongPtr(IntPtr hwnd, int index, out IntPtr value)
    {
        Marshal.SetLastPInvokeError(0);
        value = IntPtr.Size == 8
            ? GetWindowLongPtr64(hwnd, index)
            : (IntPtr)GetWindowLong32(hwnd, index);
        return value != IntPtr.Zero || Marshal.GetLastWin32Error() == 0;
    }

    private static void SetWindowLongPtr(IntPtr hwnd, int index, IntPtr newValue)
    {
        Marshal.SetLastPInvokeError(0);
        if (IntPtr.Size == 8)
            _ = SetWindowLongPtr64(hwnd, index, newValue);
        else
            _ = SetWindowLong32(hwnd, index, newValue.ToInt32());
    }

    private void ApplyWin32ExtendedStyle()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        if (!TryGetWindowLongPtr(hwnd, GwlExStyle, out IntPtr currentStylePtr))
            return;

        long exStyle = currentStylePtr.ToInt64() | WsExLayered;
        if (_configService.Current.OverlayVrCaptureMode)
            exStyle &= ~(long)WsExToolWindow;
        else
            exStyle |= WsExToolWindow;

        if (_clickThrough)
            exStyle |= WsExTransparent | WsExNoActivate;
        else
            exStyle &= ~((long)WsExTransparent | WsExNoActivate);

        SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(exStyle));
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
    }
}
