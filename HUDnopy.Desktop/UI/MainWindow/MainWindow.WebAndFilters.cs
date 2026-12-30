// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/MainWindow/MainWindow.WebAndFilters.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Folder/binds browsing, WebServer settings UI, and market/profile/material filters.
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
using HUDnopy.UI.Controls;
using HUDnopy.Localization;

namespace HUDnopy;

/// <summary>
/// Folder/binds browsing, WebServer settings UI, and market/profile/material filters.
/// </summary>
public partial class MainWindow
{
    internal void BtnBrowseJournalFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        string? selected = BrowseForFolder(sv.TxtConfigJournalPath.Text, "browseJournal");
        if (selected is not null && ApplySelectedPaths(selected, _configService.Current.BindingsFolderPath,
            _configService.Current.SelectedBindsFile, reloadBindings: false))
            sv.TxtConfigJournalPath.Text = selected;
    }

    internal void BtnBrowseBindingsFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        string? selected = BrowseForFolder(sv.TxtConfigBindingsPath.Text, "browseBindings");
        if (selected is null)
            return;
        string profile = string.Equals(selected, _configService.Current.BindingsFolderPath, StringComparison.OrdinalIgnoreCase)
            ? _configService.Current.SelectedBindsFile : "";
        if (ApplySelectedPaths(_configService.Current.JournalFolderPath, selected, profile, reloadBindings: true))
        {
            _displayedBindsFile = null;
            sv.TxtConfigBindingsPath.Text = selected;
        }
    }

    private string? BrowseForFolder(string currentPath, string descriptionKey)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = SettingsTranslations.ForLanguage(_uiLanguage)[descriptionKey],
            InitialDirectory = Directory.Exists(currentPath)
                ? currentPath
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
    }

    internal void BtnBrowseBindsProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        string selectedFile = sv.TxtConfigSelectedBindsFile.Text.Trim();
        string bindsFolder = sv.TxtConfigBindingsPath.Text.Trim();
        string initialDirectory = File.Exists(selectedFile)
            ? Path.GetDirectoryName(selectedFile)!
            : Directory.Exists(bindsFolder) ? bindsFolder : "";

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = SettingsTranslations.ForLanguage(_uiLanguage)["browseProfile"],
            Filter = "Elite Dangerous bindings (*.binds)|*.binds|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
            InitialDirectory = initialDirectory,
            FileName = File.Exists(selectedFile) ? selectedFile : ""
        };
        if (dialog.ShowDialog(this) != true)
            return;

        string? selectedDirectory = Path.GetDirectoryName(dialog.FileName);
        if (string.IsNullOrEmpty(selectedDirectory))
            return;
        if (ApplySelectedPaths(_configService.Current.JournalFolderPath, selectedDirectory, dialog.FileName, reloadBindings: false))
        {
            sv.TxtConfigSelectedBindsFile.Text = dialog.FileName;
            sv.TxtConfigBindingsPath.Text = selectedDirectory;
            _displayedBindsFile = null;
            _bindingsService.ReloadBindings();
        }
    }

    private bool ApplySelectedPaths(string journalFolder, string bindingsFolder, string profile, bool reloadBindings)
    {
        try
        {
            _configService.SetGamePaths(journalFolder, bindingsFolder, profile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
        {
            AppDiagnosticsLogger.Warn("Paths", $"Failed to save game paths: {ex.Message}");
            SetStatusBarMessage($"⚠ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["pathsSaveError"], AppDiagnosticsLogger.SanitizeText(ex.Message))}");
            return false;
        }
        if (reloadBindings)
            _bindingsService.ReloadBindings();
        _bindsLauncher?.RefreshConfig();
        SetStatusBarMessage($"✓ {SettingsTranslations.ForLanguage(_uiLanguage)["pathsSaved"]}");
        return true;
    }

    internal void BtnOpenWeb_Click(object sender, RoutedEventArgs e) =>
        RunUi("Open Web HUD Browser", () =>
        {
            CloseQuickToolsPopup();
            if (!_webServer.IsRunning)
            {
                var text = SettingsTranslations.ForLanguage(_uiLanguage);
                SetStatusBarMessage($"⚠ {text["webDisabled"]}: {text["webDisabledMessage"]}");
                return;
            }

            string url = $"https://localhost:{_webServer.CurrentPort}";
            using var _ = Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        });

    internal void BtnCopyWebUrl_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        string url = sv.LstWebUrls.SelectedItem as string ?? $"https://localhost:{_webServer.CurrentPort}";
        if (!string.IsNullOrEmpty(url))
        {
            if (TrySetClipboardText(url))
                SetStatusBarMessage($"✓ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["urlCopied"], url)}", mirrorToWeb: false);
            else
                SetStatusBarMessage($"⚠ {DetailPopupTranslations.ForLanguage(_uiLanguage)["detailCopyFailed"]}", mirrorToWeb: false);
        }
    }

    internal void LstWebUrls_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        BtnCopyWebUrl_Click(sender, e);
    }

    internal void BtnCopyWebSessionCode_Click(object sender, RoutedEventArgs e)
    {
        if (_webServer.SessionCode is not string code)
            return;
        if (TrySetClipboardText(code))
            SetStatusBarMessage($"✓ {SettingsTranslations.ForLanguage(_uiLanguage)["sessionCodeCopied"]}");
        else
            SetStatusBarMessage($"⚠ {DetailPopupTranslations.ForLanguage(_uiLanguage)["detailCopyFailed"]}");
    }

    internal void TxtConfigPort_TextChanged(object sender, TextChangedEventArgs e) =>
        UpdatePendingPortIndicator();

    private int _webClientOpsInFlight;

    internal async void BtnRegenerateWebCode_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Regenerate Web Session Code", async () =>
        {
            if (Interlocked.CompareExchange(ref _webClientOpsInFlight, 1, 0) != 0)
                return;
            var btn = sender as System.Windows.Controls.Button;
            if (btn is not null) btn.IsEnabled = false;
            try
            {
                string? newCode = await _webServer.RegenerateSessionCodeAsync();
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                if (!string.IsNullOrEmpty(newCode))
                {
                    RefreshWebServerUi();
                    string shownCode = GetDesktopPrivacyFlags().Active ? StreamerPrivacyService.RedactedTag : newCode;
                    SetStatusBarMessage($"✓ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["webCodeRegenerated"], shownCode)}", mirrorToWeb: false);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _webClientOpsInFlight, 0);
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && btn is not null)
                    btn.IsEnabled = true;
            }
        });

    internal async void BtnDisconnectWebClients_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Disconnect Web Clients", async () =>
        {
            if (Interlocked.CompareExchange(ref _webClientOpsInFlight, 1, 0) != 0)
                return;
            var btn = sender as System.Windows.Controls.Button;
            if (btn is not null) btn.IsEnabled = false;
            try
            {
                int closed = await _webServer.DisconnectAllClientsAsync();
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                RefreshWebServerUi();
                SetStatusBarMessage($"✓ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["webDisconnectedCount"], closed)}");
            }
            finally
            {
                Interlocked.Exchange(ref _webClientOpsInFlight, 0);
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && btn is not null)
                    btn.IsEnabled = true;
            }
        });

    private async void BtnDisconnectSingleWebClient_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Disconnect Web Client", async () =>
        {
            if (sender is not System.Windows.Controls.Button { Tag: Guid clientId } btn)
                return;
            if (Interlocked.CompareExchange(ref _webClientOpsInFlight, 1, 0) != 0)
                return;
            btn.IsEnabled = false;
            try
            {
                if (await _webServer.DisconnectClientAsync(clientId))
                {
                    if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                        return;
                    RefreshWebServerUi();
                    SetStatusBarMessage($"✓ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["webDisconnectedCount"], 1)}");
                }
            }
            finally
            {
                Interlocked.Exchange(ref _webClientOpsInFlight, 0);
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                    btn.IsEnabled = true;
            }
        });

    private async void BtnBlockWebIp_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Block Web Client IP", async () =>
        {
            if (sender is not System.Windows.Controls.Button { Tag: string ip } btn)
                return;
            if (Interlocked.CompareExchange(ref _webClientOpsInFlight, 1, 0) != 0)
                return;
            btn.IsEnabled = false;
            try
            {
                if (await _webServer.BlockIpAsync(ip))
                {
                    if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                        return;
                    RefreshWebServerUi();
                    SetStatusBarMessage($"✓ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["webIpBlockedMsg"], ip)}");
                }
            }
            finally
            {
                Interlocked.Exchange(ref _webClientOpsInFlight, 0);
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                    btn.IsEnabled = true;
            }
        });

    private void BtnUnblockWebIp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string ip })
            return;
        if (_webServer.UnblockIp(ip))
        {
            RefreshWebServerUi();
            SetStatusBarMessage($"✓ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["webIpUnblockedMsg"], ip)}");
        }
    }

    internal void BtnUnblockAllWebIps_Click(object sender, RoutedEventArgs e)
    {
        int count = _webServer.UnblockAllIps();
        if (count > 0)
        {
            RefreshWebServerUi();
            SetStatusBarMessage($"✓ {SettingsTranslations.ForLanguage(_uiLanguage)["webUnblockAll"]} ({count})");
        }
    }

    internal void BtnExportWebCertificate_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = "HUDnopy-WebHUD.cer",
            DefaultExt = ".cer",
            Filter = "X.509 Certificate (*.cer)|*.cer|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) != true)
            return;

        if (_webServer.TryExportCertificateCer(dialog.FileName, out string result))
            SetStatusBarMessage($"✓ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["webCertExported"], result)}");
        else
            SetStatusBarMessage($"⚠ {result}");
    }

    internal async void BtnRestartWebServer_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Web Server Restart", () => ApplyWebSettingsAsync(useEditedPort: true));

    private async Task ApplyWebSettingsAsync(bool useEditedPort, bool callerOwnsGate = false)
    {
        if (_settingsView is not { } sv) return;
        if (!callerOwnsGate && _applyingWebSettings)
            return;
        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        int port = _configService.Current.WebServerPort;
        if (useEditedPort && (!int.TryParse(sv.TxtConfigPort.Text.Trim(), out port) || port < 1024 || port > 65535))
        {
            AppDiagnosticsLogger.Warn("WebHUD", $"Invalid port entered in Settings: '{sv.TxtConfigPort.Text.Trim()}'.");
            SetStatusBarMessage($"⚠ {text["invalidPort"]}: {text["invalidPortMessage"]}");
            return;
        }
        string? mode = sv.CmbWebAccessMode.SelectedValue as string;
        string vpnInterfaceId = sv.CmbWebVpnInterface.SelectedValue as string ?? "";
        if (mode is not ("local" or "open" or "code" or "vpn"))
        {
            SetStatusBarMessage($"⚠ {string.Format(text["webSaveError"], text["webMode"])}");
            return;
        }

        if (!callerOwnsGate)
        {
            _applyingWebSettings = true;
            SetWebSettingsControlsEnabled(sv, enabled: false);
        }
        try
        {
            if (mode == "vpn" && vpnInterfaceId.Length == 0)
            {
                await _webServer.StopAsync();
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                RefreshWebServerUi();
                SetStatusBarMessage($"⚠ {text["vpnRequired"]}");
                return;
            }
            try
            {
                _configService.SetWebSettings(port, mode, vpnInterfaceId);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
            {
                bool prevSuppress = _suppressEvents;
                _suppressEvents = true;
                try { sv.CmbWebAccessMode.SelectedValue = _configService.Current.WebAccessMode; }
                finally { _suppressEvents = prevSuppress; }
                AppDiagnosticsLogger.Warn("WebHUD", $"Failed to save web settings: {ex.Message}");
                SetStatusBarMessage($"⚠ {string.Format(text["webSaveError"], AppDiagnosticsLogger.SanitizeText(ex.Message))}");
                return;
            }
            if (_configService.Current.AutoStartWebServer)
                await _webServer.RestartAsync();
            if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                return;
            RefreshWebServerUi();
            SetStatusBarMessage(_configService.Current.AutoStartWebServer && !_webServer.IsRunning
                ? $"⚠ {string.Format(text["webError"], _webServer.StatusMessage)}"
                : $"✓ {string.Format(text[_webServer.IsRunning ? "webRestarted" : "portSaved"], port)}");
        }
        finally
        {
            if (!callerOwnsGate)
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                    SetWebSettingsControlsEnabled(sv, enabled: true);
                _applyingWebSettings = false;
            }
        }
    }

    private static void SetWebSettingsControlsEnabled(HUDnopy.UI.Views.SettingsView sv, bool enabled)
    {
        if (sv.CmbWebAccessMode is not null) sv.CmbWebAccessMode.IsEnabled = enabled;
        if (sv.CmbWebVpnInterface is not null) sv.CmbWebVpnInterface.IsEnabled = enabled;
        if (sv.BtnRefreshVpnInterfaces is not null) sv.BtnRefreshVpnInterfaces.IsEnabled = enabled;
        if (sv.BtnRestartWebServer is not null) sv.BtnRestartWebServer.IsEnabled = enabled;
        if (sv.ChkEnableWebServer is not null) sv.ChkEnableWebServer.IsEnabled = enabled;
    }


    private sealed record FilterOption(string Key, string Label)
    {
        public override string ToString() => Label;
    }

    private static string CategoryKey(string? category) => string.IsNullOrWhiteSpace(category) ? "\u0001" : category;
    private static string MarketCategoryKey(MarketCommodityItem item) =>
        CategoryKey(string.IsNullOrWhiteSpace(item.Category) ? item.DisplayCategory : item.Category);

    private void UpdateFilterCategories(System.Windows.Controls.ComboBox selector, IEnumerable<FilterOption> categories)
    {
        string selected = selector.SelectedValue as string ?? "";
        var oldOption = selector.SelectedItem as FilterOption;
        var options = categories.GroupBy(option => option.Key, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(option => option.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (selected.Length > 0 && options.All(option => option.Key != selected) && oldOption is not null)
            options.Add(oldOption);
        options.Insert(0, new FilterOption("", MaterialTranslations.ForLanguage(_uiLanguage)["allCategories"]));
        if (selector.ItemsSource is IEnumerable<FilterOption> current && current.SequenceEqual(options))
            return;
        _updatingTableFilters = true;
        try
        {
            selector.ItemsSource = options;
            selector.SelectedValue = selected;
        }
        finally { _updatingTableFilters = false; }
    }

    private void UpdateMarketUi(ShipState state)
    {
        ViewInventory.GridMarket.ItemsSource = state.Market.Items;
        UpdateFilterCategories(ViewInventory.CmbMarketCategory, state.Market.Items.Select(item =>
            new FilterOption(MarketCategoryKey(item), string.IsNullOrWhiteSpace(item.DisplayCategory) ? "—" : item.DisplayCategory)));
        ApplyMarketFilter();

        if (ViewInventory.TxtMarketColonisationSummary is not null)
        {
            var needed = state.Market.Items
                .Where(static item => item.ColonisationNeeded > 0 && item.Stock > 0)
                .OrderByDescending(static item => item.ColonisationNeeded)
                .Take(6)
                .ToList();
            if (needed.Count > 0)
            {
                var ops = OperationsTranslations.ForLanguage(_uiLanguage);
                var culture = UiCulture;
                string itemsText = string.Join(" · ", needed.Select(i => $"{i.DisplayName}: {i.ColonisationNeeded.ToString("N0", culture)} t"));
                ViewInventory.TxtMarketColonisationSummary.Text = string.Format(culture, ops["marketColonisationMatch"], needed.Count, itemsText);
                ViewInventory.TxtMarketColonisationSummary.Visibility = Visibility.Visible;
            }
            else
            {
                ViewInventory.TxtMarketColonisationSummary.Visibility = Visibility.Collapsed;
            }
        }
    }

    internal void TableFilter_Changed(object sender, EventArgs e)
    {
        if (!_materialFilterControlsReady || _updatingTableFilters)
            return;

        if (ReferenceEquals(sender, ViewActivity.TxtProfileSearch))
            DebounceSearch(ApplyProfileFilter);
        else if (ReferenceEquals(sender, ViewActivity.CmbProfileCategory))
            ApplyProfileFilter();
        else if (ReferenceEquals(sender, ViewInventory.TxtMarketSearch))
            DebounceSearch(ApplyMarketFilter);
        else if (ReferenceEquals(sender, ViewInventory.CmbMarketCategory) ||
                 ReferenceEquals(sender, ViewInventory.ChkMarketColonisationOnly))
            ApplyMarketFilter();
        else
            ApplyTableFilters();
    }

    private void ApplyTableFilters()
    {
        ApplyMarketFilter();
        ApplyProfileFilter();
    }

    private void ApplyMarketFilter()
    {
        if (!_materialFilterControlsReady || _updatingTableFilters)
            return;
        if (ViewInventory.GridMarket.ItemsSource is not IEnumerable<MarketCommodityItem> market)
            return;

        static bool Contains(string? value, string search) =>
            (value ?? "").IndexOf(search, StringComparison.CurrentCultureIgnoreCase) >= 0;
        string format = OperationsTranslations.ForLanguage(_uiLanguage)["filterCount"];
        string search = ViewInventory.TxtMarketSearch.Text.Trim();
        string category = ViewInventory.CmbMarketCategory.SelectedValue as string ?? "";
        bool colonisationOnly = ViewInventory.ChkMarketColonisationOnly?.IsChecked == true;
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(ViewInventory.GridMarket.ItemsSource);
        view.Filter = item => item is MarketCommodityItem commodity &&
            (search.Length == 0 || Contains(commodity.DisplayName, search) || Contains(commodity.Name, search)) &&
            (category.Length == 0 || MarketCategoryKey(commodity) == category) &&
            (!colonisationOnly || commodity.ColonisationNeeded > 0);
        ViewInventory.TxtMarketFilterStatus.Text = string.Format(UiCulture, format, ViewInventory.GridMarket.Items.Count, market.Count());
        RefreshInventoryDeckBadges();
    }

    private void ApplyProfileFilter()
    {
        if (!_materialFilterControlsReady || _updatingTableFilters)
            return;
        if (ViewActivity.GridCommanderProfile.ItemsSource is not IEnumerable<ProfileValueView> profile)
            return;

        static bool Contains(string? value, string search) =>
            (value ?? "").IndexOf(search, StringComparison.CurrentCultureIgnoreCase) >= 0;
        string format = OperationsTranslations.ForLanguage(_uiLanguage)["filterCount"];
        string search = ViewActivity.TxtProfileSearch.Text.Trim();
        string category = ViewActivity.CmbProfileCategory.SelectedValue as string ?? "";
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(ViewActivity.GridCommanderProfile.ItemsSource);
        view.Filter = item => item is ProfileValueView row &&
            (search.Length == 0 || Contains(row.Category, search) || Contains(row.Name, search) ||
             Contains(row.Value, search) || Contains(row.Item.Name, search)) &&
            (category.Length == 0 || CategoryKey(row.CategoryId) == category);
        ViewActivity.TxtProfileFilterStatus.Text = string.Format(UiCulture, format, ViewActivity.GridCommanderProfile.Items.Count, profile.Count());
        RefreshOperationsAndActivityDeckBadges();
    }

    private void ApplyMaterialFilters()
    {
        if (!_materialFilterControlsReady)
            return;
        if (ViewInventory.GridMaterials.ItemsSource is null)
        {
            ViewInventory.TxtMaterialFilterStatus.Text = "";
            return;
        }

        string search = ViewInventory.TxtMaterialSearch.Text.Trim();
        int categoryIndex = ViewInventory.CmbMaterialCategory.SelectedIndex;
        string? selectedCategoryTag = categoryIndex > 0 && categoryIndex < ViewInventory.CmbMaterialCategory.Items.Count
            ? (ViewInventory.CmbMaterialCategory.Items[categoryIndex] as System.Windows.Controls.ComboBoxItem)?.Tag?.ToString()
            : null;
        int rarityIndex = ViewInventory.CmbMaterialRarity.SelectedIndex;
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(ViewInventory.GridMaterials.ItemsSource);
        view.Filter = item =>
        {
            if (item is not MaterialItem material)
                return false;

            if (search.Length > 0 &&
                material.DisplayName.IndexOf(search, StringComparison.CurrentCultureIgnoreCase) < 0 &&
                material.Name.IndexOf(search, StringComparison.CurrentCultureIgnoreCase) < 0)
                return false;

            if (!string.IsNullOrEmpty(selectedCategoryTag) &&
                !string.Equals(material.Category, selectedCategoryTag, StringComparison.Ordinal))
                return false;

            if (rarityIndex is >= 1 and <= 5 && material.Grade != rarityIndex)
                return false;
            if (rarityIndex == 6 && material.Grade.HasValue)
                return false;

            return true;
        };
        int totalMaterials = (ViewInventory.GridMaterials.ItemsSource as ICollection<MaterialItem>)?.Count
            ?? _fileWatcher.State.MaterialsInventory.Count;
        ViewInventory.TxtMaterialFilterStatus.Text = string.Format(UiCulture,
            MaterialTranslations.ForLanguage(_uiLanguage)["filtered"], ViewInventory.GridMaterials.Items.Count, totalMaterials);
        RefreshInventoryDeckBadges();
    }

    private sealed record AlertPreferenceTag(string AlertId, string Channel);
    private sealed record AlertSoundPreviewTag(
        string AlertId,
        System.Windows.Controls.ComboBox ProfileSelector);
    private sealed record SpeechVoiceOption(string VoiceName, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    private sealed record ThemePresetOption(HudThemePreset Preset, string Name)
    {
        public override string ToString() => Name;
    }

    private static void SizeComboBoxToLongestItem(System.Windows.Controls.ComboBox comboBox, IEnumerable<string> labels)
    {
        double longestTextWidth = labels
            .Select(label =>
            {
                var measure = new TextBlock
                {
                    Text = label,
                    FontFamily = comboBox.FontFamily,
                    FontSize = comboBox.FontSize,
                    FontStretch = comboBox.FontStretch,
                    FontStyle = comboBox.FontStyle,
                    FontWeight = comboBox.FontWeight,
                    Language = comboBox.Language
                };
                measure.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
                return measure.DesiredSize.Width;
            })
            .DefaultIfEmpty(0)
            .Max();

        comboBox.Width = Math.Max(comboBox.MinWidth, Math.Ceiling(longestTextWidth + 40));
    }

    private void UpdateThemePresetOptions()
    {
        if (_settingsView is not { } sv) return;
        string selectedAccent = _configService.Current.ThemeAccentHex;
        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        var options = ConfigService.Presets.Select(preset =>
            new ThemePresetOption(preset, text["theme." + preset.AccentHex])).ToList();
        bool previousSuppression = _suppressEvents;
        _suppressEvents = true;
        try
        {
            sv.CmbThemePresets.ItemsSource = options;
            sv.CmbThemePresets.SelectedItem = options.FirstOrDefault(option =>
                string.Equals(option.Preset.AccentHex, selectedAccent, StringComparison.OrdinalIgnoreCase));
            SizeComboBoxToLongestItem(sv.CmbThemePresets, options.Select(option => option.Name));
        }
        finally
        {
            _suppressEvents = previousSuppression;
        }
    }

}
