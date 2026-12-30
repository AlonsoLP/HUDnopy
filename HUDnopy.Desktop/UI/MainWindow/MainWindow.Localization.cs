// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/MainWindow/MainWindow.Localization.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Dynamic multi-language UI refresh, table header binding, and locale switching.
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
using WpfBinding = System.Windows.Data.Binding;
using HUDnopy.Localization;
using HUDnopy.UI.Converters;
using HUDnopy.UI.Views;

namespace HUDnopy;

/// <summary>
/// Dynamic multi-language UI refresh, table header binding, and locale switching.
/// </summary>
public partial class MainWindow
{
    private void ApplyLanguageSettingsLabels(SettingsView sv)
    {
        var text = LanguageSettingsTranslations.ForLanguage(_uiLanguage);
        sv.TxtLanguageLabel.Text = text.Label;
        sv.TxtLanguageLabel.Language = System.Windows.Markup.XmlLanguage.GetLanguage(_uiLanguage);
        sv.TxtLanguageWarning.Language = System.Windows.Markup.XmlLanguage.GetLanguage(_uiLanguage);
        sv.CmbUiLanguage.ToolTip = text.Tooltip;
        sv.TxtLanguageWarning.Text = text.PartialWarning;
        sv.TxtLanguageWarning.Visibility = string.IsNullOrEmpty(text.PartialWarning) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ApplyDashboardLabels()
    {
        var text = DashboardTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;
        (TextBlock Label, string Key)[] labels =
        {
            (LblDashboardCommander, "commanderAndShip"), (LblDashboardLocation, "currentLocation"),
            (LblDashboardAlerts, "visualAlerts"),
            (LblDashboardRoute, "nextRoute"), (LblDashboardActivity, "recentActivity"),
            (LblSessionStatsTitle, "sessionStatsTitle"),
            (LblSessionLedgerTitle, "sessionLedgerTitle"),
            (LblPluginWidgetsTitle, "pluginWidgetsTitle")
        };
        BtnResetSessionStats.ToolTip = text["sessionReset"];
        System.Windows.Automation.AutomationProperties.SetName(BtnResetSessionStats, text["sessionReset"]);
        BtnArchiveSessionLedger.Content = $"💾 {text["sessionLedgerArchiveBtn"]}";
        BtnExportSessionLedgerCsv.Content = $"⬇ {text["sessionLedgerExportBtn"]}";
        foreach (var (label, key) in labels)
        {
            label.Text = text[key].ToUpper(culture);
            label.Language = System.Windows.Markup.XmlLanguage.GetLanguage(_uiLanguage);
        }
    }

    private void InitializeTableHeaderKeys()
    {
        System.Windows.Controls.DataGrid[] tables =
        {
            GridShipModules,
            GridCombatFactions, GridMassacreStacks, GridAxKills, GridSlfCrew, GridPostMortemTimeline, GridCqcMatches,
            GridSessionLedger, GridTacticalEncounters, GridBindsTrainer
        };
        RegisterTableHeadersFor(
            tables
                .Concat(ViewNavigation.GetTables())
                .Concat(ViewOperations.GetTables())
                .Concat(ViewInventory.GetTables())
                .Concat(ViewActivity.GetTables()));
    }

    private void RegisterTableHeadersFor(IEnumerable<System.Windows.Controls.DataGrid> tables)
    {
        var source = TableHeaderTranslations.ForLanguage("es-ES");
        foreach (var column in tables.SelectMany(table => table.Columns))
        {
            if (_tableHeaderKeys.ContainsKey(column))
                continue;
            if (column.Header is not string header)
                throw new InvalidOperationException("Invalid table header.");
            if (header is "#" or "ID")
                continue;
            string? key = TableHeader.GetKey(column);
            if (key is null || !source.ContainsKey(key))
                throw new InvalidOperationException($"Missing table header key: {header}");
            _tableHeaderKeys.Add(column, key);
        }
    }

    private void ApplyTableHeadersFor(IEnumerable<System.Windows.Controls.DataGrid> tables)
    {
        var text = TableHeaderTranslations.ForLanguage(_uiLanguage);
        foreach (var column in tables.SelectMany(table => table.Columns))
        {
            if (_tableHeaderKeys.TryGetValue(column, out string? key))
                column.Header = text[key];
        }
    }

    private void ApplyTableHeaders()
    {
        var text = TableHeaderTranslations.ForLanguage(_uiLanguage);
        foreach (var (column, key) in _tableHeaderKeys)
            column.Header = text[key];

        string unit = DashboardTranslations.ForLanguage(_uiLanguage)["lightYears"];
        ViewNavigation.GridNavRoute.Language = System.Windows.Markup.XmlLanguage.GetLanguage(_uiLanguage);
        ((DataGridTextColumn)ViewNavigation.GridNavRoute.Columns[4]).Binding = new WpfBinding("StepDistanceLy")
        {
            StringFormat = $"{{0:0.0}} {unit}"
        };
        ((DataGridTextColumn)ViewNavigation.GridNavRoute.Columns[5]).Binding = new WpfBinding("DistanceFromStartLy")
        {
            StringFormat = $"{{0:0.0}} {unit}"
        };
    }

    private void ApplyMaterialLabels()
    {
        var text = MaterialTranslations.ForLanguage(_uiLanguage);
        ViewInventory.LblMaterials.Text = text["title"].ToUpper(UiCulture);
        ViewInventory.TxtMaterialSearch.ToolTip = text["search"];
        ViewInventory.TxtWishlistTarget.ToolTip = text["wishlistTargetTip"];
        ViewInventory.BtnToggleWishlist.ToolTip = text["wishlistToggle"];
        System.Windows.Automation.AutomationProperties.SetName(ViewInventory.BtnToggleWishlist, text["wishlistToggle"]);
        ViewInventory.TxtShipLockerSearch.ToolTip = text["search"];
        ViewInventory.CmbMaterialCategory.ToolTip = text["categoryFilter"];
        ViewInventory.CmbMaterialRarity.ToolTip = text["rarityFilter"];
        System.Windows.Automation.AutomationProperties.SetName(ViewInventory.TxtMaterialSearch, text["search"]);
        System.Windows.Automation.AutomationProperties.SetName(ViewInventory.CmbMaterialCategory, text["categoryFilter"]);
        System.Windows.Automation.AutomationProperties.SetName(ViewInventory.CmbMaterialRarity, text["rarityFilter"]);
        var language = System.Windows.Markup.XmlLanguage.GetLanguage(_uiLanguage);
        ViewInventory.LblMaterials.Language = language;
        ViewInventory.TxtMaterialSearch.Language = language;
        ViewInventory.CmbMaterialCategory.Language = language;
        ViewInventory.CmbMaterialRarity.Language = language;
        ViewInventory.GridMaterials.Language = language;
        string[] categories = { "allCategories", "raw", "manufactured", "encoded" };
        string[] rarities = { "allRarities", "veryCommon", "common", "standard", "rare", "veryRare", "unclassified" };
        for (int i = 0; i < categories.Length; i++)
            ((System.Windows.Controls.ComboBoxItem)ViewInventory.CmbMaterialCategory.Items[i]).Content = text[categories[i]];
        string[] cheatsheetCategories = { "allCategories", "raw", "encoded", "manufactured" };
        if (ViewInventory.CmbCheatsheetCategory is not null)
        {
            for (int i = 0; i < cheatsheetCategories.Length && i < ViewInventory.CmbCheatsheetCategory.Items.Count; i++)
                ((System.Windows.Controls.ComboBoxItem)ViewInventory.CmbCheatsheetCategory.Items[i]).Content = text[cheatsheetCategories[i]];
        }
        for (int i = 0; i < rarities.Length; i++)
            ((System.Windows.Controls.ComboBoxItem)ViewInventory.CmbMaterialRarity.Items[i]).Content =
                i is >= 1 and <= 5 ? $"{text[rarities[i]]} ({i})" : text[rarities[i]];

        ((DataGridTextColumn)ViewInventory.GridMaterials.Columns[1]).Binding = new WpfBinding("Category")
        {
            Converter = new MaterialValueConverter(_uiLanguage, true)
        };
        ((DataGridTextColumn)ViewInventory.GridMaterials.Columns[2]).Binding = new WpfBinding("Grade")
        {
            Converter = new MaterialValueConverter(_uiLanguage, false),
            TargetNullValue = text["unclassified"]
        };
        UpdateMaterialsStatus(GetDesktopSanitizedState());
        ApplyMaterialFilters();
    }

    private void ApplyFlightLabels()
    {
        var text = FlightTranslations.ForLanguage(_uiLanguage);
        ApplyTextTree(CockpitResourcesSection, text, flightLabels: true, uppercaseTitles: true);
        ApplyTextTree(CockpitSystemsSection, text, flightLabels: true, uppercaseTitles: true);
        ApplyTextTree(CockpitOnFootSection, text, flightLabels: true, uppercaseTitles: true);
        ApplyTextTree(CockpitModulesSection, text, flightLabels: true, uppercaseTitles: true);
        ApplyTextTree(ViewNavigation, text, flightLabels: true, uppercaseTitles: true);
        if (ViewNavigation.BtnToggleSystemMap is not null && ViewNavigation.SystemMapControl is not null)
        {
            bool visible = ViewNavigation.SystemMapControl.Visibility == Visibility.Visible;
            ViewNavigation.BtnToggleSystemMap.Content = visible
                ? $"{text["systemMapBtn"]}  ▴"
                : $"{text["systemMapBtn"]}  ▾";
        }
        if (ViewNavigation.BtnSystemMapMode is not null && ViewNavigation.SystemMapControl is not null)
            ViewNavigation.BtnSystemMapMode.Content = text[ViewNavigation.SystemMapControl.IsOrreryMode ? "systemMapModeSchematic" : "systemMapModeOrrery"];
        if (ViewNavigation.BtnRouteMapMode is not null && ViewNavigation.RouteStarMapControl is not null)
            ViewNavigation.BtnRouteMapMode.Content = text[ViewNavigation.RouteStarMapControl.UseSpanshRoute ? "routeMapSourceSpansh" : "routeMapSourceNav"];
        _lastBoxelKey = "";
        UpdateBoxelSurveyUi(GetDesktopSanitizedState());
        UpdateNavigationActionsColumns();
        UpdateGalaxyStatusUi(_galaxyStatus.Current);
        if (ViewNavigation.TxtSpanshFactionSearch is not null)
            ViewNavigation.TxtSpanshFactionSearch.ToolTip = text["spanshFactionSearchPlaceholder"];
        string[] jumpBoostKeys = { "jumpBoostNormal", "jumpBoostFsd25", "jumpBoostFsd50", "jumpBoostFsd100", "jumpBoostNeutron" };
        if (ViewNavigation.CmbJumpSandboxBoost is not null)
        {
            for (int i = 0; i < jumpBoostKeys.Length && i < ViewNavigation.CmbJumpSandboxBoost.Items.Count; i++)
                ((System.Windows.Controls.ComboBoxItem)ViewNavigation.CmbJumpSandboxBoost.Items[i]).Content = text[jumpBoostKeys[i]];
        }
        if (ViewNavigation.CmbSpanshCarrierService is not null)
        {
            foreach (var item in ViewNavigation.CmbSpanshCarrierService.Items.OfType<System.Windows.Controls.ComboBoxItem>())
            {
                string? svcTag = item.Tag?.ToString();
                if (string.Equals(svcTag, "Repair", StringComparison.OrdinalIgnoreCase)) item.Content = text["spanshSvcRepair"];
                else if (string.Equals(svcTag, "Refuel", StringComparison.OrdinalIgnoreCase)) item.Content = text["spanshSvcRefuel"];
                else if (string.Equals(svcTag, "Shipyard", StringComparison.OrdinalIgnoreCase)) item.Content = text["spanshSvcShipyard"];
            }
        }
        if (ViewNavigation.ExoRadarControl is not null)
            ViewNavigation.ExoRadarControl.SampleLabel = text["exoRadarSampleLabel"];
        if (ViewNavigation.RouteStarMapControl is not null)
            ViewNavigation.RouteStarMapControl.EmptyText = text["routeMapNoCoords"];
        if (ViewActivity.AiAudioVisualizer is not null)
            ViewActivity.AiAudioVisualizer.SetLocalization(text["vizStandby"], text["vizNoActiveStream"]);
        if (ViewActivity.RadioSpectrumVisualizer is not null)
            ViewActivity.RadioSpectrumVisualizer.SetLocalization(text["vizStandby"], text["vizNoActiveStream"]);
        RefreshDesktopDashboardLayoutLocalization();
    }

    private void ApplyTextTree(DependencyObject root, IReadOnlyDictionary<string, string> text, bool flightLabels = false, bool uppercaseTitles = false)
    {
        var language = System.Windows.Markup.XmlLanguage.GetLanguage(_uiLanguage);
        void Apply(DependencyObject node)
        {
            string? key = UiText.GetKey(node);
            if (key is not null)
            {
                string value = text[key];
                if (flightLabels && key is ("oxygen" or "health" or "temperature" or "gravity" or "weapon"))
                    value += ": ";
                if (uppercaseTitles && key.EndsWith("Title", StringComparison.Ordinal))
                    value = value.ToUpper(UiCulture);
                if (node is TextBlock block)
                    block.Text = value;
                else if (node is HeaderedContentControl headered && headered.Header is string)
                    headered.Header = value;
                else if (node is System.Windows.Controls.ContentControl control && control.Content is string)
                    control.Content = value;
                else
                    throw new InvalidOperationException($"Invalid UI element: {key}.");
                if (node is FrameworkElement element)
                    element.Language = language;
            }
            string? tooltipKey = UiText.GetTooltipKey(node);
            if (tooltipKey is not null && node is FrameworkElement tooltipElement)
            {
                string tipValue = text[tooltipKey];
                tooltipElement.ToolTip = tipValue;
                if (key is null)
                    System.Windows.Automation.AutomationProperties.SetName(tooltipElement, tipValue);
            }
            foreach (object child in LogicalTreeHelper.GetChildren(node))
                if (child is DependencyObject dependency)
                    Apply(dependency);
        }
        Apply(root);
    }

    private void ApplySettingsLabels()
    {
        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        UpdateSpanshUi(_spanshSystemDataService.State);
        string oldReady = _readyStatusText;
        _readyStatusText = text["readyStatus"];
        if (TxtStatusBarLeft.Text == oldReady)
            TxtStatusBarLeft.Text = _readyStatusText;
        BtnOpenWebHeader.ToolTip = text["openWeb"];
        System.Windows.Automation.AutomationProperties.SetName(BtnOpenWebHeader, text["openWeb"]);
        if (BtnNightMode is not null)
        {
            BtnNightMode.ToolTip = text["nightModeBtnTip"];
            System.Windows.Automation.AutomationProperties.SetName(BtnNightMode, text["nightModeBtnName"]);
            RefreshNightModeHeaderButton();
        }
        if (BtnStreamerPrivacy is not null)
        {
            BtnStreamerPrivacy.ToolTip = text["streamerPrivacyBtnTip"];
            System.Windows.Automation.AutomationProperties.SetName(BtnStreamerPrivacy, text["streamerPrivacyBtnName"]);
        }
        BtnToggleOverlay.ToolTip = text["overlayTip"];
        System.Windows.Automation.AutomationProperties.SetName(BtnToggleOverlay, text["overlayName"]);
        BtnExitHeader.ToolTip = text["exitApp"];
        System.Windows.Automation.AutomationProperties.SetName(BtnExitHeader, text["exit"]);
        BtnToggleFullscreen.ToolTip = text[_isFullscreen ? "windowed" : "fullscreen"];
        System.Windows.Automation.AutomationProperties.SetName(BtnToggleFullscreen, text["fullscreenName"]);
        var flQt = FlightTranslations.ForLanguage(_uiLanguage);
        if (BtnQuickToolsMenu is not null)
        {
            BtnQuickToolsMenu.ToolTip = flQt["quickToolsMenuTip"];
            System.Windows.Automation.AutomationProperties.SetName(BtnQuickToolsMenu, flQt["quickToolsMenuTip"]);
        }
        if (TxtQuickNightModeLabel is not null) TxtQuickNightModeLabel.Text = flQt["quickToolsNightMode"];
        if (TxtQuickPrivacyLabel is not null) TxtQuickPrivacyLabel.Text = flQt["quickToolsStreamerPrivacy"];
        if (TxtQuickOverlayLabel is not null) TxtQuickOverlayLabel.Text = flQt["quickToolsOverlay"];
        if (TxtQuickLayoutLabel is not null) TxtQuickLayoutLabel.Text = flQt["quickToolsLayoutEditor"];
        if (TxtQuickOpenWebLabel is not null) TxtQuickOpenWebLabel.Text = flQt["quickToolsOpenWeb"];
        if (TxtQuickFullscreenLabel is not null) TxtQuickFullscreenLabel.Text = flQt["quickToolsFullscreen"];
        if (TxtQuickExitLabel is not null) TxtQuickExitLabel.Text = flQt["quickToolsExit"];
        RefreshQuickToolsIndicator();
        if (_trayIcon is not null)
        {
            _trayIcon.ToolTipText = text["trayActive"];
            if (_trayItemOpen is not null) _trayItemOpen.Header = text["trayOpen"];
            if (_trayItemWeb is not null) _trayItemWeb.Header = text["trayWeb"];
            if (_trayItemReload is not null) _trayItemReload.Header = text["trayReload"];
            if (_trayItemExit is not null) _trayItemExit.Header = text["exit"];
        }
        if (_settingsView is { } sv)
            ApplySettingsViewLabels(sv);
    }

    private void ApplySettingsViewLabels(SettingsView sv)
    {
        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        ApplyLanguageSettingsLabels(sv);
        ApplyTextTree(sv, text);
        sv.TxtConfigPathsTitle.Text = text["pathsTitle"];
        sv.TxtBindsProfileLabel.Text = text["profileShort"];
        sv.TxtConfigSelectedBindsFile.ToolTip = text["profilePathTip"];
        sv.BtnBrowseJournalFolder.ToolTip = text["browseJournal"];
        sv.BtnBrowseBindingsFolder.ToolTip = text["browseBindings"];
        sv.BtnBrowseBindsProfile.ToolTip = text["browseProfile"];
        System.Windows.Automation.AutomationProperties.SetName(sv.BtnBrowseJournalFolder, text["browseJournal"]);
        System.Windows.Automation.AutomationProperties.SetName(sv.BtnBrowseBindingsFolder, text["browseBindings"]);
        System.Windows.Automation.AutomationProperties.SetName(sv.BtnBrowseBindsProfile, text["browseProfile"]);
        System.Windows.Automation.AutomationProperties.SetName(sv.BtnRestartWebServer, text["restart"]);
        System.Windows.Automation.AutomationProperties.SetName(sv.BtnOpenWebConfig, text["openBrowser"]);
        System.Windows.Automation.AutomationProperties.SetName(sv.BtnCopyWebUrl, text["copyUrl"]);
        System.Windows.Automation.AutomationProperties.SetName(sv.BtnDisconnectWebClients, text["webDisconnectAll"]);
        sv.BtnCopyWebSessionCode.ToolTip = text["copySessionCode"];
        System.Windows.Automation.AutomationProperties.SetName(sv.BtnTestAlertVoice, text["testVoice"]);
        System.Windows.Automation.AutomationProperties.SetName(sv.BtnPickCustomColor, text["pickColor"]);
        System.Windows.Automation.AutomationProperties.SetName(sv.TxtUnhandledSearch, text["unhandledSearch"]);
        RefreshUnhandledMessagesUi();
        if (sv.ChkEnableSpanshSystemData.Content is TextBlock spanshLabel)
            spanshLabel.Text = text["enableSpanshData"];
        sv.ChkEnableSpanshSystemData.ToolTip = text["spanshDataTooltip"];
        RefreshSpanshCacheUi();
        RefreshSpanshFactionsDumpUi();
        PopulateShipCovasProfileCombos(sv);
        LoadShipCovasRoleFields(sv);
        RefreshMacroBuilderActions(sv);
        UpdateScreenshotManagerVisibility(sv);
        UpdateThemePresetOptions();
        UpdateBindingsProfileInfo();
        UpdateSpeechQueueUi();
        RefreshWebCertificateTrustUi();
        RefreshOpenDeckStatusUi();
        RefreshObsOverlayUrlUi();
        sv.ChkEnableAnomalyPredictor.Content = text["anomalyEnableLabel"];
        sv.LblAnomalyHighG.Text = text["anomalyHighGLabel"];
        sv.LblAnomalyEccentricity.Text = text["anomalyEccLabel"];
        sv.ChkAnomalyShepherd.Content = text["anomalyShepherdLabel"];
        sv.ChkAnomalyRingGrazing.Content = text["anomalyRingGrazingLabel"];
        sv.ChkAnomalyHeliumBoxel.Content = text["anomalyHeliumLabel"];
        sv.ChkAnomalyHgePredictor.Content = text["anomalyHgeLabel"];
        if (sv.CmbGameLaunchMode is not null)
        {
            foreach (var item in sv.CmbGameLaunchMode.Items.OfType<System.Windows.Controls.ComboBoxItem>())
            {
                if (string.Equals(item.Tag?.ToString(), "custom", StringComparison.OrdinalIgnoreCase))
                    item.Content = text["launchModeCustom"];
            }
        }
        if (sv.CmbWingSyncMode is not null)
        {
            foreach (var item in sv.CmbWingSyncMode.Items.OfType<System.Windows.Controls.ComboBoxItem>())
            {
                string? modeTag = item.Tag?.ToString();
                if (string.Equals(modeTag, "client", StringComparison.OrdinalIgnoreCase)) item.Content = text["wingSyncModeClient"];
                else if (string.Equals(modeTag, "host", StringComparison.OrdinalIgnoreCase)) item.Content = text["wingSyncModeHost"];
            }
        }
        if (sv.TxtHeadTrackingStatus is not null &&
            (string.IsNullOrWhiteSpace(sv.TxtHeadTrackingStatus.Text) || sv.ChkEnableHeadTrackingUdp?.IsChecked != true))
        {
            sv.TxtHeadTrackingStatus.Text = text["headTrackingOff"];
        }
        if (sv.TxtHealthMonitorPreview is not null &&
            (string.IsNullOrWhiteSpace(sv.TxtHealthMonitorPreview.Text) ||
             string.Equals(sv.TxtHealthMonitorPreview.Text, "Monitor OFF", StringComparison.OrdinalIgnoreCase)))
        {
            sv.TxtHealthMonitorPreview.Text = text["healthMonitorOff"];
        }
        RefreshWhisperStatusUi();
        if (_installedVoiceNames is not null)
            ApplySpeechVoiceOptions(_configService.Current.SpeechVoiceName);
        else
            sv.TxtAlertVoiceStatus.Text = text["searchingVoices"];
    }

    private IReadOnlyList<CargoItem>? _lastSarCargoSource;
    private string _lastSarCargoLang = "";

    private void UpdateSarCargoSummaryUi(ShipState s)
    {
        if (ViewNavigation.TxtSarCargoSummary is not { } sarTxt)
            return;
        if (ReferenceEquals(_lastSarCargoSource, s.CargoInventory) &&
            string.Equals(_lastSarCargoLang, _uiLanguage, StringComparison.Ordinal))
            return;
        _lastSarCargoSource = s.CargoInventory;
        _lastSarCargoLang = _uiLanguage;
        var sar = SearchAndRescueService.AnalyzeCargo(s);
        if (sar.HasSarCargo)
        {
            string fmt = OperationsTranslations.ForLanguage(_uiLanguage)["sarCargoSummary"];
            string nextText = string.Format(
                UiCulture,
                fmt,
                sar.TotalSarTons,
                sar.OccupiedEscapePods,
                sar.DamagedEscapePods,
                sar.BlackBoxes,
                sar.OtherSarTons);
            if (!string.Equals(sarTxt.Text, nextText, StringComparison.Ordinal))
                sarTxt.Text = nextText;
            if (sarTxt.Visibility != Visibility.Visible)
                sarTxt.Visibility = Visibility.Visible;
        }
        else if (sarTxt.Visibility != Visibility.Collapsed)
        {
            sarTxt.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyOperationsLabels()
    {
        var text = OperationsTranslations.ForLanguage(_uiLanguage);
        var materialText = MaterialTranslations.ForLanguage(_uiLanguage);
        string[] csvDatasets = { "csvDatasetJumps", "csvDatasetExobiology", "csvDatasetCarrier", "csvDatasetMining", "csvDatasetCargo" };
        if (ViewActivity.CmbUniversalCsvDataset is not null)
        {
            for (int i = 0; i < csvDatasets.Length && i < ViewActivity.CmbUniversalCsvDataset.Items.Count; i++)
                ((System.Windows.Controls.ComboBoxItem)ViewActivity.CmbUniversalCsvDataset.Items[i]).Content = text[csvDatasets[i]];
        }
        if (CmbWatchlistTag is not null)
        {
            foreach (var item in CmbWatchlistTag.Items.OfType<System.Windows.Controls.ComboBoxItem>())
            {
                string? wTag = item.Tag?.ToString();
                if (string.Equals(wTag, "Hostile", StringComparison.OrdinalIgnoreCase)) item.Content = text["watchlistTagHostile"];
                else if (string.Equals(wTag, "Ganker", StringComparison.OrdinalIgnoreCase)) item.Content = text["watchlistTagGanker"];
                else if (string.Equals(wTag, "Ally", StringComparison.OrdinalIgnoreCase)) item.Content = text["watchlistTagAlly"];
            }
        }
        if (ViewActivity.CmbCommsChannel is not null)
        {
            foreach (var item in ViewActivity.CmbCommsChannel.Items.OfType<System.Windows.Controls.ComboBoxItem>())
            {
                string? chTag = item.Tag?.ToString();
                if (chTag == "/l") item.Content = text["commsChannelLocal"];
                else if (chTag == "/w") item.Content = text["commsChannelWing"];
                else if (chTag == "/s") item.Content = text["commsChannelSquad"];
                else if (chTag == "/sy") item.Content = text["commsChannelSystem"];
            }
        }
        if (_fileWatcher is not null)
            UpdateSarCargoSummaryUi(GetDesktopSanitizedState());
        ViewInventory.TxtMarketSearch.ToolTip = text["marketSearch"];
        ViewActivity.TxtProfileSearch.ToolTip = text["profileSearch"];
        ViewInventory.CmbMarketCategory.ToolTip = materialText["categoryFilter"];
        ViewActivity.CmbProfileCategory.ToolTip = materialText["categoryFilter"];
        System.Windows.Automation.AutomationProperties.SetName(ViewInventory.TxtMarketSearch, text["marketSearch"]);
        System.Windows.Automation.AutomationProperties.SetName(ViewActivity.TxtProfileSearch, text["profileSearch"]);
        System.Windows.Automation.AutomationProperties.SetName(ViewInventory.CmbMarketCategory, materialText["categoryFilter"]);
        System.Windows.Automation.AutomationProperties.SetName(ViewActivity.CmbProfileCategory, materialText["categoryFilter"]);
        ApplyTextTree(ViewOperations, text, uppercaseTitles: true);
        ApplyTextTree(ViewInventory, text, uppercaseTitles: true);
        ApplyTextTree(ViewActivity, text, uppercaseTitles: true);
        if (ViewActivity.CmbLogbookScope is not null && ViewActivity.CmbLogbookScope.SelectedIndex < 0)
            ViewActivity.CmbLogbookScope.SelectedIndex = 0;
        RefreshLogbookEntriesUi();
        RefreshRecentScreenshotsUi();
        RefreshActiveCovasProfileUi();
        RefreshMicrophoneAvailabilityUi();
        ApplyTextTree(OperationsCombatSection, text, uppercaseTitles: true);
        ViewNavigation.LblExplorationBodies.Text = text["explorationTitle"].ToUpper(UiCulture);
        void SetColumn(System.Windows.Controls.DataGrid grid, int index, OperationsValue kind)
        {
            ((DataGridTextColumn)grid.Columns[index]).Binding = new WpfBinding
            {
                Converter = new OperationsValueConverter(_uiLanguage, kind)
            };
        }
        void SetNumberColumn(System.Windows.Controls.DataGrid grid, int index, string property, bool credits = false)
        {
            ((DataGridTextColumn)grid.Columns[index]).Binding = new WpfBinding(property)
            {
                ConverterCulture = UiCulture,
                StringFormat = credits ? "{0:N0} CR" : "{0:N0}"
            };
        }
        SetColumn(ViewInventory.GridCargo, 2, OperationsValue.CargoState);
        SetColumn(ViewOperations.GridMissions, 0, OperationsValue.MissionName);
        SetColumn(ViewOperations.GridMissions, 4, OperationsValue.MissionExpiry);
        SetColumn(ViewOperations.GridMissions, 5, OperationsValue.MissionRemaining);
        SetColumn(ViewOperations.GridPassengers, 0, OperationsValue.PassengerType);
        SetColumn(ViewOperations.GridPassengers, 1, OperationsValue.PassengerCount);
        SetColumn(ViewOperations.GridPassengers, 4, OperationsValue.PassengerExpiry);
        SetColumn(ViewInventory.GridMarket, 10, OperationsValue.MarketFlags);
        SetNumberColumn(ViewInventory.GridMarket, 2, nameof(MarketCommodityItem.BuyPrice), true);
        SetNumberColumn(ViewInventory.GridMarket, 3, nameof(MarketCommodityItem.SellPrice), true);
        SetNumberColumn(ViewInventory.GridMarket, 4, nameof(MarketCommodityItem.MeanPrice), true);
        SetNumberColumn(ViewInventory.GridMarket, 5, nameof(MarketCommodityItem.Stock));
        SetNumberColumn(ViewInventory.GridMarket, 7, nameof(MarketCommodityItem.Demand));
        SetNumberColumn(ViewInventory.GridOutfitting, 2, nameof(OutfittingItem.BuyPrice), true);
        SetNumberColumn(ViewInventory.GridShipyard, 1, nameof(ShipyardItem.ShipPrice), true);
        var sanitizedOpsState = GetDesktopSanitizedState();
        UpdateOperationsStatus(sanitizedOpsState);
        UpdateAsteroidRespawnsUi();
        UpdateCommsHubUi();
        UpdateSynthesisAdvisorUi(sanitizedOpsState);
        UpdateNotorietyUi();
        UpdateSlfCrewUi();
        UpdateCombatPostMortemUi();
        UpdateBuckyballTimerUi();
        UpdateUnlockRoadmapUi(sanitizedOpsState);
        UpdateAfkGuardianUi();
        UpdateJumpSandboxUi(sanitizedOpsState);
        UpdateStationQuickFlipUi(sanitizedOpsState);
        UpdatePadSizeGuardUi(sanitizedOpsState);
        UpdateCadetTutorUi();
        UpdateCqcTrackerUi();
        UpdateCodexTrackerUi();
        UpdateLoreRadarUi();
        UpdateExplorationUi(sanitizedOpsState);
        UpdateProfileUi(sanitizedOpsState);
        UpdateMarketUi(sanitizedOpsState);
        UpdateMaterialTraderSummary(sanitizedOpsState);
        UpdateCarrierAdvancedUi(sanitizedOpsState);
        UpdateBgsAndSystemNoteUi(sanitizedOpsState);
        UpdateLandingPadUi(sanitizedOpsState);
        UpdateSessionStatsUi(sanitizedOpsState);
        RefreshJournalHistoryList();
        if (_viewingHistoricalJournal && _lastHistoricalJournalEntries is not null && ViewActivity.GridJournal is not null)
            RefreshHistoricalJournalPrivacyUi();
        if (_lastExpeditionStats is not null && ViewActivity.TxtExpeditionSummary is not null)
            ViewActivity.TxtExpeditionSummary.Text = FormatExpeditionSummary(_lastExpeditionStats);
        RefreshGalpediaUi();
        RefreshAiSavingsBadge();
        var flHealth = FlightTranslations.ForLanguage(_uiLanguage);
        if (TxtServiceHealthTitle is not null)
            TxtServiceHealthTitle.Text = flHealth["svcHealthTitle"];
        if (BtnRefreshServicesHealth is not null)
        {
            BtnRefreshServicesHealth.ToolTip = flHealth["svcHealthSyncTooltip"];
            System.Windows.Automation.AutomationProperties.SetName(BtnRefreshServicesHealth, flHealth["svcHealthSyncTooltip"]);
        }
        if (ServiceHealthStrip is not null)
            ServiceHealthStrip.ToolTip = flHealth["svcHealthStripTooltip"];
        if (BtnRefreshGalaxyStatus is not null)
        {
            BtnRefreshGalaxyStatus.ToolTip = flHealth["galaxyStatusRefreshTooltip"];
            System.Windows.Automation.AutomationProperties.SetName(BtnRefreshGalaxyStatus, flHealth["galaxyStatusRefreshTooltip"]);
        }
        if (BtnCopyRowDetail is not null)
        {
            BtnCopyRowDetail.ToolTip = text["rowDetailCopyTip"];
            System.Windows.Automation.AutomationProperties.SetName(BtnCopyRowDetail, text["rowDetailCopyTip"]);
        }
        if (BtnRowDetailArdent is not null)
        {
            BtnRowDetailArdent.Content = text["rowDetailArdentBtn"];
            BtnRowDetailArdent.ToolTip = text["rowDetailArdentTip"];
        }
        if (BtnPrevRowDetail is not null)
        {
            BtnPrevRowDetail.ToolTip = text["rowDetailPrevTip"];
            System.Windows.Automation.AutomationProperties.SetName(BtnPrevRowDetail, text["rowDetailPrevTip"]);
        }
        if (BtnNextRowDetail is not null)
        {
            BtnNextRowDetail.ToolTip = text["rowDetailNextTip"];
            System.Windows.Automation.AutomationProperties.SetName(BtnNextRowDetail, text["rowDetailNextTip"]);
        }
        RefreshServiceHealthUi(forceOverlay: ServiceHealthOverlay?.Visibility == Visibility.Visible);
        if (_cockpitRadio is not null)
            RefreshCockpitRadioUi(_cockpitRadio.GetStatus());
        RefreshAudioMixerUi();
    }

    private void UpdateProfileUi(ShipState state)
    {
        _lastProfileSource = state.CommanderProfile;
        var selected = (ViewActivity.GridCommanderProfile.SelectedItem as ProfileValueView)?.Item;
        var rows = state.CommanderProfile.Select(item => ProfileTranslations.Present(item, _uiLanguage)).ToList();
        ViewActivity.GridCommanderProfile.ItemsSource = rows;
        UpdateFilterCategories(ViewActivity.CmbProfileCategory, rows.Select(row => new FilterOption(CategoryKey(row.CategoryId), row.Category)));
        ApplyTableFilters();
        if (selected is not null)
            ViewActivity.GridCommanderProfile.SelectedItem = rows.FirstOrDefault(row => ReferenceEquals(row.Item, selected) ||
                (row.Item.CategoryKey == selected.CategoryKey && row.Item.Category == selected.Category && row.Item.Name == selected.Name));
    }

    private (IReadOnlyList<MissionItem>? Missions,
        IReadOnlyList<PassengerItem>? Passengers,
        IReadOnlyList<BackpackItem>? Backpack,
        IReadOnlyList<ProfileValueItem>? Profile,
        DateTimeOffset? MarketTs, string MarketStation,
        DateTimeOffset? OutfittingTs, string OutfittingStation,
        DateTimeOffset? ShipyardTs, string ShipyardStation,
        DateTimeOffset? ColTs, double? ColProgress, bool? ColComplete, bool? ColFailed,
        string Language)? _lastOperationsStatusKey;

    private void UpdateOperationsStatus(ShipState state)
    {
        var key = (
            state.ActiveMissions,
            state.PassengerManifest,
            state.BackpackInventory,
            state.CommanderProfile,
            state.Market.Timestamp, state.Market.StationName,
            state.Outfitting.Timestamp, state.Outfitting.StationName,
            state.Shipyard.Timestamp, state.Shipyard.StationName,
            state.Colonisation.Timestamp, state.Colonisation.ConstructionProgress, state.Colonisation.ConstructionComplete, state.Colonisation.ConstructionFailed,
            _uiLanguage);
        if (_lastOperationsStatusKey == key)
            return;
        _lastOperationsStatusKey = key;

        var text = OperationsTranslations.ForLanguage(_uiLanguage);
        ViewOperations.TxtMissionsStatus.Text = state.ActiveMissions.Count == 0 ? text["missionsEmpty"] :
            string.Format(text["missionsCount"], state.ActiveMissions.Count);
        ViewOperations.TxtPassengerStatus.Text = state.PassengerManifest.Count == 0 ? text["passengersEmpty"] :
            string.Format(text["passengersCount"], state.PassengerManifest.Count);
        ViewInventory.TxtBackpackStatus.Text = state.BackpackInventory.Count == 0 ? text["backpackWaiting"] :
            string.Format(text["backpackCount"], state.BackpackInventory.Count);
        ViewActivity.TxtProfileStatus.Text = state.CommanderProfile.Count == 0 ? text["profileWaiting"] :
            string.Format(text["profileCount"], state.CommanderProfile.Count);
        ViewInventory.TxtMarketStatus.Text = OperationsTranslations.Snapshot(state.Market.Timestamp, state.Market.StationName, state.Market.StarSystem, "marketUnavailable", _uiLanguage);
        ViewInventory.TxtOutfittingStatus.Text = OperationsTranslations.Snapshot(state.Outfitting.Timestamp, state.Outfitting.StationName, state.Outfitting.StarSystem, "outfittingUnavailable", _uiLanguage);
        ViewInventory.TxtShipyardStatus.Text = OperationsTranslations.Snapshot(state.Shipyard.Timestamp, state.Shipyard.StationName, state.Shipyard.StarSystem, "shipyardUnavailable", _uiLanguage);
        ViewOperations.TxtColonisationStatus.Text = OperationsTranslations.Construction(state.Colonisation, _uiLanguage);
        string progress = state.Colonisation.ConstructionProgress.HasValue
            ? $"{(state.Colonisation.ConstructionProgress.Value * 100).ToString("0.#", UiCulture)}%"
            : "---";
        ViewOperations.TxtColonisationProgress.Text = string.Format(text["progress"], progress);
    }

    private void UpdateExplorationUi(ShipState state)
    {
        _lastExplorationBodiesSource = state.ExplorationBodies;
        var text = ExplorationTranslations.ForLanguage(_uiLanguage);
        var selected = (ViewNavigation.GridExplorationBodies.SelectedItem as ExplorationBodyView)?.Body;
        var rows = state.ExplorationBodies.Select(body => ExplorationTranslations.Present(body, _uiLanguage)).ToList();
        ViewNavigation.GridExplorationBodies.ItemsSource = rows;
        if (selected is not null)
            ViewNavigation.GridExplorationBodies.SelectedItem = rows.FirstOrDefault(row => ReferenceEquals(row.Body, selected) ||
                (!string.IsNullOrEmpty(selected.Id) && row.Body.Id == selected.Id));
        ViewNavigation.TxtExplorationBodiesStatus.Text = rows.Count == 0 ? text["empty"] :
            string.Format(text["bodyCount"], rows.Count, state.ExplorationBodies[0].SystemName);
        if (ViewNavigation.SystemMapSection is not null && ViewNavigation.SystemMapControl is not null)
        {
            ViewNavigation.SystemMapSection.Visibility = state.ExplorationBodies.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (state.ExplorationBodies.Count > 0)
                ViewNavigation.SystemMapControl.UpdateMap(state.ExplorationBodies, state.CurrentSystem);
        }
        ViewActivity.TxtExplorationEventsStatus.Text = ViewActivity.GridExplorationEvents.Items.Count == 0 ? text["milestonesEmpty"] :
            string.Format(text["milestonesCount"], ViewActivity.GridExplorationEvents.Items.Count);
        UpdateExplorationProgressAndTracker(state);
        UpdateAstrophotographyUi(state);
    }

    private (int? TotalBodies, int ScannedBodies, bool AllFound, long UnsoldCarto, long UnsoldExo, string Language)? _lastExplorationPortfolioKey;
    private bool? _lastExoTrackerActive;
    private ExobiologyTrackerState? _lastExoTrackerRef;
    private string? _lastExoTrackerLang;
    private System.Windows.Media.Color? _lastExoRadarAccentColor;
    private (string Species, string Genus, string Language)? _lastExoGuideKey;

    private readonly Dictionary<string, System.Windows.Media.Geometry> _exoGuideGeometryCache = new(StringComparer.Ordinal);

    private System.Windows.Media.Geometry? GetCachedExoGuideGeometry(string pathData)
    {
        if (string.IsNullOrWhiteSpace(pathData))
            return null;
        if (_exoGuideGeometryCache.TryGetValue(pathData, out var cached))
            return cached;
        try
        {
            var g = System.Windows.Media.Geometry.Parse(pathData);
            if (g.CanFreeze)
                g.Freeze();
            _exoGuideGeometryCache[pathData] = g;
            return g;
        }
        catch
        {
            return null;
        }
    }

    private void UpdateExplorationProgressAndTracker(ShipState state)
    {
        var text = ExplorationTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;

        var portfolioKey = (state.SystemTotalBodies, state.SystemScannedBodies, state.SystemAllBodiesFound, state.UnsoldCartographyCredits, state.UnsoldExobiologyCredits, _uiLanguage);
        if (_lastExplorationPortfolioKey != portfolioKey)
        {
            _lastExplorationPortfolioKey = portfolioKey;
            var summaryParts = new List<string>();
            if (state.SystemTotalBodies is > 0)
            {
                string fssPart = state.SystemAllBodiesFound
                    ? string.Format(culture, text["fssProgressComplete"], state.SystemTotalBodies.Value)
                    : string.Format(culture, text["fssProgress"], state.SystemScannedBodies, state.SystemTotalBodies.Value);
                summaryParts.Add(fssPart);
            }
            if (state.UnsoldCartographyCredits > 0 || state.UnsoldExobiologyCredits > 0)
            {
                summaryParts.Add(string.Format(
                    culture,
                    text["unsoldPortfolio"],
                    state.UnsoldCartographyCredits,
                    state.UnsoldExobiologyCredits));
            }

            ViewNavigation.TxtExplorationPortfolio.Text = string.Join("  ·  ", summaryParts);
            ViewNavigation.TxtExplorationPortfolio.Visibility = summaryParts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        if (state.ExobiologyTracker is { SamplesCollected: > 0 and < 3 } exo)
        {
            System.Windows.Media.Color? accentColor = (TryFindResource("HudAccentBrush") as System.Windows.Media.SolidColorBrush)?.Color;
            if (_lastExoTrackerActive == true &&
                ReferenceEquals(_lastExoTrackerRef, exo) &&
                string.Equals(_lastExoTrackerLang, _uiLanguage, StringComparison.Ordinal) &&
                _lastExoRadarAccentColor == accentColor)
            {
                return;
            }
            _lastExoTrackerActive = true;
            _lastExoTrackerRef = exo;
            _lastExoTrackerLang = _uiLanguage;
            _lastExoRadarAccentColor = accentColor;

            double rawPct = exo.RequiredDistanceMeters > 0
                ? (exo.CurrentDistanceMeters / exo.RequiredDistanceMeters) * 100.0
                : 0;
            double pct = double.IsFinite(rawPct) ? Math.Clamp(rawPct, 0, 100) : 0;
            ViewNavigation.TxtExobiologyTrackerTitle.Text = string.Format(
                culture,
                text["exoTrackerTitle"],
                string.IsNullOrWhiteSpace(exo.Species) ? text["organicSpeciesFallback"] : exo.Species,
                exo.SamplesCollected);
            ViewNavigation.TxtExobiologyTrackerDistance.Text = exo.CanSampleNext
                ? string.Format(culture, text["exoTrackerReady"], exo.CurrentDistanceMeters, exo.RequiredDistanceMeters)
                : string.Format(culture, text["exoTrackerDistance"], exo.CurrentDistanceMeters, exo.RequiredDistanceMeters);
            ViewNavigation.BarExobiologyDistance.Value = pct;
            ViewNavigation.ExoRadarControl?.UpdateRadar(exo);
            var guideKey = (Species: exo.Species ?? "", Genus: exo.Genus ?? "", Language: _uiLanguage);
            if (_lastExoGuideKey != guideKey)
            {
                _lastExoGuideKey = guideKey;
                var flGuide = FlightTranslations.ForLanguage(_uiLanguage);
                var guide = ExobiologyVisualGuideCatalog.Resolve(
                    !string.IsNullOrWhiteSpace(exo.Species) ? exo.Species : exo.Genus);
                if (guide is not null && ViewNavigation.ExoGuidePanel is not null)
                {
                    ViewNavigation.ExoGuideSvgPath.Data = GetCachedExoGuideGeometry(guide.SvgPathData);
                    ViewNavigation.TxtExoGuideTerrain.Text = $"{guide.DisplayName} · {flGuide[guide.TerrainKey]}";
                    ViewNavigation.TxtExoGuideTip.Text = flGuide[guide.SearchTipKey];
                    ViewNavigation.ExoGuidePanel.Visibility = Visibility.Visible;
                }
                else if (ViewNavigation.ExoGuidePanel is not null)
                {
                    ViewNavigation.ExoGuidePanel.Visibility = Visibility.Collapsed;
                }
            }
            ViewNavigation.ExobiologyTrackerCard.Visibility = Visibility.Visible;
        }
        else
        {
            if (_lastExoTrackerActive == false)
                return;
            _lastExoTrackerActive = false;
            _lastExoTrackerRef = null;
            _lastExoTrackerLang = null;
            _lastExoRadarAccentColor = null;
            _lastExoGuideKey = null;
            ViewNavigation.ExoRadarControl?.UpdateRadar(null);
            if (ViewNavigation.ExoGuidePanel is not null)
                ViewNavigation.ExoGuidePanel.Visibility = Visibility.Collapsed;
            ViewNavigation.ExobiologyTrackerCard.Visibility = Visibility.Collapsed;
        }
    }

    private (bool HasTel, int Count, string Lang)? _lastMaterialsStatusKey;

    private void UpdateMaterialsStatus(ShipState state)
    {
        var key = (state.HasMaterialsTelemetry, state.MaterialsInventory.Count, _uiLanguage);
        if (_lastMaterialsStatusKey == key)
            return;
        _lastMaterialsStatusKey = key;
        var text = MaterialTranslations.ForLanguage(_uiLanguage);
        ViewInventory.TxtMaterialsStatus.Text = !state.HasMaterialsTelemetry
            ? text["waiting"]
            : state.MaterialsInventory.Count == 0
                ? text["empty"]
                : string.Format(UiCulture, text["inventory"], state.MaterialsInventory.Count);
    }

    private void ApplyDeckLabels()
    {
        var text = DeckTranslations.ForLanguage(_uiLanguage);
        ApplyTextTree(ViewControls, text);
        string[] trainerCtxKeys = { "bindsCtxAll", "bindsCtxFlight", "bindsCtxCombat", "bindsCtxSrv", "bindsCtxOnFoot", "bindsCtxFss", "bindsCtxCamera" };
        if (CmbBindsTrainerContext is not null)
        {
            for (int i = 0; i < trainerCtxKeys.Length && i < CmbBindsTrainerContext.Items.Count; i++)
                ((System.Windows.Controls.ComboBoxItem)CmbBindsTrainerContext.Items[i]).Content = text[trainerCtxKeys[i]];
        }
        string[] trainerDevKeys = { "bindsDevAll", "bindsDevHotas", "bindsDevKeyboard", "bindsDevMouse", "bindsDevGamepad" };
        if (CmbBindsTrainerDevice is not null)
        {
            for (int i = 0; i < trainerDevKeys.Length && i < CmbBindsTrainerDevice.Items.Count; i++)
                ((System.Windows.Controls.ComboBoxItem)CmbBindsTrainerDevice.Items[i]).Content = text[trainerDevKeys[i]];
        }
        System.Windows.Automation.AutomationProperties.SetName(TxtSearchBinds, text["search"]);
        FilterBindingsDeck();
    }

    private void UpdateBindingsProfileInfo()
    {
        if (_settingsView is not { } sv)
            return;
        if (_displayedBindsFile is not null &&
            !string.Equals(sv.TxtConfigSelectedBindsFile.Text, _displayedBindsFile, StringComparison.Ordinal))
            return;

        _displayedBindsFile = _bindingsService.UsingDefaultBindings
            ? DeckTranslations.ForLanguage(_uiLanguage)["defaultFile"]
            : _bindingsService.ActiveBindsFilePath;
        sv.TxtConfigSelectedBindsFile.Text = _displayedBindsFile;
    }

    internal void CmbUiLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || _configService is null || _settingsView is not { } sv || sv.CmbUiLanguage.SelectedValue is not string language ||
            string.Equals(language, _uiLanguage, StringComparison.Ordinal))
            return;

        try
        {
            _configService.SetInterfaceLanguage(language);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
        {
            bool prevSuppress = _suppressEvents;
            _suppressEvents = true;
            try { sv.CmbUiLanguage.SelectedValue = _uiLanguage; }
            finally { _suppressEvents = prevSuppress; }
            SetStatusBarMessage($"⚠ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["languageSaveError"], AppDiagnosticsLogger.SanitizeText(ex.Message))}");
            return;
        }

        _uiLanguage = language;
        if (_shipIntegrity is not null) _shipIntegrity.UiLanguage = language;
        if (_piperTts is not null) _piperTts.UiLanguage = language;
        _flightChecklist?.RefreshForLanguage();
        _antiXenoTactical?.RefreshForLanguage();
        _powerplayTactical?.RefreshForLanguage();
        _canopyBreach?.RefreshForLanguage();
        _groundCz?.RefreshForLanguage();
        _rebuyAudit?.RefreshForLanguage();
        _smugglingAndRareGoods?.RefreshForLanguage();
        _outfittingComparator?.RefreshForLanguage();
        _galnetPlayer?.RefreshForLanguage();
        _routeFeeder?.RefreshConfig();
        ApplyAllLocalizedLabels();
    }

    private void ApplyAllLocalizedLabels()
    {
        ApplyNavigationLabels();
        ApplyDashboardLabels();
        RefreshHeaderOptions();
        ApplyTableHeaders();
        ApplyMaterialLabels();
        ApplyFlightLabels();
        ApplySettingsLabels();
        RefreshWebServerUi();
        RefreshSoundDirectories();
        ApplyOperationsLabels();
        var sanitized = GetDesktopSanitizedState();
        var privacy = GetDesktopPrivacyFlags();
        UpdateJournalUi(sanitized);
        ApplyDeckLabels();
        _cockpitCardsKey = null;
        UpdateFlightUi(sanitized);
        UpdateCarrierUi(sanitized);
        UpdateAvionicsVisuals(sanitized);
        UpdateSurfaceNavigationUi(sanitized);
        UpdatePowerplayTacticalUi(_powerplayTactical.GetSnapshot(privacy.HideLocation));
        UpdateWingSyncUi(_wingSync.GetSnapshot(privacy.HideLocation, privacy.HideTargetsAndCmdr));
        UpdateAutonomyAndRebuyUi(_shipAutonomy.Current, _rebuyAudit.GetSnapshot(privacy.HideCredits));
        UpdateGroundCzUi(_groundCz.GetSnapshot(privacy.HideLocation, privacy.HideCredits));
        UpdateEmergencyRescueAndCanopyUi(sanitized, _canopyBreach.GetSnapshot(privacy.HideLocation));
        ApplyCarrierAnalyticsToUi();
        ApplyAntiXenoToUi();
        ApplySmugglingToUi();
        ApplyRareGoodsToUi();
        UpdateAsteroidRespawnsUi();
        UpdateSlfCrewUi();
        UpdateCombatPostMortemUi();
        UpdateCqcTrackerUi();
        UpdateOutfittingComparatorUi(_outfittingComparator.GetSnapshot(privacy.HideLocation));
        RefreshSessionLedgerUi();
        RefreshCockpitRadioUi(_cockpitRadio.GetStatus());
        UpdateAiAudioVisualizer(_alertSpeechService.IsSpeaking);
        if (ViewConfigHost.Visibility == Visibility.Visible && _settingsView is { } sv)
        {
            BuildSectionNavigation(7, preserveSelection: true);
            BuildAlertSettingsGrid();
            ApplyDesktopFontScale(_desktopFontScale, sv.AlertSettingsGrid);
        }
        UpdateDashboardUi(sanitized);
        RefreshAlertsUi();
        if (_overlayWindow is not null && _overlayWindow.IsVisible)
            _overlayWindow.UpdateTelemetry(sanitized, _uiLanguage, GetDesktopPrivacyFlags().HideCredits);
    }

}

