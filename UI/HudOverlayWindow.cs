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

    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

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

    [LibraryImport("user32.dll")]
    private static partial IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static partial int GetWindowLong(IntPtr hWnd, int nIndex);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static partial int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private readonly ConfigService _configService;
    private readonly Border _shellBorder;
    private readonly TextBlock _txtHeader;
    private readonly TextBlock _txtVitals;
    private readonly TextBlock _txtContext;
    private readonly TextBlock _txtLockHint;
    private bool _clickThrough;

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
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Opacity = Math.Clamp(configService.Current.OverlayOpacity, 0.25, 1.0);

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
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontWeight = FontWeights.Bold,
            FontSize = 13,
            Text = "HUDNOPY // OVERLAY"
        };
        _txtHeader.SetResourceReference(TextBlock.ForegroundProperty, "HudAccentBrush");

        _txtLockHint = new TextBlock
        {
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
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
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontWeight = FontWeights.SemiBold,
            FontSize = 12,
            Text = "SHD --- · HULL --- · FUEL ---"
        };
        _txtVitals.SetResourceReference(TextBlock.ForegroundProperty, "HudTextBrush");

        _txtContext = new TextBlock
        {
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 11.5,
            Margin = new Thickness(0, 4, 0, 0),
            Visibility = Visibility.Collapsed
        };
        _txtContext.SetResourceReference(TextBlock.ForegroundProperty, "HudSecondaryBrush");

        var stack = new StackPanel { MinWidth = 340, MaxWidth = 560 };
        stack.Children.Add(headerRow);
        stack.Children.Add(_txtVitals);
        stack.Children.Add(_txtContext);

        _shellBorder = new Border
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(205, 10, 14, 20)),
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12, 8, 12, 8),
            Child = stack
        };
        _shellBorder.SetResourceReference(Border.BorderBrushProperty, "HudAccentBrush");

        Content = _shellBorder;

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

    public void UpdateTelemetry(ShipState s, string uiLanguage)
    {
        string sys = string.IsNullOrWhiteSpace(s.CurrentSystem) ? "NO SIGNAL" : s.CurrentSystem.ToUpperInvariant();
        string ship = string.IsNullOrWhiteSpace(s.ShipName) ? s.ShipType : s.ShipName;
        _txtHeader.Text = string.IsNullOrWhiteSpace(ship) ? $"◈ {sys}" : $"◈ {sys} · {ship}";

        string fuel = s.FuelMax > 0
            ? $"{Math.Clamp(s.FuelMain / s.FuelMax * 100.0, 0, 100):0}%"
            : "---";
        string hull = s.HasHullTelemetry
            ? $"{Math.Clamp(s.HullHealth, 0, 100):0}%"
            : "---";
        string shd = s.ShieldsUp ? "UP" : "DOWN";
        string pips = $"S{s.PipsSys:0.#} E{s.PipsEng:0.#} W{s.PipsWep:0.#}";
        _txtVitals.Text = $"SHD {shd} · HULL {hull} · FUEL {fuel} · {pips}";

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
        else if (s.NavRoute.Count > 1)
        {
            int curIdx = s.NavRoute.FindIndex(static w => w.IsCurrentSystem);
            var nextWp = curIdx >= 0 && curIdx + 1 < s.NavRoute.Count
                ? s.NavRoute[curIdx + 1]
                : s.NavRoute.FirstOrDefault(static w => !w.IsCurrentSystem);
            int remJumps = Math.Max(0, s.NavRoute.Count - 1 - Math.Max(0, curIdx));
            if (nextWp is not null && remJumps > 0)
                context = $"🧭 NEXT: {nextWp.StarSystem} ({remJumps} jumps)";
        }

        _txtContext.Text = context;
        _txtContext.Visibility = string.IsNullOrWhiteSpace(context) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateLockVisuals()
    {
        string hk = string.IsNullOrWhiteSpace(_configService.Current.OverlayToggleHotkey)
            ? "Ctrl+Alt+O"
            : _configService.Current.OverlayToggleHotkey;
        _txtLockHint.Text = _clickThrough ? $"🔒 {hk}" : $"🔓 DRAG · {hk}";
        _shellBorder.BorderThickness = _clickThrough ? new Thickness(1) : new Thickness(2);
    }

    private static bool IsPointVisibleOnAnyMonitor(double dipLeft, double dipTop)
    {
        if (!double.IsFinite(dipLeft) || !double.IsFinite(dipTop))
            return false;

        try
        {
            Visual dpiSource = (Visual?)System.Windows.Application.Current?.MainWindow ?? new VisualTargetPlaceholder();
            var dpi = VisualTreeHelper.GetDpi(dpiSource);
            int px = (int)Math.Round(dipLeft * dpi.DpiScaleX);
            int py = (int)Math.Round(dipTop * dpi.DpiScaleY);
            IntPtr hMonitor = MonitorFromPoint(new POINT { X = px, Y = py }, MonitorDefaultToNearest);
            if (hMonitor != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(hMonitor, ref mi))
                {
                    var b = mi.rcMonitor;
                    return px >= b.Left - 40 && px <= b.Right - 60 &&
                           py >= b.Top - 20 && py <= b.Bottom - 40;
                }
            }
            return false;
        }
        catch
        {
            return dipLeft >= SystemParameters.VirtualScreenLeft - 40 &&
                   dipLeft <= SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 80 &&
                   dipTop >= SystemParameters.VirtualScreenTop - 20 &&
                   dipTop <= SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 60;
        }
    }

    private sealed class VisualTargetPlaceholder : DrawingVisual { }

    private void ApplyWin32ExtendedStyle()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        int exStyle = GetWindowLong(hwnd, GwlExStyle) | WsExLayered | WsExToolWindow;
        if (_clickThrough)
            exStyle |= WsExTransparent | WsExNoActivate;
        else
            exStyle &= ~(WsExTransparent | WsExNoActivate);
        SetWindowLong(hwnd, GwlExStyle, exStyle);
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
    }
}
