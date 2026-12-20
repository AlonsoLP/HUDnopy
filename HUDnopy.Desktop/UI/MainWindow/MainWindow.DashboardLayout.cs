// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/MainWindow/MainWindow.DashboardLayout.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Desktop Dashboard visual panel layout editor supporting
//              drag-and-drop, arrow reordering, half/full-width toggle,
//              panel show/hide tray, and persistent presets in AppConfig.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HUDnopy.Localization;
using HUDnopy.Services;

namespace HUDnopy;

/// <summary>
/// Desktop WPF Dashboard visual panel layout editor.
/// </summary>
public partial class MainWindow
{
    private static readonly string[] DefaultDesktopDashboardOrder =
    [
        "commander", "location", "vitals", "session", "plugins", "alerts", "route", "activity"
    ];

    private static readonly string[] DefaultDesktopWideCards =
    [
        "vitals", "session", "plugins", "activity"
    ];

    private sealed record DesktopPresetSpec(string[] Order, string[] Hidden, string[] Wide, string LabelKey);

    private static readonly IReadOnlyDictionary<string, DesktopPresetSpec> DesktopDashboardPresets =
        new Dictionary<string, DesktopPresetSpec>(StringComparer.OrdinalIgnoreCase)
        {
            ["flight"] = new(
                ["vitals", "alerts", "route", "location", "commander", "plugins", "session", "activity"],
                ["session", "activity"],
                ["vitals", "alerts", "route", "plugins"],
                "webLayoutPresetFlight"),
            ["exobio"] = new(
                ["location", "route", "vitals", "commander", "activity", "alerts", "plugins", "session"],
                ["session"],
                ["vitals", "route", "activity", "plugins"],
                "webLayoutPresetExobio"),
            ["combat"] = new(
                ["vitals", "alerts", "commander", "location", "activity", "plugins", "route", "session"],
                ["route", "session"],
                ["vitals", "alerts", "activity", "plugins"],
                "webLayoutPresetCombat")
        };

    private const string DashDragDataFormat = "HUDnopy.DashboardCardId";

    private bool _isDesktopLayoutEditMode;
    private bool _hasActivePluginWidgets;
    private bool? _lastDashTwoColumnMode;
    private System.Windows.Point _dashDragStartPoint;
    private string? _dashDragCardId;
    private readonly Dictionary<string, Border> _dashCardsById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (Border Toolbar, Button DragBtn, Button PrevBtn, Button NextBtn, Button ResizeBtn, Button HideBtn)> _dashCardToolbars = new(StringComparer.Ordinal);

    private void InitializeDesktopDashboardLayout()
    {
        if (DashboardCardsGrid is null)
            return;

        _dashCardsById.Clear();
        _dashCardToolbars.Clear();

        (string Id, Border? Card)[] pairs =
        [
            ("commander", DashCardCommander),
            ("location", DashCardLocation),
            ("vitals", DashCardVitals),
            ("session", SessionStatsCard),
            ("plugins", PluginWidgetsCard),
            ("alerts", DashCardAlerts),
            ("route", DashCardRoute),
            ("activity", DashCardActivity)
        ];

        foreach (var (id, card) in pairs)
        {
            if (card is null)
                continue;
            _dashCardsById[id] = card;
            card.AllowDrop = true;
            card.DragOver -= DashCard_DragOver;
            card.DragOver += DashCard_DragOver;
            card.Drop -= DashCard_Drop;
            card.Drop += DashCard_Drop;
            EnsureDesktopCardToolbar(id, card);
        }

        RefreshDesktopDashboardLayoutLocalization();
        ApplyDesktopDashboardLayout();
    }

    private void EnsureDesktopCardToolbar(string cardId, Border card)
    {
        if (_dashCardToolbars.ContainsKey(cardId) || card.Child is not StackPanel hostStack)
            return;

        var barPanel = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        Button MakeBtn(string text, RoutedEventHandler? onClick = null)
        {
            var b = new Button
            {
                Content = text,
                Style = (Style)FindResource("HudButtonStyle"),
                MinWidth = 38,
                MinHeight = 38,
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(4, 0, 0, 0),
                Cursor = Cursors.Hand
            };
            if (onClick is not null)
                b.Click += onClick;
            return b;
        }

        var dragBtn = MakeBtn("⋮⋮");
        dragBtn.Cursor = Cursors.SizeAll;
        dragBtn.Tag = cardId;
        dragBtn.PreviewMouseLeftButtonDown += DashDragHandle_PreviewMouseLeftButtonDown;
        dragBtn.PreviewMouseLeftButtonUp += (_, _) => _dashDragCardId = null;
        dragBtn.LostMouseCapture += (_, _) => _dashDragCardId = null;
        dragBtn.PreviewMouseMove += DashDragHandle_PreviewMouseMove;

        var prevBtn = MakeBtn("◀", (_, e) => { e.Handled = true; MoveDesktopDashboardCard(cardId, -1); });
        var nextBtn = MakeBtn("▶", (_, e) => { e.Handled = true; MoveDesktopDashboardCard(cardId, 1); });
        var resizeBtn = MakeBtn("⤢", (_, e) => { e.Handled = true; ToggleDesktopDashboardCardWide(cardId); });
        var hideBtn = MakeBtn("✕", (_, e) => { e.Handled = true; SetDesktopDashboardCardVisible(cardId, false); });

        barPanel.Children.Add(dragBtn);
        barPanel.Children.Add(prevBtn);
        barPanel.Children.Add(nextBtn);
        barPanel.Children.Add(resizeBtn);
        barPanel.Children.Add(hideBtn);

        var toolbar = new Border
        {
            Visibility = Visibility.Collapsed,
            Padding = new Thickness(0, 0, 0, 6),
            Margin = new Thickness(0, 0, 0, 8),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = barPanel
        };
        toolbar.SetResourceReference(BorderBrushProperty, "HudBorderBrush");
        hostStack.Children.Insert(0, toolbar);
        _dashCardToolbars[cardId] = (toolbar, dragBtn, prevBtn, nextBtn, resizeBtn, hideBtn);
    }

    private string GetLocalizedDashboardCardTitle(string cardId)
    {
        var dash = DashboardTranslations.ForLanguage(_uiLanguage);
        var fl = FlightTranslations.ForLanguage(_uiLanguage);
        return cardId switch
        {
            "commander" => dash["commanderAndShip"],
            "location" => dash["currentLocation"],
            "vitals" => fl["webLayoutCardVitals"],
            "session" => dash["sessionStatsTitle"],
            "plugins" => dash["pluginWidgetsTitle"],
            "alerts" => dash["visualAlerts"],
            "route" => dash["nextRoute"],
            "activity" => dash["recentActivity"],
            _ => cardId
        };
    }

    private void RefreshDesktopDashboardLayoutLocalization()
    {
        var fl = FlightTranslations.ForLanguage(_uiLanguage);
        if (BtnDesktopLayoutEditor is not null)
        {
            BtnDesktopLayoutEditor.ToolTip = fl["webLayoutEditorTip"];
            System.Windows.Automation.AutomationProperties.SetName(BtnDesktopLayoutEditor, fl["webLayoutTitle"]);
        }
        if (TxtDesktopLayoutTitle is not null)
            TxtDesktopLayoutTitle.Text = fl["webLayoutTitle"];
        if (BtnDashPresetDefault is not null)
            BtnDashPresetDefault.Content = fl["webLayoutPresetDefault"];
        if (BtnDashPresetFlight is not null)
            BtnDashPresetFlight.Content = fl["webLayoutPresetFlight"];
        if (BtnDashPresetExobio is not null)
            BtnDashPresetExobio.Content = fl["webLayoutPresetExobio"];
        if (BtnDashPresetCombat is not null)
            BtnDashPresetCombat.Content = fl["webLayoutPresetCombat"];
        if (BtnDashLayoutReset is not null)
            BtnDashLayoutReset.Content = fl["webLayoutResetBtn"];
        if (BtnDashLayoutDone is not null)
            BtnDashLayoutDone.Content = fl["webLayoutDoneBtn"];

        foreach (var entry in _dashCardToolbars.Values)
        {
            entry.DragBtn.ToolTip = fl["webLayoutDragTip"];
            entry.PrevBtn.ToolTip = fl["webLayoutMovePrevTip"];
            entry.NextBtn.ToolTip = fl["webLayoutMoveNextTip"];
            entry.ResizeBtn.ToolTip = fl["webLayoutResizeTip"];
            entry.HideBtn.ToolTip = fl["webLayoutHideTip"];
        }

        RebuildDesktopHiddenTray();
    }

    private List<string> GetNormalizedDesktopOrder()
    {
        List<string> configured;
        lock (ConfigService.StateSyncRoot)
            configured = _configService.Current.DashboardCardOrder?.ToList() ?? [];
        var list = new List<string>(DefaultDesktopDashboardOrder.Length);
        foreach (string id in configured)
        {
            if (_dashCardsById.ContainsKey(id) && !list.Contains(id, StringComparer.Ordinal))
                list.Add(id);
        }
        foreach (string id in DefaultDesktopDashboardOrder)
        {
            if (_dashCardsById.ContainsKey(id) && !list.Contains(id, StringComparer.Ordinal))
                list.Add(id);
        }
        return list;
    }

    private HashSet<string> GetConfiguredWideCardsSet()
    {
        List<string>? wideCfg;
        lock (ConfigService.StateSyncRoot)
            wideCfg = _configService.Current.DashboardWideCards?.ToList();
        return wideCfg is not null
            ? wideCfg.ToHashSet(StringComparer.Ordinal)
            : DefaultDesktopWideCards.ToHashSet(StringComparer.Ordinal);
    }

    private List<string> GetVisibleDesktopCardOrder()
    {
        HashSet<string> hidden;
        lock (ConfigService.StateSyncRoot)
            hidden = (_configService.Current.DashboardHiddenCards ?? []).ToHashSet(StringComparer.Ordinal);
        return GetNormalizedDesktopOrder()
            .Where(id => !hidden.Contains(id) && (id != "plugins" || _hasActivePluginWidgets))
            .ToList();
    }

    private void ApplyDesktopDashboardLayout()
    {
        if (DashboardCardsGrid is null || _dashCardsById.Count == 0)
            return;

        if (DesktopLayoutEditorBar is not null)
            DesktopLayoutEditorBar.Visibility = _isDesktopLayoutEditMode ? Visibility.Visible : Visibility.Collapsed;

        if (BtnDesktopLayoutEditor is not null)
        {
            BtnDesktopLayoutEditor.SetResourceReference(BorderBrushProperty, _isDesktopLayoutEditMode ? "HudAccentBrush" : "HudBorderBrush");
            BtnDesktopLayoutEditor.SetResourceReference(ForegroundProperty, _isDesktopLayoutEditMode ? "HudAccentBrush" : "HudTextBrush");
        }

        foreach (var tb in _dashCardToolbars.Values)
            tb.Toolbar.Visibility = _isDesktopLayoutEditMode ? Visibility.Visible : Visibility.Collapsed;

        bool twoCols = DashboardCardsGrid.ActualWidth <= 0 || DashboardCardsGrid.ActualWidth >= 680;
        _lastDashTwoColumnMode = twoCols;

        DashboardCardsGrid.ColumnDefinitions.Clear();
        DashboardCardsGrid.RowDefinitions.Clear();
        if (twoCols)
        {
            DashboardCardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            DashboardCardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            DashboardCardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        else
        {
            DashboardCardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        var order = GetNormalizedDesktopOrder();
        HashSet<string> hidden;
        lock (HUDnopy.Services.ConfigService.StateSyncRoot)
            hidden = (_configService.Current.DashboardHiddenCards ?? []).ToHashSet(StringComparer.Ordinal);
        var wide = GetConfiguredWideCardsSet();

        int row = 0;
        int colSlot = 0;

        foreach (string id in order)
        {
            if (!_dashCardsById.TryGetValue(id, out var card))
                continue;

            bool isVisible = !hidden.Contains(id) && (id != "plugins" || _hasActivePluginWidgets);
            card.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
            if (!isVisible)
                continue;

            bool isWide = twoCols && wide.Contains(id);
            if (isWide)
            {
                if (colSlot != 0)
                {
                    row++;
                    colSlot = 0;
                }
                while (DashboardCardsGrid.RowDefinitions.Count <= row)
                    DashboardCardsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                Grid.SetRow(card, row);
                Grid.SetColumn(card, 0);
                Grid.SetColumnSpan(card, twoCols ? 3 : 1);
                row++;
                colSlot = 0;
            }
            else
            {
                while (DashboardCardsGrid.RowDefinitions.Count <= row)
                    DashboardCardsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                Grid.SetRow(card, row);
                Grid.SetColumn(card, twoCols && colSlot == 1 ? 2 : 0);
                Grid.SetColumnSpan(card, 1);

                if (!twoCols || colSlot == 1)
                {
                    row++;
                    colSlot = 0;
                }
                else
                {
                    colSlot = 1;
                }
            }
        }

        HighlightDesktopPresetButtons();
        RebuildDesktopHiddenTray();
    }

    private void HighlightDesktopPresetButtons()
    {
        string active;
        lock (ConfigService.StateSyncRoot)
            active = (_configService.Current.DashboardLayoutPreset ?? "default").ToLowerInvariant();
        Button?[] btns = [BtnDashPresetDefault, BtnDashPresetFlight, BtnDashPresetExobio, BtnDashPresetCombat];
        foreach (var btn in btns)
        {
            if (btn is null)
                continue;
            bool isMatch = string.Equals(btn.Tag as string, active, StringComparison.OrdinalIgnoreCase);
            btn.SetResourceReference(BorderBrushProperty, isMatch ? "HudAccentBrush" : "HudBorderBrush");
            btn.SetResourceReference(BackgroundProperty, isMatch ? "HudAccentDimBrush" : "HudPanelAltBrush");
            btn.SetResourceReference(ForegroundProperty, isMatch ? "HudAccentBrush" : "HudTextBrush");
        }
    }

    private void RebuildDesktopHiddenTray()
    {
        if (DesktopLayoutHiddenTray is null)
            return;
        DesktopLayoutHiddenTray.Children.Clear();

        List<string> hidden;
        lock (ConfigService.StateSyncRoot)
            hidden = _configService.Current.DashboardHiddenCards?.ToList() ?? [];
        var restorableIds = DefaultDesktopDashboardOrder
            .Where(id => hidden.Contains(id, StringComparer.Ordinal) &&
                         _dashCardsById.ContainsKey(id) &&
                         (id != "plugins" || _hasActivePluginWidgets))
            .ToList();
        if (restorableIds.Count == 0)
        {
            DesktopLayoutHiddenTray.Visibility = Visibility.Collapsed;
            return;
        }

        var fl = FlightTranslations.ForLanguage(_uiLanguage);
        DesktopLayoutHiddenTray.Visibility = Visibility.Visible;
        var label = new TextBlock
        {
            Text = fl["webLayoutHiddenLabel"],
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 4),
            FontSize = 11.5
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "HudMutedBrush");
        DesktopLayoutHiddenTray.Children.Add(label);

        foreach (string id in restorableIds)
        {
            var chip = new Button
            {
                Content = $"+ {GetLocalizedDashboardCardTitle(id)}",
                Style = (Style)FindResource("HudButtonStyle"),
                MinHeight = 38,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 4)
            };
            chip.Click += (_, _) => SetDesktopDashboardCardVisible(id, true);
            DesktopLayoutHiddenTray.Children.Add(chip);
        }
    }

    private void SaveDesktopDashboardLayoutChanges()
    {
        TrySaveConfig("Dashboard Layout");
        ApplyDesktopDashboardLayout();
        _webServer?.RequestImmediateBroadcast();
    }

    private void MoveDesktopDashboardCard(string cardId, int delta)
    {
        var visible = GetVisibleDesktopCardOrder();
        int visIdx = visible.IndexOf(cardId);
        if (visIdx < 0)
            return;
        int targetVisIdx = Math.Clamp(visIdx + (delta < 0 ? -1 : 1), 0, visible.Count - 1);
        if (targetVisIdx == visIdx)
            return;

        string targetId = visible[targetVisIdx];
        ReorderDesktopCardRelativeTo(cardId, targetId, insertAfter: delta > 0);
    }

    private void ReorderDesktopCardRelativeTo(string sourceId, string targetId, bool insertAfter)
    {
        if (string.Equals(sourceId, targetId, StringComparison.Ordinal))
            return;

        var order = GetNormalizedDesktopOrder();
        if (!order.Remove(sourceId))
            return;
        int targetIdx = order.IndexOf(targetId);
        if (targetIdx < 0)
            return;

        order.Insert(insertAfter ? targetIdx + 1 : targetIdx, sourceId);
        lock (HUDnopy.Services.ConfigService.StateSyncRoot)
        {
            _configService.Current.DashboardCardOrder = order;
            _configService.Current.DashboardLayoutPreset = "custom";
        }
        SaveDesktopDashboardLayoutChanges();
    }

    private void ToggleDesktopDashboardCardWide(string cardId)
    {
        var wide = GetConfiguredWideCardsSet();
        if (!wide.Add(cardId))
            wide.Remove(cardId);
        lock (HUDnopy.Services.ConfigService.StateSyncRoot)
        {
            _configService.Current.DashboardWideCards = wide.ToList();
            _configService.Current.DashboardLayoutPreset = "custom";
        }
        SaveDesktopDashboardLayoutChanges();
    }

    private void SetDesktopDashboardCardVisible(string cardId, bool visible)
    {
        lock (HUDnopy.Services.ConfigService.StateSyncRoot)
        {
            var hidden = (_configService.Current.DashboardHiddenCards ?? []).ToHashSet(StringComparer.Ordinal);
            if (visible)
                hidden.Remove(cardId);
            else
                hidden.Add(cardId);
            _configService.Current.DashboardHiddenCards = hidden.ToList();
            _configService.Current.DashboardLayoutPreset = "custom";
        }
        SaveDesktopDashboardLayoutChanges();
    }

    private void ApplyDesktopDashboardPreset(string presetName)
    {
        string name = (presetName ?? "default").Trim().ToLowerInvariant();
        var fl = FlightTranslations.ForLanguage(_uiLanguage);

        if (name == "default" || !DesktopDashboardPresets.TryGetValue(name, out var spec))
        {
            lock (HUDnopy.Services.ConfigService.StateSyncRoot)
            {
                _configService.Current.DashboardLayoutPreset = "default";
                _configService.Current.DashboardCardOrder = [];
                _configService.Current.DashboardHiddenCards = [];
                _configService.Current.DashboardWideCards = null;
            }
            SaveDesktopDashboardLayoutChanges();
            SetStatusBarMessage($"⊞ {string.Format(CultureInfo.InvariantCulture, fl["webLayoutPresetAppliedToast"], fl["webLayoutPresetDefault"])}");
            return;
        }

        lock (HUDnopy.Services.ConfigService.StateSyncRoot)
        {
            _configService.Current.DashboardLayoutPreset = name;
            _configService.Current.DashboardCardOrder = [.. spec.Order];
            _configService.Current.DashboardHiddenCards = [.. spec.Hidden];
            _configService.Current.DashboardWideCards = [.. spec.Wide];
        }
        SaveDesktopDashboardLayoutChanges();
        SetStatusBarMessage($"⊞ {string.Format(CultureInfo.InvariantCulture, fl["webLayoutPresetAppliedToast"], fl[spec.LabelKey])}");
    }

    private void BtnDesktopLayoutEditor_Click(object sender, RoutedEventArgs e)
    {
        _isDesktopLayoutEditMode = !_isDesktopLayoutEditMode;
        if (_isDesktopLayoutEditMode && NavDashboard.IsChecked != true)
            SwitchView(0);
        ApplyDesktopDashboardLayout();
    }

    private void BtnDashPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string preset })
            ApplyDesktopDashboardPreset(preset);
    }

    private void BtnDashLayoutReset_Click(object sender, RoutedEventArgs e) =>
        ApplyDesktopDashboardPreset("default");

    private void BtnDashLayoutDone_Click(object sender, RoutedEventArgs e)
    {
        _isDesktopLayoutEditMode = false;
        ApplyDesktopDashboardLayout();
    }

    private void DashboardCardsGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool twoCols = DashboardCardsGrid.ActualWidth <= 0 || DashboardCardsGrid.ActualWidth >= 680;
        if (_lastDashTwoColumnMode != twoCols)
            ApplyDesktopDashboardLayout();
    }

    private void DashDragHandle_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_isDesktopLayoutEditMode || sender is not FrameworkElement { Tag: string id })
            return;
        _dashDragStartPoint = e.GetPosition(null);
        _dashDragCardId = id;
    }

    private void DashDragHandle_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDesktopLayoutEditMode ||
            e.LeftButton != MouseButtonState.Pressed ||
            string.IsNullOrEmpty(_dashDragCardId) ||
            sender is not DependencyObject source)
            return;

        Vector diff = _dashDragStartPoint - e.GetPosition(null);
        if (Math.Abs(diff.X) <= SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(diff.Y) <= SystemParameters.MinimumVerticalDragDistance)
            return;

        string dragId = _dashDragCardId;
        _dashDragCardId = null;
        try
        {
            DragDrop.DoDragDrop(source, new DataObject(DashDragDataFormat, dragId), DragDropEffects.Move);
        }
        catch (Exception ex)
        {
            HUDnopy.Services.AppDiagnosticsLogger.Warn("DashboardLayout", $"Drag-and-drop failed: {ex.Message}");
        }
    }

    private void DashCard_DragOver(object sender, DragEventArgs e)
    {
        if (!_isDesktopLayoutEditMode || !e.Data.GetDataPresent(DashDragDataFormat))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }
        e.Effects = DragDropEffects.Move;
        e.Handled = true;
    }

    private void DashCard_Drop(object sender, DragEventArgs e)
    {
        if (!_isDesktopLayoutEditMode ||
            !e.Data.GetDataPresent(DashDragDataFormat) ||
            sender is not FrameworkElement { Tag: string targetId } ||
            e.Data.GetData(DashDragDataFormat) is not string sourceId ||
            string.Equals(sourceId, targetId, StringComparison.Ordinal))
            return;

        var order = GetNormalizedDesktopOrder();
        int fromIdx = order.IndexOf(sourceId);
        int toIdx = order.IndexOf(targetId);
        if (fromIdx >= 0 && toIdx >= 0)
            ReorderDesktopCardRelativeTo(sourceId, targetId, insertAfter: fromIdx < toIdx);
        e.Handled = true;
    }
}
