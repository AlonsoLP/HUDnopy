// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Views/SettingsView.xaml.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Lazy-loaded Settings view enclosing application preferences, Web
//              HUD access, integrations, COVAS AI, voice/audio, alerts, and
//              deck editor controls behind IHudView.
// -----------------------------------------------------------------------------

using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace HUDnopy.UI.Views;

/// <summary>
/// Lazy-loaded WPF view encapsulating all configuration and diagnostics sections.
/// </summary>
public partial class SettingsView : System.Windows.Controls.UserControl, IHudView
{
    private readonly MainWindow _host;
    private readonly HashSet<FrameworkElement> _ownerSections;

    /// <summary>Initializes the Settings view attached to <paramref name="host"/>.</summary>
    public SettingsView(MainWindow host)
    {
        _host = host;
        InitializeComponent();
        _ownerSections =
        [
            ConfigInterfaceSection, ConfigPathsSection, ConfigWebSection, ConfigIntegrationsSection,
            ConfigAiSection, ConfigVoiceSection, ConfigAlertsSection, ConfigDeckEditorSection,
            ConfigDiagnosticsSection, ConfigAboutSection
        ];
        SldDesktopFontScale.ValueChanged += _host.SldDesktopFontScale_ValueChanged;
    }

    /// <inheritdoc/>
    public IReadOnlyList<(string Key, FrameworkElement Element)> GetSections() =>
    [
        ("interface", ConfigInterfaceSection),
        ("paths", ConfigPathsSection),
        ("web-server", ConfigWebSection),
        ("integrations", ConfigIntegrationsSection),
        ("ai-settings", ConfigAiSection),
        ("voice-audio", ConfigVoiceSection),
        ("alerts", ConfigAlertsSection),
        ("deck-editor", ConfigDeckEditorSection),
        ("diagnostics", ConfigDiagnosticsSection),
        ("about", ConfigAboutSection)
    ];

    /// <inheritdoc/>
    public IEnumerable<System.Windows.Controls.DataGrid> GetTables() => [GridDiagnosticIssues, GridUnhandledEvents, GridDeclarativePlugins, GridArchivedJournals];

    /// <inheritdoc/>
    public void ApplyControlWidths(double scale)
    {
        TxtCustomAccentHex.Width = TxtCustomSecondaryHex.Width = 105 * scale;
        TxtProcessExitGraceSeconds.Width = 56 * scale;
        TxtConfigPort.Width = 90 * scale;
        TxtAiWakeWord.Width = 120 * scale;
        TxtAiDynamicCooldown.Width = 56 * scale;
        TxtDeckBtnAccentHex.Width = 88 * scale;
        TxtUnhandledSearch.Width = 220 * scale;
        TxtHeadTrackingPort.Width = 80 * scale;
        TxtHeadTrackingYaw.Width = 62 * scale;
        TxtHeadTrackingPitch.Width = 62 * scale;
        _host.ApplySettingsComboWidths(this);
    }

    internal FrameworkElement? FindOwnerSection(DependencyObject element, out HashSet<DependencyObject> ancestors)
    {
        ancestors = new HashSet<DependencyObject>();

        DependencyObject? cur = element;
        while (cur is not null)
        {
            ancestors.Add(cur);
            if (cur is FrameworkElement fe && _ownerSections.Contains(fe))
                return fe;
            cur = cur is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return null;
    }

    private void CmbUiLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbUiLanguage_SelectionChanged(sender, e);
    private void CmbNavigationMenuPosition_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbNavigationMenuPosition_SelectionChanged(sender, e);
    private void BtnStepSlider_Click(object sender, RoutedEventArgs e) => _host.BtnStepSlider_Click(sender, e);
    private void ChkHideNavigationMenuText_Click(object sender, RoutedEventArgs e) => _host.ChkHideNavigationMenuText_Click(sender, e);
    private void ChkStartMinimizedToTray_Click(object sender, RoutedEventArgs e) => _host.ChkStartMinimizedToTray_Click(sender, e);
    private void CmbThemePresets_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbThemePresets_SelectionChanged(sender, e);
    private void TxtCustomThemeColor_TextChanged(object sender, TextChangedEventArgs e) => _host.TxtCustomThemeColor_TextChanged(sender, e);
    private void BtnPickCustomColor_Click(object sender, RoutedEventArgs e) => _host.BtnPickCustomColor_Click(sender, e);
    private void BtnPickSecondaryColor_Click(object sender, RoutedEventArgs e) => _host.BtnPickSecondaryColor_Click(sender, e);
    private void BtnImportGameHudTheme_Click(object sender, RoutedEventArgs e) => _host.BtnImportGameHudTheme_Click(sender, e);
    private void BtnApplyGameHudTheme_Click(object sender, RoutedEventArgs e) => _host.BtnApplyGameHudTheme_Click(sender, e);
    private void BtnRestoreGameHudTheme_Click(object sender, RoutedEventArgs e) => _host.BtnRestoreGameHudTheme_Click(sender, e);
    private void OverlaySettingsOption_Changed(object sender, RoutedEventArgs e) => _host.OverlaySettingsOption_Changed(sender, e);
    private void SldOverlayVisual_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => _host.SldOverlayVisual_ValueChanged(sender, e);
    private void BtnToggleOverlay_Click(object sender, RoutedEventArgs e) => _host.BtnToggleOverlayFromSettings_Click(sender, e);
    private void BtnHeaderPreset_Click(object sender, RoutedEventArgs e) => _host.BtnHeaderPreset_Click(sender, e);
    private void HeaderModuleOptions_SizeChanged(object sender, SizeChangedEventArgs e) => _host.HeaderModuleOptions_SizeChanged(sender, e);
    private void PathsConfig_LostFocus(object sender, RoutedEventArgs e) => _host.PathsConfig_LostFocus(sender, e);
    private void BtnBrowseJournalFolder_Click(object sender, RoutedEventArgs e) => _host.BtnBrowseJournalFolder_Click(sender, e);
    private void BtnBrowseBindingsFolder_Click(object sender, RoutedEventArgs e) => _host.BtnBrowseBindingsFolder_Click(sender, e);
    private void BtnBrowseBindsProfile_Click(object sender, RoutedEventArgs e) => _host.BtnBrowseBindsProfile_Click(sender, e);
    private void BtnReloadFiles_Click(object sender, RoutedEventArgs e) => _host.BtnReloadFiles_Click(sender, e);
    private void ChkHideUnassignedBindings_Click(object sender, RoutedEventArgs e) => _host.ChkHideUnassignedBindings_Click(sender, e);
    private void ChkFocusGameWindow_Click(object sender, RoutedEventArgs e) => _host.ChkFocusGameWindow_Click(sender, e);
    private void ScreenshotManagerOption_Changed(object sender, RoutedEventArgs e) => _host.ScreenshotManagerOption_Changed(sender, e);
    private void ScreenshotManagerText_LostFocus(object sender, RoutedEventArgs e) => _host.ScreenshotManagerText_LostFocus(sender, e);
    private void BtnBrowseScreenshotSource_Click(object sender, RoutedEventArgs e) => _host.BtnBrowseScreenshotSource_Click(sender, e);
    private void BtnBrowseScreenshotOutput_Click(object sender, RoutedEventArgs e) => _host.BtnBrowseScreenshotOutput_Click(sender, e);
    private void SldScreenshotJpegQuality_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => _host.SldScreenshotJpegQuality_ValueChanged(sender, e);
    private void BtnStepNumberBox_Click(object sender, RoutedEventArgs e) => _host.BtnStepNumberBox_Click(sender, e);
    private void TxtProcessExitGraceSeconds_TextChanged(object sender, TextChangedEventArgs e) => _host.TxtProcessExitGraceSeconds_TextChanged(sender, e);
    private void BtnOpenWeb_Click(object sender, RoutedEventArgs e) => _host.BtnOpenWeb_Click(sender, e);
    private void BtnCopyWebUrl_Click(object sender, RoutedEventArgs e) => _host.BtnCopyWebUrl_Click(sender, e);
    private void BtnRestartWebServer_Click(object sender, RoutedEventArgs e) => _host.BtnRestartWebServer_Click(sender, e);
    private void ChkEnableWebServer_Click(object sender, RoutedEventArgs e) => _host.ChkEnableWebServer_Click(sender, e);
    private void BtnCopyWebSessionCode_Click(object sender, RoutedEventArgs e) => _host.BtnCopyWebSessionCode_Click(sender, e);
    private void BtnRegenerateWebCode_Click(object sender, RoutedEventArgs e) => _host.BtnRegenerateWebCode_Click(sender, e);
    private void LstWebUrls_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.LstWebUrls_SelectionChanged(sender, e);
    private void LstWebUrls_MouseDoubleClick(object sender, MouseButtonEventArgs e) => _host.LstWebUrls_MouseDoubleClick(sender, e);
    private void TxtConfigPort_TextChanged(object sender, TextChangedEventArgs e) => _host.TxtConfigPort_TextChanged(sender, e);
    private void CmbWebAccessMode_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbWebAccessMode_SelectionChanged(sender, e);
    private void BtnRefreshVpnInterfaces_Click(object sender, RoutedEventArgs e) => _host.BtnRefreshVpnInterfaces_Click(sender, e);
    private void CmbWebVpnInterface_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbWebVpnInterface_SelectionChanged(sender, e);
    private void BtnTrustWebCertificate_Click(object sender, RoutedEventArgs e) => _host.BtnTrustWebCertificate_Click(sender, e);
    private void BtnExportWebCertificate_Click(object sender, RoutedEventArgs e) => _host.BtnExportWebCertificate_Click(sender, e);
    private void BtnDisconnectWebClients_Click(object sender, RoutedEventArgs e) => _host.BtnDisconnectWebClients_Click(sender, e);
    private void BtnUnblockAllWebIps_Click(object sender, RoutedEventArgs e) => _host.BtnUnblockAllWebIps_Click(sender, e);
    private void ObsOverlayOption_Changed(object sender, RoutedEventArgs e) => _host.ObsOverlayOption_Changed(sender, e);
    private void StreamerPrivacyOption_Changed(object sender, RoutedEventArgs e) => _host.StreamerPrivacyOption_Changed(sender, e);
    private void JournalArchiverOption_Changed(object sender, TextChangedEventArgs e) => _host.JournalArchiverOption_Changed(sender, e);
    private void BtnPreviewJournalArchive_Click(object sender, RoutedEventArgs e) => _host.BtnPreviewJournalArchive_Click(sender, e);
    private void BtnRunJournalArchive_Click(object sender, RoutedEventArgs e) => _host.BtnRunJournalArchive_Click(sender, e);
    private void BtnRestoreJournalArchive_Click(object sender, RoutedEventArgs e) => _host.BtnRestoreJournalArchive_Click(sender, e);
    private void BtnCopyObsUrl_Click(object sender, RoutedEventArgs e) => _host.BtnCopyObsUrl_Click(sender, e);
    private void BtnOpenObsPreview_Click(object sender, RoutedEventArgs e) => _host.BtnOpenObsPreview_Click(sender, e);
    private void ChkEnableFrontierCapi_Click(object sender, RoutedEventArgs e) => _host.ChkEnableFrontierCapi_Click(sender, e);
    private void BtnFrontierAuthorize_Click(object sender, RoutedEventArgs e) => _host.BtnFrontierAuthorize_Click(sender, e);
    private void BtnFrontierSyncNow_Click(object sender, RoutedEventArgs e) => _host.BtnFrontierSyncNow_Click(sender, e);
    private void BtnFrontierDisconnect_Click(object sender, RoutedEventArgs e) => _host.BtnFrontierDisconnect_Click(sender, e);
    private void ChkEnableEdsmSync_Click(object sender, RoutedEventArgs e) => _host.ChkEnableEdsmSync_Click(sender, e);
    private void TxtEdsmApiKey_LostFocus(object sender, RoutedEventArgs e) => _host.TxtEdsmApiKey_LostFocus(sender, e);
    private void BtnSaveEdsm_Click(object sender, RoutedEventArgs e) => _host.BtnSaveEdsm_Click(sender, e);
    private void BtnSyncEdsm_Click(object sender, RoutedEventArgs e) => _host.BtnSyncEdsm_Click(sender, e);
    private void ChkEdsmAnnounceFirstDiscovery_Click(object sender, RoutedEventArgs e) => _host.ChkEdsmAnnounceFirstDiscovery_Click(sender, e);
    private void ChkEnableInaraSync_Click(object sender, RoutedEventArgs e) => _host.ChkEnableInaraSync_Click(sender, e);
    private void TxtInaraApiKey_LostFocus(object sender, RoutedEventArgs e) => _host.TxtInaraApiKey_LostFocus(sender, e);
    private void BtnSaveInara_Click(object sender, RoutedEventArgs e) => _host.BtnSaveInara_Click(sender, e);
    private void BtnSyncInara_Click(object sender, RoutedEventArgs e) => _host.BtnSyncInara_Click(sender, e);
    private void BtnFetchInaraProfile_Click(object sender, RoutedEventArgs e) => _host.BtnFetchInaraProfile_Click(sender, e);
    private void BtnFetchInaraCgs_Click(object sender, RoutedEventArgs e) => _host.BtnFetchInaraCgs_Click(sender, e);
    private void ChkEnableEddnUpload_Click(object sender, RoutedEventArgs e) => _host.ChkEnableEddnUpload_Click(sender, e);
    private void ChkEnableCanonnUpload_Click(object sender, RoutedEventArgs e) => _host.ChkEnableCanonnUpload_Click(sender, e);
    private void ChkEnableSpanshSystemData_Click(object sender, RoutedEventArgs e) => _host.ChkEnableSpanshSystemData_Click(sender, e);
    private void BtnClearSpanshCache_Click(object sender, RoutedEventArgs e) => _host.BtnClearSpanshCache_Click(sender, e);
    private void ChkEnableSpanshFactionsDump_Click(object sender, RoutedEventArgs e) => _host.ChkEnableSpanshFactionsDump_Click(sender, e);
    private void ChkSpanshFactionsAutoUpdate_Click(object sender, RoutedEventArgs e) => _host.ChkSpanshFactionsAutoUpdate_Click(sender, e);
    private void BtnDownloadSpanshFactionsDump_Click(object sender, RoutedEventArgs e) => _host.BtnDownloadSpanshFactionsDump_Click(sender, e);
    private void BtnClearSpanshFactionsDump_Click(object sender, RoutedEventArgs e) => _host.BtnClearSpanshFactionsDump_Click(sender, e);
    private void ChkEnableEdastroDssa_Click(object sender, RoutedEventArgs e) => _host.ChkEnableEdastroDssa_Click(sender, e);
    private void ChkEnableArdentMarketApi_Click(object sender, RoutedEventArgs e) => _host.ChkEnableArdentMarketApi_Click(sender, e);
    private void ChkEnableGalpedia_Click(object sender, RoutedEventArgs e) => _host.ChkEnableGalpedia_Click(sender, e);
    private void ChkEnableEliteBgsWatchlist_Click(object sender, RoutedEventArgs e) => _host.ChkEnableEliteBgsWatchlist_Click(sender, e);
    private void BtnSaveEliteBgs_Click(object sender, RoutedEventArgs e) => _host.BtnSaveEliteBgs_Click(sender, e);
    private void ChkEnableDiscord_Click(object sender, RoutedEventArgs e) => _host.ChkEnableDiscord_Click(sender, e);
    private void BtnTestDiscordWebhook_Click(object sender, RoutedEventArgs e) => _host.BtnTestDiscordWebhook_Click(sender, e);
    private void BtnSaveDiscordWebhook_Click(object sender, RoutedEventArgs e) => _host.BtnSaveDiscordWebhook_Click(sender, e);
    private void ChkDiscordWebhookEvents_Click(object sender, RoutedEventArgs e) => _host.ChkDiscordWebhookEvents_Click(sender, e);
    private void ChkEnableMobilePush_Click(object sender, RoutedEventArgs e) => _host.ChkEnableMobilePush_Click(sender, e);
    private void PushTriggerOption_Click(object sender, RoutedEventArgs e) => _host.PushTriggerOption_Click(sender, e);
    private void TxtPushTritiumThreshold_TextChanged(object sender, TextChangedEventArgs e) => _host.TxtPushTritiumThreshold_TextChanged(sender, e);
    private void BtnSaveMobilePush_Click(object sender, RoutedEventArgs e) => _host.BtnSaveMobilePush_Click(sender, e);
    private void BtnTestMobilePush_Click(object sender, RoutedEventArgs e) => _host.BtnTestMobilePush_Click(sender, e);
    private void ChkEnableRavenColonial_Click(object sender, RoutedEventArgs e) => _host.ChkEnableRavenColonial_Click(sender, e);
    private void ChkRavenAutoContribute_Click(object sender, RoutedEventArgs e) => _host.ChkRavenAutoContribute_Click(sender, e);
    private void BtnSaveRavenColonial_Click(object sender, RoutedEventArgs e) => _host.BtnSaveRavenColonial_Click(sender, e);
    private void BtnSyncRavenColonial_Click(object sender, RoutedEventArgs e) => _host.BtnSyncRavenColonial_Click(sender, e);
    private void BtnTestAiConfig_Click(object sender, RoutedEventArgs e) => _host.BtnTestAiConfig_Click(sender, e);
    private void BtnClearAiMemory_Click(object sender, RoutedEventArgs e) => _host.BtnClearAiMemory_Click(sender, e);
    private void ChkEnableAiCopilot_Click(object sender, RoutedEventArgs e) => _host.ChkEnableAiCopilot_Click(sender, e);
    private void CmbAiActiveProvider_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbAiActiveProvider_SelectionChanged(sender, e);
    private void CmbAiPersonality_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbAiPersonality_SelectionChanged(sender, e);
    private void CmbAiVerbosity_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbAiVerbosity_SelectionChanged(sender, e);
    private void CmbAiThinkingMode_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbAiThinkingMode_SelectionChanged(sender, e);
    private void ChkEnableShipCovasProfiles_Click(object sender, RoutedEventArgs e) => _host.ChkEnableShipCovasProfiles_Click(sender, e);
    private void CmbShipProfileRole_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbShipProfileRole_SelectionChanged(sender, e);
    private void BtnSaveShipRoleProfile_Click(object sender, RoutedEventArgs e) => _host.BtnSaveShipRoleProfile_Click(sender, e);
    private void BtnSaveCurrentShipProfile_Click(object sender, RoutedEventArgs e) => _host.BtnSaveCurrentShipProfile_Click(sender, e);
    private void BtnClearCurrentShipProfile_Click(object sender, RoutedEventArgs e) => _host.BtnClearCurrentShipProfile_Click(sender, e);
    private void AiField_AutoSave(object sender, RoutedEventArgs e) => _host.AiField_AutoSave(sender, e);
    private void BtnFetchAiModels_Click(object sender, RoutedEventArgs e) => _host.BtnFetchAiModels_Click(sender, e);
    private void ChkAiSpeakReplies_Click(object sender, RoutedEventArgs e) => _host.ChkAiSpeakReplies_Click(sender, e);
    private void ChkAiAllowActions_Click(object sender, RoutedEventArgs e) => _host.ChkAiAllowActions_Click(sender, e);
    private void ChkAiDynamicEvents_Click(object sender, RoutedEventArgs e) => _host.ChkAiDynamicEvents_Click(sender, e);
    private void AiDynamicCooldown_TextChanged(object sender, TextChangedEventArgs e) => _host.AiDynamicCooldown_TextChanged(sender, e);
    private void ChkAiArrivalBriefing_Click(object sender, RoutedEventArgs e) => _host.ChkAiArrivalBriefing_Click(sender, e);
    private void ChkAiTacticalOption_Click(object sender, RoutedEventArgs e) => _host.ChkAiTacticalOption_Click(sender, e);
    private void BtnAddVoiceMacro_Click(object sender, RoutedEventArgs e) => _host.BtnAddVoiceMacro_Click(sender, e);
    private void BtnRemoveVoiceMacro_Click(object sender, RoutedEventArgs e) => _host.BtnRemoveVoiceMacro_Click(sender, e);
    private void BtnResetVoiceMacros_Click(object sender, RoutedEventArgs e) => _host.BtnResetVoiceMacros_Click(sender, e);
    private void BtnMacroAddAction_Click(object sender, RoutedEventArgs e) => _host.BtnMacroAddAction_Click(sender, e);
    private void BtnMacroAddDelay_Click(object sender, RoutedEventArgs e) => _host.BtnMacroAddDelay_Click(sender, e);
    private void BtnMacroLoadPreset_Click(object sender, RoutedEventArgs e) => _host.BtnMacroLoadPreset_Click(sender, e);
    private void BtnTestVoiceMacro_Click(object sender, RoutedEventArgs e) => _host.BtnTestVoiceMacro_Click(sender, e);
    private void BtnStopActiveMacro_Click(object sender, RoutedEventArgs e) => _host.BtnStopActiveMacro_Click(sender, e);
    private void ChkAiGlobalPttHotkey_Click(object sender, RoutedEventArgs e) => _host.ChkAiGlobalPttHotkey_Click(sender, e);
    private void CmbAiGlobalPttHotkey_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbAiGlobalPttHotkey_SelectionChanged(sender, e);
    private void ChkAiPttAutoStop_Click(object sender, RoutedEventArgs e) => _host.ChkAiPttAutoStop_Click(sender, e);
    private void ChkAiRequireWakeWord_Click(object sender, RoutedEventArgs e) => _host.ChkAiRequireWakeWord_Click(sender, e);
    private void ChkAiWakeWordFollowUp_Click(object sender, RoutedEventArgs e) => _host.ChkAiWakeWordFollowUp_Click(sender, e);
    private void SldAiWakeWordFollowUpSeconds_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => _host.SldAiWakeWordFollowUpSeconds_ValueChanged(sender, e);
    private void ChkAiAutoDisableWhenNoMic_Click(object sender, RoutedEventArgs e) => _host.ChkAiAutoDisableWhenNoMic_Click(sender, e);
    private void CmbAiSttEngine_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbAiSttEngine_SelectionChanged(sender, e);
    private void CmbWhisperModel_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbWhisperModel_SelectionChanged(sender, e);
    private void BtnInstallWhisper_Click(object sender, RoutedEventArgs e) => _host.BtnInstallWhisper_Click(sender, e);
    private void ChkWhisperUseGpuVulkan_Click(object sender, RoutedEventArgs e) => _host.ChkWhisperUseGpuVulkan_Click(sender, e);
    private void BtnInstallWhisperVulkan_Click(object sender, RoutedEventArgs e) => _host.BtnInstallWhisperVulkan_Click(sender, e);
    private void CmbSpeechEngine_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbSpeechEngine_SelectionChanged(sender, e);
    private void BtnDownloadPiperVoice_Click(object sender, RoutedEventArgs e) => _host.BtnDownloadPiperVoice_Click(sender, e);
    private void BtnDownloadPiperPack_Click(object sender, RoutedEventArgs e) => _host.BtnDownloadPiperPack_Click(sender, e);
    private void BtnTestPiperVoice_Click(object sender, RoutedEventArgs e) => _host.BtnTestPiperVoice_Click(sender, e);
    private void CmbPiperVoice_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbPiperVoice_SelectionChanged(sender, e);
    private void CmbAlertVoice_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbAlertVoice_SelectionChanged(sender, e);
    private void BtnTestAlertVoice_Click(object sender, RoutedEventArgs e) => _host.BtnTestAlertVoice_Click(sender, e);
    private void SldSpeechRate_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => _host.SldSpeechRate_ValueChanged(sender, e);
    private void CmbSpeechQueueMode_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbSpeechQueueMode_SelectionChanged(sender, e);
    private void SldSpeechExpiration_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => _host.SldSpeechExpiration_ValueChanged(sender, e);
    private void BtnMuteAudioChannel_Click(object sender, RoutedEventArgs e) => _host.BtnMuteAudioChannel_Click(sender, e);
    private void SldAlertSoundVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => _host.SldAlertSoundVolume_ValueChanged(sender, e);
    private void BtnAddSoundDirectory_Click(object sender, RoutedEventArgs e) => _host.BtnAddSoundDirectory_Click(sender, e);
    private void BtnRemoveSoundDirectory_Click(object sender, RoutedEventArgs e) => _host.BtnRemoveSoundDirectory_Click(sender, e);
    private void BtnRefreshSoundDirectories_Click(object sender, RoutedEventArgs e) => _host.BtnRefreshSoundDirectories_Click(sender, e);
    private void SldAudioMixer_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => _host.SldAudioMixer_ValueChanged(sender, e);
    private void CmbVoiceDspMode_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbVoiceDspMode_SelectionChanged(sender, e);
    private void ChkAudioSfxOptions_Click(object sender, RoutedEventArgs e) => _host.ChkAudioSfxOptions_Click(sender, e);
    private void CmbAudioDevice_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbAudioDevice_SelectionChanged(sender, e);
    private void ChkEnableHaptics_Click(object sender, RoutedEventArgs e) => _host.ChkEnableHaptics_Click(sender, e);
    private void SldHapticGain_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => _host.SldHapticGain_ValueChanged(sender, e);
    private void BtnTestHaptics_Click(object sender, RoutedEventArgs e) => _host.BtnTestHaptics_Click(sender, e);
    private void HardwareSetting_Click(object sender, RoutedEventArgs e) => _host.HardwareSetting_Click(sender, e);
    private void BtnInstallOpenDeckPlugin_Click(object sender, RoutedEventArgs e) => _host.BtnInstallOpenDeckPlugin_Click(sender, e);
    private void BtnInstallElgatoPlugin_Click(object sender, RoutedEventArgs e) => _host.BtnInstallElgatoPlugin_Click(sender, e);
    private void BtnInstallStreamDockPlugin_Click(object sender, RoutedEventArgs e) => _host.BtnInstallStreamDockPlugin_Click(sender, e);
    private void BtnInstallCustomDeckPlugin_Click(object sender, RoutedEventArgs e) => _host.BtnInstallCustomDeckPlugin_Click(sender, e);
    private void BtnExportOpenDeckZip_Click(object sender, RoutedEventArgs e) => _host.BtnExportOpenDeckZip_Click(sender, e);
    private void McpSetting_Click(object sender, RoutedEventArgs e) => _host.McpSetting_Click(sender, e);
    private void BtnSaveHardwareSettings_Click(object sender, RoutedEventArgs e) => _host.BtnSaveHardwareSettings_Click(sender, e);
    private void BtnTestHardwareUdp_Click(object sender, RoutedEventArgs e) => _host.BtnTestHardwareUdp_Click(sender, e);
    private void CmbColorAccessibilityMode_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbColorAccessibilityMode_SelectionChanged(sender, e);
    private void HeadTrackingOption_Changed(object sender, RoutedEventArgs e) => _host.HeadTrackingOption_Changed(sender, e);
    private void SldHeadTrackingDim_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => _host.SldHeadTrackingDim_ValueChanged(sender, e);
    private void BtnSaveHeadTracking_Click(object sender, RoutedEventArgs e) => _host.BtnSaveHeadTracking_Click(sender, e);
    private void WingSyncSetting_Click(object sender, RoutedEventArgs e) => _host.WingSyncSetting_Click(sender, e);
    private void WingSyncSetting_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.WingSyncSetting_SelectionChanged(sender, e);
    private void BtnGenerateWingKey_Click(object sender, RoutedEventArgs e) => _host.BtnGenerateWingKey_Click(sender, e);
    private void BtnSaveWingSync_Click(object sender, RoutedEventArgs e) => _host.BtnSaveWingSync_Click(sender, e);
    private void BtnApplyAlertPreset_Click(object sender, RoutedEventArgs e) => _host.BtnApplyAlertPreset_Click(sender, e);
    private void TxtAlertSearch_TextChanged(object sender, TextChangedEventArgs e) => _host.TxtAlertSearch_TextChanged(sender, e);
    private void BtnClearAlertSearch_Click(object sender, RoutedEventArgs e) => _host.BtnClearAlertSearch_Click(sender, e);
    private void AlertThreshold_TextChanged(object sender, TextChangedEventArgs e) => _host.AlertThreshold_TextChanged(sender, e);
    private void SldHighGravityThreshold_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => _host.SldHighGravityThreshold_ValueChanged(sender, e);
    private void ChkSuppressInfoAlertsInCombat_Click(object sender, RoutedEventArgs e) => _host.ChkSuppressInfoAlertsInCombat_Click(sender, e);
    private void SldAlertToastDuration_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => _host.SldAlertToastDuration_ValueChanged(sender, e);
    private void AnomalySetting_Click(object sender, RoutedEventArgs e) => _host.AnomalySetting_Click(sender, e);
    private void AnomalySetting_TextChanged(object sender, TextChangedEventArgs e) => _host.AnomalySetting_TextChanged(sender, e);
    private void LstDeckEditorTabs_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.LstDeckEditorTabs_SelectionChanged(sender, e);
    private void BtnDeckTabAdd_Click(object sender, RoutedEventArgs e) => _host.BtnDeckTabAdd_Click(sender, e);
    private void BtnDeckTabUp_Click(object sender, RoutedEventArgs e) => _host.BtnDeckTabUp_Click(sender, e);
    private void BtnDeckTabDown_Click(object sender, RoutedEventArgs e) => _host.BtnDeckTabDown_Click(sender, e);
    private void BtnDeckTabToggleVis_Click(object sender, RoutedEventArgs e) => _host.BtnDeckTabToggleVis_Click(sender, e);
    private void BtnDeckTabDelete_Click(object sender, RoutedEventArgs e) => _host.BtnDeckTabDelete_Click(sender, e);
    private void BtnDeckTabSave_Click(object sender, RoutedEventArgs e) => _host.BtnDeckTabSave_Click(sender, e);
    private void LstDeckEditorButtons_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.LstDeckEditorButtons_SelectionChanged(sender, e);
    private void BtnDeckBtnUp_Click(object sender, RoutedEventArgs e) => _host.BtnDeckBtnUp_Click(sender, e);
    private void BtnDeckBtnDown_Click(object sender, RoutedEventArgs e) => _host.BtnDeckBtnDown_Click(sender, e);
    private void BtnDeckBtnToggleFav_Click(object sender, RoutedEventArgs e) => _host.BtnDeckBtnToggleFav_Click(sender, e);
    private void BtnDeckBtnDuplicate_Click(object sender, RoutedEventArgs e) => _host.BtnDeckBtnDuplicate_Click(sender, e);
    private void BtnDeckBtnOpenEditor_Click(object sender, RoutedEventArgs e) => _host.BtnDeckBtnOpenEditor_Click(sender, e);
    private void BtnDeckBtnDelete_Click(object sender, RoutedEventArgs e) => _host.BtnDeckBtnDelete_Click(sender, e);
    private void BtnDeckBtnMoveToTab_Click(object sender, RoutedEventArgs e) => _host.BtnDeckBtnMoveToTab_Click(sender, e);
    private void BtnClearDeckActionSearch_Click(object sender, RoutedEventArgs e) => _host.BtnClearDeckActionSearch_Click(sender, e);
    private void TxtDeckActionSearch_TextChanged(object sender, TextChangedEventArgs e) => _host.TxtDeckActionSearch_TextChanged(sender, e);
    private void CmbDeckBtnAction_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbDeckBtnAction_SelectionChanged(sender, e);
    private void DeckEditorPreviewField_Changed(object sender, TextChangedEventArgs e) => _host.DeckEditorPreviewField_Changed(sender, e);
    private void BtnDeckQuickIcon_Click(object sender, RoutedEventArgs e) => _host.BtnDeckQuickIcon_Click(sender, e);
    private void BtnDeckSizeStep_Click(object sender, RoutedEventArgs e) => _host.BtnDeckSizeStep_Click(sender, e);
    private void BtnDeckQuickColor_Click(object sender, RoutedEventArgs e) => _host.BtnDeckQuickColor_Click(sender, e);
    private void DeckEditorPreviewCheck_Click(object sender, RoutedEventArgs e) => _host.DeckEditorPreviewCheck_Click(sender, e);
    private void BtnDeckBtnAdd_Click(object sender, RoutedEventArgs e) => _host.BtnDeckBtnAdd_Click(sender, e);
    private void BtnDeckBtnUpdate_Click(object sender, RoutedEventArgs e) => _host.BtnDeckBtnUpdate_Click(sender, e);
    private void BtnDeckExportJson_Click(object sender, RoutedEventArgs e) => _host.BtnDeckExportJson_Click(sender, e);
    private void BtnDeckImportJson_Click(object sender, RoutedEventArgs e) => _host.BtnDeckImportJson_Click(sender, e);
    private void BtnDeckResetDefaults_Click(object sender, RoutedEventArgs e) => _host.BtnDeckResetDefaults_Click(sender, e);
    private void BtnReportLastError_Click(object sender, RoutedEventArgs e) => _host.BtnReportLastError_Click(sender, e);
    private void BtnCopyDiagnosticIssue_Click(object sender, RoutedEventArgs e) => _host.BtnCopyDiagnosticIssue_Click(sender, e);
    private void BtnClearDiagnosticIssues_Click(object sender, RoutedEventArgs e) => _host.BtnClearDiagnosticIssues_Click(sender, e);
    private void GridDiagnosticIssues_MouseDoubleClick(object sender, MouseButtonEventArgs e) => _host.GridDiagnosticIssues_MouseDoubleClick(sender, e);
    private void ChkCaptureUnhandledEvents_Click(object sender, RoutedEventArgs e) => _host.ChkCaptureUnhandledEvents_Click(sender, e);
    private void ChkWriteUnhandledEventsFile_Click(object sender, RoutedEventArgs e) => _host.ChkWriteUnhandledEventsFile_Click(sender, e);
    private void ChkGroupUnhandledEvents_Click(object sender, RoutedEventArgs e) => _host.ChkGroupUnhandledEvents_Click(sender, e);
    private void BtnScanUnhandledFiles_Click(object sender, RoutedEventArgs e) => _host.BtnScanUnhandledFiles_Click(sender, e);
    private void BtnCopyUnhandledJson_Click(object sender, RoutedEventArgs e) => _host.BtnCopyUnhandledJson_Click(sender, e);
    private void BtnOpenUnhandledFile_Click(object sender, RoutedEventArgs e) => _host.BtnOpenUnhandledFile_Click(sender, e);
    private void BtnClearUnhandledEvents_Click(object sender, RoutedEventArgs e) => _host.BtnClearUnhandledEvents_Click(sender, e);
    private void TxtUnhandledSearch_TextChanged(object sender, TextChangedEventArgs e) => _host.TxtUnhandledSearch_TextChanged(sender, e);
    private void BtnClearUnhandledSearch_Click(object sender, RoutedEventArgs e) => _host.BtnClearUnhandledSearch_Click(sender, e);
    private void GridUnhandledEvents_MouseDoubleClick(object sender, MouseButtonEventArgs e) => _host.GridUnhandledEvents_MouseDoubleClick(sender, e);
    private void BtnExportSupportBundle_Click(object sender, RoutedEventArgs e) => _host.BtnExportSupportBundle_Click(sender, e);
    private void BtnOpenLogsFolder_Click(object sender, RoutedEventArgs e) => _host.BtnOpenLogsFolder_Click(sender, e);
    private void BtnCopyDiagEnvSummary_Click(object sender, RoutedEventArgs e) => _host.BtnCopyDiagEnvSummary_Click(sender, e);
    private void BtnExportProfileBundle_Click(object sender, RoutedEventArgs e) => _host.BtnExportProfileBundle_Click(sender, e);
    private void BtnImportProfileBundle_Click(object sender, RoutedEventArgs e) => _host.BtnImportProfileBundle_Click(sender, e);
    private void BtnToggleRecording_Click(object sender, RoutedEventArgs e) => _host.BtnToggleRecording_Click(sender, e);
    private void BtnLoadReplayFile_Click(object sender, RoutedEventArgs e) => _host.BtnLoadReplayFile_Click(sender, e);
    private void BtnReplayPauseResume_Click(object sender, RoutedEventArgs e) => _host.BtnReplayPauseResume_Click(sender, e);
    private void BtnReplayStop_Click(object sender, RoutedEventArgs e) => _host.BtnReplayStop_Click(sender, e);
    private void CmbReplaySpeed_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbReplaySpeed_SelectionChanged(sender, e);
    private void ChkAllowPluginWebhooks_Click(object sender, RoutedEventArgs e) => _host.ChkAllowPluginWebhooks_Click(sender, e);
    private void BtnToggleSelectedPlugin_Click(object sender, RoutedEventArgs e) => _host.BtnToggleSelectedPlugin_Click(sender, e);
    private void BtnReloadPlugins_Click(object sender, RoutedEventArgs e) => _host.BtnReloadPlugins_Click(sender, e);
    private void BtnOpenPluginsFolder_Click(object sender, RoutedEventArgs e) => _host.BtnOpenPluginsFolder_Click(sender, e);
    private void BtnCreateSamplePlugin_Click(object sender, RoutedEventArgs e) => _host.BtnCreateSamplePlugin_Click(sender, e);
    private void ConfigAboutSection_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => _host.ConfigAboutSection_IsVisibleChanged(sender, e);
    private void ChkAboutVisualEffects_Click(object sender, RoutedEventArgs e) => _host.ChkAboutVisualEffects_Click(sender, e);
    private void BtnOpenExternalUrl_Click(object sender, RoutedEventArgs e) => _host.BtnOpenExternalUrl_Click(sender, e);
    private void BtnAboutCopyEnv_Click(object sender, RoutedEventArgs e) => _host.BtnAboutCopyEnv_Click(sender, e);
    private void ChkEnableAutoUpdateCheck_Click(object sender, RoutedEventArgs e) => _host.ChkEnableAutoUpdateCheck_Click(sender, e);
    private void BtnCheckUpdates_Click(object sender, RoutedEventArgs e) => _host.BtnCheckUpdates_Click(sender, e);
    private void BtnDownloadAndInstallUpdate_Click(object sender, RoutedEventArgs e) => _host.BtnDownloadAndInstallUpdate_Click(sender, e);
    private void BtnRunFirstRunWizard_Click(object sender, RoutedEventArgs e) => _host.BtnRunFirstRunWizard_Click(sender, e);
    private void ResponsiveGrid_SizeChanged(object sender, SizeChangedEventArgs e) => _host.ResponsiveGrid_SizeChanged(sender, e);
    private void ChkEnableAutoBindsBackup_Click(object sender, RoutedEventArgs e) => _host.ChkEnableAutoBindsBackup_Click(sender, e);
    private void BtnCreateBindsBackupNow_Click(object sender, RoutedEventArgs e) => _host.BtnCreateBindsBackupNow_Click(sender, e);
    private void BtnSaveBindsProfile_Click(object sender, RoutedEventArgs e) => _host.BtnSaveBindsProfile_Click(sender, e);
    private void BtnApplyBindsProfile_Click(object sender, RoutedEventArgs e) => _host.BtnApplyBindsProfile_Click(sender, e);
    private void BtnDeleteBindsProfile_Click(object sender, RoutedEventArgs e) => _host.BtnDeleteBindsProfile_Click(sender, e);
    private void BtnRestoreBindsBackup_Click(object sender, RoutedEventArgs e) => _host.BtnRestoreBindsBackup_Click(sender, e);
    private void CmbGameLaunchMode_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host.CmbGameLaunchMode_SelectionChanged(sender, e);
    private void CustomGameLauncherPath_LostFocus(object sender, RoutedEventArgs e) => _host.CustomGameLauncherPath_LostFocus(sender, e);
    private void BtnBrowseCustomGameLauncher_Click(object sender, RoutedEventArgs e) => _host.BtnBrowseCustomGameLauncher_Click(sender, e);
    private void BtnLaunchEliteGame_Click(object sender, RoutedEventArgs e) => _host.BtnLaunchEliteGame_Click(sender, e);
    private void ChkEnableHealthMiniStrip_Click(object sender, RoutedEventArgs e) => _host.ChkEnableHealthMiniStrip_Click(sender, e);
    private void ChkEnableFrontierLatencyProbe_Click(object sender, RoutedEventArgs e) => _host.ChkEnableFrontierLatencyProbe_Click(sender, e);
    private void BtnSampleHealthNow_Click(object sender, RoutedEventArgs e) => _host.BtnSampleHealthNow_Click(sender, e);
}
