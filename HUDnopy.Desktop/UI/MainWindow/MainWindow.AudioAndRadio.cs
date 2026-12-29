// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/MainWindow/MainWindow.AudioAndRadio.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Desktop UI handlers for the 4-channel Audio Mixer, Subspace Cockpit Radio,
//              audio device routing, and avionics spectrum visualizers.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using HUDnopy.Localization;
using HUDnopy.Models;
using HUDnopy.Services;

namespace HUDnopy;

public partial class MainWindow
{
    private System.Windows.Threading.DispatcherTimer? _radioVolumeSaveTimer;
    private string _lastRadioPresetsSig = "";
    private string _lastAudioDeviceLang = "";
    private readonly List<(string Label, double Value, System.Windows.Media.Color? Color)> _avionicsBgsSegs = new(6);
    private readonly List<(string Label, double Value, System.Windows.Media.Color? Color)> _avionicsMiningSegs = new(6);
    private readonly List<(string Label, double Value, System.Windows.Media.Color? Color)> _avionicsCargoSegs = new(6);
    private readonly List<(string Label, double Value, System.Windows.Media.Color? Color)> _avionicsColSegs = new(1);
    private (bool HasHull, double Hull, bool Shields, double Fuel, double FuelMax, int Cargo, int CargoCap, bool InSrv, bool OnFoot, string Lang)? _lastAvionicsVitalsKey;
    private (long RawFlags, string Lang)? _lastAvionicsAnnKey;
    private IReadOnlyList<RouteWaypoint>? _lastAvionicsRouteRef;
    private string _lastAvionicsRouteLang = "";
    private IReadOnlyList<SystemFactionItem>? _lastAvionicsBgsRef;
    private IReadOnlyList<MiningRefinedItem>? _lastAvionicsMiningRef;
    private IReadOnlyList<ColonisationResourceItem>? _lastAvionicsColRef;
    private string _lastAvionicsColLang = "";
    private IReadOnlyList<CargoItem>? _lastAvionicsCargoRef;
    private int _lastAvionicsCargoCap = -1;

    private static bool IsRadioActiveOrConnecting(RadioStatusSnapshot s) =>
        s.IsPlaying || s.SignalState is "connecting" or "reconnecting";

    private void RefreshAudioOutputDevicesUi(bool forceReload = false)
    {
        if (_settingsView is not { } sv || _configService is null)
            return;

        if (!forceReload && sv.CmbAudioDeviceRadio.ItemsSource is not null &&
            string.Equals(_lastAudioDeviceLang, _uiLanguage, StringComparison.Ordinal))
            return;

        _lastAudioDeviceLang = _uiLanguage;
        var fl = FlightTranslations.ForLanguage(_uiLanguage);
        var cfg = _configService.Current;
        var devices = AudioPlaybackHelper.GetOutputDevices(fl["audioDeviceDefault"]);

        bool prev = _suppressEvents;
        _suppressEvents = true;
        try
        {
            static string ResolveAvailableDeviceId(IReadOnlyList<AudioDeviceOption> available, string? savedId) =>
                !string.IsNullOrEmpty(savedId) && available.Any(d => string.Equals(d.Id, savedId, StringComparison.Ordinal))
                    ? savedId
                    : "";

            sv.CmbAudioDeviceRadio.ItemsSource = devices;
            sv.CmbAudioDeviceVoice.ItemsSource = devices;
            sv.CmbAudioDeviceAlerts.ItemsSource = devices;
            sv.CmbAudioDeviceHaptics.ItemsSource = devices;
            sv.CmbAudioDeviceRadio.SelectedValue = ResolveAvailableDeviceId(devices, cfg.AudioRadioOutputDeviceId);
            sv.CmbAudioDeviceVoice.SelectedValue = ResolveAvailableDeviceId(devices, cfg.AudioVoiceOutputDeviceId);
            sv.CmbAudioDeviceAlerts.SelectedValue = ResolveAvailableDeviceId(devices, cfg.AudioAlertsOutputDeviceId);
            sv.CmbAudioDeviceHaptics.SelectedValue = ResolveAvailableDeviceId(devices, cfg.HapticOutputDeviceId);
        }
        finally
        {
            _suppressEvents = prev;
        }
    }

    /// <summary>
    /// Refreshes the Cockpit Radio station list, DSP presets, mixer sliders, and active stream status.
    /// </summary>
    private void RefreshCockpitRadioStationsUi()
    {
        if (ViewActivity.CmbRadioStation is null || _cockpitRadio is null)
            return;

        if (ViewActivity.RadioSpectrumVisualizer is not null)
            ViewActivity.RadioSpectrumVisualizer.LiveBandsProvider = _cockpitRadio.GetSpectrumBands;
        if (ViewActivity.AiAudioVisualizer is not null)
            ViewActivity.AiAudioVisualizer.LiveBandsProvider = _alertSpeechService.GetVoiceSpectrumBands;

        bool prevSuppress = _suppressEvents;
        _suppressEvents = true;
        try
        {
            ViewActivity.CmbRadioStation.Items.Clear();
            foreach (var st in _cockpitRadio.GetAllStations())
                ViewActivity.CmbRadioStation.Items.Add(new ComboBoxItem { Content = $"{_cockpitRadio.GetFrequencyMhz(st.Id)} MHz · {st.Name}", Tag = st.Id });
            ViewActivity.CmbRadioStation.SelectedValue = _configService.Current.RadioLastStationId;
            if (ViewActivity.CmbRadioStation.SelectedIndex < 0 && ViewActivity.CmbRadioStation.Items.Count > 0)
                ViewActivity.CmbRadioStation.SelectedIndex = 0;

            if (ViewActivity.CmbRadioDspMode is not null)
                ViewActivity.CmbRadioDspMode.SelectedValue = CockpitRadioService.NormalizeDspMode(_configService.Current.RadioDspMode);
            if (ViewActivity.CmbRadioSleepTimer is not null && ViewActivity.CmbRadioSleepTimer.SelectedIndex < 0)
                ViewActivity.CmbRadioSleepTimer.SelectedIndex = 0;
            if (ViewActivity.ChkRadioAutoDuck is not null) ViewActivity.ChkRadioAutoDuck.IsChecked = _configService.Current.RadioAutoDuckEnabled;
            if (ViewActivity.ChkRadioSquelch is not null) ViewActivity.ChkRadioSquelch.IsChecked = _configService.Current.RadioSquelchEnabled;
            if (ViewActivity.ChkRadioCombatDuck is not null) ViewActivity.ChkRadioCombatDuck.IsChecked = _configService.Current.RadioCombatDuckEnabled;
            if (ViewActivity.ChkRadioWitchspaceStatic is not null) ViewActivity.ChkRadioWitchspaceStatic.IsChecked = _configService.Current.RadioWitchspaceStaticEnabled;
            if (ViewActivity.ChkRadioAutoContext is not null) ViewActivity.ChkRadioAutoContext.IsChecked = _configService.Current.RadioAutoContextEnabled;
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
            ApplySliderMuteState(ViewActivity.SldRadioVolume, ViewActivity.BtnStepRadioMinus, ViewActivity.BtnStepRadioPlus, ViewActivity.TxtRadioVolumeVal, ViewActivity.BtnMuteRadioPanel, cfg.RadioVolumePercent, cfg.AudioRadioMuted);

            if (_settingsView is not { } sv)
                return;

            sv.TxtAudioMixerTitle.Text = fl["audioMixerTitle"];
            sv.TxtMixerMaster.Text = fl["audioMaster"];
            sv.TxtMixerRadio.Text = fl["audioRadio"];
            sv.TxtMixerVoice.Text = fl["audioVoice"];
            sv.TxtMixerAlerts.Text = fl["audioAlerts"];
            sv.TxtVoiceDspLabel.Text = fl["audioVoiceDspLabel"];
            sv.CbiVoiceDspNatural.Content = fl["audioVoiceDspNatural"];
            sv.CbiVoiceDspCovas.Content = fl["audioVoiceDspCovas"];
            sv.CbiVoiceDspEva.Content = fl["audioVoiceDspEva"];
            sv.ChkAudioRogerBeep.Content = fl["audioRogerBeep"];
            sv.ChkAudioRogerBeep.IsChecked = cfg.AudioRogerBeepEnabled;
            sv.ChkAudioDeckClick.Content = fl["audioDeckClick"];
            sv.ChkAudioDeckClick.IsChecked = cfg.AudioDeckClickEnabled;
            sv.TxtAudioRoutingTitle.Text = fl["audioRoutingTitle"];
            sv.TxtRouteRadioLabel.Text = fl["audioRadio"];
            sv.TxtRouteVoiceLabel.Text = fl["audioVoice"];
            sv.TxtRouteAlertsLabel.Text = fl["audioAlerts"];

            ApplySliderMuteState(sv.SldMixerMaster, sv.BtnStepMasterMinus, sv.BtnStepMasterPlus, sv.TxtMixerMasterVal, sv.BtnMuteMaster, cfg.AudioMasterVolumePercent, cfg.AudioMasterMuted);
            ApplySliderMuteState(sv.SldMixerRadio, sv.BtnStepMixerRadioMinus, sv.BtnStepMixerRadioPlus, sv.TxtMixerRadioVal, sv.BtnMuteRadio, cfg.RadioVolumePercent, cfg.AudioRadioMuted);
            ApplySliderMuteState(sv.SldMixerVoice, sv.BtnStepVoiceMinus, sv.BtnStepVoicePlus, sv.TxtMixerVoiceVal, sv.BtnMuteVoice, cfg.AudioVoiceVolumePercent, cfg.AudioVoiceMuted);
            ApplySliderMuteState(sv.SldMixerAlerts, sv.BtnStepAlertsMinus, sv.BtnStepAlertsPlus, sv.TxtMixerAlertsVal, sv.BtnMuteAlerts, cfg.AlertSoundVolumePercent, cfg.AudioAlertsMuted);
            ApplySliderMuteState(sv.SldAlertSoundVolume, sv.BtnStepAlertVolMinus, sv.BtnStepAlertVolPlus, sv.TxtAlertSoundVolume, sv.BtnMuteAlertSoundVolume, cfg.AlertSoundVolumePercent, cfg.AudioAlertsMuted);

            sv.CmbVoiceDspMode.SelectedValue = AudioPlaybackHelper.NormalizeVoiceDspMode(cfg.AudioVoiceDspMode);

            RefreshAudioOutputDevicesUi(forceReload: false);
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
        bool muted,
        bool updateSliderValue = true)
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
            if (updateSliderValue)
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

    internal void SldAudioMixer_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents || _configService is null || sender is not FrameworkElement el || el.Tag is not string channel)
            return;

        var cfg = _configService.Current;
        var sv = _settingsView;
        int val = Math.Clamp((int)Math.Round(e.NewValue), 0, 100);
        lock (ConfigService.StateSyncRoot)
        {
            switch (channel)
            {
                case "master":
                    if (cfg.AudioMasterMuted) return;
                    cfg.AudioMasterVolumePercent = val;
                    break;
                case "radio":
                    if (cfg.AudioRadioMuted) return;
                    _lastRadioVolumeAdjustTick = Environment.TickCount64;
                    break;
                case "voice":
                    if (cfg.AudioVoiceMuted) return;
                    cfg.AudioVoiceVolumePercent = val;
                    break;
                case "alerts":
                    if (cfg.AudioAlertsMuted) return;
                    cfg.AlertSoundVolumePercent = val;
                    break;
            }
        }
        switch (channel)
        {
            case "master":
                if (sv is not null) sv.TxtMixerMasterVal.Text = $"{val} %";
                _cockpitRadio?.RefreshMixerGain();
                break;
            case "radio":
                if (sv is not null) sv.TxtMixerRadioVal.Text = $"{val} %";
                if (ViewActivity.TxtRadioVolumeVal is not null) ViewActivity.TxtRadioVolumeVal.Text = $"{val} %";
                _cockpitRadio?.SetVolumePercent(val);
                break;
            case "voice":
                if (sv is not null) sv.TxtMixerVoiceVal.Text = $"{val} %";
                break;
            case "alerts":
                bool prevAlertsSuppress = _suppressEvents;
                _suppressEvents = true;
                try
                {
                    if (sv is not null)
                    {
                        sv.TxtMixerAlertsVal.Text = $"{val} %";
                        sv.SldAlertSoundVolume.Value = val;
                        sv.TxtAlertSoundVolume.Text = $"{val} %";
                    }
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

    internal void BtnMuteAudioChannel_Click(object sender, RoutedEventArgs e)
    {
        if (_configService is null || sender is not FrameworkElement el || el.Tag is not string channel)
            return;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            switch (channel)
            {
                case "master": cfg.AudioMasterMuted = !cfg.AudioMasterMuted; break;
                case "radio": cfg.AudioRadioMuted = !cfg.AudioRadioMuted; break;
                case "voice": cfg.AudioVoiceMuted = !cfg.AudioVoiceMuted; break;
                case "alerts": cfg.AudioAlertsMuted = !cfg.AudioAlertsMuted; break;
            }
        }
        TrySaveConfig("Audio Mute Channel");
        _cockpitRadio?.RefreshMixerGain();
        RefreshAudioMixerUi();
        ObserveBackgroundTask("Audio Mute Broadcast", _webServer.BroadcastStateAsync());
    }

    internal void CmbVoiceDspMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || _configService is null || _settingsView is not { } sv || sv.CmbVoiceDspMode.SelectedValue is not string mode)
            return;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.AudioVoiceDspMode = AudioPlaybackHelper.NormalizeVoiceDspMode(mode);
        TrySaveConfig("Voice DSP Mode");
        ObserveBackgroundTask("Voice DSP Broadcast", _webServer.BroadcastStateAsync());
    }

    internal void ChkAudioSfxOptions_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _configService is null || _settingsView is not { } sv)
            return;
        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.AudioRogerBeepEnabled = sv.ChkAudioRogerBeep.IsChecked == true;
            _configService.Current.AudioDeckClickEnabled = sv.ChkAudioDeckClick.IsChecked == true;
        }
        TrySaveConfig("Audio SFX Options");
        ObserveBackgroundTask("Audio SFX Broadcast", _webServer.BroadcastStateAsync());
    }

    internal void CmbAudioDevice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || _configService is null || sender is not System.Windows.Controls.ComboBox cmb || cmb.Tag is not string channel)
            return;
        string devId = cmb.SelectedValue as string ?? "";
        lock (ConfigService.StateSyncRoot)
        {
            switch (channel)
            {
                case "radio": _configService.Current.AudioRadioOutputDeviceId = devId; break;
                case "voice": _configService.Current.AudioVoiceOutputDeviceId = devId; break;
                case "alerts": _configService.Current.AudioAlertsOutputDeviceId = devId; break;
                case "haptics": _configService.Current.HapticOutputDeviceId = devId; break;
            }
        }
        TrySaveConfig("Audio Output Device");
        ObserveBackgroundTask("Audio Device Broadcast", _webServer.BroadcastStateAsync());
    }

    private void RefreshCockpitRadioPresetsUi()
    {
        if (ViewActivity.RadioPresetsPanel is null || _cockpitRadio is null)
            return;

        var presets = _cockpitRadio.GetPresetStations();
        string curId = _cockpitRadio.GetStatus().StationId;
        var sigSb = new System.Text.StringBuilder(_uiLanguage).Append('|').Append(curId);
        for (int i = 0; i < presets.Count; i++)
            sigSb.Append('|').Append(presets[i].Id);
        string sig = sigSb.ToString();
        if (string.Equals(sig, _lastRadioPresetsSig, StringComparison.Ordinal) && ViewActivity.RadioPresetsPanel.Children.Count == presets.Count)
            return;
        _lastRadioPresetsSig = sig;

        ViewActivity.RadioPresetsPanel.Children.Clear();
        for (int i = 0; i < presets.Count; i++)
        {
            var st = presets[i];
            bool isCurrent = string.Equals(st.Id, curId, StringComparison.OrdinalIgnoreCase);
            string shortName = st.Name.Length > 18 ? st.Name[..17] + "…" : st.Name;
            var btn = new System.Windows.Controls.Button
            {
                Content = $"CH {i + 1} · {shortName}",
                Tag = st.Id,
                MinHeight = 38,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 6),
                ToolTip = $"{_cockpitRadio.GetFrequencyMhz(st.Id)} MHz · {st.Name}"
            };
            btn.SetResourceReference(StyleProperty, "HudButtonStyle");
            if (isCurrent)
            {
                btn.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, "HudAccentBrush");
                btn.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "HudAccentBrush");
            }
            btn.Click += BtnRadioPreset_Click;
            ViewActivity.RadioPresetsPanel.Children.Add(btn);
        }
    }

    private void RefreshCockpitRadioUi(RadioStatusSnapshot status)
    {
        var fl = FlightTranslations.ForLanguage(_uiLanguage);
        if (ViewActivity.TxtRadioTitle is not null) ViewActivity.TxtRadioTitle.Text = $"📻 {fl["radioTitle"]}";
        if (ViewActivity.TxtRadioFreq is not null) ViewActivity.TxtRadioFreq.Text = $"{status.FrequencyMhz} MHz";
        if (ViewActivity.TxtRadioDspLabel is not null) ViewActivity.TxtRadioDspLabel.Text = fl["radioDspLabel"];
        if (ViewActivity.CbiRadioDspHifi is not null) ViewActivity.CbiRadioDspHifi.Content = fl["radioDspHifi"];
        if (ViewActivity.CbiRadioDspCockpit is not null) ViewActivity.CbiRadioDspCockpit.Content = fl["radioDspCockpit"];
        if (ViewActivity.CbiRadioDspComms is not null) ViewActivity.CbiRadioDspComms.Content = fl["radioDspComms"];
        if (ViewActivity.TxtRadioSleepLabel is not null) ViewActivity.TxtRadioSleepLabel.Text = fl["radioSleepLabel"];
        if (ViewActivity.CbiRadioSleepOff is not null) ViewActivity.CbiRadioSleepOff.Content = fl["radioSleepOff"];
        if (ViewActivity.ChkRadioSquelch is not null) ViewActivity.ChkRadioSquelch.Content = fl["radioSquelch"];
        if (ViewActivity.ChkRadioCombatDuck is not null) ViewActivity.ChkRadioCombatDuck.Content = fl["radioCombatDuck"];
        if (ViewActivity.ChkRadioWitchspaceStatic is not null) ViewActivity.ChkRadioWitchspaceStatic.Content = fl["radioWitchspaceStatic"];
        if (ViewActivity.ChkRadioAutoContext is not null) ViewActivity.ChkRadioAutoContext.Content = fl["radioAutoContext"];
        if (ViewActivity.BtnRadioPrev is not null) ViewActivity.BtnRadioPrev.ToolTip = fl["radioPrevTooltip"];
        if (ViewActivity.BtnRadioNext is not null) ViewActivity.BtnRadioNext.ToolTip = fl["radioNextTooltip"];
        if (ViewActivity.BtnRadioFavorite is not null)
        {
            ViewActivity.BtnRadioFavorite.Content = status.IsFavorite ? "★" : "☆";
            ViewActivity.BtnRadioFavorite.ToolTip = fl["radioFavoriteTooltip"];
        }

        if (ViewActivity.TxtRadioSignalBadge is not null)
        {
            string sigTxt = status.SignalState switch
            {
                "locked" => $"● {fl["radioSignalLocked"]}",
                "connecting" => $"◌ {fl["radioSignalConnecting"]}",
                "reconnecting" => $"◌ {fl["radioSignalReconnecting"]}",
                "error" => $"▲ {fl["radioSignalError"]}",
                _ => $"● {fl["radioSignalStandby"]}"
            };
            ViewActivity.TxtRadioSignalBadge.Text = sigTxt;
            string brushKey = status.SignalState switch
            {
                "locked" => "HudOkBrush",
                "connecting" or "reconnecting" => "HudSecondaryBrush",
                "error" => "HudDangerBrush",
                _ => "HudMutedBrush"
            };
            ViewActivity.TxtRadioSignalBadge.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
            ViewActivity.RadioSignalBadgeBorder?.SetResourceReference(Border.BorderBrushProperty, brushKey);
        }

        if (ViewActivity.TxtRadioNowPlaying is not null)
        {
            ViewActivity.TxtRadioNowPlaying.Text = !string.IsNullOrWhiteSpace(status.NowPlaying)
                ? $"♪ {status.NowPlaying}"
                : (status.IsPlaying ? $"♪ {status.StationName} · {fl["radioNowPlayingNone"]}" : $"♪ {fl["radioNowPlayingNone"]}");
        }

        if (ViewActivity.BtnRadioPlayStop is not null)
            ViewActivity.BtnRadioPlayStop.Content = IsRadioActiveOrConnecting(status) ? fl["radioStopBtn"] : fl["radioPlayBtn"];

        string sleepSuffix = status.SleepTimerRemainingMinutes > 0 ? $" · ⏱ {status.SleepTimerRemainingMinutes} min" : "";
        if (ViewActivity.TxtRadioStatus is not null)
            ViewActivity.TxtRadioStatus.Text = (status.IsDucked ? $"{status.StatusMessage} {fl["radioDuckedSuffix"]}" : status.StatusMessage) + sleepSuffix;

        if (ViewActivity.CmbRadioStation is not null && !string.IsNullOrWhiteSpace(status.StationId))
        {
            bool prev = _suppressEvents;
            _suppressEvents = true;
            try { ViewActivity.CmbRadioStation.SelectedValue = status.StationId; }
            finally { _suppressEvents = prev; }
        }
        {
            bool prevOpts = _suppressEvents;
            _suppressEvents = true;
            try
            {
                var cfgOpts = _configService.Current;
                if (ViewActivity.CmbRadioDspMode is not null)
                    ViewActivity.CmbRadioDspMode.SelectedValue = CockpitRadioService.NormalizeDspMode(status.DspMode);
                if (ViewActivity.ChkRadioAutoDuck is not null)
                    ViewActivity.ChkRadioAutoDuck.IsChecked = cfgOpts.RadioAutoDuckEnabled;
                if (ViewActivity.ChkRadioSquelch is not null)
                    ViewActivity.ChkRadioSquelch.IsChecked = cfgOpts.RadioSquelchEnabled;
                if (ViewActivity.ChkRadioCombatDuck is not null)
                    ViewActivity.ChkRadioCombatDuck.IsChecked = cfgOpts.RadioCombatDuckEnabled;
                if (ViewActivity.ChkRadioWitchspaceStatic is not null)
                    ViewActivity.ChkRadioWitchspaceStatic.IsChecked = cfgOpts.RadioWitchspaceStaticEnabled;
                if (ViewActivity.ChkRadioAutoContext is not null)
                    ViewActivity.ChkRadioAutoContext.IsChecked = cfgOpts.RadioAutoContextEnabled;
            }
            finally
            {
                _suppressEvents = prevOpts;
            }
        }
        if (ViewActivity.CmbRadioSleepTimer is not null && status.SleepTimerRemainingMinutes == 0 && ViewActivity.CmbRadioSleepTimer.SelectedIndex != 0)
        {
            bool prev = _suppressEvents;
            _suppressEvents = true;
            try { ViewActivity.CmbRadioSleepTimer.SelectedIndex = 0; }
            finally { _suppressEvents = prev; }
        }
        if (ViewActivity.SldRadioVolume is not null)
        {
            bool prev = _suppressEvents;
            _suppressEvents = true;
            try
            {
                bool recentAdjust = Environment.TickCount64 - _lastRadioVolumeAdjustTick < 250;
                bool skipPanelWrite = recentAdjust || ViewActivity.SldRadioVolume.IsMouseCaptureWithin || ViewActivity.SldRadioVolume.AreAnyTouchesCapturedWithin;
                ApplySliderMuteState(ViewActivity.SldRadioVolume, ViewActivity.BtnStepRadioMinus, ViewActivity.BtnStepRadioPlus, ViewActivity.TxtRadioVolumeVal, ViewActivity.BtnMuteRadioPanel, status.VolumePercent, _configService.Current.AudioRadioMuted, updateSliderValue: !skipPanelWrite);
                var sv = _settingsView;
                bool skipMixerWrite = sv?.SldMixerRadio is not null && (recentAdjust || sv.SldMixerRadio.IsMouseCaptureWithin || sv.SldMixerRadio.AreAnyTouchesCapturedWithin);
                ApplySliderMuteState(sv?.SldMixerRadio, sv?.BtnStepMixerRadioMinus, sv?.BtnStepMixerRadioPlus, sv?.TxtMixerRadioVal, sv?.BtnMuteRadio, status.VolumePercent, _configService.Current.AudioRadioMuted, updateSliderValue: !skipMixerWrite);
            }
            finally
            {
                _suppressEvents = prev;
            }
        }

        RefreshCockpitRadioPresetsUi();
        ViewActivity.RadioSpectrumVisualizer?.SetState(
            status.IsPlaying,
            status.IsDucked,
            status.IsPlaying ? (status.IsDucked ? fl["vizDucked"] : fl["vizOnAir"]) : fl["vizStandby"],
            status.IsPlaying ? (!string.IsNullOrWhiteSpace(status.NowPlaying) ? status.NowPlaying : status.StationName) : fl["vizNoStream"],
            status.VolumePercent / 100.0);
    }

    private void UpdateAiAudioVisualizer(bool isSpeaking)
    {
        if (_isExplicitExit || Dispatcher.HasShutdownStarted)
            return;
        var fl = FlightTranslations.ForLanguage(_uiLanguage);
        bool micActive = _isRecordingAiVoice || _aiHandsFreeActive;
        ViewActivity.AiAudioVisualizer?.SetState(
            isSpeaking || micActive,
            isDucked: false,
            beaconLabel: isSpeaking ? fl["vizCovasTx"] : (micActive ? fl["vizListening"] : fl["vizStandby"]),
            subtitle: isSpeaking ? fl["vizVoiceActive"] : (micActive ? fl["vizMicActive"] : fl["vizCovasReady"]),
            volume01: 0.82);
    }

    private void UpdateAvionicsVisuals(ShipState s)
    {
        var fl = FlightTranslations.ForLanguage(_uiLanguage);
        var vitalsKey = (s.HasHullTelemetry, s.HullHealth, s.ShieldsUp, s.FuelMain, s.FuelMax, s.CargoUsed, s.CargoCapacity, s.InSRV, s.OnFoot, _uiLanguage);
        if (_lastAvionicsVitalsKey != vitalsKey)
        {
            _lastAvionicsVitalsKey = vitalsKey;
            double hullPct = s.HasHullTelemetry && double.IsFinite(s.HullHealth)
                ? Math.Clamp(s.HullHealth, 0, 100)
                : 0;
            double fuelPct = double.IsFinite(s.FuelMain) && double.IsFinite(s.FuelMax) && s.FuelMax > 0
                ? Math.Clamp(s.FuelMain / s.FuelMax * 100.0, 0, 100)
                : 0;
            double cargoPct = s.CargoCapacity > 0 ? Math.Clamp(s.CargoUsed / (double)s.CargoCapacity * 100.0, 0, 100) : 0;
            string modeTag = s.InSRV ? "SRV" : (s.OnFoot ? "FOOT" : "SHIP");
            string fuelLbl = double.IsFinite(s.FuelMain) && double.IsFinite(s.FuelMax) && s.FuelMax > 0
                ? $"{s.FuelMain.ToString("0.#", UiCulture)}/{s.FuelMax.ToString("0.#", UiCulture)}t"
                : "---";
            string cargoLbl = s.CargoCapacity > 0 ? $"{s.CargoUsed}/{s.CargoCapacity}t" : $"{s.CargoUsed}t";

            DashVitalsGauge?.Update(hullPct, s.ShieldsUp, fuelPct, cargoPct, modeTag, fuelLbl, cargoLbl, fl);
            FlightVitalsGauge?.Update(hullPct, s.ShieldsUp, fuelPct, cargoPct, modeTag, fuelLbl, cargoLbl, fl);
        }

        var annKey = (s.RawFlags, _uiLanguage);
        if (_lastAvionicsAnnKey != annKey)
        {
            _lastAvionicsAnnKey = annKey;
            FlightAnnunciatorPanel?.Update(s, fl, _uiLanguage);
        }

        if (!ReferenceEquals(s.NavRoute, _lastAvionicsRouteRef) || !string.Equals(_uiLanguage, _lastAvionicsRouteLang, StringComparison.Ordinal))
        {
            _lastAvionicsRouteRef = s.NavRoute;
            _lastAvionicsRouteLang = _uiLanguage;
            ViewNavigation.RouteFlightStrip?.Update(s.NavRoute, fl);
        }

        if (ViewNavigation.BgsInfluenceBar is not null && !ReferenceEquals(s.SystemFactions, _lastAvionicsBgsRef))
        {
            _lastAvionicsBgsRef = s.SystemFactions;
            _avionicsBgsSegs.Clear();
            if (s.SystemFactions is { Count: > 0 } factions)
            {
                // Top 6 positive-influence factions via insertion into small list (zero LINQ allocations per tick)
                for (int i = 0; i < factions.Count; i++)
                {
                    var f = factions[i];
                    if (f.InfluencePercent <= 0) continue;
                    int insertIdx = _avionicsBgsSegs.Count;
                    while (insertIdx > 0 && _avionicsBgsSegs[insertIdx - 1].Value < f.InfluencePercent)
                        insertIdx--;
                    if (insertIdx < 6)
                    {
                        _avionicsBgsSegs.Insert(insertIdx, (f.Name, f.InfluencePercent, null));
                        if (_avionicsBgsSegs.Count > 6)
                            _avionicsBgsSegs.RemoveAt(6);
                    }
                }
            }
            ViewNavigation.BgsInfluenceBar.Update(_avionicsBgsSegs, totalOverride: 100.0);
        }

        if (ViewOperations.MiningRefinedBar is not null && !ReferenceEquals(s.MiningSession?.RefinedByMineral, _lastAvionicsMiningRef))
        {
            _lastAvionicsMiningRef = s.MiningSession?.RefinedByMineral;
            _avionicsMiningSegs.Clear();
            if (_lastAvionicsMiningRef is { Count: > 0 } minerals)
            {
                for (int i = 0; i < minerals.Count; i++)
                {
                    var m = minerals[i];
                    if (m.Tons <= 0) continue;
                    double tons = m.Tons;
                    int insertIdx = _avionicsMiningSegs.Count;
                    while (insertIdx > 0 && _avionicsMiningSegs[insertIdx - 1].Value < tons)
                        insertIdx--;
                    if (insertIdx < 6)
                    {
                        _avionicsMiningSegs.Insert(insertIdx, (m.Mineral, tons, null));
                        if (_avionicsMiningSegs.Count > 6)
                            _avionicsMiningSegs.RemoveAt(6);
                    }
                }
            }
            ViewOperations.MiningRefinedBar.Update(_avionicsMiningSegs);
        }

        var res = s.Colonisation?.Resources;
        if (ViewOperations.ColonisationProgressBar is not null &&
            (!ReferenceEquals(res, _lastAvionicsColRef) || !string.Equals(_uiLanguage, _lastAvionicsColLang, StringComparison.Ordinal)))
        {
            _lastAvionicsColRef = res;
            _lastAvionicsColLang = _uiLanguage;
            _avionicsColSegs.Clear();
            if (res is { Count: > 0 })
            {
                double req = 0;
                double prov = 0;
                for (int i = 0; i < res.Count; i++)
                {
                    var r = res[i];
                    if (r.RequiredAmount > 0)
                    {
                        req += r.RequiredAmount;
                        if (r.ProvidedAmount > 0)
                            prov += Math.Min(r.ProvidedAmount, r.RequiredAmount);
                    }
                }
                _avionicsColSegs.Add((fl["colonisationDelivered"], prov, System.Windows.Media.Color.FromRgb(0, 230, 118)));
                ViewOperations.ColonisationProgressBar.Update(_avionicsColSegs, totalOverride: Math.Max(req, 1));
            }
            else
            {
                ViewOperations.ColonisationProgressBar.Update(_avionicsColSegs);
            }
        }

        if (ViewInventory.CargoHoldBar is not null &&
            (!ReferenceEquals(s.CargoInventory, _lastAvionicsCargoRef) || s.CargoCapacity != _lastAvionicsCargoCap))
        {
            _lastAvionicsCargoRef = s.CargoInventory;
            _lastAvionicsCargoCap = s.CargoCapacity;
            _avionicsCargoSegs.Clear();
            if (s.CargoInventory is { Count: > 0 } cargo)
            {
                for (int i = 0; i < cargo.Count; i++)
                {
                    var c = cargo[i];
                    if (c.Count <= 0) continue;
                    double count = c.Count;
                    int insertIdx = _avionicsCargoSegs.Count;
                    while (insertIdx > 0 && _avionicsCargoSegs[insertIdx - 1].Value < count)
                        insertIdx--;
                    if (insertIdx < 6)
                    {
                        string label = string.IsNullOrWhiteSpace(c.DisplayName) ? c.Name : c.DisplayName;
                        _avionicsCargoSegs.Insert(insertIdx, (label, count, null));
                        if (_avionicsCargoSegs.Count > 6)
                            _avionicsCargoSegs.RemoveAt(6);
                    }
                }
            }
            ViewInventory.CargoHoldBar.Update(_avionicsCargoSegs, totalOverride: s.CargoCapacity > 0 ? s.CargoCapacity : (double?)null);
        }
    }

    internal async void CmbRadioStation_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        await RunUiAsync("Cockpit Radio Station", async () =>
        {
            if (_suppressEvents || _cockpitRadio is null || ViewActivity.CmbRadioStation?.SelectedValue is not string stationId)
                return;
            if (IsRadioActiveOrConnecting(_cockpitRadio.GetStatus()))
                await _cockpitRadio.PlayAsync(stationId);
            else
                _cockpitRadio.SelectStation(stationId);
            await _webServer.BroadcastStateAsync();
        });

    internal async void BtnRadioPlayStop_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Cockpit Radio Play/Stop", async () =>
        {
            if (_cockpitRadio is null)
                return;
            if (IsRadioActiveOrConnecting(_cockpitRadio.GetStatus()))
            {
                _cockpitRadio.Stop();
            }
            else
            {
                string? stationId = ViewActivity.CmbRadioStation?.SelectedValue as string;
                await _cockpitRadio.PlayAsync(stationId);
            }
            await _webServer.BroadcastStateAsync();
        });

    private long _lastRadioVolumeAdjustTick;

    internal void SldRadioVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents || _cockpitRadio is null || _configService.Current.AudioRadioMuted)
            return;
        _lastRadioVolumeAdjustTick = Environment.TickCount64;
        int vol = Math.Clamp((int)Math.Round(e.NewValue), 0, 100);
        if (ViewActivity.TxtRadioVolumeVal is not null) ViewActivity.TxtRadioVolumeVal.Text = $"{vol} %";
        if (_settingsView is { } sv) sv.TxtMixerRadioVal.Text = $"{vol} %";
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
        if (_isExplicitExit || Dispatcher.HasShutdownStarted)
            return;
        TrySaveConfig("Radio Volume");
        ObserveBackgroundTask("Radio Volume Broadcast", _webServer.BroadcastStateAsync());
    }

    internal void ChkRadioAutoDuck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _configService is null || ViewActivity.ChkRadioAutoDuck is null)
            return;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.RadioAutoDuckEnabled = ViewActivity.ChkRadioAutoDuck.IsChecked == true;
        TrySaveConfig("Radio Auto-Duck");
        _cockpitRadio?.RefreshDuckingState();
        ObserveBackgroundTask("Radio Auto-Duck Broadcast", _webServer.BroadcastStateAsync());
    }

    internal void ChkRadioOptions_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _configService is null)
            return;
        lock (ConfigService.StateSyncRoot)
        {
            if (ViewActivity.ChkRadioSquelch is not null) _configService.Current.RadioSquelchEnabled = ViewActivity.ChkRadioSquelch.IsChecked == true;
            if (ViewActivity.ChkRadioCombatDuck is not null) _configService.Current.RadioCombatDuckEnabled = ViewActivity.ChkRadioCombatDuck.IsChecked == true;
            if (ViewActivity.ChkRadioWitchspaceStatic is not null) _configService.Current.RadioWitchspaceStaticEnabled = ViewActivity.ChkRadioWitchspaceStatic.IsChecked == true;
            if (ViewActivity.ChkRadioAutoContext is not null) _configService.Current.RadioAutoContextEnabled = ViewActivity.ChkRadioAutoContext.IsChecked == true;
        }
        TrySaveConfig("Radio Options");
        _cockpitRadio?.RefreshDuckingState();
        ObserveBackgroundTask("Radio Options Broadcast", _webServer.BroadcastStateAsync());
    }

    internal async void BtnRadioPrev_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Cockpit Radio Prev", async () =>
        {
            if (_cockpitRadio is null) return;
            await _cockpitRadio.PlayPreviousAsync();
            await _webServer.BroadcastStateAsync();
        });

    internal async void BtnRadioNext_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Cockpit Radio Next", async () =>
        {
            if (_cockpitRadio is null) return;
            await _cockpitRadio.PlayNextAsync();
            await _webServer.BroadcastStateAsync();
        });

    internal async void BtnRadioFavorite_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Cockpit Radio Favorite", async () =>
        {
            if (_cockpitRadio is null) return;
            string? stationId = ViewActivity.CmbRadioStation?.SelectedValue as string;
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

    internal void CmbRadioDspMode_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        RunUi("Radio DSP Mode", () =>
        {
            if (_suppressEvents || _cockpitRadio is null || ViewActivity.CmbRadioDspMode?.SelectedValue is not string mode)
                return;
            _cockpitRadio.SetDspMode(mode);
            ObserveBackgroundTask("Radio DSP Broadcast", _webServer.BroadcastStateAsync());
        });

    internal void CmbRadioSleepTimer_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || _cockpitRadio is null || ViewActivity.CmbRadioSleepTimer?.SelectedValue is not string raw || !int.TryParse(raw, out int mins))
            return;
        _cockpitRadio.SetSleepTimerMinutes(mins);
        ObserveBackgroundTask("Radio Sleep Timer Broadcast", _webServer.BroadcastStateAsync());
    }
}

