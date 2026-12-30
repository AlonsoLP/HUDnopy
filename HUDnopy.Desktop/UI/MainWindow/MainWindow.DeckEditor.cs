// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/MainWindow/MainWindow.DeckEditor.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Settings -> Control Deck Editor (tabs, Favorites, per-button
//              0.5x-4.0x scaling, multi-step macros, double-tap safety, JSON
//              export/import) and live Desktop Control Deck renderer.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HUDnopy.Models;
using HUDnopy.Services;

namespace HUDnopy;

public partial class MainWindow
{
    private readonly Dictionary<string, DateTimeOffset> _deckConfirmPendingUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _executingDeckButtons = new(StringComparer.OrdinalIgnoreCase);
    private string _lastDesktopDeckLiveSig = "";
    private (int DeckFlags, string Query, string? SelectedTab, string Language, bool AutoContext, bool HideUnassigned, bool UseCustomDeck, IReadOnlyList<GameBinding> BindingsRef)? _lastDesktopDeckRefreshKey;
    private bool _suppressDeckEditorEvents;
    private bool _deckExportImportBusy;
    private string? _lastDeckComboSelectedActionId;
    private double _editorSelectedSizeScale = 1.0;
    private string? _cachedDeckPreviewHex;
    private SolidColorBrush? _cachedDeckPreviewBrush;

    private static readonly SolidColorBrush DeckFavStarBrush = CreateFrozenDeckBrush(255, 250, 204, 21);
    private static readonly SolidColorBrush DeckConfirmWarnBrush = CreateFrozenDeckBrush(255, 248, 113, 113);
    private static readonly SolidColorBrush DeckActiveBgBrush = CreateFrozenDeckBrush(55, 34, 197, 94);
    private static readonly SolidColorBrush DeckActiveBorderBrush = CreateFrozenDeckBrush(255, 34, 197, 94);
    private static readonly SolidColorBrush DeckConfirmPendingBorderBrush = CreateFrozenDeckBrush(255, 239, 68, 68);

    private static SolidColorBrush CreateFrozenDeckBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    // =========================================================================
    // Live Desktop Control Deck Renderer (Favorites + Custom Tabs + Live State)
    // =========================================================================

    private void RenderResolvedDesktopDeck(ResolvedDeckTab? preResolvedTab = null)
    {
        if (DeckButtonsWrapPanel is null || _configService is null || _bindingsService is null || _fileWatcher is null)
            return;

        ResolvedDeckTab? activeTab = preResolvedTab;
        if (activeTab is null)
        {
            _lastDesktopDeckRefreshKey = null;
            string query = TxtSearchBinds?.Text?.Trim() ?? "";
            bool hideUnassigned = _configService.Current.HideUnassignedBindings;
            var tabs = DeckLayoutService.BuildResolvedTabs(
                _configService.Current, _bindingsService, _fileWatcher.State, _uiLanguage, hideUnassigned, query);

            activeTab = !string.IsNullOrEmpty(_selectedBindingCategory)
                ? tabs.FirstOrDefault(t => string.Equals(t.Id, _selectedBindingCategory, StringComparison.OrdinalIgnoreCase))
                : null;
            activeTab ??= tabs.FirstOrDefault();
        }

        // Prune expired confirmation timers but keep active pending confirmations across telemetry redraws
        var nowUtc = DateTimeOffset.UtcNow;
        if (_deckConfirmPendingUtc.Count > 0)
        {
            foreach (string expiredId in _deckConfirmPendingUtc.Where(kv => kv.Value <= nowUtc).Select(static kv => kv.Key).ToList())
                _deckConfirmPendingUtc.Remove(expiredId);
        }

        DeckButtonsWrapPanel.Children.Clear();
        if (activeTab is null)
            return;

        if (ViewControls?.Visibility == Visibility.Visible && TxtActiveSectionTitle is not null)
        {
            TxtActiveSectionTitle.Text = activeTab.Name.ToUpper(UiCulture);
        }

        _lastDesktopDeckLiveSig = BuildDeckLiveSignature(activeTab);
        var deckText = Localization.DeckTranslations.ForLanguage(_uiLanguage);
        string doubleTapTip = deckText["confirmDoubleTapTip"];

        foreach (var item in activeTab.Buttons)
        {
            double scale = DeckLayoutService.ClampSizeScale(item.SizeScale);
            double btnWidth = Math.Clamp(Math.Round(168.0 * scale), 88.0, 680.0);
            double btnHeight = Math.Clamp(Math.Round(96.0 * (0.70 + scale * 0.30)), 72.0, 185.0);

            var stack = new StackPanel
            {
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            var topBadges = new StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center
            };
            topBadges.Children.Add(new TextBlock
            {
                Text = item.Icon,
                FontSize = Math.Clamp(18.0 * (0.85 + scale * 0.15), 14.0, 28.0),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center
            });
            if (item.IsFavorite && !activeTab.IsFavoritesTab)
            {
                topBadges.Children.Add(new TextBlock
                {
                    Text = " ★",
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Top,
                    Foreground = DeckFavStarBrush
                });
            }
            if (item.RequireConfirmation)
            {
                topBadges.Children.Add(new TextBlock
                {
                    Text = " ⚠",
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Top,
                    Foreground = DeckConfirmWarnBrush
                });
            }
            stack.Children.Add(topBadges);

            bool hasPendingConfirm = item.RequireConfirmation &&
                                     _deckConfirmPendingUtc.TryGetValue(item.Id, out var pendingExp) &&
                                     pendingExp > nowUtc;

            var lbl = new TextBlock
            {
                Text = hasPendingConfirm ? deckText["confirmTapAgain"] : item.Label,
                FontWeight = FontWeights.Bold,
                FontSize = Math.Clamp(11.5 * (0.88 + scale * 0.12), 10.0, 17.0),
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 4)
            };
            stack.Children.Add(lbl);

            var bindText = new TextBlock
            {
                Text = item.IsActive ? $"● ON · {item.FormattedBind}" : item.FormattedBind,
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                FontSize = 10.5,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };
            bindText.SetResourceReference(TextBlock.ForegroundProperty, item.IsActive ? "HudOkBrush" : "HudAccentBrush");

            var bindBadge = new Border
            {
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 2, 6, 2),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Child = bindText
            };
            bindBadge.SetResourceReference(Border.BackgroundProperty, "HudBgBrush");
            bindBadge.SetResourceReference(Border.BorderBrushProperty, "HudBorderBrush");
            stack.Children.Add(bindBadge);

            var btn = new System.Windows.Controls.Button
            {
                Width = btnWidth,
                MinHeight = btnHeight,
                Margin = new Thickness(5),
                Padding = new Thickness(8, 6, 8, 6),
                Focusable = false,
                Content = stack,
                ToolTip = item.RequireConfirmation
                    ? $"{item.Label} ({item.ActionId}) — {doubleTapTip}"
                    : $"{item.Label} ({item.ActionId})"
            };
            btn.SetResourceReference(StyleProperty, "HudButtonStyle");

            System.Windows.Media.Brush? customBorderBrush = null;
            if (item.IsActive)
            {
                btn.Background = DeckActiveBgBrush;
                customBorderBrush = DeckActiveBorderBrush;
                btn.BorderBrush = customBorderBrush;
                btn.BorderThickness = new Thickness(2);
            }
            else if (!string.IsNullOrWhiteSpace(item.AccentHex))
            {
                try
                {
                    var br = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(item.AccentHex));
                    br.Freeze();
                    customBorderBrush = br;
                    btn.BorderBrush = customBorderBrush;
                    btn.BorderThickness = new Thickness(1.8);
                }
                catch { }
            }

            if (hasPendingConfirm)
                btn.BorderBrush = DeckConfirmPendingBorderBrush;

            var captured = item;
            var capturedLbl = lbl;
            var capturedBtn = btn;
            var capturedCustomBorder = customBorderBrush;
            string confirmTapAgainText = deckText["confirmTapAgain"];
            string confirmPromptFormat = deckText["confirmActionPrompt"];
            btn.Click += async (_, _) => await RunUiAsync($"Deck ({captured.ActionId})", async () =>
            {
                if (captured.RequireConfirmation)
                {
                    var now = DateTimeOffset.UtcNow;
                    if (!_deckConfirmPendingUtc.TryGetValue(captured.Id, out var expiresUtc) || now > expiresUtc)
                    {
                        var newExp = now.AddSeconds(2.5);
                        _deckConfirmPendingUtc[captured.Id] = newExp;
                        capturedLbl.Text = confirmTapAgainText;
                        capturedBtn.BorderBrush = DeckConfirmPendingBorderBrush;
                        SetStatusBarMessage(string.Format(confirmPromptFormat, captured.Label));
                        ObserveBackgroundTask("Deck Confirm Timeout", ExpireDeckConfirmAsync(captured.Id, newExp, capturedLbl, capturedBtn, capturedCustomBorder, captured.Label));
                        return;
                    }
                    _deckConfirmPendingUtc.Remove(captured.Id);
                    capturedLbl.Text = captured.Label;
                    if (capturedCustomBorder is not null)
                        capturedBtn.BorderBrush = capturedCustomBorder;
                    else
                        capturedBtn.ClearValue(BorderBrushProperty);
                }

                if (!_executingDeckButtons.Add(captured.Id))
                    return;
                try
                {
                    AudioPlaybackHelper.PlayDeckClickSfx(_configService.Current);
                    var radioRes = await _cockpitRadio.TryHandleDeckActionAsync(captured.ActionId);
                    if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                        return;
                    if (radioRes.Handled)
                    {
                        SetStatusBarMessage(radioRes.Success ? $"✓ {radioRes.Message}" : $"⚠ {radioRes.Message}");
                        await _webServer.BroadcastStateAsync();
                        return;
                    }

                    var (ok, msg) = await _inputSimulator.ExecuteActionAsync(captured.ActionId, _windowLifetimeCts.Token);
                    if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                        return;
                    SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
                }
                finally
                {
                    _executingDeckButtons.Remove(captured.Id);
                }
            });

            DeckButtonsWrapPanel.Children.Add(btn);
        }

        ApplyDesktopFontScale(_desktopFontScale, DeckButtonsWrapPanel);
    }

    private async Task ExpireDeckConfirmAsync(
        string buttonId,
        DateTimeOffset expectedExpiry,
        TextBlock labelBlock,
        System.Windows.Controls.Button button,
        System.Windows.Media.Brush? customBorderBrush,
        string originalLabel)
    {
        try
        {
            await Task.Delay(2600, _windowLifetimeCts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (_isExplicitExit || Dispatcher.HasShutdownStarted)
            return;
        if (_deckConfirmPendingUtc.TryGetValue(buttonId, out var currentExp) &&
            currentExp == expectedExpiry &&
            DateTimeOffset.UtcNow > currentExp)
        {
            _deckConfirmPendingUtc.Remove(buttonId);
            if (ReferenceEquals(button.Parent, DeckButtonsWrapPanel))
            {
                labelBlock.Text = originalLabel;
                if (customBorderBrush is not null)
                    button.BorderBrush = customBorderBrush;
                else
                    button.ClearValue(BorderBrushProperty);
            }
            else if (ViewControls?.Visibility == Visibility.Visible)
            {
                RenderResolvedDesktopDeck();
            }
        }
    }

    private void RefreshDesktopDeckLiveStatesIfVisible(ShipState s)
    {
        if (ViewControls?.Visibility != Visibility.Visible || DeckButtonsWrapPanel is null)
            return;

        int deckFlags =
            (s.LandingGearDown ? 1 << 0 : 0) |
            (s.CargoScoopDeployed ? 1 << 1 : 0) |
            (s.LightsOn ? 1 << 2 : 0) |
            (s.NightVision ? 1 << 3 : 0) |
            (s.HardpointsDeployed ? 1 << 4 : 0) |
            (s.SilentRunning ? 1 << 5 : 0) |
            (s.FlightAssistOff ? 1 << 6 : 0) |
            (s.SrvHandbrake ? 1 << 7 : 0) |
            (s.SrvHighBeam ? 1 << 8 : 0) |
            (s.SrvUsingTurretView ? 1 << 9 : 0) |
            (s.AnalysisMode ? 1 << 10 : 0) |
            (s.OnFoot ? 1 << 11 : 0) |
            (s.InSRV ? 1 << 12 : 0) |
            (s.Docked ? 1 << 13 : 0) |
            (s.Landed ? 1 << 14 : 0) |
            (s.IsInDanger ? 1 << 15 : 0) |
            (s.Supercruise ? 1 << 16 : 0);

        bool autoContext;
        bool hideUnassigned;
        bool useCustomDeck;
        lock (ConfigService.StateSyncRoot)
        {
            autoContext = _configService.Current.AutoContextDeck;
            hideUnassigned = _configService.Current.HideUnassignedBindings;
            useCustomDeck = _configService.Current.UseCustomDeckLayout;
        }

        string query = TxtSearchBinds?.Text?.Trim() ?? "";
        IReadOnlyList<GameBinding> bindingsRef = _bindingsService.Bindings;
        var refreshKey = (
            DeckFlags: deckFlags,
            Query: query,
            SelectedTab: _selectedBindingCategory,
            Language: _uiLanguage,
            AutoContext: autoContext,
            HideUnassigned: hideUnassigned,
            UseCustomDeck: useCustomDeck,
            BindingsRef: bindingsRef);

        if (_lastDesktopDeckRefreshKey is { } prevKey &&
            prevKey.DeckFlags == refreshKey.DeckFlags &&
            prevKey.AutoContext == refreshKey.AutoContext &&
            prevKey.HideUnassigned == refreshKey.HideUnassigned &&
            prevKey.UseCustomDeck == refreshKey.UseCustomDeck &&
            ReferenceEquals(prevKey.BindingsRef, refreshKey.BindingsRef) &&
            string.Equals(prevKey.Query, refreshKey.Query, StringComparison.Ordinal) &&
            string.Equals(prevKey.SelectedTab, refreshKey.SelectedTab, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(prevKey.Language, refreshKey.Language, StringComparison.Ordinal))
        {
            return;
        }

        var allTabs = DeckLayoutService.BuildResolvedTabs(
            _configService.Current, _bindingsService, s, _uiLanguage, hideUnassigned, query);

        if (autoContext && string.IsNullOrEmpty(query))
        {
            string? autoTabId = DeckLayoutService.ResolveAutoContextTabId(allTabs, s);
            if (!string.IsNullOrEmpty(autoTabId) &&
                !string.Equals(autoTabId, _selectedBindingCategory, StringComparison.OrdinalIgnoreCase))
            {
                _selectedBindingCategory = autoTabId;
                BuildBindingCategoryNavigation();
                return;
            }
        }

        var activeTab = allTabs.FirstOrDefault(t => string.Equals(t.Id, _selectedBindingCategory, StringComparison.OrdinalIgnoreCase))
                        ?? allTabs.FirstOrDefault();
        if (activeTab is null)
        {
            _lastDesktopDeckRefreshKey = refreshKey;
            return;
        }

        string sig = BuildDeckLiveSignature(activeTab);
        if (!string.Equals(sig, _lastDesktopDeckLiveSig, StringComparison.Ordinal))
            RenderResolvedDesktopDeck(activeTab);
        _lastDesktopDeckRefreshKey = refreshKey;
    }

    private static string BuildDeckLiveSignature(ResolvedDeckTab tab) =>
        $"{tab.Id}|{string.Join(",", tab.Buttons.Select(static b => $"{b.Id}:{(b.IsActive ? 1 : 0)}:{b.SizeScale}:{b.FormattedBind}:{b.Label}:{b.AccentHex}"))}";

    // =========================================================================
    // Settings -> Control Deck Editor (Tabs, Buttons, Macros, Size 0.5x-4.0x)
    // =========================================================================

    private const string DeckCustomMacroTag = "__macro__";

    private void InitializeDeckEditorUi()
    {
        if (_settingsView is not { } sv) return;
        if (sv.CmbDeckBtnAction is null || sv.LstDeckEditorTabs is null)
            return;

        bool prevSuppress = _suppressDeckEditorEvents;
        _suppressDeckEditorEvents = true;
        try
        {
            if (sv.TxtDeckActionSearch is not null) sv.TxtDeckActionSearch.Text = "";
            if (sv.BtnClearDeckActionSearch is not null) sv.BtnClearDeckActionSearch.Visibility = Visibility.Collapsed;
            _editorSelectedSizeScale = 1.0;
            if (sv.TxtDeckBtnSizeDisplay is not null) sv.TxtDeckBtnSizeDisplay.Text = "1.0×";
        }
        finally
        {
            _suppressDeckEditorEvents = prevSuppress;
        }

        PopulateDeckActionCombo();
        RefreshDeckEditorTabsList(selectIndex: 0);
        UpdateDeckButtonPreview();
    }

    private void PopulateDeckActionCombo(string? searchQuery = null, string? selectActionId = null)
    {
        if (_settingsView is not { } sv) return;
        if (sv.CmbDeckBtnAction is null)
            return;

        string query = (searchQuery ?? sv.TxtDeckActionSearch?.Text ?? "").Trim();
        var settingsText = Localization.SettingsTranslations.ForLanguage(_uiLanguage);
        string macroLabel = settingsText["deckCustomMacroOption"];
        bool wantMacro = !string.IsNullOrEmpty(selectActionId) &&
                         (string.Equals(selectActionId, DeckCustomMacroTag, StringComparison.Ordinal) ||
                          selectActionId.Contains(',', StringComparison.Ordinal) ||
                          selectActionId.StartsWith("Seq:", StringComparison.OrdinalIgnoreCase));

        bool prevSuppress = _suppressDeckEditorEvents;
        _suppressDeckEditorEvents = true;
        try
        {
            sv.CmbDeckBtnAction.Items.Clear();

            var macroItem = new ComboBoxItem { Content = macroLabel, Tag = DeckCustomMacroTag };
            sv.CmbDeckBtnAction.Items.Add(macroItem);

            ComboBoxItem? match = wantMacro ? macroItem : null;
            foreach (var b in _bindingsService.Bindings.OrderBy(static x => x.DisplayName))
            {
                var view = Localization.DeckTranslations.Present(b, _uiLanguage);
                string display = view.DisplayName;
                if (!string.IsNullOrEmpty(query) &&
                    !display.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                    !b.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                    !b.ActionId.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var item = new ComboBoxItem { Content = display, Tag = b, ToolTip = b.ActionId };
                sv.CmbDeckBtnAction.Items.Add(item);
                if (match is null && !string.IsNullOrEmpty(selectActionId) &&
                    string.Equals(b.ActionId, selectActionId, StringComparison.OrdinalIgnoreCase))
                {
                    match = item;
                }
            }

            if (match is not null)
            {
                sv.CmbDeckBtnAction.SelectedItem = match;
                _lastDeckComboSelectedActionId = match.Tag is GameBinding mgb ? mgb.ActionId : match.Tag as string;
            }
            else if (!string.IsNullOrEmpty(selectActionId))
            {
                _lastDeckComboSelectedActionId = selectActionId;
                sv.CmbDeckBtnAction.SelectedItem = wantMacro ? macroItem : null;
            }
            else if (sv.CmbDeckBtnAction.Items.Count > 1)
            {
                sv.CmbDeckBtnAction.SelectedIndex = 1;
                _lastDeckComboSelectedActionId = sv.CmbDeckBtnAction.SelectedItem is ComboBoxItem { Tag: GameBinding dgb } ? dgb.ActionId : null;
            }
            else if (sv.CmbDeckBtnAction.Items.Count > 0)
            {
                sv.CmbDeckBtnAction.SelectedIndex = 0;
                _lastDeckComboSelectedActionId = DeckCustomMacroTag;
            }
        }
        finally
        {
            _suppressDeckEditorEvents = prevSuppress;
        }

        UpdateDeckMacroPanelVisibility();
    }

    private void UpdateDeckMacroPanelVisibility()
    {
        if (_settingsView is not { } sv) return;
        if (sv.DeckMacroSeqPanel is null)
            return;
        bool isMacro = sv.CmbDeckBtnAction?.SelectedItem is ComboBoxItem { Tag: string tag } &&
                       string.Equals(tag, DeckCustomMacroTag, StringComparison.Ordinal);
        sv.DeckMacroSeqPanel.Visibility = isMacro ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshDeckEditorAccordionSummaries()
    {
        if (_settingsView is not { } sv) return;
        var t = Localization.SettingsTranslations.ForLanguage(_uiLanguage);
        var tabs = GetEditableDeckTabs();
        if (sv.LblExpDeckTabs is not null)
            sv.LblExpDeckTabs.Text = $"{t["deckTabsTitle"]} ({tabs.Count})";

        var tab = GetSelectedEditorTab();
        if (sv.LblExpDeckButtons is not null)
        {
            sv.LblExpDeckButtons.Text = tab is null
                ? t["deckButtonsTitle"]
                : $"{t["deckButtonsTitle"]} — {tab.Name} ({tab.Buttons.Count})";
        }

        if (sv.LblExpDeckBtnEditor is not null)
        {
            int btnIdx = sv.LstDeckEditorButtons?.SelectedIndex ?? -1;
            var btn = tab is not null && btnIdx >= 0 && btnIdx < tab.Buttons.Count ? tab.Buttons[btnIdx] : null;
            sv.LblExpDeckBtnEditor.Text = btn is null
                ? t["deckAddEditBtnTitle"]
                : $"{t["deckAddEditBtnTitle"]} ({btn.Label})";
        }
    }

    private void RefreshDeckMoveTargetTabs()
    {
        if (_settingsView is not { } sv) return;
        if (sv.CmbDeckBtnMoveTarget is null)
            return;

        var tabs = GetEditableDeckTabs();
        var current = GetSelectedEditorTab();
        var targets = tabs
            .Where(t => current is null || !string.Equals(t.Id, current.Id, StringComparison.OrdinalIgnoreCase))
            .Select(t => new FilterOption(t.Id, $"{t.Icon} {t.Name}"))
            .ToArray();

        bool prevSuppress = _suppressDeckEditorEvents;
        _suppressDeckEditorEvents = true;
        try
        {
            string? prev = sv.CmbDeckBtnMoveTarget.SelectedValue as string;
            sv.CmbDeckBtnMoveTarget.ItemsSource = targets;
            if (targets.Length > 0)
            {
                sv.CmbDeckBtnMoveTarget.SelectedValue = targets.Any(o => string.Equals(o.Key, prev, StringComparison.OrdinalIgnoreCase))
                    ? prev
                    : targets[0].Key;
            }
            if (sv.BtnDeckBtnMoveToTab is not null)
                sv.BtnDeckBtnMoveToTab.IsEnabled = targets.Length > 0;
        }
        finally
        {
            _suppressDeckEditorEvents = prevSuppress;
        }
    }

    private List<DeckTabDefinition> GetEditableDeckTabs() =>
        DeckLayoutService.EnsureEditableTabs(_configService.Current, _bindingsService);

    private DeckTabDefinition? GetSelectedEditorTab()
    {
        if (_settingsView is not { } sv) return null;
        var tabs = GetEditableDeckTabs();
        int idx = sv.LstDeckEditorTabs?.SelectedIndex ?? -1;
        return idx >= 0 && idx < tabs.Count ? tabs[idx] : null;
    }

    private void RefreshDeckEditorTabsList(int selectIndex = -1, int selectButtonIndex = -1)
    {
        if (_settingsView is not { } sv) return;
        if (sv.LstDeckEditorTabs is null)
            return;

        var tabs = GetEditableDeckTabs();
        int prevIdx = selectIndex >= 0 ? selectIndex : sv.LstDeckEditorTabs.SelectedIndex;

        bool prevSuppress = _suppressDeckEditorEvents;
        _suppressDeckEditorEvents = true;
        try
        {
            sv.LstDeckEditorTabs.Items.Clear();
            for (int i = 0; i < tabs.Count; i++)
            {
                var t = tabs[i];
                var btns = t.Buttons ?? new List<CustomDeckButtonItem>();
                string vis = t.IsVisible ? "●" : "○";
                string ctx = string.IsNullOrWhiteSpace(t.AutoContext) ? "" : $" [{t.AutoContext}]";
                int favCount = btns.Count(static b => b is not null && b.IsFavorite);
                string favNote = favCount > 0 ? $" ★{favCount}" : "";
                sv.LstDeckEditorTabs.Items.Add($"{i + 1}. {t.Icon} {t.Name} ({btns.Count}){ctx}{favNote}  {vis}");
            }
            if (tabs.Count > 0)
                sv.LstDeckEditorTabs.SelectedIndex = Math.Clamp(prevIdx < 0 ? 0 : prevIdx, 0, tabs.Count - 1);
        }
        finally
        {
            _suppressDeckEditorEvents = prevSuppress;
        }

        PopulateSelectedTabEditorFields();
        RefreshDeckMoveTargetTabs();
        RefreshDeckEditorButtonsList(selectButtonIndex);
    }

    private void PopulateSelectedTabEditorFields()
    {
        if (_settingsView is not { } sv) return;
        var tab = GetSelectedEditorTab();
        if (tab is null) return;
        bool prevSuppress = _suppressDeckEditorEvents;
        _suppressDeckEditorEvents = true;
        try
        {
            if (sv.TxtDeckTabName is not null) sv.TxtDeckTabName.Text = tab.Name;
            if (sv.TxtDeckTabIcon is not null) sv.TxtDeckTabIcon.Text = tab.Icon;
            if (sv.CmbDeckTabAutoContext is not null) sv.CmbDeckTabAutoContext.SelectedValue = tab.AutoContext ?? "";
        }
        finally
        {
            _suppressDeckEditorEvents = prevSuppress;
        }
    }

    private void RefreshDeckEditorButtonsList(int selectIndex = -1)
    {
        if (_settingsView is not { } sv) return;
        if (sv.LstDeckEditorButtons is null)
            return;

        var tab = GetSelectedEditorTab();
        int prevIdx = selectIndex >= 0 ? selectIndex : sv.LstDeckEditorButtons.SelectedIndex;

        bool prevSuppress = _suppressDeckEditorEvents;
        _suppressDeckEditorEvents = true;
        try
        {
            sv.LstDeckEditorButtons.Items.Clear();
            if (tab is not null)
            {
                tab.Buttons ??= new List<CustomDeckButtonItem>();
                for (int i = 0; i < tab.Buttons.Count; i++)
                {
                    var b = tab.Buttons[i];
                    if (b is null) continue;
                    string fav = b.IsFavorite ? "★ " : "";
                    string conf = b.RequireConfirmation ? "⚠ " : "";
                    string size = $"{DeckLayoutService.ClampSizeScale(b.SizeScale).ToString("0.##", CultureInfo.InvariantCulture)}×";
                    string col = string.IsNullOrWhiteSpace(b.AccentHex) ? "" : $" [{b.AccentHex}]";
                    sv.LstDeckEditorButtons.Items.Add($"{i + 1}. {fav}{conf}{b.Icon} {b.Label}  ({size}){col}");
                }
                if (tab.Buttons.Count > 0 && prevIdx >= 0)
                    sv.LstDeckEditorButtons.SelectedIndex = Math.Clamp(prevIdx, 0, tab.Buttons.Count - 1);
            }
        }
        finally
        {
            _suppressDeckEditorEvents = prevSuppress;
        }

        LoadSelectedButtonIntoEditor();
    }

    private async Task CommitDeckEditorChangesAsync(string statusMessage)
    {
        lock (ConfigService.StateSyncRoot)
        lock (DeckLayoutService.DeckTabsSyncRoot)
        {
            var tabs = GetEditableDeckTabs();
            for (int i = 0; i < tabs.Count; i++)
            {
                tabs[i].Order = i;
                tabs[i].Buttons ??= new List<CustomDeckButtonItem>();
                for (int j = 0; j < tabs[i].Buttons.Count; j++)
                    tabs[i].Buttons[j].Order = j;
            }
            _configService.Current.UseCustomDeckLayout = true;
        }
        _lastDesktopDeckRefreshKey = null;
        TrySaveConfig("Control Deck Layout");
        SetStatusBarMessage($"✓ {statusMessage}");
        if (NavControls.IsChecked == true)
            BuildBindingCategoryNavigation();
        await _webServer.BroadcastStateAsync();
    }

    internal void LstDeckEditorTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDeckEditorEvents) return;
        PopulateSelectedTabEditorFields();
        RefreshDeckMoveTargetTabs();
        RefreshDeckEditorButtonsList(selectIndex: 0);
    }

    internal void LstDeckEditorButtons_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDeckEditorEvents) return;
        LoadSelectedButtonIntoEditor();
    }

    private void LoadSelectedButtonIntoEditor()
    {
        if (_settingsView is not { } sv) return;
        var tab = GetSelectedEditorTab();
        int idx = sv.LstDeckEditorButtons?.SelectedIndex ?? -1;
        if (tab is null || tab.Buttons is null || idx < 0 || idx >= tab.Buttons.Count || tab.Buttons[idx] is null)
        {
            bool prevClearSuppress = _suppressDeckEditorEvents;
            _suppressDeckEditorEvents = true;
            try
            {
                if (sv.TxtDeckBtnLabel is not null) sv.TxtDeckBtnLabel.Text = "";
                if (sv.TxtDeckBtnIcon is not null) sv.TxtDeckBtnIcon.Text = "";
                if (sv.TxtDeckBtnAccentHex is not null) sv.TxtDeckBtnAccentHex.Text = "";
                if (sv.ChkDeckBtnFavorite is not null) sv.ChkDeckBtnFavorite.IsChecked = false;
                if (sv.ChkDeckBtnConfirm is not null) sv.ChkDeckBtnConfirm.IsChecked = false;
                _editorSelectedSizeScale = 1.0;
                if (sv.TxtDeckBtnSizeDisplay is not null) sv.TxtDeckBtnSizeDisplay.Text = "1×";
                if (sv.TxtDeckBtnMacroSeq is not null) sv.TxtDeckBtnMacroSeq.Text = "";
            }
            finally
            {
                _suppressDeckEditorEvents = prevClearSuppress;
            }
            UpdateDeckButtonPreview();
            RefreshDeckEditorAccordionSummaries();
            return;
        }

        var b = tab.Buttons[idx];
        string actionId = b.ActionId ?? "";
        bool knownBinding = !string.IsNullOrEmpty(actionId) &&
                            _bindingsService.Bindings.Any(x => string.Equals(x.ActionId, actionId, StringComparison.OrdinalIgnoreCase));
        bool useCustomMacroField = !string.IsNullOrEmpty(actionId) &&
                                   (!knownBinding ||
                                    actionId.Contains(',', StringComparison.Ordinal) ||
                                    actionId.StartsWith("Seq:", StringComparison.OrdinalIgnoreCase));

        bool prevSuppress = _suppressDeckEditorEvents;
        _suppressDeckEditorEvents = true;
        try
        {
            if (sv.TxtDeckBtnLabel is not null) sv.TxtDeckBtnLabel.Text = b.Label ?? "";
            if (sv.TxtDeckBtnIcon is not null) sv.TxtDeckBtnIcon.Text = b.Icon ?? "";
            if (sv.TxtDeckBtnAccentHex is not null) sv.TxtDeckBtnAccentHex.Text = b.AccentHex ?? "";
            if (sv.ChkDeckBtnFavorite is not null) sv.ChkDeckBtnFavorite.IsChecked = b.IsFavorite;
            if (sv.ChkDeckBtnConfirm is not null) sv.ChkDeckBtnConfirm.IsChecked = b.RequireConfirmation;
            _editorSelectedSizeScale = DeckLayoutService.ClampSizeScale(b.SizeScale);
            if (sv.TxtDeckBtnSizeDisplay is not null)
                sv.TxtDeckBtnSizeDisplay.Text = $"{_editorSelectedSizeScale.ToString("0.##", CultureInfo.InvariantCulture)}×";
            if (sv.TxtDeckBtnMacroSeq is not null) sv.TxtDeckBtnMacroSeq.Text = useCustomMacroField ? actionId : "";
        }
        finally
        {
            _suppressDeckEditorEvents = prevSuppress;
        }

        PopulateDeckActionCombo(searchQuery: "", selectActionId: useCustomMacroField ? DeckCustomMacroTag : actionId);
        if (sv.TxtDeckActionSearch is not null && !string.IsNullOrEmpty(sv.TxtDeckActionSearch.Text))
        {
            bool prevSearchSuppress = _suppressDeckEditorEvents;
            _suppressDeckEditorEvents = true;
            try
            {
                sv.TxtDeckActionSearch.Text = "";
                if (sv.BtnClearDeckActionSearch is not null) sv.BtnClearDeckActionSearch.Visibility = Visibility.Collapsed;
            }
            finally
            {
                _suppressDeckEditorEvents = prevSearchSuppress;
            }
        }
        UpdateDeckButtonPreview();
        RefreshDeckEditorAccordionSummaries();
    }

    internal void CmbDeckBtnAction_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressDeckEditorEvents) return;
        UpdateDeckMacroPanelVisibility();
        if (sv.CmbDeckBtnAction?.SelectedItem is ComboBoxItem { Tag: GameBinding gb })
        {
            _lastDeckComboSelectedActionId = gb.ActionId;
            var view = Localization.DeckTranslations.Present(gb, _uiLanguage);
            if (sv.TxtDeckBtnLabel is not null) sv.TxtDeckBtnLabel.Text = view.DisplayName;
            if (sv.TxtDeckBtnIcon is not null) sv.TxtDeckBtnIcon.Text = string.IsNullOrWhiteSpace(gb.IconGlyph) ? "⚡" : gb.IconGlyph;
            if (sv.TxtDeckBtnMacroSeq is not null) sv.TxtDeckBtnMacroSeq.Text = "";
            UpdateDeckButtonPreview();
        }
        else if (sv.CmbDeckBtnAction?.SelectedItem is ComboBoxItem { Tag: string tag })
        {
            _lastDeckComboSelectedActionId = tag;
        }
    }

    internal void TxtDeckActionSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressDeckEditorEvents || sv.TxtDeckActionSearch is null)
            return;
        string q = sv.TxtDeckActionSearch.Text ?? "";
        if (sv.BtnClearDeckActionSearch is not null)
            sv.BtnClearDeckActionSearch.Visibility = string.IsNullOrEmpty(q) ? Visibility.Collapsed : Visibility.Visible;
        string? curActionId = sv.CmbDeckBtnAction?.SelectedItem switch
        {
            ComboBoxItem { Tag: GameBinding gb } => gb.ActionId,
            ComboBoxItem { Tag: string t } => t,
            _ => _lastDeckComboSelectedActionId
        };
        DebounceSearch(() =>
        {
            if (_isExplicitExit || Dispatcher.HasShutdownStarted || _settingsView is not { } currentSv)
                return;
            PopulateDeckActionCombo(searchQuery: currentSv.TxtDeckActionSearch?.Text ?? q, selectActionId: curActionId);
        }, 150);
    }

    internal void BtnClearDeckActionSearch_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (sv.TxtDeckActionSearch is null)
            return;
        sv.TxtDeckActionSearch.Text = "";
        sv.TxtDeckActionSearch.Focus();
    }

    internal void BtnDeckQuickIcon_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (sender is System.Windows.Controls.Button { Tag: string glyph } && sv.TxtDeckBtnIcon is not null)
        {
            sv.TxtDeckBtnIcon.Text = glyph;
            UpdateDeckButtonPreview();
        }
    }

    internal void BtnDeckQuickColor_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (sender is System.Windows.Controls.Button { Tag: string hex } && sv.TxtDeckBtnAccentHex is not null)
        {
            sv.TxtDeckBtnAccentHex.Text = hex;
            UpdateDeckButtonPreview();
        }
    }

    internal void BtnDeckSizeStep_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (sender is not System.Windows.Controls.Button { Tag: string rawDelta } || !int.TryParse(rawDelta, out int delta))
            return;
        var presets = DeckLayoutService.SizeScalePresets;
        int nearestIdx = 0;
        double bestDiff = double.MaxValue;
        for (int i = 0; i < presets.Length; i++)
        {
            double diff = Math.Abs(presets[i] - _editorSelectedSizeScale);
            if (diff < bestDiff) { bestDiff = diff; nearestIdx = i; }
        }
        int nextIdx = Math.Clamp(nearestIdx + delta, 0, presets.Length - 1);
        _editorSelectedSizeScale = presets[nextIdx];
        if (sv.TxtDeckBtnSizeDisplay is not null)
            sv.TxtDeckBtnSizeDisplay.Text = $"{_editorSelectedSizeScale.ToString("0.##", CultureInfo.InvariantCulture)}×";
        UpdateDeckButtonPreview();
    }

    internal void DeckEditorPreviewField_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_suppressDeckEditorEvents)
            UpdateDeckButtonPreview();
    }

    internal void DeckEditorPreviewCheck_Click(object sender, RoutedEventArgs e) => UpdateDeckButtonPreview();

    private void UpdateDeckButtonPreview()
    {
        if (_settingsView is not { } sv) return;
        if (sv.DeckButtonPreviewBorder is null || sv.TxtDeckPreviewIcon is null || sv.TxtDeckPreviewLabel is null || sv.TxtDeckPreviewMeta is null)
            return;
        string icon = string.IsNullOrWhiteSpace(sv.TxtDeckBtnIcon?.Text) ? "⚡" : sv.TxtDeckBtnIcon.Text.Trim();
        string previewFallback = Localization.DeckTranslations.ForLanguage(_uiLanguage)["previewFallback"];
        string label = string.IsNullOrWhiteSpace(sv.TxtDeckBtnLabel?.Text) ? previewFallback : sv.TxtDeckBtnLabel.Text.Trim();
        string badges = (sv.ChkDeckBtnFavorite?.IsChecked == true ? " ★" : "") + (sv.ChkDeckBtnConfirm?.IsChecked == true ? " ⚠" : "");
        sv.TxtDeckPreviewIcon.Text = icon + badges;
        sv.TxtDeckPreviewLabel.Text = label;
        sv.TxtDeckPreviewMeta.Text = $"{_editorSelectedSizeScale.ToString("0.##", CultureInfo.InvariantCulture)}×";
        sv.DeckButtonPreviewBorder.Width = Math.Clamp(Math.Round(135.0 * _editorSelectedSizeScale), 96.0, 320.0);

        string hex = sv.TxtDeckBtnAccentHex?.Text?.Trim() ?? "";
        if (!string.IsNullOrWhiteSpace(hex))
        {
            if (!hex.StartsWith('#')) hex = "#" + hex;
            if (string.Equals(hex, _cachedDeckPreviewHex, StringComparison.OrdinalIgnoreCase) && _cachedDeckPreviewBrush is not null)
            {
                sv.DeckButtonPreviewBorder.BorderBrush = _cachedDeckPreviewBrush;
                return;
            }
            try
            {
                var brush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
                brush.Freeze();
                _cachedDeckPreviewHex = hex;
                _cachedDeckPreviewBrush = brush;
                sv.DeckButtonPreviewBorder.BorderBrush = brush;
                return;
            }
            catch { }
        }
        _cachedDeckPreviewHex = null;
        _cachedDeckPreviewBrush = null;
        sv.DeckButtonPreviewBorder.SetResourceReference(Border.BorderBrushProperty, "HudAccentBrush");
    }

    internal async void BtnDeckTabAdd_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Add Tab", async () =>
        {
            var t = Localization.SettingsTranslations.ForLanguage(_uiLanguage);
            int newIndex;
            lock (ConfigService.StateSyncRoot)
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tabs = GetEditableDeckTabs();
                tabs.Add(new DeckTabDefinition
                {
                    Id = $"tab_{Guid.NewGuid():N}"[..12],
                    Name = $"{t["deckDefaultCustomTab"]} {tabs.Count + 1}",
                    Icon = "🎛",
                    AutoContext = "",
                    Order = tabs.Count,
                    IsVisible = true
                });
                newIndex = tabs.Count - 1;
            }
            RefreshDeckEditorTabsList(newIndex);
            await CommitDeckEditorChangesAsync(t["deckTabAddedStatus"]);
        });

    internal async void BtnDeckTabSave_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Save Tab", async () =>
        {
            if (_settingsView is not { } sv) return;
            string name = sv.TxtDeckTabName?.Text?.Trim() ?? "";
            string icon = sv.TxtDeckTabIcon?.Text?.Trim() ?? "";
            string autoCtx = sv.CmbDeckTabAutoContext?.SelectedValue as string ?? "";
            string tabName;
            int selectedIdx = _settingsView?.LstDeckEditorTabs?.SelectedIndex ?? -1;
            lock (ConfigService.StateSyncRoot)
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tabs = GetEditableDeckTabs();
                var tab = selectedIdx >= 0 && selectedIdx < tabs.Count ? tabs[selectedIdx] : null;
                if (tab is null) return;
                if (!string.IsNullOrWhiteSpace(name))
                    tab.Name = name;
                if (!string.IsNullOrWhiteSpace(icon))
                    tab.Icon = icon;
                tab.AutoContext = autoCtx;
                tabName = tab.Name;
            }
            RefreshDeckEditorTabsList();
            await CommitDeckEditorChangesAsync(string.Format(Localization.SettingsTranslations.ForLanguage(_uiLanguage)["deckTabUpdatedStatus"], tabName));
        });

    internal async void BtnDeckTabUp_Click(object sender, RoutedEventArgs e) =>
        await MoveDeckTabAsync(-1);

    internal async void BtnDeckTabDown_Click(object sender, RoutedEventArgs e) =>
        await MoveDeckTabAsync(1);

    private async Task MoveDeckTabAsync(int delta) =>
        await RunUiAsync("Deck Move Tab", async () =>
        {
            if (_settingsView is not { } sv) return;
            int idx = sv.LstDeckEditorTabs?.SelectedIndex ?? -1;
            int target = idx + delta;
            lock (ConfigService.StateSyncRoot)
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tabs = GetEditableDeckTabs();
                if (idx < 0 || target < 0 || target >= tabs.Count) return;
                var item = tabs[idx];
                tabs.RemoveAt(idx);
                tabs.Insert(target, item);
            }
            RefreshDeckEditorTabsList(target);
            await CommitDeckEditorChangesAsync(Localization.SettingsTranslations.ForLanguage(_uiLanguage)["deckTabOrderUpdatedStatus"]);
        });

    internal async void BtnDeckTabToggleVis_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Toggle Tab Visibility", async () =>
        {
            var t = Localization.SettingsTranslations.ForLanguage(_uiLanguage);
            string tabName = "";
            bool isVisible = false;
            bool blockedLastVisible = false;
            int selectedIdx = _settingsView?.LstDeckEditorTabs?.SelectedIndex ?? -1;
            lock (ConfigService.StateSyncRoot)
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tabs = GetEditableDeckTabs();
                var tab = selectedIdx >= 0 && selectedIdx < tabs.Count ? tabs[selectedIdx] : null;
                if (tab is null) return;
                if (tab.IsVisible && tabs.Count(static x => x.IsVisible) <= 1)
                {
                    blockedLastVisible = true;
                }
                else
                {
                    tab.IsVisible = !tab.IsVisible;
                    tabName = tab.Name;
                    isVisible = tab.IsVisible;
                }
            }
            if (blockedLastVisible)
            {
                SetStatusBarMessage($"⚠ {t["deckLastVisibleTabError"]}");
                return;
            }
            RefreshDeckEditorTabsList();
            await CommitDeckEditorChangesAsync(string.Format(t[isVisible ? "deckTabShownStatus" : "deckTabHiddenStatus"], tabName));
        });

    internal async void BtnDeckTabDelete_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Delete Tab", async () =>
        {
            if (_settingsView is not { } sv) return;
            var t = Localization.SettingsTranslations.ForLanguage(_uiLanguage);
            int idx = sv.LstDeckEditorTabs?.SelectedIndex ?? -1;
            string removed = "";
            bool tooFew = false;
            bool blockedLastVisible = false;
            bool invalidIdx = false;
            lock (ConfigService.StateSyncRoot)
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tabs = GetEditableDeckTabs();
                if (idx < 0 || idx >= tabs.Count)
                {
                    invalidIdx = true;
                }
                else if (tabs.Count <= 1)
                {
                    tooFew = true;
                }
                else if (tabs[idx].IsVisible && tabs.Count(static x => x.IsVisible) <= 1)
                {
                    blockedLastVisible = true;
                }
                else
                {
                    removed = tabs[idx].Name;
                    tabs.RemoveAt(idx);
                }
            }
            if (invalidIdx) return;
            if (tooFew)
            {
                SetStatusBarMessage($"⚠ {t["deckMinOneTabError"]}");
                return;
            }
            if (blockedLastVisible)
            {
                SetStatusBarMessage($"⚠ {t["deckLastVisibleTabError"]}");
                return;
            }
            RefreshDeckEditorTabsList(Math.Max(0, idx - 1));
            await CommitDeckEditorChangesAsync(string.Format(t["deckTabRemovedStatus"], removed));
        });

    internal static bool IsValidMacroSequence(string? macroSeq)
    {
        if (string.IsNullOrWhiteSpace(macroSeq))
            return false;
        string raw = macroSeq.Trim();
        if (raw.StartsWith("Seq:", StringComparison.OrdinalIgnoreCase))
            raw = raw[4..];
        string[] steps = raw.Split(',', StringSplitOptions.TrimEntries);
        int validSteps = 0;
        foreach (string s in steps)
        {
            if (string.IsNullOrWhiteSpace(s))
                return false;
            foreach (char c in s)
            {
                if (char.IsControl(c))
                    return false;
            }
            validSteps++;
        }
        return validSteps is >= 1 and <= 32;
    }

    private (CustomDeckButtonItem? Button, string? ValidationError) BuildEditorButtonItemChecked(string? existingId = null)
    {
        var sv = EnsureSettingsViewLoaded();
        var t = Localization.SettingsTranslations.ForLanguage(_uiLanguage);
        bool isMacroSelected = sv.CmbDeckBtnAction?.SelectedItem is ComboBoxItem { Tag: string tag } &&
                               string.Equals(tag, DeckCustomMacroTag, StringComparison.Ordinal);
        string macroSeq = isMacroSelected ? (sv.TxtDeckBtnMacroSeq?.Text?.Trim() ?? "") : "";
        if (isMacroSelected && !IsValidMacroSequence(macroSeq))
            return (null, t["deckInvalidMacroError"]);

        string actionId = isMacroSelected
            ? macroSeq
            : (sv.CmbDeckBtnAction?.SelectedItem is ComboBoxItem { Tag: GameBinding gb } ? gb.ActionId : "");

        string rawLabel = sv.TxtDeckBtnLabel?.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(rawLabel))
            return (null, t["deckEmptyLabelError"]);

        string icon = string.IsNullOrWhiteSpace(sv.TxtDeckBtnIcon?.Text) ? "⚡" : sv.TxtDeckBtnIcon.Text.Trim();
        string rawHex = sv.TxtDeckBtnAccentHex?.Text?.Trim() ?? "";
        string hex = string.IsNullOrWhiteSpace(rawHex)
            ? ""
            : (ConfigService.NormalizeHex6(rawHex) ?? "");

        double sizeScale = DeckLayoutService.ClampSizeScale(_editorSelectedSizeScale);

        return (new CustomDeckButtonItem
        {
            Id = existingId ?? Guid.NewGuid().ToString("N")[..8],
            Label = rawLabel,
            Icon = icon,
            ActionId = actionId,
            AccentHex = hex,
            IsVisible = true,
            IsFavorite = sv.ChkDeckBtnFavorite?.IsChecked == true,
            RequireConfirmation = sv.ChkDeckBtnConfirm?.IsChecked == true,
            SizeScale = sizeScale
        }, null);
    }

    internal async void BtnDeckBtnAdd_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Add Button", async () =>
        {
            var (btn, error) = BuildEditorButtonItemChecked();
            if (btn is null)
            {
                if (!string.IsNullOrWhiteSpace(error))
                    SetStatusBarMessage($"⚠ {error}");
                return;
            }
            if (string.IsNullOrWhiteSpace(btn.ActionId))
            {
                SetStatusBarMessage($"⚠ {Localization.SettingsTranslations.ForLanguage(_uiLanguage)["deckInvalidMacroError"]}");
                return;
            }
            string tabName = "";
            int newBtnIdx = -1;
            int selectedTabIdx = _settingsView?.LstDeckEditorTabs?.SelectedIndex ?? -1;
            lock (ConfigService.StateSyncRoot)
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tabs = GetEditableDeckTabs();
                var tab = selectedTabIdx >= 0 && selectedTabIdx < tabs.Count ? tabs[selectedTabIdx] : null;
                if (tab is null) return;
                tab.Buttons ??= new List<CustomDeckButtonItem>();
                btn.Order = tab.Buttons.Count;
                tab.Buttons.Add(btn);
                tabName = tab.Name;
                newBtnIdx = tab.Buttons.Count - 1;
            }
            RefreshDeckEditorTabsList(selectButtonIndex: newBtnIdx);
            await CommitDeckEditorChangesAsync(string.Format(Localization.SettingsTranslations.ForLanguage(_uiLanguage)["deckBtnAddedStatus"], btn.Label, tabName));
        });

    internal async void BtnDeckBtnUpdate_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Update Button", async () =>
        {
            if (_settingsView is not { } sv) return;
            int idx = sv.LstDeckEditorButtons?.SelectedIndex ?? -1;
            if (idx < 0) return;

            // Build and validate UI values BEFORE acquiring DeckTabsSyncRoot lock
            var (built, error) = BuildEditorButtonItemChecked(existingId: "pending");
            if (built is null)
            {
                if (!string.IsNullOrWhiteSpace(error))
                    SetStatusBarMessage($"⚠ {error}");
                return;
            }

            CustomDeckButtonItem? updated = null;
            int selectedTabIdx = sv.LstDeckEditorTabs?.SelectedIndex ?? -1;
            lock (ConfigService.StateSyncRoot)
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tabs = GetEditableDeckTabs();
                var tab = selectedTabIdx >= 0 && selectedTabIdx < tabs.Count ? tabs[selectedTabIdx] : null;
                if (tab is null || tab.Buttons is null || idx < 0 || idx >= tab.Buttons.Count) return;

                var existing = tab.Buttons[idx];
                built.Id = existing.Id;
                built.IsVisible = existing.IsVisible;
                if (string.IsNullOrWhiteSpace(built.ActionId))
                    built.ActionId = existing.ActionId;
                built.Order = idx;
                tab.Buttons[idx] = built;
                updated = built;
            }
            if (updated is null) return;
            RefreshDeckEditorTabsList(selectButtonIndex: idx);
            await CommitDeckEditorChangesAsync(string.Format(Localization.SettingsTranslations.ForLanguage(_uiLanguage)["deckBtnUpdatedStatus"], updated.Label, $"{updated.SizeScale.ToString("0.##", CultureInfo.InvariantCulture)}×"));
        });

    internal async void BtnDeckBtnUp_Click(object sender, RoutedEventArgs e) =>
        await MoveDeckButtonAsync(-1);

    internal async void BtnDeckBtnDown_Click(object sender, RoutedEventArgs e) =>
        await MoveDeckButtonAsync(1);

    private async Task MoveDeckButtonAsync(int delta) =>
        await RunUiAsync("Deck Move Button", async () =>
        {
            if (_settingsView is not { } sv) return;
            int idx = sv.LstDeckEditorButtons?.SelectedIndex ?? -1;
            int target = idx + delta;
            int selectedTabIdx = sv.LstDeckEditorTabs?.SelectedIndex ?? -1;
            lock (ConfigService.StateSyncRoot)
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tabs = GetEditableDeckTabs();
                var tab = selectedTabIdx >= 0 && selectedTabIdx < tabs.Count ? tabs[selectedTabIdx] : null;
                if (tab is null || tab.Buttons is null || idx < 0 || target < 0 || target >= tab.Buttons.Count) return;
                var item = tab.Buttons[idx];
                tab.Buttons.RemoveAt(idx);
                tab.Buttons.Insert(target, item);
            }
            RefreshDeckEditorButtonsList(target);
            await CommitDeckEditorChangesAsync(Localization.SettingsTranslations.ForLanguage(_uiLanguage)["deckBtnOrderUpdatedStatus"]);
        });

    internal async void BtnDeckBtnToggleFav_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Toggle Favorite", async () =>
        {
            if (_settingsView is not { } sv) return;
            int idx = sv.LstDeckEditorButtons?.SelectedIndex ?? -1;
            bool isFav = false;
            string label = "";
            bool found = false;
            int selectedTabIdx = sv.LstDeckEditorTabs?.SelectedIndex ?? -1;
            lock (ConfigService.StateSyncRoot)
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tabs = GetEditableDeckTabs();
                var tab = selectedTabIdx >= 0 && selectedTabIdx < tabs.Count ? tabs[selectedTabIdx] : null;
                if (tab is null || tab.Buttons is null || idx < 0 || idx >= tab.Buttons.Count) return;
                tab.Buttons[idx].IsFavorite = !tab.Buttons[idx].IsFavorite;
                isFav = tab.Buttons[idx].IsFavorite;
                label = tab.Buttons[idx].Label;
                found = true;
            }
            if (!found) return;
            RefreshDeckEditorTabsList(selectButtonIndex: idx);
            await CommitDeckEditorChangesAsync(string.Format(Localization.SettingsTranslations.ForLanguage(_uiLanguage)[isFav ? "deckBtnFavEnabledStatus" : "deckBtnFavRemovedStatus"], label));
        });

    internal async void BtnDeckBtnDuplicate_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Duplicate Button", async () =>
        {
            if (_settingsView is not { } sv) return;
            int idx = sv.LstDeckEditorButtons?.SelectedIndex ?? -1;
            string cloneLabel = "";
            bool duplicated = false;
            int selectedTabIdx = sv.LstDeckEditorTabs?.SelectedIndex ?? -1;
            lock (ConfigService.StateSyncRoot)
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tabs = GetEditableDeckTabs();
                var tab = selectedTabIdx >= 0 && selectedTabIdx < tabs.Count ? tabs[selectedTabIdx] : null;
                if (tab is null || tab.Buttons is null || idx < 0 || idx >= tab.Buttons.Count) return;

                var src = tab.Buttons[idx];
                var clone = new CustomDeckButtonItem
                {
                    Id = Guid.NewGuid().ToString("N")[..8],
                    Label = src.Label,
                    Icon = src.Icon,
                    ActionId = src.ActionId,
                    AccentHex = src.AccentHex,
                    IsVisible = src.IsVisible,
                    IsFavorite = src.IsFavorite,
                    RequireConfirmation = src.RequireConfirmation,
                    SizeScale = src.SizeScale,
                    Order = idx + 1
                };
                tab.Buttons.Insert(idx + 1, clone);
                cloneLabel = clone.Label;
                duplicated = true;
            }
            if (!duplicated) return;
            RefreshDeckEditorTabsList(selectButtonIndex: idx + 1);
            await CommitDeckEditorChangesAsync(string.Format(Localization.SettingsTranslations.ForLanguage(_uiLanguage)["deckBtnDuplicatedStatus"], cloneLabel));
        });

    internal void BtnDeckBtnOpenEditor_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (sv.ExpDeckBtnEditor is not null)
            sv.ExpDeckBtnEditor.IsExpanded = true;
    }

    internal async void BtnDeckBtnMoveToTab_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Move Button To Tab", async () =>
        {
            if (_settingsView is not { } sv) return;
            int idx = sv.LstDeckEditorButtons?.SelectedIndex ?? -1;
            string? targetId = sv.CmbDeckBtnMoveTarget?.SelectedValue as string;
            if (idx < 0 || string.IsNullOrWhiteSpace(targetId))
                return;

            string movedLabel = "";
            string targetName = "";
            bool moved = false;
            int selectedTabIdx = sv.LstDeckEditorTabs?.SelectedIndex ?? -1;
            lock (ConfigService.StateSyncRoot)
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tabs = GetEditableDeckTabs();
                var sourceTab = selectedTabIdx >= 0 && selectedTabIdx < tabs.Count ? tabs[selectedTabIdx] : null;
                if (sourceTab is null || sourceTab.Buttons is null || idx >= sourceTab.Buttons.Count)
                    return;
                var targetTab = tabs.FirstOrDefault(t => string.Equals(t.Id, targetId, StringComparison.OrdinalIgnoreCase));
                if (targetTab is null || ReferenceEquals(targetTab, sourceTab))
                    return;

                targetTab.Buttons ??= new List<CustomDeckButtonItem>();
                var item = sourceTab.Buttons[idx];
                sourceTab.Buttons.RemoveAt(idx);
                item.Order = targetTab.Buttons.Count;
                targetTab.Buttons.Add(item);
                movedLabel = item.Label;
                targetName = targetTab.Name;
                moved = true;
            }
            if (!moved) return;

            RefreshDeckEditorTabsList(selectButtonIndex: Math.Max(0, idx - 1));
            await CommitDeckEditorChangesAsync(string.Format(Localization.SettingsTranslations.ForLanguage(_uiLanguage)["deckBtnMovedStatus"], movedLabel, targetName));
        });

    internal async void BtnDeckBtnDelete_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Remove Button", async () =>
        {
            if (_settingsView is not { } sv) return;
            int idx = sv.LstDeckEditorButtons?.SelectedIndex ?? -1;
            string label = "";
            bool removed = false;
            int selectedTabIdx = sv.LstDeckEditorTabs?.SelectedIndex ?? -1;
            lock (ConfigService.StateSyncRoot)
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tabs = GetEditableDeckTabs();
                var tab = selectedTabIdx >= 0 && selectedTabIdx < tabs.Count ? tabs[selectedTabIdx] : null;
                if (tab is null || tab.Buttons is null || idx < 0 || idx >= tab.Buttons.Count) return;
                label = tab.Buttons[idx].Label;
                tab.Buttons.RemoveAt(idx);
                removed = true;
            }
            if (!removed) return;
            RefreshDeckEditorTabsList(selectButtonIndex: Math.Max(0, idx - 1));
            await CommitDeckEditorChangesAsync(string.Format(Localization.SettingsTranslations.ForLanguage(_uiLanguage)["deckBtnRemovedStatus"], label));
        });

    internal async void BtnDeckResetDefaults_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Reset Defaults", async () =>
        {
            lock (ConfigService.StateSyncRoot)
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                _configService.Current.DeckTabs = DeckLayoutService.CreateDefaultTabs(_bindingsService, _uiLanguage);
                _configService.Current.UseCustomDeckLayout = false;
            }
            _lastDesktopDeckRefreshKey = null;
            TrySaveConfig("Deck Reset Defaults");
            RefreshDeckEditorTabsList(selectIndex: 0);
            SetStatusBarMessage($"✓ {Localization.SettingsTranslations.ForLanguage(_uiLanguage)["deckResetStatus"]}");
            if (NavControls.IsChecked == true)
                BuildBindingCategoryNavigation();
            await _webServer.BroadcastStateAsync();
        });

    internal async void BtnDeckExportJson_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Export JSON", async () =>
        {
            if (_deckExportImportBusy) return;
            _deckExportImportBusy = true;
            try
            {
                var t = Localization.SettingsTranslations.ForLanguage(_uiLanguage);
                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    Title = t["deckExportDialogTitle"],
                    Filter = "JSON files (*.json)|*.json",
                    FileName = "hudnopy-deck-profile.json"
                };
                if (dlg.ShowDialog(this) != true) return;
                if (JournalEventHelpers.HasReparsePointInPath(dlg.FileName))
                {
                    SetStatusBarMessage($"⚠ {Localization.SettingsTranslations.ForLanguage(_uiLanguage)["statusSymlinkDestBlocked"]}");
                    return;
                }
                var snapshot = DeckLayoutService.SnapshotDeckTabs(_configService.Current);
                if (snapshot.Count == 0)
                    snapshot = DeckLayoutService.CreateDefaultTabs(_bindingsService, _uiLanguage);
                string json = DeckLayoutService.ExportTabsJson(snapshot);
                await Task.Run(() => JournalEventHelpers.AtomicWriteUtf8File(dlg.FileName, json), _windowLifetimeCts.Token);
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                    SetStatusBarMessage($"✓ {string.Format(t["deckExportedStatus"], Path.GetFileName(dlg.FileName))}");
            }
            finally
            {
                _deckExportImportBusy = false;
            }
        });

    internal async void BtnDeckImportJson_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Import JSON", async () =>
        {
            if (_deckExportImportBusy) return;
            _deckExportImportBusy = true;
            try
            {
                var t = Localization.SettingsTranslations.ForLanguage(_uiLanguage);
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = t["deckImportDialogTitle"],
                    Filter = "JSON files (*.json)|*.json"
                };
                if (dlg.ShowDialog(this) != true) return;
                if (JournalEventHelpers.HasReparsePointInPath(dlg.FileName))
                {
                    SetStatusBarMessage($"⚠ {Localization.SettingsTranslations.ForLanguage(_uiLanguage)["statusSymlinkSourceBlocked"]}");
                    return;
                }
                var fileInfo = new FileInfo(dlg.FileName);
                if (fileInfo.Length > 2 * 1024 * 1024)
                {
                    SetStatusBarMessage($"⚠ {t["deckImportTooLargeError"]}");
                    return;
                }
                string json = await File.ReadAllTextAsync(dlg.FileName, _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                if (!DeckLayoutService.TryImportTabsJson(json, out var imported, out string error))
                {
                    SetStatusBarMessage($"⚠ {error}");
                    return;
                }
                lock (ConfigService.StateSyncRoot)
                lock (DeckLayoutService.DeckTabsSyncRoot)
                {
                    _configService.Current.DeckTabs = imported;
                }
                RefreshDeckEditorTabsList(selectIndex: 0);
                await CommitDeckEditorChangesAsync(string.Format(t["deckImportedStatus"], imported.Count, Path.GetFileName(dlg.FileName)));
            }
            finally
            {
                _deckExportImportBusy = false;
            }
        });

    private void BtnToggleBindsTrainer_Click(object sender, RoutedEventArgs e)
    {
        if (ControlsDeckTabs is null)
            return;
        bool open = ControlsDeckTabs.SelectedIndex != 1;
        ControlsDeckTabs.SelectedIndex = open ? 1 : 0;
        if (open)
            RefreshDesktopBindsTrainer();
    }

    private void ControlsDeckTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, ControlsDeckTabs))
            return;
        if (ControlsDeckTabs?.SelectedIndex == 1)
            RefreshDesktopBindsTrainer();
    }

    private void BindsTrainerFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ControlsDeckTabs?.SelectedIndex == 1)
            RefreshDesktopBindsTrainer();
    }

    private void RefreshDesktopBindsTrainer()
    {
        if (GridBindsTrainer is null || _bindingsService is null)
            return;
        string ctx = (CmbBindsTrainerContext?.SelectedValue as string) ?? ControlsTrainerService.ContextAll;
        string dev = (CmbBindsTrainerDevice?.SelectedValue as string) ?? ControlsTrainerService.DeviceAll;
        string q = TxtSearchBinds?.Text?.Trim() ?? "";
        var snap = ControlsTrainerService.Build(_bindingsService, ctx, dev, q, _uiLanguage);
        GridBindsTrainer.ItemsSource = snap.Entries;
        if (TxtBindsTrainerCount is not null)
        {
            var deck = Localization.DeckTranslations.ForLanguage(_uiLanguage);
            TxtBindsTrainerCount.Text = snap.ReturnedCount == 0
                ? deck["bindsTrainerEmpty"]
                : $"{snap.PresetName} · {snap.ReturnedCount}/{snap.TotalCount}";
        }
        UpdateDeckTabBadge(BadgeControlsTrainer, TxtBadgeControlsTrainer, snap.ReturnedCount);
    }
}


