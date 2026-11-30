// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        UI/MainWindow.AiCopilot.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: COVAS AI copilot UI handlers, push-to-talk audio capture, and hands-free VAD.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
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
using Forms = System.Windows.Forms;
using WpfBinding = System.Windows.Data.Binding;
using WpfControl = System.Windows.Controls.Control;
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

    private void ChkEnableAiCopilot_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        _configService.Current.EnableAiCopilot = ChkEnableAiCopilot.IsChecked == true;
        _configService.Save();
        UpdateAiConfigVisibility();
    }

    private void CmbAiActiveProvider_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || _configService is null) return;
        if (CmbAiActiveProvider.SelectedValue is string provider)
        {
            _configService.Current.AiActiveProvider = provider;
            _configService.Save();
            UpdateAiConfigVisibility();
        }
    }

    private void CmbAiPersonality_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || _configService is null) return;
        if (CmbAiPersonality.SelectedValue is string personality)
        {
            _configService.Current.AiPersonality = personality;
            _configService.Save();
            UpdateAiConfigVisibility();
        }
    }

    private void CmbAiVerbosity_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || _configService is null) return;
        if (CmbAiVerbosity.SelectedValue is string verbosity)
        {
            _configService.Current.AiVerbosity = verbosity;
            _configService.Save();
        }
    }

    private void CmbAiThinkingMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || _configService is null) return;
        if (CmbAiThinkingMode.SelectedValue is string mode)
        {
            _configService.Current.AiThinkingMode = mode;
            _configService.Save();
        }
    }

    private void ChkAiRequireWakeWord_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _configService is null) return;
        _configService.Current.AiRequireWakeWord = ChkAiRequireWakeWord.IsChecked == true;
        _configService.Current.AiWakeWord = string.IsNullOrWhiteSpace(TxtAiWakeWord?.Text) ? "COVAS" : TxtAiWakeWord.Text.Trim();
        _configService.Save();
        if (_webServer is not null)
            _ = _webServer.BroadcastStateAsync();
    }

    private void ChkAiWakeWordFollowUp_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _configService is null || ChkAiWakeWordFollowUp is null) return;
        bool enabled = ChkAiWakeWordFollowUp.IsChecked == true;
        _configService.Current.AiWakeWordFollowUpEnabled = enabled;
        if (AiWakeWordFollowUpPanel is not null)
            AiWakeWordFollowUpPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (!enabled)
            _aiCopilot.ClearWakeWordFollowUpWindow();
        _configService.Save();
        if (_webServer is not null)
            _ = _webServer.BroadcastStateAsync();
    }

    private void SldAiWakeWordFollowUpSeconds_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        int secs = Math.Clamp((int)Math.Round(e.NewValue), 5, 60);
        if (TxtAiWakeWordFollowUpValue is not null)
            TxtAiWakeWordFollowUpValue.Text = $"{secs} s";
        if (_suppressEvents || _configService is null) return;
        _configService.Current.AiWakeWordFollowUpSeconds = secs;
        _configService.Save();
        if (_webServer is not null)
            _ = _webServer.BroadcastStateAsync();
    }

    private void ChkAiPttAutoStop_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _configService is null || ChkAiPttAutoStop is null) return;
        _configService.Current.AiPttAutoStopOnSilence = ChkAiPttAutoStop.IsChecked == true;
        _configService.Save();
    }

    private void ChkAiAutoDisableWhenNoMic_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _configService is null || ChkAiAutoDisableWhenNoMic is null) return;
        _configService.Current.AiAutoDisableWhenNoMic = ChkAiAutoDisableWhenNoMic.IsChecked == true;
        _configService.Save();
        RefreshMicrophoneAvailabilityUi();
        if (_webServer is not null)
            _ = _webServer.BroadcastStateAsync();
    }

    private void BtnClearAiMemory_Click(object sender, RoutedEventArgs e)
    {
        _configService.Current.AiCommanderMemory?.Clear();
        _configService.Save();
        RefreshAiMemoryPreview();
        string clearedMsg = SettingsTranslations.ForLanguage(_uiLanguage)["aiMemoryCleared"];
        SetStatusBarMessage($"✓ {clearedMsg}");
    }

    private void ChkAiArrivalBriefing_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _configService is null) return;
        _configService.Current.AiSystemArrivalBriefing = ChkAiArrivalBriefing.IsChecked == true;
        _configService.Save();
    }

    private void ChkAiTacticalOption_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _configService is null) return;
        var cfg = _configService.Current;
        cfg.AiTacticalHighGravity = ChkAiTacticalHighGravity?.IsChecked == true;
        cfg.AiTacticalValuableSignals = ChkAiTacticalValuableSignals?.IsChecked == true;
        cfg.AiTacticalMiningProspector = ChkAiTacticalMiningProspector?.IsChecked == true;
        cfg.AiTacticalRadioChatter = ChkAiTacticalRadioChatter?.IsChecked == true;
        cfg.AiVoiceMacrosEnabled = ChkAiVoiceMacrosEnabled?.IsChecked == true;
        _configService.Save();
    }

    private void RefreshAiVoiceMacrosUi()
    {
        if (LstAiVoiceMacros is null || _configService is null)
            return;
        var macros = _configService.Current.AiVoiceMacros ??= VoiceMacroDefinition.CreateDefaults();
        LstAiVoiceMacros.ItemsSource = macros
            .Select(static m => $"«{m.TriggerPhrase}» → {m.Steps}{(string.IsNullOrWhiteSpace(m.SpokenConfirmation) ? "" : $" ({m.SpokenConfirmation})")}")
            .ToList();
    }

    private void BtnAddVoiceMacro_Click(object sender, RoutedEventArgs e)
    {
        if (_configService is null) return;
        string trigger = (TxtVoiceMacroTrigger?.Text ?? "").Trim();
        string steps = (TxtVoiceMacroSteps?.Text ?? "").Trim();
        string confirm = (TxtVoiceMacroConfirm?.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(trigger) || string.IsNullOrWhiteSpace(steps))
            return;

        _configService.Current.AiVoiceMacros ??= new List<VoiceMacroDefinition>();
        _configService.Current.AiVoiceMacros.Add(new VoiceMacroDefinition
        {
            TriggerPhrase = trigger,
            Steps = steps,
            SpokenConfirmation = confirm
        });
        _configService.Save();
        if (TxtVoiceMacroTrigger is not null) TxtVoiceMacroTrigger.Clear();
        if (TxtVoiceMacroSteps is not null) TxtVoiceMacroSteps.Clear();
        if (TxtVoiceMacroConfirm is not null) TxtVoiceMacroConfirm.Clear();
        RefreshAiVoiceMacrosUi();
    }

    private void BtnRemoveVoiceMacro_Click(object sender, RoutedEventArgs e)
    {
        if (_configService is null || LstAiVoiceMacros is null) return;
        int idx = LstAiVoiceMacros.SelectedIndex;
        var list = _configService.Current.AiVoiceMacros;
        if (list is null || idx < 0 || idx >= list.Count)
            return;

        list.RemoveAt(idx);
        _configService.Save();
        RefreshAiVoiceMacrosUi();
    }

    private void BtnResetVoiceMacros_Click(object sender, RoutedEventArgs e)
    {
        if (_configService is null) return;
        _configService.Current.AiVoiceMacros = VoiceMacroDefinition.CreateDefaults();
        _configService.Save();
        RefreshAiVoiceMacrosUi();
    }

    private void ChkAiGlobalPttHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _configService is null) return;
        _configService.Current.AiGlobalPttHotkeyEnabled = ChkAiGlobalPttHotkey.IsChecked == true;
        _configService.Save();
        RegisterGlobalPttHotkey();
    }

    private void CmbAiGlobalPttHotkey_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || _configService is null) return;
        if (CmbAiGlobalPttHotkey.SelectedValue is string key)
        {
            _configService.Current.AiGlobalPttHotkey = key;
            _configService.Save();
            RegisterGlobalPttHotkey();
        }
    }

    private void RefreshAiMemoryPreview()
    {
        if (TxtAiMemoryPreview is null)
            return;
        var mem = _configService.Current.AiCommanderMemory;
        if (mem is null || mem.Count == 0)
        {
            TxtAiMemoryPreview.Text = "";
            return;
        }
        TxtAiMemoryPreview.Text = $"🧠 ({mem.Count}): " + string.Join(" · ", mem.TakeLast(6));
    }

    private void ChkAiSpeakReplies_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        _configService.Current.AiSpeakReplies = ChkAiSpeakReplies.IsChecked == true;
        _configService.Save();
    }

    private void ChkAiAllowActions_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        _configService.Current.AiAllowActions = ChkAiAllowActions.IsChecked == true;
        _configService.Save();
    }

    private void ChkAiDynamicEvents_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        _configService.Current.AiDynamicEvents = ChkAiDynamicEvents.IsChecked == true;
        _configService.Save();
    }

    private void UpdateAiConfigVisibility()
    {
        bool enabled = ChkEnableAiCopilot?.IsChecked == true;
        string provider = CmbAiActiveProvider?.SelectedValue as string ?? _configService?.Current.AiActiveProvider ?? "ollama";

        if (AiCopilotOptionsPanel is not null)
            AiCopilotOptionsPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (AiOllamaPanel is not null)
            AiOllamaPanel.Visibility = enabled && provider == "ollama" ? Visibility.Visible : Visibility.Collapsed;
        if (AiGeminiPanel is not null)
            AiGeminiPanel.Visibility = enabled && provider == "gemini" ? Visibility.Visible : Visibility.Collapsed;
        if (AiOpenAiPanel is not null)
            AiOpenAiPanel.Visibility = enabled && provider == "openai" ? Visibility.Visible : Visibility.Collapsed;
        string personality = CmbAiPersonality?.SelectedValue as string ?? _configService?.Current.AiPersonality ?? "covas";
        if (AiCustomPersonalityPanel is not null)
            AiCustomPersonalityPanel.Visibility = enabled && personality == "custom" ? Visibility.Visible : Visibility.Collapsed;
        if (TxtAiProviderBadge is not null && _aiCopilot is not null)
            TxtAiProviderBadge.Text = _aiCopilot.GetActiveProviderSummary();
        UpdateAiStatusBadge();
    }

    /// <summary>
    /// Updates the live active/inactive status pill in the AI Copilot settings header.
    /// </summary>
    private void UpdateAiStatusBadge()
    {
        if (TxtAiStatusBadge is null || AiStatusPill is null)
            return;

        bool enabled = ChkEnableAiCopilot?.IsChecked == true;
        var t = SettingsTranslations.ForLanguage(_uiLanguage);
        TxtAiStatusBadge.Text = (enabled ? t["statusOn"] : t["statusOff"]).ToUpper(UiCulture);
        if (enabled)
        {
            TxtAiStatusBadge.SetResourceReference(TextBlock.ForegroundProperty, "HudOkBrush");
            AiStatusPill.SetResourceReference(Border.BorderBrushProperty, "HudOkBrush");
        }
        else
        {
            TxtAiStatusBadge.SetResourceReference(TextBlock.ForegroundProperty, "HudMutedBrush");
            AiStatusPill.SetResourceReference(Border.BorderBrushProperty, "HudBorderBrush");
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
        var cfg = _configService.Current;
        cfg.EnableAiCopilot = ChkEnableAiCopilot.IsChecked == true;
        cfg.AiActiveProvider = CmbAiActiveProvider.SelectedValue as string ?? "ollama";
        cfg.AiPersonality = CmbAiPersonality.SelectedValue as string ?? "covas";
        cfg.AiOllamaEndpoint = TxtAiOllamaEndpoint.Text.Trim();
        cfg.AiOllamaModel = (CmbAiOllamaModel.SelectedItem as string ?? cfg.AiOllamaModel).Trim();
        cfg.AiGeminiApiKey = TxtAiGeminiApiKey.Text.Trim();
        cfg.AiGeminiModel = (CmbAiGeminiModel.SelectedItem as string ?? cfg.AiGeminiModel).Trim();
        cfg.AiOpenAiEndpoint = TxtAiOpenAiEndpoint.Text.Trim();
        cfg.AiOpenAiApiKey = TxtAiOpenAiApiKey.Text.Trim();
        cfg.AiOpenAiModel = (CmbAiOpenAiModel.SelectedItem as string ?? cfg.AiOpenAiModel).Trim();
        cfg.AiSpeakReplies = ChkAiSpeakReplies.IsChecked == true;
        cfg.AiAllowActions = ChkAiAllowActions.IsChecked == true;
        if (TxtAiDynamicCooldown is not null && int.TryParse(TxtAiDynamicCooldown.Text.Trim(), out int cooldown))
        {
            cfg.AiDynamicEventCooldownSeconds = Math.Clamp(cooldown, 10, 300);
            TxtAiDynamicCooldown.Text = cfg.AiDynamicEventCooldownSeconds.ToString();
        }
        cfg.AiVerbosity = CmbAiVerbosity?.SelectedValue as string ?? "normal";
        cfg.AiThinkingMode = CmbAiThinkingMode?.SelectedValue as string ?? "auto";
        cfg.AiCustomPersonality = (TxtAiCustomPersonality?.Text ?? "").Trim();
        cfg.AiRequireWakeWord = ChkAiRequireWakeWord?.IsChecked == true;
        cfg.AiWakeWord = string.IsNullOrWhiteSpace(TxtAiWakeWord?.Text) ? "COVAS" : TxtAiWakeWord.Text.Trim();
        if (ChkAiAutoDisableWhenNoMic is not null)
            cfg.AiAutoDisableWhenNoMic = ChkAiAutoDisableWhenNoMic.IsChecked == true;
        _configService.Save();
        RefreshMicrophoneAvailabilityUi();
        UpdateAiConfigVisibility();
    }

    private async void BtnFetchAiModels_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Fetch AI Models", async () =>
        {
            if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string provider)
                return;

            var text = SettingsTranslations.ForLanguage(_uiLanguage);
            SetStatusBarMessage(text["aiFetchingModels"]);

            string endpoint = provider switch
            {
                "openai" => TxtAiOpenAiEndpoint.Text.Trim(),
                "ollama" => TxtAiOllamaEndpoint.Text.Trim(),
                _ => ""
            };
            string apiKey = provider switch
            {
                "gemini" => TxtAiGeminiApiKey.Text.Trim(),
                "openai" => TxtAiOpenAiApiKey.Text.Trim(),
                _ => ""
            };
            var targetCombo = provider switch
            {
                "gemini" => CmbAiGeminiModel,
                "openai" => CmbAiOpenAiModel,
                _ => CmbAiOllamaModel
            };

            var (success, models, message) = await _aiCopilot.FetchAvailableModelsAsync(provider, endpoint, apiKey);
            if (success && models.Count > 0)
            {
                string previous = (targetCombo.SelectedItem as string ?? "").Trim();
                string chosen = models.FirstOrDefault(m => string.Equals(m, previous, StringComparison.OrdinalIgnoreCase))
                    ?? models[0];
                targetCombo.ItemsSource = models;
                targetCombo.SelectedItem = chosen;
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

    private void AiField_AutoSave(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _configService is null)
            return;
        SaveAiFieldsToConfig();
    }

    private void AiDynamicCooldown_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents || _configService is null || TxtAiDynamicCooldown is null)
            return;
        if (!int.TryParse(TxtAiDynamicCooldown.Text.Trim(), out int cooldown) ||
            cooldown < 10 || cooldown > 300 ||
            _configService.Current.AiDynamicEventCooldownSeconds == cooldown)
            return;
        _configService.Current.AiDynamicEventCooldownSeconds = cooldown;
        _configService.Save();
    }

    private async void BtnTestAiConfig_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Test AI Config", async () =>
        {
            SaveAiFieldsToConfig();
            string testingMsg = SettingsTranslations.ForLanguage(_uiLanguage)["aiTesting"];
            SetStatusBarMessage(testingMsg);
            var (_, reply) = await _aiCopilot.TestConnectionAsync();
            SetStatusBarMessage(reply);
        });

    private void TxtAiPrompt_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ObserveBackgroundTask("COVAS Prompt", SendAiPromptAsync(TxtAiPrompt.Text));
        }
    }

    private void BtnAiVision_Click(object sender, RoutedEventArgs e)
    {
        string prompt = TxtAiPrompt.Text.Trim();
        TxtAiPrompt.Text = "";
        ObserveBackgroundTask("COVAS Screen Vision", RunAiQuickActionAsync(
            string.IsNullOrWhiteSpace(prompt) ? "👁" : $"👁 {prompt}",
            GetCovasSpeakerLabel(),
            () => _aiCopilot.AskWithScreenVisionAsync(prompt)));
    }

    private void BtnSendAiPrompt_Click(object sender, RoutedEventArgs e)
    {
        ObserveBackgroundTask("COVAS Prompt", SendAiPromptAsync(TxtAiPrompt.Text));
    }

    private void BtnAiQuickStatus_Click(object sender, RoutedEventArgs e)
    {
        ObserveBackgroundTask("COVAS Quick Status", SendAiPromptAsync(OperationsTranslations.ForLanguage(_uiLanguage)["aiQuickStatusPrompt"]));
    }

    private void BtnAiSummarizeGalnet_Click(object sender, RoutedEventArgs e)
    {
        ObserveBackgroundTask("COVAS GalNet Summary", RunAiQuickActionAsync(
            OperationsTranslations.ForLanguage(_uiLanguage)["aiSummarizeGalnet"],
            GetCovasSpeakerLabel(),
            () => _aiCopilot.SummarizeGalnetAsync()));
    }

    private void BtnAiSummarizeSession_Click(object sender, RoutedEventArgs e)
    {
        ObserveBackgroundTask("COVAS Session Summary", RunAiQuickActionAsync(
            OperationsTranslations.ForLanguage(_uiLanguage)["aiSummarizeSession"],
            GetCovasSpeakerLabel(),
            () => _aiCopilot.SummarizeSessionAsync()));
    }

    private async Task RunAiQuickActionAsync(string? userPromptLabel, string replySpeaker, Func<Task<(bool Success, string Reply)>> action)
    {
        SetAiBusy(true);
        _aiStreamLineOpen = false;
        _aiStreamReceivedChunkThisTurn = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(userPromptLabel))
                AppendAiChatLine("CMDR", userPromptLabel);
            var (_, reply) = await action();
            await FlushPendingAiStreamChunksAsync();
            FinishAiStreamOrAppend(replySpeaker, reply);
            UpdateAiLatencyStatusBar();
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Error("AI", "Unexpected error running COVAS quick action.", ex);
            SetStatusBarMessage($"⚠ COVAS: {ex.Message}");
        }
        finally
        {
            SetAiBusy(false);
        }
    }

    private void BtnAiClearChat_Click(object sender, RoutedEventArgs e)
    {
        _aiCopilot.ClearHistory();
        _aiStreamLineOpen = false;
        _activeStreamTextBox = null;
        _activeStreamBuffer.Clear();
        _aiChatExportLines.Clear();
        AiChatMessagesPanel?.Children.Clear();
    }

    private async Task SendAiPromptAsync(string prompt)
    {
        string trimmed = (prompt ?? "").Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return;

        TxtAiPrompt.Clear();
        SetAiBusy(true);
        _aiStreamLineOpen = false;
        _aiStreamReceivedChunkThisTurn = false;
        try
        {
            AppendAiChatLine("CMDR", trimmed);
            var (_, reply) = await _aiCopilot.AskAsync(trimmed);
            await FlushPendingAiStreamChunksAsync();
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
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Error("AI", "Unexpected error sending COVAS text prompt.", ex);
            SetStatusBarMessage($"⚠ COVAS: {ex.Message}");
        }
        finally
        {
            SetAiBusy(false);
        }
    }

    private bool _isAiBusy;

    private void SetAiBusy(bool busy)
    {
        _isAiBusy = busy;
        BtnSendAiPrompt.IsEnabled = !busy;
        BtnAiVoiceInput.IsEnabled = !IsDesktopVoiceDisabledByNoMic && (!busy || _isRecordingAiVoice);
        BtnAiVision.IsEnabled = !busy;
        RefreshRowDetailCovasButtonState();
    }

    private System.Windows.Threading.DispatcherTimer? _micRefreshDebounceTimer;
    private bool _pendingVadRebindOnDefaultChange;
    private bool _hasDesktopMicrophone = true;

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
        if (rebindVadIfActive)
            _pendingVadRebindOnDefaultChange = true;
        Dispatcher.BeginInvoke(() =>
        {
            if (_micRefreshDebounceTimer is null)
            {
                _micRefreshDebounceTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(250)
                };
                _micRefreshDebounceTimer.Tick += (_, _) =>
                {
                    _micRefreshDebounceTimer?.Stop();
                    bool shouldRebind = _pendingVadRebindOnDefaultChange;
                    _pendingVadRebindOnDefaultChange = false;
                    RefreshMicrophoneAvailabilityUi(notifyOnLoss: true);
                    if (shouldRebind && _aiHandsFreeActive && _hasDesktopMicrophone)
                    {
                        try
                        {
                            StartVadRecorderInstance();
                            SetStatusBarMessage(OperationsTranslations.ForLanguage(_uiLanguage)["aiHandsFreeStatusOn"]);
                        }
                        catch
                        {
                            // Keep existing state if the new endpoint is still initializing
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
        if (BtnAiVoiceInput is null || BtnAiHandsFree is null || _configService is null)
            return;

        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        bool disableForNoMic = IsDesktopVoiceDisabledByNoMic;
        if (disableForNoMic)
        {
            bool wasHandsFree = _aiHandsFreeActive;
            if (_aiHandsFreeActive)
                StopAiHandsFree();
            if (_isRecordingAiVoice)
                CleanupAiVoiceRecorder();
            BtnAiVoiceInput.IsEnabled = false;
            BtnAiVoiceInput.ToolTip = ops["aiNoMicTooltip"];
            BtnAiHandsFree.IsEnabled = false;
            BtnAiHandsFree.ToolTip = ops["aiNoMicTooltip"];
            if (wasHandsFree || (notifyOnLoss && hadMic))
                SetStatusBarMessage(ops["aiNoMicStatus"]);
        }
        else
        {
            BtnAiVoiceInput.IsEnabled = !_isAiBusy || _isRecordingAiVoice;
            BtnAiVoiceInput.ToolTip = ops["aiVoiceBtn"];
            BtnAiHandsFree.IsEnabled = true;
            BtnAiHandsFree.ToolTip = _aiHandsFreeActive ? ops["aiHandsFreeListening"] : ops["aiHandsFreeBtn"];
        }
    }

    private async void BtnAiVoiceInput_Click(object sender, RoutedEventArgs e)
    {
        if (!_isRecordingAiVoice && IsDesktopVoiceDisabledByNoMic)
        {
            SetStatusBarMessage(OperationsTranslations.ForLanguage(_uiLanguage)["aiNoMicStatus"]);
            return;
        }
        if (!_isRecordingAiVoice && (!BtnAiVoiceInput.IsEnabled || _aiHandsFreeActive))
            return;

        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        if (!_isRecordingAiVoice)
        {
            try
            {
                _aiVoiceStream = new MemoryStream();
                var format = new NAudio.Wave.WaveFormat(16000, 16, 1);
                _aiVoiceWriter = new NAudio.Wave.WaveFileWriter(new NonClosingStream(_aiVoiceStream), format);
                _aiVoiceRecorder = new NAudio.Wave.WaveIn { WaveFormat = format, BufferMilliseconds = 80 };
                bool pttAutoStop = _configService.Current.AiPttAutoStopOnSilence;
                bool pttSawSpeech = false;
                int pttSilenceFrames = 0;
                int pttTotalFrames = 0;
                bool pttStopTriggered = false;
                _aiVoiceRecorder.DataAvailable += (_, args) =>
                {
                    try
                    {
                        _aiVoiceWriter?.Write(args.Buffer, 0, args.BytesRecorded);
                        _alertSpeechService.UpdateMicSpectrumFromPcm16(args.Buffer, args.BytesRecorded);
                        if (pttAutoStop && !pttStopTriggered && args.BytesRecorded > 0)
                        {
                            pttTotalFrames++;
                            var (rms, zcr) = ComputePcm16Features(args.Buffer, args.BytesRecorded);
                            double threshold = Math.Clamp(_vadNoiseFloor * 2.3, 0.015, 0.05);
                            bool isVoice = rms >= threshold && zcr is >= 0.02 and <= 0.50;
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
                                Dispatcher.BeginInvoke(() =>
                                {
                                    if (_isRecordingAiVoice)
                                        BtnAiVoiceInput_Click(this, new RoutedEventArgs());
                                });
                            }
                        }
                    }
                    catch { }
                };
                _alertSpeechService.StopSpeaking();
                _aiVoiceRecorder.StartRecording();
                _isRecordingAiVoice = true;
                UpdateAiAudioVisualizer(_alertSpeechService.IsSpeaking);
                BtnAiVoiceInput.Content = "⏹";
                BtnAiVoiceInput.ToolTip = ops["aiVoiceStopBtn"];
                System.Windows.Automation.AutomationProperties.SetName(BtnAiVoiceInput, ops["aiVoiceStopBtn"]);
                BtnAiVoiceInput.SetResourceReference(BackgroundProperty, "HudDangerBrush");
                BtnAiVoiceInput.SetResourceReference(ForegroundProperty, "HudBgBrush");
                SetStatusBarMessage(ops["aiVoiceListening"]);
            }
            catch (Exception ex)
            {
                CleanupAiVoiceRecorder();
                AppDiagnosticsLogger.Warn("AI.Mic", $"Microphone PTT initialization failed: {ex.Message}");
                SetStatusBarMessage($"⚠ Micrófono: {ex.Message}");
            }
            return;
        }

        // Stop recording and send to AI Copilot
        byte[] wavBytes = Array.Empty<byte>();
        try
        {
            _aiVoiceRecorder?.StopRecording();
            _aiVoiceWriter?.Flush();
            _aiVoiceWriter?.Dispose();
            _aiVoiceWriter = null;
            if (_aiVoiceStream is not null)
                wavBytes = _aiVoiceStream.ToArray();
        }
        finally
        {
            CleanupAiVoiceRecorder();
            BtnAiVoiceInput.Content = "🎤";
            BtnAiVoiceInput.ToolTip = ops["aiVoiceBtn"];
            System.Windows.Automation.AutomationProperties.SetName(BtnAiVoiceInput, ops["aiVoiceBtn"]);
            BtnAiVoiceInput.SetResourceReference(BackgroundProperty, "HudPanelAltBrush");
            BtnAiVoiceInput.SetResourceReference(ForegroundProperty, "HudTextBrush");
        }

        if (wavBytes.Length <= 44)
            return;

        SetAiBusy(true);
        _aiStreamLineOpen = false;
        _aiStreamReceivedChunkThisTurn = false;
        try
        {
            DateTime sentAt = DateTime.Now;
            _currentVoiceSentAt = sentAt;
            _voiceTranscriptAppendedForCurrentTurn = false;
            bool usingWhisperLocal = string.Equals(_configService.Current.AiSttEngine, "whisper_local", StringComparison.OrdinalIgnoreCase);
            bool isGeminiVoice = !usingWhisperLocal && string.Equals(_configService.Current.AiActiveProvider, "gemini", StringComparison.OrdinalIgnoreCase);
            if (isGeminiVoice)
                AppendAiChatLine("CMDR", "🎤 [Comando de voz]", sentAt);
            SetStatusBarMessage(ops["aiVoiceProcessing"]);
            var (_, transcript, reply) = await _aiCopilot.AskWithAudioWavAsync(wavBytes);
            await FlushPendingAiStreamChunksAsync();
            if (!isGeminiVoice && !_voiceTranscriptAppendedForCurrentTurn && !string.IsNullOrWhiteSpace(transcript))
                AppendAiChatLine("CMDR", transcript, sentAt);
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
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Error("AI.Voice", "Unexpected error processing COVAS PTT voice input.", ex);
            SetStatusBarMessage($"⚠ COVAS: {ex.Message}");
        }
        finally
        {
            SetAiBusy(false);
        }
    }

    private void CleanupAiVoiceRecorder()
    {
        _isRecordingAiVoice = false;
        _alertSpeechService.ClearMicSpectrum();
        UpdateAiAudioVisualizer(_alertSpeechService.IsSpeaking);
        try { _aiVoiceRecorder?.Dispose(); } catch { }
        _aiVoiceRecorder = null;
        try { _aiVoiceWriter?.Dispose(); } catch { }
        _aiVoiceWriter = null;
        try { _aiVoiceStream?.Dispose(); } catch { }
        _aiVoiceStream = null;
    }

    private void BtnAiHandsFree_Click(object sender, RoutedEventArgs e)
    {
        if (_aiHandsFreeActive)
        {
            StopAiHandsFree();
            return;
        }

        if (_isRecordingAiVoice)
            CleanupAiVoiceRecorder();

        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        try
        {
            StartVadRecorderInstance();
            SubscribeAudioDeviceNotifications();
            _aiHandsFreeActive = true;
            if (_webServer is not null)
            {
                _webServer.IsDesktopAiHandsFreeActive = true;
                _ = _webServer.BroadcastStateAsync();
            }
            RefreshRowDetailCovasButtonState();
            UpdateAiAudioVisualizer(_alertSpeechService.IsSpeaking);
            BtnAiHandsFree.Content = "🟢";
            BtnAiHandsFree.ToolTip = ops["aiHandsFreeListening"];
            System.Windows.Automation.AutomationProperties.SetName(BtnAiHandsFree, ops["aiHandsFreeListening"]);
            BtnAiHandsFree.SetResourceReference(BackgroundProperty, "HudAccentBrush");
            BtnAiHandsFree.SetResourceReference(ForegroundProperty, "HudBgBrush");
            SetStatusBarMessage(ops["aiHandsFreeStatusOn"]);
        }
        catch (Exception ex)
        {
            StopAiHandsFree();
            AppDiagnosticsLogger.Warn("AI.Mic", $"Hands-free VAD microphone initialization failed: {ex.Message}");
            SetStatusBarMessage($"⚠ Micrófono: {ex.Message}");
        }
    }

    private void StartVadRecorderInstance()
    {
        try
        {
            if (_aiVadRecorder is not null)
            {
                _aiVadRecorder.DataAvailable -= OnVadAudioDataAvailable;
                _aiVadRecorder.StopRecording();
                _aiVadRecorder.Dispose();
            }
        }
        catch { }
        _aiVadRecorder = null;

        var format = new NAudio.Wave.WaveFormat(16000, 16, 1);
        _aiVadRecorder = new NAudio.Wave.WaveIn { WaveFormat = format, BufferMilliseconds = 100 };
        _aiVadRecorder.DataAvailable += OnVadAudioDataAvailable;
        _aiVadRecorder.StartRecording();
    }

    private void SubscribeAudioDeviceNotifications()
    {
        StartMicrophonePresenceMonitor();
    }

    private void UnsubscribeAudioDeviceNotifications()
    {
        // Kept alive for permanent hot-plug microphone presence monitoring; disposed in StopMicrophonePresenceMonitor().
    }

    private void OnDefaultAudioDeviceChanged(object? sender, NAudio.CoreAudioApi.DefaultDeviceChangedEventArgs e)
    {
        if (e.Flow != NAudio.CoreAudioApi.DataFlow.Capture)
            return;
        ScheduleDebouncedMicRefresh(rebindVadIfActive: _aiHandsFreeActive);
    }

    private void StopAiHandsFree()
    {
        _aiHandsFreeActive = false;
        _alertSpeechService.ClearMicSpectrum();
        if (_webServer is not null)
        {
            _webServer.IsDesktopAiHandsFreeActive = false;
            _ = _webServer.BroadcastStateAsync();
        }
        RefreshRowDetailCovasButtonState();
        UpdateAiAudioVisualizer(_alertSpeechService.IsSpeaking);
        UnsubscribeAudioDeviceNotifications();
        lock (_vadLock)
        {
            _vadPreBuffer.Clear();
            _vadUtterancePcm?.Dispose();
            _vadUtterancePcm = null;
            _vadInSpeech = false;
            _vadSpeechFrames = 0;
            _vadSilenceFrames = 0;
        }
        try
        {
            if (_aiVadRecorder is not null)
            {
                _aiVadRecorder.DataAvailable -= OnVadAudioDataAvailable;
                _aiVadRecorder.StopRecording();
                _aiVadRecorder.Dispose();
            }
        }
        catch
        {
        }
        _aiVadRecorder = null;

        if (BtnAiHandsFree is not null)
        {
            string tip = OperationsTranslations.ForLanguage(_uiLanguage)["aiHandsFreeBtn"];
            BtnAiHandsFree.Content = "🎙";
            BtnAiHandsFree.ToolTip = tip;
            System.Windows.Automation.AutomationProperties.SetName(BtnAiHandsFree, tip);
            BtnAiHandsFree.SetResourceReference(BackgroundProperty, "HudPanelAltBrush");
            BtnAiHandsFree.SetResourceReference(ForegroundProperty, "HudTextBrush");
        }
    }

    private void OnVadAudioDataAvailable(object? sender, NAudio.Wave.WaveInEventArgs args)
    {
        if (!_aiHandsFreeActive || args.BytesRecorded <= 0)
            return;

        var (rms, zcr) = ComputePcm16Features(args.Buffer, args.BytesRecorded);

        // While processing an LLM request, ignore audio; while TTS is speaking, allow sustained loud barge-in
        if (_aiHandsFreeProcessing)
        {
            ResetVadBufferState();
            return;
        }

        if (_alertSpeechService.IsSpeaking && Environment.TickCount64 >= _vadBargeInGraceUntilTick)
        {
            // Keep a rolling pre-buffer during barge-in detection so the first syllables (e.g. "COVAS...") are never lost when TTS stops
            byte[] preChunk = new byte[args.BytesRecorded];
            Buffer.BlockCopy(args.Buffer, 0, preChunk, 0, args.BytesRecorded);
            lock (_vadLock)
            {
                _vadPreBuffer.Enqueue(preChunk);
                while (_vadPreBuffer.Count > 8)
                    _vadPreBuffer.Dequeue();
            }

            double bargeThreshold = Math.Max(0.065, _vadNoiseFloor * 4.5);
            if (rms >= bargeThreshold && zcr is >= 0.03 and <= 0.45)
            {
                _vadBargeInFrames++;
                if (_vadBargeInFrames >= 3)
                {
                    _vadBargeInFrames = 0;
                    _vadBargeInGraceUntilTick = Environment.TickCount64 + 900;
                    _alertSpeechService.StopSpeaking();
                    _alertSpeechService.UpdateMicSpectrumFromPcm16(args.Buffer, args.BytesRecorded);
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
            _alertSpeechService.UpdateMicSpectrumFromPcm16(args.Buffer, args.BytesRecorded);
        }

        // Adaptive noise floor (EMA updated during non-speech frames) + ZCR filter to reject engine rumble
        double dynamicThreshold = Math.Clamp(_vadNoiseFloor * 2.5, 0.015, 0.055);
        bool isVoiceFrame = rms >= dynamicThreshold && zcr is >= 0.02 and <= 0.50;
        if (!isVoiceFrame && !_vadInSpeech)
            _vadNoiseFloor = (_vadNoiseFloor * 0.94) + (Math.Min(rms, 0.04) * 0.06);

        byte[] chunk = new byte[args.BytesRecorded];
        Buffer.BlockCopy(args.Buffer, 0, chunk, 0, args.BytesRecorded);

        byte[]? readyPcm = null;
        bool startedNow = false;

        lock (_vadLock)
        {
            if (!_vadInSpeech)
            {
                _vadPreBuffer.Enqueue(chunk);
                while (_vadPreBuffer.Count > 6)
                    _vadPreBuffer.Dequeue();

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
                    }

                    _vadUtterancePcm?.Dispose();
                    _vadUtterancePcm = null;
                    _vadInSpeech = false;
                    _vadSpeechFrames = 0;
                    _vadSilenceFrames = 0;
                }
            }
        }

        if (startedNow)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_aiHandsFreeActive)
                {
                    string tip = OperationsTranslations.ForLanguage(_uiLanguage)["aiHandsFreeSpeaking"];
                    BtnAiHandsFree.Content = "🗣";
                    BtnAiHandsFree.ToolTip = tip;
                    System.Windows.Automation.AutomationProperties.SetName(BtnAiHandsFree, tip);
                }
            });
        }

        if (readyPcm is { Length: > 0 })
        {
            _aiHandsFreeProcessing = true;
            byte[] wav = WrapPcm16AsWav(readyPcm, 16000, 1);
            _ = Dispatcher.BeginInvoke(async () => await HandleVadUtteranceAsync(wav));
        }
    }

    private async Task HandleVadUtteranceAsync(byte[] wavBytes)
    {
        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        try
        {
            SetAiBusy(true);
            _aiStreamLineOpen = false;
            _aiStreamReceivedChunkThisTurn = false;
            DateTime sentAt = DateTime.Now;
            _currentVoiceSentAt = sentAt;
            _voiceTranscriptAppendedForCurrentTurn = false;
            bool usingWhisperLocal = string.Equals(_configService.Current.AiSttEngine, "whisper_local", StringComparison.OrdinalIgnoreCase);
            bool showCmdrImmediately = !usingWhisperLocal
                && string.Equals(_configService.Current.AiActiveProvider, "gemini", StringComparison.OrdinalIgnoreCase)
                && !_configService.Current.AiRequireWakeWord;
            if (showCmdrImmediately)
                AppendAiChatLine("CMDR", "🎤 [Comando de voz]", sentAt);
            SetStatusBarMessage(ops["aiVoiceProcessing"]);
            var (_, transcript, reply) = await _aiCopilot.AskWithAudioWavAsync(wavBytes, isHandsFree: true);
            await FlushPendingAiStreamChunksAsync();
            if (!showCmdrImmediately && !_voiceTranscriptAppendedForCurrentTurn && !string.IsNullOrWhiteSpace(transcript))
                AppendAiChatLine("CMDR", transcript, sentAt);
            if (!string.IsNullOrWhiteSpace(reply))
                FinishAiStreamOrAppend(GetCovasSpeakerLabel(), reply);
            else if (_aiStreamLineOpen)
                CloseAiStreamLine();
            UpdateAiLatencyStatusBar();
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Error("AI.HandsFree", "Unexpected error processing hands-free VAD voice utterance.", ex);
            SetStatusBarMessage($"⚠ COVAS: {ex.Message}");
        }
        finally
        {
            SetAiBusy(false);
            _aiHandsFreeProcessing = false;
            if (_aiHandsFreeActive)
            {
                BtnAiHandsFree.Content = "🟢";
                BtnAiHandsFree.ToolTip = ops["aiHandsFreeListening"];
                System.Windows.Automation.AutomationProperties.SetName(BtnAiHandsFree, ops["aiHandsFreeListening"]);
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
        }
    }

    private static (double Rms, double Zcr) ComputePcm16Features(byte[] buffer, int bytesRecorded)
    {
        int samples = bytesRecorded / 2;
        if (samples <= 0) return (0, 0);
        double sumSq = 0;
        int zeroCrossings = 0;
        short prev = 0;
        for (int i = 0; i < samples; i++)
        {
            short s = BitConverter.ToInt16(buffer, i * 2);
            double norm = s / 32768.0;
            sumSq += norm * norm;
            if (i > 0 && ((s >= 0 && prev < 0) || (s < 0 && prev >= 0)))
                zeroCrossings++;
            prev = s;
        }
        return (Math.Sqrt(sumSq / samples), (double)zeroCrossings / samples);
    }

    private static byte[] WrapPcm16AsWav(byte[] pcmData, int sampleRate, int channels)
    {
        byte[] conditioned = AudioPlaybackHelper.ProcessVoicePcmForRecognition(pcmData, sampleRate, channels);
        using var ms = new MemoryStream();
        using (var writer = new NAudio.Wave.WaveFileWriter(new NonClosingStream(ms), new NAudio.Wave.WaveFormat(sampleRate, 16, channels)))
        {
            writer.Write(conditioned, 0, conditioned.Length);
        }
        return ms.ToArray();
    }

    private sealed class NonClosingStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        protected override void Dispose(bool disposing) { /* No cerrar inner MemoryStream */ }
    }

    private bool _aiStreamLineOpen;
    private bool _aiStreamReceivedChunkThisTurn;
    private string _lastCovasBubbleText = "";
    private long _lastCovasBubbleTick;
    private bool _voiceTranscriptAppendedForCurrentTurn;
    private DateTime _currentVoiceSentAt;

    private void HandleAiVoiceTranscriptReady(string transcript)
    {
        if (string.IsNullOrWhiteSpace(transcript) || _voiceTranscriptAppendedForCurrentTurn)
            return;
        _voiceTranscriptAppendedForCurrentTurn = true;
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

        string ttft = _aiCopilot.LastFirstTokenLatencyMs > 0
            ? $" (1ª palabra: {_aiCopilot.LastFirstTokenLatencyMs / 1000.0:0.0} s)"
            : "";
        string thinkTag = string.Equals(_configService.Current.AiThinkingMode, "auto", StringComparison.OrdinalIgnoreCase)
            ? (_aiCopilot.LastThinkingUsed ? " · 🧠 Thinking" : " · ⚡ Rápido")
            : "";
        SetStatusBarMessage($"COVAS: {_aiCopilot.LastResponseLatencyMs / 1000.0:0.0} s{ttft}{thinkTag} · {_aiCopilot.GetActiveProviderSummary()}");
    }

    private Task FlushPendingAiStreamChunksAsync() =>
        Dispatcher.InvokeAsync(static () => { }, System.Windows.Threading.DispatcherPriority.Background).Task;

    private readonly List<string> _aiChatExportLines = new();
    private System.Windows.Controls.TextBox? _activeStreamTextBox;
    private readonly System.Text.StringBuilder _activeStreamBuffer = new();
    private string _activeStreamSpeaker = "COVAS";
    private DateTime _activeStreamTimestamp;

    private System.Windows.Controls.TextBox? AddAiChatBubble(string speaker, string message, DateTime ts)
    {
        if (AiChatMessagesPanel is null)
            return null;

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
            Background = new System.Windows.Media.SolidColorBrush(isUser
                ? System.Windows.Media.Color.FromRgb(0x18, 0x22, 0x32)
                : System.Windows.Media.Color.FromRgb(0x10, 0x15, 0x1E)),
            BorderThickness = isUser ? new Thickness(1, 1, 2.5, 1) : new Thickness(2.5, 1, 1, 1),
            Child = stack
        };
        bubble.SetResourceReference(Border.BorderBrushProperty, isUser ? "HudAccentBrush" : "HudBorderBrush");

        long lastTapTick = 0;
        void CopyBubbleText()
        {
            string txt = body.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(txt)) return;
            try
            {
                System.Windows.Clipboard.SetText(txt);
                SetStatusBarMessage($"✓ 📋 {speaker}");
            }
            catch { }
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

        AiChatMessagesPanel.Children.Add(bubble);
        AiChatScrollViewer?.ScrollToEnd();
        return body;
    }

    private void AppendAiStreamChunk(string chunk)
    {
        if (string.IsNullOrEmpty(chunk) || AiChatMessagesPanel is null)
            return;
        if (!_aiStreamLineOpen || _activeStreamTextBox is null)
        {
            _aiStreamLineOpen = true;
            _aiStreamReceivedChunkThisTurn = true;
            _activeStreamSpeaker = GetCovasSpeakerLabel();
            _activeStreamTimestamp = DateTime.Now;
            _activeStreamBuffer.Clear();
            _activeStreamTextBox = AddAiChatBubble(_activeStreamSpeaker, "", _activeStreamTimestamp);
        }
        _activeStreamBuffer.Append(chunk);
        if (_activeStreamTextBox is not null)
            _activeStreamTextBox.Text = _activeStreamBuffer.ToString();
        AiChatScrollViewer?.ScrollToEnd();
    }

    private void CloseAiStreamLine()
    {
        if (!_aiStreamLineOpen)
            return;
        _aiStreamLineOpen = false;
        string finalText = _activeStreamBuffer.ToString().Trim();
        if (!string.IsNullOrWhiteSpace(finalText))
        {
            _aiChatExportLines.Add($"[{_activeStreamTimestamp:HH:mm:ss}] {_activeStreamSpeaker}: {finalText}");
            _lastCovasBubbleText = finalText;
            _lastCovasBubbleTick = Environment.TickCount64;
        }
        _activeStreamTextBox = null;
        _activeStreamBuffer.Clear();
        AiChatScrollViewer?.ScrollToEnd();
    }

    private void FinishAiStreamOrAppend(string speaker, string fullReply)
    {
        if (_aiStreamLineOpen && _activeStreamTextBox is not null)
        {
            // Append any trailing action log lines (e.g., ⚡ / 🛰 / 📝) that were produced after the streamed prose
            int sep = fullReply?.IndexOf("\n\n", StringComparison.Ordinal) ?? -1;
            if (sep >= 0 && fullReply is not null)
            {
                string extra = fullReply[(sep + 2)..].Trim();
                if (!string.IsNullOrWhiteSpace(extra))
                {
                    _activeStreamBuffer.Append('\n').Append(extra);
                    _activeStreamTextBox.Text = _activeStreamBuffer.ToString();
                }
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
            if (ChkEnableEdsmSync is not null) ChkEnableEdsmSync.IsChecked = cfg.EnableEdsmSync;
            if (ChkEnableSpanshSystemData is not null) ChkEnableSpanshSystemData.IsChecked = cfg.EnableSpanshSystemData;
            UpdateCommunitySyncVisibility();
            RefreshCommunitySyncStatus();
            if (ChkAiRequireWakeWord is not null) ChkAiRequireWakeWord.IsChecked = cfg.AiRequireWakeWord;
            if (TxtAiWakeWord is not null) TxtAiWakeWord.Text = string.IsNullOrWhiteSpace(cfg.AiWakeWord) ? "COVAS" : cfg.AiWakeWord;
            if (ChkAiWakeWordFollowUp is not null) ChkAiWakeWordFollowUp.IsChecked = cfg.AiWakeWordFollowUpEnabled;
            int fSecs = Math.Clamp(cfg.AiWakeWordFollowUpSeconds, 5, 60);
            if (SldAiWakeWordFollowUpSeconds is not null) SldAiWakeWordFollowUpSeconds.Value = fSecs;
            if (TxtAiWakeWordFollowUpValue is not null) TxtAiWakeWordFollowUpValue.Text = $"{fSecs} s";
            if (AiWakeWordFollowUpPanel is not null) AiWakeWordFollowUpPanel.Visibility = cfg.AiWakeWordFollowUpEnabled ? Visibility.Visible : Visibility.Collapsed;
            if (ChkAiPttAutoStop is not null) ChkAiPttAutoStop.IsChecked = cfg.AiPttAutoStopOnSilence;
            if (ChkAiAutoDisableWhenNoMic is not null) ChkAiAutoDisableWhenNoMic.IsChecked = cfg.AiAutoDisableWhenNoMic;
            if (ChkAiSpeakReplies is not null) ChkAiSpeakReplies.IsChecked = cfg.AiSpeakReplies;
            if (CmbWhisperModel is not null) CmbWhisperModel.SelectedValue = cfg.WhisperModelId;
            if (ChkAudioRogerBeep is not null) ChkAudioRogerBeep.IsChecked = cfg.AudioRogerBeepEnabled;
            if (CmbVoiceDspMode is not null) CmbVoiceDspMode.SelectedValue = cfg.AudioVoiceDspMode;
            if (TxtFuelLowThreshold is not null) TxtFuelLowThreshold.Text = cfg.FuelLowThresholdPercent.ToString();
            if (TxtFuelCriticalThreshold is not null) TxtFuelCriticalThreshold.Text = cfg.FuelCriticalThresholdPercent.ToString();
            if (TxtHullCriticalThreshold is not null) TxtHullCriticalThreshold.Text = cfg.HullCriticalThresholdPercent.ToString();
            double clampedGrav = Math.Round(Math.Clamp(cfg.HighGravityThresholdG, 0.5, 5.0), 1);
            if (SldHighGravityThreshold is not null) SldHighGravityThreshold.Value = clampedGrav;
            if (TxtHighGravityThresholdVal is not null) TxtHighGravityThresholdVal.Text = $"{clampedGrav:F1} G";
            int clampedRate = Math.Clamp(cfg.SpeechRate, -5, 5);
            if (SldSpeechRate is not null) SldSpeechRate.Value = clampedRate;
            if (TxtSpeechRate is not null) TxtSpeechRate.Text = clampedRate.ToString("+0;-0;0");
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

    private void ShowCovasProposalPopup(AiConfigProposal proposal)
    {
        if (CovasProposalPopup is null || TxtCovasProposalQuestion is null)
            return;
        _activePopupProposalId = proposal.Id;
        TxtCovasProposalQuestion.Text = proposal.QuestionSummary;
        CovasProposalPopup.Visibility = Visibility.Visible;
    }

    private void RefreshCovasProposalPopup()
    {
        if (CovasProposalPopup is null || TxtCovasProposalQuestion is null)
            return;
        var pending = _aiCopilot.GetPendingConfigProposals();
        if (pending.Count == 0)
        {
            _activePopupProposalId = "";
            CovasProposalPopup.Visibility = Visibility.Collapsed;
            return;
        }
        var next = pending[^1];
        _activePopupProposalId = next.Id;
        TxtCovasProposalQuestion.Text = next.QuestionSummary;
        CovasProposalPopup.Visibility = Visibility.Visible;
    }

    private void BtnApplyCovasProposal_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_activePopupProposalId))
            return;
        string id = _activePopupProposalId;
        var (ok, msg) = _aiCopilot.ApplyConfigProposal(id);
        SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
        if (ok)
        {
            SyncConfigProposalToUi();
            _ = _webServer?.BroadcastStateAsync();
        }
        RefreshCovasProposalPopup();
    }

    private void BtnDismissCovasProposal_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_activePopupProposalId))
            _aiCopilot.DismissConfigProposal(_activePopupProposalId);
        RefreshCovasProposalPopup();
        _ = _webServer?.BroadcastStateAsync();
    }

    private void AddAiConfigProposalCard(AiConfigProposal proposal)
    {
        if (AiChatMessagesPanel is null)
            return;
        if (_aiStreamLineOpen)
            CloseAiStreamLine();

        var btnStyle = (Style)FindResource("HudButtonStyle");
        var questionText = new System.Windows.Controls.TextBlock
        {
            Text = $"⚙ {proposal.QuestionSummary}",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        questionText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "HudTextBrush");

        var btnApply = new System.Windows.Controls.Button
        {
            Content = "✓",
            Style = btnStyle,
            MinWidth = 40,
            MinHeight = 38,
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 6, 0),
            FontWeight = FontWeights.Bold
        };
        var btnDismiss = new System.Windows.Controls.Button
        {
            Content = "✕",
            Style = btnStyle,
            MinWidth = 40,
            MinHeight = 38,
            Padding = new Thickness(10, 4, 10, 4)
        };

        var buttonsPanel = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        buttonsPanel.Children.Add(btnApply);
        buttonsPanel.Children.Add(btnDismiss);

        var dock = new DockPanel();
        DockPanel.SetDock(buttonsPanel, Dock.Right);
        dock.Children.Add(buttonsPanel);
        dock.Children.Add(questionText);

        var card = new Border
        {
            MaxWidth = 580,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7, 10, 7),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 48, 6),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x14, 0x1C, 0x28)),
            BorderThickness = new Thickness(1.5),
            Child = dock
        };
        card.SetResourceReference(Border.BorderBrushProperty, "HudAccentBrush");

        btnApply.Click += (_, _) =>
        {
            var (ok, msg) = _aiCopilot.ApplyConfigProposal(proposal.Id);
            buttonsPanel.Visibility = Visibility.Collapsed;
            questionText.Text = ok ? $"✓ {msg}" : $"⚠ {msg}";
            questionText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, ok ? "HudAccentBrush" : "HudDangerBrush");
            SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
        };
        btnDismiss.Click += (_, _) => AiChatMessagesPanel.Children.Remove(card);

        AiChatMessagesPanel.Children.Add(card);
        AiChatScrollViewer?.ScrollToEnd();
    }

    private void AppendAiChatLine(string speaker, string message, DateTime? timestamp = null)
    {
        if (string.IsNullOrWhiteSpace(message) || AiChatMessagesPanel is null)
            return;
        if (_aiStreamLineOpen)
            CloseAiStreamLine();
        DateTime ts = timestamp ?? DateTime.Now;
        AddAiChatBubble(speaker, message.Trim(), ts);
        _aiChatExportLines.Add($"[{ts:HH:mm:ss}] {speaker}: {message.Trim()}");
    }

    /// <summary>
    /// Saves the commander's live planetary coordinates as a surface bookmark when requested by COVAS.
    /// </summary>
    private void HandleAiSurfaceBookmarkSave(string label)
    {
        if (TxtBookmarkLabel is null)
            return;
        TxtBookmarkLabel.Text = label;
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
            if (parts.Length == 2 && TxtTargetLat is not null && TxtTargetLon is not null)
            {
                TxtTargetLat.Text = parts[0];
                TxtTargetLon.Text = parts[1];
                UpdateSurfaceGuidance(_fileWatcher.State);
            }
            return;
        }

        if (target.Equals("exo", StringComparison.OrdinalIgnoreCase) ||
            target.Contains("exo", StringComparison.OrdinalIgnoreCase))
        {
            BtnTargetLastExoSample_Click(this, new RoutedEventArgs());
            return;
        }

        var match = _configService.Current.SurfaceBookmarks?
            .FirstOrDefault(b => b.Label.Contains(target, StringComparison.OrdinalIgnoreCase));
        if (match is not null && TxtTargetLat is not null && TxtTargetLon is not null)
        {
            TxtTargetLat.Text = match.Latitude.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);
            TxtTargetLon.Text = match.Longitude.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);
            UpdateSurfaceGuidance(_fileWatcher.State);
        }
    }

    /// <summary>
    /// Runs a Spansh ship/module search with optional Li Yong-Rui discount filter from COVAS.
    /// </summary>
    private void HandleAiSpanshItemSearch(string query, bool lyrDiscount)
    {
        if (TxtSpanshItemQuery is null)
            return;
        TxtSpanshItemQuery.Text = query;
        if (ChkSpanshLyrDiscount is not null)
            ChkSpanshLyrDiscount.IsChecked = lyrDiscount;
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

    private void BtnAiPreFlightCheck_Click(object sender, RoutedEventArgs e)
    {
        ObserveBackgroundTask("COVAS Pre-Flight Check", RunAiQuickActionAsync(null, "COVAS (Pre-Flight)", () => _aiCopilot.RunPreFlightCheckAsync()));
    }

    private void HandleAiSpanshMining(string mineral)
    {
        if (CmbSpanshMiningMineral is null)
            return;
        var match = CmbSpanshMiningMineral.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(i => string.Equals(i.Content?.ToString(), mineral, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
            CmbSpanshMiningMineral.SelectedItem = match;
        else
            CmbSpanshMiningMineral.SelectedValue = mineral;
        BtnSearchMiningRings_Click(this, new RoutedEventArgs());
    }

    private void HandleAiWishlistAdd(string blueprintId)
    {
        if (string.Equals(blueprintId, "__CLEAR__", StringComparison.OrdinalIgnoreCase))
        {
            _configService.Current.EngineeringWishlistBlueprints?.Clear();
            _configService.Save();
            _lastWishlistSignature = null;
            UpdateEngineeringWishlistUi(_fileWatcher.State);
            return;
        }

        var match = EngineeringWishlistService.Catalog.FirstOrDefault(b =>
            string.Equals(b.Id, blueprintId, StringComparison.OrdinalIgnoreCase) ||
            b.DisplayName.Contains(blueprintId, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            return;

        _configService.Current.EngineeringWishlistBlueprints ??= new List<string>();
        if (!_configService.Current.EngineeringWishlistBlueprints.Contains(match.Id, StringComparer.OrdinalIgnoreCase))
        {
            _configService.Current.EngineeringWishlistBlueprints.Add(match.Id);
            _configService.Save();
            _lastWishlistSignature = null;
            UpdateEngineeringWishlistUi(_fileWatcher.State);
        }
    }

    private void HandleAiTritiumCalc(double lightYears)
    {
        if (TxtCarrierRouteLy is null)
            return;
        TxtCarrierRouteLy.Text = Math.Round(lightYears).ToString(System.Globalization.CultureInfo.InvariantCulture);
        UpdateCarrierTritiumCalc(_fileWatcher.State);
    }

    private void BtnCopyAiChat_Click(object sender, RoutedEventArgs e)
    {
        if (_aiChatExportLines.Count == 0)
            return;
        try
        {
            System.Windows.Clipboard.SetText(string.Join("\n\n", _aiChatExportLines));
            SetStatusBarMessage("✓ 📋 COVAS");
        }
        catch (Exception ex)
        {
            SetStatusBarMessage($"⚠ {ex.Message}");
        }
    }

    private void BtnExportAiChat_Click(object sender, RoutedEventArgs e)
    {
        if (_aiChatExportLines.Count == 0)
            return;

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "Markdown (*.md)|*.md|Text (*.txt)|*.txt",
            FileName = $"HUDnopy-COVAS-{DateTime.Now:yyyyMMdd-HHmm}.md"
        };
        if (dialog.ShowDialog() != true)
            return;

        try
        {
            File.WriteAllText(dialog.FileName, "# HUDnopy COVAS Chat Log\n\n" + string.Join("\n\n", _aiChatExportLines), System.Text.Encoding.UTF8);
            SetStatusBarMessage($"✓ {string.Format(OperationsTranslations.ForLanguage(_uiLanguage)["exportSuccess"], Path.GetFileName(dialog.FileName))}");
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("AI.Export", $"Failed to export COVAS chat log: {ex.Message}");
            SetStatusBarMessage($"⚠ {ex.Message}");
        }
    }

    // =========================================================================
    // Global Push-to-Talk Hotkey (Win32 RegisterHotKey — works in Fullscreen/VR)
    // =========================================================================

    private const int WmHotKey = 0x0312;
    private const int GlobalPttHotKeyId = 0x4855; // "HU"
    private System.Windows.Interop.HwndSource? _hotkeyHwndSource;
    private bool _globalPttRegistered;

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private void RegisterGlobalPttHotkey()
    {
        UnregisterGlobalPttHotkey();

        if (!_configService.Current.AiGlobalPttHotkeyEnabled)
            return;

        var helper = new System.Windows.Interop.WindowInteropHelper(this);
        if (helper.Handle == IntPtr.Zero)
            return;

        _hotkeyHwndSource ??= System.Windows.Interop.HwndSource.FromHwnd(helper.Handle);
        if (_hotkeyHwndSource is null)
            return;

        _hotkeyHwndSource.RemoveHook(GlobalHotKeyWndProc);
        _hotkeyHwndSource.AddHook(GlobalHotKeyWndProc);

        var (mods, vk) = ParseGlobalHotkey(_configService.Current.AiGlobalPttHotkey);
        _globalPttRegistered = RegisterHotKey(helper.Handle, GlobalPttHotKeyId, mods, vk);
    }

    private void UnregisterGlobalPttHotkey()
    {
        if (!_globalPttRegistered)
            return;
        var helper = new System.Windows.Interop.WindowInteropHelper(this);
        if (helper.Handle != IntPtr.Zero)
            UnregisterHotKey(helper.Handle, GlobalPttHotKeyId);
        _globalPttRegistered = false;
    }

    private IntPtr GlobalHotKeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotKey && wParam.ToInt32() == GlobalPttHotKeyId)
        {
            handled = true;
            Dispatcher.BeginInvoke(() => BtnAiVoiceInput_Click(this, new RoutedEventArgs()));
        }
        return IntPtr.Zero;
    }

    private static (uint Modifiers, uint VirtualKey) ParseGlobalHotkey(string? spec)
    {
        const uint ModAlt = 0x0001;
        const uint ModControl = 0x0002;
        const uint ModShift = 0x0004;
        const uint ModNoRepeat = 0x4000;

        return (spec ?? "Ctrl+Alt+V").Trim() switch
        {
            "Ctrl+Alt+Space" => (ModControl | ModAlt | ModNoRepeat, 0x20),
            "Ctrl+Shift+V" => (ModControl | ModShift | ModNoRepeat, 0x56),
            "Alt+F1" => (ModAlt | ModNoRepeat, 0x70),
            "F13" => (ModNoRepeat, 0x7C),
            _ => (ModControl | ModAlt | ModNoRepeat, 0x56) // Ctrl+Alt+V
        };
    }

}
