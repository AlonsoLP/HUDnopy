// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/MainWindow/MainWindow.DiagnosticsAndAbout.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Theme presets, fullscreen/hotkeys, unhandled events, diagnostics, support bundles, and About view.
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
/// Theme presets, fullscreen/hotkeys, unhandled events, diagnostics, support bundles, and About view.
/// </summary>
public partial class MainWindow
{
    internal void CmbThemePresets_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents) return;
        if (sv.CmbThemePresets.SelectedItem is ThemePresetOption option)
        {
            var preset = option.Preset;
            lock (ConfigService.StateSyncRoot)
            {
                _configService.Current.ThemeName = preset.Name;
                _configService.Current.ThemeAccentHex = preset.AccentHex;
                _configService.Current.ThemeSecondaryHex = preset.SecondaryHex;
            }
            bool prevSuppress = _suppressEvents;
            _suppressEvents = true;
            try
            {
                sv.TxtCustomAccentHex.Text = preset.AccentHex;
                sv.TxtCustomSecondaryHex.Text = preset.SecondaryHex;
            }
            finally
            {
                _suppressEvents = prevSuppress;
            }
            TrySaveConfig("Theme Preset");
            _fileWatcher.RefreshState();
            RenderCockpitSystemCards(GetDesktopSanitizedState());
        }
    }

    internal void BtnPickCustomColor_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        int[] customColors = ConfigService.Presets
            .Select(preset =>
            {
                var mediaColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(preset.AccentHex);
                return mediaColor.R | (mediaColor.G << 8) | (mediaColor.B << 16);
            })
            .ToArray();

        string currentHex = sv.TxtCustomAccentHex.Text.Trim();
        if (!currentHex.StartsWith('#'))
            currentHex = "#" + currentHex;

        System.Windows.Media.Color initialMediaColor;
        try
        {
            initialMediaColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(currentHex);
        }
        catch
        {
            string fallbackHex = ConfigService.NormalizeHex6(_configService.Current.ThemeAccentHex) ?? "#FF7100";
            try
            {
                initialMediaColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(fallbackHex);
            }
            catch
            {
                initialMediaColor = System.Windows.Media.Color.FromRgb(255, 113, 0);
            }
        }

        if (!NativeColorDialog.TryPickColor(this, initialMediaColor, customColors, out var chosenColor))
            return;

        string selectedHex = $"#{chosenColor.R:X2}{chosenColor.G:X2}{chosenColor.B:X2}";
        bool prevSuppress = _suppressEvents;
        _suppressEvents = true;
        try { sv.TxtCustomAccentHex.Text = selectedHex; }
        finally { _suppressEvents = prevSuppress; }
        ApplyCustomAccentHex(selectedHex, sv.TxtCustomSecondaryHex.Text);
    }

    internal void BtnPickSecondaryColor_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        string currentHex = sv.TxtCustomSecondaryHex.Text.Trim();
        if (!currentHex.StartsWith('#'))
            currentHex = "#" + currentHex;
        System.Windows.Media.Color initialMediaColor = System.Windows.Media.Color.FromRgb(255, 179, 0);
        try
        {
            initialMediaColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(currentHex);
        }
        catch
        {
        }
        if (!NativeColorDialog.TryPickColor(this, initialMediaColor, null, out var chosenColor))
            return;

        string selectedHex = $"#{chosenColor.R:X2}{chosenColor.G:X2}{chosenColor.B:X2}";
        bool prevSuppress = _suppressEvents;
        _suppressEvents = true;
        try { sv.TxtCustomSecondaryHex.Text = selectedHex; }
        finally { _suppressEvents = prevSuppress; }
        string accentHex = ConfigService.NormalizeHex6(sv.TxtCustomAccentHex.Text) is { } validAccent
            ? validAccent
            : _configService.Current.ThemeAccentHex;
        ApplyCustomAccentHex(accentHex, selectedHex);
    }

    internal void BtnImportGameHudTheme_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        bool ok = GameHudThemeImportService.TryImportGameTheme(out string primary, out string secondary, out string sourceLabel);
        var st = SettingsTranslations.ForLanguage(_uiLanguage);
        string message = ok
            ? string.Format(st["themeImportedStatus"], primary, secondary, sourceLabel)
            : $"⚠ {(string.IsNullOrWhiteSpace(sourceLabel) ? st["themeImportNotFound"] : sourceLabel)}";
        SetStatusBarMessage(message);
        if (!ok || string.IsNullOrWhiteSpace(primary))
            return;

        bool prevSuppress = _suppressEvents;
        _suppressEvents = true;
        try
        {
            sv.TxtCustomAccentHex.Text = primary;
            sv.TxtCustomSecondaryHex.Text = secondary;
        }
        finally
        {
            _suppressEvents = prevSuppress;
        }
        ApplyCustomAccentHex(primary, secondary);
    }

    internal void BtnApplyGameHudTheme_Click(object sender, RoutedEventArgs e)
    {
        var st = SettingsTranslations.ForLanguage(_uiLanguage);
        if (GameHudThemeImportService.IsEdhmInstalled())
        {
            var confirm = System.Windows.MessageBox.Show(
                this,
                st["applyGameHudEdhmWarning"],
                st["applyGameHudConfirmTitle"],
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes)
                return;
        }

        string accent = _configService.Current.ThemeAccentHex;
        bool ok = GameHudThemeImportService.TryApplyThemeToGameXml(accent, out string msg, out _);
        SetStatusBarMessage(ok ? $"✓ {msg} · {st["applyGameHudRestartNotice"]}" : $"⚠ {msg}");
    }

    internal void BtnRestoreGameHudTheme_Click(object sender, RoutedEventArgs e)
    {
        var st = SettingsTranslations.ForLanguage(_uiLanguage);
        bool ok = GameHudThemeImportService.TryRestoreGameXmlBackup(out string msg);
        SetStatusBarMessage(ok ? $"✓ {msg} · {st["applyGameHudRestartNotice"]}" : $"⚠ {msg}");
    }

    internal void BtnToggleSystemMap_Click(object sender, RoutedEventArgs e)
    {
        if (ViewNavigation.SystemMapControl is null || ViewNavigation.BtnToggleSystemMap is null)
            return;
        bool visible = ViewNavigation.SystemMapControl.Visibility == Visibility.Visible;
        ViewNavigation.SystemMapControl.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        string label = FlightTranslations.ForLanguage(_uiLanguage)["systemMapBtn"];
        ViewNavigation.BtnToggleSystemMap.Content = visible ? $"{label}  ▾" : $"{label}  ▴";
    }

    internal void BtnSystemMapMode_Click(object sender, RoutedEventArgs e)
    {
        if (ViewNavigation.SystemMapControl is null || ViewNavigation.BtnSystemMapMode is null)
            return;
        bool nextOrrery = !ViewNavigation.SystemMapControl.IsOrreryMode;
        ViewNavigation.SystemMapControl.SetDisplayMode(nextOrrery);
        var fl = FlightTranslations.ForLanguage(_uiLanguage);
        ViewNavigation.BtnSystemMapMode.Content = fl[nextOrrery ? "systemMapModeSchematic" : "systemMapModeOrrery"];
    }

    internal void BtnSystemMapFilter_Click(object sender, RoutedEventArgs e)
    {
        if (ViewNavigation.SystemMapControl is null || sender is not System.Windows.Controls.Button { Tag: string filterKey })
            return;
        ViewNavigation.SystemMapControl.SetFilter(filterKey);
    }

    private void OnSystemMapBodySelected(ExplorationBodyItem body)
    {
        if (ViewNavigation.GridExplorationBodies is null)
            return;
        var list = ViewNavigation.GridExplorationBodies.Items.OfType<ExplorationBodyView>().ToList();
        int idx = list.FindIndex(r =>
            ReferenceEquals(r.Body, body) ||
            (!string.IsNullOrEmpty(body.Id) && r.Body.Id == body.Id) ||
            string.Equals(r.Body.BodyName, body.BodyName, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            var match = list[idx];
            ViewNavigation.GridExplorationBodies.SelectedItem = match;
            ShowDataGridRowDetailOverlay(ViewNavigation.GridExplorationBodies, match, idx);
        }
    }

    internal void ChkEnableAutoUpdateCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || _configService is null || sv.ChkEnableAutoUpdateCheck is null)
            return;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableAutoUpdateCheck = sv.ChkEnableAutoUpdateCheck.IsChecked == true;
        TrySaveConfig("Auto Update Check");
    }

    internal async void BtnCheckUpdates_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Check Updates", () => CheckForUpdatesInBackgroundAsync(manualTrigger: true));

    private int _checkingUpdates;
    private int _downloadingUpdate;
    private UpdateCheckResult? _pendingUpdateResult;
    private HUDnopy.UI.VelopackPendingUpdate? _pendingVelopackUpdate;

    private void ApplyPendingUpdateReleaseUi(HUDnopy.UI.Views.SettingsView sv)
    {
        var vpk = _pendingVelopackUpdate;
        if (_pendingUpdateResult is { Success: true } result)
        {
            if (sv.BtnOpenLatestRelease is not null)
            {
                if ((result.UpdateAvailable || vpk is not null) && !string.IsNullOrWhiteSpace(result.ReleaseUrl))
                {
                    sv.BtnOpenLatestRelease.Tag = result.ReleaseUrl;
                    sv.BtnOpenLatestRelease.Content = $"⬇ {(vpk is not null ? vpk.TargetVersion : result.LatestVersion)}";
                    sv.BtnOpenLatestRelease.Visibility = Visibility.Visible;
                }
                else
                {
                    sv.BtnOpenLatestRelease.Visibility = Visibility.Collapsed;
                }
            }

            if (sv.BtnDownloadAndInstallUpdate is not null)
            {
                sv.BtnDownloadAndInstallUpdate.Visibility =
                    vpk is not null || (result.UpdateAvailable && !string.IsNullOrWhiteSpace(result.InstallerDownloadUrl))
                        ? Visibility.Visible
                        : Visibility.Collapsed;
            }

            if (sv.BorderUpdateReleaseNotes is not null &&
                sv.TxtUpdateReleaseHeader is not null &&
                sv.TxtUpdateNotesStatus is not null &&
                sv.TxtUpdateReleaseNotes is not null)
            {
                bool showNotes = result.UpdateAvailable || vpk is not null || !string.IsNullOrWhiteSpace(result.ReleaseNotes);
                sv.BorderUpdateReleaseNotes.Visibility = showNotes ? Visibility.Visible : Visibility.Collapsed;
                sv.TxtUpdateReleaseHeader.Text = $"{result.ReleaseName} ({result.PublishedAtUtc})";
                if (vpk is not null)
                {
                    string vpkSize = HUDnopy.UI.VelopackUpdateService.FormatUpdateSizeSummary(
                        vpk.HasDelta, vpk.DownloadSizeBytes, vpk.FullSizeBytes);
                    sv.TxtUpdateNotesStatus.Text = $"{result.Message} · {vpkSize}";
                }
                else
                {
                    sv.TxtUpdateNotesStatus.Text = string.IsNullOrWhiteSpace(result.InstallerAssetName)
                        ? result.Message
                        : $"{result.Message} · {result.InstallerAssetName} ({result.InstallerSizeBytes / (1024.0 * 1024.0):F1} MB)";
                }
                sv.TxtUpdateReleaseNotes.Text = string.IsNullOrWhiteSpace(result.ReleaseNotes)
                    ? result.Message
                    : result.ReleaseNotes;
            }
        }
        else if (vpk is not null)
        {
            if (sv.BtnOpenLatestRelease is not null)
                sv.BtnOpenLatestRelease.Visibility = Visibility.Collapsed;
            if (sv.BtnDownloadAndInstallUpdate is not null)
                sv.BtnDownloadAndInstallUpdate.Visibility = Visibility.Visible;
            if (sv.BorderUpdateReleaseNotes is not null &&
                sv.TxtUpdateReleaseHeader is not null &&
                sv.TxtUpdateNotesStatus is not null &&
                sv.TxtUpdateReleaseNotes is not null)
            {
                sv.BorderUpdateReleaseNotes.Visibility = Visibility.Visible;
                sv.TxtUpdateReleaseHeader.Text = $"v{vpk.TargetVersion}";
                string vpkSize = HUDnopy.UI.VelopackUpdateService.FormatUpdateSizeSummary(
                    vpk.HasDelta, vpk.DownloadSizeBytes, vpk.FullSizeBytes);
                sv.TxtUpdateNotesStatus.Text = string.Format(
                    UiCulture,
                    SettingsTranslations.ForLanguage(_uiLanguage)["updateAvailableSizeFmt"],
                    vpk.TargetVersion, vpkSize);
                sv.TxtUpdateReleaseNotes.Text = vpkSize;
            }
        }
        else
        {
            if (sv.BtnOpenLatestRelease is not null)
                sv.BtnOpenLatestRelease.Visibility = Visibility.Collapsed;
            if (sv.BtnDownloadAndInstallUpdate is not null)
                sv.BtnDownloadAndInstallUpdate.Visibility = Visibility.Collapsed;
            if (sv.BorderUpdateReleaseNotes is not null)
                sv.BorderUpdateReleaseNotes.Visibility = Visibility.Collapsed;
        }
    }

    public async Task CheckForUpdatesInBackgroundAsync(bool manualTrigger = false)
    {
        if (Interlocked.Exchange(ref _checkingUpdates, 1) != 0)
            return;
        if (_settingsView?.BtnCheckUpdates is { } checkBtnPre && manualTrigger)
            checkBtnPre.IsEnabled = false;
        if (manualTrigger)
            SetStatusBarMessage(SettingsTranslations.ForLanguage(_uiLanguage)["checkingUpdatesStatus"]);

        try
        {
            var result = await UpdateCheckService.CheckLatestReleaseAsync(_windowLifetimeCts.Token);
            if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                return;

            HUDnopy.UI.VelopackPendingUpdate? vpkResult = null;
            if (HUDnopy.UI.VelopackUpdateService.IsInstalled)
            {
                try
                {
                    vpkResult = await HUDnopy.UI.VelopackUpdateService.CheckForUpdatesAsync(_windowLifetimeCts.Token);
                }
                catch (OperationCanceledException) when (_isExplicitExit || _windowLifetimeCts.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception vpkEx)
                {
                    AppDiagnosticsLogger.ExternalFailure("Velopack", "Velopack feed check failed; falling back to GitHub Releases metadata", vpkEx);
                }
            }

            if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                return;

            _pendingUpdateResult = result.Success ? result : null;
            _pendingVelopackUpdate = vpkResult;
            if (_settingsView is { } sv)
                ApplyPendingUpdateReleaseUi(sv);

            if (vpkResult is not null)
            {
                string vpkSize = HUDnopy.UI.VelopackUpdateService.FormatUpdateSizeSummary(
                    vpkResult.HasDelta, vpkResult.DownloadSizeBytes, vpkResult.FullSizeBytes);
                SetStatusBarMessage($"⬆ v{vpkResult.TargetVersion} · {vpkSize}");
            }
            else if (result.UpdateAvailable && !string.IsNullOrWhiteSpace(result.ReleaseUrl))
            {
                SetStatusBarMessage($"⬆ {result.Message}");
            }
            else if (manualTrigger)
            {
                SetStatusBarMessage(result.Success ? $"✓ {result.Message}" : $"⚠ {result.Message}");
            }
        }
        catch (OperationCanceledException) when (_isExplicitExit || _windowLifetimeCts.IsCancellationRequested)
        {
        }
        finally
        {
            Interlocked.Exchange(ref _checkingUpdates, 0);
            if (!_isExplicitExit && !Dispatcher.HasShutdownStarted &&
                _settingsView?.BtnCheckUpdates is { } checkBtnPost && manualTrigger)
            {
                checkBtnPost.IsEnabled = true;
            }
        }
    }

    internal async void BtnDownloadAndInstallUpdate_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Download & Install Update", async () =>
        {
            var vpkUpdate = _pendingVelopackUpdate;
            bool useVelopack = vpkUpdate is not null && HUDnopy.UI.VelopackUpdateService.IsInstalled;
            if (!useVelopack &&
                (_pendingUpdateResult is not { UpdateAvailable: true } ||
                 string.IsNullOrWhiteSpace(_pendingUpdateResult.InstallerDownloadUrl)))
            {
                SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["statusNoInstallerAsset"]}");
                return;
            }

            if (Interlocked.Exchange(ref _downloadingUpdate, 1) != 0)
                return;

            var sv = _settingsView;
            if (sv?.BtnDownloadAndInstallUpdate is { } btn) btn.IsEnabled = false;
            if (sv?.PbUpdateDownload is { } pb)
            {
                pb.Value = 0;
                pb.Visibility = Visibility.Visible;
            }

            try
            {
                var st = SettingsTranslations.ForLanguage(_uiLanguage);
                if (useVelopack && vpkUpdate is not null)
                {
                    if (sv?.TxtUpdateNotesStatus is { } statusVpk)
                    {
                        string vpkSize = HUDnopy.UI.VelopackUpdateService.FormatUpdateSizeSummary(
                            vpkUpdate.HasDelta, vpkUpdate.DownloadSizeBytes, vpkUpdate.FullSizeBytes);
                        statusVpk.Text = string.Format(UiCulture, st["updateDownloadingVersionFmt"], vpkUpdate.TargetVersion, vpkSize);
                    }

                    var dlVpk = await HUDnopy.UI.VelopackUpdateService.DownloadUpdatesAsync(
                        vpkUpdate,
                        pct =>
                        {
                            if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                                return;
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && sv?.PbUpdateDownload is { } bar)
                                    bar.Value = Math.Clamp(pct, 0, 100);
                            });
                        },
                        _windowLifetimeCts.Token);

                    if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                        return;

                    if (!dlVpk.Success)
                    {
                        SetStatusBarMessage($"⚠ {dlVpk.Message}");
                        if (sv?.TxtUpdateNotesStatus is { } stErr)
                            stErr.Text = dlVpk.Message;
                        if (sv?.PbUpdateDownload is { } pbErr)
                            pbErr.Visibility = Visibility.Collapsed;
                        return;
                    }

                    if (sv?.TxtUpdateNotesStatus is { } stOkVpk)
                        stOkVpk.Text = dlVpk.Message;
                    SetStatusBarMessage($"✓ {dlVpk.Message}");

                    string sizeDesc = HUDnopy.UI.VelopackUpdateService.FormatUpdateSizeSummary(
                        vpkUpdate.HasDelta, vpkUpdate.DownloadSizeBytes, vpkUpdate.FullSizeBytes);
                    var vpkAnswer = MessageBox.Show(
                        this,
                        string.Format(UiCulture, st["updateDownloadedApplyPromptFmt"], vpkUpdate.TargetVersion, sizeDesc),
                        "HUDnopy Auto-Updater",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);

                    if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                        return;

                    if (vpkAnswer == MessageBoxResult.Yes)
                    {
                        var (staged, stageMsg) = HUDnopy.UI.VelopackUpdateService.PrepareApplyOnExit(vpkUpdate, restart: true);
                        if (!staged)
                        {
                            SetStatusBarMessage($"⚠ {stageMsg}");
                            return;
                        }

                        ExitApplicationDefinitively();
                    }
                    return;
                }

                var release = _pendingUpdateResult!;
                if (sv?.TxtUpdateNotesStatus is { } statusTxt)
                    statusTxt.Text = string.Format(UiCulture, st["updateDownloadingAssetFmt"], release.InstallerAssetName);

                string updatesDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "HUDnopy",
                    "Updates");
                var progress = new Progress<double>(pct =>
                {
                    if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                        return;
                    if (sv?.PbUpdateDownload is { } bar)
                        bar.Value = Math.Clamp(pct * 100.0, 0.0, 100.0);
                });

                var dl = await UpdateCheckService.DownloadInstallerAsync(release, updatesDir, progress, _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;

                if (!dl.Success)
                {
                    SetStatusBarMessage($"⚠ {dl.Message}");
                    if (sv?.TxtUpdateNotesStatus is { } stErr)
                        stErr.Text = dl.Message;
                    if (sv?.PbUpdateDownload is { } pbErr)
                        pbErr.Visibility = Visibility.Collapsed;
                    return;
                }

                if (sv?.TxtUpdateNotesStatus is { } stOk)
                {
                    string shortSha = string.IsNullOrEmpty(dl.Sha256)
                        ? "—"
                        : (dl.Sha256.Length > 16 ? $"{dl.Sha256[..16]}…" : dl.Sha256);
                    stOk.Text = $"{dl.Message} · SHA-256: {shortSha}";
                }
                SetStatusBarMessage($"✓ {dl.Message}");

                var answer = MessageBox.Show(
                    this,
                    string.Format(UiCulture, st["updateInstallerReadyPromptFmt"], Path.GetFileName(dl.LocalFilePath), dl.Sha256),
                    "HUDnopy Auto-Updater",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;

                if (answer == MessageBoxResult.Yes)
                {
                    var (launched, launchMsg) = UpdateCheckService.LaunchDownloadedInstaller(dl.LocalFilePath, updatesDir, language: _uiLanguage);
                    if (!launched)
                    {
                        SetStatusBarMessage($"⚠ {launchMsg}");
                        return;
                    }

                    ExitApplicationDefinitively();
                }
            }
            catch (OperationCanceledException) when (_isExplicitExit || _windowLifetimeCts.IsCancellationRequested)
            {
            }
            finally
            {
                Interlocked.Exchange(ref _downloadingUpdate, 0);
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                {
                    if (sv?.BtnDownloadAndInstallUpdate is { } btnPost) btnPost.IsEnabled = true;
                    if (sv?.PbUpdateDownload is { } pbPost)
                        pbPost.Visibility = Visibility.Collapsed;
                }
            }
        });

    internal void BtnRunFirstRunWizard_Click(object sender, RoutedEventArgs e) =>
        RunUi("First-Run Wizard", () =>
        {
            var wizard = new HUDnopy.UI.FirstRunWizardWindow(_configService, this, _webServer);
            if (wizard.ShowDialog() == true)
                RefreshAfterWizard();
        }, showModalOnError: true);

    public void RefreshAfterWizard()
    {
        _configService.ApplyThemeToApplication();
        _uiLanguage = _configService.Current.InterfaceLanguage;
        LoadConfigToUi();
        ApplyAllLocalizedLabels();
        _bindingsService.ReloadBindings();
        _fileWatcher.RefreshState();
        ObserveBackgroundTask("Wizard Web HUD Sync", SyncWebServerAfterWizardAsync());
    }

    private async Task SyncWebServerAfterWizardAsync()
    {
        if (_applyingWebSettings)
            return;
        _applyingWebSettings = true;
        if (_settingsView is { } svPre)
            SetWebSettingsControlsEnabled(svPre, enabled: false);
        try
        {
            if (_configService.Current.AutoStartWebServer && !_webServer.IsRunning)
                await _webServer.StartAsync();
            else if (!_configService.Current.AutoStartWebServer && _webServer.IsRunning)
                await _webServer.StopAsync();
            else if (_webServer.IsRunning)
                await _webServer.BroadcastStateAsync();
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Wizard.WebHUD", $"Failed to sync Web HUD state after wizard: {ex.Message}");
        }
        finally
        {
            _applyingWebSettings = false;
            if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
            {
                if (_settingsView is { } svPost)
                    SetWebSettingsControlsEnabled(svPost, enabled: true);
                RefreshWebServerUi();
            }
        }
    }

    internal void TxtCustomThemeColor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || _configService is null || sv.TxtCustomAccentHex is null || sv.TxtCustomSecondaryHex is null)
            return;

        string? primary = NormalizeCompleteHex(sv.TxtCustomAccentHex.Text);
        if (primary is null)
            return;

        string rawSec = sv.TxtCustomSecondaryHex.Text.Trim();
        string? secondary = string.IsNullOrEmpty(rawSec) ? null : NormalizeCompleteHex(rawSec);
        if (!string.IsNullOrEmpty(rawSec) && secondary is null)
            return;

        if (string.Equals(_configService.Current.ThemeAccentHex, primary, StringComparison.OrdinalIgnoreCase) &&
            (secondary is null || string.Equals(_configService.Current.ThemeSecondaryHex, secondary, StringComparison.OrdinalIgnoreCase)))
            return;

        ApplyCustomAccentHex(primary, secondary);
    }

    private static string? NormalizeCompleteHex(string raw) => ConfigService.NormalizeHex6(raw);

    internal void BtnOpenExternalUrl_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string rawUrl })
            return;
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo))
            return;
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("UI.ExternalUrl", $"Failed to open external URL '{uri.AbsoluteUri}': {ex.Message}");
            SetStatusBarMessage($"⚠ {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    private void ApplyCustomAccentHex(string rawHex, string? rawSecondaryHex = null)
    {
        if (_settingsView is not { } sv) return;
        string hex = rawHex.Trim();
        if (!hex.StartsWith("#", StringComparison.Ordinal))
            hex = "#" + hex;
        try
        {
            var color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
            hex = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
            var matchedPreset = ConfigService.Presets.FirstOrDefault(p =>
                string.Equals(p.AccentHex, hex, StringComparison.OrdinalIgnoreCase));

            string secondaryHex = matchedPreset?.SecondaryHex ?? hex;
            if (!string.IsNullOrWhiteSpace(rawSecondaryHex))
            {
                string sec = rawSecondaryHex.Trim();
                if (!sec.StartsWith("#", StringComparison.Ordinal))
                    sec = "#" + sec;
                var secColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(sec);
                secondaryHex = $"#{secColor.R:X2}{secColor.G:X2}{secColor.B:X2}";
            }

            bool prevSuppress = _suppressEvents;
            _suppressEvents = true;
            try
            {
                if (!string.Equals(sv.TxtCustomAccentHex.Text, hex, StringComparison.Ordinal))
                    sv.TxtCustomAccentHex.Text = hex;
                if (!string.Equals(sv.TxtCustomSecondaryHex.Text, secondaryHex, StringComparison.Ordinal))
                    sv.TxtCustomSecondaryHex.Text = secondaryHex;
            }
            finally
            {
                _suppressEvents = prevSuppress;
            }

            bool exactPreset = matchedPreset is not null &&
                string.Equals(matchedPreset.SecondaryHex, secondaryHex, StringComparison.OrdinalIgnoreCase);
            lock (ConfigService.StateSyncRoot)
            {
                _configService.Current.ThemeName = exactPreset ? matchedPreset!.Name : "Personalizado";
                _configService.Current.ThemeAccentHex = hex;
                _configService.Current.ThemeSecondaryHex = secondaryHex;
            }
            UpdateThemePresetOptions();
            TrySaveConfig("Custom Theme Color");
            _fileWatcher.RefreshState();
            RenderCockpitSystemCards(GetDesktopSanitizedState());
            SetStatusBarMessage(string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["colorChanged"], hex));
        }
        catch (Exception ex)
        {
            var text = SettingsTranslations.ForLanguage(_uiLanguage);
            AppDiagnosticsLogger.Warn("Theme", $"Invalid custom theme color '{rawHex}': {ex.Message}");
            SetStatusBarMessage($"⚠ {text["invalidColor"]}: {text["invalidColorMessage"]}");
        }
    }

    private void BtnToggleFullscreen_Click(object sender, RoutedEventArgs e)
    {
        ToggleFullscreen();
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (RowDetailOverlay?.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                CloseRowDetailOverlay();
                e.Handled = true;
                return;
            }
            if (e.Key is Key.Left or Key.Up)
            {
                StepRowDetail(-1);
                e.Handled = true;
                return;
            }
            if (e.Key is Key.Right or Key.Down)
            {
                StepRowDetail(1);
                e.Handled = true;
                return;
            }
        }

        if (PopupQuickTools?.IsOpen == true && e.Key == Key.Escape)
        {
            PopupQuickTools.IsOpen = false;
            BtnQuickToolsMenu?.Focus();
            e.Handled = true;
            return;
        }

        if (_isDesktopLayoutEditMode && e.Key == Key.Escape)
        {
            _isDesktopLayoutEditMode = false;
            ApplyDesktopDashboardLayout();
            e.Handled = true;
            return;
        }

        if (e.Key != Key.F11)
            return;

        e.Handled = true;
        ToggleFullscreen();
    }

    private void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _windowedBounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;
            _windowedState = WindowState;
            _windowedStyle = WindowStyle;
            _windowedResizeMode = ResizeMode;

            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            _isFullscreen = true;
            CloseQuickToolsPopup();
            BtnToggleFullscreen.ToolTip = SettingsTranslations.ForLanguage(_uiLanguage)["windowed"];
            if (BtnExitHeader is not null)
                BtnExitHeader.Visibility = Visibility.Visible;
            RefreshQuickToolsIndicator();
            return;
        }

        WindowState = WindowState.Normal;
        WindowStyle = _windowedStyle;
        ResizeMode = _windowedResizeMode;
        Left = _windowedBounds.Left;
        Top = _windowedBounds.Top;
        Width = _windowedBounds.Width;
        Height = _windowedBounds.Height;
        WindowState = _windowedState;
        _isFullscreen = false;
        CloseQuickToolsPopup();
        BtnToggleFullscreen.ToolTip = SettingsTranslations.ForLanguage(_uiLanguage)["fullscreen"];
        if (BtnExitHeader is not null)
            BtnExitHeader.Visibility = Visibility.Collapsed;
        RefreshQuickToolsIndicator();
    }

    private void RefreshUnhandledMessagesUi()
    {
        if (_settingsView is not { } sv) return;
        if (sv.GridUnhandledEvents is null || sv.TxtUnhandledStatus is null)
            return;

        bool grouped = sv.ChkGroupUnhandledEvents?.IsChecked != false;
        var (items, distinctCount, totalCount) = _fileWatcher.GetUnhandledMessagesSnapshot(grouped);
        string query = sv.TxtUnhandledSearch?.Text.Trim() ?? "";
        IReadOnlyList<UnhandledGameMessageItem> filtered = string.IsNullOrEmpty(query)
            ? items
            : items.Where(item =>
                item.EventType.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                item.Source.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                item.RawJson.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();

        sv.GridUnhandledEvents.ItemsSource = filtered;
        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        var culture = UiCulture;
        sv.TxtUnhandledStatus.Text = distinctCount == 0
            ? text["unhandledEmpty"]
            : string.Format(culture, text["unhandledStatus"], distinctCount, totalCount, filtered.Count);
        if (sv.LblExpDiagUnhandled is not null)
            sv.LblExpDiagUnhandled.Text = $"{text["diagnosticsTitle"]} ({distinctCount})";
    }

    private int _unhandledScanInFlight;

    internal async void ChkCaptureUnhandledEvents_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Capture Unhandled Events", async () =>
        {
            if (_settingsView is not { } sv) return;
            if (_suppressEvents)
                return;

            bool enabled = sv.ChkCaptureUnhandledEvents.IsChecked == true;
            lock (ConfigService.StateSyncRoot)
                _configService.Current.CaptureUnhandledEvents = enabled;
            TrySaveConfig("Capture Unhandled Events");
            if (enabled && Interlocked.CompareExchange(ref _unhandledScanInFlight, 1, 0) == 0)
            {
                if (sv.BtnScanUnhandledFiles is not null)
                    sv.BtnScanUnhandledFiles.IsEnabled = false;
                try
                {
                    await Task.Run(() => _fileWatcher.ScanCurrentFolderForUnhandledMessages(), _windowLifetimeCts.Token);
                    if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                        return;
                }
                finally
                {
                    Interlocked.Exchange(ref _unhandledScanInFlight, 0);
                    if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && _settingsView?.BtnScanUnhandledFiles is { } scanPost)
                        scanPost.IsEnabled = true;
                }
            }
            if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                RefreshUnhandledMessagesUi();
        });

    internal void ChkWriteUnhandledEventsFile_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents)
            return;

        bool enabled = sv.ChkWriteUnhandledEventsFile.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.WriteUnhandledEventsToFile = enabled;
        TrySaveConfig("Write Unhandled Events File");
        if (enabled)
            _fileWatcher.SaveUnhandledEventsToFile();
    }

    internal void ChkGroupUnhandledEvents_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents)
            return;

        lock (ConfigService.StateSyncRoot)
            _configService.Current.GroupUnhandledEvents = sv.ChkGroupUnhandledEvents.IsChecked == true;
        TrySaveConfig("Group Unhandled Events");
        RefreshUnhandledMessagesUi();
    }

    internal void TxtUnhandledSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (sv.BtnClearUnhandledSearch is not null)
            sv.BtnClearUnhandledSearch.Visibility = string.IsNullOrEmpty(sv.TxtUnhandledSearch?.Text) ? Visibility.Collapsed : Visibility.Visible;
        DebounceSearch(RefreshUnhandledMessagesUi);
    }

    internal void BtnClearUnhandledSearch_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (sv.TxtUnhandledSearch is null)
            return;
        sv.TxtUnhandledSearch.Text = string.Empty;
        sv.TxtUnhandledSearch.Focus();
    }

    internal async void BtnScanUnhandledFiles_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Scan Unhandled Events", async () =>
        {
            if (Interlocked.CompareExchange(ref _unhandledScanInFlight, 1, 0) != 0)
                return;
            var scanBtn = (_settingsView?.BtnScanUnhandledFiles) ?? sender as System.Windows.Controls.Button;
            if (scanBtn is not null)
                scanBtn.IsEnabled = false;
            try
            {
                int count = await Task.Run(() => _fileWatcher.ScanCurrentFolderForUnhandledMessages(), _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                RefreshUnhandledMessagesUi();
                SetStatusBarMessage(string.Format(
                    UiCulture,
                    SettingsTranslations.ForLanguage(_uiLanguage)["unhandledScanned"],
                    count));
            }
            finally
            {
                Interlocked.Exchange(ref _unhandledScanInFlight, 0);
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && scanBtn is not null)
                    scanBtn.IsEnabled = true;
            }
        });

    internal void BtnCopyUnhandledJson_Click(object sender, RoutedEventArgs e)
    {
        CopySelectedOrAllUnhandledJson();
    }

    internal void GridUnhandledEvents_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (sv.GridUnhandledEvents.SelectedItem is UnhandledGameMessageItem)
            CopySelectedOrAllUnhandledJson();
    }

    private void CopySelectedOrAllUnhandledJson()
    {
        if (_settingsView is not { } sv) return;
        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        string payload;
        if (sv.GridUnhandledEvents.SelectedItem is UnhandledGameMessageItem selected)
        {
            payload = selected.RawJson;
        }
        else if (sv.GridUnhandledEvents.ItemsSource is IEnumerable<UnhandledGameMessageItem> visible)
        {
            payload = string.Join(Environment.NewLine, visible.Select(static item => item.RawJson));
        }
        else
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(payload))
            return;

        if (TrySetClipboardText(payload))
            SetStatusBarMessage(text["unhandledCopied"]);
        else
            SetStatusBarMessage($"⚠ {string.Format(text["clipboardError"], "Clipboard busy")}");
    }

    internal void BtnOpenUnhandledFile_Click(object sender, RoutedEventArgs e)
    {
        _fileWatcher.SaveUnhandledEventsToFile();
        string path = _fileWatcher.UnhandledEventsFilePath;
        if (!File.Exists(path))
            return;

        try
        {
            using var _ = Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("UnhandledEvents", $"Failed to open unhandled events file: {ex.Message}");
            SetStatusBarMessage($"⚠ {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    internal void BtnOpenLogsFolder_Click(object sender, RoutedEventArgs e) =>
        RunUi("Open Logs Folder", () =>
        {
            string dir = AppDiagnosticsLogger.LogsDirectory;
            Directory.CreateDirectory(dir);
            using var _ = Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
        });

    internal async void BtnExportSupportBundle_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Export Support Bundle", async () =>
        {
            var exportBtn = (_settingsView?.BtnExportSupportBundle) ?? sender as System.Windows.Controls.Button;
            if (exportBtn is not null)
                exportBtn.IsEnabled = false;
            try
            {
                string zipPath = await Task.Run(() => AppDiagnosticsLogger.ExportSupportBundle(_configService.Current), _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                using var _ = Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{zipPath}\"",
                    UseShellExecute = true
                });
                SetStatusBarMessage($"✓ 📦 {Path.GetFileName(zipPath)}");
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && exportBtn is not null)
                    exportBtn.IsEnabled = true;
            }
        });

    internal void BtnClearUnhandledEvents_Click(object sender, RoutedEventArgs e)
    {
        _fileWatcher.ClearUnhandledMessages();
        RefreshUnhandledMessagesUi();
        SetStatusBarMessage(SettingsTranslations.ForLanguage(_uiLanguage)["unhandledCleared"]);
    }

    private void RefreshDiagnosticIssuesUi()
    {
        var issues = AppDiagnosticsLogger.GetRecentIssuesSnapshot();
        int totalOccurrences = issues.Sum(static i => Math.Max(1, i.Occurrences));

        if (BtnStatusBarIssuesPill is not null)
        {
            if (issues.Count == 0)
            {
                BtnStatusBarIssuesPill.Visibility = Visibility.Collapsed;
            }
            else
            {
                bool hasError = issues.Any(static i => string.Equals(i.Level, "ERROR", StringComparison.OrdinalIgnoreCase));
                string brushKey = hasError ? "HudDangerBrush" : "HudSecondaryBrush";
                BtnStatusBarIssuesPill.SetResourceReference(BorderBrushProperty, brushKey);
                BtnStatusBarIssuesPill.SetResourceReference(ForegroundProperty, brushKey);
                BtnStatusBarIssuesPill.Content = totalOccurrences > issues.Count
                    ? $"🐛 {issues.Count} ({totalOccurrences})"
                    : $"🐛 {issues.Count}";
                BtnStatusBarIssuesPill.ToolTip = $"{issues[0].Level} [{issues[0].Category}]: {issues[0].Message}";
                BtnStatusBarIssuesPill.Visibility = Visibility.Visible;
            }
        }

        if (_settingsView is not { } sv)
            return;

        sv.GridDiagnosticIssues.ItemsSource = issues;
        var diagText = SettingsTranslations.ForLanguage(_uiLanguage);
        sv.LblExpDiagIssues.Text = $"{diagText["diagIssuesTitle"]} ({issues.Count})";
        sv.TxtDiagnosticIssuesStatus.Text = issues.Count == 0
            ? diagText["diagIssuesZero"]
            : string.Format(UiCulture, diagText["diagIssuesSummary"], issues.Count, totalOccurrences);
        RefreshDiagSystemSummary();
    }

    internal void BtnCopyDiagnosticIssue_Click(object sender, RoutedEventArgs e) =>
        CopySelectedOrLastDiagnosticIssue();

    internal void GridDiagnosticIssues_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (sv.GridDiagnosticIssues?.SelectedItem is DiagnosticIssueEntry)
            CopySelectedOrLastDiagnosticIssue();
    }

    private void CopySelectedOrLastDiagnosticIssue()
    {
        if (_settingsView is not { } sv) return;
        var entry = sv.GridDiagnosticIssues?.SelectedItem as DiagnosticIssueEntry
                    ?? AppDiagnosticsLogger.GetRecentIssuesSnapshot().FirstOrDefault();
        if (entry is null)
            return;

        string payload = $"[{entry.TimestampUtc}] [{entry.Level}] {entry.Category}: {entry.Message}";
        if (!string.IsNullOrWhiteSpace(entry.Details))
            payload += Environment.NewLine + entry.Details;

        if (TrySetClipboardText(payload))
            SetStatusBarMessage(SettingsTranslations.ForLanguage(_uiLanguage)["diagIssueCopied"]);
        else
            SetStatusBarMessage($"⚠ {DetailPopupTranslations.ForLanguage(_uiLanguage)["detailCopyFailed"]}");
    }

    private string BuildDiagnosticEnvironmentSummary()
    {
        var cfg = _configService.Current;
        var state = _fileWatcher.State;
        return string.Join(Environment.NewLine,
            $"HUDnopy {HttpClientHeaderDefaults.ProductVersion} · .NET {Environment.Version} · {Environment.OSVersion}",
            $"Lang: {_uiLanguage} · Scale: {Math.Round(_desktopFontScale * 100):0}% · GameDetected: {state.IsGameDetected}",
            $"WebHUD: {(_webServer.IsRunning ? "ON" : "OFF")} ({cfg.WebAccessMode}:{cfg.WebServerPort}) · AI: {(cfg.EnableAiCopilot ? cfg.AiActiveProvider : "OFF")}",
            $"Logs: {AppDiagnosticsLogger.SanitizeText(AppDiagnosticsLogger.LogsDirectory)}");
    }

    private void RefreshDiagSystemSummary()
    {
        if (_settingsView is not { } sv) return;
        if (sv.TxtDiagSystemSummary is not null)
            sv.TxtDiagSystemSummary.Text = BuildDiagnosticEnvironmentSummary();
    }

    internal void BtnCopyDiagEnvSummary_Click(object sender, RoutedEventArgs e)
    {
        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        if (TrySetClipboardText(BuildDiagnosticEnvironmentSummary()))
            SetStatusBarMessage(text["diagEnvCopied"]);
        else
            SetStatusBarMessage($"⚠ {DetailPopupTranslations.ForLanguage(_uiLanguage)["detailCopyFailed"]}");
    }

    internal void BtnReportLastError_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView?.GridDiagnosticIssues.SelectedItem is DiagnosticIssueEntry selected)
        {
            var ex = selected.ExceptionObject ?? new InvalidOperationException($"[{selected.Level}] {selected.Category}: {selected.Message}\n\n{selected.Details}");
            App.ShowExceptionDialog(ex, selected.Category, _configService.Current, isFatal: false);
            return;
        }

        var (lastEx, source) = AppDiagnosticsLogger.GetLastReportableException();
        App.ShowExceptionDialog(lastEx, source, _configService.Current, isFatal: false);
    }

    internal void BtnClearDiagnosticIssues_Click(object sender, RoutedEventArgs e)
    {
        AppDiagnosticsLogger.ClearRecentIssues();
        RefreshDiagnosticIssuesUi();
        SetStatusBarMessage(SettingsTranslations.ForLanguage(_uiLanguage)["diagIssuesCleared"]);
    }

    private int _journalArchiverBusy;

    private void SetJournalArchiverButtonsEnabled(bool enabled)
    {
        if (_settingsView is not { } sv) return;
        if (sv.BtnPreviewJournalArchive is not null) sv.BtnPreviewJournalArchive.IsEnabled = enabled;
        if (sv.BtnRunJournalArchive is not null) sv.BtnRunJournalArchive.IsEnabled = enabled;
        if (sv.BtnRestoreJournalArchive is not null) sv.BtnRestoreJournalArchive.IsEnabled = enabled;
    }

    internal void JournalArchiverOption_Changed(object sender, TextChangedEventArgs e)
    {
        if (_settingsView is not { } sv || _suppressEvents || _configService is null)
            return;

        bool changed = false;
        lock (ConfigService.StateSyncRoot)
        {
            if (int.TryParse(sv.TxtJournalArchiveDays?.Text.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int days))
            {
                int clampedDays = Math.Clamp(days, 7, 3650);
                if (_configService.Current.JournalArchiveRetainDays != clampedDays)
                {
                    _configService.Current.JournalArchiveRetainDays = clampedDays;
                    changed = true;
                }
            }
            if (int.TryParse(sv.TxtJournalArchiveMinFiles?.Text.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int minFiles))
            {
                int clampedMin = Math.Clamp(minFiles, 5, 500);
                if (_configService.Current.JournalArchiveRetainMinFiles != clampedMin)
                {
                    _configService.Current.JournalArchiveRetainMinFiles = clampedMin;
                    changed = true;
                }
            }
        }
        if (changed)
            ScheduleDebouncedConfigSave("Journal Archiver Thresholds");
    }

    internal void RefreshJournalArchiverPreviewUi(JournalArchivePreview? precomputed = null)
    {
        if (_settingsView is not { } sv || _journalArchiver is null)
            return;

        var preview = precomputed ?? _journalArchiver.PreviewArchive();
        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        if (sv.TxtJournalArchiverStatus is not null)
        {
            sv.TxtJournalArchiverStatus.Text = string.Format(
                UiCulture,
                text["journalArchivePreviewSummary"],
                preview.CandidateFileCount,
                preview.TotalRawBytes / (1024.0 * 1024.0),
                preview.EstimatedCompressedBytes / (1024.0 * 1024.0),
                preview.RetainedRecentFiles,
                preview.ExistingArchiveCount);
        }
        if (sv.GridArchivedJournals is not null)
            sv.GridArchivedJournals.ItemsSource = preview.Archives;
    }

    internal async void BtnPreviewJournalArchive_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Journal Archive Preview", async () =>
        {
            if (Interlocked.CompareExchange(ref _journalArchiverBusy, 1, 0) != 0)
                return;
            SetJournalArchiverButtonsEnabled(false);
            try
            {
                var preview = await Task.Run(() => _journalArchiver.PreviewArchive(), _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                RefreshJournalArchiverPreviewUi(preview);
                SetStatusBarMessage($"✓ {string.Format(UiCulture, SettingsTranslations.ForLanguage(_uiLanguage)["statusArchiveEligibleFmt"], preview.CandidateFileCount, preview.MonthBucketCount)}");
            }
            finally
            {
                Interlocked.Exchange(ref _journalArchiverBusy, 0);
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                    SetJournalArchiverButtonsEnabled(true);
            }
        });

    internal async void BtnRunJournalArchive_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Archive Old Journals", async () =>
        {
            if (Interlocked.CompareExchange(ref _journalArchiverBusy, 1, 0) != 0)
                return;
            SetJournalArchiverButtonsEnabled(false);
            try
            {
                var preview = await Task.Run(() => _journalArchiver.PreviewArchive(), _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                if (preview.CandidateFileCount == 0)
                {
                    RefreshJournalArchiverPreviewUi(preview);
                    SetStatusBarMessage(SettingsTranslations.ForLanguage(_uiLanguage)["statusArchiveNoneEligible"]);
                    return;
                }

                var text = SettingsTranslations.ForLanguage(_uiLanguage);
                var confirm = System.Windows.MessageBox.Show(
                    this,
                    string.Format(UiCulture, text["journalArchiveConfirmBody"], preview.CandidateFileCount, preview.TotalRawBytes / (1024.0 * 1024.0), preview.MonthBucketCount),
                    text["journalArchiveConfirmTitle"],
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes)
                    return;

                var res = await _journalArchiver.ArchiveOldJournalsAsync(ct: _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                var updatedPreview = await Task.Run(() => _journalArchiver.PreviewArchive(), _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                RefreshJournalArchiverPreviewUi(updatedPreview);
                RefreshJournalHistoryList();
                SetStatusBarMessage(res.Success ? $"✓ {res.Message}" : $"⚠ {res.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _journalArchiverBusy, 0);
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                    SetJournalArchiverButtonsEnabled(true);
            }
        });

    internal async void BtnRestoreJournalArchive_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Restore Journal Archive", async () =>
        {
            if (_settingsView?.GridArchivedJournals?.SelectedItem is not JournalArchiveMonthSummary selected)
            {
                SetStatusBarMessage(SettingsTranslations.ForLanguage(_uiLanguage)["statusArchiveSelectRow"]);
                return;
            }
            if (Interlocked.CompareExchange(ref _journalArchiverBusy, 1, 0) != 0)
                return;
            SetJournalArchiverButtonsEnabled(false);
            try
            {
                var res = await _journalArchiver.RestoreArchiveMonthAsync(selected.FileName, ct: _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                var updatedPreview = await Task.Run(() => _journalArchiver.PreviewArchive(), _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                RefreshJournalArchiverPreviewUi(updatedPreview);
                RefreshJournalHistoryList();
                SetStatusBarMessage(res.Success ? $"✓ {res.Message}" : $"⚠ {res.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _journalArchiverBusy, 0);
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                    SetJournalArchiverButtonsEnabled(true);
            }
        });

    // =========================================================================
    // Settings -> About (Holographic Hero, Low-CPU 24 FPS Animations & Accordions)
    // =========================================================================

    private System.Windows.Media.Animation.Storyboard? _aboutOrbitalStoryboard;
    private bool _aboutOrbitalRunning;

    private void RefreshAboutRuntimeInfo()
    {
        if (_settingsView is not { } sv) return;
        if (sv.TxtAboutRuntime is not null)
            sv.TxtAboutRuntime.Text = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
        if (sv.TxtAboutOs is not null)
            sv.TxtAboutOs.Text = $"{System.Runtime.InteropServices.RuntimeInformation.OSDescription} ({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture})";
        if (sv.TxtAboutFontScale is not null)
            sv.TxtAboutFontScale.Text = $"{_configService.Current.DesktopFontScalePercent}%";
        if (sv.TxtAboutConfigPath is not null)
            sv.TxtAboutConfigPath.Text = AppDiagnosticsLogger.SanitizeText(_configService.ConfigFilePath);
    }

    internal void ConfigAboutSection_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        bool visible = sv.ConfigAboutSection?.IsVisible == true;
        if (visible)
        {
            RefreshAboutRuntimeInfo();
            UpdateAboutVisualEffectsState(playEntrance: true);
        }
        else
        {
            StopAboutOrbitalAnimation();
        }
    }

    internal void ChkAboutVisualEffects_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || sv.ChkAboutVisualEffects is null)
            return;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableUiVisualEffects = sv.ChkAboutVisualEffects.IsChecked == true;
        TrySaveConfig("Visual Effects Toggle");
        UpdateAboutVisualEffectsState(playEntrance: false);
    }

    private void UpdateAboutVisualEffectsState(bool playEntrance)
    {
        if (_settingsView is not { } sv) return;
        bool enabled = _configService.Current.EnableUiVisualEffects && sv.ConfigAboutSection?.IsVisible == true;
        if (!enabled)
        {
            StopAboutOrbitalAnimation();
            return;
        }

        if (_aboutOrbitalStoryboard is null &&
            sv.AboutOuterRingRotate is not null &&
            sv.AboutInnerRingRotate is not null &&
            sv.AboutPulseHalo is not null)
        {
            var sb = new System.Windows.Media.Animation.Storyboard
            {
                RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever
            };
            System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(sb, 24);

            var outerAnim = new System.Windows.Media.Animation.DoubleAnimation(0, 360, TimeSpan.FromSeconds(28));
            System.Windows.Media.Animation.Storyboard.SetTarget(outerAnim, sv.AboutOuterRing);
            System.Windows.Media.Animation.Storyboard.SetTargetProperty(outerAnim,
                new PropertyPath("(UIElement.RenderTransform).(RotateTransform.Angle)"));
            sb.Children.Add(outerAnim);

            var innerAnim = new System.Windows.Media.Animation.DoubleAnimation(360, 0, TimeSpan.FromSeconds(42));
            System.Windows.Media.Animation.Storyboard.SetTarget(innerAnim, sv.AboutInnerRing);
            System.Windows.Media.Animation.Storyboard.SetTargetProperty(innerAnim,
                new PropertyPath("(UIElement.RenderTransform).(RotateTransform.Angle)"));
            sb.Children.Add(innerAnim);

            var haloAnim = new System.Windows.Media.Animation.DoubleAnimation(0.28, 0.58, TimeSpan.FromSeconds(3.6))
            {
                AutoReverse = true,
                EasingFunction = new System.Windows.Media.Animation.SineEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut }
            };
            System.Windows.Media.Animation.Storyboard.SetTarget(haloAnim, sv.AboutPulseHalo);
            System.Windows.Media.Animation.Storyboard.SetTargetProperty(haloAnim, new PropertyPath(UIElement.OpacityProperty));
            sb.Children.Add(haloAnim);

            _aboutOrbitalStoryboard = sb;
        }

        if (_aboutOrbitalStoryboard is not null && !_aboutOrbitalRunning)
        {
            _aboutOrbitalStoryboard.Begin(this, isControllable: true);
            _aboutOrbitalRunning = true;
        }

        if (playEntrance && sv.ConfigAboutSection is not null && sv.AboutEntranceTransform is not null)
        {
            var fade = new System.Windows.Media.Animation.DoubleAnimation(0.75, 1.0, TimeSpan.FromMilliseconds(180));
            System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(fade, 30);
            sv.ConfigAboutSection.BeginAnimation(UIElement.OpacityProperty, fade);

            var slide = new System.Windows.Media.Animation.DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };
            System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(slide, 30);
            sv.AboutEntranceTransform.BeginAnimation(TranslateTransform.YProperty, slide);
        }
    }

    private void StopAboutOrbitalAnimation()
    {
        if (_settingsView is not { } sv) return;
        if (_aboutOrbitalStoryboard is not null && _aboutOrbitalRunning)
        {
            _aboutOrbitalStoryboard.Stop(this);
            _aboutOrbitalRunning = false;
        }
        if (sv.AboutOuterRingRotate is not null) sv.AboutOuterRingRotate.Angle = 0;
        if (sv.AboutInnerRingRotate is not null) sv.AboutInnerRingRotate.Angle = 0;
        if (sv.AboutPulseHalo is not null) sv.AboutPulseHalo.Opacity = 0.45;
    }

    internal void BtnAboutCopyEnv_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string info =
                $"HUDnopy v{HttpClientHeaderDefaults.ProductVersion} ({HttpClientHeaderDefaults.License})\n" +
                $"Runtime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}\n" +
                $"OS: {System.Runtime.InteropServices.RuntimeInformation.OSDescription} ({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture})\n" +
                $"Language: {_uiLanguage} | UI Scale: {_configService.Current.DesktopFontScalePercent}%";
            if (TrySetClipboardText(info))
                SetStatusBarMessage($"✓ {SettingsTranslations.ForLanguage(_uiLanguage)["statusSystemInfoCopied"]}");
            else
                SetStatusBarMessage($"⚠ {DetailPopupTranslations.ForLanguage(_uiLanguage)["detailCopyFailed"]}");
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("About", $"Failed to copy environment info: {ex.Message}");
            SetStatusBarMessage($"⚠ {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

}
