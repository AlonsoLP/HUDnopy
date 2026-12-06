// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        UI/Views/ActivityView.xaml.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Eager-loaded Activity HUD view enclosing COVAS AI chat, GalNet,
//              cockpit radio, exploration milestones, journal history, and profile.
// -----------------------------------------------------------------------------

using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HUDnopy.UI.Views;

/// <summary>
/// Eager-loaded WPF view encapsulating COVAS AI, GalNet, cockpit radio, milestones, journal, and commander profile.
/// </summary>
public partial class ActivityView : System.Windows.Controls.UserControl, IHudView
{
    private MainWindow? _host;

    /// <summary>Initializes the Activity view.</summary>
    public ActivityView()
    {
        InitializeComponent();
    }

    internal void AttachHost(MainWindow host) => _host = host;

    /// <inheritdoc/>
    public IReadOnlyList<(string Key, FrameworkElement Element)> GetSections() =>
    [
        ("ai-copilot", ActivityAiSection),
        ("galnet", ActivityGalnetSection),
        ("cockpit-radio", ActivityRadioSection),
        ("commander-logbook", ActivityLogbookSection),
        ("exploration-milestones", ActivityMilestonesSection),
        ("journal", ActivityJournalSection),
        ("commander-profile", ActivityProfileSection)
    ];

    /// <inheritdoc/>
    public IEnumerable<System.Windows.Controls.DataGrid> GetTables() =>
    [
        GridExplorationEvents, GridJournal, GridCommanderProfile, GridGalnetArticles, GridRecentScreenshots
    ];

    /// <inheritdoc/>
    public void ApplyControlWidths(double scale)
    {
        TxtProfileSearch.Width = 190 * scale;
        CmbProfileCategory.Width = 180 * scale;
        CmbJournalHistoryFiles.Width = 300 * scale;
    }

    private void CmbJournalHistoryFiles_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host?.CmbJournalHistoryFiles_SelectionChanged(sender, e);
    private void BtnRefreshJournalHistory_Click(object sender, RoutedEventArgs e) => _host?.BtnRefreshJournalHistory_Click(sender, e);
    private void BtnExportJournalCsv_Click(object sender, RoutedEventArgs e) => _host?.BtnExportJournalCsv_Click(sender, e);
    private void BtnExportJournalJson_Click(object sender, RoutedEventArgs e) => _host?.BtnExportJournalJson_Click(sender, e);
    private void BtnAnalyzeExpeditionHistory_Click(object sender, RoutedEventArgs e) => _host?.BtnAnalyzeExpeditionHistory_Click(sender, e);
    private void BtnExportExpeditionMarkdown_Click(object sender, RoutedEventArgs e) => _host?.BtnExportExpeditionMarkdown_Click(sender, e);
    private void BtnOpenInaraCommanderProfile_Click(object sender, RoutedEventArgs e) => _host?.BtnOpenInaraCommanderProfile_Click(sender, e);
    private void TableFilter_Changed(object sender, EventArgs e) => _host?.TableFilter_Changed(sender, e);
    private void BtnRefreshGalnet_Click(object sender, RoutedEventArgs e) => _host?.BtnRefreshGalnet_Click(sender, e);
    private void BtnSpeakGalnet_Click(object sender, RoutedEventArgs e) => _host?.BtnSpeakGalnet_Click(sender, e);
    private void BtnStopGalnetSpeech_Click(object sender, RoutedEventArgs e) => _host?.BtnStopGalnetSpeech_Click(sender, e);
    private void ResponsiveSplit_SizeChanged(object sender, SizeChangedEventArgs e) => _host?.ResponsiveSplit_SizeChanged(sender, e);
    private void GridGalnetArticles_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host?.GridGalnetArticles_SelectionChanged(sender, e);
    private void BtnCopyAiChat_Click(object sender, RoutedEventArgs e) => _host?.BtnCopyAiChat_Click(sender, e);
    private void BtnExportAiChat_Click(object sender, RoutedEventArgs e) => _host?.BtnExportAiChat_Click(sender, e);
    private void BtnAiClearChat_Click(object sender, RoutedEventArgs e) => _host?.BtnAiClearChat_Click(sender, e);
    private void TxtAiPrompt_KeyDown(object sender, System.Windows.Input.KeyEventArgs e) => _host?.TxtAiPrompt_KeyDown(sender, e);
    private void BtnAiVision_Click(object sender, RoutedEventArgs e) => _host?.BtnAiVision_Click(sender, e);
    private void BtnAiHandsFree_Click(object sender, RoutedEventArgs e) => _host?.BtnAiHandsFree_Click(sender, e);
    private void BtnAiVoiceInput_Click(object sender, RoutedEventArgs e) => _host?.BtnAiVoiceInput_Click(sender, e);
    private void BtnSendAiPrompt_Click(object sender, RoutedEventArgs e) => _host?.BtnSendAiPrompt_Click(sender, e);
    private void BtnRadioPrev_Click(object sender, RoutedEventArgs e) => _host?.BtnRadioPrev_Click(sender, e);
    private void CmbRadioStation_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host?.CmbRadioStation_SelectionChanged(sender, e);
    private void BtnRadioNext_Click(object sender, RoutedEventArgs e) => _host?.BtnRadioNext_Click(sender, e);
    private void BtnRadioPlayStop_Click(object sender, RoutedEventArgs e) => _host?.BtnRadioPlayStop_Click(sender, e);
    private void BtnRadioFavorite_Click(object sender, RoutedEventArgs e) => _host?.BtnRadioFavorite_Click(sender, e);
    private void BtnMuteAudioChannel_Click(object sender, RoutedEventArgs e) => _host?.BtnMuteAudioChannel_Click(sender, e);
    private void BtnStepSlider_Click(object sender, RoutedEventArgs e) => _host?.BtnStepSlider_Click(sender, e);
    private void SldRadioVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => _host?.SldRadioVolume_ValueChanged(sender, e);
    private void CmbRadioDspMode_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host?.CmbRadioDspMode_SelectionChanged(sender, e);
    private void CmbRadioSleepTimer_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host?.CmbRadioSleepTimer_SelectionChanged(sender, e);
    private void ChkRadioAutoDuck_Click(object sender, RoutedEventArgs e) => _host?.ChkRadioAutoDuck_Click(sender, e);
    private void ChkRadioOptions_Click(object sender, RoutedEventArgs e) => _host?.ChkRadioOptions_Click(sender, e);
    private void BtnGenerateLogbookZeroToken_Click(object sender, RoutedEventArgs e) => _host?.BtnGenerateLogbookZeroToken_Click(sender, e);
    private void BtnGenerateLogbookAi_Click(object sender, RoutedEventArgs e) => _host?.BtnGenerateLogbookAi_Click(sender, e);
    private void BtnCopyLogbookMd_Click(object sender, RoutedEventArgs e) => _host?.BtnCopyLogbookMd_Click(sender, e);
    private void BtnCopyLogbookInara_Click(object sender, RoutedEventArgs e) => _host?.BtnCopyLogbookInara_Click(sender, e);
    private void BtnExportLogbookMd_Click(object sender, RoutedEventArgs e) => _host?.BtnExportLogbookMd_Click(sender, e);
    private void BtnOpenInaraLogbook_Click(object sender, RoutedEventArgs e) => _host?.BtnOpenInaraLogbook_Click(sender, e);
    private void CmbLogbookSavedEntries_SelectionChanged(object sender, SelectionChangedEventArgs e) => _host?.CmbLogbookSavedEntries_SelectionChanged(sender, e);
    private void BtnDeleteLogbookEntry_Click(object sender, RoutedEventArgs e) => _host?.BtnDeleteLogbookEntry_Click(sender, e);
    private void BtnOpenScreenshotsFolder_Click(object sender, RoutedEventArgs e) => _host?.BtnOpenScreenshotsFolder_Click(sender, e);
}
