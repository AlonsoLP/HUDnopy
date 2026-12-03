// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        UI/MainWindow.Integrations.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: UI handlers for the Web HUD server, QR pairing, EDDN/EDSM/Inara, and Frontier cAPI.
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
/// UI handlers for the Web HUD server, QR pairing, EDDN/EDSM/Inara, and Frontier cAPI.
/// </summary>
public partial class MainWindow
{
    private void RefreshWebServerUi()
    {
        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        string[] urls = _webServer.IsRunning ? _webServer.GetAccessUrls().ToArray() : Array.Empty<string>();
        LstWebUrls.ItemsSource = urls;
        LstWebUrls.Visibility = urls.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateWebUrlListHeight(urls.Length);

        BtnOpenWebHeader.IsEnabled = _webServer.IsRunning;
        RefreshWebCertificateTrustUi();
        BtnOpenWebHeader.Visibility = _configService.Current.AutoStartWebServer ? Visibility.Visible : Visibility.Collapsed;
        WebServerOptionsPanel.Visibility = _configService.Current.AutoStartWebServer ? Visibility.Visible : Visibility.Collapsed;
        BtnOpenWebConfig.IsEnabled = _webServer.IsRunning;
        BtnCopyWebUrl.IsEnabled = _webServer.IsRunning;

        var connectedClients = _webServer.GetConnectedClients();
        bool hasError = !_webServer.IsRunning &&
                        _configService.Current.AutoStartWebServer &&
                        _webServer.StatusMessage.StartsWith("Error", StringComparison.Ordinal);

        if (_webServer.IsRunning)
        {
            TxtWebServerStatus.Text = text["webStatusActive"];
            TxtWebServerStatus.SetResourceReference(TextBlock.ForegroundProperty, "HudOkBrush");
            WebStatusPill.SetResourceReference(Border.BorderBrushProperty, "HudOkBrush");
            WebStatusPill.ToolTip = null;
        }
        else if (hasError)
        {
            TxtWebServerStatus.Text = text["webStatusError"];
            TxtWebServerStatus.SetResourceReference(TextBlock.ForegroundProperty, "HudDangerBrush");
            WebStatusPill.SetResourceReference(Border.BorderBrushProperty, "HudDangerBrush");
            WebStatusPill.ToolTip = string.Format(text["webError"], _webServer.StatusMessage);
        }
        else
        {
            TxtWebServerStatus.Text = text["webStatusStopped"];
            TxtWebServerStatus.SetResourceReference(TextBlock.ForegroundProperty, "HudMutedBrush");
            WebStatusPill.SetResourceReference(Border.BorderBrushProperty, "HudBorderBrush");
            WebStatusPill.ToolTip = null;
        }

        var blockedIps = _webServer.GetBlockedIps();
        if (LblExpWebClients is not null)
        {
            LblExpWebClients.Text = blockedIps.Count > 0
                ? $"{text["webGroupClients"]} ({connectedClients.Count} · {string.Format(text["webBlockedIpsTitle"], blockedIps.Count)})"
                : $"{text["webGroupClients"]} ({connectedClients.Count})";
        }
        if (BtnDisconnectWebClients is not null)
            BtnDisconnectWebClients.Visibility = _webServer.IsRunning && connectedClients.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (TxtWebNoClients is not null)
            TxtWebNoClients.Visibility = connectedClients.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (WebClientsListPanel is not null)
        {
            WebClientsListPanel.Children.Clear();
            var buttonStyle = TryFindResource("HudButtonStyle") as Style;
            foreach (var client in connectedClients)
            {
                var rowBorder = new Border
                {
                    Background = (System.Windows.Media.Brush)FindResource("HudPanelAltBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(10, 6, 10, 6),
                    Margin = new Thickness(0, 0, 0, 6)
                };
                rowBorder.SetResourceReference(Border.BorderBrushProperty, "HudBorderBrush");

                var dock = new DockPanel();
                var actionsWrap = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
                var kickBtn = new System.Windows.Controls.Button
                {
                    Content = text["webDisconnectClient"],
                    Tag = client.Id,
                    Style = buttonStyle,
                    MinHeight = 38,
                    Padding = new Thickness(12, 5, 12, 5),
                    Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                kickBtn.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, "HudAccentBrush");
                kickBtn.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "HudAccentBrush");
                kickBtn.Click += BtnDisconnectSingleWebClient_Click;
                actionsWrap.Children.Add(kickBtn);

                // Never allow blocking loopback (127.0.0.1 / ::1) so the user cannot lock themselves out locally
                if (!WebServerService.IsLoopbackIp(client.RemoteAddress))
                {
                    var blockBtn = new System.Windows.Controls.Button
                    {
                        Content = text["webBlockIp"],
                        Tag = client.RemoteAddress,
                        Style = buttonStyle,
                        MinHeight = 38,
                        Padding = new Thickness(12, 5, 12, 5),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    blockBtn.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, "HudDangerBrush");
                    blockBtn.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "HudDangerBrush");
                    blockBtn.Click += BtnBlockWebIp_Click;
                    actionsWrap.Children.Add(blockBtn);
                }

                DockPanel.SetDock(actionsWrap, Dock.Right);
                dock.Children.Add(actionsWrap);

                var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                infoStack.Children.Add(new TextBlock
                {
                    Text = $"{client.RemoteAddress} · {client.DeviceLabel}",
                    Foreground = (System.Windows.Media.Brush)FindResource("HudTextBrush"),
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap
                });
                infoStack.Children.Add(new TextBlock
                {
                    Text = client.ConnectedAtUtc.ToLocalTime().ToString("HH:mm:ss"),
                    Foreground = (System.Windows.Media.Brush)FindResource("HudMutedBrush"),
                    FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                    FontSize = 11.5
                });
                dock.Children.Add(infoStack);

                rowBorder.Child = dock;
                WebClientsListPanel.Children.Add(rowBorder);
            }
            if (ExpWebClients?.IsExpanded == true)
                ScheduleDesktopFontScale(WebClientsListPanel);
        }

        if (WebBlockedIpsSection is not null && WebBlockedIpsPanel is not null)
        {
            WebBlockedIpsSection.Visibility = blockedIps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (TxtWebBlockedIpsTitle is not null)
                TxtWebBlockedIpsTitle.Text = string.Format(text["webBlockedIpsTitle"], blockedIps.Count);
            if (BtnUnblockAllWebIps is not null)
                BtnUnblockAllWebIps.Visibility = blockedIps.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

            WebBlockedIpsPanel.Children.Clear();
            var buttonStyle = TryFindResource("HudButtonStyle") as Style;
            foreach (string ip in blockedIps)
            {
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
                var unblockBtn = new System.Windows.Controls.Button
                {
                    Content = text["webUnblockIp"],
                    Tag = ip,
                    Style = buttonStyle,
                    MinHeight = 38,
                    Padding = new Thickness(12, 5, 12, 5),
                    Margin = new Thickness(10, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                unblockBtn.Click += BtnUnblockWebIp_Click;
                DockPanel.SetDock(unblockBtn, Dock.Right);
                row.Children.Add(unblockBtn);
                row.Children.Add(new TextBlock
                {
                    Text = ip,
                    Foreground = (System.Windows.Media.Brush)FindResource("HudTextBrush"),
                    FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                });
                WebBlockedIpsPanel.Children.Add(row);
            }
            if (ExpWebClients?.IsExpanded == true && blockedIps.Count > 0)
                ScheduleDesktopFontScale(WebBlockedIpsSection);
        }

        bool hasCode = _webServer.SessionCode is not null;
        BtnCopyWebSessionCode.Content = _webServer.SessionCode is string code ? string.Format(text["webSessionCode"], code) : "";
        if (WebSessionCodeRow is not null)
            WebSessionCodeRow.Visibility = hasCode ? Visibility.Visible : Visibility.Collapsed;

        bool isLocalMode = string.Equals(_configService.Current.WebAccessMode, "local", StringComparison.Ordinal);

        if (TxtWebLocalOnlyHint is not null)
            TxtWebLocalOnlyHint.Visibility = isLocalMode ? Visibility.Visible : Visibility.Collapsed;

        TxtWebCertificateFingerprint.Text = _webServer.CertificateFingerprint is string fingerprint
            ? string.Format(text["webFingerprint"], fingerprint) : "";
        TxtWebCertificateFingerprint.Visibility = _webServer.CertificateFingerprint is null ? Visibility.Collapsed : Visibility.Visible;
        if (BtnExportWebCertificate is not null)
        {
            BtnExportWebCertificate.Visibility = isLocalMode ? Visibility.Collapsed : Visibility.Visible;
            BtnExportWebCertificate.IsEnabled = _webServer.CertificateFingerprint is not null;
        }
        if (ConfigAccessSection is not null)
            ConfigAccessSection.Visibility = isLocalMode ? Visibility.Collapsed : Visibility.Visible;

        // Live summaries in the 3 collapsible accordion headers
        if (LblExpWebConnect is not null)
        {
            string connectTitle = text[isLocalMode ? "webGroupConnectLocal" : "webGroupConnect"];
            string preferredUrl = urls.FirstOrDefault(static u => !IsLoopbackUrl(u)) ?? urls.FirstOrDefault() ?? "";
            LblExpWebConnect.Text = string.IsNullOrEmpty(preferredUrl)
                ? connectTitle
                : $"{connectTitle} ({preferredUrl})";
        }
        if (LblExpWebNetwork is not null)
        {
            string modeKey = _configService.Current.WebAccessMode switch
            {
                "open" => "webModeOpen",
                "code" => "webModeCode",
                "vpn" => "webModeVpn",
                _ => "webModeLocal"
            };
            LblExpWebNetwork.Text = $"{text["webGroupNetwork"]} (:{_configService.Current.WebServerPort} · {text[modeKey]})";
        }
        if (LblExpWebSecurity is not null)
        {
            string certState = _webServer.IsCertificateTrusted ? text["webCertTrusted"] : text["webCertSelfSigned"];
            LblExpWebSecurity.Text = $"{text["webGroupSecurity"]} ({certState})";
        }

        UpdatePendingPortIndicator();
        UpdateWebQrCode(urls);
    }

    private void UpdatePendingPortIndicator()
    {
        if (BtnApplyWebPort is null || TxtConfigPort is null)
            return;

        bool changed = _webServer.IsRunning &&
                       int.TryParse(TxtConfigPort.Text.Trim(), out int editedPort) &&
                       editedPort >= 1024 && editedPort <= 65535 &&
                       editedPort != _webServer.CurrentPort;
        BtnApplyWebPort.Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LstWebUrls_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_webServer is null)
            return;
        if (LstWebUrls.SelectedItem is string selectedUrl)
            UpdateWebQrCode(new[] { selectedUrl });
    }

    private static bool IsLoopbackUrl(string url) =>
        url.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("127.0.0.1", StringComparison.Ordinal) ||
        url.Contains("[::1]", StringComparison.Ordinal);

    private void UpdateWebQrCode(string[] urls)
    {
        if (ImgWebQrCode is null || WebQrContainer is null)
            return;

        bool isLocalMode = string.Equals(_configService.Current.WebAccessMode, "local", StringComparison.Ordinal);
        if (isLocalMode || !_webServer.IsRunning || urls.Length == 0)
        {
            ImgWebQrCode.Source = null;
            WebQrContainer.Visibility = Visibility.Collapsed;
            return;
        }

        // Only generate a QR code for reachable LAN/VPN URLs (never for localhost/loopback)
        string? preferred = LstWebUrls.SelectedItem as string
            ?? urls.FirstOrDefault(static u => !IsLoopbackUrl(u));

        if (string.IsNullOrWhiteSpace(preferred) || IsLoopbackUrl(preferred))
        {
            ImgWebQrCode.Source = null;
            WebQrContainer.Visibility = Visibility.Collapsed;
            return;
        }

        string qrPayload = _webServer.SessionCode is string code && !string.IsNullOrWhiteSpace(code)
            ? $"{preferred.TrimEnd('/')}/?code={Uri.EscapeDataString(code)}"
            : preferred;

        var qrBg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x08, 0x0A, 0x0E));
        qrBg.Freeze();
        var accentColor = (TryFindResource("HudAccentBrush") as SolidColorBrush)?.Color
            ?? System.Windows.Media.Color.FromRgb(0xFF, 0x71, 0x00);
        // Ensure high contrast against the dark cockpit background so phone cameras scan reliably.
        double luminance = (0.2126 * accentColor.R + 0.7152 * accentColor.G + 0.0722 * accentColor.B) / 255.0;
        if (luminance < 0.25)
        {
            accentColor = System.Windows.Media.Color.FromRgb(
                (byte)Math.Min(255, accentColor.R + (255 - accentColor.R) * 0.45),
                (byte)Math.Min(255, accentColor.G + (255 - accentColor.G) * 0.45),
                (byte)Math.Min(255, accentColor.B + (255 - accentColor.B) * 0.45));
        }
        var qrFg = new SolidColorBrush(accentColor);
        qrFg.Freeze();

        ImgWebQrCode.Source = HUDnopy.UI.WpfQrCodeRenderer.CreateQrImage(qrPayload, qrFg, qrBg);
        WebQrContainer.Visibility = ImgWebQrCode.Source is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void CmbWebAccessMode_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        await RunUiAsync("Web Access Mode", async () =>
        {
            UpdateVpnOptionsVisibility();
            if (!_suppressEvents && !_applyingWebSettings && CmbWebAccessMode.SelectedValue is string)
                await ApplyWebSettingsAsync(useEditedPort: false);
        });

    private async void CmbWebVpnInterface_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        await RunUiAsync("Web VPN Interface", async () =>
        {
            if (!_suppressEvents && !_refreshingVpnInterfaces && !_applyingWebSettings &&
                CmbWebAccessMode.SelectedValue as string == "vpn" && CmbWebVpnInterface.SelectedValue is string)
                await ApplyWebSettingsAsync(useEditedPort: false);
        });

    private void UpdateVpnOptionsVisibility()
    {
        if (WebVpnPanel is not null && CmbWebAccessMode is not null)
            WebVpnPanel.Visibility = CmbWebAccessMode.SelectedValue as string == "vpn" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BtnRefreshVpnInterfaces_Click(object sender, RoutedEventArgs e) =>
        RefreshVpnInterfaces(CmbWebVpnInterface.SelectedValue as string);

    private void RefreshVpnInterfaces(string? selectedId)
    {
        _refreshingVpnInterfaces = true;
        try
        {
            CmbWebVpnInterface.ItemsSource = WebServerService.GetNetworkInterfaces();
            CmbWebVpnInterface.SelectedValue = selectedId;
        }
        catch (System.Net.NetworkInformation.NetworkInformationException ex)
        {
            CmbWebVpnInterface.ItemsSource = null;
            AppDiagnosticsLogger.Warn("WebHUD.VPN", $"Failed to enumerate VPN interfaces: {ex.Message}");
            SetStatusBarMessage($"⚠ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["webError"], ex.Message)}");
        }
        finally
        {
            _refreshingVpnInterfaces = false;
        }
    }

    private void UpdateWebUrlListHeight(int urlCount)
    {
        LstWebUrls.Height = urlCount == 0 ? 0 : double.NaN;
    }

    private async void ChkEnableWebServer_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Toggle Web HUD Server", async () =>
        {
            if (ChkEnableWebServer is null || !ChkEnableWebServer.IsEnabled)
                return;
            ChkEnableWebServer.IsEnabled = false;
            try
            {
                try
                {
                    _configService.SetWebServerEnabled(ChkEnableWebServer.IsChecked == true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
                {
                    ChkEnableWebServer.IsChecked = _configService.Current.AutoStartWebServer;
                    SetStatusBarMessage($"⚠ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["webSaveError"], ex.Message)}");
                    return;
                }

                if (_configService.Current.AutoStartWebServer)
                {
                    string? mode = CmbWebAccessMode.SelectedValue as string;
                    string vpnId = CmbWebVpnInterface.SelectedValue as string ?? "";
                    if (mode != _configService.Current.WebAccessMode ||
                        (mode == "vpn" && (vpnId.Length == 0 || vpnId != _configService.Current.WebVpnInterfaceId)))
                        await ApplyWebSettingsAsync(useEditedPort: false);
                    else
                        await _webServer.StartAsync();
                }
                else
                {
                    await _webServer.StopAsync();
                }

                RefreshWebServerUi();
            }
            finally
            {
                if (ChkEnableWebServer is not null)
                    ChkEnableWebServer.IsEnabled = true;
            }
        });


    private void ChkEnableEddnUpload_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents)
            return;
        _configService.Current.EnableEddnUpload = ChkEnableEddnUpload.IsChecked == true;
        _configService.Save();
        UpdateCommunitySyncVisibility();
        RefreshCommunitySyncStatus();
    }

    private void ChkEnableEdsmSync_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents)
            return;
        _configService.Current.EnableEdsmSync = ChkEnableEdsmSync.IsChecked == true;
        _configService.Save();
        UpdateCommunitySyncVisibility();
        RefreshCommunitySyncStatus();
        if (_configService.Current.EnableEdsmSync && !string.IsNullOrWhiteSpace(_fileWatcher.State.CurrentSystem))
            _ = _communitySync.FetchEdsmDiscoveryAndFactionsAsync(_fileWatcher.State.CurrentSystem);
    }

    private void ChkEnableInaraSync_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents)
            return;
        _configService.Current.EnableInaraSync = ChkEnableInaraSync.IsChecked == true;
        _configService.Save();
        UpdateCommunitySyncVisibility();
        RefreshCommunitySyncStatus();
    }

    private void UpdateCommunitySyncVisibility()
    {
        bool eddn = ChkEnableEddnUpload?.IsChecked == true;
        bool edsm = ChkEnableEdsmSync?.IsChecked == true;
        bool inara = ChkEnableInaraSync?.IsChecked == true;

        if (EdsmOptionsPanel is not null)
            EdsmOptionsPanel.Visibility = edsm ? Visibility.Visible : Visibility.Collapsed;
        if (InaraOptionsPanel is not null)
            InaraOptionsPanel.Visibility = inara ? Visibility.Visible : Visibility.Collapsed;
        if (CommunitySyncActionsPanel is not null)
            CommunitySyncActionsPanel.Visibility = (eddn || edsm || inara) ? Visibility.Visible : Visibility.Collapsed;
        if (BtnSaveCommunitySync is not null)
            BtnSaveCommunitySync.Visibility = (edsm || inara) ? Visibility.Visible : Visibility.Collapsed;
        if (BtnTestCommunitySync is not null)
            BtnTestCommunitySync.Visibility = (edsm || inara) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BtnSaveCommunitySync_Click(object sender, RoutedEventArgs e)
    {
        _configService.Current.EdsmCommanderName = TxtEdsmCommander.Text.Trim();
        _configService.Current.EdsmApiKey = TxtEdsmApiKey.Text.Trim();
        _configService.Current.InaraCommanderName = TxtInaraCommander.Text.Trim();
        _configService.Current.InaraApiKey = TxtInaraApiKey.Text.Trim();
        _configService.Save();
        RefreshCommunitySyncStatus();
        SetStatusBarMessage($"✓ {SettingsTranslations.ForLanguage(_uiLanguage)["communitySyncSaved"]}");
    }

    private async void BtnTestCommunitySync_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Community Sync Test", async () =>
        {
            if (BtnTestCommunitySync is { IsEnabled: false }) return;
            if (BtnTestCommunitySync is not null) BtnTestCommunitySync.IsEnabled = false;
            try
            {
                BtnSaveCommunitySync_Click(sender, e);
                var (ok, summary) = await _communitySync.SyncCommanderAsync();
                SetStatusBarMessage(ok ? $"✓ {summary}" : $"⚠ {summary}");
            }
            finally
            {
                if (BtnTestCommunitySync is not null) BtnTestCommunitySync.IsEnabled = true;
            }
        });

    private void RefreshCommunitySyncStatus()
    {
        RefreshServiceHealthUi();
    }

    // =========================================================================
    // Frontier Companion API (cAPI — OAuth 2.0 + PKCE)
    // =========================================================================

    private void ChkEnableFrontierCapi_Click(object sender, RoutedEventArgs e)
    {
        SaveFrontierCapiConfig();
        RefreshFrontierCapiUi();
    }

    private void TxtFrontierCallbackPort_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_frontierCapi is null || TxtFrontierRedirectUri is null)
            return;
        TxtFrontierRedirectUri.Text = FrontierCapiService.PublicRedirectUri;
    }

    private void SaveFrontierCapiConfig()
    {
        _configService.Current.EnableFrontierCapi = ChkEnableFrontierCapi.IsChecked == true;
        _configService.Current.FrontierCapiClientId = (TxtFrontierClientId.Text ?? "").Trim();
        if (int.TryParse((TxtFrontierCallbackPort.Text ?? "").Trim(), out int port) && port is >= 1024 and <= 65535)
            _configService.Current.FrontierCapiCallbackPort = port;
        _configService.Save();
    }

    private void RefreshFrontierCapiUi()
    {
        if (FrontierCapiOptionsPanel is null)
            return;

        bool enabled = ChkEnableFrontierCapi.IsChecked == true;
        FrontierCapiOptionsPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        TxtFrontierRedirectUri.Text = FrontierCapiService.PublicRedirectUri;

        bool connected = _frontierCapi.IsConnected;
        BtnFrontierSyncNow.IsEnabled = connected;
        BtnFrontierDisconnect.IsEnabled = connected;
        RefreshServiceHealthUi();
    }

    private async void BtnFrontierAuthorize_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Frontier cAPI Authorize", async () =>
        {
            SaveFrontierCapiConfig();
            BtnFrontierAuthorize.IsEnabled = false;
            try
            {
                var (ok, msg) = await _frontierCapi.AuthorizeAsync();
                SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
                RefreshFrontierCapiUi();
                if (ok)
                {
                    var (syncOk, syncSummary) = await _frontierCapi.SyncAllAsync(includeDockedEndpoints: _fileWatcher.State.Docked);
                    SetStatusBarMessage(syncOk ? $"✓ {syncSummary}" : $"⚠ {syncSummary}");
                    RefreshFrontierCapiUi();
                }
            }
            finally
            {
                BtnFrontierAuthorize.IsEnabled = true;
            }
        });

    private async void BtnFrontierSyncNow_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Frontier cAPI Sync", async () =>
        {
            SaveFrontierCapiConfig();
            BtnFrontierSyncNow.IsEnabled = false;
            try
            {
                var (ok, summary) = await _frontierCapi.SyncAllAsync(includeDockedEndpoints: _fileWatcher.State.Docked);
                SetStatusBarMessage(ok ? $"✓ {summary}" : $"⚠ {summary}");
                RefreshFrontierCapiUi();
            }
            finally
            {
                BtnFrontierSyncNow.IsEnabled = _frontierCapi.IsConnected;
            }
        });

    private void BtnFrontierDisconnect_Click(object sender, RoutedEventArgs e)
    {
        _frontierCapi.Disconnect();
        RefreshFrontierCapiUi();
        SetStatusBarMessage(SettingsTranslations.ForLanguage(_uiLanguage)["frontierDisconnected"]);
    }

    private string _lastCarrierCargoSignature = "";

    private void UpdateFrontierCapiDataUi(ShipState s)
    {
        if (CarrierCargoCard is not null && GridCarrierCargo is not null)
        {
            var unifiedCarrier = UnifiedDataMerger.BuildUnifiedCarrierInventory(s.CarrierCargo, s.CarrierMarketOrders);
            CarrierCargoCard.Visibility = unifiedCarrier.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (unifiedCarrier.Count > 0)
            {
                string sig = string.Join('|', unifiedCarrier.Select(static r => $"{r.Commodity}:{r.StockDisplay}:{r.OrderType}:{r.MarketSummary}"));
                if (!string.Equals(sig, _lastCarrierCargoSignature, StringComparison.Ordinal))
                {
                    _lastCarrierCargoSignature = sig;
                    GridCarrierCargo.ItemsSource = unifiedCarrier;
                }
            }
            else
            {
                _lastCarrierCargoSignature = "";
            }
        }

        if (CarrierServicesCard is not null && TxtCarrierServices is not null)
        {
            bool hasServices = s.CarrierServices.Count > 0;
            CarrierServicesCard.Visibility = hasServices ? Visibility.Visible : Visibility.Collapsed;
            if (hasServices)
                TxtCarrierServices.Text = string.Join(" · ", s.CarrierServices);
        }

        if (StoredShipsCard is not null && GridStoredShips is not null)
        {
            bool hasShips = s.StoredShips.Count > 0;
            StoredShipsCard.Visibility = hasShips ? Visibility.Visible : Visibility.Collapsed;
            if (hasShips && !ReferenceEquals(GridStoredShips.ItemsSource, s.StoredShips))
                GridStoredShips.ItemsSource = s.StoredShips;
        }

        if (StoredModulesCard is not null && GridStoredModules is not null)
        {
            bool hasModules = s.StoredModules.Count > 0;
            StoredModulesCard.Visibility = hasModules ? Visibility.Visible : Visibility.Collapsed;
            if (hasModules && !ReferenceEquals(GridStoredModules.ItemsSource, s.StoredModules))
                GridStoredModules.ItemsSource = s.StoredModules;
        }

        if (CommunityGoalsCard is not null && GridCommunityGoals is not null)
        {
            bool hasCgs = s.CommunityGoals.Count > 0;
            CommunityGoalsCard.Visibility = hasCgs ? Visibility.Visible : Visibility.Collapsed;
            if (hasCgs && !ReferenceEquals(GridCommunityGoals.ItemsSource, s.CommunityGoals))
                GridCommunityGoals.ItemsSource = s.CommunityGoals;
        }

        if (BtnOpenInaraSystem is not null)
            BtnOpenInaraSystem.Visibility = _configService.Current.EnableInaraSync ? Visibility.Visible : Visibility.Collapsed;
        if (ArdentMarketCard is not null)
            ArdentMarketCard.Visibility = _configService.Current.EnableArdentMarketApi ? Visibility.Visible : Visibility.Collapsed;
        if (GalpediaCard is not null)
            GalpediaCard.Visibility = _configService.Current.EnableGalpedia ? Visibility.Visible : Visibility.Collapsed;
        if (BtnFetchNearestDssa is not null)
            BtnFetchNearestDssa.Visibility = _configService.Current.EnableEdastroDssa ? Visibility.Visible : Visibility.Collapsed;

        if (InaraProfileCard is not null && TxtInaraProfileSummary is not null)
        {
            if (_configService.Current.EnableInaraSync && s.InaraProfile is { } ip && !string.IsNullOrWhiteSpace(ip.CommanderName))
            {
                var parts = new List<string> { $"INARA · {ip.CommanderName}" };
                if (!string.IsNullOrWhiteSpace(ip.SquadronName))
                    parts.Add(string.IsNullOrWhiteSpace(ip.SquadronRank) ? ip.SquadronName : $"{ip.SquadronName} ({ip.SquadronRank})");
                if (!string.IsNullOrWhiteSpace(ip.PreferredAllegiance))
                    parts.Add(ip.PreferredAllegiance);
                TxtInaraProfileSummary.Text = string.Join("  ·  ", parts);
                InaraProfileCard.Visibility = Visibility.Visible;
            }
            else
            {
                InaraProfileCard.Visibility = Visibility.Collapsed;
            }
        }

        if (BtnRefreshEliteBgs is not null)
        {
            bool showBgs = _configService.Current.EnableEliteBgsWatchlist || s.WatchedBgsFactions.Count > 0;
            BtnRefreshEliteBgs.Visibility = showBgs ? Visibility.Visible : Visibility.Collapsed;
        }
        if (TxtEliteBgsWatchlistStatus is not null)
        {
            TxtEliteBgsWatchlistStatus.Visibility = !string.IsNullOrWhiteSpace(TxtEliteBgsWatchlistStatus.Text)
                ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // =========================================================================
    // External Integrations v0.3.0 (Per-API Opt-In Toggles & Handlers)
    // =========================================================================

    private void SyncIntegrationsUiFromConfig()
    {
        if (_suppressEvents)
            return;
        _suppressEvents = true;
        try
        {
            var cfg = _configService.Current;
            if (ChkEnableSpanshSystemData is not null) ChkEnableSpanshSystemData.IsChecked = cfg.EnableSpanshSystemData;
            if (ChkEnableEddnUpload is not null) ChkEnableEddnUpload.IsChecked = cfg.EnableEddnUpload;
            if (ChkEnableEdsmSync is not null) ChkEnableEdsmSync.IsChecked = cfg.EnableEdsmSync;
            if (ChkEnableInaraSync is not null) ChkEnableInaraSync.IsChecked = cfg.EnableInaraSync;
            if (ChkEnableFrontierCapi is not null) ChkEnableFrontierCapi.IsChecked = cfg.EnableFrontierCapi;
            UpdateCommunitySyncVisibility();
            RefreshFrontierCapiUi();
            LoadV3IntegrationsConfigToUi(cfg);
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private void LoadV3IntegrationsConfigToUi(AppConfig cfg)
    {
        if (ChkEdsmAnnounceFirstDiscovery is not null) ChkEdsmAnnounceFirstDiscovery.IsChecked = cfg.EdsmAnnounceFirstDiscovery;
        if (ChkEnableEliteBgsWatchlist is not null) ChkEnableEliteBgsWatchlist.IsChecked = cfg.EnableEliteBgsWatchlist;
        if (TxtEliteBgsFactions is not null) TxtEliteBgsFactions.Text = cfg.EliteBgsWatchedFactions ?? "";
        if (ChkEnableArdentMarketApi is not null) ChkEnableArdentMarketApi.IsChecked = cfg.EnableArdentMarketApi;
        if (ChkEnableGalpedia is not null) ChkEnableGalpedia.IsChecked = cfg.EnableGalpedia;
        if (ChkEnableEdastroDssa is not null) ChkEnableEdastroDssa.IsChecked = cfg.EnableEdastroDssa;
        if (ChkEnableCanonnUpload is not null) ChkEnableCanonnUpload.IsChecked = cfg.EnableCanonnUpload;
        if (ChkEnableDiscord is not null) ChkEnableDiscord.IsChecked = cfg.EnableDiscord;
        if (TxtDiscordWebhookUrl is not null) TxtDiscordWebhookUrl.Text = cfg.DiscordWebhookUrl ?? "";
        if (ChkDiscordWebhookElw is not null) ChkDiscordWebhookElw.IsChecked = cfg.DiscordWebhookOnElw;
        if (ChkDiscordWebhookCarrier is not null) ChkDiscordWebhookCarrier.IsChecked = cfg.DiscordWebhookOnCarrierJump;
        if (ChkDiscordWebhookBgs is not null) ChkDiscordWebhookBgs.IsChecked = cfg.DiscordWebhookOnBgsAlert;

        UpdateV3IntegrationsVisibility();
        RefreshV3IntegrationsStatus();
    }

    private void UpdateV3IntegrationsVisibility()
    {
        if (EliteBgsOptionsPanel is not null)
            EliteBgsOptionsPanel.Visibility = ChkEnableEliteBgsWatchlist?.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (DiscordOptionsPanel is not null)
            DiscordOptionsPanel.Visibility = ChkEnableDiscord?.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (BtnRefreshEliteBgs is not null)
            BtnRefreshEliteBgs.Visibility = ChkEnableEliteBgsWatchlist?.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshV3IntegrationsStatus()
    {
        if (TxtEliteBgsWatchlistStatus is not null)
            TxtEliteBgsWatchlistStatus.Text = _eliteBgsWatchlist.LastStatus;
        RefreshServiceHealthUi();
    }

    private void ChkEdsmAnnounceFirstDiscovery_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        _configService.Current.EdsmAnnounceFirstDiscovery = ChkEdsmAnnounceFirstDiscovery.IsChecked == true;
        _configService.Save();
    }

    private void RunUi(string actionName, Action action, bool showModalOnError = false)
    {
        AppDiagnosticsLogger.RecordBreadcrumb("UI", actionName);
        try
        {
            action();
        }
        catch (OperationCanceledException)
        {
            // Normal cancellation
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Error("UI", $"Unhandled error in {actionName}.", ex);
            SetStatusBarMessage($"⚠ {actionName}: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
            if (showModalOnError)
                App.ShowExceptionDialog(ex, $"UI.{actionName}", _configService?.Current, isFatal: false);
        }
    }

    private async Task RunUiAsync(string actionName, Func<Task> action, bool showModalOnError = false)
    {
        AppDiagnosticsLogger.RecordBreadcrumb("UI", actionName);
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            // Normal cancellation
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Error("UI", $"Unhandled error in {actionName}.", ex);
            SetStatusBarMessage($"⚠ {actionName}: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
            if (showModalOnError)
                App.ShowExceptionDialog(ex, $"UI.{actionName}", _configService?.Current, isFatal: false);
        }
    }

    internal void ObserveBackgroundTask(string actionName, Task task)
    {
        _ = ObserveAsync(actionName, task);
        async Task ObserveAsync(string name, Task t)
        {
            try
            {
                await t;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Error("BackgroundTask", $"Unhandled error in {name}.", ex);
                _ = Dispatcher.BeginInvoke(() => SetStatusBarMessage($"⚠ {name}: {AppDiagnosticsLogger.SanitizeText(ex.Message)}"));
            }
        }
    }

    private async void BtnFetchInaraProfile_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Inara Profile", async () =>
        {
            var btn = sender as System.Windows.Controls.Control;
            if (btn is { IsEnabled: false }) return;
            if (btn is not null) btn.IsEnabled = false;
            try
            {
                var (ok, profile, msg) = await _communitySync.FetchInaraCommanderProfileAsync();
                string summary = ok && profile is not null
                    ? $"✓ {profile.CommanderName} · {profile.SquadronName} ({profile.PreferredAllegiance})"
                    : msg;
                SetStatusBarMessage(summary);
            }
            finally
            {
                if (btn is not null) btn.IsEnabled = true;
            }
        });

    private async void BtnFetchInaraCgs_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Inara CGs", async () =>
        {
            var btn = sender as System.Windows.Controls.Control;
            if (btn is { IsEnabled: false }) return;
            if (btn is not null) btn.IsEnabled = false;
            try
            {
                var (_, _, msg) = await _communitySync.FetchInaraCommunityGoalsAsync();
                SetStatusBarMessage(msg);
            }
            finally
            {
                if (btn is not null) btn.IsEnabled = true;
            }
        });

    private void BtnOpenInaraCommanderProfile_Click(object sender, RoutedEventArgs e)
    {
        string rawUrl = _fileWatcher.State.InaraProfile?.InaraUrl ?? "";
        string url = CommunitySyncService.SanitizeInaraProfileUrl(rawUrl, _fileWatcher.State.CommanderName);
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Inara", $"Failed to open Inara commander profile URL: {ex.Message}");
            SetStatusBarMessage($"⚠ {ex.Message}");
        }
    }

    private void BtnOpenInaraSystem_Click(object sender, RoutedEventArgs e)
    {
        string sys = _fileWatcher.State.CurrentSystem;
        if (string.IsNullOrWhiteSpace(sys) || sys == "---")
            return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = CommunitySyncService.BuildInaraDeepLink("system", sys),
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Inara", $"Failed to open Inara system URL: {ex.Message}");
            SetStatusBarMessage($"⚠ {ex.Message}");
        }
    }

    private void ChkEnableEliteBgsWatchlist_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        _configService.Current.EnableEliteBgsWatchlist = ChkEnableEliteBgsWatchlist.IsChecked == true;
        _configService.Save();
        UpdateV3IntegrationsVisibility();
        if (_configService.Current.EnableEliteBgsWatchlist)
        {
            _ = _eliteBgsWatchlist.RefreshAsync();
            _ = _galaxyStatus.RefreshAsync();
        }
    }

    private async void BtnSaveEliteBgs_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("EliteBGS Save", async () =>
        {
            var btn = sender as System.Windows.Controls.Control;
            if (btn is { IsEnabled: false }) return;
            if (btn is not null) btn.IsEnabled = false;
            try
            {
                _configService.Current.EliteBgsWatchedFactions = (TxtEliteBgsFactions.Text ?? "").Trim();
                _configService.Save();
                var (ok, _, msg) = await _eliteBgsWatchlist.RefreshAsync();
                RefreshV3IntegrationsStatus();
                SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
            }
            finally
            {
                if (btn is not null) btn.IsEnabled = true;
            }
        });

    private async void BtnRefreshEliteBgs_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("EliteBGS Refresh", async () =>
        {
            if (BtnRefreshEliteBgs is { IsEnabled: false }) return;
            if (BtnRefreshEliteBgs is not null) BtnRefreshEliteBgs.IsEnabled = false;
            try
            {
                var (ok, _, msg) = await _eliteBgsWatchlist.RefreshAsync();
                RefreshV3IntegrationsStatus();
                SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
            }
            finally
            {
                if (BtnRefreshEliteBgs is not null) BtnRefreshEliteBgs.IsEnabled = true;
            }
        });

    private void UpdateEliteBgsWatchlistUi(IReadOnlyList<EliteBgsFactionWatchItem> items)
    {
        if (GridSystemFactions is not null)
            GridSystemFactions.ItemsSource = UnifiedDataMerger.BuildUnifiedFactions(_fileWatcher.State, items, includeRemoteWatchlist: true);
        if (BtnRefreshEliteBgs is not null)
            BtnRefreshEliteBgs.Visibility = (_configService.Current.EnableEliteBgsWatchlist || items.Count > 0)
                ? Visibility.Visible
                : Visibility.Collapsed;
        RefreshV3IntegrationsStatus();
    }

    private void ChkEnableArdentMarketApi_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        _configService.Current.EnableArdentMarketApi = ChkEnableArdentMarketApi.IsChecked == true;
        _configService.Save();
    }

    private void ChkEnableGalpedia_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        bool enabled = ChkEnableGalpedia.IsChecked == true;
        _configService.Current.EnableGalpedia = enabled;
        _configService.Save();
        if (GalpediaCard is not null)
            GalpediaCard.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (enabled && _fileWatcher.State.Docked && !string.IsNullOrWhiteSpace(_fileWatcher.State.StationName))
            _galpedia.RequestAutoLookup(_fileWatcher.State.StationName, _uiLanguage);
        RefreshGalpediaUi();
        RefreshServiceHealthUi();
    }

    private long _ardentMarketSeq;
    private long _spanshDeepSearchSeq;

    private async void BtnSearchArdentMarket_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Ardent Market", async () =>
        {
            long seq = Interlocked.Increment(ref _ardentMarketSeq);
            string commodity = (TxtArdentCommodity?.Text ?? "").Trim();
            string mode = (CmbArdentMode?.SelectedItem as ComboBoxItem)?.Tag as string ?? "sell";
            if (TxtArdentMarketStatus is not null)
                TxtArdentMarketStatus.Text = "Ardent Insight...";

            var (ok, offers, msg) = await _ardentMarket.SearchCommodityAsync(commodity, mode);
            if (seq != Volatile.Read(ref _ardentMarketSeq))
                return;
            if (TxtArdentMarketStatus is not null)
                TxtArdentMarketStatus.Text = msg;
            if (GridArdentMarket is not null)
            {
                GridArdentMarket.ItemsSource = ok && offers.Count > 0 ? offers : null;
                GridArdentMarket.Visibility = ok && offers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        });

    private void ChkEnableEdastroDssa_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        _configService.Current.EnableEdastroDssa = ChkEnableEdastroDssa.IsChecked == true;
        _configService.Save();
    }

    private void ChkEnableCanonnUpload_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        _configService.Current.EnableCanonnUpload = ChkEnableCanonnUpload.IsChecked == true;
        _configService.Save();
    }

    private async void BtnSearchSpanshBodies_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Spansh Bodies", async () =>
        {
            long seq = Interlocked.Increment(ref _spanshDeepSearchSeq);
            string query = (TxtSpanshBodyQuery?.Text ?? "").Trim();
            var st = _fileWatcher.State;
            if (TxtSpanshDeepSearchStatus is not null)
                TxtSpanshDeepSearchStatus.Text = "Spansh Bodies...";
            var (ok, results, msg) = await _spanshSystemDataService.SearchBodiesAsync(query, st.CurrentSystem, st.StarPos);
            if (seq != Volatile.Read(ref _spanshDeepSearchSeq))
                return;
            if (TxtSpanshDeepSearchStatus is not null)
                TxtSpanshDeepSearchStatus.Text = msg;
            if (GridSpanshBodiesSearch is not null)
            {
                GridSpanshBodiesSearch.ItemsSource = ok && results.Count > 0 ? results : null;
                GridSpanshBodiesSearch.Visibility = ok && results.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        });

    private sealed record SupportCarrierRow(string Callsign, string Name, string SystemName, string DistanceDisplay, string Details, string Source);

    private async void BtnSearchSpanshCarriers_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Spansh Carriers", async () =>
        {
            long seq = Interlocked.Increment(ref _spanshDeepSearchSeq);
            string service = (CmbSpanshCarrierService?.SelectedItem as ComboBoxItem)?.Tag as string ?? "Vista Genomics";
            var st = _fileWatcher.State;
            if (TxtSpanshDeepSearchStatus is not null)
                TxtSpanshDeepSearchStatus.Text = "Spansh Fleet Carriers...";
            var (ok, results, msg) = await _spanshSystemDataService.SearchFleetCarriersAsync(service, st.CurrentSystem, st.StarPos);
            if (seq != Volatile.Read(ref _spanshDeepSearchSeq))
                return;
            if (TxtSpanshDeepSearchStatus is not null)
                TxtSpanshDeepSearchStatus.Text = msg;
            if (GridSupportCarriers is not null)
            {
                var rows = ok && results.Count > 0
                    ? results.Select(static r => new SupportCarrierRow(r.Callsign, "—", r.SystemName, r.DistanceDisplay, r.ServicesSummary, "Spansh")).ToList()
                    : null;
                GridSupportCarriers.ItemsSource = rows;
                GridSupportCarriers.Visibility = rows is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
            }
        });

    private async void BtnFetchNearestDssa_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("EDAstro DSSA", async () =>
        {
            long seq = Interlocked.Increment(ref _spanshDeepSearchSeq);
            if (TxtSpanshDeepSearchStatus is not null)
                TxtSpanshDeepSearchStatus.Text = "EDAstro DSSA...";
            var (ok, carriers, msg) = await _edastroCanonn.GetNearestDssaCarriersAsync();
            if (seq != Volatile.Read(ref _spanshDeepSearchSeq))
                return;
            if (TxtSpanshDeepSearchStatus is not null)
                TxtSpanshDeepSearchStatus.Text = msg;
            if (GridSupportCarriers is not null)
            {
                var rows = ok && carriers.Count > 0
                    ? carriers.Select(static c => new SupportCarrierRow(c.Callsign, c.Name, c.SystemName, c.DistanceDisplay, c.Region, "DSSA")).ToList()
                    : null;
                GridSupportCarriers.ItemsSource = rows;
                GridSupportCarriers.Visibility = rows is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
            }
        });

    private void ChkEnableDiscord_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        _configService.Current.EnableDiscord = ChkEnableDiscord.IsChecked == true;
        _configService.Save();
        UpdateV3IntegrationsVisibility();
        if (_configService.Current.EnableDiscord)
            _ = _discord.RefreshPresenceAsync();
        else
            _discord.DisconnectIpc();
    }

    private void ChkDiscordWebhookEvents_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        _configService.Current.DiscordWebhookOnElw = ChkDiscordWebhookElw.IsChecked == true;
        _configService.Current.DiscordWebhookOnCarrierJump = ChkDiscordWebhookCarrier.IsChecked == true;
        _configService.Current.DiscordWebhookOnBgsAlert = ChkDiscordWebhookBgs.IsChecked == true;
        _configService.Save();
    }

    private void BtnSaveDiscordWebhook_Click(object sender, RoutedEventArgs e)
    {
        _configService.Current.DiscordWebhookUrl = (TxtDiscordWebhookUrl.Text ?? "").Trim();
        _configService.Save();
        SetStatusBarMessage("✓ Discord Webhook URL saved.");
    }

    private async void BtnTestDiscordWebhook_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Discord Webhook Test", async () =>
        {
            var btn = sender as System.Windows.Controls.Control;
            if (btn is { IsEnabled: false }) return;
            if (btn is not null) btn.IsEnabled = false;
            try
            {
                BtnSaveDiscordWebhook_Click(sender, e);
                var (ok, msg) = await _discord.SendWebhookAsync(
                    $"🛰 {HttpClientHeaderDefaults.ProductName} v{HttpClientHeaderDefaults.ProductVersion} Test",
                    $"Connected for **{_fileWatcher.State.CommanderName}** in `{_fileWatcher.State.CurrentSystem}`.");
                RefreshV3IntegrationsStatus();
                SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
            }
            finally
            {
                if (btn is not null) btn.IsEnabled = true;
            }
        });

    private void ApplyEdsmDiscoveryIntel(EdsmSystemDiscoveryIntel intel)
    {
        if (TxtEdsmDiscoveryBadge is null)
            return;
        if (!string.Equals(intel.SystemName, _fileWatcher.State.CurrentSystem, StringComparison.OrdinalIgnoreCase))
            return;

        TxtEdsmDiscoveryBadge.Text = intel.DiscoveryBadge;
        TxtEdsmDiscoveryBadge.SetResourceReference(
            TextBlock.ForegroundProperty,
            intel.IsKnownInEdsm ? "HudSecondaryBrush" : "HudOkBrush");
        TxtEdsmDiscoveryBadge.Visibility = Visibility.Visible;

        if (!intel.IsKnownInEdsm && _configService.Current.EdsmAnnounceFirstDiscovery)
        {
            string msg = _uiLanguage switch
            {
                "es-ES" => $"Sistema virgen no registrado en EDSM: {intel.SystemName}.",
                "fr-FR" => $"Système inconnu dans EDSM : {intel.SystemName}.",
                "de-DE" => $"Unentdecktes System in EDSM: {intel.SystemName}.",
                "pt-BR" => $"Sistema desconhecido no EDSM: {intel.SystemName}.",
                "ru-RU" => $"Неоткрытая система в EDSM: {intel.SystemName}.",
                _ => $"Undiscovered system in EDSM: {intel.SystemName}."
            };
            _alertSpeechService.SpeakCustomText(msg);
        }
    }

    private string _lastServiceHealthSignature = "";

    private void RefreshServiceHealthUi(bool forceOverlay = false)
    {
        if (ServiceHealthStrip is null)
            return;

        var items = ExternalServiceHealthEvaluator.Build(
            _configService.Current,
            _fileWatcher.State,
            _spanshSystemDataService,
            _communitySync,
            _frontierCapi,
            _eliteBgsWatchlist,
            _ardentMarket,
            _edastroCanonn,
            _discord,
            _galpedia,
            _uiLanguage);

        foreach (var svc in items)
        {
            if (svc.Status == "error")
                _alertService.ReportExternalServiceError(svc.Name, svc.Detail);
            else
                _alertService.ClearExternalServiceError(svc.Name);
        }

        string sig = $"{_uiLanguage}|{_desktopFontScale:0.00}|{_configService.Current.ThemeAccentHex}|{_configService.Current.ThemeSecondaryHex}|" +
                     string.Join("|", items.Select(static i => $"{i.Id}:{i.Enabled}:{i.Status}:{i.Detail}"));
        bool overlayOpen = ServiceHealthOverlay?.Visibility == Visibility.Visible;
        if (!forceOverlay && string.Equals(sig, _lastServiceHealthSignature, StringComparison.Ordinal))
            return;
        _lastServiceHealthSignature = sig;
        double scale = Math.Clamp(_desktopFontScale, 0.5, 2.0);

        System.Windows.Media.Color StatusBaseColor(string status) => status switch
        {
            "ok" => (FindResource("HudOkBrush") as System.Windows.Media.SolidColorBrush)?.Color
                    ?? System.Windows.Media.Color.FromRgb(0, 230, 118),
            "error" => (FindResource("HudDangerBrush") as System.Windows.Media.SolidColorBrush)?.Color
                       ?? System.Windows.Media.Color.FromRgb(255, 46, 76),
            "warn" => (FindResource("HudSecondaryBrush") as System.Windows.Media.SolidColorBrush)?.Color
                      ?? System.Windows.Media.Color.FromRgb(255, 179, 0),
            _ => (FindResource("HudMutedBrush") as System.Windows.Media.SolidColorBrush)?.Color
                 ?? System.Windows.Media.Color.FromRgb(138, 150, 168)
        };

        System.Windows.Media.Brush StatusBorderBrush(string status)
        {
            var c = StatusBaseColor(status);
            return new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(200, c.R, c.G, c.B));
        }

        System.Windows.Media.Brush StatusFillBrush(string status, byte alpha)
        {
            var c = StatusBaseColor(status);
            return new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(alpha, c.R, c.G, c.B));
        }

        ServiceHealthStrip.Children.Clear();
        var enabled = items.Where(static i => i.Enabled).ToList();
        if (enabled.Count == 0)
        {
            var offPill = new Border
            {
                Background = StatusFillBrush("off", 34),
                BorderBrush = StatusBorderBrush("off"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 2, 8, 2),
                Child = new TextBlock
                {
                    Text = "APIs: OFF",
                    Foreground = (System.Windows.Media.Brush)FindResource("HudMutedBrush"),
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            ServiceHealthStrip.Children.Add(offPill);
        }
        else
        {
            foreach (var item in enabled)
            {
                var pill = new Border
                {
                    Background = StatusFillBrush(item.Status, 58),
                    BorderBrush = StatusBorderBrush(item.Status),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(8, 2, 8, 2),
                    Margin = new Thickness(0, 0, 5, 0),
                    ToolTip = $"{item.Name}: {item.Detail}",
                    Child = new TextBlock
                    {
                        Text = item.Name,
                        Foreground = (System.Windows.Media.Brush)FindResource("HudTextBrush"),
                        FontSize = 10,
                        FontWeight = FontWeights.Bold,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                ServiceHealthStrip.Children.Add(pill);
            }
        }

        if ((overlayOpen || forceOverlay) && ServiceHealthCardsGrid is not null)
        {
            ServiceHealthCardsGrid.Children.Clear();
            foreach (var item in items)
            {
                string effStatus = item.Enabled ? item.Status : "off";
                var card = new Border
                {
                    Width = 225 * Math.Max(1.0, scale),
                    Background = StatusFillBrush(effStatus, item.Enabled ? (byte)48 : (byte)22),
                    BorderBrush = item.Enabled ? StatusBorderBrush(item.Status) : StatusFillBrush("off", 85),
                    BorderThickness = new Thickness(1.2),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(10, 8, 10, 8),
                    Margin = new Thickness(4),
                    Opacity = item.Enabled ? 1.0 : 0.62,
                    Cursor = System.Windows.Input.Cursors.Hand
                };
                var serviceSnapshot = item;
                card.MouseLeftButtonUp += (_, ev) =>
                {
                    ev.Handled = true;
                    CloseServiceHealthOverlay_Click(this, new RoutedEventArgs());
                    var dp = DetailPopupTranslations.ForLanguage(_uiLanguage);
                    var svcFields = new List<(string Label, string Value)>
                    {
                        (dp["state"], serviceSnapshot.Enabled ? dp["serviceEnabled"] : dp["serviceDisabled"]),
                        (dp["details"], string.IsNullOrWhiteSpace(serviceSnapshot.Detail) ? "—" : serviceSnapshot.Detail)
                    };
                    var svcActions = new List<(string Label, Action OnClick)>();
                    if (serviceSnapshot.Enabled)
                    {
                        svcActions.Add(($"🔄 {dp["syncNow"]}", () =>
                        {
                            CloseRowDetailOverlay();
                            BtnRefreshServicesHealth_Click(this, new RoutedEventArgs());
                        }));
                    }
                    ShowStandaloneDetailOverlay(dp["externalService"], serviceSnapshot.Name, svcFields, svcActions);
                };
                var stack = new StackPanel();
                stack.Children.Add(new TextBlock
                {
                    Text = item.Name,
                    Foreground = (System.Windows.Media.Brush)FindResource("HudTextBrush"),
                    FontWeight = FontWeights.Bold,
                    FontSize = 11.5 * scale
                });
                stack.Children.Add(new TextBlock
                {
                    Text = item.Detail,
                    Foreground = (System.Windows.Media.Brush)FindResource("HudTextBrush"),
                    Opacity = 0.85,
                    FontSize = 10.5 * scale,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 0)
                });
                card.Child = stack;
                ServiceHealthCardsGrid.Children.Add(card);
            }
        }
    }

    private void ServiceHealthStrip_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (ServiceHealthOverlay is null)
            return;
        bool show = ServiceHealthOverlay.Visibility != Visibility.Visible;
        ServiceHealthOverlay.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
            RefreshServiceHealthUi(forceOverlay: true);
    }

    private void CloseServiceHealthOverlay_Click(object sender, RoutedEventArgs e)
    {
        if (ServiceHealthOverlay is not null)
            ServiceHealthOverlay.Visibility = Visibility.Collapsed;
    }

    private async void BtnRefreshServicesHealth_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Services Health Refresh", async () =>
        {
            if (BtnRefreshServicesHealth is { IsEnabled: false }) return;
            if (BtnRefreshServicesHealth is not null) BtnRefreshServicesHealth.IsEnabled = false;
            try
            {
                await TriggerStartupIntegrationsSyncAsync(forceOverlay: true);
            }
            finally
            {
                if (BtnRefreshServicesHealth is not null) BtnRefreshServicesHealth.IsEnabled = true;
            }
        });

    private bool _startupRetryScheduled;

    /// <summary>
    /// Immediately synchronizes all enabled opt-in external integrations on application startup,
    /// on live LoadGame (entering the game while HUDnopy is already open), or when manually refreshed.
    /// Schedules one automatic delayed retry for any enabled integration that still lacks data
    /// (crucial when launching HUDnopy while Elite Dangerous is already running).
    /// </summary>
    private async Task TriggerStartupIntegrationsSyncAsync(bool forceOverlay = false, bool allowDelayedRetry = true)
    {
        if (HttpClientHeaderDefaults.TestHttpHandlerFactory is not null && !forceOverlay)
            return;
        if (_isExplicitExit || Dispatcher.HasShutdownStarted)
            return;
        CancellationToken shutdownToken;
        try
        {
            shutdownToken = _windowLifetimeCts.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        var cfg = _configService.Current;
        var s = _fileWatcher.State;
        var tasks = new List<Task>();

        if (cfg.EnableFrontierCapi && _frontierCapi.IsConnected)
            tasks.Add(_frontierCapi.SyncAllAsync(includeDockedEndpoints: s.Docked));

        if (cfg.EnableEliteBgsWatchlist)
            tasks.Add(_eliteBgsWatchlist.RefreshAsync());

        if (cfg.EnableEdsmSync && !string.IsNullOrWhiteSpace(s.CurrentSystem) && s.CurrentSystem != "---")
        {
            tasks.Add(_communitySync.FetchEdsmDiscoveryAndFactionsAsync(s.CurrentSystem));
            tasks.Add(_communitySync.FetchEdsmSystemIntelAsync(s.CurrentSystem));
        }

        if (cfg.EnableInaraSync)
        {
            tasks.Add(_communitySync.FetchInaraCommanderProfileAsync());
            if (s.CommunityGoals.Count == 0)
                tasks.Add(_communitySync.FetchInaraCommunityGoalsAsync());
            if (!string.IsNullOrWhiteSpace(cfg.InaraApiKey))
                tasks.Add(_communitySync.SyncCommanderAsync());
        }

        if (cfg.EnableEdastroDssa)
            tasks.Add(_edastroCanonn.GetNearestDssaCarriersAsync(s.StarPos));

        if (cfg.EnableDiscord)
            tasks.Add(_discord.RefreshPresenceAsync());

        tasks.Add(_galnetService.RefreshAsync(_uiLanguage));

        if (!forceOverlay && cfg.EnableAutoUpdateCheck)
            tasks.Add(CheckForUpdatesInBackgroundAsync(manualTrigger: false));

        if (tasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(tasks);
            }
            catch
            {
                // Individual service tasks handle and report their own status
            }
        }

        if (shutdownToken.IsCancellationRequested || _isExplicitExit || Dispatcher.HasShutdownStarted)
            return;

        RefreshServiceHealthUi(forceOverlay: forceOverlay);

        // Single automatic delayed retry (15 s) for any enabled service that failed or stayed empty on startup
        if (allowDelayedRetry && !_startupRetryScheduled && HttpClientHeaderDefaults.TestHttpHandlerFactory is null)
        {
            var postState = _fileWatcher.State;
            bool missingFrontier = cfg.EnableFrontierCapi && _frontierCapi.IsConnected && !_frontierCapi.HasSyncedFleetCarrier;
            bool missingEdsm = cfg.EnableEdsmSync && !string.IsNullOrWhiteSpace(postState.CurrentSystem) && postState.CurrentSystem != "---" && postState.EdsmDiscoveryIntel is null;
            bool missingInara = cfg.EnableInaraSync && postState.InaraProfile is null;
            bool missingBgs = cfg.EnableEliteBgsWatchlist && postState.WatchedBgsFactions.Count == 0;
            bool missingGalnet = _galnetService.Articles.Count == 0;

            if (missingFrontier || missingEdsm || missingInara || missingBgs || missingGalnet)
            {
                _startupRetryScheduled = true;
                ObserveBackgroundTask("Delayed Integrations Retry", Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), shutdownToken).ConfigureAwait(false);
                    if (shutdownToken.IsCancellationRequested || _isExplicitExit || Dispatcher.HasShutdownStarted)
                        return;
                    var retryTasks = new List<Task>();
                    var latest = _fileWatcher.State;
                    if (cfg.EnableFrontierCapi && _frontierCapi.IsConnected && !_frontierCapi.HasSyncedFleetCarrier)
                        retryTasks.Add(_frontierCapi.SyncAllAsync(includeDockedEndpoints: latest.Docked));
                    if (cfg.EnableEdsmSync && !string.IsNullOrWhiteSpace(latest.CurrentSystem) && latest.CurrentSystem != "---" && latest.EdsmDiscoveryIntel is null)
                    {
                        retryTasks.Add(_communitySync.FetchEdsmDiscoveryAndFactionsAsync(latest.CurrentSystem));
                        retryTasks.Add(_communitySync.FetchEdsmSystemIntelAsync(latest.CurrentSystem));
                    }
                    if (cfg.EnableInaraSync && latest.InaraProfile is null)
                        retryTasks.Add(_communitySync.FetchInaraCommanderProfileAsync());
                    if (cfg.EnableEliteBgsWatchlist && latest.WatchedBgsFactions.Count == 0)
                        retryTasks.Add(_eliteBgsWatchlist.RefreshAsync());
                    if (_galnetService.Articles.Count == 0)
                        retryTasks.Add(_galnetService.RefreshAsync(_uiLanguage));

                    if (retryTasks.Count > 0)
                    {
                        try { await Task.WhenAll(retryTasks).ConfigureAwait(false); } catch { }
                        if (!shutdownToken.IsCancellationRequested && !_isExplicitExit && !Dispatcher.HasShutdownStarted)
                            await Dispatcher.InvokeAsync(() => RefreshServiceHealthUi(forceOverlay: false));
                    }
                }, shutdownToken));
            }
        }
    }

    private void BtnExitApp_Click(object sender, RoutedEventArgs e)
    {
        ExitApplicationDefinitively();
    }

    private void RefreshWebCertificateTrustUi()
    {
        if (BtnTrustWebCertificate is null || _webServer is null)
            return;

        if (!_webServer.IsRunning)
        {
            BtnTrustWebCertificate.IsEnabled = false;
            BtnTrustWebCertificate.Content = "🔒 Trust HTTPS Cert (PWA)";
            return;
        }

        BtnTrustWebCertificate.IsEnabled = true;
        bool trusted = _webServer.IsCertificateTrusted;
        BtnTrustWebCertificate.Content = trusted ? "🔓 Remove Trusted HTTPS Cert" : "🔒 Trust HTTPS Cert (PWA)";
    }

    private async void BtnTrustWebCertificate_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Trust HTTPS Certificate", () =>
        {
            bool ok = _webServer.IsCertificateTrusted
                ? _webServer.TryUntrustCertificate(out string msg)
                : _webServer.TryTrustCertificate(out msg);
            SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
            RefreshWebCertificateTrustUi();
            return Task.CompletedTask;
        });

}
