// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        UI/MainWindow.Overlay.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Desktop UI handlers and global hotkey wiring for the Click-Through Tactical Overlay.
// -----------------------------------------------------------------------------

using System;
using System.Windows;
using System.Windows.Interop;
using HUDnopy.Services;
using HUDnopy.UI;

namespace HUDnopy;

public partial class MainWindow
{
    private const int OverlayHotKeyId = 0x484F;
    private bool _overlayHotkeyRegistered;

    /// <summary>
    /// Opens or closes the click-through desktop HUD overlay window.
    /// </summary>
    private void BtnToggleOverlay_Click(object sender, RoutedEventArgs e) =>
        RunUi("Toggle Overlay", () =>
        {
            if (_overlayWindow is not null)
            {
                CloseOverlayWindow();
                return;
            }

            _overlayWindow = new HudOverlayWindow(_configService);
            _isOverlayOpen = true;
            _overlayWindow.Closed += (_, _) =>
            {
                _isOverlayOpen = false;
                UnregisterOverlayHotkey();
                _overlayWindow = null;
                if (BtnToggleOverlay is not null)
                {
                    BtnToggleOverlay.SetResourceReference(BackgroundProperty, "HudPanelAltBrush");
                    BtnToggleOverlay.SetResourceReference(ForegroundProperty, "HudTextBrush");
                }
                _configService.Save();
            };
            _overlayWindow.UpdateTelemetry(_fileWatcher.State, _uiLanguage);
            _overlayWindow.Show();
            bool hotkeyOk = RegisterOverlayHotkey();

            BtnToggleOverlay.SetResourceReference(BackgroundProperty, "HudAccentBrush");
            BtnToggleOverlay.SetResourceReference(ForegroundProperty, "HudBgBrush");
            string overlayMode = _overlayWindow.IsClickThrough ? "Click-Through Locked" : "Unlocked/Drag";
            if (hotkeyOk)
                SetStatusBarMessage($"🪟 Overlay active ({overlayMode} · {_configService.Current.OverlayToggleHotkey})");
            else
                SetStatusBarMessage($"⚠ Overlay active ({overlayMode}), but hotkey {_configService.Current.OverlayToggleHotkey} could not be registered (already in use by another app).");
        });

    private void ToggleOverlayClickThroughFromHotkey()
    {
        if (_overlayWindow is null)
            return;
        _overlayWindow.SetClickThrough(!_overlayWindow.IsClickThrough);
        _configService.Save();
        SetStatusBarMessage(_overlayWindow.IsClickThrough
            ? "🔒 Overlay locked (Click-Through enabled)"
            : "🔓 Overlay unlocked (Drag to reposition)");
    }

    private void CloseOverlayWindow()
    {
        _isOverlayOpen = false;
        UnregisterOverlayHotkey();
        if (_overlayWindow is not null)
        {
            try { _overlayWindow.Close(); } catch { }
            _overlayWindow = null;
        }
    }

    private bool RegisterOverlayHotkey()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return false;
            _hotkeyHwndSource ??= HwndSource.FromHwnd(hwnd);
            if (_hotkeyHwndSource is null) return false;
            _hotkeyHwndSource.RemoveHook(OverlayHotKeyWndProc);
            _hotkeyHwndSource.AddHook(OverlayHotKeyWndProc);
            if (_overlayHotkeyRegistered)
                UnregisterHotKey(hwnd, OverlayHotKeyId);
            var (mods, vk) = ParseGlobalHotkey(_configService.Current.OverlayToggleHotkey);
            _overlayHotkeyRegistered = RegisterHotKey(hwnd, OverlayHotKeyId, mods, vk);
            if (!_overlayHotkeyRegistered)
                AppDiagnosticsLogger.Warn("Overlay", $"Global hotkey '{_configService.Current.OverlayToggleHotkey}' could not be registered (already in use).");
            return _overlayHotkeyRegistered;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Overlay", $"Global hotkey registration failed: {ex.Message}");
            _overlayHotkeyRegistered = false;
            return false;
        }
    }

    private void UnregisterOverlayHotkey()
    {
        try
        {
            if (_overlayHotkeyRegistered)
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero)
                    UnregisterHotKey(hwnd, OverlayHotKeyId);
                _overlayHotkeyRegistered = false;
            }
            _hotkeyHwndSource?.RemoveHook(OverlayHotKeyWndProc);
        }
        catch { }
    }

    private IntPtr OverlayHotKeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x0312 && wParam.ToInt32() == OverlayHotKeyId)
        {
            handled = true;
            ToggleOverlayClickThroughFromHotkey();
        }
        return IntPtr.Zero;
    }
}

