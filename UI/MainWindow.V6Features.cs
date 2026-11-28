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
            _overlayWindow.Closed += (_, _) =>
            {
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
            _whisperStt.StopResidentServer();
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
        _suppressEvents = prevSuppress;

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
            if (TxtAudioMixerTitle is not null) TxtAudioMixerTitle.Text = $"🎛 {fl["audioMixerTitle"]}";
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
                if (TxtMixerAlertsVal is not null) TxtMixerAlertsVal.Text = $"{val} %";
                if (TxtAlertSoundVolume is not null) TxtAlertSoundVolume.Text = $"{val} %";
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
            CmbRadioStation.SelectedValue = status.StationId;
            _suppressEvents = prev;
        }
        if (SldRadioVolume is not null)
        {
            bool prev = _suppressEvents;
            _suppressEvents = true;
            ApplySliderMuteState(SldRadioVolume, BtnStepRadioMinus, BtnStepRadioPlus, TxtRadioVolumeVal, BtnMuteRadioPanel, status.VolumePercent, _configService.Current.AudioRadioMuted);
            ApplySliderMuteState(SldMixerRadio, BtnStepMixerRadioMinus, BtnStepMixerRadioPlus, TxtMixerRadioVal, BtnMuteRadio, status.VolumePercent, _configService.Current.AudioRadioMuted);
            _suppressEvents = prev;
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
        AiAudioVisualizer?.SetState(
            isSpeaking || _isRecordingAiVoice,
            isDucked: false,
            beaconLabel: _isRecordingAiVoice ? fl["vizListening"] : (isSpeaking ? fl["vizCovasTx"] : fl["vizStandby"]),
            subtitle: _isRecordingAiVoice ? fl["vizMicActive"] : (isSpeaking ? fl["vizVoiceActive"] : fl["vizCovasReady"]),
            volume01: 0.82);
    }

    private void UpdateAvionicsVisuals(ShipState s)
    {
        var fl = FlightTranslations.ForLanguage(_uiLanguage);
        double hullPct = s.HasHullTelemetry
            ? Math.Clamp(s.HullHealth <= 1.0 && s.HullHealth > 0 ? s.HullHealth * 100.0 : s.HullHealth, 0, 100)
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
    }

    private void ChkRadioOptions_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _configService is null)
            return;
        if (ChkRadioSquelch is not null) _configService.Current.RadioSquelchEnabled = ChkRadioSquelch.IsChecked == true;
        if (ChkRadioCombatDuck is not null) _configService.Current.RadioCombatDuckEnabled = ChkRadioCombatDuck.IsChecked == true;
        if (ChkRadioWitchspaceStatic is not null) _configService.Current.RadioWitchspaceStaticEnabled = ChkRadioWitchspaceStatic.IsChecked == true;
        _configService.Save();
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
            cur = System.Windows.Media.VisualTreeHelper.GetParent(cur);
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
            TxtRowDetailCounter.Text = totalItems > 0 ? $"{_currentRowDetailIndex + 1} / {totalItems}" : "1 / 1";
        if (BtnPrevRowDetail is not null)
            BtnPrevRowDetail.IsEnabled = _currentRowDetailIndex > 0;
        if (BtnNextRowDetail is not null)
            BtnNextRowDetail.IsEnabled = _currentRowDetailIndex + 1 < totalItems;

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

        // Append extra rich detail fields when available on specific models
        if (EvaluatePropertyPath(item, "Body") is string bodyText && !string.IsNullOrWhiteSpace(bodyText))
        {
            fields.Add(("Contenido", bodyText.Trim()));
        }
        if (item is DiagnosticIssueEntry diagIssue && !string.IsNullOrWhiteSpace(diagIssue.Details))
        {
            fields.Add(("Traza completa", diagIssue.Details));
        }
        _routeDetailEnrichCts?.Cancel();
        _routeDetailEnrichCts?.Dispose();
        _routeDetailEnrichCts = null;

        RouteWaypoint? activeRouteWp = null;
        List<string>? routeSources = null;
        List<(string Label, string Value)>? routeBaseFields = null;

        if (item is RouteWaypoint routeWp)
        {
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
            if (item is MarketCommodityItem mktItem && _configService.Current.EnableArdentMarketApi && !string.IsNullOrWhiteSpace(mktItem.DisplayName))
            {
                _currentRowDetailArdentCommodity = mktItem.DisplayName;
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

        RenderRowDetailFields(category, title, fields);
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

    internal void StepRowDetail(int delta)
    {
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

    internal void CloseRowDetailOverlay()
    {
        _lastRowDetailClosedTick = Environment.TickCount64;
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

    private void RowDetailCard_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void RowDetailCard_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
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

    private async void BtnSearchGalpedia_Click(object sender, RoutedEventArgs e)
    {
        string query = TxtGalpediaSearch?.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(query))
            query = _fileWatcher.State.StationName;
        if (string.IsNullOrWhiteSpace(query))
        {
            RefreshGalpediaUi();
            return;
        }
        await RunUiAsync("Galpedia Lookup", async () =>
        {
            await _galpedia.LookupStationAsync(query, _uiLanguage);
            RefreshGalpediaUi();
        });
    }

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
        if (string.IsNullOrWhiteSpace(url))
            return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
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
