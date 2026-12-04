// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        UI/MainWindow.DeckEditor.cs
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
using Forms = System.Windows.Forms;

namespace HUDnopy;

public partial class MainWindow
{
    private readonly Dictionary<string, DateTimeOffset> _deckConfirmPendingUtc = new(StringComparer.OrdinalIgnoreCase);
    private string _lastDesktopDeckLiveSig = "";
    private bool _suppressDeckEditorEvents;
    private double _editorSelectedSizeScale = 1.0;

    // =========================================================================
    // Live Desktop Control Deck Renderer (Favorites + Custom Tabs + Live State)
    // =========================================================================

    private void RenderResolvedDesktopDeck()
    {
        if (DeckButtonsWrapPanel is null || _configService is null || _bindingsService is null || _fileWatcher is null)
            return;

        string query = TxtSearchBinds?.Text?.Trim() ?? "";
        bool hideUnassigned = _configService.Current.HideUnassignedBindings;
        var tabs = DeckLayoutService.BuildResolvedTabs(
            _configService.Current, _bindingsService, _fileWatcher.State, _uiLanguage, hideUnassigned, query);

        ResolvedDeckTab? activeTab = !string.IsNullOrEmpty(_selectedBindingCategory)
            ? tabs.FirstOrDefault(t => string.Equals(t.Id, _selectedBindingCategory, StringComparison.OrdinalIgnoreCase))
            : null;
        activeTab ??= tabs.FirstOrDefault();

        DeckButtonsWrapPanel.Children.Clear();
        _deckConfirmPendingUtc.Clear();
        if (activeTab is null)
            return;

        if (ViewControls?.Visibility == Visibility.Visible && TxtActiveSectionTitle is not null)
        {
            TxtActiveSectionTitle.Text = activeTab.Name.ToUpper(UiCulture);
        }

        _lastDesktopDeckLiveSig = BuildDeckLiveSignature(activeTab);
        var deckText = Localization.DeckTranslations.ForLanguage(_uiLanguage);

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
                    Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(250, 204, 21))
                });
            }
            if (item.RequireConfirmation)
            {
                topBadges.Children.Add(new TextBlock
                {
                    Text = " ⚠",
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Top,
                    Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(248, 113, 113))
                });
            }
            stack.Children.Add(topBadges);

            var lbl = new TextBlock
            {
                Text = item.Label,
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
                Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(7, 9, 12)),
                BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(51, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 2, 6, 2),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Child = bindText
            };
            stack.Children.Add(bindBadge);

            var btn = new System.Windows.Controls.Button
            {
                Width = btnWidth,
                MinHeight = btnHeight,
                Margin = new Thickness(5),
                Padding = new Thickness(8, 6, 8, 6),
                Content = stack,
                ToolTip = item.RequireConfirmation
                    ? $"{item.Label} ({item.ActionId}) — Double-tap to confirm"
                    : $"{item.Label} ({item.ActionId})"
            };
            btn.SetResourceReference(StyleProperty, "HudButtonStyle");

            System.Windows.Media.Brush? customBorderBrush = null;
            if (item.IsActive)
            {
                btn.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(55, 34, 197, 94));
                customBorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(34, 197, 94));
                btn.BorderBrush = customBorderBrush;
                btn.BorderThickness = new Thickness(2);
            }
            else if (!string.IsNullOrWhiteSpace(item.AccentHex))
            {
                try
                {
                    customBorderBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(item.AccentHex));
                    btn.BorderBrush = customBorderBrush;
                    btn.BorderThickness = new Thickness(1.8);
                }
                catch { }
            }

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
                        _deckConfirmPendingUtc[captured.Id] = now.AddSeconds(2.5);
                        capturedLbl.Text = confirmTapAgainText;
                        capturedBtn.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(239, 68, 68));
                        SetStatusBarMessage(string.Format(confirmPromptFormat, captured.Label));
                        _ = Task.Delay(2600).ContinueWith(_ => Dispatcher.BeginInvoke(() =>
                        {
                            if (_deckConfirmPendingUtc.TryGetValue(captured.Id, out var exp) && DateTimeOffset.UtcNow > exp)
                            {
                                _deckConfirmPendingUtc.Remove(captured.Id);
                                capturedLbl.Text = captured.Label;
                                if (capturedCustomBorder is not null)
                                    capturedBtn.BorderBrush = capturedCustomBorder;
                                else
                                    capturedBtn.ClearValue(BorderBrushProperty);
                            }
                        }));
                        return;
                    }
                    _deckConfirmPendingUtc.Remove(captured.Id);
                    capturedLbl.Text = captured.Label;
                    if (capturedCustomBorder is not null)
                        capturedBtn.BorderBrush = capturedCustomBorder;
                    else
                        capturedBtn.ClearValue(BorderBrushProperty);
                }

                AudioPlaybackHelper.PlayDeckClickSfx(_configService.Current);
                var radioRes = await _cockpitRadio.TryHandleDeckActionAsync(captured.ActionId);
                if (radioRes.Handled)
                {
                    SetStatusBarMessage(radioRes.Success ? $"✓ {radioRes.Message}" : $"⚠ {radioRes.Message}");
                    await _webServer.BroadcastStateAsync();
                    return;
                }

                var (ok, msg) = await _inputSimulator.ExecuteActionAsync(captured.ActionId);
                SetStatusBarMessage(ok ? $"✓ {msg}" : $"⚠ {msg}");
            });

            DeckButtonsWrapPanel.Children.Add(btn);
        }

        ApplyDesktopFontScale(_desktopFontScale, DeckButtonsWrapPanel);
    }

    private void RefreshDesktopDeckLiveStatesIfVisible(ShipState s)
    {
        if (ViewControls?.Visibility != Visibility.Visible || DeckButtonsWrapPanel is null)
            return;

        if (_configService.Current.AutoContextDeck)
        {
            var allTabs = DeckLayoutService.BuildResolvedTabs(
                _configService.Current, _bindingsService, s, _uiLanguage, _configService.Current.HideUnassignedBindings);
            string? autoTabId = DeckLayoutService.ResolveAutoContextTabId(allTabs, s);
            if (!string.IsNullOrEmpty(autoTabId) &&
                !string.Equals(autoTabId, _selectedBindingCategory, StringComparison.OrdinalIgnoreCase))
            {
                _selectedBindingCategory = autoTabId;
                BuildBindingCategoryNavigation();
                return;
            }
        }

        string query = TxtSearchBinds?.Text?.Trim() ?? "";
        var tabs = DeckLayoutService.BuildResolvedTabs(
            _configService.Current, _bindingsService, s, _uiLanguage, _configService.Current.HideUnassignedBindings, query);
        var activeTab = tabs.FirstOrDefault(t => string.Equals(t.Id, _selectedBindingCategory, StringComparison.OrdinalIgnoreCase))
                        ?? tabs.FirstOrDefault();
        if (activeTab is null)
            return;

        string sig = BuildDeckLiveSignature(activeTab);
        if (!string.Equals(sig, _lastDesktopDeckLiveSig, StringComparison.Ordinal))
            RenderResolvedDesktopDeck();
    }

    private static string BuildDeckLiveSignature(ResolvedDeckTab tab) =>
        $"{tab.Id}|{string.Join(",", tab.Buttons.Select(static b => $"{b.Id}:{(b.IsActive ? 1 : 0)}:{b.SizeScale}"))}";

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
                sv.CmbDeckBtnAction.SelectedItem = match;
            else if (!string.IsNullOrEmpty(selectActionId))
                sv.CmbDeckBtnAction.SelectedItem = macroItem;
            else if (sv.CmbDeckBtnAction.Items.Count > 1)
                sv.CmbDeckBtnAction.SelectedIndex = 1;
            else if (sv.CmbDeckBtnAction.Items.Count > 0)
                sv.CmbDeckBtnAction.SelectedIndex = 0;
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

    private void RefreshDeckEditorTabsList(int selectIndex = -1)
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
        RefreshDeckEditorButtonsList();
        RefreshDeckEditorAccordionSummaries();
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
        RefreshDeckEditorAccordionSummaries();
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
        _configService.Save();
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
        RefreshDeckEditorAccordionSummaries();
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
            var view = Localization.DeckTranslations.Present(gb, _uiLanguage);
            if (sv.TxtDeckBtnLabel is not null) sv.TxtDeckBtnLabel.Text = view.DisplayName;
            if (sv.TxtDeckBtnIcon is not null) sv.TxtDeckBtnIcon.Text = string.IsNullOrWhiteSpace(gb.IconGlyph) ? "⚡" : gb.IconGlyph;
            if (sv.TxtDeckBtnMacroSeq is not null) sv.TxtDeckBtnMacroSeq.Text = "";
            UpdateDeckButtonPreview();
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
        PopulateDeckActionCombo(searchQuery: q);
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
            try
            {
                sv.DeckButtonPreviewBorder.BorderBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
                return;
            }
            catch { }
        }
        sv.DeckButtonPreviewBorder.SetResourceReference(Border.BorderBrushProperty, "HudAccentBrush");
    }

    internal async void BtnDeckTabAdd_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Add Tab", async () =>
        {
            int newIndex;
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tabs = GetEditableDeckTabs();
                tabs.Add(new DeckTabDefinition
                {
                    Id = $"tab_{Guid.NewGuid():N}"[..12],
                    Name = $"Custom {tabs.Count + 1}",
                    Icon = "🎛",
                    AutoContext = "",
                    Order = tabs.Count,
                    IsVisible = true
                });
                newIndex = tabs.Count - 1;
            }
            RefreshDeckEditorTabsList(newIndex);
            await CommitDeckEditorChangesAsync("New deck tab added.");
        });

    internal async void BtnDeckTabSave_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Save Tab", async () =>
        {
            if (_settingsView is not { } sv) return;
            string tabName;
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tab = GetSelectedEditorTab();
                if (tab is null) return;
                if (!string.IsNullOrWhiteSpace(sv.TxtDeckTabName?.Text))
                    tab.Name = sv.TxtDeckTabName.Text.Trim();
                if (!string.IsNullOrWhiteSpace(sv.TxtDeckTabIcon?.Text))
                    tab.Icon = sv.TxtDeckTabIcon.Text.Trim();
                tab.AutoContext = sv.CmbDeckTabAutoContext?.SelectedValue as string ?? "";
                tabName = tab.Name;
            }
            RefreshDeckEditorTabsList();
            await CommitDeckEditorChangesAsync($"Tab '{tabName}' updated.");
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
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tabs = GetEditableDeckTabs();
                if (idx < 0 || target < 0 || target >= tabs.Count) return;
                var item = tabs[idx];
                tabs.RemoveAt(idx);
                tabs.Insert(target, item);
            }
            RefreshDeckEditorTabsList(target);
            await CommitDeckEditorChangesAsync("Tab order updated.");
        });

    internal async void BtnDeckTabToggleVis_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Toggle Tab Visibility", async () =>
        {
            string tabName;
            bool isVisible;
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tab = GetSelectedEditorTab();
                if (tab is null) return;
                tab.IsVisible = !tab.IsVisible;
                tabName = tab.Name;
                isVisible = tab.IsVisible;
            }
            RefreshDeckEditorTabsList();
            await CommitDeckEditorChangesAsync($"Tab '{tabName}' {(isVisible ? "shown" : "hidden")}.");
        });

    internal async void BtnDeckTabDelete_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Delete Tab", async () =>
        {
            if (_settingsView is not { } sv) return;
            int idx = sv.LstDeckEditorTabs?.SelectedIndex ?? -1;
            string removed;
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tabs = GetEditableDeckTabs();
                if (idx < 0 || idx >= tabs.Count) return;
                if (tabs.Count <= 1)
                {
                    SetStatusBarMessage("⚠ At least one Control Deck tab must remain.");
                    return;
                }
                removed = tabs[idx].Name;
                tabs.RemoveAt(idx);
            }
            RefreshDeckEditorTabsList(Math.Max(0, idx - 1));
            await CommitDeckEditorChangesAsync($"Tab '{removed}' removed.");
        });

    private CustomDeckButtonItem BuildEditorButtonItem(string? existingId = null)
    {
        var sv = EnsureSettingsViewLoaded();
        bool isMacroSelected = sv.CmbDeckBtnAction?.SelectedItem is ComboBoxItem { Tag: string tag } &&
                               string.Equals(tag, DeckCustomMacroTag, StringComparison.Ordinal);
        string macroSeq = isMacroSelected ? (sv.TxtDeckBtnMacroSeq?.Text?.Trim() ?? "") : "";
        string actionId = isMacroSelected
            ? macroSeq
            : (sv.CmbDeckBtnAction?.SelectedItem is ComboBoxItem { Tag: GameBinding gb } ? gb.ActionId : "");

        string label = sv.TxtDeckBtnLabel?.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(label))
            label = actionId;
        string icon = string.IsNullOrWhiteSpace(sv.TxtDeckBtnIcon?.Text) ? "⚡" : sv.TxtDeckBtnIcon.Text.Trim();
        string rawHex = sv.TxtDeckBtnAccentHex?.Text?.Trim() ?? "";
        string hex = string.IsNullOrWhiteSpace(rawHex)
            ? ""
            : (ConfigService.NormalizeHex6(rawHex) ?? "");

        double sizeScale = DeckLayoutService.ClampSizeScale(_editorSelectedSizeScale);

        return new CustomDeckButtonItem
        {
            Id = existingId ?? Guid.NewGuid().ToString("N")[..8],
            Label = label,
            Icon = icon,
            ActionId = actionId,
            AccentHex = hex,
            IsVisible = true,
            IsFavorite = sv.ChkDeckBtnFavorite?.IsChecked == true,
            RequireConfirmation = sv.ChkDeckBtnConfirm?.IsChecked == true,
            SizeScale = sizeScale
        };
    }

    internal async void BtnDeckBtnAdd_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Add Button", async () =>
        {
            var btn = BuildEditorButtonItem();
            if (string.IsNullOrWhiteSpace(btn.ActionId)) return;
            string tabName;
            int newBtnIdx;
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tab = GetSelectedEditorTab();
                if (tab is null) return;
                tab.Buttons ??= new List<CustomDeckButtonItem>();
                btn.Order = tab.Buttons.Count;
                tab.Buttons.Add(btn);
                tabName = tab.Name;
                newBtnIdx = tab.Buttons.Count - 1;
            }
            RefreshDeckEditorTabsList();
            RefreshDeckEditorButtonsList(newBtnIdx);
            await CommitDeckEditorChangesAsync($"Added '{btn.Label}' to '{tabName}'.");
        });

    internal async void BtnDeckBtnUpdate_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Update Button", async () =>
        {
            if (_settingsView is not { } sv) return;
            int idx = sv.LstDeckEditorButtons?.SelectedIndex ?? -1;
            CustomDeckButtonItem updated;
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tab = GetSelectedEditorTab();
                if (tab is null || tab.Buttons is null || idx < 0 || idx >= tab.Buttons.Count) return;

                var existing = tab.Buttons[idx];
                updated = BuildEditorButtonItem(existing.Id);
                if (string.IsNullOrWhiteSpace(updated.ActionId))
                    updated.ActionId = existing.ActionId;
                updated.Order = idx;
                tab.Buttons[idx] = updated;
            }
            RefreshDeckEditorTabsList();
            RefreshDeckEditorButtonsList(idx);
            await CommitDeckEditorChangesAsync($"Updated '{updated.Label}' ({updated.SizeScale:0.##}×).");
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
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tab = GetSelectedEditorTab();
                if (tab is null || tab.Buttons is null || idx < 0 || target < 0 || target >= tab.Buttons.Count) return;
                var item = tab.Buttons[idx];
                tab.Buttons.RemoveAt(idx);
                tab.Buttons.Insert(target, item);
            }
            RefreshDeckEditorButtonsList(target);
            await CommitDeckEditorChangesAsync("Button order updated.");
        });

    internal async void BtnDeckBtnToggleFav_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Toggle Favorite", async () =>
        {
            if (_settingsView is not { } sv) return;
            int idx = sv.LstDeckEditorButtons?.SelectedIndex ?? -1;
            bool isFav;
            string label;
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tab = GetSelectedEditorTab();
                if (tab is null || tab.Buttons is null || idx < 0 || idx >= tab.Buttons.Count) return;
                tab.Buttons[idx].IsFavorite = !tab.Buttons[idx].IsFavorite;
                isFav = tab.Buttons[idx].IsFavorite;
                label = tab.Buttons[idx].Label;
            }
            RefreshDeckEditorTabsList();
            RefreshDeckEditorButtonsList(idx);
            await CommitDeckEditorChangesAsync($"★ Favorite {(isFav ? "enabled" : "removed")} for '{label}'.");
        });

    internal async void BtnDeckBtnDuplicate_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Duplicate Button", async () =>
        {
            if (_settingsView is not { } sv) return;
            int idx = sv.LstDeckEditorButtons?.SelectedIndex ?? -1;
            string cloneLabel;
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tab = GetSelectedEditorTab();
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
            }
            RefreshDeckEditorTabsList();
            RefreshDeckEditorButtonsList(idx + 1);
            await CommitDeckEditorChangesAsync($"Duplicated '{cloneLabel}'.");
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

            string movedLabel;
            string targetName;
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var sourceTab = GetSelectedEditorTab();
                if (sourceTab is null || sourceTab.Buttons is null || idx >= sourceTab.Buttons.Count)
                    return;

                var tabs = GetEditableDeckTabs();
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
            }

            RefreshDeckEditorTabsList();
            RefreshDeckEditorButtonsList(Math.Max(0, idx - 1));
            await CommitDeckEditorChangesAsync($"Moved '{movedLabel}' to '{targetName}'.");
        });

    internal async void BtnDeckBtnDelete_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Remove Button", async () =>
        {
            if (_settingsView is not { } sv) return;
            int idx = sv.LstDeckEditorButtons?.SelectedIndex ?? -1;
            string label;
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                var tab = GetSelectedEditorTab();
                if (tab is null || tab.Buttons is null || idx < 0 || idx >= tab.Buttons.Count) return;
                label = tab.Buttons[idx].Label;
                tab.Buttons.RemoveAt(idx);
            }
            RefreshDeckEditorTabsList();
            RefreshDeckEditorButtonsList(Math.Max(0, idx - 1));
            await CommitDeckEditorChangesAsync($"Removed '{label}'.");
        });

    internal async void BtnDeckResetDefaults_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Reset Defaults", async () =>
        {
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                _configService.Current.DeckTabs = DeckLayoutService.CreateDefaultTabs(_bindingsService, _uiLanguage);
                _configService.Current.UseCustomDeckLayout = false;
            }
            _configService.Save();
            RefreshDeckEditorTabsList(selectIndex: 0);
            SetStatusBarMessage("✓ Control Deck restored to default layout.");
            if (NavControls.IsChecked == true)
                BuildBindingCategoryNavigation();
            await _webServer.BroadcastStateAsync();
        });

    internal async void BtnDeckExportJson_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Export JSON", async () =>
        {
            using var dlg = new Forms.SaveFileDialog
            {
                Title = "Export Control Deck Profile",
                Filter = "JSON files (*.json)|*.json",
                FileName = "hudnopy-deck-profile.json"
            };
            if (dlg.ShowDialog() != Forms.DialogResult.OK) return;
            var snapshot = DeckLayoutService.SnapshotDeckTabs(_configService.Current);
            if (snapshot.Count == 0)
                snapshot = DeckLayoutService.CreateDefaultTabs(_bindingsService, _uiLanguage);
            string json = DeckLayoutService.ExportTabsJson(snapshot);
            string tempPath = dlg.FileName + ".tmp";
            try
            {
                await File.WriteAllTextAsync(tempPath, json);
                File.Move(tempPath, dlg.FileName, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw;
            }
            SetStatusBarMessage($"✓ Deck profile exported to {Path.GetFileName(dlg.FileName)}.");
        });

    internal async void BtnDeckImportJson_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Deck Import JSON", async () =>
        {
            using var dlg = new Forms.OpenFileDialog
            {
                Title = "Import Control Deck Profile",
                Filter = "JSON files (*.json)|*.json"
            };
            if (dlg.ShowDialog() != Forms.DialogResult.OK) return;
            var fileInfo = new FileInfo(dlg.FileName);
            if (fileInfo.Length > 2 * 1024 * 1024)
            {
                SetStatusBarMessage("⚠ Deck profile file exceeds maximum 2 MB limit.");
                return;
            }
            string json = await File.ReadAllTextAsync(dlg.FileName);
            if (!DeckLayoutService.TryImportTabsJson(json, out var imported, out string error))
            {
                SetStatusBarMessage($"⚠ {error}");
                return;
            }
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                _configService.Current.DeckTabs = imported;
            }
            RefreshDeckEditorTabsList(selectIndex: 0);
            await CommitDeckEditorChangesAsync($"Imported {imported.Count} tabs from {Path.GetFileName(dlg.FileName)}.");
        });
}


