// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        UI/MainWindow.AudioAndRadio.cs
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

    /// <summary>
    /// Refreshes the Cockpit Radio station list, DSP presets, mixer sliders, and active stream status.
    /// </summary>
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
}
