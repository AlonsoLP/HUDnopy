// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/MainWindow/MainWindow.Spansh.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: UI handlers for Spansh route plotting, CSV import, trade, mining rings, services, and GalNet.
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
using HUDnopy.Localization;

namespace HUDnopy;

/// <summary>
/// UI handlers for Spansh route plotting, CSV import, trade, mining rings, services, and GalNet.
/// </summary>
public partial class MainWindow
{
    private long _spanshServicesSeq;
    private long _spanshRouteSeq;
    private long _spanshTradeSeq;
    private long _miningRingsSeq;
    private long _colonisationSeq;
    private long _galnetRefreshSeq;
    private System.Threading.CancellationTokenSource? _spanshServicesCts;
    private System.Threading.CancellationTokenSource? _spanshRouteCts;
    private System.Threading.CancellationTokenSource? _spanshTradeCts;
    private System.Threading.CancellationTokenSource? _miningRingsCts;
    private System.Threading.CancellationTokenSource? _colonisationCts;
    private System.Threading.CancellationTokenSource? _spanshBodiesCts;
    private System.Threading.CancellationTokenSource? _spanshCarriersCts;

    private System.Threading.CancellationToken ResetSpanshQueryToken(ref System.Threading.CancellationTokenSource? slot)
    {
        try { slot?.Cancel(); } catch { }
        try { slot?.Dispose(); } catch { }
        slot = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(_windowLifetimeCts.Token);
        return slot.Token;
    }

    private void CancelAllSpanshCts()
    {
        static void CancelSlot(ref System.Threading.CancellationTokenSource? slot)
        {
            try { slot?.Cancel(); } catch { }
            try { slot?.Dispose(); } catch { }
            slot = null;
        }
        CancelSlot(ref _spanshServicesCts);
        CancelSlot(ref _spanshRouteCts);
        CancelSlot(ref _spanshTradeCts);
        CancelSlot(ref _miningRingsCts);
        CancelSlot(ref _colonisationCts);
        CancelSlot(ref _spanshBodiesCts);
        CancelSlot(ref _spanshCarriersCts);
    }

    internal async void BtnSearchSpanshService_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Spansh Services", async () =>
        {
            if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string serviceKey)
                return;

            if (ViewNavigation.NavSpanshDeckTabs is not null && ViewNavigation.TabNavSpanshServices is not null)
                ViewNavigation.NavSpanshDeckTabs.SelectedItem = ViewNavigation.TabNavSpanshServices;

            long seq = Interlocked.Increment(ref _spanshServicesSeq);
            var ct = ResetSpanshQueryToken(ref _spanshServicesCts);
            var flight = FlightTranslations.ForLanguage(_uiLanguage);
            if (GetDesktopPrivacyFlags().HideLocation)
            {
                ViewNavigation.GridSpanshServices.ItemsSource = null;
                ViewNavigation.GridSpanshServices.Visibility = Visibility.Collapsed;
                ViewNavigation.TxtSpanshServicesStatus.Text = StreamerPrivacyService.RedactedTag;
                return;
            }
            ViewNavigation.TxtSpanshServicesStatus.Text = flight["spanshServicesSearching"];
            var state = _fileWatcher.State;
            try
            {
                var (success, results, message) = await _spanshSystemDataService.SearchNearestServicesAsync(
                    serviceKey,
                    state.CurrentSystem,
                    state.StarPos,
                    ct);
                if (seq != Volatile.Read(ref _spanshServicesSeq) || ct.IsCancellationRequested || _isExplicitExit)
                    return;

                if (success && results.Count > 0)
                {
                    ViewNavigation.GridSpanshServices.ItemsSource = results;
                    ViewNavigation.GridSpanshServices.Visibility = Visibility.Visible;
                    ViewNavigation.TxtSpanshServicesStatus.Text = string.Format(flight["spanshServicesFound"], results.Count);
                }
                else
                {
                    ViewNavigation.GridSpanshServices.ItemsSource = null;
                    ViewNavigation.GridSpanshServices.Visibility = Visibility.Collapsed;
                    ViewNavigation.TxtSpanshServicesStatus.Text = success ? flight["spanshServicesEmpty"] : message;
                }
                RefreshNavigationDeckBadges();
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer Spansh services query or shutdown
            }
        });

    internal void GridSpanshServices_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ViewNavigation.GridSpanshServices.SelectedItem is not SpanshServiceStationItem item || string.IsNullOrWhiteSpace(item.SystemName))
            return;
        CopySystemToClipboard(item.SystemName);
    }

    internal async void BtnRefreshGalnet_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("GalNet Refresh", async () =>
        {
            long seq = Interlocked.Increment(ref _galnetRefreshSeq);
            var ops = OperationsTranslations.ForLanguage(_uiLanguage);
            ViewActivity.TxtGalnetStatus.Text = ops["galnetLoading"];
            var (success, msg) = await _galnetService.RefreshAsync(_uiLanguage);
            if (seq != Volatile.Read(ref _galnetRefreshSeq) || _isExplicitExit || Dispatcher.HasShutdownStarted)
                return;
            if (success)
                RefreshGalnetUi();
            else if (!string.IsNullOrWhiteSpace(msg))
                ViewActivity.TxtGalnetStatus.Text = msg;
        });

    private void RefreshGalnetUi()
    {
        if (ViewActivity.GridGalnetArticles is null || ViewActivity.TxtGalnetStatus is null)
            return;

        var articles = _galnetService.Articles;
        ViewActivity.GridGalnetArticles.ItemsSource = articles;
        ViewActivity.TxtGalnetStatus.Text = string.Format(OperationsTranslations.ForLanguage(_uiLanguage)["galnetCount"], articles.Count);
        if (articles.Count > 0 && ViewActivity.GridGalnetArticles.SelectedItem is null)
            ViewActivity.GridGalnetArticles.SelectedIndex = 0;
    }

    internal void GridGalnetArticles_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewActivity.TxtGalnetBody is null)
            return;
        ViewActivity.TxtGalnetBody.Text = ViewActivity.GridGalnetArticles.SelectedItem is GalnetArticle article
            ? $"{article.Title}\n({article.DateDisplay})\n\n{article.Body}"
            : "";
    }

    internal void BtnSpeakGalnet_Click(object sender, RoutedEventArgs e)
    {
        if (ViewActivity.GridGalnetArticles.SelectedIndex >= 0)
            _galnetPlayer.Play(ViewActivity.GridGalnetArticles.SelectedIndex);
        else
            _galnetPlayer.Play();
    }

    internal void BtnStopGalnetSpeech_Click(object sender, RoutedEventArgs e)
    {
        _galnetPlayer.Stop();
    }

    internal async void BtnSearchSpanshItem_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Spansh Item Search", async () =>
        {
            string query = ViewNavigation.TxtSpanshItemQuery.Text.Trim();
            if (string.IsNullOrWhiteSpace(query))
                return;

            if (ViewNavigation.NavSpanshDeckTabs is not null && ViewNavigation.TabNavSpanshServices is not null)
                ViewNavigation.NavSpanshDeckTabs.SelectedItem = ViewNavigation.TabNavSpanshServices;

            long seq = Interlocked.Increment(ref _spanshServicesSeq);
            var ct = ResetSpanshQueryToken(ref _spanshServicesCts);
            bool isShip = (ViewNavigation.CmbSpanshItemType.SelectedItem as ComboBoxItem)?.Tag as string == "ship";
            bool lyr = ViewNavigation.ChkSpanshLyrDiscount.IsChecked == true;
            var flight = FlightTranslations.ForLanguage(_uiLanguage);
            if (GetDesktopPrivacyFlags().HideLocation)
            {
                ViewNavigation.GridSpanshServices.ItemsSource = null;
                ViewNavigation.GridSpanshServices.Visibility = Visibility.Collapsed;
                ViewNavigation.TxtSpanshServicesStatus.Text = StreamerPrivacyService.RedactedTag;
                return;
            }
            ViewNavigation.TxtSpanshServicesStatus.Text = flight["spanshServicesSearching"];

            var state = _fileWatcher.State;
            try
            {
                var (success, results, message) = await _spanshSystemDataService.SearchShipOrModuleAsync(
                    query, isShip, lyr, state.CurrentSystem, state.StarPos, ct);
                if (seq != Volatile.Read(ref _spanshServicesSeq) || ct.IsCancellationRequested || _isExplicitExit)
                    return;

                if (success && results.Count > 0)
                {
                    ViewNavigation.GridSpanshServices.ItemsSource = results;
                    ViewNavigation.GridSpanshServices.Visibility = Visibility.Visible;
                    ViewNavigation.TxtSpanshServicesStatus.Text = string.Format(flight["spanshServicesFound"], results.Count);
                }
                else
                {
                    ViewNavigation.GridSpanshServices.ItemsSource = null;
                    ViewNavigation.GridSpanshServices.Visibility = Visibility.Collapsed;
                    ViewNavigation.TxtSpanshServicesStatus.Text = success ? flight["spanshServicesEmpty"] : message;
                }
                RefreshNavigationDeckBadges();
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer Spansh item search or shutdown
            }
        });

    internal async void BtnPlotSpanshRoute_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Spansh Route", async () =>
        {
            if (ViewNavigation.NavRouteDeckTabs is not null && ViewNavigation.TabNavSpanshRoute is not null)
                ViewNavigation.NavRouteDeckTabs.SelectedItem = ViewNavigation.TabNavSpanshRoute;
            long seq = Interlocked.Increment(ref _spanshRouteSeq);
            var ct = ResetSpanshQueryToken(ref _spanshRouteCts);
            if (GetDesktopPrivacyFlags().HideLocation)
            {
                if (ViewNavigation.GridSpanshRoute is not null)
                {
                    ViewNavigation.GridSpanshRoute.ItemsSource = null;
                    ViewNavigation.GridSpanshRoute.Visibility = Visibility.Collapsed;
                }
                if (ViewNavigation.TxtSpanshRouteStatus is not null)
                    ViewNavigation.TxtSpanshRouteStatus.Text = StreamerPrivacyService.RedactedTag;
                return;
            }
            string mode = (ViewNavigation.CmbSpanshRouteMode.SelectedItem as ComboBoxItem)?.Tag as string ?? "neutron";
            string dest = ViewNavigation.TxtSpanshRouteDest.Text.Trim();
            double range = double.TryParse(
                ViewNavigation.TxtSpanshRouteRange.Text.Trim().Replace(',', '.'),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out double r) && double.IsFinite(r) && r > 0 ? r : 50.0;

            var state = _fileWatcher.State;
            long carrierUsed = state.Carrier?.Capacity is long cap && state.Carrier?.FreeSpace is long free
                ? Math.Max(0, cap - free)
                : Math.Max(0, state.Carrier?.Cargo ?? 0);

            var flight = FlightTranslations.ForLanguage(_uiLanguage);
            ViewNavigation.TxtSpanshRouteStatus.Text = flight["spanshRouteCalculating"];

            try
            {
                var (success, waypoints, message) = await _spanshSystemDataService.PlotSpanshRouteAsync(
                    mode, state.CurrentSystem, dest, range, carrierUsed, ct);
                if (seq != Volatile.Read(ref _spanshRouteSeq) || ct.IsCancellationRequested || _isExplicitExit)
                    return;

                if (success && waypoints.Count > 0)
                    ApplySpanshRouteWaypoints(waypoints);
                else
                    ViewNavigation.TxtSpanshRouteStatus.Text = GetDesktopPrivacyFlags().HideLocation
                        ? StreamerPrivacyService.RedactedTag
                        : message;
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer route plot or CSV import
            }
        });

    internal async void BtnImportSpanshCsv_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Spansh CSV Import", async () =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "Spansh CSV (*.csv)|*.csv|All files (*.*)|*.*"
            };
            if (dialog.ShowDialog(this) != true)
                return;

            long seq = Interlocked.Increment(ref _spanshRouteSeq);
            var ct = ResetSpanshQueryToken(ref _spanshRouteCts);
            var importBtn = sender as System.Windows.Controls.Button;
            if (importBtn is not null)
                importBtn.IsEnabled = false;
            try
            {
                string filePath = dialog.FileName;
                var waypoints = await Task.Run(() => SpanshSystemDataService.ParseSpanshCsvRoute(filePath), ct);
                if (seq != Volatile.Read(ref _spanshRouteSeq) || ct.IsCancellationRequested || _isExplicitExit)
                    return;

                if (waypoints.Count > 0)
                    ApplySpanshRouteWaypoints(waypoints);
                else
                    ViewNavigation.TxtSpanshRouteStatus.Text = FlightTranslations.ForLanguage(_uiLanguage)["spanshServicesEmpty"];
                if (ViewNavigation.NavRouteDeckTabs is not null && ViewNavigation.TabNavSpanshRoute is not null)
                    ViewNavigation.NavRouteDeckTabs.SelectedItem = ViewNavigation.TabNavSpanshRoute;
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer route operation or shutdown
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("Spansh", $"CSV route import failed: {ex.Message}");
                SetStatusBarMessage($"⚠️ {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && importBtn is not null)
                    importBtn.IsEnabled = true;
            }
        });

    private void ApplySpanshRouteWaypoints(List<SpanshRouteWaypoint> waypoints)
    {
        Interlocked.Increment(ref _spanshRouteSeq);
        _routeFeeder.LoadSpanshWaypoints(waypoints, "Spansh Route");
    }

    private void AdvanceSpanshRouteOnSystemChange(ShipState s)
    {
        if (!string.IsNullOrWhiteSpace(s.CurrentSystem))
            _routeFeeder.AdvanceForSystem(s.CurrentSystem, allowVoice: false);
    }

    internal void ApplyRouteFeederToUi(RouteFeederSnapshot snap)
    {
        _spanshRouteWaypoints = snap.Items.Select(static i => new SpanshRouteWaypoint(
            i.Index,
            i.SystemName,
            i.DistanceDisplay,
            i.Details,
            IsNeutron: i.IsNeutron,
            Completed: i.Completed,
            X: i.X,
            Y: i.Y,
            Z: i.Z,
            StarClass: i.StarClass)).ToList();

        if (ViewNavigation.ChkSpanshAutoCopy is not null &&
            ViewNavigation.ChkSpanshAutoCopy.IsChecked != snap.AutoCopyEnabled)
        {
            ViewNavigation.ChkSpanshAutoCopy.IsChecked = snap.AutoCopyEnabled;
        }
        if (ViewNavigation.ChkRouteFeederVoice is not null &&
            ViewNavigation.ChkRouteFeederVoice.IsChecked != snap.VoiceAnnounceEnabled)
        {
            ViewNavigation.ChkRouteFeederVoice.IsChecked = snap.VoiceAnnounceEnabled;
        }

        bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
        if (ViewNavigation.GridSpanshRoute is not null)
        {
            ViewNavigation.GridSpanshRoute.ItemsSource = hideLocation
                ? _spanshRouteWaypoints.Select(static (w, i) => w with { SystemName = $"Waypoint #{i + 1} {StreamerPrivacyService.RedactedTag}", X = null, Y = null, Z = null }).ToList()
                : _spanshRouteWaypoints;
            ViewNavigation.GridSpanshRoute.Visibility = _spanshRouteWaypoints.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        if (ViewNavigation.TxtSpanshRouteStatus is not null)
        {
            ViewNavigation.TxtSpanshRouteStatus.Text = hideLocation && snap.TotalCount > 0
                ? $"[{snap.CompletedCount}/{snap.TotalCount}] {StreamerPrivacyService.RedactedTag}"
                : (snap.TotalCount > 0
                    ? $"[{snap.CompletedCount}/{snap.TotalCount}] {snap.StatusMessage}" +
                      (string.IsNullOrWhiteSpace(snap.NextDetails) ? "" : $" · {snap.NextDetails}")
                    : snap.StatusMessage);
        }

        _webServer.SetActiveSpanshRoute(_spanshRouteWaypoints);
        UpdateRouteStarMapUi(GetDesktopSanitizedState());
        RefreshNavigationDeckBadges();
    }

    private void HandleRouteFeederClipboardCopy(string systemName)
    {
        if (string.IsNullOrWhiteSpace(systemName) ||
            string.Equals(_lastSpanshRouteAutoCopied, systemName, StringComparison.OrdinalIgnoreCase))
            return;

        if (TrySetClipboardText(systemName))
        {
            _lastSpanshRouteAutoCopied = systemName;
            string displaySys = GetDesktopPrivacyFlags().HideLocation ? StreamerPrivacyService.RedactedTag : systemName;
            string msg = string.Format(FlightTranslations.ForLanguage(_uiLanguage)["spanshRouteNextCopied"], displaySys);
            if (ViewNavigation.TxtSpanshRouteStatus is not null)
                ViewNavigation.TxtSpanshRouteStatus.Text = msg;
            SetStatusBarMessage(msg);
        }
    }

    internal void BtnPasteRouteList_Click(object sender, RoutedEventArgs e) =>
        RunUi("Paste Route List", () =>
        {
            if (!TryGetClipboardText(out string raw) || string.IsNullOrWhiteSpace(raw))
            {
                SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["statusClipboardNoRoute"]}");
                return;
            }
            var (ok, msg, _) = _routeFeeder.ImportRouteText(raw, "Clipboard Route");
            if (ok && ViewNavigation.NavRouteDeckTabs is not null && ViewNavigation.TabNavSpanshRoute is not null)
                ViewNavigation.NavRouteDeckTabs.SelectedItem = ViewNavigation.TabNavSpanshRoute;
            SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
        });

    internal void BtnRouteFeederPrev_Click(object sender, RoutedEventArgs e) =>
        RunUi("Route Feeder Previous", () =>
        {
            _lastSpanshRouteAutoCopied = "";
            _routeFeeder.StepPrevious();
        });

    internal void BtnRouteFeederCopyNext_Click(object sender, RoutedEventArgs e) =>
        RunUi("Route Feeder Copy Next", () =>
        {
            _lastSpanshRouteAutoCopied = "";
            _routeFeeder.RequestCopyCurrent();
        });

    internal void BtnRouteFeederSkip_Click(object sender, RoutedEventArgs e) =>
        RunUi("Route Feeder Skip", () =>
        {
            _lastSpanshRouteAutoCopied = "";
            _routeFeeder.StepNext();
        });

    internal void BtnRouteFeederClear_Click(object sender, RoutedEventArgs e) =>
        RunUi("Route Feeder Clear", () =>
        {
            _lastSpanshRouteAutoCopied = "";
            _routeFeeder.ClearRoute();
        });

    internal void ChkSpanshAutoCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        bool on = ViewNavigation.ChkSpanshAutoCopy?.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.RouteFeederAutoCopy = on;
        TrySaveConfig("Route Feeder Auto-Copy");
        _routeFeeder.RefreshConfig();
    }

    internal void ChkRouteFeederVoice_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        bool on = ViewNavigation.ChkRouteFeederVoice?.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.RouteFeederVoiceAnnounce = on;
        TrySaveConfig("Route Feeder Voice");
        _routeFeeder.RefreshConfig();
    }

    internal void GridSpanshRoute_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ViewNavigation.GridSpanshRoute.SelectedItem is not SpanshRouteWaypoint wp)
            return;
        CopySystemToClipboard(wp.SystemName);
    }

    internal async void BtnPlotSpanshTrade_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Spansh Trade", async () =>
        {
            long seq = Interlocked.Increment(ref _spanshTradeSeq);
            var ct = ResetSpanshQueryToken(ref _spanshTradeCts);
            var state = _fileWatcher.State;
            var ops = OperationsTranslations.ForLanguage(_uiLanguage);
            if (ViewInventory.InvMarketDeckTabs is not null)
                ViewInventory.InvMarketDeckTabs.SelectedIndex = 2;
            var tradePrivacy = GetDesktopPrivacyFlags();
            if (tradePrivacy.HideLocation || tradePrivacy.HideCredits)
            {
                ViewInventory.GridSpanshTrade.ItemsSource = null;
                ViewInventory.GridSpanshTrade.Visibility = Visibility.Collapsed;
                ViewInventory.TxtSpanshTradeStatus.Text = StreamerPrivacyService.RedactedTag;
                RefreshInventoryDeckBadges();
                return;
            }
            ViewInventory.TxtSpanshTradeStatus.Text = ops["spanshTradeSearching"];

            try
            {
                var (success, hops, message) = await _spanshSystemDataService.PlotTradeRouteAsync(
                    state.CurrentSystem,
                    state.StationName,
                    state.CargoCapacity,
                    state.Credits,
                    30,
                    requireLargePad: state.CargoCapacity >= 200,
                    ct: ct);
                if (seq != Volatile.Read(ref _spanshTradeSeq) || ct.IsCancellationRequested || _isExplicitExit)
                    return;

                if (success && hops.Count > 0)
                {
                    ViewInventory.GridSpanshTrade.ItemsSource = hops;
                    ViewInventory.GridSpanshTrade.Visibility = Visibility.Visible;
                    ViewInventory.TxtSpanshTradeStatus.Text = string.Format(ops["spanshTradeFound"], hops.Count);
                }
                else
                {
                    ViewInventory.GridSpanshTrade.ItemsSource = null;
                    ViewInventory.GridSpanshTrade.Visibility = Visibility.Collapsed;
                    ViewInventory.TxtSpanshTradeStatus.Text = success ? ops["spanshTradeEmpty"] : message;
                }
                RefreshInventoryDeckBadges();
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer trade plot
            }
        });

    internal void GridSpanshTrade_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ViewInventory.GridSpanshTrade.SelectedItem is not SpanshTradeHopItem hop)
            return;
        CopySystemToClipboard(hop.ToSystem);
    }

    internal async void BtnSearchMiningRings_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Spansh Mining", async () =>
        {
            long seq = Interlocked.Increment(ref _miningRingsSeq);
            var ct = ResetSpanshQueryToken(ref _miningRingsCts);
            if (ViewOperations.OpsMiningDeckTabs is not null)
                ViewOperations.OpsMiningDeckTabs.SelectedIndex = 1;
            string mineral = (ViewOperations.CmbSpanshMiningMineral.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Platinum";
            var ops = OperationsTranslations.ForLanguage(_uiLanguage);
            if (GetDesktopPrivacyFlags().HideLocation)
            {
                ViewOperations.GridSpanshMiningRings.ItemsSource = null;
                ViewOperations.GridSpanshMiningRings.Visibility = Visibility.Collapsed;
                ViewOperations.TxtSpanshMiningStatus.Text = StreamerPrivacyService.RedactedTag;
                RefreshOperationsAndActivityDeckBadges();
                return;
            }
            ViewOperations.TxtSpanshMiningStatus.Text = ops["spanshMiningSearching"];

            var state = _fileWatcher.State;
            try
            {
                var (success, results, message) = await _spanshSystemDataService.SearchMiningRingsAsync(
                    mineral, state.CurrentSystem, state.StarPos, ct: ct);
                if (seq != Volatile.Read(ref _miningRingsSeq) || ct.IsCancellationRequested || _isExplicitExit)
                    return;

                if (success && results.Count > 0)
                {
                    ViewOperations.GridSpanshMiningRings.ItemsSource = results;
                    ViewOperations.GridSpanshMiningRings.Visibility = Visibility.Visible;
                    ViewOperations.TxtSpanshMiningStatus.Text = string.Format(ops["spanshMiningFound"], results.Count, mineral);
                }
                else
                {
                    ViewOperations.GridSpanshMiningRings.ItemsSource = null;
                    ViewOperations.GridSpanshMiningRings.Visibility = Visibility.Collapsed;
                    ViewOperations.TxtSpanshMiningStatus.Text = success ? ops["spanshMiningEmpty"] : message;
                }
                RefreshOperationsAndActivityDeckBadges();
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer mining search
            }
        });

    internal void GridSpanshMiningRings_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ViewOperations.GridSpanshMiningRings.SelectedItem is not SpanshMiningRingItem ring)
            return;
        CopySystemToClipboard(ring.SystemName);
    }

    internal async void BtnFindColonisationSupplier_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Colonisation Supplier", async () =>
        {
            long seq = Interlocked.Increment(ref _colonisationSeq);
            var ct = ResetSpanshQueryToken(ref _colonisationCts);
            if (ViewOperations.OpsColonisationDeckTabs is not null)
                ViewOperations.OpsColonisationDeckTabs.SelectedIndex = 1;
            var state = _fileWatcher.State;
            var selected = ViewOperations.GridColonisationResources.SelectedItem as ColonisationResourceItem
                ?? state.Colonisation.Resources.FirstOrDefault(static r => r.RequiredAmount > r.ProvidedAmount);
            var ops = OperationsTranslations.ForLanguage(_uiLanguage);
            if (GetDesktopPrivacyFlags().HideLocation)
            {
                ViewOperations.GridColonisationSuppliers.ItemsSource = null;
                ViewOperations.GridColonisationSuppliers.Visibility = Visibility.Collapsed;
                ViewOperations.TxtColonisationSupplierStatus.Text = StreamerPrivacyService.RedactedTag;
                ViewOperations.TxtColonisationSupplierStatus.Visibility = Visibility.Visible;
                return;
            }

            if (selected is null)
            {
                ViewOperations.TxtColonisationSupplierStatus.Text = ops["colonisationNoPending"];
                ViewOperations.TxtColonisationSupplierStatus.Visibility = Visibility.Visible;
                return;
            }

            long remaining = Math.Max(1, selected.RequiredAmount - selected.ProvidedAmount);
            ViewOperations.TxtColonisationSupplierStatus.Text = string.Format(ops["colonisationSearching"], selected.DisplayName);
            ViewOperations.TxtColonisationSupplierStatus.Visibility = Visibility.Visible;

            try
            {
                var (success, results, message) = await _spanshSystemDataService.SearchCommoditySupplierAsync(
                    selected.DisplayName,
                    Math.Min(remaining, 500),
                    requireLargePad: true,
                    state.CurrentSystem,
                    state.StarPos,
                    ct);
                if (seq != Volatile.Read(ref _colonisationSeq) || ct.IsCancellationRequested || _isExplicitExit)
                    return;

                if (success && results.Count > 0)
                {
                    ViewOperations.GridColonisationSuppliers.ItemsSource = results;
                    ViewOperations.GridColonisationSuppliers.Visibility = Visibility.Visible;
                    ViewOperations.TxtColonisationSupplierStatus.Text = string.Format(ops["colonisationSuppliersFound"], selected.DisplayName, results.Count);
                }
                else
                {
                    ViewOperations.GridColonisationSuppliers.ItemsSource = null;
                    ViewOperations.GridColonisationSuppliers.Visibility = Visibility.Collapsed;
                    ViewOperations.TxtColonisationSupplierStatus.Text = success ? ops["spanshTradeEmpty"] : message;
                }
                RefreshOperationsAndActivityDeckBadges();
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer supplier search
            }
        });

    internal void GridColonisationSuppliers_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ViewOperations.GridColonisationSuppliers.SelectedItem is not SpanshServiceStationItem item)
            return;
        CopySystemToClipboard(item.SystemName);
    }

    private void CopySystemToClipboard(string systemName)
    {
        if (IsRedactedText(systemName))
            return;
        if (TrySetClipboardText(systemName))
        {
            string displaySys = GetDesktopPrivacyFlags().HideLocation ? StreamerPrivacyService.RedactedTag : systemName;
            SetStatusBarMessage(string.Format(FlightTranslations.ForLanguage(_uiLanguage)["systemCopied"], displaySys));
        }
    }

    /// <summary>
    /// Executes a Spansh route plot requested directly by the COVAS AI Copilot.
    /// </summary>
    private void ExecuteSpanshRouteFromAi(string mode, string destination)
    {
        if (ViewNavigation.CmbSpanshRouteMode is null || ViewNavigation.TxtSpanshRouteDest is null)
            return;
        var match = ViewNavigation.CmbSpanshRouteMode.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(i => string.Equals(i.Tag as string, mode, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
            ViewNavigation.CmbSpanshRouteMode.SelectedItem = match;
        else
            ViewNavigation.CmbSpanshRouteMode.SelectedValue = mode;
        ViewNavigation.TxtSpanshRouteDest.Text = destination;
        BtnPlotSpanshRoute_Click(this, new RoutedEventArgs());
    }

    /// <summary>
    /// Executes a Spansh nearest-service search requested directly by the COVAS AI Copilot.
    /// </summary>
    private void ExecuteSpanshServiceFromAi(string serviceKey)
    {
        if (string.IsNullOrWhiteSpace(serviceKey))
            return;
        BtnSearchSpanshService_Click(new System.Windows.Controls.Button { Tag = serviceKey }, new RoutedEventArgs());
    }

    private bool IsGalpediaTargetRedacted(string? stationName)
    {
        var privacy = GetDesktopPrivacyFlags();
        if (privacy.HideLocation)
            return true;
        return privacy.HideCarrier && !string.IsNullOrWhiteSpace(stationName) && GalpediaService.IsFleetCarrierName(stationName);
    }

    private void RefreshGalpediaUi()
    {
        if (ViewNavigation.TxtGalpediaSummary is null || ViewNavigation.TxtGalpediaHeading is null)
            return;

        var fl = FlightTranslations.ForLanguage(_uiLanguage);
        var entry = _galpedia.CurrentEntry;

        if (_galpedia.IsLoading)
        {
            string target = !string.IsNullOrWhiteSpace(ViewNavigation.TxtGalpediaSearch?.Text)
                ? ViewNavigation.TxtGalpediaSearch.Text.Trim()
                : _fileWatcher.State.StationName;
            bool hideLoadingTarget = IsGalpediaTargetRedacted(target);
            ViewNavigation.TxtGalpediaHeading.Visibility = Visibility.Collapsed;
            ViewNavigation.TxtGalpediaSummary.Text = string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                fl["galpediaLoading"],
                hideLoadingTarget ? StreamerPrivacyService.RedactedTag : (string.IsNullOrWhiteSpace(target) ? "..." : target));
            if (ViewNavigation.BtnOpenGalpediaWiki is not null)
                ViewNavigation.BtnOpenGalpediaWiki.Visibility = Visibility.Collapsed;
            return;
        }

        if (entry is null || string.IsNullOrWhiteSpace(entry.StationName))
        {
            ViewNavigation.TxtGalpediaHeading.Visibility = Visibility.Collapsed;
            ViewNavigation.TxtGalpediaSummary.Text = fl["galpediaEmpty"];
            if (ViewNavigation.BtnOpenGalpediaWiki is not null)
                ViewNavigation.BtnOpenGalpediaWiki.Visibility = Visibility.Collapsed;
            return;
        }

        if (IsGalpediaTargetRedacted(entry.StationName))
        {
            ViewNavigation.TxtGalpediaHeading.Text = StreamerPrivacyService.RedactedTag;
            ViewNavigation.TxtGalpediaHeading.Visibility = Visibility.Visible;
            ViewNavigation.TxtGalpediaSummary.Text = StreamerPrivacyService.RedactedTag;
            if (ViewNavigation.BtnOpenGalpediaWiki is not null)
                ViewNavigation.BtnOpenGalpediaWiki.Visibility = Visibility.Collapsed;
            return;
        }

        if (!entry.Found)
        {
            ViewNavigation.TxtGalpediaHeading.Visibility = Visibility.Collapsed;
            ViewNavigation.TxtGalpediaSummary.Text = string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                fl["galpediaNotFound"],
                entry.StationName);
            if (ViewNavigation.BtnOpenGalpediaWiki is not null)
                ViewNavigation.BtnOpenGalpediaWiki.Visibility = Visibility.Collapsed;
            return;
        }

        string subtitlePart = string.IsNullOrWhiteSpace(entry.Subtitle) ? "" : $" · {entry.Subtitle}";
        string sourcePart = string.IsNullOrWhiteSpace(entry.Source) ? "" : $" [{entry.Source}]";
        ViewNavigation.TxtGalpediaHeading.Text = $"{entry.Title}{subtitlePart}{sourcePart}";
        ViewNavigation.TxtGalpediaHeading.Visibility = Visibility.Visible;
        ViewNavigation.TxtGalpediaSummary.Text = entry.Summary;
        if (ViewNavigation.BtnOpenGalpediaWiki is not null)
            ViewNavigation.BtnOpenGalpediaWiki.Visibility = string.IsNullOrWhiteSpace(entry.ArticleUrl) ? Visibility.Collapsed : Visibility.Visible;
    }

    internal async void BtnSearchGalpedia_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Galpedia Lookup", async () =>
        {
            string query = ViewNavigation.TxtGalpediaSearch?.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(query))
                query = _fileWatcher.State.StationName;
            if (string.IsNullOrWhiteSpace(query))
            {
                RefreshGalpediaUi();
                return;
            }
            if (IsGalpediaTargetRedacted(query))
            {
                RefreshGalpediaUi();
                SetStatusBarMessage(StreamerPrivacyService.RedactedTag);
                return;
            }
            await _galpedia.LookupStationAsync(query, _uiLanguage);
            if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                return;
            RefreshGalpediaUi();
        });

    internal void TxtGalpediaSearch_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            e.Handled = true;
            BtnSearchGalpedia_Click(sender, new RoutedEventArgs());
        }
    }

    internal void BtnSpeakGalpedia_Click(object sender, RoutedEventArgs e)
    {
        var entry = _galpedia.CurrentEntry;
        if (entry is null || !entry.Found || string.IsNullOrWhiteSpace(entry.Summary) || IsGalpediaTargetRedacted(entry.StationName))
            return;
        string spoken = string.IsNullOrWhiteSpace(entry.Subtitle)
            ? $"{entry.Title}. {entry.Summary}"
            : $"{entry.Title}, {entry.Subtitle}. {entry.Summary}";
        _alertSpeechService.SpeakCustomText(spoken);
    }

    internal void BtnOpenGalpediaWiki_Click(object sender, RoutedEventArgs e)
    {
        var entry = _galpedia.CurrentEntry;
        if (entry is null || IsGalpediaTargetRedacted(entry.StationName))
            return;
        string url = entry.ArticleUrl ?? "";
        OpenSafeExternalUrl(url);
    }

    internal void BtnOpenGalpediaInara_Click(object sender, RoutedEventArgs e)
    {
        string station = !string.IsNullOrWhiteSpace(_galpedia.CurrentEntry?.StationName)
            ? _galpedia.CurrentEntry!.StationName
            : (!string.IsNullOrWhiteSpace(ViewNavigation.TxtGalpediaSearch?.Text) ? ViewNavigation.TxtGalpediaSearch.Text.Trim() : _fileWatcher.State.StationName);
        if (IsGalpediaTargetRedacted(station) || IsRedactedText(station))
            return;
        string url = GalpediaService.BuildInaraStationUrl(station);
        OpenSafeExternalUrl(url);
    }

    // =========================================================================
    // Route 3D Projector & Boxel Survey (v0.8.0 Category 1)
    // =========================================================================

    private string _lastBoxelKey = "";
    private string? _lastNextBoxelCandidate;

    private (IReadOnlyList<RouteWaypoint> Nav, IReadOnlyList<SpanshRouteWaypoint> Spansh, IReadOnlyList<VisitedSystemPoint> Visited, IReadOnlyList<DssaCarrierItem> Dssa, string CurrentSys)? _lastRouteStarMapKey;

    private void UpdateRouteStarMapUi(ShipState s)
    {
        bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
        IReadOnlyList<SpanshRouteWaypoint> spanshWps = hideLocation ? Array.Empty<SpanshRouteWaypoint>() : _spanshRouteWaypoints;
        string curSys = s.CurrentSystem ?? "";
        if (_lastRouteStarMapKey is { } prev &&
            ReferenceEquals(prev.Nav, s.NavRoute) &&
            ReferenceEquals(prev.Spansh, spanshWps) &&
            ReferenceEquals(prev.Visited, s.RecentVisitedSystems) &&
            ReferenceEquals(prev.Dssa, s.NearestDssaCarriers) &&
            string.Equals(prev.CurrentSys, curSys, StringComparison.Ordinal))
        {
            return;
        }
        _lastRouteStarMapKey = (s.NavRoute, spanshWps, s.RecentVisitedSystems, s.NearestDssaCarriers, curSys);
        ViewNavigation.RouteStarMapControl?.UpdateData(
            s.NavRoute,
            spanshWps,
            s.RecentVisitedSystems,
            s.NearestDssaCarriers,
            curSys);
    }

    internal void BtnRouteMapMode_Click(object sender, RoutedEventArgs e)
    {
        if (ViewNavigation.RouteStarMapControl is not { } map)
            return;
        bool nextSpansh = !map.UseSpanshRoute;
        map.SetSourceMode(nextSpansh);
        var fl = FlightTranslations.ForLanguage(_uiLanguage);
        if (ViewNavigation.BtnRouteMapMode is not null)
            ViewNavigation.BtnRouteMapMode.Content = fl[nextSpansh ? "routeMapSourceSpansh" : "routeMapSourceNav"];
    }

    internal void BtnRouteMapZoomIn_Click(object sender, RoutedEventArgs e) => ViewNavigation.RouteStarMapControl?.ZoomIn();
    internal void BtnRouteMapZoomOut_Click(object sender, RoutedEventArgs e) => ViewNavigation.RouteStarMapControl?.ZoomOut();
    internal void BtnRouteMapReset_Click(object sender, RoutedEventArgs e) => ViewNavigation.RouteStarMapControl?.ResetView();

    private long _boxelUiSeq;

    private void UpdateBoxelSurveyUi(ShipState s)
    {
        if (ViewNavigation.BoxelSurveyCard is null)
            return;

        string key = $"{s.CurrentSystem}|{s.CurrentBoxelHeliumRich}|{_uiLanguage}";
        if (string.Equals(key, _lastBoxelKey, StringComparison.Ordinal))
            return;
        _lastBoxelKey = key;

        if (!BoxelSurveyService.TryParseProceduralSystem(s.CurrentSystem, out var info) || info is null)
        {
            Interlocked.Increment(ref _boxelUiSeq);
            ViewNavigation.BoxelSurveyCard.Visibility = Visibility.Visible;
            if (ViewNavigation.TxtBoxelSummary is not null) ViewNavigation.TxtBoxelSummary.Text = "";
            if (ViewNavigation.TxtBoxelProfile is not null) ViewNavigation.TxtBoxelProfile.Text = "";
            if (ViewNavigation.TxtBoxelHeliumBadge is not null) ViewNavigation.TxtBoxelHeliumBadge.Visibility = Visibility.Collapsed;
            if (ViewNavigation.GridBoxelCandidates is not null) ViewNavigation.GridBoxelCandidates.ItemsSource = null;
            _lastNextBoxelCandidate = null;
            RefreshNavigationDeckBadges();
            return;
        }

        long uiSeq = Interlocked.Increment(ref _boxelUiSeq);
        string targetSystem = s.CurrentSystem;
        bool heliumRich = s.CurrentBoxelHeliumRich;
        string journalFolder = _configService.Current.JournalFolderPath;
        string lang = _uiLanguage;
        ObserveBackgroundTask("Update Boxel Survey UI", UpdateBoxelSurveyUiAsync(uiSeq, targetSystem, heliumRich, journalFolder, lang, info, s));
    }

    private async Task UpdateBoxelSurveyUiAsync(
        long uiSeq,
        string targetSystem,
        bool heliumRich,
        string journalFolder,
        string lang,
        BoxelInfo info,
        ShipState snapshot)
    {
        (IReadOnlyList<BoxelCandidateItem> Candidates, string? Next) result;
        try
        {
            result = await Task.Run(() =>
            {
                var visited = BoxelSurveyService.CollectVisitedSystemsInBoxel(journalFolder, info.BoxelPrefix, snapshot);
                return BoxelSurveyService.BuildCandidates(info, visited, count: 12);
            }, _windowLifetimeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        var (candidates, next) = result;

        BeginUiDispatch(() =>
        {
            if (uiSeq != Volatile.Read(ref _boxelUiSeq) ||
                !string.Equals(_fileWatcher.State.CurrentSystem, targetSystem, StringComparison.OrdinalIgnoreCase) ||
                ViewNavigation.BoxelSurveyCard is null)
            {
                return;
            }
            var fl = FlightTranslations.ForLanguage(lang);
            _lastNextBoxelCandidate = next;
            bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
            ViewNavigation.TxtBoxelSummary.Text = hideLocation
                ? $"{StreamerPrivacyService.RedactedTag} · Mass {char.ToUpperInvariant(info.MassCode)} ({info.CubeSizeLy} {DashboardTranslations.ForLanguage(lang)["lightYears"]})"
                : $"{info.BoxelPrefix} · Mass {char.ToUpperInvariant(info.MassCode)} ({info.CubeSizeLy} {DashboardTranslations.ForLanguage(lang)["lightYears"]}) · #{info.CurrentIndex}";
            ViewNavigation.TxtBoxelProfile.Text = fl[info.ExpectedProfileKey];
            ViewNavigation.TxtBoxelHeliumBadge.Text = fl["boxelHeliumRich"];
            ViewNavigation.TxtBoxelHeliumBadge.Visibility = heliumRich ? Visibility.Visible : Visibility.Collapsed;
            ViewNavigation.GridBoxelCandidates.ItemsSource = hideLocation
                ? candidates.Select(static c => c with { SystemName = StreamerPrivacyService.RedactedTag }).ToList()
                : candidates;
            ViewNavigation.BoxelSurveyCard.Visibility = Visibility.Visible;
            RefreshNavigationDeckBadges();
        });
    }

    internal void BtnCopyNextBoxel_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastNextBoxelCandidate))
            return;
        if (TrySetClipboardText(_lastNextBoxelCandidate))
        {
            string display = GetDesktopPrivacyFlags().HideLocation ? StreamerPrivacyService.RedactedTag : _lastNextBoxelCandidate;
            SetStatusBarMessage($"📋 {display}");
        }
    }

    private long _boxelCheckSeq;

    internal async void BtnCheckBoxelSpansh_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Check Boxel Spansh", async () =>
        {
            var fl = FlightTranslations.ForLanguage(_uiLanguage);
            var s = _fileWatcher.State;
            if (!_spanshSystemDataService.IsEnabled)
            {
                SetStatusBarMessage($"⚠ {fl["spanshServicesEmpty"]}");
                return;
            }
            if (GetDesktopPrivacyFlags().HideLocation)
            {
                SetStatusBarMessage($"⚠ {StreamerPrivacyService.RedactedTag}");
                return;
            }
            string startSys = s.CurrentSystem;
            if (!BoxelSurveyService.TryParseProceduralSystem(startSys, out var info) || info is null)
                return;

            long seq = Interlocked.Increment(ref _boxelCheckSeq);
            ViewNavigation.BtnCheckBoxelSpansh.IsEnabled = false;
            try
            {
                string journalFolder = _configService.Current.JournalFolderPath;
                var (visited, unvisited) = await Task.Run(() =>
                {
                    var vis = BoxelSurveyService.CollectVisitedSystemsInBoxel(journalFolder, info.BoxelPrefix, s);
                    var (pre, _) = BoxelSurveyService.BuildCandidates(info, vis, count: 12);
                    var unvis = pre.Where(static c => !c.IsCurrent && !c.VisitedLocally).Select(static c => c.SystemName).Take(5).ToArray();
                    return (vis, unvis);
                }, _windowLifetimeCts.Token);
                var extKnown = await BoxelSurveyService.CheckKnownSystemsSpanshAsync(unvisited, _spanshSystemDataService, _windowLifetimeCts.Token);
                if (seq != Volatile.Read(ref _boxelCheckSeq) ||
                    _isExplicitExit ||
                    Dispatcher.HasShutdownStarted ||
                    !string.Equals(_fileWatcher.State.CurrentSystem, startSys, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                var (candidates, next) = BoxelSurveyService.BuildCandidates(info, visited, count: 12, extKnown);
                _lastNextBoxelCandidate = next;
                bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
                ViewNavigation.GridBoxelCandidates.ItemsSource = hideLocation
                    ? candidates.Select(static c => c with { SystemName = StreamerPrivacyService.RedactedTag }).ToList()
                    : candidates;
                if (!string.IsNullOrWhiteSpace(next) && TrySetClipboardText(next))
                {
                    string display = hideLocation ? StreamerPrivacyService.RedactedTag : next;
                    SetStatusBarMessage($"✓ {string.Format(UiCulture, SettingsTranslations.ForLanguage(_uiLanguage)["statusNextUnvisitedFmt"], display)}");
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled during shutdown
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && ViewNavigation.BtnCheckBoxelSpansh is not null)
                    ViewNavigation.BtnCheckBoxelSpansh.IsEnabled = true;
            }
        });

    private string _lastAutoSurfaceSiteRec = "";

    private void UpdateSurfaceSiteTacticalUi(ShipState s)
    {
        if (ViewNavigation.CmbSurfaceSiteLayout is null || ViewNavigation.SurfaceSiteSchematic is null)
            return;
        string recId = SurfaceSiteTacticalCatalog.RecommendSiteId(s);
        if (!string.Equals(recId, _lastAutoSurfaceSiteRec, StringComparison.Ordinal))
        {
            _lastAutoSurfaceSiteRec = recId;
            object? prev = ViewNavigation.CmbSurfaceSiteLayout.SelectedValue;
            ViewNavigation.CmbSurfaceSiteLayout.SelectedValue = recId;
            if (Equals(prev, ViewNavigation.CmbSurfaceSiteLayout.SelectedValue))
                ApplySelectedSurfaceSiteProfile();
        }
    }

    internal void CmbSurfaceSiteLayout_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ApplySelectedSurfaceSiteProfile();
    }

    internal void BtnResetSurfaceSite_Click(object sender, RoutedEventArgs e)
    {
        ViewNavigation.SurfaceSiteSchematic?.ResetChecklist();
    }

    private void ApplySelectedSurfaceSiteProfile()
    {
        if (ViewNavigation.CmbSurfaceSiteLayout is null || ViewNavigation.SurfaceSiteSchematic is null)
            return;
        string selectedId = ViewNavigation.CmbSurfaceSiteLayout.SelectedValue as string ?? "struct-module";
        var profile = SurfaceSiteTacticalCatalog.GetById(selectedId);
        if (profile is null)
            return;
        ViewNavigation.SurfaceSiteSchematic.SetSite(profile);
        if (ViewNavigation.TxtSurfaceSiteSummary is not null)
            ViewNavigation.TxtSurfaceSiteSummary.Text = profile.Summary;
        if (ViewNavigation.TxtSurfaceSiteChecklist is not null)
            ViewNavigation.TxtSurfaceSiteChecklist.Text = string.Join("\n", profile.ChecklistSteps);
    }
}

