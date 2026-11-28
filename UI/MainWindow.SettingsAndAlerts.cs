// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        UI/MainWindow.SettingsAndAlerts.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Settings persistence, alert thresholds, sound libraries, themes, and Piper/SAPI TTS controls.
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
/// Settings persistence, alert thresholds, sound libraries, themes, and Piper/SAPI TTS controls.
/// </summary>
public partial class MainWindow
{
    private string _alertCategoryFilter = "all";
    private string _alertSearchText = string.Empty;
    private readonly HashSet<string> _collapsedAlertCategories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (System.Windows.Controls.ComboBox Profile, System.Windows.Controls.Button Preview)> _alertSoundRowControls = new(StringComparer.OrdinalIgnoreCase);

    private void ApplyAlertToolbarLocalization(IReadOnlyDictionary<string, string> text)
    {
        if (LblCargoFullThreshold is not null) LblCargoFullThreshold.Text = text["cargoFullThreshold"];
        if (LblFsdHealthThreshold is not null) LblFsdHealthThreshold.Text = text["fsdHealthThreshold"];
        if (LblHighGravityThreshold is not null) LblHighGravityThreshold.Text = text["highGravityThreshold"];
        if (LblAlertToastDuration is not null) LblAlertToastDuration.Text = text["toastDurationTitle"];
        if (ChkSuppressInfoAlertsInCombat is not null) ChkSuppressInfoAlertsInCombat.Content = text["suppressInfoCombat"];

        if (LblAlertPreset is not null) LblAlertPreset.Text = text["presetLabel"];
        if (BtnApplyAlertPreset is not null) BtnApplyAlertPreset.Content = text["applyPreset"];
        if (LblAlertCategoryFilter is not null) LblAlertCategoryFilter.Text = text["categoryLabel"];
        if (BtnAlertExpandCollapseAll is not null) BtnAlertExpandCollapseAll.Content = text["expandCollapseAll"];
        if (TxtAlertSearch is not null) TxtAlertSearch.ToolTip = text["searchPlaceholder"];

        bool prevSuppress = _suppressEvents;
        _suppressEvents = true;
        try
        {
            if (CmbAlertPreset is not null)
            {
                string selectedPreset = CmbAlertPreset.SelectedValue as string ?? "critical";
                var presets = new FilterOption[]
                {
                    new("critical", text["presetCritical"]),
                    new("explore", text["presetExplore"]),
                    new("combat", text["presetCombat"]),
                    new("mining", text["presetMining"]),
                    new("trade", text["presetTrade"]),
                    new("all", text["presetAll"]),
                    new("visual", text["presetVisualOnly"])
                };
                CmbAlertPreset.ItemsSource = presets;
                CmbAlertPreset.SelectedValue = selectedPreset;
                SizeComboBoxToLongestItem(CmbAlertPreset, presets.Select(p => p.Label));
            }

            if (CmbAlertCategoryFilter is not null)
            {
                var filterOptions = new FilterOption[]
                {
                    new("all", text["filterAll"]),
                    new("catSurvival", text["catSurvival"]),
                    new("catCombat", text["catCombat"]),
                    new("catNavigation", text["catNavigation"]),
                    new("catExploration", text["catExploration"]),
                    new("catMining", text["catMining"]),
                    new("catDockingCarrier", text["catDockingCarrier"]),
                    new("catOperations", text["catOperations"])
                };
                CmbAlertCategoryFilter.ItemsSource = filterOptions;
                CmbAlertCategoryFilter.SelectedValue = _alertCategoryFilter;
                SizeComboBoxToLongestItem(CmbAlertCategoryFilter, filterOptions.Select(o => o.Label));
            }
        }
        finally
        {
            _suppressEvents = prevSuppress;
        }
    }

    private void BuildAlertSettingsGrid()
    {
        var text = AlertControlTranslations.ForLanguage(_uiLanguage);
        ApplyAlertToolbarLocalization(text);
        _alertSoundRowControls.Clear();

        var soundProfiles = _alertSoundService.Profiles
            .Select(profile => new AlertSoundProfileOption(profile.Id, SoundProfileTranslations.Name(profile.Id, profile.Name, _uiLanguage)))
            .ToList();
        var expanded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var details in AlertSettingsGrid.Children.OfType<StackPanel>())
        {
            if (details.Children.Count == 2 && details.Children[0] is DockPanel title &&
                title.Children.Count > 0 && title.Children[0] is System.Windows.Controls.Button { Tag: string id } &&
                details.Children[1] is TextBlock { Visibility: Visibility.Visible })
                expanded.Add(id);
        }

        AlertSettingsGrid.Children.Clear();
        AlertSettingsGrid.ColumnDefinitions.Clear();
        AlertSettingsGrid.RowDefinitions.Clear();
        Grid.SetIsSharedSizeScope(AlertSettingsGrid, true);
        AlertSettingsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4, GridUnitType.Star) });
        AlertSettingsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        AlertSettingsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        AlertSettingsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        AddAlertGridHeader(text["alert"], 0);
        AddAlertGridHeader(text["visual"], 1);
        AddAlertGridHeader(text["sound"], 2);
        AddAlertGridHeader(text["voice"], 3);

        var allDefinitions = AlertDefinitions.ForLanguage(_uiLanguage);
        var categories = new (string Key, HashSet<string> Ids)[]
        {
            ("catSurvival", new(StringComparer.OrdinalIgnoreCase) { "fuel-low", "fuel-critical", "overheating", "emergency-drop", "heat-damage", "hull-critical", "shields-down", "cockpit-breach", "fsd-health-low", "module-damage", "afmu-repairs" }),
            ("catCombat", new(StringComparer.OrdinalIgnoreCase) { "interdiction", "danger", "under-attack", "thargoid-contact", "hostile-system", "shields-restored", "target-shields-down", "fighter-srv-damage", "combat-gear-reminder", "ship-scanned", "wanted-target", "crime-committed", "notoriety-increase" }),
            ("catNavigation", new(StringComparer.OrdinalIgnoreCase) { "jump-arrival", "copilot-safety", "scoopable-star", "route-fuel", "route-complete", "jet-cone-boost", "fuel-scoop-full", "supercruise-assist-off", "high-gravity", "sco-warning", "silent-running", "flight-assist-off" }),
            ("catExploration", new(StringComparer.OrdinalIgnoreCase) { "exploration-activity", "first-discovery", "high-value-body", "exobio-sample-ready", "surface-touchdown", "odyssey-vitals", "odyssey-temp-warn", "odyssey-combat-alert" }),
            ("catMining", new(StringComparer.OrdinalIgnoreCase) { "cargo-activity", "cargo-full", "limpets-reminder", "mining-prospect", "mining-hotspot", "wishlist-material", "material-full", "synthesis-complete" }),
            ("catDockingCarrier", new(StringComparer.OrdinalIgnoreCase) { "docking", "docking-pad", "docking-denied", "carrier-activity", "carrier-jump-countdown", "carrier-tritium-low" }),
            ("catOperations", new(StringComparer.OrdinalIgnoreCase) { "mission-activity", "mission-expiry", "mission-redirected", "passenger-alert", "bounty-reward", "community-goal-update", "rank-promotion", "transfer-complete", "player-message", "external-service-error", "galnet-news" })
        };

        string query = _alertSearchText.Trim();
        var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var orderedGroups = new List<(string CategoryKey, List<AlertDefinition> Items)>();
        foreach (var (catKey, ids) in categories)
        {
            var items = allDefinitions
                .Where(d => ids.Contains(d.Id))
                .Where(d => string.IsNullOrEmpty(query) ||
                            d.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            d.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var item in allDefinitions.Where(d => ids.Contains(d.Id))) placed.Add(item.Id);
            if (!string.Equals(_alertCategoryFilter, "all", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(_alertCategoryFilter, catKey, StringComparison.OrdinalIgnoreCase))
                continue;
            if (items.Count > 0)
                orderedGroups.Add((catKey, items));
        }
        var remaining = allDefinitions
            .Where(d => !placed.Contains(d.Id))
            .Where(d => string.IsNullOrEmpty(query) ||
                        d.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        d.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (remaining.Count > 0 &&
            (string.Equals(_alertCategoryFilter, "all", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(_alertCategoryFilter, "catOperations", StringComparison.OrdinalIgnoreCase)))
            orderedGroups.Add(("catOperations", remaining));

        var rowBrushEven = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0B, 0x0F, 0x15));
        var rowBrushOdd = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x11, 0x17, 0x20));
        var rowBorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
        rowBrushEven.Freeze();
        rowBrushOdd.Freeze();
        rowBorderBrush.Freeze();

        int row = 1;
        bool measuredFirstProfile = false;
        foreach (var (categoryKey, items) in orderedGroups)
        {
            AlertSettingsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var catHeader = new Border
            {
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, row == 1 ? 4 : 10, 0, 2),
                BorderThickness = new Thickness(3, 0, 0, 0)
            };
            catHeader.SetResourceReference(Border.BackgroundProperty, "HudPanelAltBrush");
            catHeader.SetResourceReference(Border.BorderBrushProperty, "HudAccentBrush");

            var catHeaderDock = new DockPanel { LastChildFill = true };
            var catToggles = new StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(catToggles, Dock.Right);

            string[] groupIds = items.Select(i => i.Id).ToArray();
            int activeCount = groupIds.Count(id =>
            {
                var p = _configService.Current.AlertPreferences[id];
                return p.VisualEnabled || p.SoundEnabled || p.VoiceEnabled;
            });
            bool isCollapsed = string.IsNullOrEmpty(query) && _collapsedAlertCategories.Contains(categoryKey);

            catToggles.Children.Add(CreateCategoryChannelToggle(groupIds, "VisualEnabled", text["visual"], text["categoryToggleTip"]));
            catToggles.Children.Add(CreateCategoryChannelToggle(groupIds, "SoundEnabled", text["sound"], text["categoryToggleTip"]));
            catToggles.Children.Add(CreateCategoryChannelToggle(groupIds, "VoiceEnabled", text["voice"], text["categoryToggleTip"]));
            catHeaderDock.Children.Add(catToggles);

            string catTitleText = text.TryGetValue(categoryKey, out string? catTitle) ? catTitle : categoryKey;
            var catCollapseBtn = new System.Windows.Controls.Button
            {
                Content = $"{(isCollapsed ? "▸" : "▾")}  {catTitleText} ({activeCount}/{groupIds.Length})",
                Background = System.Windows.Media.Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(2, 4, 8, 4),
                MinHeight = 38,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12.5,
                FontWeight = FontWeights.Bold,
                Cursor = System.Windows.Input.Cursors.Hand,
                Tag = categoryKey
            };
            catCollapseBtn.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "HudAccentBrush");
            catCollapseBtn.Click += (_, _) =>
            {
                if (!_collapsedAlertCategories.Add(categoryKey))
                    _collapsedAlertCategories.Remove(categoryKey);
                BuildAlertSettingsGrid();
                ApplyDesktopFontScale(_desktopFontScale, AlertSettingsGrid);
            };
            catHeaderDock.Children.Add(catCollapseBtn);
            catHeader.Child = catHeaderDock;

            Grid.SetRow(catHeader, row);
            Grid.SetColumn(catHeader, 0);
            Grid.SetColumnSpan(catHeader, 4);
            AlertSettingsGrid.Children.Add(catHeader);
            row++;

            if (isCollapsed)
                continue;

            int rowIndexInGroup = 0;
            foreach (var definition in items)
            {
                AlertSettingsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, MinHeight = 46 });
                var rowBg = new Border
                {
                    Background = (rowIndexInGroup % 2 == 0) ? rowBrushEven : rowBrushOdd,
                    BorderBrush = rowBorderBrush,
                    BorderThickness = new Thickness(0, 0, 0, 1)
                };
                Grid.SetRow(rowBg, row);
                Grid.SetColumn(rowBg, 0);
                Grid.SetColumnSpan(rowBg, 4);
                AlertSettingsGrid.Children.Add(rowBg);
                rowIndexInGroup++;

                var preference = _configService.Current.AlertPreferences[definition.Id];
                var details = new StackPanel { Margin = new Thickness(6, 4, 8, 4), VerticalAlignment = VerticalAlignment.Center };
                var title = new DockPanel();
                var description = new TextBlock
                {
                    Text = definition.Description,
                    Language = System.Windows.Markup.XmlLanguage.GetLanguage(_uiLanguage),
                    Foreground = (System.Windows.Media.Brush)FindResource("HudMutedBrush"),
                    FontSize = 11.5,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(44, 2, 0, 2),
                    Visibility = expanded.Contains(definition.Id) ? Visibility.Visible : Visibility.Collapsed
                };
                var infoButton = new System.Windows.Controls.Button
                {
                    Content = "ⓘ",
                    Tag = definition.Id,
                    Style = (Style)FindResource("HudIconButtonStyle"),
                    FontFamily = new System.Windows.Media.FontFamily("Segoe UI Symbol"),
                    MinWidth = 38,
                    MinHeight = 38,
                    Padding = new Thickness(6),
                    Margin = new Thickness(0, 0, 6, 0),
                    ToolTip = text[expanded.Contains(definition.Id) ? "hideInfo" : "showInfo"]
                };
                System.Windows.Automation.AutomationProperties.SetName(infoButton,
                    string.Format(text[expanded.Contains(definition.Id) ? "hideInfoName" : "showInfoName"], definition.Name));
                infoButton.Click += (_, _) =>
                {
                    bool show = description.Visibility != Visibility.Visible;
                    description.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                    infoButton.ToolTip = text[show ? "hideInfo" : "showInfo"];
                    System.Windows.Automation.AutomationProperties.SetName(infoButton,
                        string.Format(text[show ? "hideInfoName" : "showInfoName"], definition.Name));
                };
                DockPanel.SetDock(infoButton, Dock.Left);
                title.Children.Add(infoButton);
                title.Children.Add(new TextBlock
                {
                    Text = definition.Name,
                    Language = System.Windows.Markup.XmlLanguage.GetLanguage(_uiLanguage),
                    Foreground = (System.Windows.Media.Brush)FindResource("HudTextBrush"),
                    FontWeight = FontWeights.Bold,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center
                });
                details.Children.Add(title);
                details.Children.Add(description);
                Grid.SetRow(details, row);
                AlertSettingsGrid.Children.Add(details);

                // Visual channel + preview banner button
                var visualCheckbox = CreateAlertChannelCheckbox(definition.Id, "VisualEnabled", preference.VisualEnabled,
                    text["visualTooltip"]);
                var visualPreviewBtn = CreateAlertPreviewButton(
                    definition,
                    text["visualPreview"],
                    string.Format(text["testVisual"], definition.Name),
                    PreviewAlertVisual_Click,
                    content: "👁");
                var visualControls = new StackPanel
                {
                    Orientation = System.Windows.Controls.Orientation.Horizontal,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    Margin = new Thickness(4, 0, 6, 0)
                };
                visualControls.Children.Add(visualCheckbox);
                visualControls.Children.Add(visualPreviewBtn);
                Grid.SetRow(visualControls, row);
                Grid.SetColumn(visualControls, 1);
                AlertSettingsGrid.Children.Add(visualControls);

                var soundCheckbox = CreateAlertChannelCheckbox(definition.Id, "SoundEnabled", preference.SoundEnabled,
                    text["soundTooltip"]);
                soundCheckbox.Margin = new Thickness(4, 0, 8, 0);
                var rowProfiles = soundProfiles;
                if (!soundProfiles.Any(option => string.Equals(option.Id, preference.SoundProfile, StringComparison.OrdinalIgnoreCase)))
                {
                    rowProfiles = soundProfiles.ToList();
                    string missingName = preference.SoundProfile.StartsWith(AlertSoundService.FileProfilePrefix, StringComparison.OrdinalIgnoreCase)
                        ? preference.SoundProfile[AlertSoundService.FileProfilePrefix.Length..]
                        : preference.SoundProfile;
                    rowProfiles.Add(new AlertSoundProfileOption(preference.SoundProfile,
                        string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["soundMissing"], missingName)));
                }
                var soundProfile = new System.Windows.Controls.ComboBox
                {
                    ItemsSource = rowProfiles,
                    DisplayMemberPath = nameof(AlertSoundProfileOption.Name),
                    SelectedValuePath = nameof(AlertSoundProfileOption.Id),
                    SelectedValue = rowProfiles.First(option =>
                        string.Equals(option.Id, preference.SoundProfile, StringComparison.OrdinalIgnoreCase)).Id,
                    Tag = new AlertPreferenceTag(definition.Id, "SoundProfile"),
                    ToolTip = text["profileTooltip"],
                    MinWidth = 0,
                    MinHeight = 38,
                    MaxWidth = 300,
                    Margin = new Thickness(2, 4, 4, 4),
                    VerticalAlignment = VerticalAlignment.Center
                };
                soundProfile.SelectionChanged += AlertSoundProfile_SelectionChanged;

                var previewButton = CreateAlertPreviewButton(
                    new AlertSoundPreviewTag(definition.Id, soundProfile),
                    text["soundPreview"],
                    string.Format(text["testSound"], definition.Name),
                    PreviewAlertSound_Click);
                _alertSoundRowControls[definition.Id] = (soundProfile, previewButton);
                ApplyAlertSoundRowVisualState(definition.Id, preference.SoundEnabled);

                var profileControls = new Grid { HorizontalAlignment = System.Windows.HorizontalAlignment.Left, Margin = new Thickness(4, 0, 4, 0) };
                profileControls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                profileControls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "AlertSoundProfile" });
                profileControls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                profileControls.Children.Add(soundCheckbox);
                Grid.SetColumn(soundProfile, 1);
                profileControls.Children.Add(soundProfile);
                Grid.SetColumn(previewButton, 2);
                profileControls.Children.Add(previewButton);

                if (!measuredFirstProfile)
                {
                    measuredFirstProfile = true;
                    // Measure all names with the selector's font, reserving room for its dropdown arrow.
                    foreach (var profile in soundProfiles)
                    {
                        var measure = new StackPanel
                        {
                            Orientation = System.Windows.Controls.Orientation.Horizontal,
                            Visibility = Visibility.Hidden,
                            MaxWidth = 300,
                            Margin = new Thickness(9, 0, 11, 0)
                        };
                        foreach (string sample in new[] { profile.Name, "▾" })
                        {
                            var textBlock = new TextBlock { Text = sample };
                            if (sample == "▾")
                                textBlock.Margin = new Thickness(8, 0, 0, 0);
                            textBlock.SetBinding(TextElement.FontFamilyProperty, new WpfBinding(nameof(WpfControl.FontFamily)) { Source = soundProfile });
                            textBlock.SetBinding(TextElement.FontSizeProperty, new WpfBinding(nameof(WpfControl.FontSize)) { Source = soundProfile });
                            textBlock.SetBinding(TextElement.FontStyleProperty, new WpfBinding(nameof(WpfControl.FontStyle)) { Source = soundProfile });
                            textBlock.SetBinding(TextElement.FontWeightProperty, new WpfBinding(nameof(WpfControl.FontWeight)) { Source = soundProfile });
                            textBlock.SetBinding(TextElement.FontStretchProperty, new WpfBinding(nameof(WpfControl.FontStretch)) { Source = soundProfile });
                            measure.Children.Add(textBlock);
                        }
                        Grid.SetColumn(measure, 1);
                        profileControls.Children.Add(measure);
                    }
                }
                Grid.SetRow(profileControls, row);
                Grid.SetColumn(profileControls, 2);
                AlertSettingsGrid.Children.Add(profileControls);

                var voiceCheckbox = CreateAlertChannelCheckbox(definition.Id, "VoiceEnabled", preference.VoiceEnabled,
                    text["voiceTooltip"]);
                var voiceButton = CreateAlertPreviewButton(
                    definition,
                    text["voicePreview"],
                    string.Format(text["testVoice"], definition.Name),
                    PreviewAlertVoice_Click);
                var voiceControls = new StackPanel
                {
                    Orientation = System.Windows.Controls.Orientation.Horizontal,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    Margin = new Thickness(4, 0, 6, 0)
                };
                voiceControls.Children.Add(voiceCheckbox);
                voiceControls.Children.Add(voiceButton);
                Grid.SetRow(voiceControls, row);
                Grid.SetColumn(voiceControls, 3);
                AlertSettingsGrid.Children.Add(voiceControls);
                row++;
            }
        }
    }

    private System.Windows.Controls.CheckBox CreateCategoryChannelToggle(string[] alertIds, string channel, string label, string tooltip)
    {
        bool allOn = alertIds.All(id => channel switch
        {
            "VisualEnabled" => _configService.Current.AlertPreferences[id].VisualEnabled,
            "SoundEnabled" => _configService.Current.AlertPreferences[id].SoundEnabled,
            _ => _configService.Current.AlertPreferences[id].VoiceEnabled
        });
        var checkBox = new System.Windows.Controls.CheckBox
        {
            Content = label,
            IsChecked = allOn,
            FontSize = 11.5,
            Foreground = (System.Windows.Media.Brush)FindResource("HudMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            ToolTip = tooltip
        };
        checkBox.Click += (_, _) =>
        {
            bool enable = checkBox.IsChecked == true;
            foreach (string id in alertIds)
            {
                var pref = _configService.Current.AlertPreferences[id];
                switch (channel)
                {
                    case "VisualEnabled": pref.VisualEnabled = enable; break;
                    case "SoundEnabled": pref.SoundEnabled = enable; break;
                    case "VoiceEnabled": pref.VoiceEnabled = enable; break;
                }
            }
            _configService.Save();
            BuildAlertSettingsGrid();
            ApplyDesktopFontScale(_desktopFontScale, AlertSettingsGrid);
        };
        return checkBox;
    }

    private void ApplyAlertSoundRowVisualState(string alertId, bool soundEnabled)
    {
        if (!_alertSoundRowControls.TryGetValue(alertId, out var pair))
            return;
        pair.Profile.IsEnabled = soundEnabled;
        pair.Profile.Opacity = soundEnabled ? 1.0 : 0.35;
        pair.Preview.IsEnabled = soundEnabled;
        pair.Preview.Opacity = soundEnabled ? 1.0 : 0.35;
    }

    private System.Windows.Controls.Button CreateAlertPreviewButton(
        object tag, string tooltip, string accessibleName, RoutedEventHandler click, string content = "▶")
    {
        var button = new System.Windows.Controls.Button
        {
            Content = content,
            Style = (Style)FindResource("HudIconButtonStyle"),
            Padding = new Thickness(6),
            Margin = new Thickness(4, 3, 0, 3),
            MinWidth = 38,
            MinHeight = 38,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Tag = tag,
            ToolTip = tooltip
        };
        System.Windows.Automation.AutomationProperties.SetName(button, accessibleName);
        button.Click += click;
        return button;
    }

    private void AddAlertGridHeader(string text, int column)
    {
        if (column == 0)
            AlertSettingsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new TextBlock
        {
            Text = text,
            Foreground = (System.Windows.Media.Brush)FindResource("HudAccentBrush"),
            FontSize = 11.5,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = column == 0 ? System.Windows.HorizontalAlignment.Left : System.Windows.HorizontalAlignment.Center,
            TextAlignment = column == 0 ? TextAlignment.Left : TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 4)
        };
        Grid.SetRow(header, 0);
        Grid.SetColumn(header, column);
        AlertSettingsGrid.Children.Add(header);
    }

    private void AddAlertChannelCheckbox(string alertId, string channel, bool isChecked, int row, int column, string tooltip)
    {
        var checkBox = CreateAlertChannelCheckbox(alertId, channel, isChecked, tooltip);
        Grid.SetRow(checkBox, row);
        Grid.SetColumn(checkBox, column);
        AlertSettingsGrid.Children.Add(checkBox);
    }

    private System.Windows.Controls.CheckBox CreateAlertChannelCheckbox(string alertId, string channel, bool isChecked, string tooltip)
    {
        var checkBox = new System.Windows.Controls.CheckBox
        {
            IsChecked = isChecked,
            Tag = new AlertPreferenceTag(alertId, channel),
            ToolTip = tooltip,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        System.Windows.Automation.AutomationProperties.SetName(checkBox, tooltip);
        checkBox.Click += AlertPreference_Click;
        return checkBox;
    }

    private void AlertPreference_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.CheckBox { Tag: AlertPreferenceTag tag } checkBox)
            return;

        var preference = _configService.Current.AlertPreferences[tag.AlertId];
        switch (tag.Channel)
        {
            case "VisualEnabled":
                preference.VisualEnabled = checkBox.IsChecked == true;
                break;
            case "SoundEnabled":
                preference.SoundEnabled = checkBox.IsChecked == true;
                ApplyAlertSoundRowVisualState(tag.AlertId, preference.SoundEnabled);
                break;
            case "VoiceEnabled":
                preference.VoiceEnabled = checkBox.IsChecked == true;
                break;
        }

        _configService.Save();
    }

    private void AlertSoundProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || sender is not System.Windows.Controls.ComboBox
            { Tag: AlertPreferenceTag tag, SelectedValue: string profile } selector)
            return;

        var preference = _configService.Current.AlertPreferences[tag.AlertId];
        string previous = preference.SoundProfile;
        preference.SoundProfile = profile;
        try
        {
            _configService.SaveChecked();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            preference.SoundProfile = previous;
            _suppressEvents = true;
            selector.SelectedValue = previous;
            _suppressEvents = false;
            AppDiagnosticsLogger.Warn("AlertSound", $"Failed to save alert sound profile: {ex.Message}");
            string err = string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["soundDirError"], ex.Message);
            SetStatusBarMessage($"⚠ {err}");
        }
    }

    private void RefreshSoundDirectories()
    {
        LstSoundDirectories.ItemsSource = _configService.Current.AlertSoundDirectories.ToArray();
        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        var messages = new List<string>();
        if (_alertSoundService.MigratedProfileCount > 0)
            messages.Add(string.Format(text["soundMigration"], _alertSoundService.MigratedProfileCount));
        if (_alertSoundService.MigrationError is not null)
            messages.Add(string.Format(text["soundDirError"], _alertSoundService.MigrationError));
        messages.AddRange(_alertSoundService.DirectoryErrors.Select(error => string.Format(text["soundDirError"], error)));
        string joined = string.Join(" · ", messages);
        if (!string.IsNullOrWhiteSpace(joined))
            SetStatusBarMessage(joined);
    }

    private void BtnAddSoundDirectory_Click(object sender, RoutedEventArgs e)
    {
        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        using var dialog = new Forms.FolderBrowserDialog { Description = text["soundDirBrowse"] };
        if (dialog.ShowDialog() != Forms.DialogResult.OK)
            return;
        string directory = Path.GetFullPath(dialog.SelectedPath);
        if (_configService.Current.AlertSoundDirectories.Contains(directory, StringComparer.OrdinalIgnoreCase))
        {
            SetStatusBarMessage($"⚠ {text["soundDirDuplicate"]}");
            return;
        }
        SaveSoundDirectories(_configService.Current.AlertSoundDirectories.Append(directory));
    }

    private void BtnRemoveSoundDirectory_Click(object sender, RoutedEventArgs e)
    {
        if (LstSoundDirectories.SelectedItem is not string directory)
        {
            string msg = SettingsTranslations.ForLanguage(_uiLanguage)["soundDirSelect"];
            SetStatusBarMessage($"⚠ {msg}");
            return;
        }
        SaveSoundDirectories(_configService.Current.AlertSoundDirectories
            .Where(item => !string.Equals(item, directory, StringComparison.OrdinalIgnoreCase)));
    }

    private void SaveSoundDirectories(IEnumerable<string> directories)
    {
        try
        {
            _configService.SetAlertSoundDirectories(directories);
            ReloadSoundDirectories();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException or NotSupportedException)
        {
            AppDiagnosticsLogger.Warn("AlertSound", $"Failed to save alert sound directories: {ex.Message}");
            string err = string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["soundDirError"], ex.Message);
            SetStatusBarMessage($"⚠ {err}");
        }
    }

    private void BtnRefreshSoundDirectories_Click(object sender, RoutedEventArgs e) => ReloadSoundDirectories();

    private void ReloadSoundDirectories()
    {
        _alertSoundService.ReloadProfiles();
        RefreshSoundDirectories();
        BuildAlertSettingsGrid();
        ApplyDesktopFontScale(_desktopFontScale, AlertSettingsGrid);
    }

    private async Task LoadAlertSpeechVoicesAsync(string selectedVoice)
    {
        CmbAlertVoice.IsEnabled = false;
        TxtAlertVoiceStatus.Text = SettingsTranslations.ForLanguage(_uiLanguage)["searchingVoices"];
        _installedVoiceNames = await Task.Run(_alertSpeechService.GetInstalledVoiceNames);
        ApplySpeechVoiceOptions(selectedVoice);
    }

    private void ApplySpeechVoiceOptions(string selectedVoice)
    {
        var installedVoices = _installedVoiceNames ?? throw new InvalidOperationException("Voces no inicializadas.");
        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        bool wasSuppressed = _suppressEvents;
        _suppressEvents = true;
        var voiceOptions = new List<SpeechVoiceOption>
        {
            new("", text["defaultVoice"])
        };
        voiceOptions.AddRange(installedVoices.Select(name => new SpeechVoiceOption(name, name)));

        try
        {
            CmbAlertVoice.ItemsSource = voiceOptions;
            CmbAlertVoice.SelectedValue = installedVoices.Contains(selectedVoice, StringComparer.OrdinalIgnoreCase)
                ? selectedVoice
                : "";
            CmbAlertVoice.IsEnabled = installedVoices.Count > 0;
            SizeComboBoxToLongestItem(CmbAlertVoice, voiceOptions.Select(option => option.DisplayName));
            TxtAlertVoiceStatus.Text = installedVoices.Count == 0
                ? text["noVoices"]
                : string.Format(text["voicesAvailable"], installedVoices.Count);
        }
        finally
        {
            _suppressEvents = wasSuppressed;
        }
    }

    private void CmbAlertVoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || CmbAlertVoice.SelectedValue is not string voiceName)
            return;

        _configService.Current.SpeechVoiceName = voiceName;
        _configService.Save();
    }

    private void BtnTestAlertVoice_Click(object sender, RoutedEventArgs e)
    {
        bool isPiper = string.Equals(_configService.Current.SpeechEngine, "piper", StringComparison.OrdinalIgnoreCase);
        if (isPiper || CmbAlertVoice.IsEnabled)
        {
            _alertSpeechService.SpeakTest();
            SetStatusBarMessage(SettingsTranslations.ForLanguage(_uiLanguage)["voiceTestRequested"]);
        }
        else
        {
            SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["voicesUnavailable"]}");
        }
    }

    private void PreviewAlertVisual_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: AlertDefinition definition })
            return;

        var severity = definition.Id switch
        {
            "fuel-critical" or "overheating" or "heat-damage" or "hull-critical" or "shields-down" or "interdiction" or "cockpit-breach" or "odyssey-vitals" or "under-attack" or "module-damage" or "fighter-srv-damage" or "thargoid-contact" or "odyssey-combat-alert" => AlertSeverity.Critical,
            "fuel-low" or "danger" or "mission-expiry" or "crime-committed" or "copilot-safety" or "fsd-health-low" or "cargo-full" or "high-gravity" or "sco-warning" or "route-fuel" or "limpets-reminder" or "ship-scanned" or "silent-running" or "carrier-tritium-low" or "docking-denied" or "emergency-drop" or "odyssey-temp-warn" or "hostile-system" or "carrier-jump-countdown" or "passenger-alert" or "notoriety-increase" or "combat-gear-reminder" or "external-service-error" => AlertSeverity.Warning,
            _ => AlertSeverity.Information
        };
        string sampleMessage = AlertSpeechTranslations.FormatPreview(definition, _configService.Current, _uiLanguage);
        var previewNotification = new AlertNotification(
            $"preview-{definition.Id}",
            definition.Id,
            definition.Name,
            sampleMessage,
            severity,
            DateTimeOffset.UtcNow);
        ShowAlertToast(previewNotification);
    }

    private void BtnApplyAlertPreset_Click(object sender, RoutedEventArgs e)
    {
        if (CmbAlertPreset?.SelectedValue is not string preset)
            return;

        var criticalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "fuel-low", "fuel-critical", "overheating", "emergency-drop", "heat-damage", "hull-critical", "shields-down",
            "interdiction", "cockpit-breach", "odyssey-vitals", "odyssey-temp-warn", "odyssey-combat-alert",
            "high-gravity", "sco-warning", "fsd-health-low", "module-damage", "under-attack",
            "thargoid-contact", "fighter-srv-damage", "silent-running"
        };
        var exploreIds = new HashSet<string>(criticalIds, StringComparer.OrdinalIgnoreCase)
        {
            "jump-arrival", "scoopable-star", "route-fuel", "route-complete", "jet-cone-boost",
            "fuel-scoop-full", "exploration-activity", "first-discovery", "high-value-body",
            "exobio-sample-ready", "surface-touchdown", "afmu-repairs", "carrier-tritium-low",
            "carrier-jump-countdown", "copilot-safety"
        };
        var combatIds = new HashSet<string>(criticalIds, StringComparer.OrdinalIgnoreCase)
        {
            "danger", "hostile-system", "shields-restored", "target-shields-down", "combat-gear-reminder",
            "ship-scanned", "wanted-target", "bounty-reward", "crime-committed", "notoriety-increase",
            "mission-redirected", "rank-promotion", "copilot-safety"
        };
        var miningIds = new HashSet<string>(criticalIds, StringComparer.OrdinalIgnoreCase)
        {
            "cargo-full", "limpets-reminder", "mining-prospect", "mining-hotspot",
            "wishlist-material", "material-full", "synthesis-complete", "ship-scanned",
            "docking-pad", "docking-denied", "carrier-tritium-low"
        };
        var tradeIds = new HashSet<string>(criticalIds, StringComparer.OrdinalIgnoreCase)
        {
            "jump-arrival", "route-complete", "supercruise-assist-off", "docking", "docking-pad", "docking-denied",
            "cargo-activity", "cargo-full", "carrier-activity", "carrier-jump-countdown", "carrier-tritium-low",
            "mission-activity", "mission-expiry", "transfer-complete", "community-goal-update"
        };

        foreach (var (id, pref) in _configService.Current.AlertPreferences)
        {
            switch (preset)
            {
                case "critical":
                    bool isCrit = criticalIds.Contains(id);
                    pref.VisualEnabled = isCrit;
                    pref.SoundEnabled = isCrit;
                    pref.VoiceEnabled = isCrit;
                    break;
                case "explore":
                    bool isExp = exploreIds.Contains(id);
                    pref.VisualEnabled = isExp;
                    pref.SoundEnabled = isExp;
                    pref.VoiceEnabled = isExp;
                    break;
                case "combat":
                    bool isCom = combatIds.Contains(id);
                    pref.VisualEnabled = isCom;
                    pref.SoundEnabled = isCom;
                    pref.VoiceEnabled = isCom;
                    break;
                case "mining":
                    bool isMin = miningIds.Contains(id);
                    pref.VisualEnabled = isMin;
                    pref.SoundEnabled = isMin;
                    pref.VoiceEnabled = isMin;
                    break;
                case "trade":
                    bool isTrd = tradeIds.Contains(id);
                    pref.VisualEnabled = isTrd;
                    pref.SoundEnabled = isTrd;
                    pref.VoiceEnabled = isTrd;
                    break;
                case "all":
                    pref.VisualEnabled = true;
                    pref.SoundEnabled = true;
                    pref.VoiceEnabled = true;
                    break;
                case "visual":
                    pref.VisualEnabled = true;
                    pref.SoundEnabled = false;
                    pref.VoiceEnabled = false;
                    break;
            }
        }

        _configService.Save();
        BuildAlertSettingsGrid();
        ApplyDesktopFontScale(_desktopFontScale, AlertSettingsGrid);
    }

    private void BtnAlertExpandCollapseAll_Click(object sender, RoutedEventArgs e)
    {
        string[] allCats =
        [
            "catSurvival", "catCombat", "catNavigation", "catExploration",
            "catMining", "catDockingCarrier", "catOperations"
        ];
        if (_collapsedAlertCategories.Count == 0)
        {
            foreach (string c in allCats) _collapsedAlertCategories.Add(c);
        }
        else
        {
            _collapsedAlertCategories.Clear();
        }
        BuildAlertSettingsGrid();
        ApplyDesktopFontScale(_desktopFontScale, AlertSettingsGrid);
    }

    private void CmbAlertCategoryFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || CmbAlertCategoryFilter?.SelectedValue is not string filter)
            return;
        _alertCategoryFilter = filter;
        BuildAlertSettingsGrid();
        ApplyDesktopFontScale(_desktopFontScale, AlertSettingsGrid);
    }

    private void TxtAlertSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents || TxtAlertSearch is null)
            return;
        _alertSearchText = TxtAlertSearch.Text ?? string.Empty;
        DebounceSearch(() =>
        {
            BuildAlertSettingsGrid();
            ApplyDesktopFontScale(_desktopFontScale, AlertSettingsGrid);
        });
    }

    private void ChkSuppressInfoAlertsInCombat_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _configService is null || ChkSuppressInfoAlertsInCombat is null)
            return;
        _configService.Current.SuppressInfoAlertsInCombat = ChkSuppressInfoAlertsInCombat.IsChecked == true;
        _configService.Save();
    }

    private void SldHighGravityThreshold_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtHighGravityThresholdVal is null || SldHighGravityThreshold is null)
            return;
        double grav = Math.Round(Math.Clamp(SldHighGravityThreshold.Value, 0.5, 5.0), 1);
        TxtHighGravityThresholdVal.Text = $"{grav:F1} G";
        if (_suppressEvents || _configService is null)
            return;
        _configService.Current.HighGravityThresholdG = grav;
        _configService.Save();
    }

    private void SldAlertToastDuration_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtAlertToastDurationVal is null || SldAlertToastDuration is null)
            return;
        int sec = Math.Clamp((int)Math.Round(SldAlertToastDuration.Value), 3, 15);
        TxtAlertToastDurationVal.Text = $"{sec} s";
        if (_suppressEvents || _configService is null)
            return;
        _configService.Current.AlertToastDurationSeconds = sec;
        _configService.Save();
    }

    private void PreviewAlertSound_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: AlertSoundPreviewTag tag })
        {
            string profile = tag.ProfileSelector.SelectedValue as string ?? "Auto";
            _alertSoundService.PlayPreview(tag.AlertId, profile);
        }
    }

    private void PreviewAlertVoice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: AlertDefinition definition })
            return;

        bool isPiper = string.Equals(_configService.Current.SpeechEngine, "piper", StringComparison.OrdinalIgnoreCase);
        if (!isPiper && !CmbAlertVoice.IsEnabled)
        {
            SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["voicesUnavailable"]}");
            return;
        }

        _alertSpeechService.SpeakPreview(definition);
        SetStatusBarMessage(SettingsTranslations.ForLanguage(_uiLanguage)["voiceTestRequested"]);
    }

    private void SldAlertSoundVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtAlertSoundVolume is null)
            return;

        int volume = (int)SldAlertSoundVolume.Value;
        TxtAlertSoundVolume.Text = $"{volume} %";
        if (_suppressEvents || _configService.Current.AudioAlertsMuted)
            return;

        _configService.Current.AlertSoundVolumePercent = volume;
        if (TxtMixerAlertsVal is not null) TxtMixerAlertsVal.Text = $"{volume} %";
        _configService.Save();
        SetStatusBarMessage(volume == 0
            ? SettingsTranslations.ForLanguage(_uiLanguage)["muted"]
            : string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["volumeChanged"], volume));
    }

    private void SldSpeechRate_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtSpeechRate is null || SldSpeechRate is null || _configService is null)
            return;

        int rate = (int)SldSpeechRate.Value;
        TxtSpeechRate.Text = rate.ToString("+0;-0;0");
        if (_suppressEvents)
            return;

        int previous = _configService.Current.SpeechRate;
        try
        {
            _configService.SetSpeechRate(rate);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _suppressEvents = true;
            SldSpeechRate.Value = previous;
            TxtSpeechRate.Text = previous.ToString("+0;-0;0");
            _suppressEvents = false;
            AppDiagnosticsLogger.Warn("Speech", $"Failed to save speech rate: {ex.Message}");
            SetStatusBarMessage($"⚠ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["voiceRateSaveError"], ex.Message)}");
        }
    }

    private void UpdateSpeechQueueUi()
    {
        if (CmbSpeechQueueMode is null || SpeechExpirationPanel is null || TxtSpeechExpiration is null || SldSpeechExpiration is null)
            return;

        string mode = CmbSpeechQueueMode.SelectedValue as string ?? _configService.Current.SpeechQueueMode;
        SpeechExpirationPanel.Visibility = string.Equals(mode, "tactical", StringComparison.Ordinal)
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (SpeechExpirationPanel.Visibility == Visibility.Visible)
            ScheduleDesktopFontScale(SpeechExpirationPanel);
        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        TxtSpeechExpiration.Text = string.Format(text["voiceSecondsFormat"], (int)SldSpeechExpiration.Value);
        SizeComboBoxToLongestItem(CmbSpeechQueueMode,
            CmbSpeechQueueMode.Items.OfType<System.Windows.Controls.ComboBoxItem>().Select(item => item.Content as string ?? ""));
    }

    private void CmbSpeechQueueMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbSpeechQueueMode is null || _configService is null)
            return;

        UpdateSpeechQueueUi();
        if (_suppressEvents || CmbSpeechQueueMode.SelectedValue is not string mode)
            return;

        _configService.Current.SpeechQueueMode = mode;
        _configService.Save();
    }

    private void SldSpeechExpiration_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtSpeechExpiration is null || SldSpeechExpiration is null || _configService is null)
            return;

        int seconds = (int)SldSpeechExpiration.Value;
        TxtSpeechExpiration.Text = string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["voiceSecondsFormat"], seconds);
        if (_suppressEvents)
            return;

        _configService.Current.SpeechQueueExpirationSeconds = seconds;
        _configService.Save();
    }

    private void RefreshAlertsUi()
    {
        var activeAlerts = _alertService.ActiveAlerts;
        var alerts = _alertService.Alerts;
        var text = CoreAlertTranslations.ForLanguage(_uiLanguage);
        if (activeAlerts.Count == 0)
        {
            AlertStatusBanner.Visibility = Visibility.Collapsed;
        }
        else
        {
            var highestPriority = activeAlerts[0];
            var bannerBrush = (System.Windows.Media.Brush)FindResource(
                highestPriority.Severity switch
                {
                    AlertSeverity.Critical => "HudDangerBrush",
                    AlertSeverity.Warning => "HudSecondaryBrush",
                    _ => "HudAccentBrush"
                });
            AlertStatusBanner.Background = bannerBrush;
            TxtAlertStatusBannerTitle.Text = activeAlerts.Count == 1
                ? string.Format(text["activeOne"], highestPriority.Title)
                : string.Format(text["activeMany"], activeAlerts.Count, highestPriority.Title);
            TxtAlertStatusBannerMessage.Text = highestPriority.Message;
            AlertStatusBanner.Visibility = Visibility.Visible;
        }

        TxtDashboardAlerts.Text = alerts.Count == 0
            ? DashboardTranslations.ForLanguage(_uiLanguage)["noAlerts"]
            : string.Join(Environment.NewLine, alerts.Take(5)
                .Select(alert => $"{alert.Timestamp.ToLocalTime():HH:mm:ss} · {alert.Title}: {alert.Message}"));
        if (AlertToast.Visibility == Visibility.Visible && _alertToastId is not null &&
            alerts.FirstOrDefault(alert => alert.Id == _alertToastId) is { } currentToast)
        {
            TxtAlertToastTitle.Text = currentToast.Title;
            TxtAlertToastMessage.Text = currentToast.Message;
        }
    }

    private void ShowAlertToast(AlertNotification alert)
    {
        alert = _alertService.Alerts.FirstOrDefault(item => item.Id == alert.Id) ?? alert;
        _alertToastId = alert.Id;
        var accent = (System.Windows.Media.Brush)FindResource(
            alert.Severity switch
            {
                AlertSeverity.Critical => "HudDangerBrush",
                AlertSeverity.Warning => "HudSecondaryBrush",
                _ => "HudAccentBrush"
            });
        AlertToast.BorderBrush = accent;
        TxtAlertToastTitle.Foreground = accent;
        TxtAlertToastTitle.Text = alert.Title;
        TxtAlertToastMessage.Text = alert.Message;
        AlertToast.Visibility = Visibility.Visible;

        int toastSeconds = Math.Clamp(_configService.Current.AlertToastDurationSeconds, 3, 15);
        _alertToastTimer ??= new System.Windows.Threading.DispatcherTimer();
        _alertToastTimer.Interval = TimeSpan.FromSeconds(toastSeconds);
        _alertToastTimer.Stop();
        _alertToastTimer.Tick -= AlertToastTimer_Tick;
        _alertToastTimer.Tick += AlertToastTimer_Tick;
        _alertToastTimer.Start();

        if (WindowState == WindowState.Minimized || !IsVisible)
            _notifyIcon?.ShowBalloonTip(5000, alert.Title, alert.Message, Forms.ToolTipIcon.Warning);
    }

    private void AlertToastTimer_Tick(object? sender, EventArgs e)
    {
        _alertToastTimer?.Stop();
        AlertToast.Visibility = Visibility.Collapsed;
        _alertToastId = null;
    }

    private void DismissAlertToast_Click(object sender, RoutedEventArgs e)
    {
        _alertToastTimer?.Stop();
        AlertToast.Visibility = Visibility.Collapsed;
        _alertToastId = null;
    }

    private void ChkStartMinimizedToTray_Click(object sender, RoutedEventArgs e)
    {
        _configService.Current.StartMinimizedToTray = ChkStartMinimizedToTray.IsChecked == true;
        _configService.Save();
    }

    private void ResponsiveGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is UniformGrid grid && e.NewSize.Width > 0 && double.IsFinite(e.NewSize.Width) &&
            double.TryParse(grid.Tag?.ToString(), out double minimum) && minimum > 0)
        {
            double scaledMin = minimum * Math.Max(1.0, _desktopFontScale);
            grid.Columns = Math.Clamp((int)(e.NewSize.Width / scaledMin), 1, 8);
        }
    }

    private void ResponsiveSplit_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is Grid grid)
            UpdateResponsiveSplit(grid);
    }

    private void BtnStepSlider_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string tag })
            return;
        string[] parts = tag.Split('|');
        if (parts.Length != 2 || !double.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out double delta))
            return;
        if (FindName(parts[0]) is Slider slider)
            slider.Value = Math.Clamp(slider.Value + delta, slider.Minimum, slider.Maximum);
    }

    private void BtnStepNumberBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string tag })
            return;
        string[] parts = tag.Split('|');
        if (parts.Length != 4 ||
            !int.TryParse(parts[1], out int delta) ||
            !int.TryParse(parts[2], out int min) ||
            !int.TryParse(parts[3], out int max))
            return;
        if (FindName(parts[0]) is System.Windows.Controls.TextBox box)
        {
            int current = int.TryParse(box.Text.Trim(), out int parsed) ? parsed : min;
            box.Text = Math.Clamp(current + delta, min, max).ToString();
        }
    }

    private void UpdateResponsiveSplit(Grid grid)
    {
        if (grid.ColumnDefinitions.Count < 3 || grid.RowDefinitions.Count < 2 || grid.Children.Count < 2)
            return;

        double minColWidth = double.TryParse(grid.Tag?.ToString(), out double parsed) && parsed > 0 ? parsed : 460;
        double available = grid.ActualWidth;
        double required = (minColWidth * 2 + 12) * Math.Max(1.0, _desktopFontScale);
        bool twoCols = available <= 0 || available >= required;

        var first = grid.Children[0] as FrameworkElement;
        var second = grid.Children[1] as FrameworkElement;
        if (first is null || second is null)
            return;

        if (twoCols)
        {
            grid.ColumnDefinitions[1].Width = new GridLength(12);
            grid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(first, 0);
            Grid.SetColumn(first, 0);
            Grid.SetColumnSpan(first, 1);
            Grid.SetRow(second, 0);
            Grid.SetColumn(second, 2);
            Grid.SetColumnSpan(second, 1);
            second.Margin = new Thickness(0);
        }
        else
        {
            grid.ColumnDefinitions[1].Width = new GridLength(0);
            grid.ColumnDefinitions[2].Width = new GridLength(0);
            Grid.SetRow(first, 0);
            Grid.SetColumn(first, 0);
            Grid.SetColumnSpan(first, 3);
            Grid.SetRow(second, 1);
            Grid.SetColumn(second, 0);
            Grid.SetColumnSpan(second, 3);
            second.Margin = new Thickness(0, 12, 0, 0);
        }
    }

    private void UpdateAllResponsiveSplits(DependencyObject root)
    {
        foreach (FrameworkElement el in EnumerateVisualElements(root))
        {
            if (el is Grid { ColumnDefinitions.Count: >= 3, RowDefinitions.Count: >= 2, Children.Count: >= 2 } splitGrid &&
                splitGrid.Tag is string tagStr && double.TryParse(tagStr, out _))
            {
                UpdateResponsiveSplit(splitGrid);
            }
            else if (el is UniformGrid uGrid && uGrid.ActualWidth > 0 &&
                     double.TryParse(uGrid.Tag?.ToString(), out double minW) && minW > 0)
            {
                uGrid.Columns = Math.Max(1, (int)(uGrid.ActualWidth / (minW * Math.Max(1.0, _desktopFontScale))));
            }
        }
    }

    private void NavigationActionsGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateNavigationActionsColumns();

    private void UpdateNavigationActionsColumns()
    {
        if (NavigationActionsGrid is null || NavigationActionsGrid.ActualWidth <= 0)
            return;

        double requiredWidth = 0;
        foreach (var button in NavigationActionsGrid.Children.OfType<System.Windows.Controls.Button>())
        {
            var label = new TextBlock
            {
                Text = button.Content as string ?? "",
                FontFamily = button.FontFamily,
                FontSize = button.FontSize,
                FontStretch = button.FontStretch,
                FontStyle = button.FontStyle,
                FontWeight = button.FontWeight
            };
            label.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            requiredWidth = Math.Max(requiredWidth, label.DesiredSize.Width + button.Padding.Left + button.Padding.Right +
                button.BorderThickness.Left + button.BorderThickness.Right + button.Margin.Left + button.Margin.Right);
        }
        double width = NavigationActionsGrid.ActualWidth;
        NavigationActionsGrid.Columns = width >= requiredWidth * 4 ? 4 : width >= requiredWidth * 2 ? 2 : 1;
    }

    private void RefreshHeaderModules(ShipState state)
    {
        var modules = HeaderTelemetry.Present(state, _configService.Current, _uiLanguage)
            .Where(module => module.Enabled).ToArray();
        if (HeaderModules.ItemsSource is not IReadOnlyList<HeaderModule> current || !current.SequenceEqual(modules))
            HeaderModules.ItemsSource = modules;
    }

    private void RefreshHeaderOptions()
    {
        LblHeaderModules.Text = DashboardTranslations.ForLanguage(_uiLanguage)["headerModules"];
        HeaderModuleOptions.Children.Clear();
        foreach (var module in HeaderTelemetry.Present(_fileWatcher.State, _configService.Current, _uiLanguage))
        {
            string label = module.Label;
            if (module.Id == "shield" && label.Length > 0)
            {
                var casing = UiCulture.TextInfo;
                label = casing.ToUpper(label[..1]) + casing.ToLower(label[1..]);
            }
            var check = new System.Windows.Controls.CheckBox
            {
                Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                Tag = module.Id,
                IsChecked = module.Enabled,
                Margin = new Thickness(0, 0, 16, 8),
                MaxWidth = Math.Max(0, HeaderModuleOptions.ActualWidth - 16),
                Foreground = (System.Windows.Media.Brush)FindResource("HudTextBrush")
            };
            check.Click += HeaderModule_Click;
            HeaderModuleOptions.Children.Add(check);
        }
    }

    private void HeaderModuleOptions_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        foreach (var check in HeaderModuleOptions.Children.OfType<System.Windows.Controls.CheckBox>())
            check.MaxWidth = Math.Max(0, e.NewSize.Width - check.Margin.Left - check.Margin.Right);
    }

    private void HeaderModule_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _configService.SetHeaderModules(HeaderModuleOptions.Children.OfType<System.Windows.Controls.CheckBox>()
                .Where(check => check.IsChecked == true).Select(check => (string)check.Tag));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            RefreshHeaderOptions();
            AppDiagnosticsLogger.Warn("HeaderModules", $"Failed to save header module preferences: {ex.Message}");
            SetStatusBarMessage($"⚠ {string.Format(DashboardTranslations.ForLanguage(_uiLanguage)["headerSaveError"], ex.Message)}");
        }
    }


    private async void PathsConfig_LostFocus(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Paths Config Save", async () =>
        {
            if (_suppressEvents || _configService is null)
                return;

            string journalFolder = TxtConfigJournalPath.Text.Trim();
            string bindingsFolder = TxtConfigBindingsPath.Text.Trim();
            string selectedBindsFile = string.Equals(TxtConfigSelectedBindsFile.Text, _displayedBindsFile, StringComparison.Ordinal)
                ? _configService.Current.SelectedBindsFile
                : TxtConfigSelectedBindsFile.Text.Trim();
            bool journalChanged = !string.Equals(_configService.Current.JournalFolderPath, journalFolder, StringComparison.OrdinalIgnoreCase);
            bool bindingsChanged =
                !string.Equals(_configService.Current.BindingsFolderPath, bindingsFolder, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(_configService.Current.SelectedBindsFile, selectedBindsFile, StringComparison.OrdinalIgnoreCase);

            if (!journalChanged && !bindingsChanged)
                return;

            _configService.Current.JournalFolderPath = journalFolder;
            _configService.Current.BindingsFolderPath = bindingsFolder;
            _configService.Current.SelectedBindsFile = selectedBindsFile;
            _configService.Save();
            _displayedBindsFile = null;
            if (bindingsChanged)
                _bindingsService.ReloadBindings();
            else
                UpdateBindingsProfileInfo();
            await _webServer.BroadcastStateAsync();
            SetStatusBarMessage($"✓ {SettingsTranslations.ForLanguage(_uiLanguage)["pathsSaved"]}");
        });

    private void ChkFocusGameWindow_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _configService is null)
            return;

        _configService.Current.FocusGameWindowOnInput = ChkFocusGameWindow.IsChecked == true;
        _configService.Save();
    }

    private void TxtProcessExitGraceSeconds_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents || _configService is null || TxtProcessExitGraceSeconds is null)
            return;

        if (!int.TryParse(TxtProcessExitGraceSeconds.Text.Trim(), out int exitGraceSeconds) ||
            exitGraceSeconds < 1 || exitGraceSeconds > 300 ||
            _configService.Current.GameProcessExitGraceSeconds == exitGraceSeconds)
            return;

        _configService.Current.GameProcessExitGraceSeconds = exitGraceSeconds;
        _configService.Save();
    }

    private async void AlertThreshold_TextChanged(object sender, TextChangedEventArgs e) =>
        await RunUiAsync("Alert Threshold Save", async () =>
        {
            if (_suppressEvents || _configService is null ||
                TxtFuelLowThreshold is null || TxtFuelCriticalThreshold is null ||
                TxtHullCriticalThreshold is null || TxtMissionExpiryWarningHours is null ||
                TxtMissionExpiryCriticalHours is null)
                return;

            if (!int.TryParse(TxtFuelLowThreshold.Text.Trim(), out int lowThreshold) ||
                !int.TryParse(TxtFuelCriticalThreshold.Text.Trim(), out int criticalThreshold) ||
                !int.TryParse(TxtHullCriticalThreshold.Text.Trim(), out int hullCriticalThreshold) ||
                !int.TryParse(TxtMissionExpiryWarningHours.Text.Trim(), out int missionWarningHours) ||
                !int.TryParse(TxtMissionExpiryCriticalHours.Text.Trim(), out int missionCriticalHours) ||
                lowThreshold is < 2 or > 100 ||
                criticalThreshold < 1 ||
                criticalThreshold >= lowThreshold ||
                hullCriticalThreshold is < 1 or > 99 ||
                missionWarningHours is < 2 or > 720 ||
                missionCriticalHours < 1 ||
                missionCriticalHours >= missionWarningHours)
                return;

            int cargoFullThreshold = TxtCargoFullThreshold is not null && int.TryParse(TxtCargoFullThreshold.Text.Trim(), out int parsedCargo)
                ? parsedCargo
                : _configService.Current.CargoFullThresholdPercent;
            int fsdHealthThreshold = TxtFsdHealthThreshold is not null && int.TryParse(TxtFsdHealthThreshold.Text.Trim(), out int parsedFsd)
                ? parsedFsd
                : _configService.Current.FsdHealthThresholdPercent;
            if (cargoFullThreshold is < 50 or > 100 || fsdHealthThreshold is < 20 or > 95)
                return;

            var cfg = _configService.Current;
            if (cfg.FuelLowThresholdPercent == lowThreshold &&
                cfg.FuelCriticalThresholdPercent == criticalThreshold &&
                cfg.HullCriticalThresholdPercent == hullCriticalThreshold &&
                cfg.MissionExpiryWarningHours == missionWarningHours &&
                cfg.MissionExpiryCriticalHours == missionCriticalHours &&
                cfg.CargoFullThresholdPercent == cargoFullThreshold &&
                cfg.FsdHealthThresholdPercent == fsdHealthThreshold)
                return;

            cfg.FuelLowThresholdPercent = lowThreshold;
            cfg.FuelCriticalThresholdPercent = criticalThreshold;
            cfg.HullCriticalThresholdPercent = hullCriticalThreshold;
            cfg.MissionExpiryWarningHours = missionWarningHours;
            cfg.MissionExpiryCriticalHours = missionCriticalHours;
            cfg.CargoFullThresholdPercent = cargoFullThreshold;
            cfg.FsdHealthThresholdPercent = fsdHealthThreshold;
            _configService.Save();
            SetStatusBarMessage($"✓ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["thresholdSaved"],
                lowThreshold, criticalThreshold, hullCriticalThreshold, missionWarningHours, missionCriticalHours)}");
            _fileWatcher.RefreshState();
            await _webServer.BroadcastStateAsync();
        });

    private void MaterialFilter_Changed(object sender, EventArgs e)
    {
        if (ReferenceEquals(sender, TxtMaterialSearch))
            DebounceSearch(ApplyMaterialFilters);
        else
            ApplyMaterialFilters();
    }


    // =========================================================================
    // Piper Neural TTS (Free local voices with automatic download)
    // =========================================================================

    private async void CmbSpeechEngine_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        await RunUiAsync("Speech Engine Change", async () =>
        {
            if (_suppressEvents || _configService is null) return;
            if (CmbSpeechEngine.SelectedValue is string engine)
            {
                _configService.Current.SpeechEngine = engine;
                _configService.Save();
                RefreshPiperVoicesUi();

                if (string.Equals(engine, "piper", StringComparison.OrdinalIgnoreCase) && !_piperTts.IsEngineInstalled())
                {
                    SetPiperButtonsEnabled(false);
                    try
                    {
                        var progress = new Progress<string>(SetStatusBarMessage);
                        var (_, msg) = await _piperTts.EnsureEngineInstalledAsync(progress);
                        RefreshPiperVoicesUi();
                        SetStatusBarMessage(msg);
                    }
                    finally
                    {
                        SetPiperButtonsEnabled(true);
                    }
                }
            }
        });

    private void CmbPiperVoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || _configService is null) return;
        if (CmbPiperVoice.SelectedValue is string voiceId)
        {
            _configService.Current.PiperVoiceId = voiceId;
            _configService.Save();
        }
    }

    private void RefreshPiperVoicesUi()
    {
        if (PiperVoicePanel is null || CmbPiperVoice is null || _piperTts is null)
            return;

        bool isPiper = string.Equals(
            CmbSpeechEngine?.SelectedValue as string ?? _configService.Current.SpeechEngine,
            "piper",
            StringComparison.OrdinalIgnoreCase);
        PiperVoicePanel.Visibility = isPiper ? Visibility.Visible : Visibility.Collapsed;
        if (SapiVoiceRow is not null)
            SapiVoiceRow.Visibility = isPiper ? Visibility.Collapsed : Visibility.Visible;
        if (isPiper)
            ScheduleDesktopFontScale(PiperVoicePanel);
        else if (SapiVoiceRow is not null)
            ScheduleDesktopFontScale(SapiVoiceRow);

        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        var options = new List<FilterOption> { new("auto", text["piperVoiceAuto"]) };
        foreach (var v in PiperTtsService.Catalog)
        {
            string badge = _piperTts.IsVoiceInstalled(v.Id) ? "✓ " : "⬇ ";
            options.Add(new FilterOption(v.Id, $"{badge}{v.DisplayName}"));
        }

        string selected = string.IsNullOrWhiteSpace(_configService.Current.PiperVoiceId)
            ? "auto"
            : _configService.Current.PiperVoiceId;
        _suppressEvents = true;
        CmbPiperVoice.ItemsSource = options;
        CmbPiperVoice.SelectedValue = options.Any(o => o.Key == selected) ? selected : "auto";
        _suppressEvents = false;
    }

    private async void BtnDownloadPiperVoice_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Download Piper Voice", async () =>
        {
            SetPiperButtonsEnabled(false);
            try
            {
                var progress = new Progress<string>(SetStatusBarMessage);
                string voiceId = CmbPiperVoice.SelectedValue as string ?? "auto";
                var (_, msg) = await _piperTts.DownloadVoiceAsync(voiceId, _uiLanguage, progress);
                RefreshPiperVoicesUi();
                SetStatusBarMessage(msg);
            }
            finally
            {
                SetPiperButtonsEnabled(true);
            }
        });

    private async void BtnDownloadPiperPack_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Download Piper Voice Pack", async () =>
        {
            SetPiperButtonsEnabled(false);
            try
            {
                var progress = new Progress<string>(SetStatusBarMessage);
                var (_, msg) = await _piperTts.DownloadAllSixLanguagesPackAsync(progress);
                RefreshPiperVoicesUi();
                SetStatusBarMessage(msg);
            }
            finally
            {
                SetPiperButtonsEnabled(true);
            }
        });

    private async void BtnTestPiperVoice_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Test Piper Voice", async () =>
        {
            string voiceId = CmbPiperVoice.SelectedValue as string ?? _configService.Current.PiperVoiceId;
            var resolved = _piperTts.ResolveVoice(voiceId, _uiLanguage);
            if (!_piperTts.IsEngineInstalled())
            {
                SetStatusBarMessage("⚠ Motor Piper no instalado. Pulsa «Descargar voz» o «Pack 6 idiomas».");
                return;
            }
            if (resolved is null || !_piperTts.IsVoiceInstalled(resolved.Id))
            {
                SetStatusBarMessage($"⚠ La voz seleccionada ({resolved?.DisplayName ?? voiceId}) no está descargada. Pulsa «Descargar voz».");
                return;
            }

            SetPiperButtonsEnabled(false);
            BtnTestPiperVoice.IsEnabled = false;
            SetStatusBarMessage($"Probando voz Piper ({resolved.DisplayName})...");

            try
            {
                int currentRate = SldSpeechRate is not null
                    ? Math.Clamp((int)SldSpeechRate.Value, -5, 5)
                    : Math.Clamp(_configService.Current.SpeechRate, -5, 5);
                string sample = AlertControlTranslations.ForLanguage(_uiLanguage)["speechTest"];
                byte[]? wav = await _piperTts.TrySynthesizeWavAsync(
                    sample,
                    resolved.Id,
                    _uiLanguage,
                    currentRate,
                    System.Threading.CancellationToken.None);

                if (wav is not { Length: > 44 })
                {
                    string err = string.IsNullOrWhiteSpace(_piperTts.LastError)
                        ? "Piper no generó audio."
                        : _piperTts.LastError;
                    SetStatusBarMessage($"⚠ {err}");
                    return;
                }

                SetStatusBarMessage($"▶ Reproduciendo Piper ({resolved.DisplayName})...");
                await Task.Run(() =>
                {
                    using var ms = new MemoryStream(wav);
                    using var reader = new NAudio.Wave.WaveFileReader(ms);
                    using var output = AudioPlaybackHelper.CreateOutputPlayer(latencyMs: 80);
                    using var done = new System.Threading.ManualResetEventSlim(false);
                    output.PlaybackStopped += (_, _) => done.Set();
                    output.Init(reader);
                    output.Play();
                    done.Wait(TimeSpan.FromSeconds(15));
                });
                SetStatusBarMessage($"✓ Piper ({resolved.DisplayName})");
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("PiperTts", $"Failed to play Piper voice sample: {ex.Message}");
                SetStatusBarMessage($"⚠ Error al reproducir Piper: {ex.Message}");
            }
            finally
            {
                BtnTestPiperVoice.IsEnabled = true;
                SetPiperButtonsEnabled(true);
            }
        });

    private void SetPiperButtonsEnabled(bool enabled)
    {
        BtnDownloadPiperVoice.IsEnabled = enabled;
        BtnDownloadPiperPack.IsEnabled = enabled;
    }
}
