// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        UI/MainWindow.V6Features.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Desktop UI handlers for v0.5.0 features: Click-Through Overlay,
//              Custom Control Deck Editor, Offline Whisper STT, and Cockpit Radio.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using HUDnopy.Models;
using HUDnopy.Localization;
using HUDnopy.Services;
using HUDnopy.UI;

namespace HUDnopy;

public partial class MainWindow
{
    private const int OverlayHotKeyId = 0x484F;
    private bool _overlayHotkeyRegistered;
    private System.Windows.Threading.DispatcherTimer? _radioVolumeSaveTimer;

    // =========================================================================
    // Block 1 (#2): Click-Through Tactical Overlay
    // =========================================================================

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

    // =========================================================================
    // Block 3: Custom Control Deck Editor now lives in Settings -> Botonera (UI/MainWindow.DeckEditor.cs)
    // =========================================================================

    // =========================================================================
    // Block 4 (#4): Offline Whisper.cpp STT Settings
    // =========================================================================

    private void CmbAiSttEngine_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || _configService is null || CmbAiSttEngine?.SelectedValue is not string engine)
            return;
        _configService.Current.AiSttEngine = engine;
        _configService.Save();
        if (!string.Equals(engine, "whisper_local", StringComparison.OrdinalIgnoreCase))
        {
            _whisperStt.StopResidentServer();
        }
        else if (!_whisperStt.IsEngineInstalled() || !_whisperStt.IsModelInstalled(_configService.Current.WhisperModelId))
        {
            SetStatusBarMessage("⚠ Whisper Offline no está instalado todavía. Pulsa '⬇ Install Whisper' para descargarlo.");
        }
        RefreshWhisperStatusUi();
    }

    private void CmbWhisperModel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || _configService is null || CmbWhisperModel?.SelectedValue is not string modelId)
            return;
        _configService.Current.WhisperModelId = modelId;
        _configService.Save();
        _whisperStt.StopResidentServer();
        RefreshWhisperStatusUi();
    }

    internal void SetStatusBarMessage(string message) =>
        SetStatusBarMessage(message, mirrorToWeb: true);

    internal void SetStatusBarMessage(string message, bool mirrorToWeb)
    {
        if (TxtStatusBarLeft is null || string.IsNullOrWhiteSpace(message))
            return;
        TxtStatusBarLeft.Text = message;
        TxtStatusBarLeft.ToolTip = message;
        if (message.StartsWith("⚠", StringComparison.Ordinal))
            TxtStatusBarLeft.SetResourceReference(TextBlock.ForegroundProperty, "HudDangerBrush");
        else if (message.StartsWith("✓", StringComparison.Ordinal) || message.StartsWith("⬆", StringComparison.Ordinal))
            TxtStatusBarLeft.SetResourceReference(TextBlock.ForegroundProperty, "HudOkBrush");
        else
            TxtStatusBarLeft.SetResourceReference(TextBlock.ForegroundProperty, "HudMutedBrush");
        if (mirrorToWeb)
            _webServer?.SetStatusBarMessage(message);
    }

    private async void BtnInstallWhisper_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Whisper Offline Install", async () =>
        {
            if (BtnInstallWhisper is null)
                return;

            BtnInstallWhisper.IsEnabled = false;
            string modelId = _configService.Current.WhisperModelId;
            var progress = new Progress<string>(msg => SetStatusBarMessage($"🎤 Whisper: {msg}"));
            try
            {
                var (ok, msg) = await _whisperStt.EnsureInstalledAsync(modelId, progress);
                SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
            }
            finally
            {
                BtnInstallWhisper.IsEnabled = true;
            }
        });

    private void RefreshWhisperStatusUi()
    {
        if (BtnInstallWhisper is null || _whisperStt is null)
            return;
        string modelId = _configService.Current.WhisperModelId;
        bool ready = _whisperStt.IsEngineInstalled() && _whisperStt.IsModelInstalled(modelId);
        BtnInstallWhisper.Content = ready ? $"✓ Whisper ({modelId})" : "⬇ Install Whisper";
    }

    // =========================================================================
    // Block 5: Cockpit Radio (NAudio streaming + COVAS Auto-Ducking)
    // =========================================================================

    private void RefreshCockpitRadioStationsUi()
    {
        if (CmbRadioStation is null || _cockpitRadio is null)
            return;

        if (RadioSpectrumVisualizer is not null)
            RadioSpectrumVisualizer.LiveBandsProvider = _cockpitRadio.GetSpectrumBands;
        if (AiAudioVisualizer is not null)
            AiAudioVisualizer.LiveBandsProvider = _alertSpeechService.GetVoiceSpectrumBands;

        bool prevSuppress = _suppressEvents;
        _suppressEvents = true;
        try
        {
            CmbRadioStation.Items.Clear();
            foreach (var st in _cockpitRadio.GetAllStations())
                CmbRadioStation.Items.Add(new ComboBoxItem { Content = $"{_cockpitRadio.GetFrequencyMhz(st.Id)} MHz · {st.Name}", Tag = st.Id });
            CmbRadioStation.SelectedValue = _configService.Current.RadioLastStationId;
            if (CmbRadioStation.SelectedIndex < 0 && CmbRadioStation.Items.Count > 0)
                CmbRadioStation.SelectedIndex = 0;

            if (CmbRadioDspMode is not null)
                CmbRadioDspMode.SelectedValue = CockpitRadioService.NormalizeDspMode(_configService.Current.RadioDspMode);
            if (CmbRadioSleepTimer is not null && CmbRadioSleepTimer.SelectedIndex < 0)
                CmbRadioSleepTimer.SelectedIndex = 0;
            if (ChkRadioAutoDuck is not null) ChkRadioAutoDuck.IsChecked = _configService.Current.RadioAutoDuckEnabled;
            if (ChkRadioSquelch is not null) ChkRadioSquelch.IsChecked = _configService.Current.RadioSquelchEnabled;
            if (ChkRadioCombatDuck is not null) ChkRadioCombatDuck.IsChecked = _configService.Current.RadioCombatDuckEnabled;
            if (ChkRadioWitchspaceStatic is not null) ChkRadioWitchspaceStatic.IsChecked = _configService.Current.RadioWitchspaceStaticEnabled;
        }
        finally
        {
            _suppressEvents = prevSuppress;
        }

        RefreshCockpitRadioPresetsUi();
        RefreshAudioMixerUi();
        RefreshCockpitRadioUi(_cockpitRadio.GetStatus());
    }

    private void RefreshAudioMixerUi()
    {
        if (_configService is null)
            return;

        var cfg = _configService.Current;
        var fl = FlightTranslations.ForLanguage(_uiLanguage);
        bool prev = _suppressEvents;
        _suppressEvents = true;
        try
        {
            if (TxtAudioMixerTitle is not null) TxtAudioMixerTitle.Text = fl["audioMixerTitle"];
            if (TxtMixerMaster is not null) TxtMixerMaster.Text = fl["audioMaster"];
            if (TxtMixerRadio is not null) TxtMixerRadio.Text = fl["audioRadio"];
            if (TxtMixerVoice is not null) TxtMixerVoice.Text = fl["audioVoice"];
            if (TxtMixerAlerts is not null) TxtMixerAlerts.Text = fl["audioAlerts"];
            if (TxtVoiceDspLabel is not null) TxtVoiceDspLabel.Text = fl["audioVoiceDspLabel"];
            if (CbiVoiceDspNatural is not null) CbiVoiceDspNatural.Content = fl["audioVoiceDspNatural"];
            if (CbiVoiceDspCovas is not null) CbiVoiceDspCovas.Content = fl["audioVoiceDspCovas"];
            if (CbiVoiceDspEva is not null) CbiVoiceDspEva.Content = fl["audioVoiceDspEva"];
            if (ChkAudioRogerBeep is not null)
            {
                ChkAudioRogerBeep.Content = fl["audioRogerBeep"];
                ChkAudioRogerBeep.IsChecked = cfg.AudioRogerBeepEnabled;
            }
            if (ChkAudioDeckClick is not null)
            {
                ChkAudioDeckClick.Content = fl["audioDeckClick"];
                ChkAudioDeckClick.IsChecked = cfg.AudioDeckClickEnabled;
            }
            if (TxtAudioRoutingTitle is not null) TxtAudioRoutingTitle.Text = fl["audioRoutingTitle"];
            if (TxtRouteRadioLabel is not null) TxtRouteRadioLabel.Text = fl["audioRadio"];
            if (TxtRouteVoiceLabel is not null) TxtRouteVoiceLabel.Text = fl["audioVoice"];
            if (TxtRouteAlertsLabel is not null) TxtRouteAlertsLabel.Text = fl["audioAlerts"];

            ApplySliderMuteState(SldMixerMaster, BtnStepMasterMinus, BtnStepMasterPlus, TxtMixerMasterVal, BtnMuteMaster, cfg.AudioMasterVolumePercent, cfg.AudioMasterMuted);
            ApplySliderMuteState(SldMixerRadio, BtnStepMixerRadioMinus, BtnStepMixerRadioPlus, TxtMixerRadioVal, BtnMuteRadio, cfg.RadioVolumePercent, cfg.AudioRadioMuted);
            ApplySliderMuteState(SldRadioVolume, BtnStepRadioMinus, BtnStepRadioPlus, TxtRadioVolumeVal, BtnMuteRadioPanel, cfg.RadioVolumePercent, cfg.AudioRadioMuted);
            ApplySliderMuteState(SldMixerVoice, BtnStepVoiceMinus, BtnStepVoicePlus, TxtMixerVoiceVal, BtnMuteVoice, cfg.AudioVoiceVolumePercent, cfg.AudioVoiceMuted);
            ApplySliderMuteState(SldMixerAlerts, BtnStepAlertsMinus, BtnStepAlertsPlus, TxtMixerAlertsVal, BtnMuteAlerts, cfg.AlertSoundVolumePercent, cfg.AudioAlertsMuted);
            ApplySliderMuteState(SldAlertSoundVolume, BtnStepAlertVolMinus, BtnStepAlertVolPlus, TxtAlertSoundVolume, BtnMuteAlertSoundVolume, cfg.AlertSoundVolumePercent, cfg.AudioAlertsMuted);

            if (CmbVoiceDspMode is not null)
                CmbVoiceDspMode.SelectedValue = AudioPlaybackHelper.NormalizeVoiceDspMode(cfg.AudioVoiceDspMode);

            if (CmbAudioDeviceRadio is not null && CmbAudioDeviceRadio.ItemsSource is null)
            {
                var devices = AudioPlaybackHelper.GetOutputDevices(fl["audioDeviceDefault"]);
                CmbAudioDeviceRadio.ItemsSource = devices;
                CmbAudioDeviceVoice.ItemsSource = devices;
                CmbAudioDeviceAlerts.ItemsSource = devices;
                CmbAudioDeviceRadio.SelectedValue = cfg.AudioRadioOutputDeviceId ?? "";
                CmbAudioDeviceVoice.SelectedValue = cfg.AudioVoiceOutputDeviceId ?? "";
                CmbAudioDeviceAlerts.SelectedValue = cfg.AudioAlertsOutputDeviceId ?? "";
            }
        }
        finally
        {
            _suppressEvents = prev;
        }
    }

    private static void ApplySliderMuteState(
        System.Windows.Controls.Slider? slider,
        System.Windows.Controls.Button? minusBtn,
        System.Windows.Controls.Button? plusBtn,
        TextBlock? valueText,
        System.Windows.Controls.Button? muteBtn,
        int savedVolume,
        bool muted)
    {
        double activeOpacity = muted ? 0.35 : 1.0;
        if (muteBtn is not null)
        {
            muteBtn.Content = muted ? "🔇" : "🔊";
            muteBtn.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, muted ? "HudDangerBrush" : "HudBorderBrush");
            muteBtn.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, muted ? "HudDangerBrush" : "HudTextBrush");
        }
        if (slider is not null)
        {
            slider.IsEnabled = !muted;
            slider.Opacity = activeOpacity;
            slider.Value = muted ? 0 : savedVolume;
        }
        if (minusBtn is not null)
        {
            minusBtn.IsEnabled = !muted;
            minusBtn.Opacity = activeOpacity;
        }
        if (plusBtn is not null)
        {
            plusBtn.IsEnabled = !muted;
            plusBtn.Opacity = activeOpacity;
        }
        if (valueText is not null)
        {
            valueText.Text = muted ? "0 %" : $"{savedVolume} %";
            valueText.Opacity = muted ? 0.45 : 1.0;
            valueText.SetResourceReference(TextBlock.ForegroundProperty, muted ? "HudMutedBrush" : "HudAccentBrush");
        }
    }

    private void SldAudioMixer_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents || _configService is null || sender is not FrameworkElement el || el.Tag is not string channel)
            return;

        var cfg = _configService.Current;
        int val = Math.Clamp((int)Math.Round(e.NewValue), 0, 100);
        switch (channel)
        {
            case "master":
                if (cfg.AudioMasterMuted) return;
                cfg.AudioMasterVolumePercent = val;
                if (TxtMixerMasterVal is not null) TxtMixerMasterVal.Text = $"{val} %";
                _cockpitRadio?.RefreshMixerGain();
                break;
            case "radio":
                if (cfg.AudioRadioMuted) return;
                if (TxtMixerRadioVal is not null) TxtMixerRadioVal.Text = $"{val} %";
                if (TxtRadioVolumeVal is not null) TxtRadioVolumeVal.Text = $"{val} %";
                _cockpitRadio?.SetVolumePercent(val);
                break;
            case "voice":
                if (cfg.AudioVoiceMuted) return;
                cfg.AudioVoiceVolumePercent = val;
                if (TxtMixerVoiceVal is not null) TxtMixerVoiceVal.Text = $"{val} %";
                break;
            case "alerts":
                if (cfg.AudioAlertsMuted) return;
                cfg.AlertSoundVolumePercent = val;
                bool prevAlertsSuppress = _suppressEvents;
                _suppressEvents = true;
                try
                {
                    if (TxtMixerAlertsVal is not null) TxtMixerAlertsVal.Text = $"{val} %";
                    if (SldAlertSoundVolume is not null) SldAlertSoundVolume.Value = val;
                    if (TxtAlertSoundVolume is not null) TxtAlertSoundVolume.Text = $"{val} %";
                }
                finally
                {
                    _suppressEvents = prevAlertsSuppress;
                }
                break;
        }
        _radioVolumeSaveTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _radioVolumeSaveTimer.Tick -= RadioVolumeSaveTimer_Tick;
        _radioVolumeSaveTimer.Tick += RadioVolumeSaveTimer_Tick;
        _radioVolumeSaveTimer.Stop();
        _radioVolumeSaveTimer.Start();
    }

    private void BtnMuteAudioChannel_Click(object sender, RoutedEventArgs e)
    {
        if (_configService is null || sender is not FrameworkElement el || el.Tag is not string channel)
            return;
        var cfg = _configService.Current;
        switch (channel)
        {
            case "master": cfg.AudioMasterMuted = !cfg.AudioMasterMuted; break;
            case "radio": cfg.AudioRadioMuted = !cfg.AudioRadioMuted; break;
            case "voice": cfg.AudioVoiceMuted = !cfg.AudioVoiceMuted; break;
            case "alerts": cfg.AudioAlertsMuted = !cfg.AudioAlertsMuted; break;
        }
        _configService.Save();
        _cockpitRadio?.RefreshMixerGain();
        RefreshAudioMixerUi();
        _ = _webServer.BroadcastStateAsync();
    }

    private void CmbVoiceDspMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || _configService is null || CmbVoiceDspMode?.SelectedValue is not string mode)
            return;
        _configService.Current.AudioVoiceDspMode = AudioPlaybackHelper.NormalizeVoiceDspMode(mode);
        _configService.Save();
        _ = _webServer.BroadcastStateAsync();
    }

    private void ChkAudioSfxOptions_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _configService is null)
            return;
        if (ChkAudioRogerBeep is not null) _configService.Current.AudioRogerBeepEnabled = ChkAudioRogerBeep.IsChecked == true;
        if (ChkAudioDeckClick is not null) _configService.Current.AudioDeckClickEnabled = ChkAudioDeckClick.IsChecked == true;
        _configService.Save();
        _ = _webServer.BroadcastStateAsync();
    }

    private void CmbAudioDevice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || _configService is null || sender is not System.Windows.Controls.ComboBox cmb || cmb.Tag is not string channel)
            return;
        string devId = cmb.SelectedValue as string ?? "";
        switch (channel)
        {
            case "radio": _configService.Current.AudioRadioOutputDeviceId = devId; break;
            case "voice": _configService.Current.AudioVoiceOutputDeviceId = devId; break;
            case "alerts": _configService.Current.AudioAlertsOutputDeviceId = devId; break;
        }
        _configService.Save();
    }

    private void RefreshCockpitRadioPresetsUi()
    {
        if (RadioPresetsPanel is null || _cockpitRadio is null)
            return;

        RadioPresetsPanel.Children.Clear();
        var presets = _cockpitRadio.GetPresetStations();
        string curId = _cockpitRadio.GetStatus().StationId;
        for (int i = 0; i < presets.Count; i++)
        {
            var st = presets[i];
            bool isCurrent = string.Equals(st.Id, curId, StringComparison.OrdinalIgnoreCase);
            string shortName = st.Name.Length > 18 ? st.Name[..17] + "…" : st.Name;
            var btn = new System.Windows.Controls.Button
            {
                Content = $"CH {i + 1} · {shortName}",
                Tag = st.Id,
                Style = (Style)FindResource("HudButtonStyle"),
                MinHeight = 38,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 6),
                ToolTip = $"{_cockpitRadio.GetFrequencyMhz(st.Id)} MHz · {st.Name}"
            };
            if (isCurrent)
            {
                btn.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, "HudAccentBrush");
                btn.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "HudAccentBrush");
            }
            btn.Click += BtnRadioPreset_Click;
            RadioPresetsPanel.Children.Add(btn);
        }
    }

    private void RefreshCockpitRadioUi(RadioStatusSnapshot status)
    {
        var fl = FlightTranslations.ForLanguage(_uiLanguage);
        if (TxtRadioTitle is not null) TxtRadioTitle.Text = $"📻 {fl["radioTitle"]}";
        if (TxtRadioFreq is not null) TxtRadioFreq.Text = $"{status.FrequencyMhz} MHz";
        if (TxtRadioDspLabel is not null) TxtRadioDspLabel.Text = fl["radioDspLabel"];
        if (CbiRadioDspHifi is not null) CbiRadioDspHifi.Content = fl["radioDspHifi"];
        if (CbiRadioDspCockpit is not null) CbiRadioDspCockpit.Content = fl["radioDspCockpit"];
        if (CbiRadioDspComms is not null) CbiRadioDspComms.Content = fl["radioDspComms"];
        if (TxtRadioSleepLabel is not null) TxtRadioSleepLabel.Text = fl["radioSleepLabel"];
        if (CbiRadioSleepOff is not null) CbiRadioSleepOff.Content = fl["radioSleepOff"];
        if (ChkRadioSquelch is not null) ChkRadioSquelch.Content = fl["radioSquelch"];
        if (ChkRadioCombatDuck is not null) ChkRadioCombatDuck.Content = fl["radioCombatDuck"];
        if (ChkRadioWitchspaceStatic is not null) ChkRadioWitchspaceStatic.Content = fl["radioWitchspaceStatic"];
        if (BtnRadioPrev is not null) BtnRadioPrev.ToolTip = fl["radioPrevTooltip"];
        if (BtnRadioNext is not null) BtnRadioNext.ToolTip = fl["radioNextTooltip"];
        if (BtnRadioFavorite is not null)
        {
            BtnRadioFavorite.Content = status.IsFavorite ? "★" : "☆";
            BtnRadioFavorite.ToolTip = fl["radioFavoriteTooltip"];
        }

        if (TxtRadioSignalBadge is not null)
        {
            string sigTxt = status.SignalState switch
            {
                "locked" => $"● {fl["radioSignalLocked"]}",
                "connecting" => $"◌ {fl["radioSignalConnecting"]}",
                "reconnecting" => $"◌ {fl["radioSignalReconnecting"]}",
                "error" => $"▲ {fl["radioSignalError"]}",
                _ => $"● {fl["radioSignalStandby"]}"
            };
            TxtRadioSignalBadge.Text = sigTxt;
            string brushKey = status.SignalState switch
            {
                "locked" => "HudOkBrush",
                "connecting" or "reconnecting" => "HudSecondaryBrush",
                "error" => "HudDangerBrush",
                _ => "HudMutedBrush"
            };
            TxtRadioSignalBadge.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
            RadioSignalBadgeBorder?.SetResourceReference(Border.BorderBrushProperty, brushKey);
        }

        if (TxtRadioNowPlaying is not null)
        {
            TxtRadioNowPlaying.Text = !string.IsNullOrWhiteSpace(status.NowPlaying)
                ? $"♪ {status.NowPlaying}"
                : (status.IsPlaying ? $"♪ {status.StationName} · {fl["radioNowPlayingNone"]}" : $"♪ {fl["radioNowPlayingNone"]}");
        }

        if (BtnRadioPlayStop is not null)
            BtnRadioPlayStop.Content = status.IsPlaying ? "■ Stop" : "▶ Play";

        string sleepSuffix = status.SleepTimerRemainingMinutes > 0 ? $" · ⏱ {status.SleepTimerRemainingMinutes} min" : "";
        if (TxtRadioStatus is not null)
            TxtRadioStatus.Text = (status.IsDucked ? $"{status.StatusMessage} (Ducked)" : status.StatusMessage) + sleepSuffix;

        if (CmbRadioStation is not null && !string.IsNullOrWhiteSpace(status.StationId))
        {
            bool prev = _suppressEvents;
            _suppressEvents = true;
            try { CmbRadioStation.SelectedValue = status.StationId; }
            finally { _suppressEvents = prev; }
        }
        if (CmbRadioSleepTimer is not null && status.SleepTimerRemainingMinutes == 0 && CmbRadioSleepTimer.SelectedIndex != 0)
        {
            bool prev = _suppressEvents;
            _suppressEvents = true;
            try { CmbRadioSleepTimer.SelectedIndex = 0; }
            finally { _suppressEvents = prev; }
        }
        if (SldRadioVolume is not null)
        {
            bool prev = _suppressEvents;
            _suppressEvents = true;
            try
            {
                ApplySliderMuteState(SldRadioVolume, BtnStepRadioMinus, BtnStepRadioPlus, TxtRadioVolumeVal, BtnMuteRadioPanel, status.VolumePercent, _configService.Current.AudioRadioMuted);
                ApplySliderMuteState(SldMixerRadio, BtnStepMixerRadioMinus, BtnStepMixerRadioPlus, TxtMixerRadioVal, BtnMuteRadio, status.VolumePercent, _configService.Current.AudioRadioMuted);
            }
            finally
            {
                _suppressEvents = prev;
            }
        }

        RefreshCockpitRadioPresetsUi();
        RadioSpectrumVisualizer?.SetState(
            status.IsPlaying,
            status.IsDucked,
            status.IsPlaying ? (status.IsDucked ? fl["vizDucked"] : fl["vizOnAir"]) : fl["vizStandby"],
            status.IsPlaying ? (!string.IsNullOrWhiteSpace(status.NowPlaying) ? status.NowPlaying : status.StationName) : fl["vizNoStream"],
            status.VolumePercent / 100.0);
    }

    private void UpdateAiAudioVisualizer(bool isSpeaking)
    {
        var fl = FlightTranslations.ForLanguage(_uiLanguage);
        bool micActive = _isRecordingAiVoice || _aiHandsFreeActive;
        AiAudioVisualizer?.SetState(
            isSpeaking || micActive,
            isDucked: false,
            beaconLabel: isSpeaking ? fl["vizCovasTx"] : (micActive ? fl["vizListening"] : fl["vizStandby"]),
            subtitle: isSpeaking ? fl["vizVoiceActive"] : (micActive ? fl["vizMicActive"] : fl["vizCovasReady"]),
            volume01: 0.82);
    }

    private void UpdateAvionicsVisuals(ShipState s)
    {
        var fl = FlightTranslations.ForLanguage(_uiLanguage);
        double hullPct = s.HasHullTelemetry && double.IsFinite(s.HullHealth)
            ? Math.Clamp(s.HullHealth, 0, 100)
            : 0;
        double fuelPct = s.FuelMax > 0 ? Math.Clamp(s.FuelMain / s.FuelMax * 100.0, 0, 100) : 0;
        double cargoPct = s.CargoCapacity > 0 ? Math.Clamp(s.CargoUsed / (double)s.CargoCapacity * 100.0, 0, 100) : 0;
        string modeTag = s.InSRV ? "SRV" : (s.OnFoot ? "FOOT" : "SHIP");
        string fuelLbl = s.FuelMax > 0 ? $"{s.FuelMain:0.#}/{s.FuelMax:0.#}t" : "---";
        string cargoLbl = s.CargoCapacity > 0 ? $"{s.CargoUsed}/{s.CargoCapacity}t" : $"{s.CargoUsed}t";

        DashVitalsGauge?.Update(hullPct, s.ShieldsUp, fuelPct, cargoPct, modeTag, fuelLbl, cargoLbl, fl);
        FlightVitalsGauge?.Update(hullPct, s.ShieldsUp, fuelPct, cargoPct, modeTag, fuelLbl, cargoLbl, fl);
        FlightAnnunciatorPanel?.Update(s, fl, _uiLanguage);
        RouteFlightStrip?.Update(s.NavRoute, fl);

        if (BgsInfluenceBar is not null)
        {
            var facs = (s.SystemFactions ?? new List<SystemFactionItem>())
                .Where(static f => f.InfluencePercent > 0)
                .OrderByDescending(static f => f.InfluencePercent)
                .Take(6)
                .Select(static f => (f.Name, f.InfluencePercent, (System.Windows.Media.Color?)null))
                .ToList();
            BgsInfluenceBar.Update(facs, totalOverride: 100.0);
        }

        if (MiningRefinedBar is not null)
        {
            var mins = (s.MiningSession?.RefinedByMineral ?? new List<MiningRefinedItem>())
                .Where(static m => m.Tons > 0)
                .OrderByDescending(static m => m.Tons)
                .Take(6)
                .Select(static m => (m.Mineral, (double)m.Tons, (System.Windows.Media.Color?)null))
                .ToList();
            MiningRefinedBar.Update(mins);
        }

        if (ColonisationProgressBar is not null)
        {
            var res = s.Colonisation?.Resources;
            if (res is { Count: > 0 })
            {
                double req = res.Sum(static r => (double)Math.Max(0, r.RequiredAmount));
                double prov = res.Sum(static r => (double)Math.Max(0, Math.Min(r.ProvidedAmount, r.RequiredAmount)));
                ColonisationProgressBar.Update(
                    new List<(string, double, System.Windows.Media.Color?)>
                    {
                        (fl["colonisationDelivered"], prov, System.Windows.Media.Color.FromRgb(0, 230, 118))
                    },
                    totalOverride: Math.Max(req, 1));
            }
            else
            {
                ColonisationProgressBar.Update(Array.Empty<(string, double, System.Windows.Media.Color?)>());
            }
        }

        if (CargoHoldBar is not null)
        {
            var cargoSegs = (s.CargoInventory ?? new List<CargoItem>())
                .Where(static c => c.Count > 0)
                .OrderByDescending(static c => c.Count)
                .Take(6)
                .Select(static c => (string.IsNullOrWhiteSpace(c.DisplayName) ? c.Name : c.DisplayName, (double)c.Count, (System.Windows.Media.Color?)null))
                .ToList();
            CargoHoldBar.Update(cargoSegs, totalOverride: s.CargoCapacity > 0 ? s.CargoCapacity : (double?)null);
        }
    }

    private async void CmbRadioStation_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        await RunUiAsync("Cockpit Radio Station", async () =>
        {
            if (_suppressEvents || _cockpitRadio is null || CmbRadioStation?.SelectedValue is not string stationId)
                return;
            _configService.Current.RadioLastStationId = stationId;
            _configService.Save();
            if (_cockpitRadio.GetStatus().IsPlaying)
            {
                await _cockpitRadio.PlayAsync(stationId);
                await _webServer.BroadcastStateAsync();
            }
        });

    private async void BtnRadioPlayStop_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Cockpit Radio Play/Stop", async () =>
        {
            if (_cockpitRadio is null)
                return;
            if (_cockpitRadio.GetStatus().IsPlaying)
            {
                _cockpitRadio.Stop();
            }
            else
            {
                string? stationId = CmbRadioStation?.SelectedValue as string;
                await _cockpitRadio.PlayAsync(stationId);
            }
            await _webServer.BroadcastStateAsync();
        });

    private void SldRadioVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents || _cockpitRadio is null || _configService.Current.AudioRadioMuted)
            return;
        int vol = (int)Math.Round(e.NewValue);
        if (TxtRadioVolumeVal is not null) TxtRadioVolumeVal.Text = $"{vol} %";
        if (TxtMixerRadioVal is not null) TxtMixerRadioVal.Text = $"{vol} %";
        _cockpitRadio.SetVolumePercent(vol);

        // Persist the volume once the slider settles (debounced) instead of writing config.json on every tick.
        _radioVolumeSaveTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _radioVolumeSaveTimer.Tick -= RadioVolumeSaveTimer_Tick;
        _radioVolumeSaveTimer.Tick += RadioVolumeSaveTimer_Tick;
        _radioVolumeSaveTimer.Stop();
        _radioVolumeSaveTimer.Start();
    }

    private void RadioVolumeSaveTimer_Tick(object? sender, EventArgs e)
    {
        _radioVolumeSaveTimer?.Stop();
        _configService.Save();
    }

    private void ChkRadioAutoDuck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _configService is null || ChkRadioAutoDuck is null)
            return;
        _configService.Current.RadioAutoDuckEnabled = ChkRadioAutoDuck.IsChecked == true;
        _configService.Save();
        _cockpitRadio?.RefreshDuckingState();
        _ = _webServer.BroadcastStateAsync();
    }

    private void ChkRadioOptions_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _configService is null)
            return;
        if (ChkRadioSquelch is not null) _configService.Current.RadioSquelchEnabled = ChkRadioSquelch.IsChecked == true;
        if (ChkRadioCombatDuck is not null) _configService.Current.RadioCombatDuckEnabled = ChkRadioCombatDuck.IsChecked == true;
        if (ChkRadioWitchspaceStatic is not null) _configService.Current.RadioWitchspaceStaticEnabled = ChkRadioWitchspaceStatic.IsChecked == true;
        _configService.Save();
        _cockpitRadio?.RefreshDuckingState();
        _ = _webServer.BroadcastStateAsync();
    }

    private async void BtnRadioPrev_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Cockpit Radio Prev", async () =>
        {
            if (_cockpitRadio is null) return;
            await _cockpitRadio.PlayPreviousAsync();
            await _webServer.BroadcastStateAsync();
        });

    private async void BtnRadioNext_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Cockpit Radio Next", async () =>
        {
            if (_cockpitRadio is null) return;
            await _cockpitRadio.PlayNextAsync();
            await _webServer.BroadcastStateAsync();
        });

    private async void BtnRadioFavorite_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Cockpit Radio Favorite", async () =>
        {
            if (_cockpitRadio is null) return;
            string? stationId = CmbRadioStation?.SelectedValue as string;
            _cockpitRadio.ToggleFavorite(stationId);
            await _webServer.BroadcastStateAsync();
        });

    private async void BtnRadioPreset_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Cockpit Radio Preset", async () =>
        {
            if (_cockpitRadio is null || sender is not FrameworkElement el || el.Tag is not string stationId)
                return;
            await _cockpitRadio.PlayAsync(stationId);
            await _webServer.BroadcastStateAsync();
        });

    private void CmbRadioDspMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || _cockpitRadio is null || CmbRadioDspMode?.SelectedValue is not string mode)
            return;
        _cockpitRadio.SetDspMode(mode);
        _ = _webServer.BroadcastStateAsync();
    }

    private void CmbRadioSleepTimer_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || _cockpitRadio is null || CmbRadioSleepTimer?.SelectedValue is not string raw || !int.TryParse(raw, out int mins))
            return;
        _cockpitRadio.SetSleepTimerMinutes(mins);
        _ = _webServer.BroadcastStateAsync();
    }

    // =========================================================================
    // Block 2 (#3): One-Click Windows CurrentUser\Root HTTPS Trust for PWA
    // =========================================================================

    private void RefreshWebCertificateTrustUi()
    {
        if (BtnTrustWebCertificate is null || _webServer is null)
            return;

        if (!_webServer.IsRunning)
        {
            BtnTrustWebCertificate.IsEnabled = false;
            BtnTrustWebCertificate.Content = "🔒 Trust HTTPS Cert (PWA)";
            return;
        }

        BtnTrustWebCertificate.IsEnabled = true;
        bool trusted = _webServer.IsCertificateTrusted;
        BtnTrustWebCertificate.Content = trusted ? "🔓 Remove Trusted HTTPS Cert" : "🔒 Trust HTTPS Cert (PWA)";
    }

    private async void BtnTrustWebCertificate_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Trust HTTPS Certificate", () =>
        {
            bool ok = _webServer.IsCertificateTrusted
                ? _webServer.TryUntrustCertificate(out string msg)
                : _webServer.TryTrustCertificate(out msg);
            SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
            RefreshWebCertificateTrustUi();
            return Task.CompletedTask;
        });

    // =========================================================================
    // Integrated Touchscreen Table Row Detail HUD Popup
    // =========================================================================

    private string _currentRowDetailClipboardText = "";
    private string _currentRowDetailArdentCommodity = "";
    private System.Threading.CancellationTokenSource? _routeDetailEnrichCts;
    private System.Windows.Controls.DataGrid? _currentRowDetailGrid;
    private int _currentRowDetailIndex = -1;
    private long _lastRowDetailClosedTick;

    private static DependencyObject? GetParentSafe(DependencyObject cur) =>
        cur is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
            ? System.Windows.Media.VisualTreeHelper.GetParent(cur)
            : LogicalTreeHelper.GetParent(cur) ?? (cur is ContentElement ce ? ContentOperations.GetParent(ce) : null);

    private void OnAnyDataGridRowTapped(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (RowDetailOverlay?.Visibility == Visibility.Visible)
            return;
        if (Environment.TickCount64 - _lastRowDetailClosedTick < 250)
            return;
        if (e.OriginalSource is not DependencyObject source)
            return;

        // Ignore clicks on interactive controls embedded inside cells or headers or inside the overlay itself
        DependencyObject? cur = source;
        DataGridRow? row = null;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, RowDetailOverlay))
                return;
            if (cur is System.Windows.Controls.Primitives.ButtonBase or System.Windows.Controls.Primitives.TextBoxBase or System.Windows.Controls.Primitives.ScrollBar)
                return;
            if (cur is System.Windows.Controls.Primitives.DataGridColumnHeader)
                return;
            if (row is null && cur is DataGridRow dgr)
                row = dgr;
            if (cur is System.Windows.Controls.DataGrid grid && row is not null)
            {
                int idx = grid.Items.IndexOf(row.Item);
                ShowDataGridRowDetailOverlay(grid, row.Item, idx);
                return;
            }
            cur = GetParentSafe(cur);
        }
    }

    private void ShowDataGridRowDetailOverlay(System.Windows.Controls.DataGrid grid, object? item, int itemIndex = -1)
    {
        if (item is null || RowDetailOverlay is null || RowDetailFieldsPanel is null)
            return;

        _currentRowDetailGrid = grid;
        int totalItems = grid.Items.Count;
        _currentRowDetailIndex = itemIndex >= 0 ? itemIndex : grid.Items.IndexOf(item);
        if (_currentRowDetailIndex < 0)
            _currentRowDetailIndex = 0;

        if (TxtRowDetailCounter is not null)
        {
            TxtRowDetailCounter.Visibility = Visibility.Visible;
            TxtRowDetailCounter.Text = totalItems > 0 ? $"{_currentRowDetailIndex + 1} / {totalItems}" : "1 / 1";
        }
        if (BtnPrevRowDetail is not null)
        {
            BtnPrevRowDetail.Visibility = Visibility.Visible;
            BtnPrevRowDetail.IsEnabled = _currentRowDetailIndex > 0;
        }
        if (BtnNextRowDetail is not null)
        {
            BtnNextRowDetail.Visibility = Visibility.Visible;
            BtnNextRowDetail.IsEnabled = _currentRowDetailIndex + 1 < totalItems;
        }

        var fields = new List<(string Label, string Value)>();
        foreach (var col in grid.Columns)
        {
            string header = col.Header?.ToString()?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(header))
                continue;

            string val = ExtractColumnDisplayValue(col, item);
            if (string.IsNullOrWhiteSpace(val))
                val = "—";
            fields.Add((header, val));
        }

        var dp = DetailPopupTranslations.ForLanguage(_uiLanguage);
        var contextActions = new List<(string Label, Action OnClick)>();

        void AddFieldIfNew(string label, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            if (fields.Any(f => string.Equals(f.Label, label, StringComparison.OrdinalIgnoreCase))) return;
            fields.Add((label, value.Trim()));
        }

        // Append extra rich detail fields & 1-tap contextual touch actions per model
        if (EvaluatePropertyPath(item, "Body") is string bodyText && !string.IsNullOrWhiteSpace(bodyText))
        {
            AddFieldIfNew(dp["content"], bodyText);
            string speakPayload = $"{fields[0].Value}. {bodyText.Trim()}";
            contextActions.Add((dp["readAloud"], () => _alertSpeechService.SpeakCustomText(speakPayload)));
        }
        if (item is DiagnosticIssueEntry diagIssue)
        {
            AddFieldIfNew(dp["fullTrace"], diagIssue.Details);
            contextActions.Add((dp["report"], () =>
            {
                CloseRowDetailOverlay();
                var ex = diagIssue.ExceptionObject ?? new InvalidOperationException($"[{diagIssue.Level}] {diagIssue.Category}: {diagIssue.Message}\n\n{diagIssue.Details}");
                App.ShowExceptionDialog(ex, diagIssue.Category, _configService.Current, isFatal: false);
            }));
        }
        if (item is MissionItem mission)
        {
            AddFieldIfNew(dp["faction"], mission.Faction);
            AddFieldIfNew(dp["destStation"], mission.DestinationStation);
            AddFieldIfNew(dp["expiry"], mission.ExpiryDisplay);
            if (mission.Reward is long rew && rew > 0) AddFieldIfNew(dp["reward"], $"{rew:N0} CR");
            if (!string.IsNullOrWhiteSpace(mission.DestinationSystem))
            {
                string sys = mission.DestinationSystem.Trim();
                contextActions.Add(($"📋 {sys}", () => CopyQuickDetailValue(sys)));
            }
        }
        if (item is ExplorationBodyItem bodyItem)
        {
            if (bodyItem.Landable.HasValue) AddFieldIfNew(dp["landable"], bodyItem.Landable.Value ? dp["yes"] : dp["no"]);
            if (bodyItem.SurfaceGravity is double g) AddFieldIfNew(dp["gravity"], $"{g:F2} G");
            if (bodyItem.SurfaceTemperatureKelvin is double k) AddFieldIfNew(dp["temperature"], $"{k:F0} K");
            AddFieldIfNew(dp["atmosphere"], bodyItem.Atmosphere);
            AddFieldIfNew(dp["volcanism"], bodyItem.Volcanism);
            AddFieldIfNew(dp["terraforming"], bodyItem.TerraformState);
            if (bodyItem.BiologicalSignalCount > 0 || bodyItem.GeologicalSignalCount > 0)
                AddFieldIfNew(dp["signals"], $"Bio: {bodyItem.BiologicalSignalCount} · Geo: {bodyItem.GeologicalSignalCount}");
            if (bodyItem.Genuses.Count > 0)
                AddFieldIfNew(dp["bioGenuses"], string.Join(", ", bodyItem.Genuses));
            if (bodyItem.AnalysedSpecies.Count > 0)
                AddFieldIfNew(dp["analysedSpecies"], string.Join(", ", bodyItem.AnalysedSpecies));
            AddFieldIfNew(dp["predictedExo"], bodyItem.PredictedExobiology);
            if (bodyItem.EstimatedExobiologyCredits is long exoCr && exoCr > 0)
                AddFieldIfNew(dp["exoValue"], $"{exoCr:N0} CR");
            if (bodyItem.Rings.Count > 0)
                AddFieldIfNew(dp["rings"], string.Join(Environment.NewLine, bodyItem.Rings.Select(r => $"{r.Name} ({r.RingClass})")));
            if (bodyItem.Materials.Count > 0)
                AddFieldIfNew(dp["materials"], string.Join(", ", bodyItem.Materials.OrderByDescending(m => m.Percent).Take(8).Select(m => $"{m.Name} {m.Percent:F1}%")));
            if (bodyItem.Stations.Count > 0)
                AddFieldIfNew(dp["stations"], string.Join(", ", bodyItem.Stations));
            if (bodyItem.WasDiscovered.HasValue)
                AddFieldIfNew(dp["previouslyDiscovered"], bodyItem.WasDiscovered.Value ? dp["yes"] : dp["firstDiscovery"]);
            AddFieldIfNew(dp["dataSource"], bodyItem.DataSource);
            if (!string.IsNullOrWhiteSpace(bodyItem.BodyName))
            {
                string bName = bodyItem.BodyName.Trim();
                contextActions.Add(($"📋 {bName}", () => CopyQuickDetailValue(bName)));
            }
        }
        if (item is ShipModuleItem modItem)
        {
            AddFieldIfNew(dp["slot"], modItem.Slot);
            AddFieldIfNew(dp["state"], modItem.On ? dp["active"] : dp["off"]);
            AddFieldIfNew(dp["priority"], modItem.Priority.ToString());
            if (modItem.PowerDrawMw > 0) AddFieldIfNew(dp["powerDraw"], $"{modItem.PowerDrawMw:F2} MW");
            AddFieldIfNew(dp["health"], $"{modItem.HealthPercent:F0}%");
            if (modItem.AmmoInClip.HasValue || modItem.AmmoInHopper.HasValue)
                AddFieldIfNew(dp["ammo"], $"{modItem.AmmoInClip ?? 0} / {modItem.AmmoInHopper ?? 0}");
            AddFieldIfNew(dp["engineering"], modItem.Engineering);
            if (modItem.IsVital) AddFieldIfNew(dp["criticality"], dp["vitalModule"]);
        }
        if (item is MaterialItem matItem)
        {
            AddFieldIfNew(dp["capacity"], matItem.CountWithCapacityDisplay);
            AddFieldIfNew(dp["rarity"], matItem.Grade.HasValue ? $"G{matItem.Grade.Value} · {matItem.Rarity}" : matItem.Rarity);
            if (matItem.WishlistTarget > 0)
                AddFieldIfNew(dp["wishlist"], matItem.WishlistDisplay);
            string matName = string.IsNullOrWhiteSpace(matItem.DisplayName) ? matItem.Name : matItem.DisplayName;
            if (!string.IsNullOrWhiteSpace(matName))
                contextActions.Add(($"📋 {matName}", () => CopyQuickDetailValue(matName)));
        }
        if (item is CargoItem cargoItem)
        {
            AddFieldIfNew(dp["state"], cargoItem.Stolen > 0 ? dp["stolen"] : dp["legal"]);
            AddFieldIfNew(dp["vessel"], cargoItem.Vessel);
            if (!string.IsNullOrWhiteSpace(cargoItem.MissionId))
                AddFieldIfNew(dp["mission"], dp["missionCargo"]);
        }
        if (item is EngineerProgressItem engItem && !string.IsNullOrWhiteSpace(engItem.Name))
        {
            string eName = engItem.Name.Trim();
            contextActions.Add(($"📋 {eName}", () => CopyQuickDetailValue(eName)));
        }
        if (item is StoredShipItem storedShip && !string.IsNullOrWhiteSpace(storedShip.StarSystem))
        {
            string sSys = storedShip.StarSystem.Trim();
            contextActions.Add(($"📋 {sSys}", () => CopyQuickDetailValue(sSys)));
        }
        if (item is StoredModuleItem storedMod && !string.IsNullOrWhiteSpace(storedMod.StarSystem))
        {
            string smSys = storedMod.StarSystem.Trim();
            contextActions.Add(($"📋 {smSys}", () => CopyQuickDetailValue(smSys)));
        }
        if (item is CommunityGoalItem cgItem && !string.IsNullOrWhiteSpace(cgItem.StarSystem))
        {
            string cgSys = cgItem.StarSystem.Trim();
            contextActions.Add(($"📋 {cgSys}", () => CopyQuickDetailValue(cgSys)));
        }
        if (item is SpanshStationDisplay stItem && !string.IsNullOrWhiteSpace(stItem.Name))
        {
            string stName = stItem.Name.Trim();
            contextActions.Add(($"📋 {stName}", () => CopyQuickDetailValue(stName)));
        }
        if (item is UnhandledGameMessageItem unhandledItem && !string.IsNullOrWhiteSpace(unhandledItem.RawJson))
        {
            string rawJson = unhandledItem.RawJson;
            contextActions.Add(("📋 JSON", () => CopyQuickDetailValue(rawJson)));
        }
        if (ReferenceEquals(grid, GridJournal) || ReferenceEquals(grid, GridExplorationEvents) || ReferenceEquals(grid, GridSurfaceEvents))
        {
            string spoken = string.Join(". ", fields
                .Where(f => !string.IsNullOrWhiteSpace(f.Value) && f.Value != "—")
                .Select(f => f.Value));
            if (!string.IsNullOrWhiteSpace(spoken))
                contextActions.Add(($"🗣 {dp["readAloud"]}", () => _alertSpeechService.SpeakCustomText(spoken)));
        }
        _routeDetailEnrichCts?.Cancel();
        _routeDetailEnrichCts?.Dispose();
        _routeDetailEnrichCts = null;

        RouteWaypoint? activeRouteWp = null;
        List<string>? routeSources = null;
        List<(string Label, string Value)>? routeBaseFields = null;

        if (item is RouteWaypoint routeWp)
        {
            if (!string.IsNullOrWhiteSpace(routeWp.StarSystem))
            {
                string rSys = routeWp.StarSystem.Trim();
                contextActions.Add(($"📋 {rSys}", () => CopyQuickDetailValue(rSys)));
            }
            activeRouteWp = routeWp;
            var (localFields, localSources) = UnifiedDataMerger.BuildRouteSystemLocalFields(
                routeWp.StarSystem,
                _fileWatcher.State,
                _configService.Current,
                _spanshRouteWaypoints);
            fields.AddRange(localFields);
            routeSources = localSources;
            routeBaseFields = new List<(string Label, string Value)>(fields);

            bool canEnrichRemote = _configService.Current.EnableSpanshSystemData || _configService.Current.EnableEdsmSync;
            if (canEnrichRemote)
                fields.Add(("Inteligencia externa", "Consultando EDSM / Spansh..."));
            fields.Add(("Origen", string.Join(" + ", localSources)));
        }
        _currentRowDetailArdentCommodity = "";
        if (BtnRowDetailArdent is not null)
        {
            string? ardentName = item switch
            {
                MarketCommodityItem mktItem => mktItem.DisplayName,
                CargoItem cItem => string.IsNullOrWhiteSpace(cItem.DisplayName) ? cItem.Name : cItem.DisplayName,
                _ => null
            };
            if (_configService.Current.EnableArdentMarketApi && !string.IsNullOrWhiteSpace(ardentName))
            {
                _currentRowDetailArdentCommodity = ardentName;
                BtnRowDetailArdent.Visibility = Visibility.Visible;
            }
            else
            {
                BtnRowDetailArdent.Visibility = Visibility.Collapsed;
            }
        }

        if (fields.Count == 0)
            return;

        // Pick primary title (skip purely numeric '#' index column if there's a second column)
        string title = fields[0].Value;
        if (fields.Count > 1 && (fields[0].Label == "#" || int.TryParse(fields[0].Value, out _)))
            title = $"{fields[0].Label}{fields[0].Value} · {fields[1].Value}";

        string category = TxtActiveSectionTitle?.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(TxtActiveSectionTitle.Text)
            ? TxtActiveSectionTitle.Text.ToUpperInvariant()
            : "DETALLE DEL REGISTRO";

        var renderedFields = fields is List<(string Label, string Value)> list ? list : fields.ToList();
        string covasKind = ResolveCovasPromptKind(item, grid);
        _currentRowDetailCovasPrompt = BuildCovasDetailPrompt(covasKind, category, title, renderedFields);
        if (RowDetailCovasBox is not null)
            RowDetailCovasBox.Visibility = Visibility.Collapsed;

        RenderRowDetailFields(category, title, renderedFields);
        RenderRowDetailContextActions(contextActions);
        RowDetailOverlay.Visibility = Visibility.Visible;

        if (activeRouteWp is not null && routeBaseFields is not null && routeSources is not null &&
            (_configService.Current.EnableSpanshSystemData || _configService.Current.EnableEdsmSync))
        {
            var cts = new System.Threading.CancellationTokenSource();
            _routeDetailEnrichCts = cts;
            _ = EnrichRouteRowDetailAsync(activeRouteWp.StarSystem, category, title, routeBaseFields, routeSources, cts.Token);
        }
    }

    private void RenderRowDetailFields(string category, string title, List<(string Label, string Value)> fields)
    {
        if (RowDetailFieldsPanel is null)
            return;

        TxtRowDetailCategory.Text = category;
        TxtRowDetailTitle.Text = title;
        RowDetailFieldsPanel.Children.Clear();

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"{category}: {title}");

        for (int i = 0; i < fields.Count; i++)
        {
            var (label, value) = fields[i];
            sb.AppendLine($"{label}: {value}");

            bool isLong = value.Length > 48 || value.Contains('\n');
            if (!isLong && i + 1 < fields.Count && fields[i + 1].Value.Length <= 48 && !fields[i + 1].Value.Contains('\n'))
            {
                var pairGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
                pairGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                pairGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
                pairGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var card1 = BuildRowDetailFieldCard(label, value);
                Grid.SetColumn(card1, 0);
                pairGrid.Children.Add(card1);

                var (label2, value2) = fields[i + 1];
                sb.AppendLine($"{label2}: {value2}");
                var card2 = BuildRowDetailFieldCard(label2, value2);
                Grid.SetColumn(card2, 2);
                pairGrid.Children.Add(card2);

                RowDetailFieldsPanel.Children.Add(pairGrid);
                i++;
            }
            else
            {
                var card = BuildRowDetailFieldCard(label, value);
                card.Margin = new Thickness(0, 0, 0, 8);
                RowDetailFieldsPanel.Children.Add(card);
            }
        }

        _currentRowDetailClipboardText = sb.ToString().Trim();
    }

    private async Task EnrichRouteRowDetailAsync(
        string systemName,
        string category,
        string title,
        List<(string Label, string Value)> baseFields,
        List<string> baseSources,
        System.Threading.CancellationToken ct)
    {
        try
        {
            var spanshTask = _spanshSystemDataService.LookupRouteSystemSpanshAsync(systemName, ct);
            var edsmTask = _communitySync.LookupRouteSystemEdsmAsync(systemName, ct);
            await Task.WhenAll(spanshTask, edsmTask).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                return;

            var (remoteFields, remoteSources) = UnifiedDataMerger.MergeRouteSystemRemoteFields(await spanshTask, await edsmTask);
            var mergedFields = new List<(string Label, string Value)>(baseFields);
            mergedFields.AddRange(remoteFields);

            var allSources = new List<string>(baseSources);
            foreach (var src in remoteSources)
            {
                if (!allSources.Contains(src, StringComparer.OrdinalIgnoreCase))
                    allSources.Add(src);
            }
            mergedFields.Add(("Origen", string.Join(" + ", allSources)));

            await Dispatcher.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested || RowDetailOverlay?.Visibility != Visibility.Visible)
                    return;
                RenderRowDetailFields(category, title, mergedFields);
            });
        }
        catch
        {
            // Keep base NavRoute + local fields intact if external APIs time out
        }
    }

    private Border BuildRowDetailFieldCard(string label, string value)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = label.ToUpperInvariant(),
            Foreground = (System.Windows.Media.Brush)FindResource("HudMutedBrush"),
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 3)
        });
        stack.Children.Add(new TextBlock
        {
            Text = value,
            Foreground = (System.Windows.Media.Brush)FindResource("HudTextBrush"),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });

        return new Border
        {
            Background = (System.Windows.Media.Brush)FindResource("HudPanelAltBrush"),
            BorderBrush = (System.Windows.Media.Brush)FindResource("HudBorderBrush"),
            BorderThickness = new Thickness(2, 0, 0, 0),
            Padding = new Thickness(12, 9, 12, 9),
            Child = stack
        };
    }

    private static string ExtractColumnDisplayValue(DataGridColumn column, object item)
    {
        if (column is DataGridBoundColumn boundCol && boundCol.Binding is System.Windows.Data.Binding binding && binding.Path is not null)
        {
            object? raw = EvaluatePropertyPath(item, binding.Path.Path);
            if (raw is null)
                return "";
            if (!string.IsNullOrWhiteSpace(binding.StringFormat))
            {
                try
                {
                    return string.Format(System.Globalization.CultureInfo.CurrentCulture, binding.StringFormat, raw);
                }
                catch
                {
                    return raw.ToString() ?? "";
                }
            }
            return raw.ToString() ?? "";
        }

        // Handle template columns (scoopable, discovered, mapped)
        string? key = TableHeader.GetKey(column);
        if (key == "scoopable")
            return EvaluatePropertyPath(item, "FuelStarIndicator")?.ToString() ?? "";
        if (key == "discovered")
            return EvaluatePropertyPath(item, "Discovery")?.ToString() ?? EvaluatePropertyPath(item, "Body.DiscoveryIndicator")?.ToString() ?? "";
        if (key == "mapped")
            return EvaluatePropertyPath(item, "Mapping")?.ToString() ?? EvaluatePropertyPath(item, "Body.MappingIndicator")?.ToString() ?? "";

        return "";
    }

    private static object? EvaluatePropertyPath(object? target, string? path)
    {
        if (target is null || string.IsNullOrWhiteSpace(path))
            return null;

        object? current = target;
        foreach (string part in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (current is null)
                return null;
            var prop = current.GetType().GetProperty(part, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            if (prop is null)
                return null;
            current = prop.GetValue(current);
        }
        return current;
    }

    private int _currentDashboardCardIndex = -1;
    private static readonly string[] DashboardCardIds = ["commander", "location", "vitals", "session", "alerts", "route", "activity"];

    internal void StepRowDetail(int delta)
    {
        if (_currentDashboardCardIndex >= 0)
        {
            int nextDash = Math.Clamp(_currentDashboardCardIndex + delta, 0, DashboardCardIds.Length - 1);
            if (nextDash != _currentDashboardCardIndex)
                ShowDashboardCardDetail(nextDash);
            return;
        }
        if (_currentRowDetailGrid is null || _currentRowDetailGrid.Items.Count == 0)
            return;

        int nextIndex = Math.Clamp(_currentRowDetailIndex + delta, 0, _currentRowDetailGrid.Items.Count - 1);
        if (nextIndex == _currentRowDetailIndex)
            return;

        object? nextItem = _currentRowDetailGrid.Items[nextIndex];
        if (nextItem is null)
            return;

        _currentRowDetailGrid.SelectedIndex = nextIndex;
        if (!ReferenceEquals(_currentRowDetailGrid, GridExplorationBodies))
            _currentRowDetailGrid.ScrollIntoView(nextItem);
        ShowDataGridRowDetailOverlay(_currentRowDetailGrid, nextItem, nextIndex);
    }

    private void BtnPrevRowDetail_Click(object sender, RoutedEventArgs e) => StepRowDetail(-1);

    private void BtnNextRowDetail_Click(object sender, RoutedEventArgs e) => StepRowDetail(1);

    private string _currentRowDetailCovasPrompt = "";
    private System.Windows.Controls.Button? _rowDetailCovasButton;

    private string ResolveCovasPromptKind(object? item, System.Windows.Controls.DataGrid? grid)
    {
        if (item is ExplorationBodyView or ExplorationBodyItem)
            return "body";
        if (item is RouteWaypoint or SpanshStationDisplay)
            return "system";
        if (item is MissionItem or CommunityGoalItem)
            return "mission";
        if (item is ShipModuleItem or EngineerProgressItem or StoredShipItem or StoredModuleItem)
            return "module";
        if (item is CargoItem or MaterialItem or MarketCommodityItem)
            return "cargo";
        if (item is GalnetArticle)
            return "galnet";
        if (item is UnhandledGameMessageItem)
            return "diagnostic";
        if (ReferenceEquals(grid, GridGalnetArticles))
            return "galnet";
        if (ReferenceEquals(grid, GridDiagnosticIssues) || ReferenceEquals(grid, GridUnhandledEvents))
            return "diagnostic";
        return "generic";
    }

    private string BuildCovasDetailPrompt(string kind, string category, string title, IReadOnlyList<(string Label, string Value)> fields)
    {
        var dp = DetailPopupTranslations.ForLanguage(_uiLanguage);
        var sb = new System.Text.StringBuilder();
        if (!string.IsNullOrWhiteSpace(title))
            sb.Append(title.Trim());
        foreach (var (label, value) in fields)
        {
            if (string.IsNullOrWhiteSpace(value) || value == "—")
                continue;
            string piece = $"; {label}: {value.Replace("\r", " ").Replace("\n", " ").Trim()}";
            if (sb.Length + piece.Length > 950)
            {
                int remaining = Math.Max(0, 950 - sb.Length);
                if (remaining > 16)
                    sb.Append(piece.AsSpan(0, remaining)).Append('…');
                break;
            }
            sb.Append(piece);
        }

        string key = kind switch
        {
            "body" => "covasPromptBody",
            "system" => "covasPromptSystem",
            "mission" => "covasPromptMission",
            "module" => "covasPromptModule",
            "cargo" => "covasPromptCargo",
            "galnet" => "covasPromptGalnet",
            "diagnostic" => "covasPromptDiagnostic",
            _ => "covasPromptGeneric"
        };

        string summary = sb.Length > 0 ? sb.ToString() : $"{category}: {title}";
        return string.Format(System.Globalization.CultureInfo.CurrentCulture, dp[key], summary);
    }

    internal void RefreshRowDetailCovasButtonState()
    {
        if (_rowDetailCovasButton is null || _configService is null)
            return;

        bool canShow = _configService.Current.EnableAiCopilot && !_aiHandsFreeActive && !string.IsNullOrWhiteSpace(_currentRowDetailCovasPrompt);
        if (!canShow)
        {
            _rowDetailCovasButton.Visibility = Visibility.Collapsed;
            return;
        }

        var dp = DetailPopupTranslations.ForLanguage(_uiLanguage);
        _rowDetailCovasButton.Visibility = Visibility.Visible;
        _rowDetailCovasButton.IsEnabled = !_isAiBusy;
        _rowDetailCovasButton.Content = _isAiBusy
            ? $"⏳ {dp["covasThinking"]}"
            : $"🤖 {dp["askCovas"]}";
    }

    private async Task AskCovasFromRowDetailAsync()
    {
        if (_isAiBusy || string.IsNullOrWhiteSpace(_currentRowDetailCovasPrompt) || _configService is null || !_configService.Current.EnableAiCopilot)
            return;

        string prompt = _currentRowDetailCovasPrompt;
        var dp = DetailPopupTranslations.ForLanguage(_uiLanguage);
        if (RowDetailCovasBox is not null)
            RowDetailCovasBox.Visibility = Visibility.Visible;
        if (TxtRowDetailCovasReply is not null)
            TxtRowDetailCovasReply.Text = $"⏳ {dp["covasThinking"]}";
        if (BtnOpenRowDetailInCovas is not null)
            BtnOpenRowDetailInCovas.Content = $"💬 {dp["openInCovas"]}";

        long turnGen = SetAiBusy(true);
        _aiStreamLineOpen = false;
        _aiStreamReceivedChunkThisTurn = false;
        _pendingVoiceCmdrBubble = false;
        try
        {
            AppendAiChatLine("CMDR", prompt);
            var (_, reply) = await _aiCopilot.AskAsync(prompt);
            await FlushPendingAiStreamChunksAsync();
            if (!string.IsNullOrWhiteSpace(reply))
            {
                FinishAiStreamOrAppend(GetCovasSpeakerLabel(), reply);
                UpdateAiLatencyStatusBar();
                if (TxtRowDetailCovasReply is not null &&
                    RowDetailOverlay?.Visibility == Visibility.Visible &&
                    string.Equals(_currentRowDetailCovasPrompt, prompt, StringComparison.Ordinal))
                {
                    TxtRowDetailCovasReply.Text = reply;
                }
            }
            else if (_aiStreamLineOpen)
            {
                CloseAiStreamLine();
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when the request is cancelled or the application is shutting down
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Error("AI", "Unexpected error asking COVAS from touch detail popup.", ex);
            string safeMsg = AppDiagnosticsLogger.SanitizeText(ex.Message);
            if (TxtRowDetailCovasReply is not null &&
                RowDetailOverlay?.Visibility == Visibility.Visible &&
                string.Equals(_currentRowDetailCovasPrompt, prompt, StringComparison.Ordinal))
            {
                TxtRowDetailCovasReply.Text = $"⚠ {safeMsg}";
            }
            SetStatusBarMessage($"⚠ COVAS: {safeMsg}");
        }
        finally
        {
            if (_aiTurnGeneration == turnGen)
                SetAiBusy(false);
        }
    }

    private void BtnOpenRowDetailInCovas_Click(object sender, RoutedEventArgs e)
    {
        CloseRowDetailOverlay();
        if (NavActivity is not null)
            NavActivity.IsChecked = true;
        BuildSectionNavigation(5, preserveSelection: false);
        TxtAiPrompt?.Focus();
    }

    private void RenderRowDetailContextActions(IReadOnlyList<(string Label, Action OnClick)>? actions)
    {
        if (RowDetailContextActions is null)
            return;
        RowDetailContextActions.Children.Clear();
        _rowDetailCovasButton = null;
        var btnStyle = (Style)FindResource("HudButtonStyle");
        if (actions is not null)
        {
            foreach (var (label, onClick) in actions)
            {
                var btn = new System.Windows.Controls.Button
                {
                    Content = label,
                    Style = btnStyle,
                    MinHeight = 40,
                    Padding = new Thickness(12, 6, 12, 6),
                    Margin = new Thickness(0, 0, 8, 4)
                };
                btn.Click += (_, _) => onClick();
                RowDetailContextActions.Children.Add(btn);
            }
        }

        if (_configService is not null && _configService.Current.EnableAiCopilot && !_aiHandsFreeActive && !string.IsNullOrWhiteSpace(_currentRowDetailCovasPrompt))
        {
            var covasBtn = new System.Windows.Controls.Button
            {
                Style = btnStyle,
                MinHeight = 40,
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(0, 0, 8, 4)
            };
            covasBtn.Click += (_, _) => ObserveBackgroundTask("COVAS Detail Prompt", AskCovasFromRowDetailAsync());
            _rowDetailCovasButton = covasBtn;
            RowDetailContextActions.Children.Add(covasBtn);
            RefreshRowDetailCovasButtonState();
        }

        RowDetailContextActions.Visibility = RowDetailContextActions.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CopyQuickDetailValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        try
        {
            System.Windows.Clipboard.SetText(value);
            SetStatusBarMessage($"✓ 📋 {value}");
        }
        catch { }
    }

    private void ShowStandaloneDetailOverlay(
        string category,
        string title,
        IReadOnlyList<(string Label, string Value)> fields,
        IReadOnlyList<(string Label, Action OnClick)>? contextActions = null,
        string covasKind = "generic")
    {
        if (RowDetailOverlay is null || RowDetailFieldsPanel is null || fields.Count == 0)
            return;

        _routeDetailEnrichCts?.Cancel();
        _routeDetailEnrichCts?.Dispose();
        _routeDetailEnrichCts = null;
        _currentRowDetailGrid = null;
        _currentDashboardCardIndex = -1;
        _currentRowDetailArdentCommodity = "";

        if (BtnPrevRowDetail is not null) BtnPrevRowDetail.Visibility = Visibility.Collapsed;
        if (TxtRowDetailCounter is not null) TxtRowDetailCounter.Visibility = Visibility.Collapsed;
        if (BtnNextRowDetail is not null) BtnNextRowDetail.Visibility = Visibility.Collapsed;
        if (BtnRowDetailArdent is not null) BtnRowDetailArdent.Visibility = Visibility.Collapsed;

        var renderedFields = fields is List<(string Label, string Value)> list ? list : fields.ToList();
        _currentRowDetailCovasPrompt = BuildCovasDetailPrompt(covasKind, category, title, renderedFields);
        if (RowDetailCovasBox is not null)
            RowDetailCovasBox.Visibility = Visibility.Collapsed;

        RenderRowDetailFields(category, title, renderedFields);
        RenderRowDetailContextActions(contextActions);
        RowDetailOverlay.Visibility = Visibility.Visible;
    }

    private void HeaderModulePill_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: HeaderModule module } || _fileWatcher is null)
            return;

        e.Handled = true;
        var dp = DetailPopupTranslations.ForLanguage(_uiLanguage);
        var state = _fileWatcher.State;
        var fields = new List<(string Label, string Value)>();
        var actions = new List<(string Label, Action OnClick)>();
        string title = string.IsNullOrWhiteSpace(module.Value) ? module.Label : module.Value;

        switch (module.Id)
        {
            case "system":
            case "location":
                title = string.IsNullOrWhiteSpace(state.CurrentSystem) || state.CurrentSystem == "---" ? module.Value : state.CurrentSystem;
                fields.Add((dp["system"], state.CurrentSystem));
                if (!string.IsNullOrWhiteSpace(state.BodyName)) fields.Add((dp["body"], state.BodyName));
                if (!string.IsNullOrWhiteSpace(state.StationName)) fields.Add((dp["station"], state.StationName));
                fields.Add((dp["allegiance"], state.Allegiance));
                fields.Add((dp["economy"], state.Economy));
                fields.Add((dp["security"], state.SecurityLevel));
                if (!string.IsNullOrWhiteSpace(state.CurrentSystemNote)) fields.Add((dp["note"], state.CurrentSystemNote));
                if (!string.IsNullOrWhiteSpace(state.CurrentSystem) && state.CurrentSystem != "---")
                {
                    string sys = state.CurrentSystem;
                    actions.Add(($"📋 {sys}", () => CopyQuickDetailValue(sys)));
                }
                break;

            case "route":
            case "jumps":
                string dest = state.NavRoute.Count > 0 ? state.NavRoute[^1].StarSystem : state.JumpTargetSystem;
                title = string.IsNullOrWhiteSpace(dest) ? module.Value : dest;
                fields.Add((dp["destination"], string.IsNullOrWhiteSpace(dest) ? "—" : dest));
                fields.Add((dp["jumpsRemaining"], state.NavRoute.Count > 0 ? Math.Max(0, state.NavRoute.Count - 1).ToString() : "0"));
                if (!string.IsNullOrWhiteSpace(state.JumpTargetSystem))
                    fields.Add((dp["nextJump"], $"{state.JumpTargetSystem} ({state.JumpTargetStarClass})"));
                if (state.JumpsToNextFuelStar is int fuelJumps)
                    fields.Add((dp["nextFuelStar"], fuelJumps.ToString()));
                if (state.RouteHasNoFuelStar)
                    fields.Add((dp["fuelWarning"], dp["noFuelStarWarning"]));
                if (!string.IsNullOrWhiteSpace(dest))
                    actions.Add(($"📋 {dest}", () => CopyQuickDetailValue(dest)));
                break;

            case "hullShield":
                title = $"{state.ShipName} ({state.ShipType})";
                fields.Add((dp["hull"], $"{Math.Round(state.HullHealth):0}%"));
                fields.Add((dp["shields"], state.ShieldsUp ? dp["shieldsUp"] : dp["shieldsDown"]));
                fields.Add((dp["hardpoints"], state.HardpointsDeployed ? dp["yes"] : dp["no"]));
                fields.Add((dp["silentRunning"], state.SilentRunning ? dp["yes"] : dp["no"]));
                fields.Add((dp["overheating"], state.OverHeating ? dp["yes"] : dp["no"]));
                var damaged = state.ShipModules
                    .Where(m => m.HealthPercent < 99.5)
                    .OrderBy(m => m.HealthPercent)
                    .Take(6)
                    .Select(m => $"{m.DisplayName}: {Math.Round(m.HealthPercent):0}%")
                    .ToList();
                fields.Add((dp["damagedModules"], damaged.Count > 0 ? string.Join(Environment.NewLine, damaged) : dp["allModulesOk"]));
                break;

            case "fuel":
                double pct = state.FuelMax > 0 ? (state.FuelMain / state.FuelMax) * 100.0 : 0;
                title = $"{state.FuelMain:F1} / {state.FuelMax:F1} t ({pct:F0}%)";
                fields.Add((dp["mainTank"], $"{state.FuelMain:F2} / {state.FuelMax:F2} t ({pct:F1}%)"));
                fields.Add((dp["reservoir"], $"{state.FuelReservoir:F2} t"));
                if (!string.IsNullOrWhiteSpace(state.JumpTargetStarClass))
                    fields.Add((dp["targetStar"], $"{state.JumpTargetStarClass} ({(state.JumpTargetIsScoopable ? dp["scoopable"] : dp["notScoopable"])})"));
                if (state.JumpsToNextFuelStar is int fj)
                    fields.Add((dp["nextFuelStar"], fj.ToString()));
                break;

            case "cargo":
                title = $"{state.CargoUsed} / {state.CargoCapacity} t";
                fields.Add((dp["occupancy"], $"{state.CargoUsed} / {state.CargoCapacity} t"));
                var topCargo = state.CargoInventory
                    .OrderByDescending(c => c.Count)
                    .Take(8)
                    .Select(c => $"{c.Name}: {c.Count} t")
                    .ToList();
                fields.Add((dp["content"], topCargo.Count > 0 ? string.Join(Environment.NewLine, topCargo) : dp["cargoEmpty"]));
                break;

            case "target":
                var tgt = state.CurrentTarget;
                if (tgt is not null && (!string.IsNullOrWhiteSpace(tgt.PilotName) || !string.IsNullOrWhiteSpace(tgt.Ship)))
                {
                    title = !string.IsNullOrWhiteSpace(tgt.PilotName) ? tgt.PilotName : tgt.Ship;
                    if (!string.IsNullOrWhiteSpace(tgt.Ship)) fields.Add((dp["ship"], tgt.Ship));
                    if (!string.IsNullOrWhiteSpace(tgt.Faction)) fields.Add((dp["faction"], tgt.Faction));
                    if (!string.IsNullOrWhiteSpace(tgt.LegalStatus)) fields.Add((dp["legalStatus"], tgt.LegalStatus));
                    if (tgt.Bounty > 0) fields.Add((dp["bounty"], $"{tgt.Bounty:N0} CR"));
                    if (tgt.HullHealth is double th) fields.Add((dp["targetHull"], $"{th:F0}%"));
                    if (tgt.ShieldHealth is double ts) fields.Add((dp["targetShield"], $"{ts:F0}%"));
                    if (!string.IsNullOrWhiteSpace(tgt.Subsystem)) fields.Add((dp["subsystem"], tgt.Subsystem));
                }
                else
                {
                    fields.Add((module.Label, module.Value));
                }
                break;

            case "missions":
                title = state.ActiveMissions.Count.ToString();
                fields.Add((dp["activeCount"], state.ActiveMissions.Count.ToString()));
                long totalRew = state.ActiveMissions.Sum(m => m.Reward ?? 0);
                if (totalRew > 0) fields.Add((dp["totalReward"], $"{totalRew:N0} CR"));
                var missionLines = state.ActiveMissions
                    .Take(6)
                    .Select(m => $"{m.Name} → {(string.IsNullOrWhiteSpace(m.DestinationSystem) ? "—" : m.DestinationSystem)}")
                    .ToList();
                if (missionLines.Count > 0)
                    fields.Add((dp["summary"], string.Join(Environment.NewLine, missionLines)));
                break;

            case "unsold":
                long totalUnsold = state.UnsoldCartographyCredits + state.UnsoldExobiologyCredits;
                title = $"{totalUnsold:N0} CR";
                fields.Add((dp["unsoldCarto"], $"{state.UnsoldCartographyCredits:N0} CR"));
                fields.Add((dp["unsoldExo"], $"{state.UnsoldExobiologyCredits:N0} CR"));
                fields.Add((dp["bodiesInSystem"], state.ExplorationBodies.Count.ToString()));
                break;

            case "pips":
                title = $"SYS {state.PipsSys:0.#} · ENG {state.PipsEng:0.#} · WEP {state.PipsWep:0.#}";
                fields.Add(("SYS", state.PipsSys.ToString("0.#")));
                fields.Add(("ENG", state.PipsEng.ToString("0.#")));
                fields.Add(("WEP", state.PipsWep.ToString("0.#")));
                break;

            default:
                fields.Add((module.Label, module.Value));
                if (module.Id == "credits")
                {
                    fields.Add((dp["currentShip"], $"{state.ShipName} ({state.ShipType})"));
                }
                break;
        }

        ShowStandaloneDetailOverlay(module.Label.ToUpper(UiCulture), title, fields, actions);
    }

    private void DashboardCard_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string cardId })
            return;
        // Do not intercept clicks on nested interactive buttons (e.g. session/galaxy refresh buttons)
        DependencyObject? src = e.OriginalSource as DependencyObject;
        while (src is not null && !ReferenceEquals(src, sender))
        {
            if (src is System.Windows.Controls.Primitives.ButtonBase)
                return;
            src = GetParentSafe(src);
        }
        int idx = Array.IndexOf(DashboardCardIds, cardId);
        if (idx < 0)
            return;
        e.Handled = true;
        ShowDashboardCardDetail(idx);
    }

    private void ShowDashboardCardDetail(int index)
    {
        if (_fileWatcher is null || RowDetailOverlay is null || RowDetailFieldsPanel is null)
            return;

        int clamped = Math.Clamp(index, 0, DashboardCardIds.Length - 1);
        string cardId = DashboardCardIds[clamped];
        var state = _fileWatcher.State;
        var dp = DetailPopupTranslations.ForLanguage(_uiLanguage);
        var dash = DashboardTranslations.ForLanguage(_uiLanguage);
        var fl = FlightTranslations.ForLanguage(_uiLanguage);

        string category;
        string title;
        string covasKind = "generic";
        var fields = new List<(string Label, string Value)>();
        var actions = new List<(string Label, Action OnClick)>();

        switch (cardId)
        {
            case "commander":
                category = dash["commanderAndShip"].ToUpper(UiCulture);
                title = string.IsNullOrWhiteSpace(state.CommanderName) ? "CMDR" : state.CommanderName;
                covasKind = "module";
                fields.Add((dp["currentShip"], $"{state.ShipName} ({state.ShipType} · {state.ShipIdent})"));
                fields.Add(("CR", $"{state.Credits:N0} CR"));
                fields.Add((dp["legalStatus"], string.IsNullOrWhiteSpace(state.LegalState) ? "—" : state.LegalState));
                if (!string.IsNullOrWhiteSpace(state.PowerplaySummary))
                    fields.Add(("Powerplay", state.PowerplaySummary));
                if (state.InaraProfile is { } inara && !string.IsNullOrWhiteSpace(inara.SquadronName))
                    fields.Add(("Squadron", $"{inara.SquadronName}{(string.IsNullOrWhiteSpace(inara.SquadronRank) ? "" : $" ({inara.SquadronRank})")}"));
                if (state.Carrier is { } fc && !string.IsNullOrWhiteSpace(fc.Name))
                    fields.Add(("Fleet Carrier", $"{fc.Name} ({fc.Callsign}) · {fc.System}"));
                if (state.CommanderProfile.Count > 0)
                {
                    string ranks = string.Join(Environment.NewLine, state.CommanderProfile.Take(8).Select(r => $"{r.Name}: {r.Value}"));
                    fields.Add((dp["summary"], ranks));
                }
                if (!string.IsNullOrWhiteSpace(state.LastLoadoutJson))
                {
                    string? edsyUrl = ShipLoadoutExportService.BuildEdsyUrl(state.LastLoadoutJson);
                    if (!string.IsNullOrWhiteSpace(edsyUrl))
                        actions.Add((fl["exportEdsy"], () => OpenExternalLoadoutUrl(edsyUrl)));
                    string? coriolisUrl = ShipLoadoutExportService.BuildCoriolisUrl(state.LastLoadoutJson);
                    if (!string.IsNullOrWhiteSpace(coriolisUrl))
                        actions.Add((fl["exportCoriolis"], () => OpenExternalLoadoutUrl(coriolisUrl)));
                }
                break;

            case "location":
                category = dash["currentLocation"].ToUpper(UiCulture);
                title = string.IsNullOrWhiteSpace(state.CurrentSystem) || state.CurrentSystem == "---" ? "—" : state.CurrentSystem;
                covasKind = "system";
                fields.Add((dp["system"], title));
                if (!string.IsNullOrWhiteSpace(state.StationName)) fields.Add((dp["station"], state.StationName));
                if (!string.IsNullOrWhiteSpace(state.BodyName)) fields.Add((dp["body"], state.BodyName));
                fields.Add((dp["security"], string.IsNullOrWhiteSpace(state.SecurityLevel) ? "—" : state.SecurityLevel));
                fields.Add((dp["economy"], string.IsNullOrWhiteSpace(state.Economy) ? "—" : state.Economy));
                fields.Add((dp["allegiance"], string.IsNullOrWhiteSpace(state.Allegiance) ? "—" : state.Allegiance));
                if (state.HasLatLong)
                    fields.Add((fl["surface"], $"{state.Latitude:F4}°, {state.Longitude:F4}° · {state.Altitude:N0} m · {state.Heading:F0}°"));
                if (state.SystemFactions.Count > 0)
                {
                    string facs = string.Join(Environment.NewLine, state.SystemFactions.OrderByDescending(f => f.InfluencePercent).Take(5).Select(f => $"{f.Name}: {f.InfluencePercent:F1}% ({f.FactionState})"));
                    fields.Add((dp["faction"], facs));
                }
                if (!string.IsNullOrWhiteSpace(state.CurrentSystemNote))
                    fields.Add((dp["note"], state.CurrentSystemNote));
                if (title != "—")
                {
                    string sys = title;
                    actions.Add(($"📋 {sys}", () => CopyQuickDetailValue(sys)));
                    actions.Add(("🌐 Inara", () => OpenSafeExternalUrl($"https://inara.cz/elite/starsystem/?search={Uri.EscapeDataString(sys)}")));
                }
                break;

            case "vitals":
                category = fl["resources"].ToUpper(UiCulture);
                title = $"{state.ShipName} ({state.ShipType})";
                covasKind = "module";
                double fuelPct = state.FuelMax > 0 ? (state.FuelMain / state.FuelMax) * 100.0 : 0;
                fields.Add((dp["hull"], $"{Math.Round(state.HullHealth):0}%"));
                fields.Add((dp["shields"], state.ShieldsUp ? dp["shieldsUp"] : dp["shieldsDown"]));
                fields.Add((dp["mainTank"], $"{state.FuelMain:F2} / {state.FuelMax:F2} t ({fuelPct:F1}%)"));
                fields.Add((dp["reservoir"], $"{state.FuelReservoir:F2} t"));
                fields.Add((dp["occupancy"], $"{state.CargoUsed} / {state.CargoCapacity} t"));
                fields.Add(("PIPS", $"SYS {state.PipsSys:0.#} · ENG {state.PipsEng:0.#} · WEP {state.PipsWep:0.#}"));
                fields.Add((dp["hardpoints"], state.HardpointsDeployed ? dp["yes"] : dp["no"]));
                fields.Add((dp["overheating"], state.OverHeating ? dp["yes"] : dp["no"]));
                var damaged = state.ShipModules.Where(m => m.HealthPercent < 99.5).OrderBy(m => m.HealthPercent).Take(6)
                    .Select(m => $"{m.DisplayName}: {Math.Round(m.HealthPercent):0}%").ToList();
                fields.Add((dp["damagedModules"], damaged.Count > 0 ? string.Join(Environment.NewLine, damaged) : dp["allModulesOk"]));
                break;

            case "session":
                category = dash["sessionStatsTitle"].ToUpper(UiCulture);
                long net = state.SessionStats.NetCredits;
                title = $"{(net >= 0 ? "+" : "")}{net:N0} CR";
                fields.Add((dp["summary"], TxtSessionStatsSummary?.Text ?? "—"));
                fields.Add((dp["unsoldCarto"], $"{state.UnsoldCartographyCredits:N0} CR"));
                fields.Add((dp["unsoldExo"], $"{state.UnsoldExobiologyCredits:N0} CR"));
                if (!string.IsNullOrWhiteSpace(TxtGalaxyStatusSummary?.Text))
                    fields.Add(("BGS / Galaxy", TxtGalaxyStatusSummary.Text));
                actions.Add((dp["syncNow"], () => BtnRefreshGalaxyStatus_Click(this, new RoutedEventArgs())));
                break;

            case "alerts":
                category = dash["visualAlerts"].ToUpper(UiCulture);
                var activeAlerts = _alertService.ActiveAlerts;
                title = activeAlerts.Count > 0 ? $"{activeAlerts.Count}" : "OK";
                if (activeAlerts.Count > 0)
                {
                    foreach (var al in activeAlerts.Take(8))
                        fields.Add((al.Title, al.Message));
                    actions.Add(("✓ Clear", () => { _alertService.DismissAllActiveAlerts(); CloseRowDetailOverlay(); }));
                }
                else
                {
                    fields.Add((dp["state"], TxtDashboardAlerts?.Text ?? "—"));
                }
                break;

            case "route":
                category = dash["nextRoute"].ToUpper(UiCulture);
                string dest = state.NavRoute.Count > 0 ? state.NavRoute[^1].StarSystem : state.JumpTargetSystem;
                title = string.IsNullOrWhiteSpace(dest) ? "—" : dest;
                covasKind = "system";
                fields.Add((dp["destination"], title));
                fields.Add((dp["jumpsRemaining"], state.NavRoute.Count > 0 ? Math.Max(0, state.NavRoute.Count - 1).ToString() : "0"));
                if (!string.IsNullOrWhiteSpace(state.JumpTargetSystem))
                    fields.Add((dp["nextJump"], $"{state.JumpTargetSystem} ({state.JumpTargetStarClass} · {(state.JumpTargetIsScoopable ? dp["scoopable"] : dp["notScoopable"])})"));
                if (state.JumpsToNextFuelStar is int fj)
                    fields.Add((dp["nextFuelStar"], fj.ToString()));
                if (state.RouteHasNoFuelStar)
                    fields.Add((dp["fuelWarning"], dp["noFuelStarWarning"]));
                if (!string.IsNullOrWhiteSpace(TxtDashboardRoute?.Text))
                    fields.Add((dp["details"], TxtDashboardRoute.Text));
                if (title != "—")
                {
                    string copyTarget = !string.IsNullOrWhiteSpace(state.JumpTargetSystem) ? state.JumpTargetSystem : title;
                    actions.Add(($"📋 {copyTarget}", () => CopyQuickDetailValue(copyTarget)));
                }
                break;

            default: // "activity"
                category = dash["recentActivity"].ToUpper(UiCulture);
                title = dash["recentActivity"];
                fields.Add((dp["summary"], TxtDashboardActivity?.Text ?? "—"));
                break;
        }

        ShowStandaloneDetailOverlay(category, title, fields, actions, covasKind);
        _currentDashboardCardIndex = clamped;
        if (BtnPrevRowDetail is not null)
        {
            BtnPrevRowDetail.Visibility = Visibility.Visible;
            BtnPrevRowDetail.IsEnabled = clamped > 0;
        }
        if (TxtRowDetailCounter is not null)
        {
            TxtRowDetailCounter.Visibility = Visibility.Visible;
            TxtRowDetailCounter.Text = $"{clamped + 1} / {DashboardCardIds.Length}";
        }
        if (BtnNextRowDetail is not null)
        {
            BtnNextRowDetail.Visibility = Visibility.Visible;
            BtnNextRowDetail.IsEnabled = clamped < DashboardCardIds.Length - 1;
        }
    }

    private static void OpenSafeExternalUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo))
            return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); } catch { }
    }

    internal void CloseRowDetailOverlay()
    {
        _currentDashboardCardIndex = -1;
        _lastRowDetailClosedTick = Environment.TickCount64;
        try { _routeDetailEnrichCts?.Cancel(); } catch { }
        _routeDetailEnrichCts?.Dispose();
        _routeDetailEnrichCts = null;
        if (RowDetailOverlay is not null)
            RowDetailOverlay.Visibility = Visibility.Collapsed;
    }

    private void CloseRowDetailOverlay_Click(object sender, RoutedEventArgs e) => CloseRowDetailOverlay();

    private void RowDetailOverlayBackdrop_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void RowDetailOverlayBackdrop_MouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        CloseRowDetailOverlay();
    }

    private System.Windows.Point? _rowDetailSwipeStart;

    private void TryHandleRowDetailHorizontalSwipe(System.Windows.Point endPoint)
    {
        if (_rowDetailSwipeStart is not System.Windows.Point start || (_currentRowDetailGrid is null && _currentDashboardCardIndex < 0))
        {
            _rowDetailSwipeStart = null;
            return;
        }
        _rowDetailSwipeStart = null;
        double dx = endPoint.X - start.X;
        double dy = endPoint.Y - start.Y;
        if (Math.Abs(dx) >= 55 && Math.Abs(dx) > Math.Abs(dy) * 1.4)
        {
            StepRowDetail(dx < 0 ? 1 : -1);
        }
    }

    private void RowDetailCard_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (RowDetailCard is not null && (_currentRowDetailGrid is not null || _currentDashboardCardIndex >= 0))
            _rowDetailSwipeStart = e.GetPosition(RowDetailCard);
        e.Handled = true;
    }

    private void RowDetailCard_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (RowDetailCard is not null)
            TryHandleRowDetailHorizontalSwipe(e.GetPosition(RowDetailCard));
        e.Handled = true;
    }

    private void RowDetailCard_PreviewTouchDown(object sender, System.Windows.Input.TouchEventArgs e)
    {
        if (RowDetailCard is not null && (_currentRowDetailGrid is not null || _currentDashboardCardIndex >= 0))
            _rowDetailSwipeStart = e.GetTouchPoint(RowDetailCard).Position;
    }

    private void RowDetailCard_PreviewTouchUp(object sender, System.Windows.Input.TouchEventArgs e)
    {
        if (RowDetailCard is not null)
            TryHandleRowDetailHorizontalSwipe(e.GetTouchPoint(RowDetailCard).Position);
    }

    private void StatusBarLeft_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        string msg = TxtStatusBarLeft?.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(msg))
            return;
        e.Handled = true;
        var dp = DetailPopupTranslations.ForLanguage(_uiLanguage);
        ShowStandaloneDetailOverlay(
            dp["statusBar"],
            dp["statusBar"],
            new List<(string Label, string Value)> { (dp["message"], msg) },
            new List<(string Label, Action OnClick)> { ($"📋 {dp["statusBar"]}", () => CopyQuickDetailValue(msg)) });
    }

    private void BtnCopyRowDetail_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentRowDetailClipboardText))
            return;
        try
        {
            System.Windows.Clipboard.SetText(_currentRowDetailClipboardText);
            SetStatusBarMessage("✓ Detalle copiado al portapapeles");
        }
        catch (Exception ex)
        {
            SetStatusBarMessage($"⚠ {ex.Message}");
        }
    }

    private void BtnRowDetailArdent_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentRowDetailArdentCommodity))
            return;
        string commodity = _currentRowDetailArdentCommodity;
        CloseRowDetailOverlay();
        if (TxtArdentCommodity is not null)
            TxtArdentCommodity.Text = commodity;
        BtnSearchArdentMarket_Click(sender, e);
    }

    // =========================================================================
    // Galpedia — Station Historical & Lore Lookup
    // =========================================================================

    private void RefreshGalpediaUi()
    {
        if (TxtGalpediaSummary is null || TxtGalpediaHeading is null)
            return;

        var fl = FlightTranslations.ForLanguage(_uiLanguage);
        var entry = _galpedia.CurrentEntry;

        if (_galpedia.IsLoading)
        {
            string target = !string.IsNullOrWhiteSpace(TxtGalpediaSearch?.Text)
                ? TxtGalpediaSearch.Text.Trim()
                : _fileWatcher.State.StationName;
            TxtGalpediaHeading.Visibility = Visibility.Collapsed;
            TxtGalpediaSummary.Text = string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                fl["galpediaLoading"],
                string.IsNullOrWhiteSpace(target) ? "..." : target);
            if (BtnOpenGalpediaWiki is not null)
                BtnOpenGalpediaWiki.Visibility = Visibility.Collapsed;
            return;
        }

        if (entry is null || string.IsNullOrWhiteSpace(entry.StationName))
        {
            TxtGalpediaHeading.Visibility = Visibility.Collapsed;
            TxtGalpediaSummary.Text = fl["galpediaEmpty"];
            if (BtnOpenGalpediaWiki is not null)
                BtnOpenGalpediaWiki.Visibility = Visibility.Collapsed;
            return;
        }

        if (!entry.Found)
        {
            TxtGalpediaHeading.Visibility = Visibility.Collapsed;
            TxtGalpediaSummary.Text = string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                fl["galpediaNotFound"],
                entry.StationName);
            if (BtnOpenGalpediaWiki is not null)
                BtnOpenGalpediaWiki.Visibility = Visibility.Collapsed;
            return;
        }

        string subtitlePart = string.IsNullOrWhiteSpace(entry.Subtitle) ? "" : $" · {entry.Subtitle}";
        string sourcePart = string.IsNullOrWhiteSpace(entry.Source) ? "" : $" [{entry.Source}]";
        TxtGalpediaHeading.Text = $"{entry.Title}{subtitlePart}{sourcePart}";
        TxtGalpediaHeading.Visibility = Visibility.Visible;
        TxtGalpediaSummary.Text = entry.Summary;
        if (BtnOpenGalpediaWiki is not null)
            BtnOpenGalpediaWiki.Visibility = string.IsNullOrWhiteSpace(entry.ArticleUrl) ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void BtnSearchGalpedia_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Galpedia Lookup", async () =>
        {
            string query = TxtGalpediaSearch?.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(query))
                query = _fileWatcher.State.StationName;
            if (string.IsNullOrWhiteSpace(query))
            {
                RefreshGalpediaUi();
                return;
            }
            await _galpedia.LookupStationAsync(query, _uiLanguage);
            RefreshGalpediaUi();
        });

    private void TxtGalpediaSearch_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            e.Handled = true;
            BtnSearchGalpedia_Click(sender, new RoutedEventArgs());
        }
    }

    private void BtnSpeakGalpedia_Click(object sender, RoutedEventArgs e)
    {
        var entry = _galpedia.CurrentEntry;
        if (entry is null || !entry.Found || string.IsNullOrWhiteSpace(entry.Summary))
            return;
        string spoken = string.IsNullOrWhiteSpace(entry.Subtitle)
            ? $"{entry.Title}. {entry.Summary}"
            : $"{entry.Title}, {entry.Subtitle}. {entry.Summary}";
        _alertSpeechService.SpeakCustomText(spoken);
    }

    private void BtnOpenGalpediaWiki_Click(object sender, RoutedEventArgs e)
    {
        string url = _galpedia.CurrentEntry?.ArticleUrl ?? "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var wikiUri) ||
            wikiUri.Scheme != Uri.UriSchemeHttps ||
            !wikiUri.IsDefaultPort ||
            !string.IsNullOrEmpty(wikiUri.UserInfo))
            return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(wikiUri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Galpedia", $"Failed to open Wikipedia URL '{url}': {ex.Message}");
            SetStatusBarMessage($"⚠ {ex.Message}");
        }
    }

    private void BtnOpenGalpediaInara_Click(object sender, RoutedEventArgs e)
    {
        string station = !string.IsNullOrWhiteSpace(_galpedia.CurrentEntry?.StationName)
            ? _galpedia.CurrentEntry!.StationName
            : (!string.IsNullOrWhiteSpace(TxtGalpediaSearch?.Text) ? TxtGalpediaSearch.Text.Trim() : _fileWatcher.State.StationName);
        string url = GalpediaService.BuildInaraStationUrl(station);
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Galpedia", $"Failed to open Inara URL '{url}': {ex.Message}");
            SetStatusBarMessage($"⚠ {ex.Message}");
        }
    }
}
