// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/MainWindow/MainWindow.TacticalAndUtilities.cs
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
            var hideLoc = GetDesktopPrivacyFlags().HideLocation;
            var snap = EmergencyRescueService.BuildSnapshot(GetDesktopSanitizedState(), _canopyBreach.GetSnapshot(hideLoc));
            if (TrySetClipboardText(snap.FuelRatsText))
                SetStatusBarMessage($"🐀 {SettingsTranslations.ForLanguage(_uiLanguage)["statusFuelRatsCopied"]}");
        });

    internal void BtnCopyHullSeals_Click(object sender, RoutedEventArgs e) =>
        RunUi("Copy Hull Seals Report", () =>
        {
            var hideLoc = GetDesktopPrivacyFlags().HideLocation;
            var snap = EmergencyRescueService.BuildSnapshot(GetDesktopSanitizedState(), _canopyBreach.GetSnapshot(hideLoc));
            if (TrySetClipboardText(snap.HullSealsText))
                SetStatusBarMessage($"🦭 {SettingsTranslations.ForLanguage(_uiLanguage)["statusHullSealsCopied"]}");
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
            BeginUiDispatch(() =>
            {
                bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
                UpdateEmergencyRescueAndCanopyUi(GetDesktopSanitizedState(), _canopyBreach.GetSnapshot(hideLocation));
            });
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
            bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
            if (!hideLocation && !IsRedactedText(sys) && TrySetClipboardText(sys))
                SetStatusBarMessage($"🔧 {string.Format(UiCulture, SettingsTranslations.ForLanguage(_uiLanguage)["statusRepairSystemCopiedFmt"], sys)}");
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
        string presetLabel = _bindingsService.UsingDefaultBindings
            ? DeckTranslations.ForLanguage(_uiLanguage)["defaultProfile"]
            : snap.ActivePresetName;
        sv.TxtBindsVaultStatus.Text = string.Format(
            UiCulture,
            SettingsTranslations.ForLanguage(_uiLanguage)["bindsVaultStatusFmt"],
            presetLabel, snap.Profiles.Count, snap.BackupCount, snap.MaxBackups, snap.LastStatusMessage);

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
        lock (ConfigService.StateSyncRoot)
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
                SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["statusEnterProfileName"]}");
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
                SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["statusSelectBindsProfile"]}");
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
                SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["statusSelectBackupSnapshot"]}");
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
            lock (ConfigService.StateSyncRoot)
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
        bool changed;
        lock (ConfigService.StateSyncRoot)
        {
            changed = !string.Equals(_configService.Current.CustomGameLauncherPath, path, StringComparison.Ordinal);
            if (changed)
                _configService.Current.CustomGameLauncherPath = path;
        }
        if (changed)
        {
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
            Title = SettingsTranslations.ForLanguage(_uiLanguage)["dialogSelectLauncherExe"],
            Filter = "Executable (*.exe)|*.exe|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true)
        {
            sv.TxtCustomGameLauncherPath.Text = dialog.FileName;
            lock (ConfigService.StateSyncRoot)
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
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableHealthMiniStrip = sv.ChkEnableHealthMiniStrip.IsChecked == true;
        TrySaveConfig("Health Mini-Strip");
        _systemHealth.RefreshConfig();
    }

    internal void ChkEnableFrontierLatencyProbe_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _settingsView is not { } sv)
            return;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableFrontierLatencyProbe = sv.ChkEnableFrontierLatencyProbe.IsChecked == true;
        TrySaveConfig("Frontier Latency Probe");
        _systemHealth.RefreshConfig();
    }

    internal void BtnSampleHealthNow_Click(object sender, RoutedEventArgs e) =>
        ObserveBackgroundTask("Health Sample Refresh", _systemHealth.SampleNowAsync(forceNetworkProbe: true));

    internal void ApplyCarrierAnalyticsToUi()
    {
        bool privacyActive = _streamerPrivacy.IsActiveForSurface("desktop");
        var ps = _streamerPrivacy.GetSettings();
        bool hideLocation = privacyActive && ps.HideLocation;
        bool hideCarrier = privacyActive && ps.HideCarrier;
        bool hideCredits = privacyActive && ps.HideCredits;
        var upkeep = _carrierAnalytics.GetUpkeepForecast(hideCredits, hideCarrier);
        var market = _carrierAnalytics.GetMarketMonitor(hideLocation, hideCredits);

        if (ViewNavigation.TxtCarrierForecastSummary is not null)
        {
            ViewNavigation.TxtCarrierForecastSummary.Text = upkeep.SummaryText;
            ViewNavigation.TxtCarrierForecastSummary.SetResourceReference(
                TextBlock.ForegroundProperty,
                upkeep.IsLowRunwayWarning ? "HudDangerBrush" : "HudSecondaryBrush");
        }

        if (ViewNavigation.TxtCarrierJumpFuelEconomics is not null)
        {
            string tritCost = hideCredits
                ? StreamerPrivacyService.RedactedTag
                : $"~{upkeep.TritiumCostPerMaxJumpCredits:N0} CR";
            ViewNavigation.TxtCarrierJumpFuelEconomics.Text = upkeep.HasCarrier
                ? $"500 Ly Jump: {upkeep.TritiumPerMaxJumpTons:N0} t Tritium ({tritCost}) · Depot jumps: {upkeep.MaxJumpsWithDepotFuel}"
                : "---";
        }

        if (ViewNavigation.GridCarrierUpkeepServices is not null)
        {
            if (!ReferenceEquals(ViewNavigation.GridCarrierUpkeepServices.ItemsSource, upkeep.Services))
            {
                ViewNavigation.GridCarrierUpkeepServices.ItemsSource = upkeep.Services;
                RefreshNavigationDeckBadges();
            }
            ViewNavigation.GridCarrierUpkeepServices.Visibility = upkeep.Services.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        if (ViewNavigation.TxtCarrierOrdersSummary is not null)
            ViewNavigation.TxtCarrierOrdersSummary.Text = hideCarrier ? StreamerPrivacyService.RedactedTag : market.SummaryText;

        if (ViewNavigation.GridCarrierMarketOrders is not null)
        {
            if (hideCarrier)
            {
                ViewNavigation.GridCarrierMarketOrders.ItemsSource = Array.Empty<CarrierOrderMonitorItem>();
                ViewNavigation.GridCarrierMarketOrders.Visibility = Visibility.Collapsed;
            }
            else
            {
                if (!ReferenceEquals(ViewNavigation.GridCarrierMarketOrders.ItemsSource, market.Orders))
                    ViewNavigation.GridCarrierMarketOrders.ItemsSource = market.Orders;
                ViewNavigation.GridCarrierMarketOrders.Visibility = market.Orders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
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
        bool hideCredits = GetDesktopPrivacyFlags().HideCredits;
        if (TxtAxAlertBanner is not null)
        {
            TxtAxAlertBanner.Text = ax.ActiveAlertCue;
            TxtAxAlertBanner.Visibility = string.IsNullOrWhiteSpace(ax.ActiveAlertCue)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        if (TxtAxSummary is not null)
        {
            TxtAxSummary.Text = hideCredits && (ax.TotalKills > 0 || ax.TotalAxBonds > 0)
                ? $"{ax.TotalKills} AX kills · Bonds: {StreamerPrivacyService.RedactedTag}"
                : ax.SummaryText;
            TxtAxSummary.SetResourceReference(
                TextBlock.ForegroundProperty,
                (ax.CausticActive || ax.ShutdownFieldWarning) ? "HudDangerBrush" : "HudSecondaryBrush");
        }

        if (GridAxKills is not null)
        {
            var rows = hideCredits && ax.Breakdown.Count > 0
                ? ax.Breakdown.Select(static r => r with { Credits = 0, CreditsDisplay = StreamerPrivacyService.RedactedTag }).ToList()
                : ax.Breakdown;
            if (hideCredits || !ReferenceEquals(GridAxKills.ItemsSource, rows))
                GridAxKills.ItemsSource = rows;
            GridAxKills.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        _badgeAxKillsCount = ax.Breakdown.Count;
        _badgeAxAlert = ax.CausticActive || ax.ShutdownFieldWarning || !string.IsNullOrWhiteSpace(ax.ActiveAlertCue);
        RefreshCombatCompositeBadges();
    }

    internal void ApplySmugglingToUi()
    {
        bool hideLocation = _streamerPrivacy.IsActiveForSurface("desktop") && _streamerPrivacy.GetSettings().HideLocation;
        var sm = _smugglingAndRareGoods.GetSmugglingSnapshot(hideLocation);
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
        bool hideLocation = _streamerPrivacy.IsActiveForSurface("desktop") && _streamerPrivacy.GetSettings().HideLocation;
        var rg = _smugglingAndRareGoods.GetRareGoodsSnapshot(hideLocation);
        if (ViewInventory.TxtRareGoodsSummary is not null)
            ViewInventory.TxtRareGoodsSummary.Text = rg.SummaryText;

        if (ViewInventory.GridRareGoods is not null)
        {
            if (!ReferenceEquals(ViewInventory.GridRareGoods.ItemsSource, rg.Lots))
                ViewInventory.GridRareGoods.ItemsSource = rg.Lots;
            ViewInventory.GridRareGoods.Visibility = rg.Lots.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        ApplyNearbyRareGoodsToUi();
    }

    private string _lastNearbyRareSig = "";

    internal void ApplyNearbyRareGoodsToUi(bool force = false)
    {
        if (ViewInventory.GridNearbyRareGoods is null || ViewInventory.TxtNearbyRareStatus is null)
            return;

        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        if (ViewInventory.TxtNearbyRareSearch is not null)
            ViewInventory.TxtNearbyRareSearch.ToolTip = ops["rareFinderSearchPlaceholder"];

        bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
        if (hideLocation)
        {
            string privSig = $"{_uiLanguage}|PRIVACY";
            if (!force && string.Equals(privSig, _lastNearbyRareSig, StringComparison.Ordinal))
                return;
            _lastNearbyRareSig = privSig;
            ViewInventory.GridNearbyRareGoods.ItemsSource = Array.Empty<NearbyRareGoodResult>();
            ViewInventory.TxtNearbyRareStatus.Text = ops["rareFinderPrivacyHidden"];
            return;
        }

        var st = _fileWatcher.State;
        bool hasLivePos = RareGoodsFinderCatalog.HasValidStarPos(st.StarPos);
        string refSys = hasLivePos && HttpClientHeaderDefaults.IsValidSystemName(st.CurrentSystem)
            ? st.CurrentSystem.Trim()
            : "Sol";

        string query = (ViewInventory.TxtNearbyRareSearch?.Text ?? "").Trim();
        double maxLy = 150.0;
        if ((ViewInventory.CmbNearbyRareMaxLy?.SelectedItem as ComboBoxItem)?.Tag is string lyTag &&
            double.TryParse(lyTag, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsedLy))
        {
            maxLy = parsedLy;
        }
        int maxLs = 5000;
        if ((ViewInventory.CmbNearbyRareMaxLs?.SelectedItem as ComboBoxItem)?.Tag is string lsTag &&
            int.TryParse(lsTag, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsedLs))
        {
            maxLs = parsedLs;
        }
        bool largePad = ViewInventory.ChkNearbyRareLargePad?.IsChecked == true;
        bool excludePermit = ViewInventory.ChkNearbyRareExcludePermit?.IsChecked != false;
        bool excludeIllegal = ViewInventory.ChkNearbyRareExcludeIllegal?.IsChecked == true;

        string posKey = hasLivePos
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{st.StarPos![0]:0.0},{st.StarPos[1]:0.0},{st.StarPos[2]:0.0}")
            : "SOL";
        string sig = $"{_uiLanguage}|{posKey}|{refSys}|{query}|{maxLy}|{maxLs}|{largePad}|{excludePermit}|{excludeIllegal}";
        if (!force && string.Equals(sig, _lastNearbyRareSig, StringComparison.Ordinal))
            return;
        _lastNearbyRareSig = sig;

        var items = RareGoodsFinderCatalog.FindNearby(
            st.StarPos,
            maxDistanceLy: maxLy,
            requireLargePad: largePad,
            maxArrivalLs: maxLs,
            excludePermit: excludePermit,
            excludeIllegal: excludeIllegal,
            query: query,
            limit: 30);

        ViewInventory.GridNearbyRareGoods.ItemsSource = items;
        if (items.Count == 0)
        {
            ViewInventory.TxtNearbyRareStatus.Text = ops["rareFinderEmpty"];
        }
        else if (hasLivePos)
        {
            ViewInventory.TxtNearbyRareStatus.Text = string.Format(
                LanguageCatalog.GetCulture(_uiLanguage),
                ops["rareFinderStatusFromSystem"],
                items.Count,
                refSys);
        }
        else
        {
            ViewInventory.TxtNearbyRareStatus.Text = string.Format(
                LanguageCatalog.GetCulture(_uiLanguage),
                ops["rareFinderStatusFromSol"],
                items.Count);
        }
        RefreshInventoryDeckBadges();
    }

    internal void NearbyRareFilter_Changed(object sender, EventArgs e) => ApplyNearbyRareGoodsToUi(force: true);

    internal void BtnCopyNearbyRareSystem_Click(object sender, RoutedEventArgs e) => CopySelectedNearbyRareSystem();

    internal void GridNearbyRareGoods_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e) => CopySelectedNearbyRareSystem();

    private void CopySelectedNearbyRareSystem() =>
        RunUi("Copy Rare Goods System", () =>
        {
            if (GetDesktopPrivacyFlags().HideLocation)
                return;

            var item = ViewInventory.GridNearbyRareGoods?.SelectedItem as NearbyRareGoodResult
                ?? (ViewInventory.GridNearbyRareGoods?.ItemsSource as IEnumerable<NearbyRareGoodResult>)?.FirstOrDefault();
            if (item is null || string.IsNullOrWhiteSpace(item.SystemName))
                return;

            if (TrySetClipboardText(item.SystemName))
                SetStatusBarMessage($"📋 {item.SystemName} ({item.CommodityName} · {item.DistanceLyDisplay})");
            else
                SetStatusBarMessage($"⚠ {DetailPopupTranslations.ForLanguage(_uiLanguage)["detailCopyFailed"]}");
        });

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
        var privacy = GetDesktopPrivacyFlags();
        bool redactCmdr = privacy.HideLocation || privacy.HideTargetsAndCmdr;
        var snap = _commanderProfiles.CurrentSnapshot;
        if (ViewActivity.TxtMultiCmdrSummary is not null)
            ViewActivity.TxtMultiCmdrSummary.Text = redactCmdr ? StreamerPrivacyService.RedactedTag : snap.SummaryText;

        if (ViewActivity.CmbCommanderProfile is { } cmb)
        {
            _updatingMultiCmdrUi = true;
            try
            {
                if (redactCmdr)
                {
                    cmb.ItemsSource = snap.Profiles.Select((p, idx) => p with
                    {
                        CommanderName = $"CMDR #{idx + 1} {StreamerPrivacyService.RedactedTag}",
                        LastSystem = StreamerPrivacyService.RedactedTag
                    }).ToList();
                }
                else if (!ReferenceEquals(cmb.ItemsSource, snap.Profiles))
                {
                    cmb.ItemsSource = snap.Profiles;
                }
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
                var p = GetDesktopPrivacyFlags();
                SetStatusBarMessage(p.HideTargetsAndCmdr || p.HideLocation
                    ? $"✓ {StreamerPrivacyService.RedactedTag}"
                    : $"✓ {snap.SummaryText}");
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
                var p = GetDesktopPrivacyFlags();
                string displayMsg = ok && (p.HideTargetsAndCmdr || p.HideLocation)
                    ? StreamerPrivacyService.RedactedTag
                    : msg;
                SetStatusBarMessage(ok ? $"✓ {displayMsg}" : $"⚠ {displayMsg}");
            }
        });

    internal void ApplyFieldNotesToUi()
    {
        var privacy = GetDesktopPrivacyFlags();
        bool redactNotes = privacy.HideLocation || privacy.HideCarrier || privacy.HideTargetsAndCmdr;
        var snap = _fieldNotes.CurrentSnapshot;
        if (ViewActivity.TxtFieldNotesSummary is not null)
            ViewActivity.TxtFieldNotesSummary.Text = redactNotes ? StreamerPrivacyService.RedactedTag : snap.SummaryText;
        if (ViewActivity.GridFieldNotes is not null)
        {
            if (redactNotes)
            {
                ViewActivity.GridFieldNotes.ItemsSource = Array.Empty<FieldNoteItem>();
            }
            else if (!ReferenceEquals(ViewActivity.GridFieldNotes.ItemsSource, snap.Notes))
            {
                ViewActivity.GridFieldNotes.ItemsSource = snap.Notes;
            }
        }
    }

    internal void BtnAddFieldNote_Click(object sender, RoutedEventArgs e) =>
        RunUi("Add Field Note", () =>
        {
            string text = ViewActivity.TxtNewFieldNote?.Text ?? "";
            var privacy = GetDesktopPrivacyFlags();
            bool redactNotes = privacy.HideLocation || privacy.HideCarrier || privacy.HideTargetsAndCmdr;
            var (ok, _, msg) = _fieldNotes.AddNote(text, hideSensitiveLocation: privacy.HideLocation);
            if (ok && ViewActivity.TxtNewFieldNote is not null)
                ViewActivity.TxtNewFieldNote.Text = "";
            SetStatusBarMessage(ok ? (redactNotes ? $"✓ {SettingsTranslations.ForLanguage(_uiLanguage)["statusNoteSaved"]}" : $"✓ {msg}") : $"⚠ {msg}");
            RefreshOperationsAndActivityDeckBadges();
        });

    internal void BtnDeleteFieldNote_Click(object sender, RoutedEventArgs e) =>
        RunUi("Delete Field Note", () =>
        {
            if (ViewActivity.GridFieldNotes?.SelectedItem is FieldNoteItem item &&
                _fieldNotes.DeleteNote(item.Id))
            {
                SetStatusBarMessage($"✓ {SettingsTranslations.ForLanguage(_uiLanguage)["statusFieldNoteRemoved"]}");
                RefreshOperationsAndActivityDeckBadges();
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
        RefreshInventoryDeckBadges();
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
                SetStatusBarMessage($"📋 {string.Format(UiCulture, SettingsTranslations.ForLanguage(_uiLanguage)["statusFarmingSystemCopiedFmt"], item.ReferenceSystem, item.DisplayName)}");
            else
                SetStatusBarMessage($"⚠ {DetailPopupTranslations.ForLanguage(_uiLanguage)["detailCopyFailed"]}");
        });

    private NotorietySnapshot? _lastNotorietySnap;
    private string _lastNotorietyLang = "";
    private SlfCrewSnapshot? _lastSlfCrewSnap;
    private string _lastSlfCrewLang = "";
    private bool _lastSlfCrewHideCredits;
    private CombatPostMortemSnapshot? _lastPostMortemSnap;
    private string _lastPostMortemLang = "";
    private bool _lastPostMortemHideLoc;
    private bool _lastPostMortemHideTargets;
    private bool _lastPostMortemHideCredits;
    private AfkGuardianSnapshot? _lastAfkGuardianSnap;
    private string _lastAfkGuardianLang = "";
    private CadetTutorSnapshot? _lastCadetTutorSnap;
    private string _lastCadetTutorLang = "";
    private CqcTrackerSnapshot? _lastCqcTrackerSnap;
    private string _lastCqcTrackerLang = "";
    private bool _lastCqcTrackerHideCredits;
    private string _lastNotorietyUiSig = "";
    private string _lastSlfCrewUiSig = "";
    private string _lastPostMortemUiSig = "";
    private string _lastAfkGuardianUiSig = "";
    private string _lastCadetTutorUiSig = "";
    private string _lastCqcTrackerUiSig = "";

    private void UpdateNotorietyUi()
    {
        if (TxtNotorietySummary is null || TxtNotorietyBadge is null)
            return;
        var snap = _notorietyTracker.GetSnapshot(_uiLanguage);
        if (ReferenceEquals(snap, _lastNotorietySnap) && string.Equals(_uiLanguage, _lastNotorietyLang, StringComparison.Ordinal))
            return;
        _lastNotorietySnap = snap;
        _lastNotorietyLang = _uiLanguage;
        string sig = $"{_uiLanguage}|{snap.Summary}|{snap.StatusBadge}|{snap.CanUseInterstellarFactors}";
        if (string.Equals(sig, _lastNotorietyUiSig, StringComparison.Ordinal))
            return;
        _lastNotorietyUiSig = sig;
        TxtNotorietySummary.Text = snap.Summary;
        TxtNotorietyBadge.Text = snap.StatusBadge;
        TxtNotorietyBadge.SetResourceReference(
            TextBlock.ForegroundProperty,
            snap.CanUseInterstellarFactors ? "HudOkBrush" : "HudDangerBrush");
        _badgeNotorietyLevel = snap.NotorietyLevel;
        RefreshCombatCompositeBadges();
    }

    private void UpdateSlfCrewUi()
    {
        if (GridSlfCrew is null || TxtSlfCrewSummary is null)
            return;
        bool hideCredits = GetDesktopPrivacyFlags().HideCredits;
        var snap = _slfCrewTracker.GetSnapshot(_uiLanguage, hideCredits: hideCredits);
        if (ReferenceEquals(snap, _lastSlfCrewSnap) &&
            string.Equals(_uiLanguage, _lastSlfCrewLang, StringComparison.Ordinal) &&
            hideCredits == _lastSlfCrewHideCredits)
            return;
        _lastSlfCrewSnap = snap;
        _lastSlfCrewLang = _uiLanguage;
        _lastSlfCrewHideCredits = hideCredits;
        string sig = $"{_uiLanguage}|{(hideCredits ? 1 : 0)}|{snap.ActivePilotSummary}|{snap.WarningBanner}|{snap.UndockWithoutPilotWarning}|{snap.CrewMembers.Count}";
        if (string.Equals(sig, _lastSlfCrewUiSig, StringComparison.Ordinal))
            return;
        _lastSlfCrewUiSig = sig;
        TxtSlfCrewSummary.Text = snap.ActivePilotSummary;
        if (TxtSlfCrewWarning is not null)
        {
            TxtSlfCrewWarning.Text = snap.WarningBanner;
            TxtSlfCrewWarning.Visibility = snap.UndockWithoutPilotWarning ? Visibility.Visible : Visibility.Collapsed;
        }
        GridSlfCrew.ItemsSource = snap.CrewMembers;
        _badgeSlfCrewCount = snap.CrewMembers.Count;
        _badgeSlfWarning = snap.UndockWithoutPilotWarning;
        RefreshCombatCompositeBadges();
    }

    private void BtnNotorietyDec_Click(object sender, RoutedEventArgs e) => _notorietyTracker.AdjustNotoriety(-1);

    private void BtnNotorietyInc_Click(object sender, RoutedEventArgs e) => _notorietyTracker.AdjustNotoriety(1);

    private void BtnNotorietyReset_Click(object sender, RoutedEventArgs e) => _notorietyTracker.ResetNotoriety();

    private void BtnFindInterstellarFactors_Click(object sender, RoutedEventArgs e)
    {
        SwitchView(2);
        var spanshBtn = SectionNavigationItems.Children
            .OfType<System.Windows.Controls.Button>()
            .FirstOrDefault(b => ReferenceEquals(b.Tag, ViewNavigation.NavigationSpanshServicesSection));
        if (spanshBtn is not null)
            SectionNavigationButton_Click(spanshBtn, new RoutedEventArgs());
        ExecuteSpanshServiceFromAi("interstellar_factors");
    }

    private async void BtnAuditSlfCrewHistory_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Audit SLF Crew History", async () =>
        {
            if (BtnAuditSlfCrewHistory is not null)
                BtnAuditSlfCrewHistory.IsEnabled = false;
            try
            {
                string startFid = _commanderProfiles.ActiveFid;
                await _slfCrewTracker.AuditHistoricalJournalsAsync(
                    _configService.Current.JournalFolderPath,
                    startFid,
                    ct: _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted ||
                    !string.Equals(startFid, _commanderProfiles.ActiveFid, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                _lastSlfCrewSnap = null;
                _lastSlfCrewUiSig = "";
                UpdateSlfCrewUi();
                SetStatusBarMessage(OperationsTranslations.ForLanguage(_uiLanguage)["slfCrewAuditDoneToast"]);
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && BtnAuditSlfCrewHistory is not null)
                    BtnAuditSlfCrewHistory.IsEnabled = true;
            }
        });

    private void UpdateCombatPostMortemUi()
    {
        if (GridPostMortemTimeline is null || TxtPostMortemSummary is null)
            return;

        var privacy = GetDesktopPrivacyFlags();
        bool hideLocation = privacy.HideLocation;
        bool hideTargets = privacy.HideTargetsAndCmdr;
        bool hideCredits = privacy.HideCredits;
        var snap = _combatPostMortem.GetSnapshot(
            hideSensitiveLocation: hideLocation,
            language: _uiLanguage,
            hideTargetsAndCmdr: hideTargets,
            hideCredits: hideCredits);
        if (ReferenceEquals(snap, _lastPostMortemSnap) &&
            string.Equals(_uiLanguage, _lastPostMortemLang, StringComparison.Ordinal) &&
            hideLocation == _lastPostMortemHideLoc &&
            hideTargets == _lastPostMortemHideTargets &&
            hideCredits == _lastPostMortemHideCredits)
            return;
        _lastPostMortemSnap = snap;
        _lastPostMortemLang = _uiLanguage;
        _lastPostMortemHideLoc = hideLocation;
        _lastPostMortemHideTargets = hideTargets;
        _lastPostMortemHideCredits = hideCredits;
        string sig = $"{_uiLanguage}|{(hideLocation ? 1 : 0)}|{(hideTargets ? 1 : 0)}|{(hideCredits ? 1 : 0)}|{snap.Summary}|{snap.LatestReport?.TimestampDisplay}|{snap.LatestReport?.Timeline.Count ?? 0}";
        if (string.Equals(sig, _lastPostMortemUiSig, StringComparison.Ordinal))
            return;
        _lastPostMortemUiSig = sig;
        TxtPostMortemSummary.Text = snap.Summary;

        if (snap.LatestReport is { } rep)
        {
            if (TxtPostMortemDetails is not null)
            {
                string red = StreamerPrivacyService.RedactedTag;
                string rebuyStr = hideCredits ? red : rep.RebuyCostCredits.ToString("N0", UiCulture);
                string cartoStr = hideCredits ? red : rep.LostCartographyCredits.ToString("N0", UiCulture);
                string exoStr = hideCredits ? red : rep.LostExobiologyCredits.ToString("N0", UiCulture);
                string bountyStr = hideCredits ? red : rep.LostBountiesCredits.ToString("N0", UiCulture);
                TxtPostMortemDetails.Text = string.Format(
                    UiCulture,
                    OperationsTranslations.ForLanguage(_uiLanguage)["postMortemDetailsFmt"],
                    rep.TimestampDisplay,
                    rep.LocationShipDisplay,
                    rebuyStr,
                    cartoStr,
                    exoStr,
                    bountyStr);
                TxtPostMortemDetails.Visibility = Visibility.Visible;
            }
            if (TxtPostMortemModules is not null)
            {
                string mods = rep.FailedModulesOrder.Count > 0
                    ? rep.FailedModulesDisplay
                    : (OperationsTranslations.ForLanguage(_uiLanguage).TryGetValue("postMortemNoModules", out var nm) ? nm : "No degraded modules recorded");
                TxtPostMortemModules.Text = mods;
                TxtPostMortemModules.Visibility = Visibility.Visible;
            }
            GridPostMortemTimeline.ItemsSource = rep.Timeline;
            _badgePostMortemHasReport = true;
            _badgePostMortemCount = rep.Timeline.Count;
        }
        else
        {
            if (TxtPostMortemDetails is not null)
            {
                TxtPostMortemDetails.Text = "";
                TxtPostMortemDetails.Visibility = Visibility.Collapsed;
            }
            if (TxtPostMortemModules is not null)
            {
                TxtPostMortemModules.Text = "";
                TxtPostMortemModules.Visibility = Visibility.Collapsed;
            }
            GridPostMortemTimeline.ItemsSource = Array.Empty<CombatTimelineEntry>();
            _badgePostMortemHasReport = false;
            _badgePostMortemCount = 0;
        }
        RefreshCombatCompositeBadges();
    }

    private void BtnClearCombatPostMortem_Click(object sender, RoutedEventArgs e)
    {
        _combatPostMortem.ClearHistory();
        _lastPostMortemSnap = null;
        _lastPostMortemUiSig = "";
        UpdateCombatPostMortemUi();
        SetStatusBarMessage(OperationsTranslations.ForLanguage(_uiLanguage)["postMortemClearToast"]);
    }

    private void UpdateAfkGuardianUi()
    {
        if (TxtAfkGuardianSummary is null || TxtAfkGuardianBadge is null)
            return;

        var snap = _afkGuardian.GetSnapshot(_uiLanguage);
        if (ReferenceEquals(snap, _lastAfkGuardianSnap) && string.Equals(_uiLanguage, _lastAfkGuardianLang, StringComparison.Ordinal))
            return;
        _lastAfkGuardianSnap = snap;
        _lastAfkGuardianLang = _uiLanguage;
        string sig = $"{_uiLanguage}|{snap.StatusBadge}|{snap.AlarmActive}|{snap.Enabled}|{snap.Summary}|{snap.TriggeredReasons.Count}";
        if (string.Equals(sig, _lastAfkGuardianUiSig, StringComparison.Ordinal))
            return;
        _lastAfkGuardianUiSig = sig;
        TxtAfkGuardianBadge.Text = snap.StatusBadge;
        TxtAfkGuardianBadge.SetResourceReference(
            TextBlock.ForegroundProperty,
            snap.AlarmActive ? "HudDangerBrush" : (snap.Enabled ? "HudOkBrush" : "HudSecondaryBrush"));
        TxtAfkGuardianSummary.Text = snap.Summary;

        if (BtnAcknowledgeAfkAlarm is not null)
            BtnAcknowledgeAfkAlarm.Visibility = snap.AlarmActive ? Visibility.Visible : Visibility.Collapsed;

        if (TxtAfkGuardianReasons is not null)
        {
            if (snap.TriggeredReasons.Count > 0)
            {
                TxtAfkGuardianReasons.Text = string.Join(" · ", snap.TriggeredReasons);
                TxtAfkGuardianReasons.Visibility = Visibility.Visible;
            }
            else
            {
                TxtAfkGuardianReasons.Text = "";
                TxtAfkGuardianReasons.Visibility = Visibility.Collapsed;
            }
        }
        _badgeAfkAlarm = snap.AlarmActive;
        _badgeAfkEnabled = snap.Enabled;
        RefreshCombatCompositeBadges();
    }

    private void BtnToggleAfkGuardian_Click(object sender, RoutedEventArgs e)
    {
        _afkGuardian.ToggleEnabled();
        _lastAfkGuardianSnap = null;
        _lastAfkGuardianUiSig = "";
        UpdateAfkGuardianUi();
    }

    private void BtnAcknowledgeAfkAlarm_Click(object sender, RoutedEventArgs e)
    {
        _afkGuardian.AcknowledgeAlarm();
        _lastAfkGuardianSnap = null;
        _lastAfkGuardianUiSig = "";
        UpdateAfkGuardianUi();
        SetStatusBarMessage(FlightTranslations.ForLanguage(_uiLanguage)["afkGuardianAckToast"]);
    }

    private void UpdateCadetTutorUi()
    {
        if (ViewActivity.TxtCadetSummary is null || ViewActivity.GridCadetTips is null)
            return;
        var snap = _cadetTutor.GetSnapshot(_uiLanguage);
        if (ReferenceEquals(snap, _lastCadetTutorSnap) && string.Equals(_uiLanguage, _lastCadetTutorLang, StringComparison.Ordinal))
            return;
        _lastCadetTutorSnap = snap;
        _lastCadetTutorLang = _uiLanguage;
        string sig = $"{_uiLanguage}|{snap.Enabled}|{snap.SpeakTts}|{snap.Summary}|{snap.LatestTipTitle}|{snap.RecentTips.Count}";
        if (string.Equals(sig, _lastCadetTutorUiSig, StringComparison.Ordinal))
            return;
        _lastCadetTutorUiSig = sig;
        if (ViewActivity.ChkCadetTutorEnable is not null)
            ViewActivity.ChkCadetTutorEnable.IsChecked = snap.Enabled;
        if (ViewActivity.ChkCadetTutorSpeakTts is not null)
            ViewActivity.ChkCadetTutorSpeakTts.IsChecked = snap.SpeakTts;
        ViewActivity.TxtCadetSummary.Text = snap.Summary;
        if (ViewActivity.TxtCadetLatestTip is not null)
        {
            ViewActivity.TxtCadetLatestTip.Text = string.IsNullOrWhiteSpace(snap.LatestTipTitle)
                ? ""
                : $"{snap.LatestTipTitle}: {snap.LatestTipText}";
        }
        ViewActivity.GridCadetTips.ItemsSource = snap.RecentTips;
        RefreshOperationsAndActivityDeckBadges();
    }

    internal void ChkCadetTutorEnable_Click(object sender, RoutedEventArgs e)
    {
        _cadetTutor.SetSettings(enabled: ViewActivity.ChkCadetTutorEnable?.IsChecked == true);
        _lastCadetTutorSnap = null;
        _lastCadetTutorUiSig = "";
        UpdateCadetTutorUi();
    }

    internal void ChkCadetTutorSpeakTts_Click(object sender, RoutedEventArgs e)
    {
        _cadetTutor.SetSettings(speakTts: ViewActivity.ChkCadetTutorSpeakTts?.IsChecked == true);
    }

    internal void BtnResetCadetMilestones_Click(object sender, RoutedEventArgs e)
    {
        _cadetTutor.ResetMilestones();
        _lastCadetTutorSnap = null;
        _lastCadetTutorUiSig = "";
        UpdateCadetTutorUi();
        SetStatusBarMessage(OperationsTranslations.ForLanguage(_uiLanguage)["cadetResetToast"]);
    }

    private void UpdateCqcTrackerUi()
    {
        if (TxtCqcSummary is null || GridCqcMatches is null)
            return;
        bool hideCredits = GetDesktopPrivacyFlags().HideCredits;
        var snap = _cqcTracker.GetSnapshot(_uiLanguage, hideCredits: hideCredits);
        if (ReferenceEquals(snap, _lastCqcTrackerSnap) &&
            string.Equals(_uiLanguage, _lastCqcTrackerLang, StringComparison.Ordinal) &&
            hideCredits == _lastCqcTrackerHideCredits)
            return;
        _lastCqcTrackerSnap = snap;
        _lastCqcTrackerLang = _uiLanguage;
        _lastCqcTrackerHideCredits = hideCredits;
        string sig = $"{_uiLanguage}|{(hideCredits ? 1 : 0)}|{snap.Summary}|{snap.CreditsEarned}|{snap.TimePlayedDisplay}|{snap.SessionKills}|{snap.SessionDeaths}|{snap.InCqcSessionNow}|{snap.RecentMatches.Count}";
        if (string.Equals(sig, _lastCqcTrackerUiSig, StringComparison.Ordinal))
            return;
        _lastCqcTrackerUiSig = sig;
        TxtCqcSummary.Text = snap.Summary;
        if (TxtCqcDetails is not null)
        {
            var ops = OperationsTranslations.ForLanguage(_uiLanguage);
            string live = snap.InCqcSessionNow ? ops["cqcLiveArenaSuffix"] : "";
            string creditsVal = hideCredits ? StreamerPrivacyService.RedactedTag : snap.CreditsEarned.ToString("N0", UiCulture);
            TxtCqcDetails.Text = string.Format(UiCulture, ops["cqcDetailsFmt"], creditsVal, snap.TimePlayedDisplay, snap.SessionKills, snap.SessionDeaths) + live;
        }
        GridCqcMatches.ItemsSource = snap.RecentMatches;
        _badgeCqcMatchesCount = snap.RecentMatches.Count;
        RefreshCombatCompositeBadges();
    }

    private async void BtnAuditCqcHistory_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Audit CQC History", async () =>
        {
            if (BtnAuditCqcHistory is not null)
                BtnAuditCqcHistory.IsEnabled = false;
            try
            {
                string startFid = _commanderProfiles.ActiveFid;
                await _cqcTracker.AuditHistoricalCqcAsync(
                    _configService.Current.JournalFolderPath,
                    startFid,
                    _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted ||
                    !string.Equals(startFid, _commanderProfiles.ActiveFid, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                _lastCqcTrackerSnap = null;
                _lastCqcTrackerUiSig = "";
                UpdateCqcTrackerUi();
                SetStatusBarMessage(OperationsTranslations.ForLanguage(_uiLanguage)["cqcAuditDoneToast"]);
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && BtnAuditCqcHistory is not null)
                    BtnAuditCqcHistory.IsEnabled = true;
            }
        });

    private void BtnLogCqcMatch_Click(object sender, RoutedEventArgs e)
    {
        string map = (TxtCqcMapInput?.Text ?? "").Trim();
        _ = int.TryParse(TxtCqcKillsInput?.Text, out int kills);
        _ = int.TryParse(TxtCqcDeathsInput?.Text, out int deaths);
        bool won = ChkCqcWon?.IsChecked == true;
        _cqcTracker.AddManualMatch("CQC", string.IsNullOrWhiteSpace(map) ? "Arena Match" : map, kills, deaths, won);
        if (TxtCqcMapInput is not null) TxtCqcMapInput.Text = "";
        UpdateCqcTrackerUi();
    }
}
