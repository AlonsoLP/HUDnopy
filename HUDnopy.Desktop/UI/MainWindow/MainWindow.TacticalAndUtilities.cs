// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        UI/MainWindow/MainWindow.TacticalAndUtilities.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Rescue/GCZ, binds launcher, health monitor, Carrier/AX/Smuggling/Rares, Multi-CMDR, Field Notes, GalNet player, Soundboard, and Cheatsheet UI.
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
/// Rescue/GCZ, binds launcher, health monitor, Carrier/AX/Smuggling/Rares, Multi-CMDR, Field Notes, GalNet player, Soundboard, and Cheatsheet UI.
/// </summary>
public partial class MainWindow
{
    internal void BtnCopyFuelRats_Click(object sender, RoutedEventArgs e) =>
        RunUi("Copy Fuel Rats Report", () =>
        {
            var snap = EmergencyRescueService.BuildSnapshot(_fileWatcher.State, _canopyBreach.Current);
            if (TrySetClipboardText(snap.FuelRatsText))
                SetStatusBarMessage("🐀 Fuel Rats report copied to clipboard.");
        });

    internal void BtnCopyHullSeals_Click(object sender, RoutedEventArgs e) =>
        RunUi("Copy Hull Seals Report", () =>
        {
            var snap = EmergencyRescueService.BuildSnapshot(_fileWatcher.State, _canopyBreach.Current);
            if (TrySetClipboardText(snap.HullSealsText))
                SetStatusBarMessage("🦭 Hull Seals report copied to clipboard.");
        });

    private int _repairDockInFlight;

    internal void BtnFindRepairStation_Click(object sender, RoutedEventArgs e)
    {
        if (Interlocked.CompareExchange(ref _repairDockInFlight, 1, 0) != 0)
            return;
        ObserveBackgroundTask("Find Repair Dock", RefreshRepairDockAsync());
    }

    private async Task RefreshRepairDockAsync()
    {
        try
        {
            await _canopyBreach.RefreshNearestRepairStationAsync(_windowLifetimeCts.Token).ConfigureAwait(false);
            BeginUiDispatch(() => UpdateEmergencyRescueAndCanopyUi(_fileWatcher.State, _canopyBreach.Current));
        }
        finally
        {
            Interlocked.Exchange(ref _repairDockInFlight, 0);
        }
    }

    internal void BtnCopyRepairStation_Click(object sender, RoutedEventArgs e) =>
        RunUi("Copy Repair System", () =>
        {
            string sys = _canopyBreach.Current.NearestRepairSystem;
            if (!string.IsNullOrWhiteSpace(sys) && TrySetClipboardText(sys))
                SetStatusBarMessage($"🔧 Repair system copied: {sys}");
        });

    internal void BtnGczWin_Click(object sender, RoutedEventArgs e) =>
        RunUi("GCZ Win", () => _groundCz.RecordRoundOutcome(won: true));

    internal void BtnGczLoss_Click(object sender, RoutedEventArgs e) =>
        RunUi("GCZ Loss", () => _groundCz.RecordRoundOutcome(won: false));

    internal void BtnGczReset_Click(object sender, RoutedEventArgs e) =>
        RunUi("GCZ Reset", () => _groundCz.ResetSession());

    private void RefreshBindsLauncherUi(HUDnopy.UI.Views.SettingsView? targetView = null)
    {
        var sv = targetView ?? _settingsView;
        if (sv is null)
            return;

        var snap = _bindsLauncher.Current;
        sv.TxtBindsVaultStatus.Text = $"Preset: {snap.ActivePresetName} · Profiles: {snap.Profiles.Count} · Backups: {snap.BackupCount}/{snap.MaxBackups} · {snap.LastStatusMessage}";

        string? selectedProfile = sv.CmbBindsProfiles.SelectedValue as string;
        if (string.IsNullOrWhiteSpace(selectedProfile))
            selectedProfile = _configService.Current.LastSelectedBindsProfileId;

        sv.CmbBindsProfiles.ItemsSource = snap.Profiles;
        if (snap.Profiles.Count > 0)
        {
            var matched = snap.Profiles.FirstOrDefault(p => string.Equals(p.Id, selectedProfile, StringComparison.OrdinalIgnoreCase));
            sv.CmbBindsProfiles.SelectedValue = matched is not null ? matched.Id : snap.Profiles[0].Id;
        }

        string? selectedBackup = sv.CmbBindsBackups.SelectedValue as string;
        sv.CmbBindsBackups.ItemsSource = snap.Backups;
        if (snap.Backups.Count > 0)
        {
            var matchedBkp = snap.Backups.FirstOrDefault(b => string.Equals(b.Id, selectedBackup, StringComparison.OrdinalIgnoreCase));
            sv.CmbBindsBackups.SelectedValue = matchedBkp is not null ? matchedBkp.Id : snap.Backups[0].Id;
        }
    }

    internal void ChkEnableAutoBindsBackup_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _settingsView is not { } sv)
            return;
        _configService.Current.EnableAutoBindsBackup = sv.ChkEnableAutoBindsBackup.IsChecked == true;
        TrySaveConfig("Binds Auto-Backup");
        _bindsLauncher.RefreshConfig();
    }

    internal void BtnCreateBindsBackupNow_Click(object sender, RoutedEventArgs e) =>
        RunUi("Create .binds Backup", () =>
        {
            var (_, msg, _) = _bindsLauncher.CreateBackupIfChanged("manual", force: true);
            SetStatusBarMessage($"✓ {msg}");
        });

    internal void BtnSaveBindsProfile_Click(object sender, RoutedEventArgs e) =>
        RunUi("Save .binds Profile", () =>
        {
            if (_settingsView is not { } sv)
                return;
            string name = sv.TxtNewBindsProfileName.Text.Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                SetStatusBarMessage("⚠ Enter a profile name first (e.g. HOTAS, Xbox, VR).");
                return;
            }
            var (ok, msg, profile) = _bindsLauncher.SaveCurrentAsProfile(name);
            if (ok && profile is not null)
            {
                sv.TxtNewBindsProfileName.Text = "";
                sv.CmbBindsProfiles.SelectedValue = profile.Id;
            }
            SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
        });

    internal void BtnApplyBindsProfile_Click(object sender, RoutedEventArgs e) =>
        RunUi("Apply .binds Profile", () =>
        {
            if (_settingsView?.CmbBindsProfiles.SelectedValue is not string id || string.IsNullOrWhiteSpace(id))
            {
                SetStatusBarMessage("⚠ Select a saved .binds profile first.");
                return;
            }
            var (ok, msg) = _bindsLauncher.ApplyProfile(id);
            SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
        });

    internal void BtnDeleteBindsProfile_Click(object sender, RoutedEventArgs e) =>
        RunUi("Delete .binds Profile", () =>
        {
            if (_settingsView?.CmbBindsProfiles.SelectedValue is not string id || string.IsNullOrWhiteSpace(id))
                return;
            var (ok, msg) = _bindsLauncher.DeleteProfile(id);
            SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
        });

    internal void BtnRestoreBindsBackup_Click(object sender, RoutedEventArgs e) =>
        RunUi("Restore .binds Backup", () =>
        {
            if (_settingsView?.CmbBindsBackups.SelectedValue is not string id || string.IsNullOrWhiteSpace(id))
            {
                SetStatusBarMessage("⚠ Select a backup snapshot first.");
                return;
            }
            var (ok, msg) = _bindsLauncher.RestoreBackup(id);
            SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
        });

    internal void CmbGameLaunchMode_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_suppressEvents || _settingsView is not { } sv)
            return;
        if (sv.CmbGameLaunchMode.SelectedValue is string mode && !string.IsNullOrWhiteSpace(mode))
        {
            _configService.Current.GameLaunchMode = mode;
            TrySaveConfig("Game Launch Mode");
            _bindsLauncher.RefreshConfig();
        }
    }

    internal void CustomGameLauncherPath_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _settingsView is not { } sv)
            return;
        string path = sv.TxtCustomGameLauncherPath.Text.Trim();
        if (!string.Equals(_configService.Current.CustomGameLauncherPath, path, StringComparison.Ordinal))
        {
            _configService.Current.CustomGameLauncherPath = path;
            TrySaveConfig("Custom Game Launcher");
            _bindsLauncher.RefreshConfig();
        }
    }

    internal void BtnBrowseCustomGameLauncher_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv)
            return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select Elite Dangerous launcher executable (EDLaunch.exe)",
            Filter = "Executable (*.exe)|*.exe|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true)
        {
            sv.TxtCustomGameLauncherPath.Text = dialog.FileName;
            _configService.Current.CustomGameLauncherPath = dialog.FileName;
            TrySaveConfig("Custom Game Launcher");
            _bindsLauncher.RefreshConfig();
        }
    }

    internal void BtnLaunchEliteGame_Click(object sender, RoutedEventArgs e) =>
        RunUi("Launch Elite Dangerous", () =>
        {
            string? selectedProfile = _settingsView?.CmbBindsProfiles.SelectedValue as string;
            var res = _bindsLauncher.LaunchGame(selectedProfile, dryRun: false);
            SetStatusBarMessage(res.Success ? $"🚀 {res.Message}" : $"⚠ {res.Message}");
        });

    internal void ChkEnableHealthMiniStrip_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _settingsView is not { } sv)
            return;
        _configService.Current.EnableHealthMiniStrip = sv.ChkEnableHealthMiniStrip.IsChecked == true;
        TrySaveConfig("Health Mini-Strip");
        _systemHealth.RefreshConfig();
    }

    internal void ChkEnableFrontierLatencyProbe_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _settingsView is not { } sv)
            return;
        _configService.Current.EnableFrontierLatencyProbe = sv.ChkEnableFrontierLatencyProbe.IsChecked == true;
        TrySaveConfig("Frontier Latency Probe");
        _systemHealth.RefreshConfig();
    }

    internal void BtnSampleHealthNow_Click(object sender, RoutedEventArgs e) =>
        ObserveBackgroundTask("Health Sample Refresh", _systemHealth.SampleNowAsync(forceNetworkProbe: true));

    internal void ApplyCarrierAnalyticsToUi()
    {
        var upkeep = _carrierAnalytics.UpkeepForecast;
        var market = _carrierAnalytics.MarketMonitor;

        if (ViewNavigation.TxtCarrierForecastSummary is not null)
        {
            ViewNavigation.TxtCarrierForecastSummary.Text = upkeep.SummaryText;
            ViewNavigation.TxtCarrierForecastSummary.SetResourceReference(
                TextBlock.ForegroundProperty,
                upkeep.IsLowRunwayWarning ? "HudDangerBrush" : "HudSecondaryBrush");
        }

        if (ViewNavigation.TxtCarrierJumpFuelEconomics is not null)
        {
            ViewNavigation.TxtCarrierJumpFuelEconomics.Text = upkeep.HasCarrier
                ? $"500 Ly Jump: {upkeep.TritiumPerMaxJumpTons:N0} t Tritium (~{upkeep.TritiumCostPerMaxJumpCredits:N0} CR) · Depot jumps: {upkeep.MaxJumpsWithDepotFuel}"
                : "---";
        }

        if (ViewNavigation.GridCarrierUpkeepServices is not null)
        {
            if (!ReferenceEquals(ViewNavigation.GridCarrierUpkeepServices.ItemsSource, upkeep.Services))
                ViewNavigation.GridCarrierUpkeepServices.ItemsSource = upkeep.Services;
            ViewNavigation.GridCarrierUpkeepServices.Visibility = upkeep.Services.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        if (ViewNavigation.TxtCarrierOrdersSummary is not null)
            ViewNavigation.TxtCarrierOrdersSummary.Text = market.SummaryText;

        if (ViewNavigation.GridCarrierMarketOrders is not null)
        {
            if (!ReferenceEquals(ViewNavigation.GridCarrierMarketOrders.ItemsSource, market.Orders))
                ViewNavigation.GridCarrierMarketOrders.ItemsSource = market.Orders;
            ViewNavigation.GridCarrierMarketOrders.Visibility = market.Orders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    internal async void BtnRefreshCarrierArbitrage_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Carrier Arbitrage Check", async () =>
        {
            if (ViewNavigation.BtnRefreshCarrierArbitrage is { } btn) btn.IsEnabled = false;
            try
            {
                var (ok, msg) = await _carrierAnalytics.RefreshArbitrageAsync(_windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && ViewNavigation.BtnRefreshCarrierArbitrage is { } btnPost)
                    btnPost.IsEnabled = true;
            }
        });

    internal void ApplyAntiXenoToUi()
    {
        var ax = _antiXenoTactical.CurrentSnapshot;
        if (TxtAxAlertBanner is not null)
        {
            TxtAxAlertBanner.Text = ax.ActiveAlertCue;
            TxtAxAlertBanner.Visibility = string.IsNullOrWhiteSpace(ax.ActiveAlertCue)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        if (TxtAxSummary is not null)
        {
            TxtAxSummary.Text = ax.SummaryText;
            TxtAxSummary.SetResourceReference(
                TextBlock.ForegroundProperty,
                (ax.CausticActive || ax.ShutdownFieldWarning) ? "HudDangerBrush" : "HudSecondaryBrush");
        }

        if (GridAxKills is not null)
        {
            if (!ReferenceEquals(GridAxKills.ItemsSource, ax.Breakdown))
                GridAxKills.ItemsSource = ax.Breakdown;
            GridAxKills.Visibility = ax.Breakdown.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    internal void ApplySmugglingToUi()
    {
        var sm = _smugglingAndRareGoods.CurrentSmugglingSnapshot;
        if (ViewInventory.TxtSmugglingRiskBadge is not null)
        {
            ViewInventory.TxtSmugglingRiskBadge.Text = sm.RiskLevel;
            ViewInventory.TxtSmugglingRiskBadge.SetResourceReference(
                TextBlock.ForegroundProperty,
                string.Equals(sm.RiskLevel, "HIGH", StringComparison.Ordinal) ? "HudDangerBrush"
                : string.Equals(sm.RiskLevel, "CAUTION", StringComparison.Ordinal) ? "HudSecondaryBrush"
                : "HudAccentBrush");
        }

        if (ViewInventory.TxtSmugglingSummary is not null)
            ViewInventory.TxtSmugglingSummary.Text = sm.SummaryText;

        if (ViewInventory.TxtSmugglingAdvice is not null)
            ViewInventory.TxtSmugglingAdvice.Text = sm.ProtocolAdvice;
    }

    internal void ApplyRareGoodsToUi()
    {
        var rg = _smugglingAndRareGoods.CurrentRareGoodsSnapshot;
        if (ViewInventory.TxtRareGoodsSummary is not null)
            ViewInventory.TxtRareGoodsSummary.Text = rg.SummaryText;

        if (ViewInventory.GridRareGoods is not null)
        {
            if (!ReferenceEquals(ViewInventory.GridRareGoods.ItemsSource, rg.Lots))
                ViewInventory.GridRareGoods.ItemsSource = rg.Lots;
            ViewInventory.GridRareGoods.Visibility = rg.Lots.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void BtnAxClearCaustic_Click(object sender, RoutedEventArgs e) =>
        _antiXenoTactical.ClearCaustic();

    private void BtnAxReset_Click(object sender, RoutedEventArgs e) =>
        _antiXenoTactical.ResetSession();

    internal void BtnClearRareGoods_Click(object sender, RoutedEventArgs e) =>
        _smugglingAndRareGoods.ClearRareGoods();

    private bool _updatingMultiCmdrUi;
    private int _scanCommandersInFlight;

    internal void ApplyMultiCmdrToUi()
    {
        var snap = _commanderProfiles.CurrentSnapshot;
        if (ViewActivity.TxtMultiCmdrSummary is not null)
            ViewActivity.TxtMultiCmdrSummary.Text = snap.SummaryText;

        if (ViewActivity.CmbCommanderProfile is { } cmb)
        {
            _updatingMultiCmdrUi = true;
            try
            {
                if (!ReferenceEquals(cmb.ItemsSource, snap.Profiles))
                    cmb.ItemsSource = snap.Profiles;
                if (!string.IsNullOrEmpty(snap.ActiveFid))
                    cmb.SelectedValue = snap.ActiveFid;
                else
                    cmb.SelectedIndex = snap.Profiles.Count > 0 ? 0 : -1;
            }
            finally
            {
                _updatingMultiCmdrUi = false;
            }
        }
    }

    internal async void BtnScanCommanders_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Scan Commanders", async () =>
        {
            if (Interlocked.CompareExchange(ref _scanCommandersInFlight, 1, 0) != 0)
                return;
            var btn = sender as System.Windows.Controls.Button;
            if (btn is not null)
                btn.IsEnabled = false;
            try
            {
                var snap = await Task.Run(() => _commanderProfiles.ScanJournalFolder(), _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                SetStatusBarMessage($"✓ {snap.SummaryText}");
            }
            catch (OperationCanceledException)
            {
                // Cancelled during window shutdown
            }
            finally
            {
                Interlocked.Exchange(ref _scanCommandersInFlight, 0);
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && btn is not null)
                    btn.IsEnabled = true;
            }
        });

    internal void CmbCommanderProfile_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        RunUi("Switch Commander Profile", () =>
        {
            if (_updatingMultiCmdrUi)
                return;
            if (ViewActivity.CmbCommanderProfile?.SelectedValue is string fid &&
                !string.IsNullOrWhiteSpace(fid) &&
                !string.Equals(fid, _commanderProfiles.ActiveFid, StringComparison.OrdinalIgnoreCase))
            {
                var (ok, msg) = _commanderProfiles.SwitchCommander(fid);
                SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
            }
        });

    internal void ApplyFieldNotesToUi()
    {
        var snap = _fieldNotes.CurrentSnapshot;
        if (ViewActivity.TxtFieldNotesSummary is not null)
            ViewActivity.TxtFieldNotesSummary.Text = snap.SummaryText;
        if (ViewActivity.GridFieldNotes is not null &&
            !ReferenceEquals(ViewActivity.GridFieldNotes.ItemsSource, snap.Notes))
        {
            ViewActivity.GridFieldNotes.ItemsSource = snap.Notes;
        }
    }

    internal void BtnAddFieldNote_Click(object sender, RoutedEventArgs e) =>
        RunUi("Add Field Note", () =>
        {
            string text = ViewActivity.TxtNewFieldNote?.Text ?? "";
            var (ok, _, msg) = _fieldNotes.AddNote(text);
            if (ok && ViewActivity.TxtNewFieldNote is not null)
                ViewActivity.TxtNewFieldNote.Text = "";
            SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
        });

    internal void BtnDeleteFieldNote_Click(object sender, RoutedEventArgs e) =>
        RunUi("Delete Field Note", () =>
        {
            if (ViewActivity.GridFieldNotes?.SelectedItem is FieldNoteItem item &&
                _fieldNotes.DeleteNote(item.Id))
            {
                SetStatusBarMessage("✓ Field note removed.");
            }
        });

    internal void ApplyGalnetPlayerToUi()
    {
        var snap = _galnetPlayer.CurrentSnapshot;
        if (ViewActivity.TxtGalnetNowPlaying is not null)
            ViewActivity.TxtGalnetNowPlaying.Text = snap.SummaryText;
    }

    internal void BtnGalnetPrev_Click(object sender, RoutedEventArgs e)
    {
        var (_, msg) = _galnetPlayer.Previous();
        SetStatusBarMessage(msg);
    }

    internal void BtnGalnetPause_Click(object sender, RoutedEventArgs e)
    {
        var (_, msg) = _galnetPlayer.TogglePause();
        SetStatusBarMessage(msg);
    }

    internal void BtnGalnetNext_Click(object sender, RoutedEventArgs e)
    {
        var (_, msg) = _galnetPlayer.Next();
        SetStatusBarMessage(msg);
    }

    internal void ApplySoundboardToUi()
    {
        var snap = _cockpitSoundboard.CurrentSnapshot;
        if (ViewActivity.ChkCockpitSoundboard is not null)
            ViewActivity.ChkCockpitSoundboard.IsChecked = snap.Enabled;
    }

    internal void ChkCockpitSoundboard_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = ViewActivity.ChkCockpitSoundboard?.IsChecked == true;
        _cockpitSoundboard.SetEnabled(enabled);
    }

    internal void BtnPreviewSoundboardCue_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string cueId)
            _cockpitSoundboard.PreviewCue(cueId);
    }

    internal void ApplyMaterialCheatsheetToUi()
    {
        if (ViewInventory.GridMaterialCheatsheet is null)
            return;

        string query = ViewInventory.TxtCheatsheetSearch?.Text ?? "";
        string category = (ViewInventory.CmbCheatsheetCategory?.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        ViewInventory.GridMaterialCheatsheet.ItemsSource = MaterialFarmingCatalog.Search(query, category);
    }

    internal void CheatsheetFilter_Changed(object sender, EventArgs e) => ApplyMaterialCheatsheetToUi();

    internal void BtnCopyCheatsheetSystem_Click(object sender, RoutedEventArgs e) =>
        RunUi("Copy Farming System", () =>
        {
            var item = ViewInventory.GridMaterialCheatsheet?.SelectedItem as MaterialFarmingEntry
                ?? (ViewInventory.GridMaterialCheatsheet?.ItemsSource as IEnumerable<MaterialFarmingEntry>)?.FirstOrDefault();
            if (item is null || string.IsNullOrWhiteSpace(item.ReferenceSystem))
                return;

            if (TrySetClipboardText(item.ReferenceSystem))
                SetStatusBarMessage($"📋 Copied farming system: {item.ReferenceSystem} ({item.DisplayName})");
            else
                SetStatusBarMessage($"⚠ {DetailPopupTranslations.ForLanguage(_uiLanguage)["detailCopyFailed"]}");
        });
}
