// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/MainWindow/MainWindow.AiCopilot.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: COVAS AI copilot UI handlers, push-to-talk audio capture, and hands-free VAD.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Documents;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using HUDnopy.Models;
using HUDnopy.Services;
using HUDnopy.UI.Views;
using HUDnopy.Localization;

namespace HUDnopy;

/// <summary>
/// COVAS AI copilot UI handlers, push-to-talk audio capture, and hands-free VAD.
/// </summary>
public partial class MainWindow
{
    // =========================================================================
    // AI Copilot (COVAS) — Configuration and Chat (Phase 1)
    // =========================================================================

    internal void ChkEnableAiCopilot_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents) return;
        bool enabled = sv.ChkEnableAiCopilot.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableAiCopilot = enabled;
        TrySaveConfig("Toggle AI Copilot");
        if (!enabled)
        {
            Interlocked.Increment(ref _chatGeneration);
            try { _activeAiTurnCts?.Cancel(); } catch { }
            _aiCopilot.CancelAllActiveRequests();
            if (_aiStreamLineOpen)
                CloseAiStreamLine();
            _aiStreamUiFlushTimer?.Stop();
            _aiStreamUiDirty = false;
            StopAiHandsFree();
            CleanupAiVoiceRecorder();
            UnregisterGlobalPttHotkey();
        }
        else
        {
            RegisterGlobalPttHotkey();
        }
        UpdateAiConfigVisibility();
        ObserveBackgroundTask("AI Copilot Toggle Broadcast", _webServer.BroadcastStateAsync());
    }

    internal void CmbAiActiveProvider_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || _configService is null) return;
        if (sv.CmbAiActiveProvider.SelectedValue is string provider)
        {
            lock (ConfigService.StateSyncRoot)
                _configService.Current.AiActiveProvider = provider;
            TrySaveConfig("AI Provider");
            UpdateAiConfigVisibility();
        }
    }

    internal void CmbAiPersonality_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || _configService is null) return;
        if (sv.CmbAiPersonality.SelectedValue is string personality)
        {
            lock (ConfigService.StateSyncRoot)
                _configService.Current.AiPersonality = personality;
            TrySaveConfig("AI Personality");
            UpdateAiConfigVisibility();
        }
    }

    internal void CmbAiVerbosity_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || _configService is null) return;
        if (sv.CmbAiVerbosity.SelectedValue is string verbosity)
        {
            lock (ConfigService.StateSyncRoot)
                _configService.Current.AiVerbosity = verbosity;
            TrySaveConfig("AI Verbosity");
        }
    }

    internal void CmbAiThinkingMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || _configService is null) return;
        if (sv.CmbAiThinkingMode.SelectedValue is string mode)
        {
            lock (ConfigService.StateSyncRoot)
                _configService.Current.AiThinkingMode = mode;
            TrySaveConfig("AI Thinking Mode");
        }
    }

    internal void ChkAiRequireWakeWord_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || _configService is null) return;
        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.AiRequireWakeWord = sv.ChkAiRequireWakeWord.IsChecked == true;
            _configService.Current.AiWakeWord = string.IsNullOrWhiteSpace(sv.TxtAiWakeWord?.Text) ? "COVAS" : sv.TxtAiWakeWord.Text.Trim();
        }
        TrySaveConfig("AI Wake Word");
        if (_webServer is not null)
            ObserveBackgroundTask("AI Wake Word Broadcast", _webServer.BroadcastStateAsync());
    }

    internal void ChkAiWakeWordFollowUp_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || _configService is null || sv.ChkAiWakeWordFollowUp is null) return;
        bool enabled = sv.ChkAiWakeWordFollowUp.IsChecked == true;
        _configService.Current.AiWakeWordFollowUpEnabled = enabled;
        if (sv.AiWakeWordFollowUpPanel is not null)
            sv.AiWakeWordFollowUpPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (!enabled)
            _aiCopilot.ClearWakeWordFollowUpWindow();
        TrySaveConfig("AI Wake Follow-Up");
        if (_webServer is not null)
            ObserveBackgroundTask("AI Follow-Up Broadcast", _webServer.BroadcastStateAsync());
    }

    internal void SldAiWakeWordFollowUpSeconds_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_settingsView is not { } sv) return;
        int secs = Math.Clamp((int)Math.Round(e.NewValue), 5, 60);
        if (sv.TxtAiWakeWordFollowUpValue is not null)
            sv.TxtAiWakeWordFollowUpValue.Text = $"{secs} s";
        if (_suppressEvents || _configService is null) return;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.AiWakeWordFollowUpSeconds = secs;
        ScheduleDebouncedConfigSave("AI Wake Follow-Up Seconds");
        if (_webServer is not null)
            ObserveBackgroundTask("AI Follow-Up Secs Broadcast", _webServer.BroadcastStateAsync());
    }

    internal void ChkAiPttAutoStop_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || _configService is null || sv.ChkAiPttAutoStop is null) return;
        bool pttAutoStop = sv.ChkAiPttAutoStop.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.AiPttAutoStopOnSilence = pttAutoStop;
        TrySaveConfig("AI PTT Auto-Stop");
    }

    internal void ChkAiAutoDisableWhenNoMic_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || _configService is null || sv.ChkAiAutoDisableWhenNoMic is null) return;
        bool autoDisableNoMic = sv.ChkAiAutoDisableWhenNoMic.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.AiAutoDisableWhenNoMic = autoDisableNoMic;
        TrySaveConfig("AI Auto-Disable No Mic");
        RefreshMicrophoneAvailabilityUi();
        if (_webServer is not null)
            ObserveBackgroundTask("AI No-Mic Broadcast", _webServer.BroadcastStateAsync());
    }

    internal void BtnClearAiMemory_Click(object sender, RoutedEventArgs e)
    {
        lock (ConfigService.StateSyncRoot)
            _configService.Current.AiCommanderMemory?.Clear();
        TrySaveConfig("Clear AI Memory");
        RefreshAiMemoryPreview();
        string clearedMsg = SettingsTranslations.ForLanguage(_uiLanguage)["aiMemoryCleared"];
        SetStatusBarMessage($"✓ {clearedMsg}");
    }

    internal void ChkAiArrivalBriefing_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || _configService is null) return;
        _configService.Current.AiSystemArrivalBriefing = sv.ChkAiArrivalBriefing.IsChecked == true;
        TrySaveConfig("AI Arrival Briefing");
    }

    internal void ChkAiTacticalOption_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || _configService is null) return;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            cfg.AiTacticalHighGravity = sv.ChkAiTacticalHighGravity?.IsChecked == true;
            cfg.AiTacticalValuableSignals = sv.ChkAiTacticalValuableSignals?.IsChecked == true;
            cfg.AiTacticalMiningProspector = sv.ChkAiTacticalMiningProspector?.IsChecked == true;
            cfg.AiTacticalRadioChatter = sv.ChkAiTacticalRadioChatter?.IsChecked == true;
            cfg.AiApproachBriefing = sv.ChkAiApproachBriefing?.IsChecked == true;
            cfg.AiChatterUseCommsDsp = sv.ChkAiChatterUseCommsDsp?.IsChecked == true;
            cfg.AiVoiceMacrosEnabled = sv.ChkAiVoiceMacrosEnabled?.IsChecked == true;
        }
        TrySaveConfig("AI Tactical Options");
        RefreshAiSummaryLabels();
    }

    private void RefreshAiSummaryLabels()
    {
        if (_settingsView is not { } sv || _configService is null) return;
        if (sv.LblExpAiTactical is not null)
        {
            var cfg = _configService.Current;
            var t = SettingsTranslations.ForLanguage(_uiLanguage);
            int count = (cfg.AiTacticalHighGravity ? 1 : 0) + (cfg.AiTacticalValuableSignals ? 1 : 0) +
                        (cfg.AiTacticalMiningProspector ? 1 : 0) + (cfg.AiTacticalRadioChatter ? 1 : 0) +
                        (cfg.AiApproachBriefing ? 1 : 0) + (cfg.AiChatterUseCommsDsp ? 1 : 0) +
                        (cfg.AiVoiceMacrosEnabled ? 1 : 0);
            sv.LblExpAiTactical.Text = $"{t["aiGroupTactical"]} ({count}/7)";
        }
    }

    private void RefreshAiVoiceMacrosUi()
    {
        if (_settingsView is not { } sv) return;
        if (sv.LstAiVoiceMacros is null || _configService is null)
            return;
        List<VoiceMacroDefinition> macros;
        lock (ConfigService.StateSyncRoot)
        {
            macros = (_configService.Current.AiVoiceMacros ??= VoiceMacroDefinition.CreateDefaults()).ToList();
        }
        sv.LstAiVoiceMacros.ItemsSource = macros
            .Select(static m => $"«{m.TriggerPhrase}» → {m.Steps}{(string.IsNullOrWhiteSpace(m.SpokenConfirmation) ? "" : $" ({m.SpokenConfirmation})")}")
            .ToList();
    }

    internal void BtnAddVoiceMacro_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_configService is null) return;
        string trigger = (sv.TxtVoiceMacroTrigger?.Text ?? "").Trim();
        string rawSteps = (sv.TxtVoiceMacroSteps?.Text ?? "").Trim();
        string confirm = (sv.TxtVoiceMacroConfirm?.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(trigger) || string.IsNullOrWhiteSpace(rawSteps))
            return;

        var (valid, normalizedSteps, error) = InputSimulatorService.ValidateAndNormalizeMacroSteps(rawSteps);
        if (!valid)
        {
            SetStatusBarMessage($"⚠ {error}");
            return;
        }

        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.AiVoiceMacros ??= new List<VoiceMacroDefinition>();
            _configService.Current.AiVoiceMacros.Add(new VoiceMacroDefinition
            {
                TriggerPhrase = trigger,
                Steps = normalizedSteps,
                SpokenConfirmation = confirm
            });
        }
        TrySaveConfig("Add Voice Macro");
        if (sv.TxtVoiceMacroTrigger is not null) sv.TxtVoiceMacroTrigger.Clear();
        if (sv.TxtVoiceMacroSteps is not null) sv.TxtVoiceMacroSteps.Clear();
        if (sv.TxtVoiceMacroConfirm is not null) sv.TxtVoiceMacroConfirm.Clear();
        RefreshAiVoiceMacrosUi();
        if (_webServer is not null)
            ObserveBackgroundTask("Voice Macro Add Broadcast", _webServer.BroadcastStateAsync());
    }

    internal void BtnRemoveVoiceMacro_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_configService is null || sv.LstAiVoiceMacros is null) return;
        int idx = sv.LstAiVoiceMacros.SelectedIndex;
        bool removed = false;
        lock (ConfigService.StateSyncRoot)
        {
            var list = _configService.Current.AiVoiceMacros;
            if (list is not null && idx >= 0 && idx < list.Count)
            {
                list.RemoveAt(idx);
                removed = true;
            }
        }
        if (!removed)
            return;

        TrySaveConfig("Remove Voice Macro");
        RefreshAiVoiceMacrosUi();
        if (_webServer is not null)
            ObserveBackgroundTask("Voice Macro Remove Broadcast", _webServer.BroadcastStateAsync());
    }

    internal void BtnResetVoiceMacros_Click(object sender, RoutedEventArgs e)
    {
        if (_configService is null) return;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.AiVoiceMacros = VoiceMacroDefinition.CreateDefaults();
        TrySaveConfig("Reset Voice Macros");
        RefreshAiVoiceMacrosUi();
        if (_webServer is not null)
            ObserveBackgroundTask("Voice Macro Reset Broadcast", _webServer.BroadcastStateAsync());
    }

    internal void BtnMacroAddAction_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        string? actionId = sv.CmbMacroStepAction?.SelectedValue as string;
        if (string.IsNullOrWhiteSpace(actionId)) return;
        string repeat = sv.CmbMacroStepRepeat?.SelectedValue as string ?? "1";
        string token = repeat is "2" or "3" or "4" ? $"{actionId}*{repeat}" : actionId;
        AppendMacroBuilderToken(sv, token);
    }

    internal void BtnMacroAddDelay_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        string ms = sv.CmbMacroStepDelay?.SelectedValue as string ?? "1000";
        AppendMacroBuilderToken(sv, $"DELAY:{ms}");
    }

    internal void BtnMacroLoadPreset_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv || sv.TxtVoiceMacroSteps is null) return;
        string preset = sv.CmbMacroPreset?.SelectedValue as string ?? "Macro:TakeoffSequence";
        sv.TxtVoiceMacroSteps.Text = preset switch
        {
            "Macro:TakeoffSequence" => "LandingGearToggle, DELAY:2000, ResetPowerDistribution, IncreaseEnginesPower*4, UseBoostJuice",
            "Macro:LandingPrep" => "SetSpeedZero, DELAY:150, LandingGearToggle, DELAY:150, ShipSpotLightToggle",
            "Macro:ExplorationFss" => "SetSpeedZero, DELAY:200, PlayerHUDModeToggle, DELAY:150, ExplorationFSSEnter",
            "Macro:CombatPosture" => "ResetPowerDistribution, IncreaseSystemsPower*2, IncreaseWeaponsPower*2, DeployHardpointToggle",
            "Macro:EscapePosture" => "ResetPowerDistribution, IncreaseSystemsPower*2, IncreaseEnginesPower*2, UseBoostJuice",
            "Macro:SilentEscape" => "ToggleButtonUpInput, DeployHeatSink, UseBoostJuice",
            _ => preset
        };
    }

    internal void BtnTestVoiceMacro_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        string rawSteps = (sv.TxtVoiceMacroSteps?.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(rawSteps) && sv.LstAiVoiceMacros?.SelectedIndex >= 0)
        {
            lock (ConfigService.StateSyncRoot)
            {
                var list = _configService.Current.AiVoiceMacros;
                int idx = sv.LstAiVoiceMacros.SelectedIndex;
                if (list is not null && idx >= 0 && idx < list.Count)
                    rawSteps = list[idx].Steps;
            }
        }
        var (valid, normalized, err) = InputSimulatorService.ValidateAndNormalizeMacroSteps(rawSteps);
        if (!valid)
        {
            SetStatusBarMessage($"⚠ {err}");
            return;
        }
        string cmd = normalized.Contains(',', StringComparison.Ordinal) ? "Seq:" + normalized : normalized;
        ObserveBackgroundTask("Test Timed Macro", RunTestMacroAsync(cmd));
    }

    private async Task RunTestMacroAsync(string cmd)
    {
        try
        {
            var (ok, msg) = await _inputSimulator.ExecuteActionAsync(cmd, _windowLifetimeCts.Token);
            if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                return;
            SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
        }
        catch (OperationCanceledException)
        {
            // Cancelled on shutdown
        }
    }

    internal void BtnStopActiveMacro_Click(object sender, RoutedEventArgs e)
    {
        _inputSimulator.CancelActiveMacro();
        RefreshMacroRunningUi();
    }

    private static void AppendMacroBuilderToken(SettingsView sv, string token)
    {
        if (sv.TxtVoiceMacroSteps is null || string.IsNullOrWhiteSpace(token)) return;
        string cur = sv.TxtVoiceMacroSteps.Text.Trim();
        sv.TxtVoiceMacroSteps.Text = string.IsNullOrEmpty(cur) ? token : $"{cur}, {token}";
    }

    internal void RefreshMacroRunningUi()
    {
        if (_settingsView is { } sv && sv.BtnStopActiveMacro is not null)
            sv.BtnStopActiveMacro.IsEnabled = _inputSimulator.IsMacroRunning;
    }

    internal void RefreshMacroBuilderActions(SettingsView sv)
    {
        if (sv.CmbMacroStepAction is null || _bindingsService is null) return;
        var items = _bindingsService.Bindings
            .Select(b => new FilterOption(b.ActionId, DeckTranslations.Present(b, _uiLanguage).DisplayName))
            .OrderBy(static o => o.Label, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        string prev = sv.CmbMacroStepAction.SelectedValue as string ?? "";
        bool prevSuppress = _suppressEvents;
        _suppressEvents = true;
        try
        {
            sv.CmbMacroStepAction.ItemsSource = items;
            sv.CmbMacroStepAction.SelectedValue = items.Any(o => o.Key == prev)
                ? prev
                : (items.FirstOrDefault()?.Key ?? "");
        }
        finally
        {
            _suppressEvents = prevSuppress;
        }
    }

    internal void ChkAiGlobalPttHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || _configService is null) return;
        bool pttHotkeyEnabled = sv.ChkAiGlobalPttHotkey.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.AiGlobalPttHotkeyEnabled = pttHotkeyEnabled;
        TrySaveConfig("Toggle Global PTT Hotkey");
        RegisterGlobalPttHotkey();
    }

    internal void CmbAiGlobalPttHotkey_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || _configService is null) return;
        if (sv.CmbAiGlobalPttHotkey.SelectedValue is string key)
        {
            lock (ConfigService.StateSyncRoot)
                _configService.Current.AiGlobalPttHotkey = key;
            TrySaveConfig("Change Global PTT Hotkey");
            RegisterGlobalPttHotkey();
        }
    }

    private void RefreshAiMemoryPreview()
    {
        if (_settingsView is not { } sv) return;
        if (sv.TxtAiMemoryPreview is null)
            return;
        List<string>? mem;
        int totalCount;
        lock (ConfigService.StateSyncRoot)
        {
            var list = _configService.Current.AiCommanderMemory;
            totalCount = list?.Count ?? 0;
            mem = totalCount > 0 ? list!.TakeLast(6).ToList() : null;
        }
        if (mem is null || mem.Count == 0)
        {
            sv.TxtAiMemoryPreview.Text = "";
            return;
        }
        sv.TxtAiMemoryPreview.Text = $"🧠 ({totalCount}): " + string.Join(" · ", mem);
    }

    internal void ChkAiSpeakReplies_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents) return;
        _configService.Current.AiSpeakReplies = sv.ChkAiSpeakReplies.IsChecked == true;
        TrySaveConfig("AI Speak Replies");
    }

    internal void ChkAiAllowActions_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents) return;
        bool allowActions = sv.ChkAiAllowActions.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.AiAllowActions = allowActions;
        TrySaveConfig("AI Allow Actions");
    }

    internal void ChkAiDynamicEvents_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents) return;
        bool dynamicEvents = sv.ChkAiDynamicEvents.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.AiDynamicEvents = dynamicEvents;
        TrySaveConfig("AI Dynamic Events");
    }

    private void UpdateAiConfigVisibility()
    {
        if (_settingsView is not { } sv)
            return;

        bool enabled = sv.ChkEnableAiCopilot.IsChecked == true;
        string provider = sv.CmbAiActiveProvider.SelectedValue as string ?? _configService?.Current.AiActiveProvider ?? "ollama";

        sv.AiCopilotOptionsPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        sv.AiOllamaPanel.Visibility = enabled && provider == "ollama" ? Visibility.Visible : Visibility.Collapsed;
        sv.AiGeminiPanel.Visibility = enabled && provider == "gemini" ? Visibility.Visible : Visibility.Collapsed;
        sv.AiOpenAiPanel.Visibility = enabled && provider == "openai" ? Visibility.Visible : Visibility.Collapsed;
        string personality = sv.CmbAiPersonality.SelectedValue as string ?? _configService?.Current.AiPersonality ?? "covas";
        sv.AiCustomPersonalityPanel.Visibility = enabled && personality == "custom" ? Visibility.Visible : Visibility.Collapsed;
        if (ViewActivity.TxtAiProviderBadge is not null && _aiCopilot is not null)
            ViewActivity.TxtAiProviderBadge.Text = _aiCopilot.GetActiveProviderSummary();
        RefreshAiSavingsBadge();
        RefreshActiveCovasProfileUi();
        UpdateAiStatusBadge();
    }

    private (bool Enabled, string RoleKey, string Personality, string VoiceDspMode, bool HasSettingsView)? _lastActiveCovasProfileKey;

    internal void RefreshActiveCovasProfileUi()
    {
        if (_aiCopilot is null) return;
        var prof = _aiCopilot.GetActiveCovasProfile();
        var key = (prof.Enabled, RoleKey: prof.RoleKey ?? "", Personality: prof.Personality ?? "", VoiceDspMode: prof.VoiceDspMode ?? "", HasSettingsView: _settingsView is not null);
        if (_lastActiveCovasProfileKey == key)
            return;
        _lastActiveCovasProfileKey = key;
        if (ViewActivity.TxtAiActiveProfileBadge is not null)
        {
            ViewActivity.TxtAiActiveProfileBadge.Text = prof.Enabled
                ? $"🧭 {key.RoleKey.ToUpperInvariant()} ({key.Personality}/{key.VoiceDspMode})"
                : "";
        }
        if (_settingsView is { } sv && sv.TxtShipProfileDetectedRole is not null)
            sv.TxtShipProfileDetectedRole.Text = key.RoleKey.ToUpperInvariant();
    }

    internal void ChkEnableShipCovasProfiles_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv || _suppressEvents || _configService is null) return;
        bool enabled = sv.ChkEnableShipCovasProfiles?.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableShipCovasProfiles = enabled;
        if (sv.ShipCovasProfilesPanel is not null)
            sv.ShipCovasProfilesPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        TrySaveConfig("Toggle Ship COVAS Profiles");
        RefreshActiveCovasProfileUi();
        if (_webServer is not null)
            ObserveBackgroundTask("Ship Profile Broadcast", _webServer.BroadcastStateAsync());
    }

    internal void CmbShipProfileRole_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingsView is not { } sv || _suppressEvents) return;
        LoadShipCovasRoleFields(sv);
    }

    internal void BtnSaveShipRoleProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv || _configService is null) return;
        string role = sv.CmbShipProfileRole?.SelectedValue as string ?? "combat";
        var profile = ReadShipCovasProfileFields(sv);
        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.ShipRoleCovasProfiles ??= ShipCovasProfile.CreateDefaultRoleProfiles();
            _configService.Current.ShipRoleCovasProfiles[role] = profile;
        }
        TrySaveConfig("Save Role COVAS Profile");
        RefreshActiveCovasProfileUi();
        SetStatusBarMessage($"✓ {role}: {profile.Personality}/{profile.VoiceDspMode}");
        if (_webServer is not null)
            ObserveBackgroundTask("Role Profile Broadcast", _webServer.BroadcastStateAsync());
    }

    internal void BtnSaveCurrentShipProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv || _configService is null) return;
        var st = _fileWatcher.State;
        string key = !string.IsNullOrWhiteSpace(st.ShipName) && st.ShipName != "SIN SEÑAL"
            ? st.ShipName.Trim()
            : (!string.IsNullOrWhiteSpace(st.ShipType) && st.ShipType != "---" ? st.ShipType.Trim() : "");
        if (string.IsNullOrWhiteSpace(key))
        {
            SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["statusNoActiveShip"]}");
            return;
        }
        var profile = ReadShipCovasProfileFields(sv);
        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.ShipSpecificCovasProfiles ??= new Dictionary<string, ShipCovasProfile>(StringComparer.OrdinalIgnoreCase);
            _configService.Current.ShipSpecificCovasProfiles[key] = profile;
        }
        TrySaveConfig("Save Ship COVAS Override");
        RefreshActiveCovasProfileUi();
        SetStatusBarMessage($"✓ {key}: {profile.Personality}/{profile.VoiceDspMode}");
        if (_webServer is not null)
            ObserveBackgroundTask("Ship Override Broadcast", _webServer.BroadcastStateAsync());
    }

    internal void BtnClearCurrentShipProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_configService is null) return;
        var st = _fileWatcher.State;
        bool removed = false;
        lock (ConfigService.StateSyncRoot)
        {
            var dict = _configService.Current.ShipSpecificCovasProfiles;
            if (dict is not null)
            {
                if (!string.IsNullOrWhiteSpace(st.ShipName))
                    removed |= dict.Remove(st.ShipName.Trim());
                if (!string.IsNullOrWhiteSpace(st.ShipType))
                    removed |= dict.Remove(st.ShipType.Trim());
            }
        }
        if (removed)
        {
            TrySaveConfig("Clear Ship COVAS Override");
            RefreshActiveCovasProfileUi();
            if (_settingsView is { } sv) LoadShipCovasRoleFields(sv);
            if (_webServer is not null)
                ObserveBackgroundTask("Clear Ship Override Broadcast", _webServer.BroadcastStateAsync());
        }
    }

    internal void PopulateShipCovasProfileCombos(SettingsView sv)
    {
        if (sv.CmbShipProfilePiperVoice is null) return;
        var t = SettingsTranslations.ForLanguage(_uiLanguage);
        var items = new List<FilterOption> { new("", t["shipProfileInherited"]) };
        foreach (var v in PiperTtsService.Catalog)
            items.Add(new FilterOption(v.Id, v.DisplayName));
        string prev = sv.CmbShipProfilePiperVoice.SelectedValue as string ?? "";
        bool prevSuppress = _suppressEvents;
        _suppressEvents = true;
        try
        {
            sv.CmbShipProfilePiperVoice.ItemsSource = items;
            sv.CmbShipProfilePiperVoice.SelectedValue = items.Any(o => o.Key == prev) ? prev : "";
        }
        finally
        {
            _suppressEvents = prevSuppress;
        }
        if (sv.ShipCovasProfilesPanel is not null)
            sv.ShipCovasProfilesPanel.Visibility = _configService.Current.EnableShipCovasProfiles ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void LoadShipCovasRoleFields(SettingsView sv)
    {
        if (_configService is null) return;
        string role = sv.CmbShipProfileRole?.SelectedValue as string ?? "combat";
        ShipCovasProfile? profile = null;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.ShipRoleCovasProfiles?.TryGetValue(role, out profile);
        bool prevSuppress = _suppressEvents;
        _suppressEvents = true;
        try
        {
            sv.CmbShipProfilePersonality.SelectedValue = profile?.Personality ?? "";
            sv.CmbShipProfileVerbosity.SelectedValue = profile?.Verbosity ?? "";
            sv.CmbShipProfileDsp.SelectedValue = profile?.VoiceDspMode ?? "";
            sv.CmbShipProfilePiperVoice.SelectedValue = profile?.PiperVoiceId ?? "";
        }
        finally
        {
            _suppressEvents = prevSuppress;
        }
        RefreshActiveCovasProfileUi();
    }

    private static ShipCovasProfile ReadShipCovasProfileFields(SettingsView sv) => new()
    {
        Personality = sv.CmbShipProfilePersonality?.SelectedValue as string ?? "",
        Verbosity = sv.CmbShipProfileVerbosity?.SelectedValue as string ?? "",
        VoiceDspMode = sv.CmbShipProfileDsp?.SelectedValue as string ?? "",
        PiperVoiceId = sv.CmbShipProfilePiperVoice?.SelectedValue as string ?? ""
    };

    internal void RefreshAiSavingsBadge()
    {
        if (ViewActivity.TxtAiSavingsBadge is null || _aiCopilot is null)
            return;
        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        ViewActivity.TxtAiSavingsBadge.Text = string.Format(
            UiCulture,
            ops["covasSavingsBadge"],
            _aiCopilot.ZeroTokenResponses,
            _aiCopilot.LlmTurns);
    }

    /// <summary>
    /// Updates the live active/inactive status pill in the AI Copilot settings header.
    /// </summary>
    private void UpdateAiStatusBadge()
    {
        if (_settingsView is not { } sv) return;
        if (sv.TxtAiStatusBadge is null || sv.AiStatusPill is null)
            return;

        bool enabled = sv.ChkEnableAiCopilot?.IsChecked == true;
        var t = SettingsTranslations.ForLanguage(_uiLanguage);
        sv.TxtAiStatusBadge.Text = (enabled ? t["statusOn"] : t["statusOff"]).ToUpper(UiCulture);
        if (enabled)
        {
            sv.TxtAiStatusBadge.SetResourceReference(TextBlock.ForegroundProperty, "HudOkBrush");
            sv.AiStatusPill.SetResourceReference(Border.BorderBrushProperty, "HudOkBrush");
        }
        else
        {
            sv.TxtAiStatusBadge.SetResourceReference(TextBlock.ForegroundProperty, "HudMutedBrush");
            sv.AiStatusPill.SetResourceReference(Border.BorderBrushProperty, "HudBorderBrush");
        }
    }

    private static void SetAiModelComboInitial(System.Windows.Controls.ComboBox combo, string model)
    {
        if (combo is null) return;
        string clean = (model ?? "").Trim();
        if (string.IsNullOrEmpty(clean))
            return;
        combo.ItemsSource = new[] { clean };
        combo.SelectedItem = clean;
    }

    private void SaveAiFieldsToConfig()
    {
        if (_settingsView is not { } sv) return;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            cfg.EnableAiCopilot = sv.ChkEnableAiCopilot.IsChecked == true;
            cfg.AiActiveProvider = sv.CmbAiActiveProvider.SelectedValue as string ?? "ollama";
            cfg.AiPersonality = sv.CmbAiPersonality.SelectedValue as string ?? "covas";
            cfg.AiOllamaEndpoint = sv.TxtAiOllamaEndpoint.Text.Trim();
            cfg.AiOllamaModel = (sv.CmbAiOllamaModel.SelectedItem as string ?? cfg.AiOllamaModel).Trim();
            cfg.AiGeminiApiKey = sv.TxtAiGeminiApiKey.Text.Trim();
            cfg.AiGeminiModel = (sv.CmbAiGeminiModel.SelectedItem as string ?? cfg.AiGeminiModel).Trim();
            cfg.AiOpenAiEndpoint = sv.TxtAiOpenAiEndpoint.Text.Trim();
            cfg.AiOpenAiApiKey = sv.TxtAiOpenAiApiKey.Text.Trim();
            cfg.AiOpenAiModel = (sv.CmbAiOpenAiModel.SelectedItem as string ?? cfg.AiOpenAiModel).Trim();
            cfg.AiSpeakReplies = sv.ChkAiSpeakReplies.IsChecked == true;
            cfg.AiAllowActions = sv.ChkAiAllowActions.IsChecked == true;
            if (sv.TxtAiDynamicCooldown is not null && int.TryParse(sv.TxtAiDynamicCooldown.Text.Trim(), out int cooldown))
            {
                cfg.AiDynamicEventCooldownSeconds = Math.Clamp(cooldown, 10, 300);
                sv.TxtAiDynamicCooldown.Text = cfg.AiDynamicEventCooldownSeconds.ToString();
            }
            cfg.AiVerbosity = sv.CmbAiVerbosity?.SelectedValue as string ?? "normal";
            cfg.AiThinkingMode = sv.CmbAiThinkingMode?.SelectedValue as string ?? "auto";
            cfg.AiCustomPersonality = (sv.TxtAiCustomPersonality?.Text ?? "").Trim();
            cfg.AiRequireWakeWord = sv.ChkAiRequireWakeWord?.IsChecked == true;
            cfg.AiWakeWord = string.IsNullOrWhiteSpace(sv.TxtAiWakeWord?.Text) ? "COVAS" : sv.TxtAiWakeWord.Text.Trim();
            if (sv.ChkAiAutoDisableWhenNoMic is not null)
                cfg.AiAutoDisableWhenNoMic = sv.ChkAiAutoDisableWhenNoMic.IsChecked == true;
        }
        TrySaveConfig("AI Settings");
        RefreshMicrophoneAvailabilityUi();
        UpdateAiConfigVisibility();
    }

    private long _aiModelsFetchSeq;

    internal async void BtnFetchAiModels_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Fetch AI Models", async () =>
        {
            if (_settingsView is not { } sv) return;
            if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string provider)
                return;

            long seq = Interlocked.Increment(ref _aiModelsFetchSeq);
            var text = SettingsTranslations.ForLanguage(_uiLanguage);
            SetStatusBarMessage(text["aiFetchingModels"]);

            string endpoint = provider switch
            {
                "openai" => sv.TxtAiOpenAiEndpoint.Text.Trim(),
                "ollama" => sv.TxtAiOllamaEndpoint.Text.Trim(),
                _ => ""
            };
            string apiKey = provider switch
            {
                "gemini" => sv.TxtAiGeminiApiKey.Text.Trim(),
                "openai" => sv.TxtAiOpenAiApiKey.Text.Trim(),
                _ => ""
            };
            var targetCombo = provider switch
            {
                "gemini" => sv.CmbAiGeminiModel,
                "openai" => sv.CmbAiOpenAiModel,
                _ => sv.CmbAiOllamaModel
            };

            var (success, models, message) = await _aiCopilot.FetchAvailableModelsAsync(provider, endpoint, apiKey);
            if (seq != Volatile.Read(ref _aiModelsFetchSeq) || _isExplicitExit || Dispatcher.HasShutdownStarted)
                return;
            if (success && models.Count > 0)
            {
                string previous = (targetCombo.SelectedItem as string ?? "").Trim();
                string chosen = models.FirstOrDefault(m => string.Equals(m, previous, StringComparison.OrdinalIgnoreCase))
                    ?? models[0];
                bool prevSuppress = _suppressEvents;
                _suppressEvents = true;
                try
                {
                    targetCombo.ItemsSource = models;
                    targetCombo.SelectedItem = chosen;
                }
                finally
                {
                    _suppressEvents = prevSuppress;
                }
                SaveAiFieldsToConfig();
                string loadedMsg = string.Format(text["aiModelsLoaded"], models.Count);
                SetStatusBarMessage($"✓ {loadedMsg}");
            }
            else
            {
                string errMsg = success ? text["aiModelsEmpty"] : message;
                SetStatusBarMessage($"⚠ {errMsg}");
            }
        });

    internal void AiField_AutoSave(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _configService is null)
            return;
        SaveAiFieldsToConfig();
    }

    internal void AiDynamicCooldown_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || _configService is null || sv.TxtAiDynamicCooldown is null)
            return;
        if (!int.TryParse(sv.TxtAiDynamicCooldown.Text.Trim(), out int cooldown) ||
            cooldown < 10 || cooldown > 300)
            return;
        lock (ConfigService.StateSyncRoot)
        {
            if (_configService.Current.AiDynamicEventCooldownSeconds == cooldown)
                return;
            _configService.Current.AiDynamicEventCooldownSeconds = cooldown;
        }
        TrySaveConfig("AI Dynamic Cooldown");
    }

    internal async void BtnTestAiConfig_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Test AI Config", async () =>
        {
            if (_settingsView is not { } sv) return;
            if (sv.BtnTestAiConfig is not null)
            {
                if (!sv.BtnTestAiConfig.IsEnabled)
                    return;
                sv.BtnTestAiConfig.IsEnabled = false;
            }
            try
            {
                SaveAiFieldsToConfig();
                string testingMsg = SettingsTranslations.ForLanguage(_uiLanguage)["aiTesting"];
                SetStatusBarMessage(testingMsg);
                var (ok, reply) = await _aiCopilot.TestConnectionAsync().WaitAsync(_windowLifetimeCts.Token);
                if (!string.IsNullOrWhiteSpace(reply))
                {
                    string formatted = reply.StartsWith("✓", StringComparison.Ordinal) || reply.StartsWith("⚠", StringComparison.Ordinal)
                        ? reply
                        : (ok ? $"✓ {reply}" : $"⚠ {reply}");
                    SetStatusBarMessage(formatted);
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled on shutdown
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && sv.BtnTestAiConfig is not null)
                    sv.BtnTestAiConfig.IsEnabled = true;
            }
        });

    internal void TxtAiPrompt_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (_isAiBusy)
                return;
            ObserveBackgroundTask("COVAS Prompt", SendAiPromptAsync(ViewActivity.TxtAiPrompt.Text));
        }
    }

    private long _chatGeneration;
    private long _activeStreamChatGen;
    private long _voiceTurnChatGen;
    private System.Threading.CancellationTokenSource? _activeAiTurnCts;
    private System.Windows.Threading.DispatcherTimer? _aiStreamUiFlushTimer;
    private bool _aiStreamUiDirty;

    private System.Threading.CancellationTokenSource CreateLinkedAiTurnCts()
    {
        var prev = _activeAiTurnCts;
        try { prev?.Cancel(); } catch { }
        var next = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(_windowLifetimeCts.Token);
        _activeAiTurnCts = next;
        return next;
    }

    private void ClearLinkedAiTurnCts(System.Threading.CancellationTokenSource cts)
    {
        if (ReferenceEquals(_activeAiTurnCts, cts))
            _activeAiTurnCts = null;
    }

    internal void BtnAiVision_Click(object sender, RoutedEventArgs e)
    {
        if (_isAiBusy)
            return;
        string prompt = ViewActivity.TxtAiPrompt.Text.Trim();
        ViewActivity.TxtAiPrompt.Text = "";
        ObserveBackgroundTask("COVAS Screen Vision", RunAiQuickActionAsync(
            string.IsNullOrWhiteSpace(prompt) ? "👁" : $"👁 {prompt}",
            GetCovasSpeakerLabel(),
            ct => _aiCopilot.AskWithScreenVisionAsync(prompt, externalCt: ct)));
    }

    internal void BtnSendAiPrompt_Click(object sender, RoutedEventArgs e)
    {
        if (_isAiBusy)
            return;
        ObserveBackgroundTask("COVAS Prompt", SendAiPromptAsync(ViewActivity.TxtAiPrompt.Text));
    }

    private async Task RunAiQuickActionAsync(string? userPromptLabel, string replySpeaker, Func<System.Threading.CancellationToken, Task<(bool Success, string Reply)>> action)
    {
        if (_isAiBusy)
            return;
        long turnGen = SetAiBusy(true);
        long chatGen = Volatile.Read(ref _chatGeneration);
        Volatile.Write(ref _activeStreamChatGen, chatGen);
        _aiStreamLineOpen = false;
        _aiStreamReceivedChunkThisTurn = false;
        _pendingVoiceCmdrBubble = false;
        using var turnCts = CreateLinkedAiTurnCts();
        try
        {
            if (!string.IsNullOrWhiteSpace(userPromptLabel))
                AppendAiChatLine("CMDR", userPromptLabel);
            var (_, reply) = await action(turnCts.Token).WaitAsync(turnCts.Token);
            if (chatGen != Volatile.Read(ref _chatGeneration) || _isExplicitExit || Dispatcher.HasShutdownStarted)
                return;
            await FlushPendingAiStreamChunksAsync();
            if (chatGen != Volatile.Read(ref _chatGeneration) || _isExplicitExit || Dispatcher.HasShutdownStarted)
                return;
            FinishAiStreamOrAppend(replySpeaker, reply);
            UpdateAiLatencyStatusBar();
        }
        catch (OperationCanceledException)
        {
            if (_aiStreamLineOpen)
                CloseAiStreamLine();
        }
        catch (Exception ex)
        {
            if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                return;
            AppDiagnosticsLogger.Error("AI", "Unexpected error running COVAS quick action.", ex);
            SetStatusBarMessage($"⚠ COVAS: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
        finally
        {
            ClearLinkedAiTurnCts(turnCts);
            if (_aiTurnGeneration == turnGen && !_isExplicitExit && !Dispatcher.HasShutdownStarted)
            {
                if (_aiStreamLineOpen)
                    CloseAiStreamLine();
                SetAiBusy(false);
            }
        }
    }

    internal void BtnAiClearChat_Click(object sender, RoutedEventArgs e)
    {
        Interlocked.Increment(ref _chatGeneration);
        try { _activeAiTurnCts?.Cancel(); } catch { }
        _aiCopilot.CancelAllActiveRequests();
        _aiCopilot.ClearHistory();
        _aiStreamUiFlushTimer?.Stop();
        _aiStreamUiDirty = false;
        _aiStreamLineOpen = false;
        _aiStreamReceivedChunkThisTurn = false;
        _voiceTranscriptAppendedForCurrentTurn = false;
        _lastCovasBubbleText = "";
        _lastCovasBubbleTick = 0;
        _activeStreamBubble = null;
        _activeStreamTextBox = null;
        _activeStreamBuffer.Clear();
        _activeStreamFlushedLength = 0;
        _pendingVoiceCmdrBubble = false;
        _aiChatExportLines.Clear();
        ViewActivity.AiChatMessagesPanel?.Children.Clear();
    }

    private async Task SendAiPromptAsync(string prompt)
    {
        if (_isAiBusy)
            return;
        string trimmed = (prompt ?? "").Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return;

        ViewActivity.TxtAiPrompt.Clear();
        long turnGen = SetAiBusy(true);
        long chatGen = Volatile.Read(ref _chatGeneration);
        Volatile.Write(ref _activeStreamChatGen, chatGen);
        _aiStreamLineOpen = false;
        _aiStreamReceivedChunkThisTurn = false;
        _pendingVoiceCmdrBubble = false;
        using var turnCts = CreateLinkedAiTurnCts();
        try
        {
            AppendAiChatLine("CMDR", trimmed);
            var (_, reply) = await _aiCopilot.AskAsync(trimmed, externalCt: turnCts.Token);
            if (chatGen != Volatile.Read(ref _chatGeneration) || _isExplicitExit || Dispatcher.HasShutdownStarted)
                return;
            await FlushPendingAiStreamChunksAsync();
            if (chatGen != Volatile.Read(ref _chatGeneration) || _isExplicitExit || Dispatcher.HasShutdownStarted)
                return;
            if (!string.IsNullOrWhiteSpace(reply))
            {
                FinishAiStreamOrAppend(GetCovasSpeakerLabel(), reply);
                UpdateAiLatencyStatusBar();
            }
            else if (_aiStreamLineOpen)
            {
                CloseAiStreamLine();
            }
        }
        catch (OperationCanceledException)
        {
            if (_aiStreamLineOpen)
                CloseAiStreamLine();
        }
        catch (Exception ex)
        {
            if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                return;
            AppDiagnosticsLogger.Error("AI", "Unexpected error sending COVAS text prompt.", ex);
            SetStatusBarMessage($"⚠ COVAS: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
        finally
        {
            ClearLinkedAiTurnCts(turnCts);
            if (_aiTurnGeneration == turnGen && !_isExplicitExit && !Dispatcher.HasShutdownStarted)
            {
                if (_aiStreamLineOpen)
                    CloseAiStreamLine();
                SetAiBusy(false);
            }
        }
    }

    private volatile bool _isAiBusy;
    private long _aiTurnGeneration;

    private long SetAiBusy(bool busy)
    {
        if (busy)
            _aiTurnGeneration++;
        _isAiBusy = busy;
        ViewActivity.BtnSendAiPrompt.IsEnabled = !busy;
        ViewActivity.BtnAiVoiceInput.IsEnabled = !IsDesktopVoiceDisabledByNoMic && (!busy || _isRecordingAiVoice);
        ViewActivity.BtnAiVision.IsEnabled = !busy;
        ViewActivity.BtnScanMissionBoard.IsEnabled = !busy;
        ViewActivity.BtnScanPioneerShop.IsEnabled = !busy;
        RefreshRowDetailCovasButtonState();
        return _aiTurnGeneration;
    }

    private System.Windows.Threading.DispatcherTimer? _micRefreshDebounceTimer;
    private volatile bool _pendingVadRebindOnDefaultChange;
    private bool _hasDesktopMicrophone = true;
    private long _pttSessionGeneration;
    private long _vadSessionGeneration;

    private bool IsDesktopVoiceDisabledByNoMic =>
        _configService is not null && _configService.Current.AiAutoDisableWhenNoMic && !_hasDesktopMicrophone;

    private void StartMicrophonePresenceMonitor()
    {
        if (_audioDeviceEnumerator is not null)
            return;
        try
        {
            _audioDeviceEnumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            _audioDeviceNotifications = _audioDeviceEnumerator.CreateNotificationClient();
            _audioDeviceNotifications.DeviceAdded += OnMicPresenceChanged;
            _audioDeviceNotifications.DeviceRemoved += OnMicPresenceChanged;
            _audioDeviceNotifications.DeviceStateChanged += OnMicPresenceChanged;
            _audioDeviceNotifications.DefaultDeviceChanged += OnDefaultAudioDeviceChanged;
        }
        catch
        {
            StopMicrophonePresenceMonitor();
        }
    }

    private void StopMicrophonePresenceMonitor()
    {
        if (_micRefreshDebounceTimer is not null)
        {
            _micRefreshDebounceTimer.Stop();
            _micRefreshDebounceTimer = null;
        }
        if (_audioDeviceNotifications is not null)
        {
            _audioDeviceNotifications.DeviceAdded -= OnMicPresenceChanged;
            _audioDeviceNotifications.DeviceRemoved -= OnMicPresenceChanged;
            _audioDeviceNotifications.DeviceStateChanged -= OnMicPresenceChanged;
            _audioDeviceNotifications.DefaultDeviceChanged -= OnDefaultAudioDeviceChanged;
            try { _audioDeviceNotifications.Dispose(); } catch { }
            _audioDeviceNotifications = null;
        }
        try { _audioDeviceEnumerator?.Dispose(); } catch { }
        _audioDeviceEnumerator = null;
    }

    private void ScheduleDebouncedMicRefresh(bool rebindVadIfActive = false)
    {
        if (_isExplicitExit || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;
        if (rebindVadIfActive)
            _pendingVadRebindOnDefaultChange = true;
        Dispatcher.BeginInvoke(() =>
        {
            if (_isExplicitExit || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                return;
            if (_micRefreshDebounceTimer is null)
            {
                _micRefreshDebounceTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(250)
                };
                _micRefreshDebounceTimer.Tick += (_, _) =>
                {
                    _micRefreshDebounceTimer?.Stop();
                    if (_isExplicitExit || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                        return;
                    bool shouldRebind = _pendingVadRebindOnDefaultChange;
                    _pendingVadRebindOnDefaultChange = false;
                    RefreshAudioOutputDevicesUi(forceReload: true);
                    RefreshMicrophoneAvailabilityUi(notifyOnLoss: true);
                    if (shouldRebind && _aiHandsFreeActive && _hasDesktopMicrophone)
                    {
                        try
                        {
                            StartVadRecorderInstance();
                            SetStatusBarMessage(OperationsTranslations.ForLanguage(_uiLanguage)["aiHandsFreeStatusOn"]);
                        }
                        catch (Exception ex)
                        {
                            AppDiagnosticsLogger.Warn("AI.Mic", $"Failed to rebind hands-free microphone on default device change: {ex.Message}");
                            StopAiHandsFree();
                            SetStatusBarMessage($"⚠ {string.Format(OperationsTranslations.ForLanguage(_uiLanguage)["micErrorPrefix"], AppDiagnosticsLogger.SanitizeText(ex.Message))}");
                        }
                    }
                };
            }
            _micRefreshDebounceTimer.Stop();
            _micRefreshDebounceTimer.Start();
        });
    }

    private void OnMicPresenceChanged(object? sender, EventArgs e) => ScheduleDebouncedMicRefresh();

    private bool HasActiveWindowsMicrophone()
    {
        try
        {
            var enumerator = _audioDeviceEnumerator;
            bool ownsEnumerator = enumerator is null;
            enumerator ??= new NAudio.CoreAudioApi.MMDeviceEnumerator();
            try
            {
                if (enumerator.HasDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.Role.Communications) ||
                    enumerator.HasDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.Role.Multimedia))
                {
                    return true;
                }
                var devices = enumerator.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.DeviceState.Active);
                bool any = devices.Count > 0;
                foreach (var dev in devices)
                {
                    try { dev.Dispose(); } catch { }
                }
                return any;
            }
            finally
            {
                if (ownsEnumerator)
                    enumerator.Dispose();
            }
        }
        catch
        {
            try { return NAudio.Wave.WaveIn.DeviceCount > 0; }
            catch { return true; }
        }
    }

    internal void RefreshMicrophoneAvailabilityUi(bool notifyOnLoss = false)
    {
        bool hadMic = _hasDesktopMicrophone;
        _hasDesktopMicrophone = HasActiveWindowsMicrophone();
        if (ViewActivity.BtnAiVoiceInput is null || ViewActivity.BtnAiHandsFree is null || _configService is null)
            return;

        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        if (!_hasDesktopMicrophone)
        {
            if (_aiHandsFreeActive)
                StopAiHandsFree();
            if (_isRecordingAiVoice)
                CleanupAiVoiceRecorder();
            if (notifyOnLoss && hadMic && !IsDesktopVoiceDisabledByNoMic)
                SetStatusBarMessage(ops["aiNoMicStatus"]);
        }

        bool disableForNoMic = IsDesktopVoiceDisabledByNoMic;
        if (disableForNoMic)
        {
            ViewActivity.BtnAiVoiceInput.IsEnabled = false;
            ViewActivity.BtnAiVoiceInput.ToolTip = ops["aiNoMicTooltip"];
            ViewActivity.BtnAiHandsFree.IsEnabled = false;
            ViewActivity.BtnAiHandsFree.ToolTip = ops["aiNoMicTooltip"];
            if (notifyOnLoss && hadMic)
                SetStatusBarMessage(ops["aiNoMicStatus"]);
        }
        else
        {
            ViewActivity.BtnAiVoiceInput.IsEnabled = !_isAiBusy || _isRecordingAiVoice;
            ViewActivity.BtnAiVoiceInput.ToolTip = ops["aiVoiceBtn"];
            ViewActivity.BtnAiHandsFree.IsEnabled = true;
            ViewActivity.BtnAiHandsFree.ToolTip = _aiHandsFreeActive ? ops["aiHandsFreeListening"] : ops["aiHandsFreeBtn"];
        }
    }

    internal async void BtnAiVoiceInput_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("COVAS Voice Input", HandleAiVoiceInputAsync);

    private async Task HandleAiVoiceInputAsync()
    {
        if (_isExplicitExit || Dispatcher.HasShutdownStarted)
            return;

        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        if (!_isRecordingAiVoice && IsDesktopVoiceDisabledByNoMic)
        {
            SetStatusBarMessage(ops["aiNoMicStatus"]);
            return;
        }
        if (!_isRecordingAiVoice && (!ViewActivity.BtnAiVoiceInput.IsEnabled || _aiHandsFreeActive))
            return;

        if (!_isRecordingAiVoice)
        {
            if (_isAiBusy)
            {
                SetStatusBarMessage(ops["aiVoiceProcessing"]);
                return;
            }
            try
            {
                long pttGen = Interlocked.Increment(ref _pttSessionGeneration);
                var format = new NAudio.Wave.WaveFormat(16000, 16, 1);
                var stream = new MemoryStream();
                NAudio.Wave.WaveFileWriter? writer = null;
                NAudio.Wave.WaveIn? recorder = null;
                try
                {
                    writer = new NAudio.Wave.WaveFileWriter(stream, format);
                    recorder = new NAudio.Wave.WaveIn { WaveFormat = format, BufferMilliseconds = 80 };
                }
                catch
                {
                    try { recorder?.Dispose(); } catch { }
                    try { writer?.Dispose(); } catch { }
                    try { stream.Dispose(); } catch { }
                    throw;
                }
                double initialNoiseFloor;
                lock (_vadLock)
                    initialNoiseFloor = _vadNoiseFloor;
                bool pttAutoStop = _configService.Current.AiPttAutoStopOnSilence;
                bool pttSawSpeech = false;
                int pttSilenceFrames = 0;
                int pttTotalFrames = 0;
                bool pttStopTriggered = false;
                EventHandler<NAudio.Wave.WaveInEventArgs> dataHandler = (_, args) =>
                {
                    try
                    {
                        const long MaxPttBytes = 16000 * 2 * 60;
                        bool maxDurationExceeded = false;
                        lock (_aiVoiceLock)
                        {
                            if (!_isRecordingAiVoice || _aiVoiceWriter is null || Volatile.Read(ref _pttSessionGeneration) != pttGen)
                                return;
                            _aiVoiceWriter.Write(args.Buffer, 0, args.BytesRecorded);
                            maxDurationExceeded = _aiVoiceStream is not null && _aiVoiceStream.Length >= MaxPttBytes;
                        }
                        _alertSpeechService.UpdateMicSpectrumFromPcm16(args.Buffer, args.BytesRecorded);
                        if (!pttStopTriggered && maxDurationExceeded)
                        {
                            pttStopTriggered = true;
                            BeginUiDispatch(() =>
                            {
                                if (_isRecordingAiVoice && Volatile.Read(ref _pttSessionGeneration) == pttGen)
                                    BtnAiVoiceInput_Click(this, new RoutedEventArgs());
                            });
                            return;
                        }
                        if (pttAutoStop && !pttStopTriggered && args.BytesRecorded > 0)
                        {
                            pttTotalFrames++;
                            var features = AudioPlaybackHelper.AnalyzeVoiceFramePcm16(args.Buffer.AsSpan(0, args.BytesRecorded), 16000);
                            double threshold = Math.Clamp(initialNoiseFloor * 2.3, 0.015, 0.05);
                            bool isVoice = AudioPlaybackHelper.IsVoiceActivityFrame(features, threshold);
                            if (isVoice)
                            {
                                pttSawSpeech = true;
                                pttSilenceFrames = 0;
                            }
                            else if (pttSawSpeech)
                            {
                                pttSilenceFrames++;
                            }

                            if ((pttSawSpeech && pttSilenceFrames >= 12) || (!pttSawSpeech && pttTotalFrames >= 100))
                            {
                                pttStopTriggered = true;
                                BeginUiDispatch(() =>
                                {
                                    if (_isRecordingAiVoice && Volatile.Read(ref _pttSessionGeneration) == pttGen)
                                        BtnAiVoiceInput_Click(this, new RoutedEventArgs());
                                });
                            }
                        }
                    }
                    catch { }
                };

                lock (_aiVoiceLock)
                {
                    _aiVoiceStream = stream;
                    _aiVoiceWriter = writer;
                    _aiVoiceRecorder = recorder;
                    _aiVoiceDataHandler = dataHandler;
                    _isRecordingAiVoice = true;
                }
                recorder.DataAvailable += dataHandler;
                _alertSpeechService.StopSpeaking();
                recorder.StartRecording();
                UpdateAiAudioVisualizer(_alertSpeechService.IsSpeaking);
                ViewActivity.BtnAiVoiceInput.Content = "⏹";
                ViewActivity.BtnAiVoiceInput.ToolTip = ops["aiVoiceStopBtn"];
                System.Windows.Automation.AutomationProperties.SetName(ViewActivity.BtnAiVoiceInput, ops["aiVoiceStopBtn"]);
                ViewActivity.BtnAiVoiceInput.SetResourceReference(BackgroundProperty, "HudDangerBrush");
                ViewActivity.BtnAiVoiceInput.SetResourceReference(ForegroundProperty, "HudBgBrush");
                SetStatusBarMessage(ops["aiVoiceListening"]);
            }
            catch (Exception ex)
            {
                CleanupAiVoiceRecorder();
                AppDiagnosticsLogger.Warn("AI.Mic", $"Microphone PTT initialization failed: {ex.Message}");
                SetStatusBarMessage($"⚠ {string.Format(ops["micErrorPrefix"], AppDiagnosticsLogger.SanitizeText(ex.Message))}");
            }
            return;
        }

        // Stop recording and send to AI Copilot
        byte[] wavBytes = Array.Empty<byte>();
        try
        {
            NAudio.Wave.WaveIn? recSnapshot;
            EventHandler<NAudio.Wave.WaveInEventArgs>? handlerSnapshot;
            lock (_aiVoiceLock)
            {
                Interlocked.Increment(ref _pttSessionGeneration);
                _isRecordingAiVoice = false;
                recSnapshot = _aiVoiceRecorder;
                handlerSnapshot = _aiVoiceDataHandler;
            }
            if (recSnapshot is not null)
            {
                if (handlerSnapshot is not null)
                {
                    try { recSnapshot.DataAvailable -= handlerSnapshot; } catch { }
                }
                recSnapshot.StopRecording();
            }
            lock (_aiVoiceLock)
            {
                _aiVoiceWriter?.Flush();
                _aiVoiceWriter?.Dispose();
                _aiVoiceWriter = null;
                if (_aiVoiceStream is not null)
                    wavBytes = _aiVoiceStream.ToArray();
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("AI.Voice", $"Error stopping COVAS voice recording: {ex.Message}");
            SetStatusBarMessage($"⚠ COVAS: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
            wavBytes = Array.Empty<byte>();
        }
        finally
        {
            CleanupAiVoiceRecorder();
        }

        if (wavBytes.Length <= 44)
            return;
        if (_isAiBusy)
        {
            SetStatusBarMessage(ops["aiVoiceProcessing"]);
            return;
        }

        long turnGen = SetAiBusy(true);
        long chatGen = Volatile.Read(ref _chatGeneration);
        Volatile.Write(ref _activeStreamChatGen, chatGen);
        Interlocked.Exchange(ref _voiceTurnChatGen, chatGen);
        _aiStreamLineOpen = false;
        _aiStreamReceivedChunkThisTurn = false;
        _pendingVoiceCmdrBubble = false;
        using var turnCts = CreateLinkedAiTurnCts();
        try
        {
            DateTime sentAt = DateTime.Now;
            _currentVoiceSentAt = sentAt;
            _voiceTranscriptAppendedForCurrentTurn = false;
            bool usingWhisperLocal = string.Equals(_configService.Current.AiSttEngine, "whisper_local", StringComparison.OrdinalIgnoreCase);
            bool isGeminiVoice = !usingWhisperLocal && string.Equals(_configService.Current.AiActiveProvider, "gemini", StringComparison.OrdinalIgnoreCase);
            if (isGeminiVoice)
            {
                _pendingVoiceCmdrBubble = true;
                _pendingVoiceCmdrTimestamp = sentAt;
            }
            SetStatusBarMessage(ops["aiVoiceProcessing"]);
            var (_, transcript, reply) = await _aiCopilot.AskWithAudioWavAsync(wavBytes, externalCt: turnCts.Token);
            if (chatGen != Volatile.Read(ref _chatGeneration) || _isExplicitExit || Dispatcher.HasShutdownStarted)
                return;
            await FlushPendingAiStreamChunksAsync();
            if (chatGen != Volatile.Read(ref _chatGeneration) || _isExplicitExit || Dispatcher.HasShutdownStarted)
                return;
            _pendingVoiceCmdrBubble = false;
            if (!string.IsNullOrWhiteSpace(reply))
            {
                if (!_voiceTranscriptAppendedForCurrentTurn && !string.IsNullOrWhiteSpace(transcript))
                {
                    _voiceTranscriptAppendedForCurrentTurn = true;
                    AppendAiChatLine("CMDR", transcript, sentAt);
                }
                FinishAiStreamOrAppend(GetCovasSpeakerLabel(), reply);
                UpdateAiLatencyStatusBar();
            }
            else if (_aiStreamLineOpen)
            {
                CloseAiStreamLine();
            }
        }
        catch (OperationCanceledException)
        {
            if (_aiStreamLineOpen)
                CloseAiStreamLine();
        }
        catch (Exception ex)
        {
            if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                return;
            AppDiagnosticsLogger.Error("AI.Voice", "Unexpected error processing COVAS PTT voice input.", ex);
            SetStatusBarMessage($"⚠ COVAS: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
        finally
        {
            ClearLinkedAiTurnCts(turnCts);
            _pendingVoiceCmdrBubble = false;
            if (_aiTurnGeneration == turnGen && !_isExplicitExit && !Dispatcher.HasShutdownStarted)
            {
                if (_aiStreamLineOpen)
                    CloseAiStreamLine();
                SetAiBusy(false);
            }
        }
    }

    private void CleanupAiVoiceRecorder()
    {
        NAudio.Wave.WaveIn? recorder;
        EventHandler<NAudio.Wave.WaveInEventArgs>? handler;
        NAudio.Wave.WaveFileWriter? writer;
        MemoryStream? stream;
        lock (_aiVoiceLock)
        {
            Interlocked.Increment(ref _pttSessionGeneration);
            _isRecordingAiVoice = false;
            recorder = _aiVoiceRecorder;
            _aiVoiceRecorder = null;
            handler = _aiVoiceDataHandler;
            _aiVoiceDataHandler = null;
            writer = _aiVoiceWriter;
            _aiVoiceWriter = null;
            stream = _aiVoiceStream;
            _aiVoiceStream = null;
        }
        if (recorder is not null)
        {
            if (handler is not null)
            {
                try { recorder.DataAvailable -= handler; } catch { }
            }
            try { recorder.StopRecording(); } catch { }
            try { recorder.Dispose(); } catch { }
        }
        try { writer?.Dispose(); } catch { }
        try { stream?.Dispose(); } catch { }
        _alertSpeechService.ClearMicSpectrum();
        UpdateAiAudioVisualizer(_alertSpeechService.IsSpeaking);
        ResetAiVoiceInputButtonUi();
    }

    private void ResetAiVoiceInputButtonUi()
    {
        if (ViewActivity.BtnAiVoiceInput is null || _isExplicitExit || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        void Apply()
        {
            string tip = OperationsTranslations.ForLanguage(_uiLanguage)["aiVoiceBtn"];
            ViewActivity.BtnAiVoiceInput.Content = "🎤";
            ViewActivity.BtnAiVoiceInput.ToolTip = tip;
            System.Windows.Automation.AutomationProperties.SetName(ViewActivity.BtnAiVoiceInput, tip);
            ViewActivity.BtnAiVoiceInput.SetResourceReference(BackgroundProperty, "HudPanelAltBrush");
            ViewActivity.BtnAiVoiceInput.SetResourceReference(ForegroundProperty, "HudTextBrush");
        }

        if (Dispatcher.CheckAccess())
            Apply();
        else
            Dispatcher.BeginInvoke(Apply);
    }

    internal void BtnAiHandsFree_Click(object sender, RoutedEventArgs e)
    {
        if (_aiHandsFreeActive)
        {
            StopAiHandsFree();
            return;
        }

        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        if (IsDesktopVoiceDisabledByNoMic)
        {
            SetStatusBarMessage(ops["aiNoMicStatus"]);
            return;
        }

        if (_isRecordingAiVoice)
            CleanupAiVoiceRecorder();

        try
        {
            StartVadRecorderInstance();
            StartMicrophonePresenceMonitor();
            _aiHandsFreeActive = true;
            if (_webServer is not null)
            {
                _webServer.IsDesktopAiHandsFreeActive = true;
                ObserveBackgroundTask("COVAS Hands-Free Broadcast", _webServer.BroadcastStateAsync());
            }
            RefreshRowDetailCovasButtonState();
            UpdateAiAudioVisualizer(_alertSpeechService.IsSpeaking);
            ViewActivity.BtnAiHandsFree.Content = "🟢";
            ViewActivity.BtnAiHandsFree.ToolTip = ops["aiHandsFreeListening"];
            System.Windows.Automation.AutomationProperties.SetName(ViewActivity.BtnAiHandsFree, ops["aiHandsFreeListening"]);
            ViewActivity.BtnAiHandsFree.SetResourceReference(BackgroundProperty, "HudAccentBrush");
            ViewActivity.BtnAiHandsFree.SetResourceReference(ForegroundProperty, "HudBgBrush");
            SetStatusBarMessage(ops["aiHandsFreeStatusOn"]);
        }
        catch (Exception ex)
        {
            StopAiHandsFree();
            AppDiagnosticsLogger.Warn("AI.Mic", $"Hands-free VAD microphone initialization failed: {ex.Message}");
            SetStatusBarMessage($"⚠ {string.Format(ops["micErrorPrefix"], AppDiagnosticsLogger.SanitizeText(ex.Message))}");
        }
    }

    private void DisposeVadRecorder()
    {
        var rec = _aiVadRecorder;
        _aiVadRecorder = null;
        if (rec is null)
            return;
        try { rec.DataAvailable -= OnVadAudioDataAvailable; } catch { }
        try { rec.StopRecording(); } catch { }
        try { rec.Dispose(); } catch { }
    }

    private void StartVadRecorderInstance()
    {
        DisposeVadRecorder();
        ResetVadBufferState();
        _aiHandsFreeProcessing = false;
        Interlocked.Increment(ref _vadSessionGeneration);

        var format = new NAudio.Wave.WaveFormat(16000, 16, 1);
        var nextRecorder = new NAudio.Wave.WaveIn { WaveFormat = format, BufferMilliseconds = 100 };
        nextRecorder.DataAvailable += OnVadAudioDataAvailable;
        try
        {
            nextRecorder.StartRecording();
        }
        catch
        {
            try { nextRecorder.DataAvailable -= OnVadAudioDataAvailable; } catch { }
            try { nextRecorder.StopRecording(); } catch { }
            try { nextRecorder.Dispose(); } catch { }
            throw;
        }
        _aiVadRecorder = nextRecorder;
    }

    private void OnDefaultAudioDeviceChanged(object? sender, NAudio.CoreAudioApi.DefaultDeviceChangedEventArgs e)
    {
        try
        {
            if (e.Flow == NAudio.CoreAudioApi.DataFlow.Capture)
                ScheduleDebouncedMicRefresh(rebindVadIfActive: _aiHandsFreeActive);
            else if (e.Flow == NAudio.CoreAudioApi.DataFlow.Render)
                ScheduleDebouncedMicRefresh(rebindVadIfActive: false);
        }
        catch (Exception ex) when (!AppDiagnosticsLogger.IsCorruptedStateException(ex))
        {
            AppDiagnosticsLogger.Warn("AI.Mic", $"Audio device change callback failed: {ex.Message}");
        }
    }

    private void StopAiHandsFree()
    {
        Interlocked.Increment(ref _vadSessionGeneration);
        _aiHandsFreeActive = false;
        _aiHandsFreeProcessing = false;
        _alertSpeechService.ClearMicSpectrum();
        if (_webServer is not null)
        {
            _webServer.IsDesktopAiHandsFreeActive = false;
            ObserveBackgroundTask("Hands-Free Off Broadcast", _webServer.BroadcastStateAsync());
        }
        RefreshRowDetailCovasButtonState();
        UpdateAiAudioVisualizer(_alertSpeechService.IsSpeaking);
        DisposeVadRecorder();
        ResetVadBufferState();

        if (ViewActivity.BtnAiHandsFree is not null)
        {
            string tip = OperationsTranslations.ForLanguage(_uiLanguage)["aiHandsFreeBtn"];
            ViewActivity.BtnAiHandsFree.Content = "🎙";
            ViewActivity.BtnAiHandsFree.ToolTip = tip;
            System.Windows.Automation.AutomationProperties.SetName(ViewActivity.BtnAiHandsFree, tip);
            ViewActivity.BtnAiHandsFree.SetResourceReference(BackgroundProperty, "HudPanelAltBrush");
            ViewActivity.BtnAiHandsFree.SetResourceReference(ForegroundProperty, "HudTextBrush");
        }
    }

    private void OnVadAudioDataAvailable(object? sender, NAudio.Wave.WaveInEventArgs args)
    {
        try
        {
            if (!_aiHandsFreeActive || _isExplicitExit || args.BytesRecorded <= 0)
                return;

            var vadFeatures = AudioPlaybackHelper.AnalyzeVoiceFramePcm16(args.Buffer.AsSpan(0, args.BytesRecorded), 16000);
            double rms = vadFeatures.VocalRms;

            // While processing an LLM request, ignore audio; while TTS is speaking, allow sustained loud barge-in
            if (_aiHandsFreeProcessing || _isAiBusy)
            {
                ResetVadBufferState();
                return;
            }

            byte[] chunk = new byte[args.BytesRecorded];
            Buffer.BlockCopy(args.Buffer, 0, chunk, 0, args.BytesRecorded);

            byte[]? readyPcm = null;
            long readySessionGen = 0;
            bool startedNow = false;
            bool discardedShortNoise = false;
            bool updateMicSpectrum = false;
            bool stopTtsForBargeIn = false;

            lock (_vadLock)
            {
                if (!_aiHandsFreeActive || _isExplicitExit)
                    return;

                bool bufferedInBargeIn = false;
                // Only enter barge-in waiting mode when NOT already mid-utterance, so proactive TTS cannot freeze an utterance in progress
                if (!_vadInSpeech && _alertSpeechService.IsSpeaking && Environment.TickCount64 >= _vadBargeInGraceUntilTick)
                {
                    _vadPreBuffer.Enqueue(chunk);
                    while (_vadPreBuffer.Count > 8)
                        _vadPreBuffer.Dequeue();
                    bufferedInBargeIn = true;

                    double bargeThreshold = Math.Max(0.065, _vadNoiseFloor * 4.5);
                    if (AudioPlaybackHelper.IsVoiceActivityFrame(vadFeatures, bargeThreshold, minZcr: 0.03, maxZcr: 0.45, minVocalRatio: 0.25))
                    {
                        _vadBargeInFrames++;
                        if (_vadBargeInFrames >= 3)
                        {
                            _vadBargeInFrames = 0;
                            _vadBargeInGraceUntilTick = Environment.TickCount64 + 900;
                            stopTtsForBargeIn = true;
                            updateMicSpectrum = true;
                        }
                        else
                        {
                            return;
                        }
                    }
                    else
                    {
                        _vadBargeInFrames = 0;
                        return;
                    }
                }
                else
                {
                    _vadBargeInFrames = 0;
                    updateMicSpectrum = true;
                }

                // Adaptive noise floor (EMA updated during non-speech frames) + ZCR filter to reject engine rumble
                double dynamicThreshold = Math.Clamp(_vadNoiseFloor * 2.5, 0.015, 0.055);
                bool isVoiceFrame = AudioPlaybackHelper.IsVoiceActivityFrame(vadFeatures, dynamicThreshold);
                if (!isVoiceFrame && !_vadInSpeech)
                    _vadNoiseFloor = (_vadNoiseFloor * 0.94) + (Math.Min(rms, 0.04) * 0.06);

                if (!_vadInSpeech)
                {
                    if (!bufferedInBargeIn)
                    {
                        _vadPreBuffer.Enqueue(chunk);
                        while (_vadPreBuffer.Count > 6)
                            _vadPreBuffer.Dequeue();
                    }

                    if (isVoiceFrame)
                    {
                        _vadInSpeech = true;
                        _vadSpeechFrames = 1;
                        _vadSilenceFrames = 0;
                        _vadUtterancePcm = new MemoryStream();
                        while (_vadPreBuffer.Count > 0)
                        {
                            byte[] pre = _vadPreBuffer.Dequeue();
                            _vadUtterancePcm.Write(pre, 0, pre.Length);
                        }
                        startedNow = true;
                    }
                }
                else
                {
                    _vadUtterancePcm?.Write(chunk, 0, chunk.Length);
                    if (isVoiceFrame)
                    {
                        _vadSpeechFrames++;
                        _vadSilenceFrames = 0;
                    }
                    else
                    {
                        _vadSilenceFrames++;
                    }

                    // Faster endpointing: auto-send after 0.6 s of silence (6 x 100 ms chunks) or 15 s limit
                    bool endedBySilence = _vadSilenceFrames >= 6;
                    bool maxDurationReached = (_vadUtterancePcm?.Length ?? 0) >= 16000 * 2 * 15;
                    if (endedBySilence || maxDurationReached)
                    {
                        if (_vadSpeechFrames >= 3 && _vadUtterancePcm is not null)
                        {
                            byte[] rawPcm = _vadUtterancePcm.ToArray();
                            // Trim excess trailing silence (keep ~200 ms tail = 6,400 bytes at 16 kHz 16-bit mono) to shrink WAV upload
                            if (endedBySilence && _vadSilenceFrames > 2)
                            {
                                int trimBytes = Math.Max(0, (_vadSilenceFrames - 2) * 3200);
                                int keepLen = Math.Max(6400, rawPcm.Length - trimBytes);
                                keepLen -= keepLen % 2; // maintain 16-bit sample alignment
                                if (keepLen < rawPcm.Length)
                                    rawPcm = rawPcm[..keepLen];
                            }
                            readyPcm = rawPcm;
                            readySessionGen = Volatile.Read(ref _vadSessionGeneration);
                            _aiHandsFreeProcessing = true;
                        }
                        else
                        {
                            discardedShortNoise = true;
                        }

                        _vadUtterancePcm?.Dispose();
                        _vadUtterancePcm = null;
                        _vadInSpeech = false;
                        _vadSpeechFrames = 0;
                        _vadSilenceFrames = 0;
                    }
                }
            }

            if (stopTtsForBargeIn)
                _alertSpeechService.StopSpeaking();
            if (updateMicSpectrum)
                _alertSpeechService.UpdateMicSpectrumFromPcm16(args.Buffer, args.BytesRecorded);

            if (startedNow)
            {
                BeginUiDispatch(() =>
                {
                    if (_aiHandsFreeActive && ViewActivity.BtnAiHandsFree is not null)
                    {
                        string tip = OperationsTranslations.ForLanguage(_uiLanguage)["aiHandsFreeSpeaking"];
                        ViewActivity.BtnAiHandsFree.Content = "🗣";
                        ViewActivity.BtnAiHandsFree.ToolTip = tip;
                        System.Windows.Automation.AutomationProperties.SetName(ViewActivity.BtnAiHandsFree, tip);
                    }
                });
            }
            else if (discardedShortNoise)
            {
                BeginUiDispatch(() =>
                {
                    if (_aiHandsFreeActive && ViewActivity.BtnAiHandsFree is not null)
                    {
                        string tip = OperationsTranslations.ForLanguage(_uiLanguage)["aiHandsFreeListening"];
                        ViewActivity.BtnAiHandsFree.Content = "🟢";
                        ViewActivity.BtnAiHandsFree.ToolTip = tip;
                        System.Windows.Automation.AutomationProperties.SetName(ViewActivity.BtnAiHandsFree, tip);
                    }
                });
            }

            if (readyPcm is { Length: > 0 })
            {
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                {
                    _aiHandsFreeProcessing = false;
                    return;
                }
                BeginUiDispatch(() => ObserveBackgroundTask("COVAS Hands-Free VAD", HandleVadUtteranceAsync(readyPcm, readySessionGen)));
            }
        }
        catch (Exception ex) when (!AppDiagnosticsLogger.IsCorruptedStateException(ex))
        {
            AppDiagnosticsLogger.Warn("AI.VAD", $"VAD audio callback failed: {ex.Message}");
        }
    }

    private async Task HandleVadUtteranceAsync(byte[] rawPcm, long sessionGen)
    {
        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        long turnGen = 0;
        long chatGen = Volatile.Read(ref _chatGeneration);
        System.Threading.CancellationTokenSource? turnCts = null;
        try
        {
            if (!_aiHandsFreeActive || _isExplicitExit || Dispatcher.HasShutdownStarted ||
                sessionGen != Volatile.Read(ref _vadSessionGeneration) || _isAiBusy)
                return;

            turnGen = SetAiBusy(true);
            Volatile.Write(ref _activeStreamChatGen, chatGen);
            Interlocked.Exchange(ref _voiceTurnChatGen, chatGen);
            _aiStreamLineOpen = false;
            _aiStreamReceivedChunkThisTurn = false;
            _pendingVoiceCmdrBubble = false;
            DateTime sentAt = DateTime.Now;
            _currentVoiceSentAt = sentAt;
            _voiceTranscriptAppendedForCurrentTurn = false;
            turnCts = CreateLinkedAiTurnCts();

            byte[] wavBytes = await Task.Run(() => WrapPcm16AsWav(rawPcm, 16000, 1), turnCts.Token);
            if (!_aiHandsFreeActive || _isExplicitExit || Dispatcher.HasShutdownStarted ||
                sessionGen != Volatile.Read(ref _vadSessionGeneration) ||
                chatGen != Volatile.Read(ref _chatGeneration))
                return;

            bool usingWhisperLocal = string.Equals(_configService.Current.AiSttEngine, "whisper_local", StringComparison.OrdinalIgnoreCase);
            bool isGeminiVoice = !usingWhisperLocal && string.Equals(_configService.Current.AiActiveProvider, "gemini", StringComparison.OrdinalIgnoreCase);
            if (isGeminiVoice)
            {
                _pendingVoiceCmdrBubble = true;
                _pendingVoiceCmdrTimestamp = sentAt;
            }
            SetStatusBarMessage(ops["aiVoiceProcessing"]);
            var (_, transcript, reply) = await _aiCopilot.AskWithAudioWavAsync(wavBytes, isHandsFree: true, externalCt: turnCts.Token);
            if (_isExplicitExit || Dispatcher.HasShutdownStarted ||
                sessionGen != Volatile.Read(ref _vadSessionGeneration) ||
                chatGen != Volatile.Read(ref _chatGeneration))
                return;

            await FlushPendingAiStreamChunksAsync();
            if (_isExplicitExit || Dispatcher.HasShutdownStarted ||
                sessionGen != Volatile.Read(ref _vadSessionGeneration) ||
                chatGen != Volatile.Read(ref _chatGeneration))
                return;
            _pendingVoiceCmdrBubble = false;
            if (!string.IsNullOrWhiteSpace(reply))
            {
                if (!_voiceTranscriptAppendedForCurrentTurn && !string.IsNullOrWhiteSpace(transcript))
                {
                    _voiceTranscriptAppendedForCurrentTurn = true;
                    AppendAiChatLine("CMDR", transcript, sentAt);
                }
                FinishAiStreamOrAppend(GetCovasSpeakerLabel(), reply);
            }
            else if (_aiStreamLineOpen)
            {
                CloseAiStreamLine();
            }
            UpdateAiLatencyStatusBar();
        }
        catch (OperationCanceledException)
        {
            if (_aiStreamLineOpen)
                CloseAiStreamLine();
        }
        catch (Exception ex)
        {
            if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                return;
            AppDiagnosticsLogger.Error("AI.HandsFree", "Unexpected error processing hands-free VAD voice utterance.", ex);
            SetStatusBarMessage($"⚠ COVAS: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
        finally
        {
            if (turnCts is not null)
            {
                ClearLinkedAiTurnCts(turnCts);
                turnCts.Dispose();
            }
            _pendingVoiceCmdrBubble = false;
            if (turnGen > 0 && _aiTurnGeneration == turnGen && !_isExplicitExit && !Dispatcher.HasShutdownStarted)
            {
                if (_aiStreamLineOpen)
                    CloseAiStreamLine();
                SetAiBusy(false);
            }
            if (sessionGen == Volatile.Read(ref _vadSessionGeneration))
            {
                _aiHandsFreeProcessing = false;
                if (_aiHandsFreeActive && !_isExplicitExit && !Dispatcher.HasShutdownStarted && ViewActivity.BtnAiHandsFree is not null)
                {
                    ViewActivity.BtnAiHandsFree.Content = "🟢";
                    ViewActivity.BtnAiHandsFree.ToolTip = ops["aiHandsFreeListening"];
                    System.Windows.Automation.AutomationProperties.SetName(ViewActivity.BtnAiHandsFree, ops["aiHandsFreeListening"]);
                }
            }
        }
    }

    private long _vadBargeInGraceUntilTick;

    private void ResetVadBufferState()
    {
        lock (_vadLock)
        {
            _vadPreBuffer.Clear();
            _vadUtterancePcm?.Dispose();
            _vadUtterancePcm = null;
            _vadInSpeech = false;
            _vadSpeechFrames = 0;
            _vadSilenceFrames = 0;
            _vadBargeInFrames = 0;
            _vadBargeInGraceUntilTick = 0;
        }
    }

    private static byte[] WrapPcm16AsWav(byte[] pcmData, int sampleRate, int channels)
    {
        byte[] conditioned = AudioPlaybackHelper.ProcessVoicePcmForRecognition(pcmData, sampleRate, channels);
        using var ms = new MemoryStream();
        using (var writer = new NAudio.Wave.WaveFileWriter(ms, new NAudio.Wave.WaveFormat(sampleRate, 16, channels)))
        {
            writer.Write(conditioned, 0, conditioned.Length);
        }
        return ms.ToArray();
    }

    private bool _aiStreamLineOpen;
    private bool _aiStreamReceivedChunkThisTurn;
    private string _lastCovasBubbleText = "";
    private long _lastCovasBubbleTick;
    private bool _voiceTranscriptAppendedForCurrentTurn;
    private DateTime _currentVoiceSentAt;

    private bool _pendingVoiceCmdrBubble;
    private DateTime _pendingVoiceCmdrTimestamp;

    private void HandleAiVoiceTranscriptReady(string transcript)
    {
        if (string.IsNullOrWhiteSpace(transcript) ||
            _isExplicitExit ||
            Dispatcher.HasShutdownStarted ||
            _voiceTranscriptAppendedForCurrentTurn ||
            Volatile.Read(ref _voiceTurnChatGen) != Volatile.Read(ref _chatGeneration))
            return;
        _voiceTranscriptAppendedForCurrentTurn = true;
        _pendingVoiceCmdrBubble = false;
        AppendAiChatLine("CMDR", transcript, _currentVoiceSentAt == default ? DateTime.Now : _currentVoiceSentAt);
    }

    private string GetCovasSpeakerLabel()
    {
        if (string.Equals(_configService.Current.AiThinkingMode, "auto", StringComparison.OrdinalIgnoreCase))
            return _aiCopilot.LastThinkingUsed ? "COVAS 🧠" : "COVAS ⚡";
        return "COVAS";
    }

    private void UpdateAiLatencyStatusBar()
    {
        if (_aiCopilot.LastResponseLatencyMs <= 0)
            return;

        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        string ttft = _aiCopilot.LastFirstTokenLatencyMs > 0
            ? $" ({string.Format(ops["aiFirstWord"], (_aiCopilot.LastFirstTokenLatencyMs / 1000.0).ToString("0.0", UiCulture))})"
            : "";
        string thinkTag = string.Equals(_configService.Current.AiThinkingMode, "auto", StringComparison.OrdinalIgnoreCase)
            ? (_aiCopilot.LastThinkingUsed ? $" · {ops["aiThinkingModeTag"]}" : $" · {ops["aiFastMode"]}")
            : "";
        SetStatusBarMessage($"COVAS: {(_aiCopilot.LastResponseLatencyMs / 1000.0).ToString("0.0", UiCulture)} s{ttft}{thinkTag} · {_aiCopilot.GetActiveProviderSummary()}");
    }

    private void FlushAiStreamUiNow()
    {
        _aiStreamUiFlushTimer?.Stop();
        if (!_aiStreamUiDirty || _isExplicitExit || Dispatcher.HasShutdownStarted)
        {
            _aiStreamUiDirty = false;
            return;
        }
        _aiStreamUiDirty = false;
        if (_activeStreamTextBox is not null && _activeStreamBuffer.Length > _activeStreamFlushedLength)
        {
            string delta = _activeStreamBuffer.ToString(_activeStreamFlushedLength, _activeStreamBuffer.Length - _activeStreamFlushedLength);
            _activeStreamTextBox.AppendText(delta);
            _activeStreamFlushedLength = _activeStreamBuffer.Length;
        }
        ViewActivity.AiChatScrollViewer?.ScrollToEnd();
    }

    private Task FlushPendingAiStreamChunksAsync()
    {
        FlushAiStreamUiNow();
        return Dispatcher.InvokeAsync(static () => { }, System.Windows.Threading.DispatcherPriority.Background).Task;
    }

    private const int MaxAiChatBubbles = 150;

    private readonly List<string> _aiChatExportLines = new();
    private System.Windows.Controls.Border? _activeStreamBubble;
    private System.Windows.Controls.TextBox? _activeStreamTextBox;
    private readonly System.Text.StringBuilder _activeStreamBuffer = new();
    private int _activeStreamFlushedLength;
    private string _activeStreamSpeaker = "COVAS";
    private DateTime _activeStreamTimestamp;

    private void AppendAiChatExportLine(string line)
    {
        _aiChatExportLines.Add(line);
        while (_aiChatExportLines.Count > MaxAiChatBubbles)
            _aiChatExportLines.RemoveAt(0);
    }

    private (System.Windows.Controls.TextBox Body, System.Windows.Controls.Border Bubble)? AddAiChatBubble(
        string speaker,
        string message,
        DateTime ts,
        int? insertIndex = null)
    {
        if (ViewActivity.AiChatMessagesPanel is null)
            return null;

        while (ViewActivity.AiChatMessagesPanel.Children.Count >= MaxAiChatBubbles)
        {
            int removeIdx = ReferenceEquals(ViewActivity.AiChatMessagesPanel.Children[0], _activeStreamBubble) ? 1 : 0;
            if (removeIdx >= ViewActivity.AiChatMessagesPanel.Children.Count)
                break;
            ViewActivity.AiChatMessagesPanel.Children.RemoveAt(removeIdx);
            if (insertIndex is int curIdx && removeIdx < curIdx)
                insertIndex = Math.Max(0, curIdx - 1);
        }

        bool isUser = string.Equals(speaker, "CMDR", StringComparison.OrdinalIgnoreCase);
        var header = new System.Windows.Controls.TextBlock
        {
            Text = $"{speaker}  ·  {ts:HH:mm:ss}",
            FontSize = 10.5,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 2)
        };
        header.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, isUser ? "HudAccentBrush" : "HudSecondaryBrush");

        var body = new System.Windows.Controls.TextBox
        {
            Text = message,
            IsReadOnly = true,
            IsUndoEnabled = false,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            IsTabStop = false,
            Cursor = System.Windows.Input.Cursors.IBeam
        };
        body.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "HudTextBrush");
        body.SetResourceReference(System.Windows.Controls.Primitives.TextBoxBase.SelectionBrushProperty, "HudAccentBrush");

        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(body);

        var bubble = new Border
        {
            MaxWidth = 580,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 6, 10, 6),
            HorizontalAlignment = isUser ? System.Windows.HorizontalAlignment.Right : System.Windows.HorizontalAlignment.Left,
            Margin = isUser ? new Thickness(48, 0, 0, 5) : new Thickness(0, 0, 48, 5),
            BorderThickness = isUser ? new Thickness(1, 1, 2.5, 1) : new Thickness(2.5, 1, 1, 1),
            Child = stack
        };
        bubble.SetResourceReference(Border.BackgroundProperty, isUser ? "HudPanelAltBrush" : "HudPanelBrush");
        bubble.SetResourceReference(Border.BorderBrushProperty, isUser ? "HudAccentBrush" : "HudBorderBrush");

        long lastTapTick = 0;
        void CopyBubbleText()
        {
            string txt = body.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(txt)) return;
            if (TrySetClipboardText(txt))
                SetStatusBarMessage($"✓ 📋 {speaker}");
        }
        bubble.PreviewMouseLeftButtonDown += (_, ev) =>
        {
            if (ev.ClickCount == 2)
                CopyBubbleText();
        };
        bubble.PreviewTouchDown += (_, _) =>
        {
            long now = Environment.TickCount64;
            if (now - lastTapTick <= 360)
            {
                lastTapTick = 0;
                CopyBubbleText();
            }
            else
            {
                lastTapTick = now;
            }
        };

        if (insertIndex is int idx && idx >= 0 && idx <= ViewActivity.AiChatMessagesPanel.Children.Count)
            ViewActivity.AiChatMessagesPanel.Children.Insert(idx, bubble);
        else
            ViewActivity.AiChatMessagesPanel.Children.Add(bubble);

        ViewActivity.AiChatScrollViewer?.ScrollToEnd();
        return (body, bubble);
    }

    private void AppendAiStreamChunk(string chunk)
    {
        if (_isExplicitExit ||
            Dispatcher.HasShutdownStarted ||
            !_isAiBusy ||
            !_configService.Current.EnableAiCopilot ||
            Volatile.Read(ref _activeStreamChatGen) != Volatile.Read(ref _chatGeneration) ||
            string.IsNullOrEmpty(chunk) ||
            ViewActivity.AiChatMessagesPanel is null)
        {
            return;
        }
        if (_pendingVoiceCmdrBubble)
        {
            _pendingVoiceCmdrBubble = false;
            _voiceTranscriptAppendedForCurrentTurn = true;
            AppendAiChatLine("CMDR", OperationsTranslations.ForLanguage(_uiLanguage)["aiVoiceCommandLabel"], _pendingVoiceCmdrTimestamp == default ? DateTime.Now : _pendingVoiceCmdrTimestamp);
        }
        if (!_aiStreamLineOpen || _activeStreamTextBox is null)
        {
            _aiStreamLineOpen = true;
            _aiStreamReceivedChunkThisTurn = true;
            _activeStreamSpeaker = GetCovasSpeakerLabel();
            _activeStreamTimestamp = DateTime.Now;
            _activeStreamBuffer.Clear();
            _activeStreamFlushedLength = 0;
            var created = AddAiChatBubble(_activeStreamSpeaker, "", _activeStreamTimestamp);
            _activeStreamTextBox = created?.Body;
            _activeStreamBubble = created?.Bubble;
        }
        _activeStreamBuffer.Append(chunk);
        _aiStreamUiDirty = true;
        if (_aiStreamUiFlushTimer is null)
        {
            _aiStreamUiFlushTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(33)
            };
            _aiStreamUiFlushTimer.Tick += (_, _) => FlushAiStreamUiNow();
        }
        if (!_aiStreamUiFlushTimer.IsEnabled)
            _aiStreamUiFlushTimer.Start();
    }

    private void CloseAiStreamLine()
    {
        if (!_aiStreamLineOpen)
            return;
        FlushAiStreamUiNow();
        _aiStreamLineOpen = false;
        string finalText = _activeStreamBuffer.ToString().Trim();
        if (!string.IsNullOrWhiteSpace(finalText))
        {
            AppendAiChatExportLine($"[{_activeStreamTimestamp:HH:mm:ss}] {_activeStreamSpeaker}: {finalText}");
            _lastCovasBubbleText = finalText;
            _lastCovasBubbleTick = Environment.TickCount64;
        }
        _activeStreamBubble = null;
        _activeStreamTextBox = null;
        _activeStreamBuffer.Clear();
        _activeStreamFlushedLength = 0;
        ViewActivity.AiChatScrollViewer?.ScrollToEnd();
    }

    private void FinishAiStreamOrAppend(string speaker, string fullReply)
    {
        if (_aiStreamLineOpen && _activeStreamTextBox is not null)
        {
            string trimmedFinal = (fullReply ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(trimmedFinal))
            {
                _activeStreamBuffer.Clear();
                _activeStreamBuffer.Append(trimmedFinal);
                _activeStreamTextBox.Text = trimmedFinal;
                _activeStreamFlushedLength = trimmedFinal.Length;
            }
            CloseAiStreamLine();
            return;
        }
        if (_aiStreamReceivedChunkThisTurn)
            return;
        string trimmed = (fullReply ?? "").Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return;
        if (string.Equals(trimmed, _lastCovasBubbleText, StringComparison.Ordinal) &&
            Environment.TickCount64 - _lastCovasBubbleTick < 5000)
            return;
        AppendAiChatLine(speaker, trimmed);
        _lastCovasBubbleText = trimmed;
        _lastCovasBubbleTick = Environment.TickCount64;
    }

    private void SyncConfigProposalToUi()
    {
        if (_configService is null)
            return;
        bool prev = _suppressEvents;
        _suppressEvents = true;
        try
        {
            var cfg = _configService.Current;
            LoadV3IntegrationsConfigToUi(cfg);
            if (_settingsView is { } sv)
            {
                sv.ChkEnableEdsmSync.IsChecked = cfg.EnableEdsmSync;
                sv.ChkEnableInaraSync.IsChecked = cfg.EnableInaraSync;
                sv.ChkEnableEddnUpload.IsChecked = cfg.EnableEddnUpload;
                sv.ChkEnableFrontierCapi.IsChecked = cfg.EnableFrontierCapi;
                sv.ChkEnableSpanshSystemData.IsChecked = cfg.EnableSpanshSystemData;
                UpdateCommunitySyncVisibility();
                RefreshCommunitySyncStatus();
                RefreshFrontierCapiUi();
                sv.ChkAiRequireWakeWord.IsChecked = cfg.AiRequireWakeWord;
                sv.TxtAiWakeWord.Text = string.IsNullOrWhiteSpace(cfg.AiWakeWord) ? "COVAS" : cfg.AiWakeWord;
                sv.ChkAiWakeWordFollowUp.IsChecked = cfg.AiWakeWordFollowUpEnabled;
                int fSecs = Math.Clamp(cfg.AiWakeWordFollowUpSeconds, 5, 60);
                sv.SldAiWakeWordFollowUpSeconds.Value = fSecs;
                sv.TxtAiWakeWordFollowUpValue.Text = $"{fSecs} s";
                sv.AiWakeWordFollowUpPanel.Visibility = cfg.AiWakeWordFollowUpEnabled ? Visibility.Visible : Visibility.Collapsed;
                sv.ChkAiPttAutoStop.IsChecked = cfg.AiPttAutoStopOnSilence;
                sv.ChkAiAutoDisableWhenNoMic.IsChecked = cfg.AiAutoDisableWhenNoMic;
                sv.ChkAiSpeakReplies.IsChecked = cfg.AiSpeakReplies;
                sv.CmbWhisperModel.SelectedValue = cfg.WhisperModelId;
                sv.ChkWhisperUseGpuVulkan.IsChecked = cfg.WhisperUseGpuVulkan;
                sv.ChkAudioRogerBeep.IsChecked = cfg.AudioRogerBeepEnabled;
                sv.CmbVoiceDspMode.SelectedValue = cfg.AudioVoiceDspMode;
                sv.TxtFuelLowThreshold.Text = cfg.FuelLowThresholdPercent.ToString();
                sv.TxtFuelCriticalThreshold.Text = cfg.FuelCriticalThresholdPercent.ToString();
                sv.TxtHullCriticalThreshold.Text = cfg.HullCriticalThresholdPercent.ToString();
                double clampedGrav = Math.Round(Math.Clamp(cfg.HighGravityThresholdG, 0.5, 5.0), 1);
                sv.SldHighGravityThreshold.Value = clampedGrav;
                sv.TxtHighGravityThresholdVal.Text = $"{clampedGrav:F1} G";
                int clampedRate = Math.Clamp(cfg.SpeechRate, -5, 5);
                sv.SldSpeechRate.Value = clampedRate;
                sv.TxtSpeechRate.Text = clampedRate.ToString("+0;-0;0");
            }
            RefreshAudioMixerUi();
            RefreshMicrophoneAvailabilityUi();
            RefreshWhisperStatusUi();
            RefreshCovasProposalPopup();
        }
        finally
        {
            _suppressEvents = prev;
        }
    }

    private string _activePopupProposalId = "";

    private void RefreshCovasProposalPopup()
    {
        if (CovasProposalPopup is null || TxtCovasProposalQuestion is null)
            return;
        var pending = _aiCopilot.GetPendingConfigProposals();
        if (pending.Count == 0)
        {
            _activePopupProposalId = "";
            CovasProposalPopup.Visibility = Visibility.Collapsed;
            if (BtnApplyAllCovasProposals is not null)
                BtnApplyAllCovasProposals.Visibility = Visibility.Collapsed;
            return;
        }
        var next = pending[0];
        _activePopupProposalId = next.Id;
        if (TxtCovasProposalTag is not null)
            TxtCovasProposalTag.Text = pending.Count > 1 ? $"🤖 COVAS · 1/{pending.Count}" : "🤖 COVAS";
        if (BtnApplyAllCovasProposals is not null)
            BtnApplyAllCovasProposals.Visibility = pending.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        TxtCovasProposalQuestion.Text = next.QuestionSummary;
        CovasProposalPopup.Visibility = Visibility.Visible;
    }

    private void BtnApplyAllCovasProposals_Click(object sender, RoutedEventArgs e)
    {
        var (count, msg) = _aiCopilot.ApplyAllConfigProposals();
        SetStatusBarMessage(count > 0 ? $"✓ {msg}" : $"⚠ {msg}");
        RefreshCovasProposalPopup();
    }

    private void BtnApplyCovasProposal_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_activePopupProposalId))
            return;
        string id = _activePopupProposalId;
        var (ok, msg) = _aiCopilot.ApplyConfigProposal(id);
        SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
        RefreshCovasProposalPopup();
    }

    private void BtnDismissCovasProposal_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_activePopupProposalId))
            _aiCopilot.DismissConfigProposal(_activePopupProposalId);
        RefreshCovasProposalPopup();
        ObserveBackgroundTask("COVAS Dismiss Proposal Broadcast", _webServer.BroadcastStateAsync());
    }

    private void AppendProactiveAiChatLine(string speaker, string message)
    {
        if (string.IsNullOrWhiteSpace(message) || ViewActivity.AiChatMessagesPanel is null)
            return;

        if (_aiStreamLineOpen && _activeStreamBubble is not null)
        {
            int streamIdx = ViewActivity.AiChatMessagesPanel.Children.IndexOf(_activeStreamBubble);
            DateTime ts = DateTime.Now;
            AddAiChatBubble(speaker, message.Trim(), ts, streamIdx >= 0 ? streamIdx : null);
            AppendAiChatExportLine($"[{ts:HH:mm:ss}] {speaker}: {message.Trim()}");
            return;
        }

        AppendAiChatLine(speaker, message);
    }

    private void AppendAiChatLine(string speaker, string message, DateTime? timestamp = null)
    {
        if (string.IsNullOrWhiteSpace(message) || ViewActivity.AiChatMessagesPanel is null)
            return;
        if (_aiStreamLineOpen)
            CloseAiStreamLine();
        DateTime ts = timestamp ?? DateTime.Now;
        AddAiChatBubble(speaker, message.Trim(), ts);
        AppendAiChatExportLine($"[{ts:HH:mm:ss}] {speaker}: {message.Trim()}");
    }

    /// <summary>
    /// Saves the commander's live planetary coordinates as a surface bookmark when requested by COVAS.
    /// </summary>
    private void HandleAiSurfaceBookmarkSave(string label)
    {
        if (ViewNavigation.TxtBookmarkLabel is null)
            return;
        ViewNavigation.TxtBookmarkLabel.Text = label;
        BtnSaveSurfaceBookmark_Click(this, new RoutedEventArgs());
    }

    /// <summary>
    /// Targets either the latest exobiology sample or a saved surface bookmark in the live surface compass.
    /// </summary>
    private void HandleAiSurfaceNavigate(string target)
    {
        if (target.StartsWith("COORDS:", StringComparison.OrdinalIgnoreCase))
        {
            string[] parts = target["COORDS:".Length..].Split('|', 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && ViewNavigation.TxtTargetLat is not null && ViewNavigation.TxtTargetLon is not null)
            {
                ViewNavigation.TxtTargetLat.Text = parts[0];
                ViewNavigation.TxtTargetLon.Text = parts[1];
                UpdateSurfaceGuidance(GetDesktopSanitizedState());
            }
            return;
        }

        if (target.Equals("exo", StringComparison.OrdinalIgnoreCase) ||
            target.Equals("exobiology", StringComparison.OrdinalIgnoreCase) ||
            target.Equals("exobiologia", StringComparison.OrdinalIgnoreCase) ||
            target.Equals("exobiología", StringComparison.OrdinalIgnoreCase))
        {
            BtnTargetLastExoSample_Click(this, new RoutedEventArgs());
            return;
        }

        SurfaceBookmarkItem? match;
        lock (ConfigService.StateSyncRoot)
        {
            match = _configService.Current.SurfaceBookmarks?
                .FirstOrDefault(b => b.Label.Contains(target, StringComparison.OrdinalIgnoreCase));
        }
        if (match is not null && ViewNavigation.TxtTargetLat is not null && ViewNavigation.TxtTargetLon is not null)
        {
            ViewNavigation.TxtTargetLat.Text = match.Latitude.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);
            ViewNavigation.TxtTargetLon.Text = match.Longitude.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);
            UpdateSurfaceGuidance(GetDesktopSanitizedState());
        }
    }

    /// <summary>
    /// Runs a Spansh ship/module search with optional Li Yong-Rui discount filter from COVAS.
    /// </summary>
    private void HandleAiSpanshItemSearch(string query, bool lyrDiscount)
    {
        if (ViewNavigation.TxtSpanshItemQuery is null)
            return;
        ViewNavigation.TxtSpanshItemQuery.Text = query;
        if (ViewNavigation.ChkSpanshLyrDiscount is not null)
            ViewNavigation.ChkSpanshLyrDiscount.IsChecked = lyrDiscount;
        BtnSearchSpanshItem_Click(this, new RoutedEventArgs());
    }

    /// <summary>
    /// Opens the active ship loadout in EDSY or Coriolis when requested by COVAS.
    /// </summary>
    private void HandleAiExportShip(string target)
    {
        if (target.Equals("coriolis", StringComparison.OrdinalIgnoreCase))
            BtnExportCoriolis_Click(this, new RoutedEventArgs());
        else
            BtnExportEdsy_Click(this, new RoutedEventArgs());
    }

    /// <summary>
    /// Switches the active HUDnopy tab or toggles the Click-Through Overlay from a COVAS command.
    /// </summary>
    private void HandleAiUiNavigation(string target)
    {
        if (target is "overlay" or "minihud" or "mini-hud" or "mini")
        {
            BtnToggleOverlay_Click(this, new RoutedEventArgs());
            return;
        }
        if (target is "fullscreen" or "pantalla completa")
        {
            if (!_isFullscreen)
                ToggleFullscreen();
            return;
        }
        if (target is "normal" or "windowed" or "ventana")
        {
            if (_isFullscreen)
                ToggleFullscreen();
            return;
        }

        int? tabIndex = target switch
        {
            "dashboard" or "panel" => 0,
            "flight" or "vuelo" or "combat" => 1,
            "navigation" or "navegacion" or "carrier" or "route" => 2,
            "operations" or "operaciones" or "missions" or "mining" => 3,
            "inventory" or "inventario" or "market" or "cargo" or "shipyard" => 4,
            "activity" or "actividad" or "galnet" or "journal" => 5,
            "controls" or "botonera" or "deck" => 6,
            _ => null
        };

        if (tabIndex.HasValue)
            SwitchView(tabIndex.Value);
    }

    private void HandleAiSpanshMining(string mineral)
    {
        if (ViewOperations.CmbSpanshMiningMineral is null)
            return;
        var match = ViewOperations.CmbSpanshMiningMineral.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(i => string.Equals(i.Content?.ToString(), mineral, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
            ViewOperations.CmbSpanshMiningMineral.SelectedItem = match;
        else
            ViewOperations.CmbSpanshMiningMineral.SelectedValue = mineral;
        BtnSearchMiningRings_Click(this, new RoutedEventArgs());
    }

    private void HandleAiWishlistAdd(string blueprintId)
    {
        if (string.Equals(blueprintId, "__CLEAR__", StringComparison.OrdinalIgnoreCase))
        {
            bool changed = false;
            lock (ConfigService.StateSyncRoot)
            {
                if (_configService.Current.EngineeringWishlistBlueprints is { Count: > 0 } list)
                {
                    list.Clear();
                    changed = true;
                }
            }
            if (changed)
                TrySaveConfig("COVAS Wishlist Clear");
            _lastWishlistSignature = null;
            UpdateEngineeringWishlistUi(_fileWatcher.State);
            return;
        }

        var match = EngineeringWishlistService.Catalog.FirstOrDefault(b =>
            string.Equals(b.Id, blueprintId, StringComparison.OrdinalIgnoreCase) ||
            b.DisplayName.Contains(blueprintId, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            return;

        bool added = false;
        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.EngineeringWishlistBlueprints ??= new List<string>();
            if (!_configService.Current.EngineeringWishlistBlueprints.Contains(match.Id, StringComparer.OrdinalIgnoreCase))
            {
                _configService.Current.EngineeringWishlistBlueprints.Add(match.Id);
                added = true;
            }
        }
        if (added)
        {
            TrySaveConfig("COVAS Wishlist Add");
            _lastWishlistSignature = null;
            UpdateEngineeringWishlistUi(_fileWatcher.State);
        }
    }

    private void HandleAiTritiumCalc(double lightYears)
    {
        if (ViewNavigation.TxtCarrierRouteLy is null || !double.IsFinite(lightYears) || lightYears <= 0)
            return;
        double clamped = Math.Min(lightYears, 100_000.0);
        ViewNavigation.TxtCarrierRouteLy.Text = Math.Round(clamped).ToString(System.Globalization.CultureInfo.InvariantCulture);
        UpdateCarrierTritiumCalc(GetDesktopSanitizedState());
    }

    internal void BtnCopyAiChat_Click(object sender, RoutedEventArgs e)
    {
        if (_aiChatExportLines.Count == 0)
            return;
        if (TrySetClipboardText(string.Join("\n\n", _aiChatExportLines)))
            SetStatusBarMessage("✓ 📋 COVAS");
    }

    internal void BtnExportAiChat_Click(object sender, RoutedEventArgs e)
    {
        if (_aiChatExportLines.Count == 0)
            return;

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "Markdown (*.md)|*.md|Text (*.txt)|*.txt",
            FileName = $"HUDnopy-COVAS-{DateTime.Now:yyyyMMdd-HHmm}.md"
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            if (JournalEventHelpers.HasReparsePointInPath(dialog.FileName))
            {
                SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["statusSymlinkWriteBlocked"]}");
                return;
            }
            JournalEventHelpers.AtomicWriteUtf8File(dialog.FileName, "# HUDnopy COVAS Chat Log\n\n" + string.Join("\n\n", _aiChatExportLines));
            SetStatusBarMessage($"✓ {string.Format(OperationsTranslations.ForLanguage(_uiLanguage)["exportSuccess"], Path.GetFileName(dialog.FileName))}");
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("AI.Export", $"Failed to export COVAS chat log: {ex.Message}");
            SetStatusBarMessage($"⚠ {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    // =========================================================================
    // Global Push-to-Talk Hotkey (Win32 RegisterHotKey — works in Fullscreen/VR)
    // =========================================================================

    private const int WmHotKey = 0x0312;
    private const int GlobalPttHotKeyId = 0x4855; // "HU"
    private System.Windows.Interop.HwndSource? _hotkeyHwndSource;
    private bool _globalPttRegistered;

    [System.Runtime.InteropServices.LibraryImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [System.Runtime.InteropServices.LibraryImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool UnregisterHotKey(IntPtr hWnd, int id);

    private void RegisterGlobalPttHotkey()
    {
        UnregisterGlobalPttHotkey();

        if (!_configService.Current.EnableAiCopilot || !_configService.Current.AiGlobalPttHotkeyEnabled)
            return;

        var helper = new System.Windows.Interop.WindowInteropHelper(this);
        if (helper.Handle == IntPtr.Zero)
            return;

        _hotkeyHwndSource ??= System.Windows.Interop.HwndSource.FromHwnd(helper.Handle);
        if (_hotkeyHwndSource is null)
            return;

        _hotkeyHwndSource.RemoveHook(GlobalHotKeyWndProc);

        var (mods, vk) = ParseGlobalHotkey(_configService.Current.AiGlobalPttHotkey);
        _globalPttRegistered = RegisterHotKey(helper.Handle, GlobalPttHotKeyId, mods, vk);
        if (_globalPttRegistered)
        {
            _hotkeyHwndSource.AddHook(GlobalHotKeyWndProc);
        }
        else
        {
            AppDiagnosticsLogger.Warn("AI.Hotkey", $"Global PTT hotkey '{_configService.Current.AiGlobalPttHotkey}' could not be registered.");
            if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                SetStatusBarMessage($"⚠ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["pttHotkeyFailed"], _configService.Current.AiGlobalPttHotkey)}");
        }
    }

    private void UnregisterGlobalPttHotkey()
    {
        if (_globalPttRegistered)
        {
            var helper = new System.Windows.Interop.WindowInteropHelper(this);
            if (helper.Handle != IntPtr.Zero)
                UnregisterHotKey(helper.Handle, GlobalPttHotKeyId);
            _globalPttRegistered = false;
        }
        _hotkeyHwndSource?.RemoveHook(GlobalHotKeyWndProc);
    }

    private IntPtr GlobalHotKeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotKey && wParam == (IntPtr)GlobalPttHotKeyId)
        {
            handled = true;
            BeginUiDispatch(() => BtnAiVoiceInput_Click(this, new RoutedEventArgs()));
        }
        return IntPtr.Zero;
    }

    internal static (uint Modifiers, uint VirtualKey) ParseGlobalHotkey(string? spec, string? fallbackSpec = null)
    {
        const uint ModAlt = 0x0001;
        const uint ModControl = 0x0002;
        const uint ModShift = 0x0004;
        const uint ModNoRepeat = 0x4000;
        var defaultBinding = fallbackSpec is not null && !string.Equals(spec, fallbackSpec, StringComparison.OrdinalIgnoreCase)
            ? ParseGlobalHotkey(fallbackSpec, null)
            : (ModControl | ModAlt | ModNoRepeat, (uint)0x56);

        if (string.IsNullOrWhiteSpace(spec))
            return defaultBinding;

        uint mods = ModNoRepeat;
        uint vk = 0;
        bool isFunctionKey = false;
        foreach (string rawPart in spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (rawPart.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                rawPart.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                mods |= ModControl;
            }
            else if (rawPart.Equals("Alt", StringComparison.OrdinalIgnoreCase))
            {
                mods |= ModAlt;
            }
            else if (rawPart.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                mods |= ModShift;
            }
            else if (rawPart.Equals("Space", StringComparison.OrdinalIgnoreCase))
            {
                vk = 0x20;
            }
            else if (rawPart.Length == 1)
            {
                char ch = char.ToUpperInvariant(rawPart[0]);
                if (ch is (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
                    vk = ch;
                else
                    return defaultBinding;
            }
            else if (rawPart.Length >= 2 &&
                     rawPart[0] is 'F' or 'f' &&
                     int.TryParse(rawPart.AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int fKey) &&
                     fKey is >= 1 and <= 24)
            {
                vk = (uint)(0x70 + (fKey - 1));
                isFunctionKey = true;
            }
            else
            {
                return defaultBinding;
            }
        }

        bool hasModifier = (mods & (ModControl | ModAlt | ModShift)) != 0;
        return vk != 0 && (isFunctionKey || hasModifier) ? (mods, vk) : defaultBinding;
    }

    internal void CmbAiSttEngine_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || _configService is null || sv.CmbAiSttEngine?.SelectedValue is not string engine)
            return;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.AiSttEngine = engine;
        TrySaveConfig("STT Engine");
        if (!string.Equals(engine, "whisper_local", StringComparison.OrdinalIgnoreCase))
        {
            _whisperStt.StopResidentServer();
        }
        else if (!_whisperStt.IsEngineInstalled() || !_whisperStt.IsModelInstalled(_configService.Current.WhisperModelId))
        {
            SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["whisperNotInstalled"]}");
        }
        RefreshWhisperStatusUi();
        if (_webServer is not null)
            ObserveBackgroundTask("Whisper Settings Broadcast", _webServer.BroadcastStateAsync());
    }

    internal void CmbWhisperModel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || _configService is null || sv.CmbWhisperModel?.SelectedValue is not string modelId)
            return;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.WhisperModelId = modelId;
        TrySaveConfig("Whisper Model");
        _whisperStt.StopResidentServer();
        RefreshWhisperStatusUi();
        if (_webServer is not null)
            ObserveBackgroundTask("Whisper Settings Broadcast", _webServer.BroadcastStateAsync());
    }

    private bool _whisperInstallInProgress;

    internal async void BtnInstallWhisper_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Whisper Offline Install", async () =>
        {
            if (_settingsView is not { } sv || _whisperInstallInProgress) return;
            if (sv.BtnInstallWhisper is null)
                return;

            _whisperInstallInProgress = true;
            sv.BtnInstallWhisper.IsEnabled = false;
            if (sv.CmbWhisperModel is not null)
                sv.CmbWhisperModel.IsEnabled = false;
            if (sv.BtnInstallWhisperVulkan is not null)
                sv.BtnInstallWhisperVulkan.IsEnabled = false;
            string modelId;
            lock (ConfigService.StateSyncRoot)
                modelId = _configService.Current.WhisperModelId;
            var progress = new Progress<string>(msg =>
            {
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                SetStatusBarMessage($"🎤 Whisper: {msg}");
            });
            try
            {
                var (ok, msg) = await _whisperStt.EnsureInstalledAsync(modelId, progress, _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
                if (ok && _webServer is not null)
                    ObserveBackgroundTask("Whisper Settings Broadcast", _webServer.BroadcastStateAsync());
            }
            catch (OperationCanceledException)
            {
                // Cancelled on shutdown
            }
            finally
            {
                _whisperInstallInProgress = false;
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                {
                    sv.BtnInstallWhisper.IsEnabled = true;
                    if (sv.CmbWhisperModel is not null)
                        sv.CmbWhisperModel.IsEnabled = true;
                    if (sv.BtnInstallWhisperVulkan is not null)
                        sv.BtnInstallWhisperVulkan.IsEnabled = _whisperStt.IsVulkanSupportedPlatform;
                    RefreshWhisperStatusUi();
                }
            }
        });

    internal void ChkWhisperUseGpuVulkan_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv || _suppressEvents || _configService is null)
            return;

        bool enabled = sv.ChkWhisperUseGpuVulkan?.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.WhisperUseGpuVulkan = enabled;
        TrySaveConfig("Whisper GPU Vulkan");
        _whisperStt.StopResidentServer();

        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        if (enabled && !_whisperStt.IsVulkanSupportedPlatform)
            SetStatusBarMessage($"⚠ {text["whisperVulkanUnsupported"]}");
        else if (enabled && !_whisperStt.IsVulkanRuntimeInstalled())
            SetStatusBarMessage($"⚠ {text["whisperVulkanNotInstalled"]}");
        else if (enabled && _whisperStt.NeedsRestartToActivateVulkan(true))
            SetStatusBarMessage($"ℹ {text["whisperVulkanRestartNotice"]}");

        RefreshWhisperStatusUi();
    }

    internal async void BtnInstallWhisperVulkan_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Whisper Vulkan Install", async () =>
        {
            if (_settingsView is not { } sv || sv.BtnInstallWhisperVulkan is null || _whisperInstallInProgress)
                return;

            _whisperInstallInProgress = true;
            sv.BtnInstallWhisperVulkan.IsEnabled = false;
            if (sv.BtnInstallWhisper is not null)
                sv.BtnInstallWhisper.IsEnabled = false;
            if (sv.CmbWhisperModel is not null)
                sv.CmbWhisperModel.IsEnabled = false;

            var progress = new Progress<string>(msg =>
            {
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                SetStatusBarMessage($"🎮 Whisper Vulkan: {msg}");
            });
            try
            {
                var (ok, msg) = await _whisperStt.EnsureVulkanRuntimeInstalledAsync(progress, _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
            }
            catch (OperationCanceledException)
            {
                // Cancelled on shutdown
            }
            finally
            {
                _whisperInstallInProgress = false;
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                {
                    sv.BtnInstallWhisperVulkan.IsEnabled = _whisperStt.IsVulkanSupportedPlatform;
                    if (sv.BtnInstallWhisper is not null)
                        sv.BtnInstallWhisper.IsEnabled = true;
                    if (sv.CmbWhisperModel is not null)
                        sv.CmbWhisperModel.IsEnabled = true;
                    RefreshWhisperStatusUi();
                }
            }
        });

    private void RefreshWhisperStatusUi()
    {
        if (_settingsView is not { } sv) return;
        if (sv.BtnInstallWhisper is null || _whisperStt is null)
            return;

        string modelId;
        bool useVulkan;
        lock (ConfigService.StateSyncRoot)
        {
            modelId = _configService.Current.WhisperModelId;
            useVulkan = _configService.Current.WhisperUseGpuVulkan;
        }
        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        bool ready = _whisperStt.IsEngineInstalled() && _whisperStt.IsModelInstalled(modelId);
        sv.BtnInstallWhisper.Content = ready
            ? $"✓ Whisper ({modelId})"
            : text["whisperInstallBtn"];
        sv.BtnInstallWhisper.IsEnabled = !_whisperInstallInProgress;
        if (sv.CmbWhisperModel is not null)
            sv.CmbWhisperModel.IsEnabled = !_whisperInstallInProgress;

        bool vulkanSupported = _whisperStt.IsVulkanSupportedPlatform;
        bool vulkanInstalled = vulkanSupported && _whisperStt.IsVulkanRuntimeInstalled();
        if (sv.BtnInstallWhisperVulkan is not null)
        {
            sv.BtnInstallWhisperVulkan.IsEnabled = vulkanSupported && !_whisperInstallInProgress;
            sv.BtnInstallWhisperVulkan.Content = vulkanInstalled
                ? text["whisperVulkanReadyBtn"]
                : text["whisperVulkanInstallBtn"];
        }
        if (sv.TxtWhisperBackendStatus is not null)
        {
            if (useVulkan && !vulkanSupported)
                sv.TxtWhisperBackendStatus.Text = $"⚠ {text["whisperVulkanUnsupported"]}";
            else if (useVulkan && !vulkanInstalled)
                sv.TxtWhisperBackendStatus.Text = $"⚠ {text["whisperVulkanNotInstalled"]}";
            else if (_whisperStt.NeedsRestartToActivateVulkan(useVulkan))
                sv.TxtWhisperBackendStatus.Text = $"ℹ {text["whisperVulkanRestartNotice"]}";
            else if (useVulkan && !WhisperSttService.IsVulkanLoaderAvailable())
                sv.TxtWhisperBackendStatus.Text = text["whisperVulkanLoaderUnavailable"];
            else if (useVulkan && _whisperStt.IsVulkanSessionFallbackActive)
                sv.TxtWhisperBackendStatus.Text = text["whisperVulkanInitFallback"];
            else
            {
                string backendLabel = _whisperStt.ActiveLoadedBackend is { } loaded
                    ? loaded.ToString()
                    : (useVulkan && vulkanInstalled && WhisperSttService.IsVulkanLoaderAvailable() ? "Vulkan" : "CPU");
                sv.TxtWhisperBackendStatus.Text = $"Backend: {backendLabel}";
            }
        }
    }

    // =========================================================================
    // Commander Logbook & Automatic Screenshot Manager (v0.8.0)
    // =========================================================================

    internal sealed record ScreenshotGridRow(
        string TimeDisplay,
        string LocationDisplay,
        string OutputFileName,
        string SizeDisplay);

    internal void BtnGenerateLogbookZeroToken_Click(object sender, RoutedEventArgs e) =>
        ObserveBackgroundTask("Generate Logbook (0-token)", GenerateLogbookFromUiAsync(useAi: false));

    internal void BtnGenerateLogbookAi_Click(object sender, RoutedEventArgs e) =>
        ObserveBackgroundTask("Generate Logbook (COVAS AI)", GenerateLogbookFromUiAsync(useAi: true));

    private bool ShouldRedactDesktopLogbook()
    {
        var privacy = GetDesktopPrivacyFlags();
        return privacy.HideLocation || privacy.HideTargetsAndCmdr || privacy.HideCredits;
    }

    private async Task GenerateLogbookFromUiAsync(bool useAi)
    {
        string scope = ViewActivity.CmbLogbookScope?.SelectedValue as string ?? "session";
        if (ViewActivity.BtnGenerateLogbookZeroToken is not null) ViewActivity.BtnGenerateLogbookZeroToken.IsEnabled = false;
        if (ViewActivity.BtnGenerateLogbookAi is not null) ViewActivity.BtnGenerateLogbookAi.IsEnabled = false;
        try
        {
            var (ok, entry, msg) = await _commanderLogbook.GenerateEntryAsync(scope, useAi, _windowLifetimeCts.Token);
            if (_isExplicitExit || Dispatcher.HasShutdownStarted) return;
            bool redactLogbook = ShouldRedactDesktopLogbook();
            string displayMsg = ok && redactLogbook
                ? "Logbook entry saved (hidden by Streamer Privacy mode)."
                : msg;
            if (ViewActivity.TxtLogbookStatus is not null)
                ViewActivity.TxtLogbookStatus.Text = ok ? $"✓ {displayMsg}" : $"⚠ {displayMsg}";
            SetStatusBarMessage(ok ? $"✓ {displayMsg}" : $"⚠ {displayMsg}");
            RefreshLogbookEntriesUi(entry?.Id);
        }
        finally
        {
            if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
            {
                if (ViewActivity.BtnGenerateLogbookZeroToken is not null) ViewActivity.BtnGenerateLogbookZeroToken.IsEnabled = true;
                if (ViewActivity.BtnGenerateLogbookAi is not null) ViewActivity.BtnGenerateLogbookAi.IsEnabled = true;
            }
        }
    }

    internal void BtnCopyLogbookMd_Click(object sender, RoutedEventArgs e)
    {
        if (ShouldRedactDesktopLogbook()) return;
        var entry = GetSelectedLogbookEntry();
        if (entry is not null && TrySetClipboardText(entry.Markdown))
            SetStatusBarMessage(OperationsTranslations.ForLanguage(_uiLanguage)["logbookMdCopied"]);
    }

    internal void BtnCopyLogbookInara_Click(object sender, RoutedEventArgs e)
    {
        if (ShouldRedactDesktopLogbook()) return;
        var entry = GetSelectedLogbookEntry();
        if (entry is not null && TrySetClipboardText(entry.InaraBbCode))
            SetStatusBarMessage(OperationsTranslations.ForLanguage(_uiLanguage)["logbookInaraCopied"]);
    }

    internal void BtnExportLogbookMd_Click(object sender, RoutedEventArgs e) =>
        RunUi("Export Logbook Markdown", () =>
        {
            if (ShouldRedactDesktopLogbook()) return;
            var entry = GetSelectedLogbookEntry();
            if (entry is null) return;
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = OperationsTranslations.ForLanguage(_uiLanguage)["logbookExportMdBtn"],
                Filter = "Markdown (*.md)|*.md|Text (*.txt)|*.txt",
                FileName = $"Logbook_{entry.CreatedUtc:yyyy-MM-dd_HH-mm-ss}_{entry.Scope}.md"
            };
            if (dlg.ShowDialog(this) == true)
            {
                _commanderLogbook.ExportEntryToMarkdownFile(entry, dlg.FileName);
                SetStatusBarMessage($"✓ {Path.GetFileName(dlg.FileName)}");
            }
        });

    internal void BtnOpenInaraLogbook_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo { FileName = "https://inara.cz/elite/cmdr-logbook/", UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Logbook", $"Failed to open Inara Logbook URL: {ex.Message}");
        }
    }

    internal void CmbLogbookSavedEntries_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        UpdateLogbookPreviewFromSelection();
    }

    internal void BtnDeleteLogbookEntry_Click(object sender, RoutedEventArgs e)
    {
        string? id = ViewActivity.CmbLogbookSavedEntries?.SelectedValue as string;
        if (!string.IsNullOrWhiteSpace(id) && _commanderLogbook.DeleteEntry(id))
            RefreshLogbookEntriesUi();
    }

    private CommanderLogbookEntry? GetSelectedLogbookEntry()
    {
        var entries = _commanderLogbook.GetEntries();
        if (entries.Count == 0) return null;
        string? id = ViewActivity.CmbLogbookSavedEntries?.SelectedValue as string;
        return entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase)) ?? entries[0];
    }

    internal void RefreshLogbookEntriesUi(string? selectId = null)
    {
        if (_commanderLogbook is null || ViewActivity.CmbLogbookSavedEntries is null) return;
        bool redactLogbook = ShouldRedactDesktopLogbook();
        var entries = _commanderLogbook.GetEntries();
        var options = entries.Select((e, idx) => new FilterOption(
            e.Id,
            redactLogbook
                ? $"{e.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {StreamerPrivacyService.RedactedTag} #{idx + 1}"
                : $"{e.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {(e.IsAiNarrative ? "✨ " : "")}{e.Title}")).ToList();

        string targetId = !string.IsNullOrWhiteSpace(selectId)
            ? selectId
            : (ViewActivity.CmbLogbookSavedEntries.SelectedValue as string ?? "");

        bool prevSuppress = _suppressEvents;
        _suppressEvents = true;
        try
        {
            ViewActivity.CmbLogbookSavedEntries.ItemsSource = options;
            ViewActivity.CmbLogbookSavedEntries.SelectedValue = options.Any(o => o.Key == targetId)
                ? targetId
                : (options.FirstOrDefault()?.Key ?? "");
        }
        finally
        {
            _suppressEvents = prevSuppress;
        }
        UpdateLogbookPreviewFromSelection();
    }

    private void UpdateLogbookPreviewFromSelection()
    {
        bool redactLogbook = ShouldRedactDesktopLogbook();
        var entry = GetSelectedLogbookEntry();
        if (ViewActivity.TxtLogbookPreview is not null)
            ViewActivity.TxtLogbookPreview.Text = entry is null ? "" : (redactLogbook ? StreamerPrivacyService.RedactedTag : entry.Markdown);
        if (ViewActivity.BtnCopyLogbookMd is not null) ViewActivity.BtnCopyLogbookMd.IsEnabled = entry is not null && !redactLogbook;
        if (ViewActivity.BtnCopyLogbookInara is not null) ViewActivity.BtnCopyLogbookInara.IsEnabled = entry is not null && !redactLogbook;
        if (ViewActivity.BtnExportLogbookMd is not null) ViewActivity.BtnExportLogbookMd.IsEnabled = entry is not null && !redactLogbook;
        if (ViewActivity.BtnDeleteLogbookEntry is not null) ViewActivity.BtnDeleteLogbookEntry.IsEnabled = entry is not null;
    }

    internal void RefreshRecentScreenshotsUi()
    {
        if (_screenshotManager is null || ViewActivity.GridRecentScreenshots is null) return;
        bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
        var recent = _screenshotManager.GetRecentScreenshots();
        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        var rows = recent.Select((s, idx) => new ScreenshotGridRow(
            s.TimestampUtc.ToLocalTime().ToString("HH:mm:ss", UiCulture),
            hideLocation ? StreamerPrivacyService.RedactedTag : (string.IsNullOrWhiteSpace(s.BodyName) ? s.SystemName : $"{s.SystemName} / {s.BodyName}"),
            hideLocation ? $"screenshot-{idx + 1} {StreamerPrivacyService.RedactedTag}" : s.OutputFileName,
            $"{s.ConvertedBytes / 1024} KB (-{s.SavedPercent}%)")).ToList();
        ViewActivity.GridRecentScreenshots.ItemsSource = rows;
        RefreshOperationsAndActivityDeckBadges();
        if (ViewActivity.TxtScreenshotsStatus is not null)
        {
            ViewActivity.TxtScreenshotsStatus.Text = rows.Count == 0
                ? ops["screenshotsEmptyStatus"]
                : (hideLocation ? $"{rows.Count} · {StreamerPrivacyService.RedactedTag}" : $"{rows.Count} · {recent[0].OutputPath}");
        }
    }

    internal void BtnOpenScreenshotsFolder_Click(object sender, RoutedEventArgs e)
    {
        var cfg = _configService.Current;
        string dir = !string.IsNullOrWhiteSpace(cfg.ScreenshotOutputFolder) && Directory.Exists(cfg.ScreenshotOutputFolder)
            ? cfg.ScreenshotOutputFolder
            : (Directory.Exists(cfg.ScreenshotSourceFolder) ? cfg.ScreenshotSourceFolder : AppConfig.GetDefaultScreenshotsPath());
        try
        {
            if (Directory.Exists(dir))
            {
                using var _ = Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("ScreenshotManager", $"Failed to open folder '{dir}': {ex.Message}");
        }
    }

    internal void ScreenshotManagerOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv || _suppressEvents || _configService is null) return;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            cfg.EnableScreenshotManager = sv.ChkEnableScreenshotManager?.IsChecked == true;
            cfg.ScreenshotFormat = sv.CmbScreenshotFormat?.SelectedValue as string ?? "png";
            cfg.ScreenshotSubfolderBySystem = sv.ChkScreenshotSubfolderBySystem?.IsChecked == true;
            cfg.ScreenshotDeleteOriginalBmp = sv.ChkScreenshotDeleteOriginalBmp?.IsChecked == true;
            cfg.ScreenshotSendToDiscord = sv.ChkScreenshotSendToDiscord?.IsChecked == true;
        }
        UpdateScreenshotManagerVisibility(sv);
        TrySaveConfig("Screenshot Manager Options");
        if (_webServer is not null)
            ObserveBackgroundTask("Screenshot Manager Broadcast", _webServer.BroadcastStateAsync());
    }

    internal void ScreenshotManagerText_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv || _suppressEvents || _configService is null) return;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            cfg.ScreenshotSourceFolder = (sv.TxtScreenshotSourceFolder?.Text ?? "").Trim();
            cfg.ScreenshotOutputFolder = (sv.TxtScreenshotOutputFolder?.Text ?? "").Trim();
            cfg.ScreenshotFilenameTemplate = string.IsNullOrWhiteSpace(sv.TxtScreenshotTemplate?.Text)
                ? "{date}_{system}_{body}"
                : sv.TxtScreenshotTemplate.Text.Trim();
        }
        TrySaveConfig("Screenshot Manager Paths");
    }

    internal void BtnBrowseScreenshotSource_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        string? dir = BrowseForFolder(sv.TxtScreenshotSourceFolder.Text, "screenshotSourceLabel");
        if (dir is not null)
        {
            sv.TxtScreenshotSourceFolder.Text = dir;
            lock (ConfigService.StateSyncRoot)
                _configService.Current.ScreenshotSourceFolder = dir;
            TrySaveConfig("Screenshot Source Folder");
        }
    }

    internal void BtnBrowseScreenshotOutput_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        string? dir = BrowseForFolder(sv.TxtScreenshotOutputFolder.Text, "screenshotOutputLabel");
        if (dir is not null)
        {
            sv.TxtScreenshotOutputFolder.Text = dir;
            lock (ConfigService.StateSyncRoot)
                _configService.Current.ScreenshotOutputFolder = dir;
            TrySaveConfig("Screenshot Output Folder");
        }
    }

    internal void SldScreenshotJpegQuality_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_settingsView is not { } sv) return;
        int q = Math.Clamp((int)Math.Round(e.NewValue), 50, 100);
        if (sv.TxtScreenshotJpegQualityVal is not null)
            sv.TxtScreenshotJpegQualityVal.Text = $"{q}%";
        if (_suppressEvents || _configService is null) return;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.ScreenshotJpegQuality = q;
        ScheduleDebouncedConfigSave("Screenshot JPEG Quality");
    }

    private static void UpdateScreenshotManagerVisibility(SettingsView sv)
    {
        bool enabled = sv.ChkEnableScreenshotManager?.IsChecked == true;
        if (sv.ScreenshotOptionsPanel is not null)
            sv.ScreenshotOptionsPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        bool isJpg = string.Equals(sv.CmbScreenshotFormat?.SelectedValue as string, "jpg", StringComparison.OrdinalIgnoreCase);
        if (sv.ScreenshotQualityPanel is not null)
            sv.ScreenshotQualityPanel.Visibility = isJpg ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void BtnScanMissionBoard_Click(object sender, RoutedEventArgs e)
    {
        if (ViewActivity.ActAiDeckTabs is not null)
            ViewActivity.ActAiDeckTabs.SelectedIndex = 1;
        if (_isAiBusy)
            return;
        ObserveBackgroundTask("COVAS Mission Board Vision", RunAiQuickActionAsync(
            OperationsTranslations.ForLanguage(_uiLanguage)["aiScanMissionBoardTitle"],
            GetCovasSpeakerLabel(),
            async ct =>
            {
                var (ok, summary, _) = await _specializedVision.ScanMissionBoardAsync(speakSummary: true, ct).ConfigureAwait(false);
                var visionPrivacy = _streamerPrivacy.GetSettingsSnapshot();
                string shown = visionPrivacy.HideLocation && visionPrivacy.Enabled
                    ? StreamerPrivacyService.RedactedTag
                    : _streamerPrivacy.RedactFreeText(summary, _fileWatcher.State, "desktop");
                return (ok, shown);
            }));
    }

    internal void BtnScanPioneerShop_Click(object sender, RoutedEventArgs e)
    {
        if (ViewActivity.ActAiDeckTabs is not null)
            ViewActivity.ActAiDeckTabs.SelectedIndex = 1;
        if (_isAiBusy)
            return;
        ObserveBackgroundTask("COVAS Pioneer Vision", RunAiQuickActionAsync(
            OperationsTranslations.ForLanguage(_uiLanguage)["aiScanPioneerShopTitle"],
            GetCovasSpeakerLabel(),
            async ct =>
            {
                var (ok, summary, _) = await _specializedVision.ScanPioneerOrBartenderAsync(speakSummary: true, ct).ConfigureAwait(false);
                var visionPrivacy = _streamerPrivacy.GetSettingsSnapshot();
                string shown = visionPrivacy.HideLocation && visionPrivacy.Enabled
                    ? StreamerPrivacyService.RedactedTag
                    : _streamerPrivacy.RedactFreeText(summary, _fileWatcher.State, "desktop");
                return (ok, shown);
            }));
    }

    internal void BtnCopyPioneerFind_Click(object sender, RoutedEventArgs e) =>
        RunUi("Copy Pioneer Find", () =>
        {
            var privacy = GetDesktopPrivacyFlags();
            if (privacy.HideLocation || privacy.HideCredits)
            {
                SetStatusBarMessage(StreamerPrivacyService.RedactedTag);
                return;
            }
            var selected = ViewActivity.GridPioneerFinds.SelectedItem as PioneerShopItem
                ?? _specializedVision.SavedPioneerFinds.FirstOrDefault();
            if (selected is null)
                return;
            if (TrySetClipboardText(SpecializedVisionService.FormatSharingIsCaringText(selected)))
                SetStatusBarMessage($"📋 {selected.GradeDisplay} {selected.ItemName}");
        });

    internal void BtnSharePioneerDiscord_Click(object sender, RoutedEventArgs e)
    {
        var selected = ViewActivity.GridPioneerFinds.SelectedItem as PioneerShopItem
            ?? _specializedVision.SavedPioneerFinds.FirstOrDefault();
        if (selected is null)
            return;

        ObserveBackgroundTask("Share Pioneer Find Discord", SharePioneerFindUiAsync(selected.Id));
    }

    private async Task SharePioneerFindUiAsync(string itemId)
    {
        var (ok, msg) = await _specializedVision.SharePioneerFindToDiscordAsync(itemId).ConfigureAwait(false);
        BeginUiDispatch(() =>
        {
            string shown = GetDesktopPrivacyFlags().Active
                ? _streamerPrivacy.RedactFreeText(msg, _fileWatcher.State, "desktop")
                : msg;
            SetStatusBarMessage(ok ? $"📣 Discord: {shown}" : $"⚠ Discord: {shown}");
        });
    }

    internal void BtnClearPioneerFinds_Click(object sender, RoutedEventArgs e) =>
        RunUi("Clear Pioneer Finds", () =>
        {
            _specializedVision.ClearSavedPioneerFinds();
            RefreshSpecializedVisionUi();
        });

    internal void RefreshSpecializedVisionUi()
    {
        if (_isExplicitExit || Dispatcher.HasShutdownStarted)
            return;

        var privacy = GetDesktopPrivacyFlags();
        bool hideLocation = privacy.HideLocation;
        bool hideCredits = privacy.HideCredits;
        bool hideVision = hideLocation || hideCredits;
        var missionScan = _specializedVision.LastMissionScan;
        if (missionScan is { Missions.Count: > 0 })
        {
            ViewActivity.MissionBoardVisionPanel.Visibility = Visibility.Visible;
            ViewActivity.TxtMissionBoardSummary.Text = hideVision ? StreamerPrivacyService.RedactedTag : missionScan.Summary;
            ViewActivity.GridMissionBoardScan.ItemsSource = hideVision
                ? Array.Empty<MissionBoardEntry>()
                : missionScan.Missions;
        }
        else if (missionScan is not null && !string.IsNullOrWhiteSpace(missionScan.Summary))
        {
            ViewActivity.MissionBoardVisionPanel.Visibility = Visibility.Visible;
            ViewActivity.TxtMissionBoardSummary.Text = hideVision ? StreamerPrivacyService.RedactedTag : missionScan.Summary;
            ViewActivity.GridMissionBoardScan.ItemsSource = Array.Empty<MissionBoardEntry>();
        }
        else
        {
            ViewActivity.MissionBoardVisionPanel.Visibility = Visibility.Visible;
            ViewActivity.TxtMissionBoardSummary.Text = "";
            ViewActivity.GridMissionBoardScan.ItemsSource = null;
        }

        var finds = _specializedVision.SavedPioneerFinds;
        var lastPioneer = _specializedVision.LastPioneerScan;
        if (finds.Count > 0 || lastPioneer is not null)
        {
            ViewActivity.PioneerFindsPanel.Visibility = Visibility.Visible;
            ViewActivity.TxtPioneerSummary.Text = hideVision ? StreamerPrivacyService.RedactedTag : (lastPioneer?.Summary ?? $"{finds.Count} item(s)");
            ViewActivity.GridPioneerFinds.ItemsSource = hideVision
                ? finds.Select(f => f with
                {
                    StarSystem = hideLocation ? StreamerPrivacyService.RedactedTag : f.StarSystem,
                    StationName = hideLocation ? StreamerPrivacyService.RedactedTag : f.StationName,
                    PriceCredits = hideCredits ? 0 : f.PriceCredits
                }).ToList()
                : finds;
        }
        else
        {
            ViewActivity.PioneerFindsPanel.Visibility = Visibility.Visible;
            ViewActivity.TxtPioneerSummary.Text = "";
            ViewActivity.GridPioneerFinds.ItemsSource = null;
        }
        RefreshOperationsAndActivityDeckBadges();
    }
}


