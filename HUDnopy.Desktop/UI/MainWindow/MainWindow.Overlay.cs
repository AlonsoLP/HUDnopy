// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/MainWindow/MainWindow.Overlay.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Desktop UI handlers and global hotkey wiring for the Click-Through Tactical Overlay.
// -----------------------------------------------------------------------------

using System;
using System.Windows;
using System.Windows.Interop;
using HUDnopy.Localization;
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
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                {
                    bool hideMain;
                    lock (ConfigService.StateSyncRoot)
                        hideMain = _configService.Current.OverlayHideMainWindow;
                    if (hideMain && !IsVisible)
                    {
                        Show();
                        if (WindowState == WindowState.Minimized)
                            WindowState = WindowState.Normal;
                        Activate();
                    }
                    TrySaveConfig("Overlay Close");
                }
            };
            var overlayPrivacy = GetDesktopPrivacyFlags();
            _overlayWindow.UpdateTelemetry(GetDesktopSanitizedState(), _uiLanguage, overlayPrivacy.HideCredits);
            _overlayWindow.UpdateCanopyProtocol(_canopyBreach.GetSnapshot(overlayPrivacy.HideLocation));
            var htState = _headTracking.CurrentState;
            _overlayWindow.ApplyHeadTrackingDim(htState.TargetOpacityFactor, htState.CollapseSecondaryContext);
            _overlayWindow.Show();
            bool hotkeyOk = RegisterOverlayHotkey();
            bool hideMainOnOpen;
            string toggleHotkey;
            lock (ConfigService.StateSyncRoot)
            {
                hideMainOnOpen = _configService.Current.OverlayHideMainWindow;
                toggleHotkey = _configService.Current.OverlayToggleHotkey;
            }
            if (hideMainOnOpen && IsVisible)
                Hide();

            BtnToggleOverlay.SetResourceReference(BackgroundProperty, "HudAccentBrush");
            BtnToggleOverlay.SetResourceReference(ForegroundProperty, "HudBgBrush");
            var st = SettingsTranslations.ForLanguage(_uiLanguage);
            string overlayMode = _overlayWindow.IsClickThrough ? st["overlayModeLocked"] : st["overlayModeUnlocked"];
            if (hotkeyOk)
                SetStatusBarMessage(string.Format(st["overlayActiveStatus"], overlayMode, toggleHotkey));
            else
                SetStatusBarMessage(string.Format(st["overlayHotkeyFailedStatus"], overlayMode, toggleHotkey));
        });

    private void ToggleOverlayClickThroughFromHotkey()
    {
        if (_overlayWindow is null || _isExplicitExit || Dispatcher.HasShutdownStarted)
            return;
        _overlayWindow.SetClickThrough(!_overlayWindow.IsClickThrough);
        if (_settingsView is { } sv)
        {
            bool prev = _suppressEvents;
            _suppressEvents = true;
            try
            {
                if (sv.ChkOverlayClickThrough is not null)
                    sv.ChkOverlayClickThrough.IsChecked = _overlayWindow.IsClickThrough;
            }
            finally
            {
                _suppressEvents = prev;
            }
        }
        TrySaveConfig("Overlay Hotkey Toggle");
        var st = SettingsTranslations.ForLanguage(_uiLanguage);
        SetStatusBarMessage(_overlayWindow.IsClickThrough
            ? st["overlayLockedStatus"]
            : st["overlayUnlockedStatus"]);
    }

    internal void RefreshOverlayFromSettings()
    {
        if (_overlayWindow is null || _isExplicitExit || Dispatcher.HasShutdownStarted)
            return;
        _overlayWindow.ApplyVisualPreferences();
        RegisterOverlayHotkey();
    }

    internal void OverlaySettingsOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv || _suppressEvents || _configService is null)
            return;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            cfg.OverlayClickThrough = sv.ChkOverlayClickThrough?.IsChecked == true;
            cfg.OverlayHideMainWindow = sv.ChkOverlayHideMainWindow?.IsChecked == true;
            cfg.OverlayVrCaptureMode = sv.ChkOverlayVrCaptureMode?.IsChecked == true;
            if (sv.CmbOverlayToggleHotkey?.SelectedValue is string hk && !string.IsNullOrWhiteSpace(hk))
                cfg.OverlayToggleHotkey = hk;
        }
        TrySaveConfig("Overlay Settings");
        RefreshOverlayFromSettings();
    }

    internal void SldOverlayVisual_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_settingsView is not { } sv) return;
        int opPct = Math.Clamp((int)Math.Round(sv.SldOverlayOpacity?.Value ?? 84), 25, 100);
        if (sv.TxtOverlayOpacityVal is not null)
            sv.TxtOverlayOpacityVal.Text = $"{opPct}%";
        int scalePct = Math.Clamp((int)Math.Round(sv.SldOverlayFontScale?.Value ?? 100), 80, 200);
        if (sv.TxtOverlayFontScaleVal is not null)
            sv.TxtOverlayFontScaleVal.Text = $"{scalePct}%";

        if (_suppressEvents || _configService is null) return;
        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.OverlayOpacity = opPct / 100.0;
            _configService.Current.OverlayFontScalePercent = scalePct;
        }
        ScheduleDebouncedConfigSave("Overlay Visual Scale");
        if (_overlayWindow is not null && !_isExplicitExit && !Dispatcher.HasShutdownStarted)
            _overlayWindow.ApplyVisualPreferences();
    }

    internal void BtnToggleOverlayFromSettings_Click(object sender, RoutedEventArgs e) =>
        BtnToggleOverlay_Click(sender, e);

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
            if (_overlayHotkeyRegistered)
            {
                UnregisterHotKey(hwnd, OverlayHotKeyId);
                _overlayHotkeyRegistered = false;
            }
            string configuredHotkey;
            lock (ConfigService.StateSyncRoot)
                configuredHotkey = _configService.Current.OverlayToggleHotkey;
            var (mods, vk) = ParseGlobalHotkey(configuredHotkey, "Ctrl+Alt+O");
            _overlayHotkeyRegistered = RegisterHotKey(hwnd, OverlayHotKeyId, mods, vk);
            if (_overlayHotkeyRegistered)
                _hotkeyHwndSource.AddHook(OverlayHotKeyWndProc);
            else
                AppDiagnosticsLogger.Warn("Overlay", $"Global hotkey '{configuredHotkey}' could not be registered (already in use).");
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
        if (msg == 0x0312 && wParam == (IntPtr)OverlayHotKeyId)
        {
            handled = true;
            BeginUiDispatch(ToggleOverlayClickThroughFromHotkey);
        }
        return IntPtr.Zero;
    }
}

