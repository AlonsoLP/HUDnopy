// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/MainWindow/MainWindow.Integrations.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: UI handlers for the Web HUD server, QR pairing, EDDN/EDSM/Inara, and Frontier cAPI.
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
using HUDnopy.Services.Integrations;
using HUDnopy.Localization;
using HUDnopy.UI.Views;

namespace HUDnopy;

/// <summary>
/// UI handlers for the Web HUD server, QR pairing, EDDN/EDSM/Inara, and Frontier cAPI.
/// </summary>
public partial class MainWindow
{
    private readonly Dictionary<System.Windows.Controls.Button, (DateTimeOffset UntilUtc, string BaseText, string? UiTextKey)> _buttonCooldowns = new();
    private System.Windows.Threading.DispatcherTimer? _buttonCooldownTimer;
    private string _lastWebUrlsSig = "";

    private bool IsButtonOnCooldown(System.Windows.Controls.Button? btn) =>
        btn is not null &&
        _buttonCooldowns.TryGetValue(btn, out var entry) &&
        entry.UntilUtc > DateTimeOffset.UtcNow;

    private void ApplyButtonCooldown(System.Windows.Controls.Button? btn, int seconds, string? settingsTextKey = null, bool enableWhenZero = true)
    {
        if (btn is null || _isExplicitExit || Dispatcher.HasShutdownStarted)
            return;
        if (seconds <= 0)
        {
            if (!_buttonCooldowns.ContainsKey(btn))
                btn.IsEnabled = enableWhenZero;
            return;
        }

        string baseText = _buttonCooldowns.TryGetValue(btn, out var existing)
            ? existing.BaseText
            : (btn.Content?.ToString() ?? "");
        _buttonCooldowns[btn] = (DateTimeOffset.UtcNow.AddSeconds(seconds), baseText, settingsTextKey);
        btn.IsEnabled = false;
        btn.Content = $"⏳ {seconds}s";

        if (_buttonCooldownTimer is null)
        {
            _buttonCooldownTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _buttonCooldownTimer.Tick += (_, _) => TickButtonCooldowns();
        }
        if (!_buttonCooldownTimer.IsEnabled)
            _buttonCooldownTimer.Start();
    }

    private void TickButtonCooldowns()
    {
        if (_buttonCooldowns.Count == 0)
        {
            _buttonCooldownTimer?.Stop();
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var expired = new List<System.Windows.Controls.Button>();
        var t = SettingsTranslations.ForLanguage(_uiLanguage);
        var fl = FlightTranslations.ForLanguage(_uiLanguage);
        var ops = OperationsTranslations.ForLanguage(_uiLanguage);

        foreach (var kvp in _buttonCooldowns.ToList())
        {
            var btn = kvp.Key;
            var (untilUtc, baseText, textKey) = kvp.Value;
            if (now >= untilUtc)
            {
                expired.Add(btn);
                string restored = !string.IsNullOrEmpty(textKey) &&
                                  (t.TryGetValue(textKey, out string? localized) ||
                                   fl.TryGetValue(textKey, out localized) ||
                                   ops.TryGetValue(textKey, out localized))
                    ? localized
                    : baseText;
                btn.Content = restored;
                if (ReferenceEquals(btn, _settingsView?.BtnFrontierSyncNow))
                    btn.IsEnabled = _frontierCapi.IsConnected && Volatile.Read(ref _frontierCapiOpsInFlight) == 0;
                else if (ReferenceEquals(btn, _settingsView?.BtnDownloadSpanshFactionsDump))
                    btn.IsEnabled = !_spanshFactionsDump.GetStatus().IsDownloading;
                else
                    btn.IsEnabled = true;
            }
            else
            {
                int rem = Math.Max(1, (int)Math.Ceiling((untilUtc - now).TotalSeconds));
                btn.IsEnabled = false;
                btn.Content = $"⏳ {rem}s";
            }
        }

        foreach (var b in expired)
            _buttonCooldowns.Remove(b);
        if (_buttonCooldowns.Count == 0)
            _buttonCooldownTimer?.Stop();
    }

    internal void StopButtonCooldownTimer()
    {
        _buttonCooldownTimer?.Stop();
        _buttonCooldowns.Clear();
    }

    private void RefreshWebServerUi()
    {
        BtnOpenWebHeader.IsEnabled = _webServer.IsRunning;
        BtnOpenWebHeader.Visibility = _configService.Current.AutoStartWebServer ? Visibility.Visible : Visibility.Collapsed;

        if (_settingsView is not { } sv)
            return;

        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        string[] urls = _webServer.IsRunning ? _webServer.GetAccessUrls().ToArray() : Array.Empty<string>();
        string urlsSig = string.Join('|', urls);
        if (!string.Equals(urlsSig, _lastWebUrlsSig, StringComparison.Ordinal) || sv.LstWebUrls.ItemsSource is null)
        {
            _lastWebUrlsSig = urlsSig;
            sv.LstWebUrls.ItemsSource = urls;
        }
        sv.LstWebUrls.Visibility = urls.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateWebUrlListHeight(urls.Length);

        RefreshWebCertificateTrustUi();
        int activePort;
        lock (ConfigService.StateSyncRoot)
            activePort = _webServer.IsRunning && _webServer.CurrentPort > 0 ? _webServer.CurrentPort : _configService.Current.WebServerPort;
        if (sv.TxtHardwareApiEndpoint is not null)
            sv.TxtHardwareApiEndpoint.Text = $"https://127.0.0.1:{activePort}/api/hardware/state  |  /api/hardware/catalog  |  /ws/hardware";
        if (sv.TxtHardwareClientsStatus is not null)
        {
            bool hwApiEnabled;
            lock (ConfigService.StateSyncRoot)
                hwApiEnabled = _configService.Current.EnableHardwareApi;
            int hwClients = _webServer.ConnectedHardwareClientCount;
            if (!hwApiEnabled)
            {
                sv.TxtHardwareClientsStatus.Text = text["hardwareClientsDisabled"];
                sv.TxtHardwareClientsStatus.SetResourceReference(TextBlock.ForegroundProperty, "HudMutedBrush");
            }
            else if (hwClients > 0)
            {
                sv.TxtHardwareClientsStatus.Text = string.Format(text["hardwareClientsConnectedFmt"], hwClients);
                sv.TxtHardwareClientsStatus.SetResourceReference(TextBlock.ForegroundProperty, "HudOkBrush");
            }
            else
            {
                sv.TxtHardwareClientsStatus.Text = text["hardwareClientsNone"];
                sv.TxtHardwareClientsStatus.SetResourceReference(TextBlock.ForegroundProperty, "HudMutedBrush");
            }
        }
        if (sv.TxtMcpEndpoint is not null)
            sv.TxtMcpEndpoint.Text = $"https://127.0.0.1:{activePort}/mcp";
        if (sv.TxtPrometheusEndpoint is not null)
            sv.TxtPrometheusEndpoint.Text = $"https://127.0.0.1:{activePort}/metrics";
        sv.WebServerOptionsPanel.Visibility = _configService.Current.AutoStartWebServer ? Visibility.Visible : Visibility.Collapsed;
        sv.BtnOpenWebConfig.IsEnabled = _webServer.IsRunning;
        sv.BtnCopyWebUrl.IsEnabled = _webServer.IsRunning;

        var connectedClients = _webServer.GetConnectedClients();
        bool hasError = !_webServer.IsRunning &&
                        _configService.Current.AutoStartWebServer &&
                        _webServer.StatusMessage.StartsWith("Error", StringComparison.Ordinal);

        if (_webServer.IsRunning)
        {
            sv.TxtWebServerStatus.Text = text["webStatusActive"];
            sv.TxtWebServerStatus.SetResourceReference(TextBlock.ForegroundProperty, "HudOkBrush");
            sv.WebStatusPill.SetResourceReference(Border.BorderBrushProperty, "HudOkBrush");
            sv.WebStatusPill.ToolTip = null;
        }
        else if (hasError)
        {
            sv.TxtWebServerStatus.Text = text["webStatusError"];
            sv.TxtWebServerStatus.SetResourceReference(TextBlock.ForegroundProperty, "HudDangerBrush");
            sv.WebStatusPill.SetResourceReference(Border.BorderBrushProperty, "HudDangerBrush");
            sv.WebStatusPill.ToolTip = string.Format(text["webError"], _webServer.StatusMessage);
        }
        else
        {
            sv.TxtWebServerStatus.Text = text["webStatusStopped"];
            sv.TxtWebServerStatus.SetResourceReference(TextBlock.ForegroundProperty, "HudMutedBrush");
            sv.WebStatusPill.SetResourceReference(Border.BorderBrushProperty, "HudBorderBrush");
            sv.WebStatusPill.ToolTip = null;
        }

        var blockedIps = _webServer.GetBlockedIps();
        if (sv.LblExpWebClients is not null)
        {
            sv.LblExpWebClients.Text = blockedIps.Count > 0
                ? $"{text["webGroupClients"]} ({connectedClients.Count} · {string.Format(text["webBlockedIpsTitle"], blockedIps.Count)})"
                : $"{text["webGroupClients"]} ({connectedClients.Count})";
        }
        if (sv.BtnDisconnectWebClients is not null)
            sv.BtnDisconnectWebClients.Visibility = _webServer.IsRunning && connectedClients.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (sv.TxtWebNoClients is not null)
            sv.TxtWebNoClients.Visibility = connectedClients.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (sv.WebClientsListPanel is not null)
        {
            sv.WebClientsListPanel.Children.Clear();
            var buttonStyle = TryFindResource("HudButtonStyle") as Style;
            foreach (var client in connectedClients)
            {
                var rowBorder = new Border
                {
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(10, 6, 10, 6),
                    Margin = new Thickness(0, 0, 0, 6)
                };
                rowBorder.SetResourceReference(Border.BackgroundProperty, "HudPanelAltBrush");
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
                var clientLbl = new TextBlock
                {
                    Text = $"{client.RemoteAddress} · {client.DeviceLabel}",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap
                };
                clientLbl.SetResourceReference(TextBlock.ForegroundProperty, "HudTextBrush");
                infoStack.Children.Add(clientLbl);
                var clientTimeLbl = new TextBlock
                {
                    Text = client.ConnectedAtUtc.ToLocalTime().ToString("HH:mm:ss"),
                    FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                    FontSize = 11.5
                };
                clientTimeLbl.SetResourceReference(TextBlock.ForegroundProperty, "HudMutedBrush");
                infoStack.Children.Add(clientTimeLbl);
                dock.Children.Add(infoStack);

                rowBorder.Child = dock;
                sv.WebClientsListPanel.Children.Add(rowBorder);
            }
            if (sv.ExpWebClients?.IsExpanded == true)
                ScheduleDesktopFontScale(sv.WebClientsListPanel);
        }

        if (sv.WebBlockedIpsSection is not null && sv.WebBlockedIpsPanel is not null)
        {
            sv.WebBlockedIpsSection.Visibility = blockedIps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (sv.TxtWebBlockedIpsTitle is not null)
                sv.TxtWebBlockedIpsTitle.Text = string.Format(text["webBlockedIpsTitle"], blockedIps.Count);
            if (sv.BtnUnblockAllWebIps is not null)
                sv.BtnUnblockAllWebIps.Visibility = blockedIps.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

            sv.WebBlockedIpsPanel.Children.Clear();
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
                var blockedLbl = new TextBlock
                {
                    Text = ip,
                    FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                };
                blockedLbl.SetResourceReference(TextBlock.ForegroundProperty, "HudTextBrush");
                row.Children.Add(blockedLbl);
                sv.WebBlockedIpsPanel.Children.Add(row);
            }
            if (sv.ExpWebClients?.IsExpanded == true && blockedIps.Count > 0)
                ScheduleDesktopFontScale(sv.WebBlockedIpsSection);
        }

        bool hasCode = _webServer.SessionCode is not null;
        sv.BtnCopyWebSessionCode.Content = _webServer.SessionCode is string code ? string.Format(text["webSessionCode"], code) : "";
        if (sv.WebSessionCodeRow is not null)
            sv.WebSessionCodeRow.Visibility = hasCode ? Visibility.Visible : Visibility.Collapsed;

        bool isLocalMode = string.Equals(_configService.Current.WebAccessMode, "local", StringComparison.Ordinal);

        if (sv.TxtWebLocalOnlyHint is not null)
            sv.TxtWebLocalOnlyHint.Visibility = isLocalMode ? Visibility.Visible : Visibility.Collapsed;

        sv.TxtWebCertificateFingerprint.Text = _webServer.CertificateFingerprint is string fingerprint
            ? string.Format(text["webFingerprint"], fingerprint) : "";
        sv.TxtWebCertificateFingerprint.Visibility = _webServer.CertificateFingerprint is null ? Visibility.Collapsed : Visibility.Visible;
        if (sv.BtnExportWebCertificate is not null)
        {
            sv.BtnExportWebCertificate.Visibility = isLocalMode ? Visibility.Collapsed : Visibility.Visible;
            sv.BtnExportWebCertificate.IsEnabled = _webServer.CertificateFingerprint is not null;
        }
        if (sv.ConfigAccessSection is not null)
            sv.ConfigAccessSection.Visibility = isLocalMode ? Visibility.Collapsed : Visibility.Visible;

        // Live summaries in the 3 collapsible accordion headers
        if (sv.LblExpWebConnect is not null)
        {
            string connectTitle = text[isLocalMode ? "webGroupConnectLocal" : "webGroupConnect"];
            string preferredUrl = urls.FirstOrDefault(static u => !IsLoopbackUrl(u)) ?? urls.FirstOrDefault() ?? "";
            sv.LblExpWebConnect.Text = string.IsNullOrEmpty(preferredUrl)
                ? connectTitle
                : $"{connectTitle} ({preferredUrl})";
        }
        if (sv.LblExpWebNetwork is not null)
        {
            string modeKey = _configService.Current.WebAccessMode switch
            {
                "open" => "webModeOpen",
                "code" => "webModeCode",
                "vpn" => "webModeVpn",
                _ => "webModeLocal"
            };
            sv.LblExpWebNetwork.Text = $"{text["webGroupNetwork"]} (:{_configService.Current.WebServerPort} · {text[modeKey]})";
        }
        if (sv.LblExpWebSecurity is not null)
        {
            string certState = _webServer.IsCertificateTrusted ? text["webCertTrusted"] : text["webCertSelfSigned"];
            sv.LblExpWebSecurity.Text = $"{text["webGroupSecurity"]} ({certState})";
        }

        UpdatePendingPortIndicator();
        UpdateWebQrCode(urls);
    }

    private void UpdatePendingPortIndicator()
    {
        if (_settingsView is not { } sv) return;
        if (sv.BtnApplyWebPort is null || sv.TxtConfigPort is null)
            return;

        bool changed = _webServer.IsRunning &&
                       int.TryParse(sv.TxtConfigPort.Text.Trim(), out int editedPort) &&
                       editedPort >= 1024 && editedPort <= 65535 &&
                       editedPort != _webServer.CurrentPort;
        sv.BtnApplyWebPort.Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void LstWebUrls_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_webServer is null)
            return;
        if (sv.LstWebUrls.SelectedItem is string selectedUrl)
            UpdateWebQrCode(new[] { selectedUrl });
    }

    private static bool IsLoopbackUrl(string url) =>
        url.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("127.0.0.1", StringComparison.Ordinal) ||
        url.Contains("[::1]", StringComparison.Ordinal);

    private void UpdateWebQrCode(string[] urls)
    {
        if (_settingsView is not { } sv) return;
        if (sv.ImgWebQrCode is null || sv.WebQrContainer is null)
            return;

        bool isLocalMode = string.Equals(_configService.Current.WebAccessMode, "local", StringComparison.Ordinal);
        if (isLocalMode || !_webServer.IsRunning || urls.Length == 0)
        {
            sv.ImgWebQrCode.Source = null;
            sv.WebQrContainer.Visibility = Visibility.Collapsed;
            return;
        }

        // Only generate a QR code for reachable LAN/VPN URLs (never for localhost/loopback)
        string? preferred = sv.LstWebUrls.SelectedItem as string
            ?? urls.FirstOrDefault(static u => !IsLoopbackUrl(u));

        if (string.IsNullOrWhiteSpace(preferred) || IsLoopbackUrl(preferred))
        {
            sv.ImgWebQrCode.Source = null;
            sv.WebQrContainer.Visibility = Visibility.Collapsed;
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

        sv.ImgWebQrCode.Source = HUDnopy.UI.WpfQrCodeRenderer.CreateQrImage(qrPayload, qrFg, qrBg);
        sv.WebQrContainer.Visibility = sv.ImgWebQrCode.Source is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    internal async void CmbWebAccessMode_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        await RunUiAsync("Web Access Mode", async () =>
        {
            if (_settingsView is not { } sv) return;
            UpdateVpnOptionsVisibility();
            if (!_suppressEvents && !_applyingWebSettings && sv.CmbWebAccessMode.SelectedValue is string)
                await ApplyWebSettingsAsync(useEditedPort: false);
        });

    internal async void CmbWebVpnInterface_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        await RunUiAsync("Web VPN Interface", async () =>
        {
            if (_settingsView is not { } sv) return;
            if (!_suppressEvents && !_refreshingVpnInterfaces && !_applyingWebSettings &&
                sv.CmbWebAccessMode.SelectedValue as string == "vpn" && sv.CmbWebVpnInterface.SelectedValue is string)
                await ApplyWebSettingsAsync(useEditedPort: false);
        });

    private void UpdateVpnOptionsVisibility()
    {
        if (_settingsView is not { } sv) return;
        if (sv.WebVpnPanel is not null && sv.CmbWebAccessMode is not null)
            sv.WebVpnPanel.Visibility = sv.CmbWebAccessMode.SelectedValue as string == "vpn" ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void BtnRefreshVpnInterfaces_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is { } sv)
            RefreshVpnInterfaces(sv.CmbWebVpnInterface.SelectedValue as string);
    }

    private void RefreshVpnInterfaces(string? selectedId)
    {
        if (_settingsView is not { } sv) return;
        _refreshingVpnInterfaces = true;
        try
        {
            sv.CmbWebVpnInterface.ItemsSource = WebServerService.GetNetworkInterfaces();
            sv.CmbWebVpnInterface.SelectedValue = selectedId;
        }
        catch (System.Net.NetworkInformation.NetworkInformationException ex)
        {
            sv.CmbWebVpnInterface.ItemsSource = null;
            AppDiagnosticsLogger.Warn("WebHUD.VPN", $"Failed to enumerate VPN interfaces: {ex.Message}");
            SetStatusBarMessage($"⚠ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["webError"], AppDiagnosticsLogger.SanitizeText(ex.Message))}");
        }
        finally
        {
            _refreshingVpnInterfaces = false;
        }
    }

    private void UpdateWebUrlListHeight(int urlCount)
    {
        if (_settingsView is not { } sv) return;
        sv.LstWebUrls.Height = urlCount == 0 ? 0 : double.NaN;
    }

    internal async void ChkEnableWebServer_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Toggle Web HUD Server", async () =>
        {
            if (_settingsView is not { } sv) return;
            if (_applyingWebSettings || sv.ChkEnableWebServer is null || !sv.ChkEnableWebServer.IsEnabled)
                return;

            _applyingWebSettings = true;
            SetWebSettingsControlsEnabled(sv, enabled: false);
            try
            {
                try
                {
                    _configService.SetWebServerEnabled(sv.ChkEnableWebServer.IsChecked == true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
                {
                    sv.ChkEnableWebServer.IsChecked = _configService.Current.AutoStartWebServer;
                    SetStatusBarMessage($"⚠ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["webSaveError"], AppDiagnosticsLogger.SanitizeText(ex.Message))}");
                    return;
                }

                if (_configService.Current.AutoStartWebServer)
                {
                    string? mode = sv.CmbWebAccessMode.SelectedValue as string;
                    string vpnId = sv.CmbWebVpnInterface.SelectedValue as string ?? "";
                    if (mode != _configService.Current.WebAccessMode ||
                        (mode == "vpn" && (vpnId.Length == 0 || vpnId != _configService.Current.WebVpnInterfaceId)))
                        await ApplyWebSettingsAsync(useEditedPort: false, callerOwnsGate: true);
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
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                    SetWebSettingsControlsEnabled(sv, enabled: true);
                _applyingWebSettings = false;
            }
        });


    internal void ChkEnableEddnUpload_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents)
            return;
        bool eddnEnabled = sv.ChkEnableEddnUpload.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableEddnUpload = eddnEnabled;
        TrySaveConfig("EDDN Toggle");
        UpdateCommunitySyncVisibility();
        RefreshCommunitySyncStatus();
    }

    internal void ChkEnableEdsmSync_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents)
            return;
        bool edsmEnabled = sv.ChkEnableEdsmSync.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableEdsmSync = edsmEnabled;
        TrySaveConfig("EDSM Toggle");
        UpdateCommunitySyncVisibility();
        RefreshCommunitySyncStatus();
        string curSys = _fileWatcher.State.CurrentSystem;
        if (_configService.Current.EnableEdsmSync && !string.IsNullOrWhiteSpace(curSys) && curSys != "---")
            ObserveBackgroundTask("EDSM Toggle Sync", _communitySync.FetchEdsmDiscoveryAndFactionsAsync(curSys));
    }

    internal void ChkEnableInaraSync_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents)
            return;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableInaraSync = sv.ChkEnableInaraSync.IsChecked == true;
        TrySaveConfig("Inara Toggle");
        UpdateCommunitySyncVisibility();
        RefreshCommunitySyncStatus();
        UpdateFrontierCapiDataUi(GetDesktopSanitizedState());
    }

    private void UpdateCommunitySyncVisibility()
    {
        if (_settingsView is not { } sv) return;
        bool edsm = sv.ChkEnableEdsmSync?.IsChecked == true;
        bool inara = sv.ChkEnableInaraSync?.IsChecked == true;

        if (sv.EdsmOptionsPanel is not null)
            sv.EdsmOptionsPanel.Visibility = edsm ? Visibility.Visible : Visibility.Collapsed;
        if (sv.InaraOptionsPanel is not null)
            sv.InaraOptionsPanel.Visibility = inara ? Visibility.Visible : Visibility.Collapsed;
        RefreshIntegrationHeaderBadges();
    }

    internal void TxtEdsmApiKey_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _settingsView is not { } sv)
            return;
        SaveEdsmApiKeyFromUi(sv);
    }

    internal void TxtInaraApiKey_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _settingsView is not { } sv)
            return;
        SaveInaraApiKeyFromUi(sv);
    }

    private bool SaveEdsmApiKeyFromUi(HUDnopy.UI.Views.SettingsView sv)
    {
        string edsmKey = sv.TxtEdsmApiKey.Text.Trim();
        lock (ConfigService.StateSyncRoot)
        {
            if (string.Equals(_configService.Current.EdsmApiKey, edsmKey, StringComparison.Ordinal))
                return true;
            _configService.Current.EdsmApiKey = edsmKey;
        }
        bool saved = TrySaveConfig("EDSM API Key");
        RefreshCommunitySyncStatus();
        return saved;
    }

    private bool SaveInaraApiKeyFromUi(HUDnopy.UI.Views.SettingsView sv)
    {
        string inaraKey = sv.TxtInaraApiKey.Text.Trim();
        lock (ConfigService.StateSyncRoot)
        {
            if (string.Equals(_configService.Current.InaraApiKey, inaraKey, StringComparison.Ordinal))
                return true;
            _configService.Current.InaraApiKey = inaraKey;
        }
        bool saved = TrySaveConfig("Inara API Key");
        RefreshCommunitySyncStatus();
        return saved;
    }

    internal void BtnSaveEdsm_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (!SaveEdsmApiKeyFromUi(sv))
            return;
        RefreshCommunitySyncStatus();
        SetStatusBarMessage($"✓ EDSM · {SettingsTranslations.ForLanguage(_uiLanguage)["communitySyncSaved"]}");
    }

    internal void BtnSaveInara_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (!SaveInaraApiKeyFromUi(sv))
            return;
        RefreshCommunitySyncStatus();
        SetStatusBarMessage($"✓ Inara · {SettingsTranslations.ForLanguage(_uiLanguage)["communitySyncSaved"]}");
    }

    internal async void BtnSyncEdsm_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("EDSM Sync", async () =>
        {
            if (_settingsView is not { } sv) return;
            if (sv.BtnTestEdsmCommunitySync is { IsEnabled: false }) return;
            if (sv.BtnTestEdsmCommunitySync is not null) sv.BtnTestEdsmCommunitySync.IsEnabled = false;
            try
            {
                SaveEdsmApiKeyFromUi(sv);
                var (ok, summary) = await _communitySync.SyncEdsmAsync();
                if (_isExplicitExit || Dispatcher.HasShutdownStarted) return;
                RefreshServiceHealthUi();
                SetStatusBarMessage(ok ? $"✓ {summary}" : $"⚠ {summary}");
            }
            finally
            {
                ApplyButtonCooldown(sv.BtnTestEdsmCommunitySync, _communitySync.GetEdsmSyncCooldownSeconds(), "testCommunitySync");
            }
        });

    internal async void BtnSyncInara_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Inara Sync", async () =>
        {
            if (_settingsView is not { } sv) return;
            if (sv.BtnTestInaraCommunitySync is { IsEnabled: false }) return;
            if (sv.BtnTestInaraCommunitySync is not null) sv.BtnTestInaraCommunitySync.IsEnabled = false;
            try
            {
                SaveInaraApiKeyFromUi(sv);
                var (ok, summary) = await _communitySync.SyncInaraAsync();
                if (_isExplicitExit || Dispatcher.HasShutdownStarted) return;
                RefreshServiceHealthUi();
                SetStatusBarMessage(ok ? $"✓ {summary}" : $"⚠ {summary}");
            }
            finally
            {
                ApplyButtonCooldown(sv.BtnTestInaraCommunitySync, _communitySync.GetInaraSyncCooldownSeconds(), "testCommunitySync");
            }
        });

    private void RefreshCommunitySyncStatus()
    {
        RefreshServiceHealthUi();
    }

    // =========================================================================
    // Frontier Companion API (cAPI — OAuth 2.0 + PKCE)
    // =========================================================================

    internal void ChkEnableFrontierCapi_Click(object sender, RoutedEventArgs e)
    {
        SaveFrontierCapiConfig();
        RefreshFrontierCapiUi();
    }

    private void SaveFrontierCapiConfig()
    {
        if (_settingsView is not { } sv) return;
        bool capiEnabled = sv.ChkEnableFrontierCapi.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableFrontierCapi = capiEnabled;
        TrySaveConfig("Frontier cAPI Config");
    }

    private void RefreshFrontierCapiUi()
    {
        if (_settingsView is not { } sv) return;
        if (sv.FrontierCapiOptionsPanel is null)
            return;

        bool enabled = sv.ChkEnableFrontierCapi.IsChecked == true;
        sv.FrontierCapiOptionsPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;

        bool connected = _frontierCapi.IsConnected;
        bool busy = Volatile.Read(ref _frontierCapiOpsInFlight) != 0;
        sv.BtnFrontierAuthorize.IsEnabled = !busy;
        if (!IsButtonOnCooldown(sv.BtnFrontierSyncNow))
            sv.BtnFrontierSyncNow.IsEnabled = connected && !busy;
        sv.BtnFrontierDisconnect.IsEnabled = connected && !busy;
        RefreshIntegrationHeaderBadges();
        RefreshServiceHealthUi();
    }

    private int _frontierCapiOpsInFlight;

    internal async void BtnFrontierAuthorize_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Frontier cAPI Authorize", async () =>
        {
            if (_settingsView is not { } sv) return;
            if (Interlocked.CompareExchange(ref _frontierCapiOpsInFlight, 1, 0) != 0)
                return;
            SaveFrontierCapiConfig();
            RefreshFrontierCapiUi();
            try
            {
                var (ok, msg) = await _frontierCapi.AuthorizeAsync();
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
                RefreshFrontierCapiUi();
                if (ok)
                {
                    var (syncOk, syncSummary) = await _frontierCapi.SyncAllAsync(includeDockedEndpoints: _fileWatcher.State.Docked, bypassCooldown: true);
                    if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                        return;
                    SetStatusBarMessage(syncOk ? $"✓ {syncSummary}" : $"⚠ {syncSummary}");
                    ApplyButtonCooldown(sv.BtnFrontierSyncNow, _frontierCapi.GetSyncCooldownSeconds(), "frontierSyncBtn");
                }
            }
            finally
            {
                Interlocked.Exchange(ref _frontierCapiOpsInFlight, 0);
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                    RefreshFrontierCapiUi();
            }
        });

    internal async void BtnFrontierSyncNow_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Frontier cAPI Sync", async () =>
        {
            if (_settingsView is not { } sv) return;
            if (Interlocked.CompareExchange(ref _frontierCapiOpsInFlight, 1, 0) != 0)
                return;
            SaveFrontierCapiConfig();
            RefreshFrontierCapiUi();
            try
            {
                var (ok, summary) = await _frontierCapi.SyncAllAsync(includeDockedEndpoints: _fileWatcher.State.Docked);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                SetStatusBarMessage(ok ? $"✓ {summary}" : $"⚠ {summary}");
            }
            finally
            {
                Interlocked.Exchange(ref _frontierCapiOpsInFlight, 0);
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                {
                    RefreshFrontierCapiUi();
                    ApplyButtonCooldown(sv.BtnFrontierSyncNow, _frontierCapi.GetSyncCooldownSeconds(), "frontierSyncBtn", enableWhenZero: _frontierCapi.IsConnected);
                }
            }
        });

    internal void BtnFrontierDisconnect_Click(object sender, RoutedEventArgs e)
    {
        _frontierCapi.Disconnect();
        RefreshFrontierCapiUi();
        SetStatusBarMessage(SettingsTranslations.ForLanguage(_uiLanguage)["frontierDisconnected"]);
    }

    private string _lastCarrierCargoSignature = "";
    private IReadOnlyList<CarrierCargoItem>? _lastCarrierCargoSource;
    private IReadOnlyList<string>? _lastCarrierServicesSource;
    private InaraCommanderProfile? _lastInaraProfileSource;
    private bool _lastInaraProfileSyncOn;
    private IReadOnlyList<CarrierMarketOrderItem>? _lastCarrierOrdersSource;
    private IReadOnlyList<CommunityGoalItem>? _lastCommunityGoalsSource;
    private int _lastCgCargoCapacity = -1;

    private void UpdateFrontierCapiDataUi(ShipState s)
    {
        if (ViewNavigation.CarrierCargoCard is not null && ViewNavigation.GridCarrierCargo is not null)
        {
            if (s.CarrierCargo.Count == 0 && s.CarrierMarketOrders.Count == 0)
            {
                _lastCarrierCargoSource = s.CarrierCargo;
                _lastCarrierOrdersSource = s.CarrierMarketOrders;
                ViewNavigation.CarrierCargoCard.Visibility = Visibility.Collapsed;
                if (ViewNavigation.CarrierCargoCard.Parent is Grid carrierSplitEmpty)
                    UpdateResponsiveSplit(carrierSplitEmpty);
                if (_lastCarrierCargoSignature.Length > 0 || ViewNavigation.GridCarrierCargo.ItemsSource is not null)
                {
                    _lastCarrierCargoSignature = "";
                    ViewNavigation.GridCarrierCargo.ItemsSource = null;
                }
            }
            else if (!ReferenceEquals(s.CarrierCargo, _lastCarrierCargoSource) ||
                     !ReferenceEquals(s.CarrierMarketOrders, _lastCarrierOrdersSource))
            {
                _lastCarrierCargoSource = s.CarrierCargo;
                _lastCarrierOrdersSource = s.CarrierMarketOrders;
                var unifiedCarrier = UnifiedDataMerger.BuildUnifiedCarrierInventory(s.CarrierCargo, s.CarrierMarketOrders);
                ViewNavigation.CarrierCargoCard.Visibility = unifiedCarrier.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                if (ViewNavigation.CarrierCargoCard.Parent is Grid carrierSplit)
                    UpdateResponsiveSplit(carrierSplit);
                if (unifiedCarrier.Count > 0)
                {
                    string sig = string.Join('|', unifiedCarrier.Select(static r => $"{r.Commodity}:{r.StockDisplay}:{r.OrderType}:{r.MarketSummary}"));
                    if (!string.Equals(sig, _lastCarrierCargoSignature, StringComparison.Ordinal))
                    {
                        _lastCarrierCargoSignature = sig;
                        ViewNavigation.GridCarrierCargo.ItemsSource = unifiedCarrier;
                    }
                }
                else if (_lastCarrierCargoSignature.Length > 0 || ViewNavigation.GridCarrierCargo.ItemsSource is not null)
                {
                    _lastCarrierCargoSignature = "";
                    ViewNavigation.GridCarrierCargo.ItemsSource = null;
                }
            }
        }

        if (ViewNavigation.CarrierServicesCard is not null && ViewNavigation.TxtCarrierServices is not null &&
            !ReferenceEquals(s.CarrierServices, _lastCarrierServicesSource))
        {
            _lastCarrierServicesSource = s.CarrierServices;
            bool hasServices = s.CarrierServices.Count > 0;
            ViewNavigation.CarrierServicesCard.Visibility = hasServices ? Visibility.Visible : Visibility.Collapsed;
            if (hasServices)
                ViewNavigation.TxtCarrierServices.Text = string.Join(" · ", s.CarrierServices);
        }

        if (ViewInventory.StoredShipsCard is not null && ViewInventory.GridStoredShips is not null)
        {
            bool hasShips = s.StoredShips.Count > 0;
            ViewInventory.StoredShipsCard.Visibility = Visibility.Visible;
            if (hasShips && !ReferenceEquals(ViewInventory.GridStoredShips.ItemsSource, s.StoredShips))
                ViewInventory.GridStoredShips.ItemsSource = s.StoredShips;
            else if (!hasShips && ViewInventory.GridStoredShips.ItemsSource is not null)
                ViewInventory.GridStoredShips.ItemsSource = null;
        }

        if (ViewInventory.StoredModulesCard is not null && ViewInventory.GridStoredModules is not null)
            UpdateStoredModulesOptimizerUi(s);

        if (ViewOperations.CommunityGoalsCard is not null && ViewOperations.GridCommunityGoals is not null)
        {
            bool hasCgs = s.CommunityGoals.Count > 0;
            ViewOperations.CommunityGoalsCard.Visibility = Visibility.Visible;
            if (hasCgs &&
                (!ReferenceEquals(_lastCommunityGoalsSource, s.CommunityGoals) || _lastCgCargoCapacity != s.CargoCapacity))
            {
                _lastCommunityGoalsSource = s.CommunityGoals;
                _lastCgCargoCapacity = s.CargoCapacity;
                var projectedCgs = new List<CommunityGoalItem>(s.CommunityGoals.Count);
                foreach (var cg in s.CommunityGoals)
                {
                    var copy = cg.Snapshot();
                    copy.ShipCargoCapacityHint = s.CargoCapacity;
                    projectedCgs.Add(copy);
                }
                ViewOperations.GridCommunityGoals.ItemsSource = projectedCgs;
            }
            else if (!hasCgs && ViewOperations.GridCommunityGoals.ItemsSource is not null)
            {
                _lastCommunityGoalsSource = null;
                ViewOperations.GridCommunityGoals.ItemsSource = null;
            }
        }

        if (ViewNavigation.BtnOpenInaraSystem is not null)
            ViewNavigation.BtnOpenInaraSystem.Visibility = _configService.Current.EnableInaraSync ? Visibility.Visible : Visibility.Collapsed;
        bool ardentOn = _configService.Current.EnableArdentMarketApi;
        if (ViewInventory.ArdentMarketCard is not null)
            ViewInventory.ArdentMarketCard.Visibility = ardentOn ? Visibility.Visible : Visibility.Collapsed;
        if (ViewInventory.TabInvMarketArdent is not null)
            ViewInventory.TabInvMarketArdent.Visibility = ardentOn ? Visibility.Visible : Visibility.Collapsed;
        if (!ardentOn && ViewInventory.InvMarketDeckTabs?.SelectedIndex == 3)
            ViewInventory.InvMarketDeckTabs.SelectedIndex = 0;
        if (ViewNavigation.GalpediaCard is not null)
            ViewNavigation.GalpediaCard.Visibility = _configService.Current.EnableGalpedia ? Visibility.Visible : Visibility.Collapsed;
        if (ViewNavigation.BtnFetchNearestDssa is not null)
            ViewNavigation.BtnFetchNearestDssa.Visibility = _configService.Current.EnableEdastroDssa ? Visibility.Visible : Visibility.Collapsed;

        if (ViewActivity.InaraProfileCard is not null && ViewActivity.TxtInaraProfileSummary is not null)
        {
            bool inaraOn = _configService.Current.EnableInaraSync;
            if (!ReferenceEquals(s.InaraProfile, _lastInaraProfileSource) || inaraOn != _lastInaraProfileSyncOn)
            {
                _lastInaraProfileSource = s.InaraProfile;
                _lastInaraProfileSyncOn = inaraOn;
                if (inaraOn && s.InaraProfile is { } ip && !string.IsNullOrWhiteSpace(ip.CommanderName))
                {
                    var parts = new List<string> { $"INARA · {ip.CommanderName}" };
                    if (!string.IsNullOrWhiteSpace(ip.SquadronName))
                        parts.Add(string.IsNullOrWhiteSpace(ip.SquadronRank) ? ip.SquadronName : $"{ip.SquadronName} ({ip.SquadronRank})");
                    if (!string.IsNullOrWhiteSpace(ip.PreferredAllegiance))
                        parts.Add(ip.PreferredAllegiance);
                    ViewActivity.TxtInaraProfileSummary.Text = string.Join("  ·  ", parts);
                    ViewActivity.InaraProfileCard.Visibility = Visibility.Visible;
                }
                else
                {
                    ViewActivity.InaraProfileCard.Visibility = Visibility.Collapsed;
                }
            }
        }

        if (ViewNavigation.BtnRefreshEliteBgs is not null)
        {
            bool showBgs = _configService.Current.EnableEliteBgsWatchlist || s.WatchedBgsFactions.Count > 0;
            ViewNavigation.BtnRefreshEliteBgs.Visibility = showBgs ? Visibility.Visible : Visibility.Collapsed;
        }
        if (ViewNavigation.TxtEliteBgsWatchlistStatus is not null)
        {
            ViewNavigation.TxtEliteBgsWatchlistStatus.Visibility = !string.IsNullOrWhiteSpace(ViewNavigation.TxtEliteBgsWatchlistStatus.Text)
                ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // =========================================================================
    // External Integrations v0.3.0 (Per-API Opt-In Toggles & Handlers)
    // =========================================================================

    private string _lastSyncedEliteBgsFactions = "";
    private string _lastSyncedDiscordWebhook = "";

    private void SyncIntegrationsUiFromConfig(bool forceOverwriteEditableText = false)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents)
            return;
        _suppressEvents = true;
        try
        {
            var cfg = _configService.Current;
            if (sv.ChkEnableSpanshSystemData is not null) sv.ChkEnableSpanshSystemData.IsChecked = cfg.EnableSpanshSystemData;
            if (sv.ChkEnableEddnUpload is not null) sv.ChkEnableEddnUpload.IsChecked = cfg.EnableEddnUpload;
            if (sv.ChkEnableEdsmSync is not null) sv.ChkEnableEdsmSync.IsChecked = cfg.EnableEdsmSync;
            if (sv.ChkEnableInaraSync is not null) sv.ChkEnableInaraSync.IsChecked = cfg.EnableInaraSync;
            if (sv.ChkEnableFrontierCapi is not null) sv.ChkEnableFrontierCapi.IsChecked = cfg.EnableFrontierCapi;
            if (sv.TxtEdsmApiKey is not null && forceOverwriteEditableText) sv.TxtEdsmApiKey.Text = cfg.EdsmApiKey ?? "";
            if (sv.TxtInaraApiKey is not null && forceOverwriteEditableText) sv.TxtInaraApiKey.Text = cfg.InaraApiKey ?? "";
            if (sv.ChkEnableMobilePush is not null) sv.ChkEnableMobilePush.IsChecked = cfg.EnableMobilePush;
            if (sv.MobilePushOptionsPanel is not null) sv.MobilePushOptionsPanel.Visibility = cfg.EnableMobilePush ? Visibility.Visible : Visibility.Collapsed;
            if (sv.ChkEnableRavenColonial is not null) sv.ChkEnableRavenColonial.IsChecked = cfg.EnableRavenColonial;
            if (sv.RavenColonialOptionsPanel is not null) sv.RavenColonialOptionsPanel.Visibility = cfg.EnableRavenColonial ? Visibility.Visible : Visibility.Collapsed;
            if (sv.ChkEnableObsOverlay is not null) sv.ChkEnableObsOverlay.IsChecked = cfg.EnableObsOverlay;
            if (sv.ObsOverlayOptionsPanel is not null) sv.ObsOverlayOptionsPanel.Visibility = cfg.EnableObsOverlay ? Visibility.Visible : Visibility.Collapsed;
            UpdateCommunitySyncVisibility();
            RefreshFrontierCapiUi();
            LoadV3IntegrationsConfigToUi(cfg, forceOverwriteEditableText);
            SyncWingSyncSettingsUi(forceOverwriteEditableText);
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private void LoadV3IntegrationsConfigToUi(AppConfig cfg, bool forceOverwriteEditableText = false)
    {
        if (_settingsView is not { } sv) return;
        if (sv.ChkEdsmAnnounceFirstDiscovery is not null) sv.ChkEdsmAnnounceFirstDiscovery.IsChecked = cfg.EdsmAnnounceFirstDiscovery;
        if (sv.ChkEnableSpanshFactionsDump is not null) sv.ChkEnableSpanshFactionsDump.IsChecked = cfg.EnableSpanshFactionsDump;
        if (sv.ChkSpanshFactionsAutoUpdate is not null) sv.ChkSpanshFactionsAutoUpdate.IsChecked = cfg.SpanshFactionsAutoUpdate;
        if (sv.ChkEnableEliteBgsWatchlist is not null) sv.ChkEnableEliteBgsWatchlist.IsChecked = cfg.EnableEliteBgsWatchlist;
        if (sv.TxtEliteBgsFactions is not null)
        {
            string bgsVal = cfg.EliteBgsWatchedFactions ?? "";
            if (forceOverwriteEditableText ||
                (!sv.TxtEliteBgsFactions.IsKeyboardFocusWithin &&
                 string.Equals(sv.TxtEliteBgsFactions.Text, _lastSyncedEliteBgsFactions, StringComparison.Ordinal)))
            {
                sv.TxtEliteBgsFactions.Text = bgsVal;
                _lastSyncedEliteBgsFactions = bgsVal;
            }
        }
        if (sv.TxtEliteBgsDeltaThreshold is not null && (forceOverwriteEditableText || !sv.TxtEliteBgsDeltaThreshold.IsKeyboardFocusWithin))
        {
            sv.TxtEliteBgsDeltaThreshold.Text = Math.Clamp(cfg.EliteBgsInfluenceAlertThreshold, 0.1, 25.0)
                .ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        }
        if (sv.ChkEnableArdentMarketApi is not null) sv.ChkEnableArdentMarketApi.IsChecked = cfg.EnableArdentMarketApi;
        if (sv.ChkEnableGalpedia is not null) sv.ChkEnableGalpedia.IsChecked = cfg.EnableGalpedia;
        if (sv.ChkEnableEdastroDssa is not null) sv.ChkEnableEdastroDssa.IsChecked = cfg.EnableEdastroDssa;
        if (sv.ChkEnableCanonnUpload is not null) sv.ChkEnableCanonnUpload.IsChecked = cfg.EnableCanonnUpload;
        if (sv.ChkEnableDiscord is not null) sv.ChkEnableDiscord.IsChecked = cfg.EnableDiscord;
        if (sv.TxtDiscordWebhookUrl is not null)
        {
            string hookVal = cfg.DiscordWebhookUrl ?? "";
            if (forceOverwriteEditableText ||
                (!sv.TxtDiscordWebhookUrl.IsKeyboardFocusWithin &&
                 string.Equals(sv.TxtDiscordWebhookUrl.Text, _lastSyncedDiscordWebhook, StringComparison.Ordinal)))
            {
                sv.TxtDiscordWebhookUrl.Text = hookVal;
                _lastSyncedDiscordWebhook = hookVal;
            }
        }
        if (sv.ChkDiscordWebhookElw is not null) sv.ChkDiscordWebhookElw.IsChecked = cfg.DiscordWebhookOnElw;
        if (sv.ChkDiscordWebhookCarrier is not null) sv.ChkDiscordWebhookCarrier.IsChecked = cfg.DiscordWebhookOnCarrierJump;
        if (sv.ChkDiscordWebhookBgs is not null) sv.ChkDiscordWebhookBgs.IsChecked = cfg.DiscordWebhookOnBgsAlert;

        UpdateV3IntegrationsVisibility();
        RefreshV3IntegrationsStatus();
    }

    private void UpdateV3IntegrationsVisibility()
    {
        bool factionsDumpEnabled = _settingsView is { } svFac
            ? svFac.ChkEnableSpanshFactionsDump.IsChecked == true
            : _configService.Current.EnableSpanshFactionsDump;
        if (ViewNavigation.SpanshFactionSearchBox is not null)
            ViewNavigation.SpanshFactionSearchBox.Visibility = factionsDumpEnabled ? Visibility.Visible : Visibility.Collapsed;
        bool bgsEnabled = _settingsView is { } svBgs
            ? svBgs.ChkEnableEliteBgsWatchlist.IsChecked == true
            : _configService.Current.EnableEliteBgsWatchlist;
        if (ViewNavigation.BtnRefreshEliteBgs is not null)
        {
            bool showBgs = bgsEnabled || (_fileWatcher?.State.WatchedBgsFactions.Count > 0);
            ViewNavigation.BtnRefreshEliteBgs.Visibility = showBgs ? Visibility.Visible : Visibility.Collapsed;
        }
        if (_settingsView is not { } sv)
            return;
        bool spanshSystemEnabled = sv.ChkEnableSpanshSystemData?.IsChecked == true;
        if (sv.SpanshCachePanel is not null)
            sv.SpanshCachePanel.Visibility = spanshSystemEnabled ? Visibility.Visible : Visibility.Collapsed;
        sv.SpanshFactionsDumpPanel.Visibility = factionsDumpEnabled ? Visibility.Visible : Visibility.Collapsed;
        sv.EliteBgsOptionsPanel.Visibility = bgsEnabled ? Visibility.Visible : Visibility.Collapsed;
        sv.DiscordOptionsPanel.Visibility = sv.ChkEnableDiscord.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        RefreshSpanshCacheUi();
        RefreshSpanshFactionsDumpUi();
        RefreshIntegrationHeaderBadges();
    }

    private void RefreshIntegrationHeaderBadges()
    {
        if (_settingsView is not { } sv)
            return;

        void SetBadge(System.Windows.Controls.Border? badge, System.Windows.Controls.TextBlock? text, bool enabled, bool warningHighlight = false, string? activeLabel = null)
        {
            if (badge is null || text is null)
                return;
            text.Text = enabled ? (activeLabel ?? "ON") : "OFF";
            string brushKey = !enabled ? "HudMutedBrush" : (warningHighlight ? "HudAccentBrush" : "HudOkBrush");
            text.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, brushKey);
            badge.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, enabled ? brushKey : "HudBorderBrush");
        }

        bool frontierOn = sv.ChkEnableFrontierCapi?.IsChecked == true;
        SetBadge(sv.BadgeIntFrontier, sv.TxtBadgeIntFrontier, frontierOn, warningHighlight: frontierOn && !_frontierCapi.IsConnected);
        SetBadge(sv.BadgeIntEdsm, sv.TxtBadgeIntEdsm, sv.ChkEnableEdsmSync?.IsChecked == true);
        SetBadge(sv.BadgeIntInara, sv.TxtBadgeIntInara, sv.ChkEnableInaraSync?.IsChecked == true);
        int commCount = (sv.ChkEnableEddnUpload?.IsChecked == true ? 1 : 0) +
                        (sv.ChkEnableCanonnUpload?.IsChecked == true ? 1 : 0);
        SetBadge(sv.BadgeIntCommunity, sv.TxtBadgeIntCommunity, commCount > 0, activeLabel: $"{commCount}/2");
        int spanshCount = (sv.ChkEnableSpanshSystemData?.IsChecked == true ? 1 : 0) +
                          (sv.ChkEnableSpanshFactionsDump?.IsChecked == true ? 1 : 0) +
                          (sv.ChkEnableEdastroDssa?.IsChecked == true ? 1 : 0) +
                          (sv.ChkEnableArdentMarketApi?.IsChecked == true ? 1 : 0) +
                          (sv.ChkEnableGalpedia?.IsChecked == true ? 1 : 0);
        SetBadge(sv.BadgeIntSpansh, sv.TxtBadgeIntSpansh, spanshCount > 0, activeLabel: $"{spanshCount}/5");
        SetBadge(sv.BadgeIntBgs, sv.TxtBadgeIntBgs, sv.ChkEnableEliteBgsWatchlist?.IsChecked == true);
        SetBadge(sv.BadgeIntDiscord, sv.TxtBadgeIntDiscord, sv.ChkEnableDiscord?.IsChecked == true);
        SetBadge(sv.BadgeIntMobilePush, sv.TxtBadgeIntMobilePush, sv.ChkEnableMobilePush?.IsChecked == true);
        SetBadge(sv.BadgeIntRavenColonial, sv.TxtBadgeIntRavenColonial, sv.ChkEnableRavenColonial?.IsChecked == true);
    }

    private void RefreshV3IntegrationsStatus()
    {
        if (ViewNavigation.TxtEliteBgsWatchlistStatus is not null)
            ViewNavigation.TxtEliteBgsWatchlistStatus.Text = _eliteBgsWatchlist.LastStatus;
        RefreshServiceHealthUi();
    }

    internal void ChkEdsmAnnounceFirstDiscovery_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents) return;
        bool announceFirst = sv.ChkEdsmAnnounceFirstDiscovery.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EdsmAnnounceFirstDiscovery = announceFirst;
        TrySaveConfig("EDSM First Discovery");
    }

    private void ReportUiErrorSafe(string actionName, Exception ex, bool showModalOnError)
    {
        if (_isExplicitExit || Dispatcher.HasShutdownStarted)
            return;
        string msg = $"⚠ {actionName}: {AppDiagnosticsLogger.SanitizeText(ex.Message)}";
        void Apply()
        {
            if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                return;
            SetStatusBarMessage(msg);
            if (showModalOnError)
                App.ShowExceptionDialog(ex, $"UI.{actionName}", _configService?.Current, isFatal: false);
        }
        if (Dispatcher.CheckAccess()) Apply();
        else BeginUiDispatch(Apply);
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
        catch (Exception ex) when (!AppDiagnosticsLogger.IsCorruptedStateException(ex))
        {
            AppDiagnosticsLogger.Error("UI", $"Unhandled error in {actionName}.", ex);
            ReportUiErrorSafe(actionName, ex, showModalOnError);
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
        catch (Exception ex) when (!AppDiagnosticsLogger.IsCorruptedStateException(ex))
        {
            AppDiagnosticsLogger.Error("UI", $"Unhandled error in {actionName}.", ex);
            ReportUiErrorSafe(actionName, ex, showModalOnError);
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
            catch (Exception ex) when (!AppDiagnosticsLogger.IsCorruptedStateException(ex))
            {
                AppDiagnosticsLogger.Error("BackgroundTask", $"Unhandled error in {name}.", ex);
                ReportUiErrorSafe(name, ex, showModalOnError: false);
            }
        }
    }

    internal async void BtnFetchInaraProfile_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Inara Profile", async () =>
        {
            if (_settingsView is { } sv)
                SaveInaraApiKeyFromUi(sv);
            var btn = sender as System.Windows.Controls.Control;
            if (btn is { IsEnabled: false }) return;
            if (btn is not null) btn.IsEnabled = false;
            try
            {
                var (ok, profile, msg) = await _communitySync.FetchInaraCommanderProfileAsync();
                if (_isExplicitExit || Dispatcher.HasShutdownStarted) return;
                string summary = ok && profile is not null
                    ? (GetDesktopPrivacyFlags().HideTargetsAndCmdr
                        ? $"✓ INARA · {StreamerPrivacyService.RedactedTag}"
                        : $"✓ {profile.CommanderName} · {profile.SquadronName} ({profile.PreferredAllegiance})")
                    : msg;
                SetStatusBarMessage(summary);
            }
            finally
            {
                ApplyButtonCooldown(btn as System.Windows.Controls.Button, _communitySync.GetInaraProfileCooldownSeconds(), "inaraFetchProfileBtn");
            }
        });

    internal async void BtnFetchInaraCgs_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Inara CGs", async () =>
        {
            if (_settingsView is { } sv)
                SaveInaraApiKeyFromUi(sv);
            var btn = sender as System.Windows.Controls.Control;
            if (btn is { IsEnabled: false }) return;
            if (btn is not null) btn.IsEnabled = false;
            try
            {
                var (_, _, msg) = await _communitySync.FetchInaraCommunityGoalsAsync();
                if (_isExplicitExit || Dispatcher.HasShutdownStarted) return;
                SetStatusBarMessage(msg);
            }
            finally
            {
                ApplyButtonCooldown(btn as System.Windows.Controls.Button, _communitySync.GetInaraCgsCooldownSeconds(), "inaraFetchCgsBtn");
            }
        });

    internal void BtnOpenInaraCommanderProfile_Click(object sender, RoutedEventArgs e)
    {
        if (GetDesktopPrivacyFlags().HideTargetsAndCmdr)
            return;
        string rawUrl = _fileWatcher.State.InaraProfile?.InaraUrl ?? "";
        string url = CommunitySyncService.SanitizeInaraProfileUrl(rawUrl, _fileWatcher.State.CommanderName);
        try
        {
            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Inara", $"Failed to open Inara commander profile URL: {ex.Message}");
            SetStatusBarMessage($"⚠ {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    internal void BtnOpenInaraSystem_Click(object sender, RoutedEventArgs e)
    {
        if (GetDesktopPrivacyFlags().HideLocation)
            return;
        string sys = _fileWatcher.State.CurrentSystem;
        if (string.IsNullOrWhiteSpace(sys) || sys == "---")
            return;
        try
        {
            using var _ = Process.Start(new ProcessStartInfo
            {
                FileName = CommunitySyncService.BuildInaraDeepLink("system", sys),
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Inara", $"Failed to open Inara system URL: {ex.Message}");
            SetStatusBarMessage($"⚠ {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    internal void ChkEnableEliteBgsWatchlist_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents) return;
        bool bgsEnabled = sv.ChkEnableEliteBgsWatchlist.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableEliteBgsWatchlist = bgsEnabled;
        TrySaveConfig("EliteBGS Toggle");
        UpdateV3IntegrationsVisibility();
        if (bgsEnabled)
        {
            ObserveBackgroundTask("EliteBGS Refresh", _eliteBgsWatchlist.RefreshAsync());
            ObserveBackgroundTask("Galaxy Status Refresh", _galaxyStatus.RefreshAsync());
        }
    }

    internal async void BtnSaveEliteBgs_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("EliteBGS Save", async () =>
        {
            if (_settingsView is not { } sv) return;
            var btn = sender as System.Windows.Controls.Control;
            if (btn is { IsEnabled: false }) return;
            if (btn is not null) btn.IsEnabled = false;
            try
            {
                string factions = (sv.TxtEliteBgsFactions.Text ?? "").Trim();
                lock (ConfigService.StateSyncRoot)
                {
                    _configService.Current.EliteBgsWatchedFactions = factions;
                    _lastSyncedEliteBgsFactions = factions;
                    string rawDelta = (sv.TxtEliteBgsDeltaThreshold?.Text ?? "").Trim().Replace(',', '.');
                    if (sv.TxtEliteBgsDeltaThreshold is not null &&
                        double.TryParse(rawDelta, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double deltaThr) &&
                        double.IsFinite(deltaThr))
                    {
                        _configService.Current.EliteBgsInfluenceAlertThreshold = Math.Clamp(deltaThr, 0.1, 25.0);
                        sv.TxtEliteBgsDeltaThreshold.Text = _configService.Current.EliteBgsInfluenceAlertThreshold.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
                    }
                }
                TrySaveConfig("EliteBGS Watchlist");
                var (ok, _, msg) = await _eliteBgsWatchlist.RefreshAsync();
                if (_isExplicitExit || Dispatcher.HasShutdownStarted) return;
                RefreshV3IntegrationsStatus();
                SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && btn is not null) btn.IsEnabled = true;
            }
        });

    internal async void BtnRefreshEliteBgs_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("EliteBGS Refresh", async () =>
        {
            if (ViewNavigation.BtnRefreshEliteBgs is { IsEnabled: false }) return;
            if (ViewNavigation.BtnRefreshEliteBgs is not null) ViewNavigation.BtnRefreshEliteBgs.IsEnabled = false;
            try
            {
                var (ok, _, msg) = await _eliteBgsWatchlist.RefreshAsync(enforceManualCooldown: true);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted) return;
                RefreshV3IntegrationsStatus();
                SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
            }
            finally
            {
                ApplyButtonCooldown(ViewNavigation.BtnRefreshEliteBgs, _eliteBgsWatchlist.GetRefreshCooldownSeconds());
            }
        });

    private void UpdateEliteBgsWatchlistUi(IReadOnlyList<EliteBgsFactionWatchItem> items)
    {
        if (ViewNavigation.GridSystemFactions is not null)
            ViewNavigation.GridSystemFactions.ItemsSource = UnifiedDataMerger.BuildUnifiedFactions(GetDesktopSanitizedState(), items, includeRemoteWatchlist: true);
        UpdateBgsWatchlistDeltasUi(items);
        if (ViewNavigation.BtnRefreshEliteBgs is not null)
            ViewNavigation.BtnRefreshEliteBgs.Visibility = (_configService.Current.EnableEliteBgsWatchlist || items.Count > 0)
                ? Visibility.Visible
                : Visibility.Collapsed;
        RefreshV3IntegrationsStatus();
    }

    internal void SyncWingSyncSettingsUi(bool forceOverwriteEditableText = false)
    {
        if (_settingsView is not { } sv) return;
        bool prev = _suppressEvents;
        _suppressEvents = true;
        try
        {
            var cfg = _configService.Current;
            sv.ChkEnableWingSync.IsChecked = cfg.EnableWingSync;
            sv.CmbWingSyncMode.SelectedValue = string.Equals(cfg.WingSyncMode, "host", StringComparison.OrdinalIgnoreCase)
                ? "host"
                : "client";
            if (forceOverwriteEditableText || !sv.TxtWingRoomId.IsKeyboardFocusWithin)
                sv.TxtWingRoomId.Text = cfg.WingSyncRoomId ?? "";
            if (forceOverwriteEditableText)
                sv.SecWingSecretKey.Text = cfg.WingSyncSecretKey ?? "";
            if (forceOverwriteEditableText || !sv.TxtWingRelayUrl.IsKeyboardFocusWithin)
                sv.TxtWingRelayUrl.Text = cfg.WingSyncRelayUrl ?? "";
            if (forceOverwriteEditableText || !sv.TxtWingCertFingerprint.IsKeyboardFocusWithin)
                sv.TxtWingCertFingerprint.Text = cfg.WingSyncCertFingerprint ?? "";
            sv.ChkWingAllowPrivateSelfSigned.IsChecked = cfg.WingSyncAllowPrivateSelfSigned;
            RefreshWingSyncStatusUi(_wingSync.Current);
        }
        finally
        {
            _suppressEvents = prev;
        }
    }

    internal void WingSyncSetting_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv || _suppressEvents) return;
        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.EnableWingSync = sv.ChkEnableWingSync.IsChecked == true;
            _configService.Current.WingSyncAllowPrivateSelfSigned = sv.ChkWingAllowPrivateSelfSigned.IsChecked == true;
        }
        TrySaveConfig("Wing Sync Toggle");
        _wingSync.ConfigureFromConfig();
        RefreshWingSyncStatusUi(_wingSync.Current);
    }

    internal void WingSyncSetting_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_settingsView is not { } sv || _suppressEvents) return;
        if (sv.CmbWingSyncMode.SelectedValue is string mode)
        {
            lock (ConfigService.StateSyncRoot)
                _configService.Current.WingSyncMode = string.Equals(mode, "host", StringComparison.OrdinalIgnoreCase) ? "host" : "client";
            TrySaveConfig("Wing Sync Mode");
            _wingSync.ConfigureFromConfig();
            RefreshWingSyncStatusUi(_wingSync.Current);
        }
    }

    internal void BtnGenerateWingKey_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        string generated = WingSyncService.GenerateSecretKey();
        sv.SecWingSecretKey.Text = generated;
        if (string.IsNullOrWhiteSpace(sv.TxtWingRoomId.Text))
        {
            byte[] roomBytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(4);
            sv.TxtWingRoomId.Text = "wing-" + Convert.ToHexString(roomBytes).ToLowerInvariant()[..6];
        }
        SetStatusBarMessage($"🔑 {SettingsTranslations.ForLanguage(_uiLanguage)["statusWingKeyGenerated"]}");
    }

    internal void BtnSaveWingSync_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        string mode = sv.CmbWingSyncMode.SelectedValue as string ?? "client";
        string relayUrl = (sv.TxtWingRelayUrl.Text ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(relayUrl) &&
            !WingSyncService.IsAllowedWingEndpointUrl(relayUrl, out _, out string urlReason))
        {
            SetStatusBarMessage($"⚠ {urlReason}");
            return;
        }

        string normalizedFp = ConfigService.NormalizeSha256Fingerprint(sv.TxtWingCertFingerprint.Text);
        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.EnableWingSync = sv.ChkEnableWingSync.IsChecked == true;
            _configService.Current.WingSyncMode = string.Equals(mode, "host", StringComparison.OrdinalIgnoreCase) ? "host" : "client";
            _configService.Current.WingSyncRoomId = (sv.TxtWingRoomId.Text ?? "").Trim();
            _configService.Current.WingSyncSecretKey = sv.SecWingSecretKey.Text ?? "";
            _configService.Current.WingSyncRelayUrl = relayUrl;
            _configService.Current.WingSyncCertFingerprint = normalizedFp;
            _configService.Current.WingSyncAllowPrivateSelfSigned = sv.ChkWingAllowPrivateSelfSigned.IsChecked == true;
        }
        sv.TxtWingCertFingerprint.Text = normalizedFp;

        _wingSync.ConfigureFromConfig();
        RefreshWingSyncStatusUi(_wingSync.Current);
        if (TrySaveConfig("Wing Sync Settings"))
            SetStatusBarMessage($"💾 {SettingsTranslations.ForLanguage(_uiLanguage)["statusWingSaved"]}");
    }

    internal void RefreshWingSyncStatusUi(WingSyncSnapshot snap)
    {
        if (_settingsView is not { } sv) return;
        if (sv.TxtWingHostInfo is not null)
        {
            sv.TxtWingHostInfo.Text = string.IsNullOrWhiteSpace(snap.LocalHostUrl)
                ? "Host WSS: Web HUD inactive (/ws/wing)"
                : $"Host WSS: {snap.LocalHostUrl}  |  SHA-256: {snap.LocalCertFingerprint}";
        }
        if (sv.TxtWingSyncStatus is not null)
        {
            sv.TxtWingSyncStatus.Text = $"[{snap.Mode.ToUpperInvariant()}] {snap.StatusText} · Peers: {snap.PeerCount}";
        }
    }

    internal void BtnImportTargetBuild_Click(object sender, RoutedEventArgs e)
    {
        if (ViewInventory.InvOutfittingDeckTabs is not null)
            ViewInventory.InvOutfittingDeckTabs.SelectedIndex = 1;
        string raw = ViewInventory.TxtTargetBuildSpec?.Text ?? "";
        bool ok = _outfittingComparator.ImportTargetBuild(raw, null, out string msg);
        SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
        RefreshInventoryDeckBadges();
    }

    internal void BtnClearTargetBuild_Click(object sender, RoutedEventArgs e)
    {
        if (ViewInventory.InvOutfittingDeckTabs is not null)
            ViewInventory.InvOutfittingDeckTabs.SelectedIndex = 1;
        _outfittingComparator.ClearTargetBuild();
        if (ViewInventory.TxtTargetBuildSpec is not null)
            ViewInventory.TxtTargetBuildSpec.Text = "";
        SetStatusBarMessage($"✕ {SettingsTranslations.ForLanguage(_uiLanguage)["statusTargetBuildCleared"]}");
        RefreshInventoryDeckBadges();
    }

    internal void RefreshSpanshCacheUi()
    {
        if (_settingsView is not { } sv || sv.TxtSpanshCacheStatus is null)
            return;
        var t = SettingsTranslations.ForLanguage(_uiLanguage);
        var (sysCount, totalBytes, _) = _spanshSystemDataService.GetCacheStats();
        double mb = totalBytes / (1024.0 * 1024.0);
        sv.TxtSpanshCacheStatus.Text = string.Format(UiCulture, t["spanshCacheStatus"], sysCount, mb);
    }

    internal void BtnClearSpanshCache_Click(object sender, RoutedEventArgs e)
    {
        _spanshSystemDataService.ClearCache();
        RefreshSpanshCacheUi();
        var t = SettingsTranslations.ForLanguage(_uiLanguage);
        SetStatusBarMessage($"✓ {t["spanshCacheCleared"]}");
    }

    internal void RefreshSpanshFactionsDumpUi()
    {
        if (_settingsView is not { } sv || sv.TxtSpanshFactionsDumpStatus is null)
            return;
        var t = SettingsTranslations.ForLanguage(_uiLanguage);
        var st = _spanshFactionsDump.GetStatus();
        if (st.IsDownloading)
        {
            sv.TxtSpanshFactionsDumpStatus.Text = t["spanshFactionsStatusDownloading"];
        }
        else if (st.HasIndex)
        {
            double mb = st.IndexSizeBytes / (1024.0 * 1024.0);
            string updated = st.DownloadedAtUtc?.ToLocalTime().ToString("g", UiCulture) ?? "—";
            sv.TxtSpanshFactionsDumpStatus.Text = string.Format(UiCulture, t["spanshFactionsStatusReady"], st.FactionCount, mb, updated);
        }
        else
        {
            sv.TxtSpanshFactionsDumpStatus.Text = string.IsNullOrWhiteSpace(st.LastMessage)
                ? t["spanshFactionsStatusEmpty"]
                : $"{t["spanshFactionsStatusEmpty"]} ({st.LastMessage})";
        }
        if (sv.BtnDownloadSpanshFactionsDump is not null)
            sv.BtnDownloadSpanshFactionsDump.IsEnabled = !st.IsDownloading && !IsButtonOnCooldown(sv.BtnDownloadSpanshFactionsDump);
    }

    internal void ChkEnableSpanshFactionsDump_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _settingsView is not { } sv)
            return;
        bool spanshFactions = sv.ChkEnableSpanshFactionsDump.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableSpanshFactionsDump = spanshFactions;
        TrySaveConfig("Spansh Factions Dump Toggle");
        UpdateV3IntegrationsVisibility();
    }

    internal void ChkSpanshFactionsAutoUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _settingsView is not { } sv)
            return;
        bool spanshAutoUpdate = sv.ChkSpanshFactionsAutoUpdate.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.SpanshFactionsAutoUpdate = spanshAutoUpdate;
        TrySaveConfig("Spansh Factions Auto-Update Toggle");
    }

    internal async void BtnDownloadSpanshFactionsDump_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Spansh Factions Dump", async () =>
        {
            var btn = _settingsView?.BtnDownloadSpanshFactionsDump;
            if (btn is { IsEnabled: false }) return;
            if (btn is not null) btn.IsEnabled = false;
            try
            {
                var (_, _, msg) = await _spanshFactionsDump.DownloadOrUpdateAsync(force: true, _windowLifetimeCts.Token, enforceManualCooldown: true);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted) return;
                RefreshSpanshFactionsDumpUi();
                SetStatusBarMessage(msg);
            }
            finally
            {
                ApplyButtonCooldown(_settingsView?.BtnDownloadSpanshFactionsDump, _spanshFactionsDump.GetDownloadCooldownSeconds(), "spanshFactionsDownloadBtn");
            }
        });

    internal void BtnClearSpanshFactionsDump_Click(object sender, RoutedEventArgs e)
    {
        _spanshFactionsDump.ClearIndex();
        if (ViewNavigation.GridSpanshFactionSearch is not null)
        {
            ViewNavigation.GridSpanshFactionSearch.ItemsSource = null;
            ViewNavigation.GridSpanshFactionSearch.Visibility = Visibility.Collapsed;
        }
        RefreshSpanshFactionsDumpUi();
    }

    internal void BtnSearchSpanshFactions_Click(object sender, RoutedEventArgs e) => RunSpanshFactionSearch();

    internal void TxtSpanshFactionSearch_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            e.Handled = true;
            RunSpanshFactionSearch();
        }
    }

    private void RunSpanshFactionSearch()
    {
        if (ViewNavigation.TxtSpanshFactionSearch is null ||
            ViewNavigation.GridSpanshFactionSearch is null ||
            ViewNavigation.TxtSpanshFactionSearchStatus is null)
            return;

        var ft = FlightTranslations.ForLanguage(_uiLanguage);
        string q = (ViewNavigation.TxtSpanshFactionSearch.Text ?? "").Trim();
        var rows = _spanshFactionsDump.SearchFactions(q, 25);
        ViewNavigation.GridSpanshFactionSearch.ItemsSource = rows;
        ViewNavigation.GridSpanshFactionSearch.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ViewNavigation.TxtSpanshFactionSearchStatus.Text = rows.Count == 0
            ? ft["spanshFactionSearchEmpty"]
            : string.Format(UiCulture, ft["spanshFactionSearchCount"], rows.Count);
    }

    internal async void BtnWatchSpanshFaction_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Watch Spansh Faction", async () =>
        {
            if (ViewNavigation.GridSpanshFactionSearch?.SelectedItem is not SpanshFactionSearchRow row ||
                string.IsNullOrWhiteSpace(row.Name))
                return;

            var existing = EliteBgsWatchlistService.ParseWatchedFactionNames(_configService.Current.EliteBgsWatchedFactions);
            if (!existing.Any(f => string.Equals(f, row.Name, StringComparison.OrdinalIgnoreCase)))
                existing.Add(row.Name);

            string updated = string.Join(", ", existing);
            lock (ConfigService.StateSyncRoot)
            {
                _configService.Current.EliteBgsWatchedFactions = updated;
                _configService.Current.EnableEliteBgsWatchlist = true;
            }
            _lastSyncedEliteBgsFactions = updated;
            if (_settingsView is { } sv)
            {
                _suppressEvents = true;
                try
                {
                    if (sv.ChkEnableEliteBgsWatchlist is not null)
                        sv.ChkEnableEliteBgsWatchlist.IsChecked = true;
                    if (sv.TxtEliteBgsFactions is not null)
                        sv.TxtEliteBgsFactions.Text = updated;
                }
                finally { _suppressEvents = false; }
            }
            TrySaveConfig("Add Spansh Faction to BGS");
            UpdateV3IntegrationsVisibility();
            var ft = FlightTranslations.ForLanguage(_uiLanguage);
            SetStatusBarMessage($"★ {string.Format(UiCulture, ft["spanshFactionAddedToWatchlist"], row.Name)}");
            await _eliteBgsWatchlist.RefreshAsync(_windowLifetimeCts.Token);
        });

    internal void ChkEnableArdentMarketApi_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents) return;
        bool enabled = sv.ChkEnableArdentMarketApi.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableArdentMarketApi = enabled;
        TrySaveConfig("Ardent Market Toggle");
        if (ViewInventory.ArdentMarketCard is not null)
            ViewInventory.ArdentMarketCard.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (ViewInventory.BtnQuickFlipFindArdent is not null)
            ViewInventory.BtnQuickFlipFindArdent.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (ViewInventory.BtnBulkTaxFindArdent is not null)
            ViewInventory.BtnBulkTaxFindArdent.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (ViewInventory.TabInvMarketArdent is not null)
            ViewInventory.TabInvMarketArdent.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (!enabled && ViewInventory.InvMarketDeckTabs?.SelectedIndex == 3)
            ViewInventory.InvMarketDeckTabs.SelectedIndex = 0;
        RefreshIntegrationHeaderBadges();
    }

    internal void ChkEnableGalpedia_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _settingsView is not { } sv) return;
        bool enabled = sv.ChkEnableGalpedia.IsChecked == true;
        _configService.Current.EnableGalpedia = enabled;
        TrySaveConfig("Galpedia Toggle");
        if (ViewNavigation.GalpediaCard is not null)
            ViewNavigation.GalpediaCard.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (enabled && _fileWatcher.State.Docked && !string.IsNullOrWhiteSpace(_fileWatcher.State.StationName))
        {
            var (_, hideLocGal, hideCarrierGal, _, _, _) = GetDesktopPrivacyFlags();
            if (!hideLocGal && !(hideCarrierGal && GalpediaService.IsFleetCarrierName(_fileWatcher.State.StationName)))
                _galpedia.RequestAutoLookup(_fileWatcher.State.StationName, _uiLanguage);
        }
        RefreshGalpediaUi();
        RefreshIntegrationHeaderBadges();
        RefreshServiceHealthUi();
    }

    private long _ardentMarketSeq;
    private long _spanshBodiesSearchSeq;
    private long _spanshCarriersSearchSeq;
    private long _discordToggleSeq;

    internal async void BtnSearchArdentMarket_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Ardent Market", () => SearchArdentMarketAsync(minDemand: 0));

    private async Task SearchArdentMarketAsync(int minDemand)
    {
        if (ViewInventory.TabInvMarketArdent?.Visibility == Visibility.Visible && ViewInventory.InvMarketDeckTabs is not null)
            ViewInventory.InvMarketDeckTabs.SelectedIndex = 3;
        if (GetDesktopPrivacyFlags().HideLocation)
        {
            if (ViewInventory.TxtArdentMarketStatus is not null)
                ViewInventory.TxtArdentMarketStatus.Text = StreamerPrivacyService.RedactedTag;
            if (ViewInventory.GridArdentMarket is not null)
            {
                ViewInventory.GridArdentMarket.ItemsSource = null;
                ViewInventory.GridArdentMarket.Visibility = Visibility.Collapsed;
            }
            RefreshInventoryDeckBadges();
            return;
        }
        long seq = Interlocked.Increment(ref _ardentMarketSeq);
        string commodity = (ViewInventory.TxtArdentCommodity?.Text ?? "").Trim();
        string mode = (ViewInventory.CmbArdentMode?.SelectedItem as ComboBoxItem)?.Tag as string ?? "sell";
        if (ViewInventory.TxtArdentMarketStatus is not null)
            ViewInventory.TxtArdentMarketStatus.Text = OperationsTranslations.ForLanguage(_uiLanguage)["ardentSearching"];

        var (ok, offers, msg) = await _ardentMarket.SearchCommodityAsync(commodity, mode, minDemand: minDemand);
        if (seq != Volatile.Read(ref _ardentMarketSeq) || _isExplicitExit || Dispatcher.HasShutdownStarted)
            return;
        if (ViewInventory.TxtArdentMarketStatus is not null)
            ViewInventory.TxtArdentMarketStatus.Text = msg;
        if (ViewInventory.GridArdentMarket is not null)
        {
            ViewInventory.GridArdentMarket.ItemsSource = ok && offers.Count > 0 ? offers : null;
            ViewInventory.GridArdentMarket.Visibility = ok && offers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        RefreshInventoryDeckBadges();
    }

    internal void ChkEnableEdastroDssa_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents) return;
        bool enabled = sv.ChkEnableEdastroDssa.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableEdastroDssa = enabled;
        TrySaveConfig("EDAstro DSSA Toggle");
        if (ViewNavigation.BtnFetchNearestDssa is not null)
            ViewNavigation.BtnFetchNearestDssa.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        RefreshIntegrationHeaderBadges();
    }

    internal void ChkEnableCanonnUpload_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents) return;
        _configService.Current.EnableCanonnUpload = sv.ChkEnableCanonnUpload.IsChecked == true;
        TrySaveConfig("Canonn Upload Toggle");
        RefreshIntegrationHeaderBadges();
    }

    internal async void BtnSearchSpanshBodies_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Spansh Bodies", async () =>
        {
            if (ViewNavigation.NavSpanshDeckTabs is not null && ViewNavigation.TabNavSpanshDeep is not null)
                ViewNavigation.NavSpanshDeckTabs.SelectedItem = ViewNavigation.TabNavSpanshDeep;
            long seq = Interlocked.Increment(ref _spanshBodiesSearchSeq);
            var ct = ResetSpanshQueryToken(ref _spanshBodiesCts);
            string query = (ViewNavigation.TxtSpanshBodyQuery?.Text ?? "").Trim();
            var st = _fileWatcher.State;
            if (ViewNavigation.TxtSpanshDeepSearchStatus is not null)
                ViewNavigation.TxtSpanshDeepSearchStatus.Text = FlightTranslations.ForLanguage(_uiLanguage)["spanshBodiesSearching"];
            try
            {
                var (ok, results, msg) = await _spanshSystemDataService.SearchBodiesAsync(query, st.CurrentSystem, st.StarPos, ct: ct);
                if (seq != Volatile.Read(ref _spanshBodiesSearchSeq) || ct.IsCancellationRequested || _isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
                if (ViewNavigation.TxtSpanshDeepSearchStatus is not null)
                    ViewNavigation.TxtSpanshDeepSearchStatus.Text = hideLocation
                        ? _streamerPrivacy.RedactFreeText(msg, st, "desktop")
                        : msg;
                if (ViewNavigation.GridSpanshBodiesSearch is not null)
                {
                    var displayed = ok && results.Count > 0
                        ? (hideLocation
                            ? results.Select(static r => r with
                            {
                                SystemName = StreamerPrivacyService.RedactedTag,
                                BodyName = StreamerPrivacyService.RedactedTag,
                                DistanceLy = double.NaN
                            }).ToList()
                            : results)
                        : null;
                    ViewNavigation.GridSpanshBodiesSearch.ItemsSource = displayed;
                    ViewNavigation.GridSpanshBodiesSearch.Visibility = displayed is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
                }
                RefreshNavigationDeckBadges();
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer bodies search
            }
        });

    private sealed record SupportCarrierRow(string Callsign, string Name, string SystemName, string DistanceDisplay, string Details, string Source);

    internal async void BtnSearchSpanshCarriers_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Spansh Carriers", async () =>
        {
            if (ViewNavigation.NavSpanshDeckTabs is not null && ViewNavigation.TabNavSpanshDeep is not null)
                ViewNavigation.NavSpanshDeckTabs.SelectedItem = ViewNavigation.TabNavSpanshDeep;
            long seq = Interlocked.Increment(ref _spanshCarriersSearchSeq);
            var ct = ResetSpanshQueryToken(ref _spanshCarriersCts);
            string service = (ViewNavigation.CmbSpanshCarrierService?.SelectedItem as ComboBoxItem)?.Tag as string ?? "Vista Genomics";
            var st = _fileWatcher.State;
            if (ViewNavigation.TxtSpanshDeepSearchStatus is not null)
                ViewNavigation.TxtSpanshDeepSearchStatus.Text = FlightTranslations.ForLanguage(_uiLanguage)["spanshCarriersSearching"];
            try
            {
                var (ok, results, msg) = await _spanshSystemDataService.SearchFleetCarriersAsync(service, st.CurrentSystem, st.StarPos, ct: ct);
                if (seq != Volatile.Read(ref _spanshCarriersSearchSeq) || ct.IsCancellationRequested || _isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                var privacy = GetDesktopPrivacyFlags();
                if (ViewNavigation.TxtSpanshDeepSearchStatus is not null)
                    ViewNavigation.TxtSpanshDeepSearchStatus.Text = privacy.HideLocation
                        ? _streamerPrivacy.RedactFreeText(msg, st, "desktop")
                        : msg;
                if (ViewNavigation.GridSupportCarriers is not null)
                {
                    var rows = ok && results.Count > 0
                        ? results.Select(r => new SupportCarrierRow(
                            privacy.HideCarrier ? StreamerPrivacyService.RedactedTag : r.Callsign,
                            "—",
                            privacy.HideLocation ? StreamerPrivacyService.RedactedTag : r.SystemName,
                            privacy.HideLocation ? StreamerPrivacyService.RedactedTag : r.DistanceDisplay,
                            r.ServicesSummary,
                            "Spansh")).ToList()
                        : null;
                    ViewNavigation.GridSupportCarriers.ItemsSource = rows;
                    ViewNavigation.GridSupportCarriers.Visibility = rows is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
                }
                RefreshNavigationDeckBadges();
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer carrier/DSSA query
            }
        });

    internal async void BtnFetchNearestDssa_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("EDAstro DSSA", async () =>
        {
            if (ViewNavigation.NavSpanshDeckTabs is not null && ViewNavigation.TabNavSpanshDeep is not null)
                ViewNavigation.NavSpanshDeckTabs.SelectedItem = ViewNavigation.TabNavSpanshDeep;
            long seq = Interlocked.Increment(ref _spanshCarriersSearchSeq);
            var ct = ResetSpanshQueryToken(ref _spanshCarriersCts);
            if (ViewNavigation.TxtSpanshDeepSearchStatus is not null)
                ViewNavigation.TxtSpanshDeepSearchStatus.Text = FlightTranslations.ForLanguage(_uiLanguage)["dssaSearching"];
            try
            {
                var (ok, carriers, msg) = await _edastroCanonn.GetNearestDssaCarriersAsync(ct: ct);
                if (seq != Volatile.Read(ref _spanshCarriersSearchSeq) || ct.IsCancellationRequested || _isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                var privacy = GetDesktopPrivacyFlags();
                if (ViewNavigation.TxtSpanshDeepSearchStatus is not null)
                    ViewNavigation.TxtSpanshDeepSearchStatus.Text = privacy.HideLocation
                        ? _streamerPrivacy.RedactFreeText(msg, _fileWatcher.State, "desktop")
                        : msg;
                if (ViewNavigation.GridSupportCarriers is not null)
                {
                    var rows = ok && carriers.Count > 0
                        ? carriers.Select(c => new SupportCarrierRow(
                            privacy.HideCarrier ? StreamerPrivacyService.RedactedTag : c.Callsign,
                            privacy.HideCarrier ? StreamerPrivacyService.RedactedTag : c.Name,
                            privacy.HideLocation ? StreamerPrivacyService.RedactedTag : c.SystemName,
                            privacy.HideLocation ? StreamerPrivacyService.RedactedTag : c.DistanceDisplay,
                            c.Region,
                            "DSSA")).ToList()
                        : null;
                    ViewNavigation.GridSupportCarriers.ItemsSource = rows;
                    ViewNavigation.GridSupportCarriers.Visibility = rows is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
                }
                RefreshNavigationDeckBadges();
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer carrier/DSSA query
            }
        });

    internal void ChkEnableDiscord_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents) return;
        bool enabled = sv.ChkEnableDiscord.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableDiscord = enabled;
        TrySaveConfig("Discord Toggle");
        UpdateV3IntegrationsVisibility();
        long seq = Interlocked.Increment(ref _discordToggleSeq);
        if (enabled)
        {
            ObserveBackgroundTask("Discord Enable IPC", RefreshDiscordGuardedAsync(seq));
        }
        else
        {
            _discord.DisconnectIpc();
        }
    }

    private async Task RefreshDiscordGuardedAsync(long seq)
    {
        await _discord.RefreshPresenceAsync();
        if (seq != Volatile.Read(ref _discordToggleSeq) && !_configService.Current.EnableDiscord)
            _discord.DisconnectIpc();
    }

    internal void ChkDiscordWebhookEvents_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents) return;
        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.DiscordWebhookOnElw = sv.ChkDiscordWebhookElw.IsChecked == true;
            _configService.Current.DiscordWebhookOnCarrierJump = sv.ChkDiscordWebhookCarrier.IsChecked == true;
            _configService.Current.DiscordWebhookOnBgsAlert = sv.ChkDiscordWebhookBgs.IsChecked == true;
        }
        TrySaveConfig("Discord Webhook Events");
    }

    internal void BtnSaveDiscordWebhook_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        string url = (sv.TxtDiscordWebhookUrl.Text ?? "").Trim();
        lock (ConfigService.StateSyncRoot)
            _configService.Current.DiscordWebhookUrl = url;
        _lastSyncedDiscordWebhook = url;
        if (TrySaveConfig("Discord Webhook URL"))
            SetStatusBarMessage($"✓ {SettingsTranslations.ForLanguage(_uiLanguage)["discordWebhookSaved"]}");
    }

    internal async void BtnTestDiscordWebhook_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Discord Webhook Test", async () =>
        {
            var btn = sender as System.Windows.Controls.Control;
            if (btn is { IsEnabled: false }) return;
            if (btn is not null) btn.IsEnabled = false;
            try
            {
                BtnSaveDiscordWebhook_Click(sender, e);
                var sanitized = GetDesktopSanitizedState();
                var (ok, msg) = await _discord.SendTestWebhookAsync(
                    $"🛰 {HttpClientHeaderDefaults.ProductName} v{HttpClientHeaderDefaults.ProductVersion} Test",
                    $"Connected for **{sanitized.CommanderName}** in `{sanitized.CurrentSystem}`.");
                if (_isExplicitExit || Dispatcher.HasShutdownStarted) return;
                RefreshV3IntegrationsStatus();
                SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
            }
            finally
            {
                ApplyButtonCooldown(btn as System.Windows.Controls.Button, _discord.GetWebhookTestCooldownSeconds(), "discordTestBtn");
            }
        });

    private void ApplyEdsmDiscoveryIntel(EdsmSystemDiscoveryIntel intel, bool allowSpeech = true)
    {
        if (ViewNavigation.TxtEdsmDiscoveryBadge is null)
            return;
        if (!string.Equals(intel.SystemName, _fileWatcher.State.CurrentSystem, StringComparison.OrdinalIgnoreCase))
            return;

        bool hideLocation = GetDesktopPrivacyFlags().HideLocation;
        ViewNavigation.TxtEdsmDiscoveryBadge.Text = hideLocation
            ? StreamerPrivacyService.RedactedTag
            : intel.DiscoveryBadge;
        ViewNavigation.TxtEdsmDiscoveryBadge.SetResourceReference(
            TextBlock.ForegroundProperty,
            intel.IsKnownInEdsm ? "HudSecondaryBrush" : "HudOkBrush");
        ViewNavigation.TxtEdsmDiscoveryBadge.Visibility = Visibility.Visible;

        if (allowSpeech && !intel.IsKnownInEdsm && _configService.Current.EdsmAnnounceFirstDiscovery)
        {
            var sp = _streamerPrivacy.GetSettingsSnapshot();
            if (StreamerPrivacyService.ShouldRedact(sp, "tts") && sp.HideLocation)
                return;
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
    private readonly Dictionary<string, string?> _lastReportedExternalServiceErrors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(System.Windows.Media.Color Color, byte Alpha), System.Windows.Media.Brush> _frozenHealthBrushes = new();
    private readonly System.Threading.SemaphoreSlim _startupSyncGate = new(1, 1);

    private System.Windows.Media.Brush GetFrozenAlphaBrush(System.Windows.Media.Color baseColor, byte alpha)
    {
        var key = (baseColor, alpha);
        if (_frozenHealthBrushes.TryGetValue(key, out var cached))
            return cached;
        var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B));
        brush.Freeze();
        _frozenHealthBrushes[key] = brush;
        return brush;
    }

    private string _lastServiceHealthRawSig = "";

    private void RefreshServiceHealthUi(bool forceOverlay = false, ShipState? sanitizedStateOverride = null)
    {
        if (ServiceHealthStrip is null)
            return;

        var privacy = GetDesktopPrivacyFlags();
        var rawState = _fileWatcher.State;
        var sanitized = sanitizedStateOverride ?? GetDesktopSanitizedState();
        var items = ExternalServiceHealthEvaluator.Build(
            _configService.Current,
            sanitized,
            _spanshSystemDataService,
            _communitySync,
            _frontierCapi,
            _eliteBgsWatchlist,
            _ardentMarket,
            _edastroCanonn,
            _discord,
            _galpedia,
            _uiLanguage);
        bool overlayOpen = ServiceHealthOverlay?.Visibility == Visibility.Visible;
        var rawSigBuilder = new System.Text.StringBuilder(items.Count * 32 + 64);
        rawSigBuilder.Append(_uiLanguage).Append('|')
            .Append(_desktopFontScale.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)).Append('|')
            .Append(_configService.Current.ThemeAccentHex).Append('|')
            .Append(_configService.Current.ThemeSecondaryHex).Append('|')
            .Append(privacy.Active ? '1' : '0').Append(privacy.HideLocation ? '1' : '0')
            .Append(privacy.HideCarrier ? '1' : '0').Append(privacy.HideTargetsAndCmdr ? '1' : '0').Append('|');
        foreach (var i in items)
            rawSigBuilder.Append(i.Id).Append(':').Append(i.Enabled ? '1' : '0').Append(':').Append(i.Status).Append(':').Append(i.Detail).Append('|');
        string rawSig = rawSigBuilder.ToString();
        if (!forceOverlay && !overlayOpen && string.Equals(rawSig, _lastServiceHealthRawSig, StringComparison.Ordinal))
            return;
        _lastServiceHealthRawSig = rawSig;

        if (privacy.Active)
        {
            items = items.Select(i => i with { Detail = _streamerPrivacy.RedactFreeText(i.Detail, rawState, "desktop") }).ToList();
        }

        foreach (var svc in items)
        {
            string? errReason = svc.Status == "error" ? svc.Detail : null;
            if (!_lastReportedExternalServiceErrors.TryGetValue(svc.Name, out string? prevReason) ||
                !string.Equals(prevReason, errReason, StringComparison.Ordinal))
            {
                _lastReportedExternalServiceErrors[svc.Name] = errReason;
                if (errReason is not null)
                    _alertService.ReportExternalServiceError(svc.Name, errReason);
                else
                    _alertService.ClearExternalServiceError(svc.Name);
            }
        }

        string sig = $"{_uiLanguage}|{_desktopFontScale:0.00}|{_configService.Current.ThemeAccentHex}|{_configService.Current.ThemeSecondaryHex}|" +
                     string.Join("|", items.Select(static i => $"{i.Id}:{i.Enabled}:{i.Status}:{i.Detail}"));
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

        System.Windows.Media.Brush StatusBorderBrush(string status) => GetFrozenAlphaBrush(StatusBaseColor(status), 200);
        System.Windows.Media.Brush StatusFillBrush(string status, byte alpha) => GetFrozenAlphaBrush(StatusBaseColor(status), alpha);

        ServiceHealthStrip.Children.Clear();
        var enabled = items.Where(static i => i.Enabled).ToList();
        if (enabled.Count == 0)
        {
            var offText = new TextBlock
            {
                Text = "APIs: OFF",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            offText.SetResourceReference(TextBlock.ForegroundProperty, "HudMutedBrush");
            var offPill = new Border
            {
                Background = StatusFillBrush("off", 34),
                BorderBrush = StatusBorderBrush("off"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 2, 8, 2),
                Child = offText
            };
            ServiceHealthStrip.Children.Add(offPill);
        }
        else
        {
            foreach (var item in enabled)
            {
                var pillText = new TextBlock
                {
                    Text = item.Name,
                    FontSize = 10,
                    FontWeight = FontWeights.Bold,
                    VerticalAlignment = VerticalAlignment.Center
                };
                pillText.SetResourceReference(TextBlock.ForegroundProperty, "HudTextBrush");
                var pill = new Border
                {
                    Background = StatusFillBrush(item.Status, 58),
                    BorderBrush = StatusBorderBrush(item.Status),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(8, 2, 8, 2),
                    Margin = new Thickness(0, 0, 5, 0),
                    ToolTip = $"{item.Name}: {item.Detail}",
                    Child = pillText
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
                var cardTitle = new TextBlock
                {
                    Text = item.Name,
                    FontWeight = FontWeights.Bold,
                    FontSize = 11.5 * scale
                };
                cardTitle.SetResourceReference(TextBlock.ForegroundProperty, "HudTextBrush");
                var cardDetail = new TextBlock
                {
                    Text = item.Detail,
                    Opacity = 0.85,
                    FontSize = 10.5 * scale,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 0)
                };
                cardDetail.SetResourceReference(TextBlock.ForegroundProperty, "HudTextBrush");
                var stack = new StackPanel();
                stack.Children.Add(cardTitle);
                stack.Children.Add(cardDetail);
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
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && BtnRefreshServicesHealth is not null)
                    BtnRefreshServicesHealth.IsEnabled = true;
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

        if (!await _startupSyncGate.WaitAsync(forceOverlay ? 30000 : 0, shutdownToken))
            return;
        try
        {
            if (shutdownToken.IsCancellationRequested || _isExplicitExit || Dispatcher.HasShutdownStarted)
                return;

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
                    tasks.Add(_communitySync.SyncInaraAsync());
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
                        var latestCfg = _configService.Current;
                        string latestLang = _uiLanguage;
                        var retryTasks = new List<Task>();
                        var latest = _fileWatcher.State;
                        if (latestCfg.EnableFrontierCapi && _frontierCapi.IsConnected && !_frontierCapi.HasSyncedFleetCarrier)
                            retryTasks.Add(_frontierCapi.SyncAllAsync(includeDockedEndpoints: latest.Docked, bypassCooldown: true));
                        if (latestCfg.EnableEdsmSync && !string.IsNullOrWhiteSpace(latest.CurrentSystem) && latest.CurrentSystem != "---" && latest.EdsmDiscoveryIntel is null)
                        {
                            retryTasks.Add(_communitySync.FetchEdsmDiscoveryAndFactionsAsync(latest.CurrentSystem));
                            retryTasks.Add(_communitySync.FetchEdsmSystemIntelAsync(latest.CurrentSystem));
                        }
                        if (latestCfg.EnableInaraSync && latest.InaraProfile is null)
                            retryTasks.Add(_communitySync.FetchInaraCommanderProfileAsync());
                        if (latestCfg.EnableEliteBgsWatchlist && latest.WatchedBgsFactions.Count == 0)
                            retryTasks.Add(_eliteBgsWatchlist.RefreshAsync());
                        if (_galnetService.Articles.Count == 0)
                            retryTasks.Add(_galnetService.RefreshAsync(latestLang));

                        if (retryTasks.Count > 0)
                        {
                            try { await Task.WhenAll(retryTasks).ConfigureAwait(false); } catch { }
                            if (!shutdownToken.IsCancellationRequested && !_isExplicitExit && !Dispatcher.HasShutdownStarted)
                                BeginUiDispatch(() => RefreshServiceHealthUi(forceOverlay: false));
                        }
                    }, shutdownToken));
                }
            }
        }
        finally
        {
            try { _startupSyncGate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private void BtnExitApp_Click(object sender, RoutedEventArgs e)
    {
        ExitApplicationDefinitively();
    }

    private void RefreshWebCertificateTrustUi()
    {
        if (_settingsView is not { } sv) return;
        if (sv.BtnTrustWebCertificate is null || _webServer is null)
            return;

        var sText = SettingsTranslations.ForLanguage(_uiLanguage);
        if (!_webServer.IsRunning)
        {
            sv.BtnTrustWebCertificate.IsEnabled = false;
            sv.BtnTrustWebCertificate.Content = sText["webTrustCertBtn"];
            return;
        }

        sv.BtnTrustWebCertificate.IsEnabled = true;
        bool trusted = _webServer.IsCertificateTrusted;
        sv.BtnTrustWebCertificate.Content = trusted ? sText["webUntrustCertBtn"] : sText["webTrustCertBtn"];
    }

    internal async void BtnTrustWebCertificate_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Trust HTTPS Certificate", async () =>
        {
            if (_settingsView is not { } sv || sv.BtnTrustWebCertificate is null)
                return;

            sv.BtnTrustWebCertificate.IsEnabled = false;
            try
            {
                bool wasTrusted = _webServer.IsCertificateTrusted;
                var (ok, msg) = await Task.Run(() =>
                {
                    bool result = wasTrusted
                        ? _webServer.TryUntrustCertificate(out string m)
                        : _webServer.TryTrustCertificate(out m);
                    return (result, m);
                }, _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
                RefreshWebServerUi();
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && _settingsView is { } svPost && svPost.BtnTrustWebCertificate is not null)
                    svPost.BtnTrustWebCertificate.IsEnabled = _webServer.IsRunning;
            }
        });

    // =========================================================================
    // OBS Overlay & Mobile Push Notifications (v0.8.0 Category 5)
    // =========================================================================

    private string BuildObsOverlayUrl(SettingsView sv)
    {
        int port = _webServer.IsRunning ? _webServer.CurrentPort : _configService.Current.WebServerPort;
        string layout = sv.CmbObsLayout?.SelectedValue as string ?? "bar";
        var widgets = new List<string>(6);
        if (sv.ChkObsShip?.IsChecked == true) widgets.Add("ship");
        if (sv.ChkObsSystem?.IsChecked == true) widgets.Add("system");
        if (sv.ChkObsExobio?.IsChecked == true) widgets.Add("exobio");
        if (sv.ChkObsSession?.IsChecked == true) widgets.Add("session");
        if (sv.ChkObsCovas?.IsChecked == true) widgets.Add("covas");
        if (sv.ChkObsRadio?.IsChecked == true) widgets.Add("radio");
        string show = widgets.Count > 0 ? string.Join(",", widgets) : "ship,system";
        return $"https://localhost:{port}/obs-overlay?layout={Uri.EscapeDataString(layout)}&show={Uri.EscapeDataString(show)}";
    }

    internal void RefreshObsOverlayUrlUi()
    {
        if (_settingsView is not { } sv) return;
        bool enabled = _configService.Current.EnableObsOverlay;
        if (sv.ObsOverlayOptionsPanel is not null)
            sv.ObsOverlayOptionsPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (sv.TxtObsUrl is not null)
            sv.TxtObsUrl.Text = BuildObsOverlayUrl(sv);
    }

    internal void ObsOverlayOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv || _suppressEvents || _configService is null) return;
        bool obsEnabled = sv.ChkEnableObsOverlay?.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableObsOverlay = obsEnabled;
        TrySaveConfig("OBS Overlay Options");
        RefreshObsOverlayUrlUi();
    }

    internal void BtnStreamerPrivacy_Click(object sender, RoutedEventArgs e)
    {
        if (_streamerPrivacy is null) return;
        bool next = _streamerPrivacy.Toggle();
        var ops = OperationsTranslations.ForLanguage(_uiLanguage);
        string msg = next ? ops["streamerPrivacyOnToast"] : ops["streamerPrivacyOffToast"];
        SetStatusBarMessage($"{msg} ({_streamerPrivacy.GetSettings().Scope})");
    }

    internal void BtnNightMode_Click(object sender, RoutedEventArgs e)
    {
        bool nextActive;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            bool curActive = NightModeEvaluator.IsActive(cfg);
            cfg.NightModeSetting = curActive ? NightModeEvaluator.ModeOff : NightModeEvaluator.ModeOn;
            nextActive = NightModeEvaluator.IsActive(cfg);
        }
        TrySaveConfig("Cockpit Red Shift");
        _lastNightModeActive = nextActive;
        RefreshNightModeHeaderButton();
        RenderCockpitSystemCards(GetDesktopSanitizedState());
        RefreshServiceHealthUi();
        ObserveBackgroundTask("Cockpit Red Shift Broadcast", _webServer.BroadcastStateAsync());
        var fl = FlightTranslations.ForLanguage(_uiLanguage);
        SetStatusBarMessage(nextActive ? fl["webNightModeOnToast"] : fl["webNightModeOffToast"]);
    }

    private void BtnQuickToolsMenu_Click(object sender, RoutedEventArgs e)
    {
        if (PopupQuickTools is null)
            return;
        if (PopupQuickTools.IsOpen)
        {
            PopupQuickTools.IsOpen = false;
            return;
        }
        RefreshQuickToolsIndicator();
        // Disable hit-testing while open so WPF's outside-click capture closes the popup on press without re-firing Click on release.
        BtnQuickToolsMenu.IsHitTestVisible = false;
        PopupQuickTools.IsOpen = true;
    }

    private void PopupQuickTools_Opened(object sender, EventArgs e)
    {
        if (PopupQuickTools?.Child is DependencyObject popupChild)
            ApplyDesktopFontScale(_desktopFontScale, popupChild);
    }

    private void PopupQuickTools_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            CloseQuickToolsPopup();
            BtnQuickToolsMenu?.Focus();
            e.Handled = true;
        }
        else if (e.Key == System.Windows.Input.Key.F11)
        {
            CloseQuickToolsPopup();
            ToggleFullscreen();
            e.Handled = true;
        }
    }

    private void PopupQuickTools_Closed(object sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (BtnQuickToolsMenu is not null && PopupQuickTools?.IsOpen != true)
                BtnQuickToolsMenu.IsHitTestVisible = true;
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private void CloseQuickToolsPopup()
    {
        if (PopupQuickTools?.IsOpen == true)
            PopupQuickTools.IsOpen = false;
    }

    private void RefreshQuickToolsIndicator()
    {
        bool nightActive;
        lock (ConfigService.StateSyncRoot)
            nightActive = NightModeEvaluator.IsActive(_configService.Current);
        bool privacyActive = _streamerPrivacy?.GetSettings().Enabled == true;
        bool overlayActive = _isOverlayOpen;
        bool layoutActive = _isDesktopLayoutEditMode;

        static void SetQuickToolButtonState(Button? btn, bool active, bool danger = false)
        {
            if (btn is null) return;
            if (active)
            {
                string fillKey = danger ? "HudDangerBrush" : "HudAccentBrush";
                btn.SetResourceReference(BackgroundProperty, fillKey);
                btn.SetResourceReference(BorderBrushProperty, fillKey);
                btn.SetResourceReference(ForegroundProperty, "HudBgBrush");
                btn.FontWeight = FontWeights.Bold;
            }
            else
            {
                btn.SetResourceReference(BackgroundProperty, "HudPanelAltBrush");
                btn.SetResourceReference(BorderBrushProperty, "HudBorderBrush");
                btn.SetResourceReference(ForegroundProperty, "HudTextBrush");
                btn.FontWeight = FontWeights.SemiBold;
            }
        }

        SetQuickToolButtonState(BtnNightMode, nightActive, danger: true);
        SetQuickToolButtonState(BtnStreamerPrivacy, privacyActive, danger: true);
        SetQuickToolButtonState(BtnToggleOverlay, overlayActive);
        SetQuickToolButtonState(BtnDesktopLayoutEditor, layoutActive);
        SetQuickToolButtonState(BtnToggleFullscreen, _isFullscreen);

        bool anyDanger = nightActive || privacyActive;
        bool anyActive = anyDanger || overlayActive || layoutActive;
        if (QuickToolsActiveDot is not null)
        {
            QuickToolsActiveDot.Visibility = anyActive ? Visibility.Visible : Visibility.Collapsed;
            QuickToolsActiveDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, anyDanger ? "HudDangerBrush" : "HudAccentBrush");
        }
        if (BtnQuickToolsMenu is not null)
        {
            BtnQuickToolsMenu.SetResourceReference(
                BorderBrushProperty,
                anyDanger ? "HudDangerBrush" : (anyActive ? "HudAccentBrush" : "HudBorderBrush"));
        }
    }

    private void RefreshNightModeHeaderButton()
    {
        if (BtnNightMode is null)
            return;
        RefreshQuickToolsIndicator();
    }

    internal void StreamerPrivacyOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv || _suppressEvents || _streamerPrivacy is null)
            return;

        string scope = (sv.CmbStreamerPrivacyScope?.SelectedItem as ComboBoxItem)?.Tag as string ?? "global";
        _streamerPrivacy.SetPrivacy(
            scope: scope,
            hideLocation: sv.ChkPrivacyHideLocation?.IsChecked == true,
            hideCarrier: sv.ChkPrivacyHideCarrier?.IsChecked == true,
            hideTargetsAndCmdr: sv.ChkPrivacyHideTargetsCmdr?.IsChecked == true,
            hideCredits: sv.ChkPrivacyHideCredits?.IsChecked == true,
            redactAlertsAndTts: sv.ChkPrivacyRedactAlertsTts?.IsChecked == true);
    }

    private void RefreshStreamerPrivacyHeaderButton()
    {
        if (BtnStreamerPrivacy is null || _streamerPrivacy is null)
            return;
        RefreshQuickToolsIndicator();
    }

    internal void BtnCopyObsUrl_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        string url = BuildObsOverlayUrl(sv);
        if (TrySetClipboardText(url))
            SetStatusBarMessage($"✓ {url}");
    }

    internal void BtnOpenObsPreview_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (!_configService.Current.EnableObsOverlay)
        {
            SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["statusEnableObsFirst"]}");
            return;
        }
        try
        {
            using var _ = Process.Start(new ProcessStartInfo { FileName = BuildObsOverlayUrl(sv), UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("ObsOverlay", $"Failed to open OBS preview: {ex.Message}");
        }
    }

    internal void ChkEnableMobilePush_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv || _suppressEvents || _configService is null) return;
        bool enabled = sv.ChkEnableMobilePush?.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableMobilePush = enabled;
        if (sv.MobilePushOptionsPanel is not null)
            sv.MobilePushOptionsPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        TrySaveConfig("Toggle Mobile Push");
        RefreshIntegrationHeaderBadges();
    }

    internal void PushTriggerOption_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv || _suppressEvents || _configService is null) return;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            cfg.PushOnCarrierJump = sv.ChkPushCarrierJump?.IsChecked == true;
            cfg.PushOnCarrierLowTritium = sv.ChkPushLowTritium?.IsChecked == true;
            cfg.PushOnCovasTimer = sv.ChkPushCovasTimer?.IsChecked == true;
            cfg.PushOnValuableDiscovery = sv.ChkPushDiscovery?.IsChecked == true;
            cfg.PushOnBgsAlert = sv.ChkPushBgs?.IsChecked == true;
        }
        TrySaveConfig("Mobile Push Triggers");
    }

    internal void TxtPushTritiumThreshold_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_settingsView is not { } sv || _suppressEvents || _configService is null) return;
        if (int.TryParse(sv.TxtPushTritiumThreshold?.Text.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int val))
        {
            lock (ConfigService.StateSyncRoot)
                _configService.Current.PushCarrierTritiumThreshold = Math.Clamp(val, 50, 1000);
            ScheduleDebouncedConfigSave("Mobile Push Tritium Threshold");
        }
    }

    internal void BtnSaveMobilePush_Click(object sender, RoutedEventArgs e) =>
        _ = TrySaveMobilePushFromUi();

    private bool TrySaveMobilePushFromUi()
    {
        if (_settingsView is not { } sv || _configService is null) return false;
        string ntfyUrl = (sv.TxtPushNtfyUrl?.Text ?? "").Trim();
        string ntfyTok = (sv.TxtPushNtfyToken?.Text ?? "").Trim();
        string tgTok = (sv.TxtPushTelegramBotToken?.Text ?? "").Trim();
        string tgChat = (sv.TxtPushTelegramChatId?.Text ?? "").Trim();

        if (!string.IsNullOrEmpty(ntfyUrl) && !MobilePushNotificationService.TryValidateNtfyUrl(ntfyUrl, out _, out string ntfyErr))
        {
            SetStatusBarMessage($"⚠ {ntfyErr}");
            return false;
        }
        if ((!string.IsNullOrEmpty(tgTok) || !string.IsNullOrEmpty(tgChat)) &&
            !MobilePushNotificationService.TryValidateTelegram(tgTok, tgChat, out string tgErr))
        {
            SetStatusBarMessage($"⚠ {(string.IsNullOrEmpty(tgErr) ? SettingsTranslations.ForLanguage(_uiLanguage)["statusTelegramRequired"] : tgErr)}");
            return false;
        }

        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            cfg.PushNtfyUrl = ntfyUrl;
            cfg.PushNtfyToken = ntfyTok;
            cfg.PushTelegramBotToken = tgTok;
            cfg.PushTelegramChatId = tgChat;
        }
        if (!TrySaveConfig("Save Mobile Push Credentials"))
            return false;
        SetStatusBarMessage($"✓ {SettingsTranslations.ForLanguage(_uiLanguage)["statusMobilePushSaved"]}");
        return true;
    }

    internal async void BtnTestMobilePush_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Test Mobile Push", async () =>
        {
            if (_settingsView is not { } sv || sv.BtnTestMobilePush is null) return;
            if (sv.BtnTestMobilePush is { IsEnabled: false }) return;
            if (!TrySaveMobilePushFromUi()) return;
            if (!_configService.Current.EnableMobilePush)
            {
                SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["pushDisabledHint"]}");
                return;
            }
            sv.BtnTestMobilePush.IsEnabled = false;
            try
            {
                var (ok, msg) = await _mobilePush.TestPushAsync(_windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted) return;
                SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && _settingsView?.BtnTestMobilePush is { } btn)
                    ApplyButtonCooldown(btn, _mobilePush.GetTestCooldownSeconds(), "pushTestBtn");
            }
        });

    // =========================================================================
    // Raven Colonial Collaborative Colonisation Sync
    // =========================================================================

    internal void ChkEnableRavenColonial_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv || _suppressEvents || _configService is null) return;
        bool enabled = sv.ChkEnableRavenColonial.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableRavenColonial = enabled;
        sv.RavenColonialOptionsPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        TrySaveConfig("Enable Raven Colonial");
        RefreshIntegrationHeaderBadges();
    }

    internal void ChkRavenAutoContribute_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv || _suppressEvents || _configService is null) return;
        bool autoContrib = sv.ChkRavenAutoContribute.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.RavenColonialAutoContribute = autoContrib;
        TrySaveConfig("Raven Auto Contribute");
    }

    internal void BtnSaveRavenColonial_Click(object sender, RoutedEventArgs e) =>
        _ = TrySaveRavenColonialFromUi();

    private bool TrySaveRavenColonialFromUi()
    {
        if (_settingsView is not { } sv || _configService is null) return true;
        string buildId = (sv.TxtRavenBuildId?.Text ?? "").Trim();
        if (!string.IsNullOrEmpty(buildId) && !RavenColonialService.IsValidBuildId(buildId))
        {
            SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["statusRavenInvalidBuildId"]}");
            return false;
        }
        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.RavenColonialBuildId = buildId;
            _configService.Current.RavenColonialApiKey = (sv.TxtRavenApiKey?.Text ?? "").Trim();
        }
        if (!TrySaveConfig("Save Raven Colonial Credentials"))
            return false;
        SetStatusBarMessage($"✓ {SettingsTranslations.ForLanguage(_uiLanguage)["statusRavenSaved"]}");
        return true;
    }

    private int _ravenSyncInFlight;

    internal async void BtnSyncRavenColonial_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Raven Colonial Sync", async () =>
        {
            if (ViewOperations.BtnSyncRavenColonial is { IsEnabled: false } || _settingsView?.BtnSyncRavenNow is { IsEnabled: false })
                return;
            if (!TrySaveRavenColonialFromUi())
                return;

            if (!_configService.Current.EnableRavenColonial)
            {
                string msg = "Enable Raven Colonial in Settings -> Integrations first.";
                if (ViewOperations.TxtRavenColonisationStatus is not null)
                {
                    ViewOperations.TxtRavenColonisationStatus.Text = $"⚠ {msg}";
                    ViewOperations.TxtRavenColonisationStatus.Visibility = Visibility.Visible;
                }
                SetStatusBarMessage($"⚠ {msg}");
                return;
            }

            if (Interlocked.CompareExchange(ref _ravenSyncInFlight, 1, 0) != 0)
                return;
            if (ViewOperations.BtnSyncRavenColonial is not null) ViewOperations.BtnSyncRavenColonial.IsEnabled = false;
            if (_settingsView?.BtnSyncRavenNow is { } ravenPreBtn) ravenPreBtn.IsEnabled = false;
            try
            {
                var (ok, msg) = await _ravenColonial.SyncProjectAsync(force: true, _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted) return;
                if (ViewOperations.TxtRavenColonisationStatus is not null)
                {
                    ViewOperations.TxtRavenColonisationStatus.Text = ok ? $"✓ {msg}" : $"⚠ {msg}";
                    ViewOperations.TxtRavenColonisationStatus.Visibility = Visibility.Visible;
                }
                if (_settingsView?.TxtRavenStatus is { } stTxt)
                    stTxt.Text = msg;
                SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
            }
            catch (OperationCanceledException)
            {
                // Cancelled on shutdown
            }
            finally
            {
                Interlocked.Exchange(ref _ravenSyncInFlight, 0);
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                {
                    int cd = _ravenColonial.GetSyncCooldownSeconds();
                    if (ViewOperations.BtnSyncRavenColonial is not null)
                        ApplyButtonCooldown(ViewOperations.BtnSyncRavenColonial, cd, "ravenSyncBtn");
                    if (_settingsView?.BtnSyncRavenNow is { } settingsRavenBtn)
                        ApplyButtonCooldown(settingsRavenBtn, cd, "ravenSyncBtn");
                }
            }
        });

    internal void ApplySystemHealthToUi(ProcessNetworkHealthSnapshot snap)
    {
        if (ProcessHealthMiniStrip is not null && TxtProcessHealthMiniStrip is not null)
        {
            if (!snap.Enabled)
            {
                ProcessHealthMiniStrip.Visibility = Visibility.Collapsed;
            }
            else
            {
                ProcessHealthMiniStrip.Visibility = Visibility.Visible;
                TxtProcessHealthMiniStrip.Text = snap.SummaryText;
                string brushKey = snap.NetworkStatus switch
                {
                    "degraded" or "offline" => "HudDangerBrush",
                    "warn" => "HudAccentBrush",
                    _ => snap.GameRunning ? "HudOkBrush" : "HudSecondaryBrush"
                };
                TxtProcessHealthMiniStrip.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
                ProcessHealthMiniStrip.ToolTip = snap.GameRunning
                    ? $"{snap.ProcessName} (PID {snap.ProcessId}) · CPU {snap.CpuPercent:F1}% · RAM {snap.WorkingSetMb:N0} MB"
                    : snap.SummaryText;
            }
        }

        if (_settingsView?.TxtHealthMonitorPreview is { } preview)
        {
            preview.Text = snap.Enabled
                ? $"{snap.SummaryText} · RAM Priv {snap.PrivateMemoryMb:N0} MB ({snap.SampledAtUtc})"
                : "Monitor OFF";
        }
    }

    private void ProcessHealthMiniStrip_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
        RunUi("Process & Network Health Detail", () =>
        {
            e.Handled = true;
            var snap = _systemHealth.Current;
            var dp = DetailPopupTranslations.ForLanguage(_uiLanguage);
            string procVal = snap.GameRunning
                ? $"{snap.ProcessName} (PID {snap.ProcessId})"
                : "Offline";
            string netVal = !snap.NetworkProbeEnabled
                ? "OFF (Opt-in)"
                : snap.FrontierLatencyMs.HasValue
                    ? $"{snap.FrontierLatencyMs.Value} ms ({snap.NetworkStatus})"
                    : $"Unreachable ({snap.NetworkStatus})";
            string rawReport = $"{snap.SummaryText} | Process={procVal} | CPU={snap.CpuPercent:F1}% | WS={snap.WorkingSetMb:N0} MB | Priv={snap.PrivateMemoryMb:N0} MB | Net={netVal}";
            var fields = new List<(string Label, string Value)>
            {
                ("Process", procVal),
                ("CPU", $"{snap.CpuPercent:F1}%"),
                ("Working Set", $"{snap.WorkingSetMb:N0} MB"),
                ("Private RAM", $"{snap.PrivateMemoryMb:N0} MB"),
                ("Frontier Ping", netVal),
                ("Sample UTC", string.IsNullOrWhiteSpace(snap.SampledAtUtc) ? "—" : snap.SampledAtUtc)
            };
            var actions = new List<(string Label, Action OnClick)>
            {
                ($"📡 {dp["syncNow"]}", () =>
                {
                    CloseRowDetailOverlay();
                    ObserveBackgroundTask("Health Sample Refresh", _systemHealth.SampleNowAsync(forceNetworkProbe: true));
                }),
                ("📋 Copy", () =>
                {
                    if (TrySetClipboardText(rawReport))
                        SetStatusBarMessage($"✓ {SettingsTranslations.ForLanguage(_uiLanguage)["statusHealthMetricsCopied"]}");
                })
            };
            ShowStandaloneDetailOverlay(dp["statusBar"], "Elite Process & Network Health", fields, actions);
        });
}


