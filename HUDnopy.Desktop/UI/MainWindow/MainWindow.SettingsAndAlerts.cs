// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/MainWindow/MainWindow.SettingsAndAlerts.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Settings persistence, alert thresholds, sound libraries, themes, and Piper/SAPI TTS controls.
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
/// Settings persistence, alert thresholds, sound libraries, themes, and Piper/SAPI TTS controls.
/// </summary>
public partial class MainWindow
{
    private string _alertSearchText = string.Empty;
    private string? _alertBannerTopId;
    private bool _isPreviewingAlertBanner;
    private System.Windows.Threading.DispatcherTimer? _alertBannerPreviewTimer;
    private readonly HashSet<string> _expandedAlertDescriptions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expandedAlertVisualStyles = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expandedAlertSoundProfiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FrameworkElement> _alertVisualRowControls = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FrameworkElement> _alertSoundRowControls = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (TextBlock HeaderLabel, string Title, string[] Ids)> _alertCategoryHeaders = new(StringComparer.OrdinalIgnoreCase);

    private void ApplyAlertToolbarLocalization(IReadOnlyDictionary<string, string> text)
    {
        if (_settingsView is not { } sv) return;
        if (sv.LblCargoFullThreshold is not null) sv.LblCargoFullThreshold.Text = text["cargoFullThreshold"];
        if (sv.LblFsdHealthThreshold is not null) sv.LblFsdHealthThreshold.Text = text["fsdHealthThreshold"];
        if (sv.LblHighGravityThreshold is not null) sv.LblHighGravityThreshold.Text = text["highGravityThreshold"];
        if (sv.LblAlertToastDuration is not null) sv.LblAlertToastDuration.Text = text["toastDurationTitle"];
        if (sv.ChkSuppressInfoAlertsInCombat is not null) sv.ChkSuppressInfoAlertsInCombat.Content = text["suppressInfoCombat"];
        if (BtnDismissAlertBanner is not null)
        {
            BtnDismissAlertBanner.ToolTip = text["dismissBannerTip"];
            System.Windows.Automation.AutomationProperties.SetName(BtnDismissAlertBanner, text["dismissBannerTip"]);
        }

        if (sv.LblAlertPreset is not null) sv.LblAlertPreset.Text = text["presetLabel"];
        if (sv.BtnApplyAlertPreset is not null) sv.BtnApplyAlertPreset.Content = text["applyPreset"];
        if (sv.TxtAlertSearch is not null) sv.TxtAlertSearch.ToolTip = text["searchPlaceholder"];

        bool prevSuppress = _suppressEvents;
        _suppressEvents = true;
        try
        {
            if (sv.CmbAlertPreset is not null)
            {
                string selectedPreset = sv.CmbAlertPreset.SelectedValue as string ?? "critical";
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
                sv.CmbAlertPreset.ItemsSource = presets;
                sv.CmbAlertPreset.SelectedValue = selectedPreset;
                SizeComboBoxToLongestItem(sv.CmbAlertPreset, presets.Select(p => p.Label));
            }
        }
        finally
        {
            _suppressEvents = prevSuppress;
        }
    }

    private void BuildAlertSettingsGrid()
    {
        if (_settingsView is not { } sv) return;
        var text = AlertControlTranslations.ForLanguage(_uiLanguage);
        ApplyAlertToolbarLocalization(text);
        _alertVisualRowControls.Clear();
        _alertSoundRowControls.Clear();
        _alertCategoryHeaders.Clear();

        var visualStyleOptions = new FilterOption[]
        {
            new("popup", text["visualStylePopup"]),
            new("banner", text["visualStyleBanner"])
        };

        var soundProfiles = _alertSoundService.GetProfilesForLanguage(_uiLanguage).ToList();

        sv.AlertSettingsGrid.Children.Clear();

        var allDefinitions = AlertDefinitions.ForLanguage(_uiLanguage);
        var categories = new (string Key, HashSet<string> Ids)[]
        {
            ("catSurvival", new(StringComparer.OrdinalIgnoreCase) { "fuel-low", "fuel-critical", "overheating", "emergency-drop", "heat-damage", "hull-critical", "shields-down", "cockpit-breach", "fsd-health-low", "ship-integrity-wear", "module-damage", "afmu-repairs" }),
            ("catCombat", new(StringComparer.OrdinalIgnoreCase) { "interdiction", "danger", "under-attack", "pip-advisor", "thargoid-contact", "hostile-system", "shields-restored", "target-shields-down", "target-massacre", "target-known-pilot", "fighter-srv-damage", "combat-gear-reminder", "ship-scanned", "wanted-target", "crime-committed", "notoriety-increase" }),
            ("catNavigation", new(StringComparer.OrdinalIgnoreCase) { "jump-arrival", "copilot-safety", "scoopable-star", "route-fuel", "route-complete", "jet-cone-boost", "fuel-scoop-full", "supercruise-assist-off", "high-gravity", "sco-warning", "silent-running", "flight-assist-off" }),
            ("catExploration", new(StringComparer.OrdinalIgnoreCase) { "exploration-activity", "first-discovery", "high-value-body", "exploration-anomaly", "hge-candidate", "exobio-sample-ready", "exobio-radius-reentry", "surface-touchdown", "srv-copilot", "odyssey-vitals", "odyssey-temp-warn", "odyssey-combat-alert" }),
            ("catMining", new(StringComparer.OrdinalIgnoreCase) { "cargo-activity", "cargo-full", "limpets-reminder", "mining-prospect", "mining-hotspot", "wishlist-material", "material-full", "synthesis-complete" }),
            ("catDockingCarrier", new(StringComparer.OrdinalIgnoreCase) { "docking", "docking-pad", "docking-denied", "carrier-activity", "carrier-jump-countdown", "carrier-tritium-low" }),
            ("catOperations", new(StringComparer.OrdinalIgnoreCase) { "mission-activity", "mission-expiry", "mission-redirected", "passenger-alert", "bounty-reward", "community-goal-update", "rank-promotion", "transfer-complete", "player-message", "external-service-error", "galnet-news", "plugin-alert", "bgs-watchlist-change", "outfitting-match", "rebuy-risk", "bulk-sales-tax" })
        };

        string query = _alertSearchText.Trim();
        bool isSearching = !string.IsNullOrEmpty(query);
        var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var orderedGroups = new List<(string CategoryKey, List<AlertDefinition> Items)>();
        foreach (var (catKey, ids) in categories)
        {
            var items = allDefinitions
                .Where(d => ids.Contains(d.Id))
                .Where(d => !isSearching ||
                            d.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            d.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var item in allDefinitions.Where(d => ids.Contains(d.Id))) placed.Add(item.Id);
            if (items.Count > 0)
                orderedGroups.Add((catKey, items));
        }
        var remaining = allDefinitions
            .Where(d => !placed.Contains(d.Id))
            .Where(d => !isSearching ||
                        d.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        d.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (remaining.Count > 0)
        {
            int opsIdx = orderedGroups.FindIndex(static g => string.Equals(g.CategoryKey, "catOperations", StringComparison.Ordinal));
            if (opsIdx >= 0)
                orderedGroups[opsIdx].Items.AddRange(remaining);
            else
                orderedGroups.Add(("catOperations", remaining));
        }

        if (orderedGroups.Count == 0)
        {
            var emptyText = new TextBlock
            {
                Text = "🔍 —",
                FontSize = 13,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Margin = new Thickness(0, 14, 0, 6)
            };
            emptyText.SetResourceReference(TextBlock.ForegroundProperty, "HudMutedBrush");
            sv.AlertSettingsGrid.Children.Add(emptyText);
            return;
        }

        string? savedExpandedPanel = null;
        _configService.Current.SettingsExpandedPanels?.TryGetValue("ConfigAlertsSection", out savedExpandedPanel);

        bool prevRestoring = _restoringSettingsAccordion;
        _restoringSettingsAccordion = true;
        try
        {
            for (int groupIdx = 0; groupIdx < orderedGroups.Count; groupIdx++)
            {
                var (categoryKey, items) = orderedGroups[groupIdx];
                string[] groupIds = items.Select(i => i.Id).ToArray();
                int activeCount = CountActiveAlerts(groupIds);
                string catTitleText = text.TryGetValue(categoryKey, out string? catTitle) ? catTitle : categoryKey;
                string expanderName = $"ExpAlertCat_{categoryKey}";

                var headerLabel = new TextBlock
                {
                    Text = $"{catTitleText} ({activeCount}/{groupIds.Length})",
                    FontWeight = FontWeights.Bold,
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap
                };
                headerLabel.SetResourceReference(TextBlock.ForegroundProperty, "HudAccentBrush");
                _alertCategoryHeaders[categoryKey] = (headerLabel, catTitleText, groupIds);

                var expanderContent = new StackPanel { Margin = new Thickness(0, 8, 0, 2) };

                // Category-wide bulk toggles bar (touch-friendly)
                var bulkBar = new Border
                {
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(10, 4, 10, 4),
                    Margin = new Thickness(0, 0, 0, 8)
                };
                bulkBar.SetResourceReference(Border.BackgroundProperty, "HudPanelAltBrush");
                bulkBar.SetResourceReference(Border.BorderBrushProperty, "HudBorderBrush");
                var bulkWrap = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
                bulkWrap.Children.Add(CreateCategoryChannelToggle(groupIds, "VisualEnabled", $"👁 {text["visual"]}", text["categoryToggleTip"]));
                bulkWrap.Children.Add(CreateCategoryChannelToggle(groupIds, "SoundEnabled", $"🔊 {text["sound"]}", text["categoryToggleTip"]));
                bulkWrap.Children.Add(CreateCategoryChannelToggle(groupIds, "VoiceEnabled", $"🗣 {text["voice"]}", text["categoryToggleTip"]));
                bulkBar.Child = bulkWrap;
                expanderContent.Children.Add(bulkBar);

                // Touch-friendly alert cards (zero horizontal scrolling)
                for (int i = 0; i < items.Count; i++)
                {
                    var definition = items[i];
                    var preference = GetOrCreateAlertPreference(definition.Id);
                    bool descOpen = _expandedAlertDescriptions.Contains(definition.Id);

                    var card = new Border
                    {
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(10, 6, 10, 6),
                        Margin = new Thickness(0, 0, 0, i == items.Count - 1 ? 0 : 6)
                    };
                    card.SetResourceReference(Border.BackgroundProperty, (i % 2 == 0) ? "HudPanelBrush" : "HudPanelAltBrush");
                    card.SetResourceReference(Border.BorderBrushProperty, "HudBorderBrush");
                    var cardStack = new StackPanel();

                    // Single-line header: Info + Alert Title on the left, Touch Channel Controls on the right
                    var mainRow = new DockPanel { LastChildFill = true };

                    var channelsWrap = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
                    DockPanel.SetDock(channelsWrap, Dock.Right);

                    // Visual channel: checkbox toggles enabled; clicking "👁 Visual" expands/collapses [Popup/Banner + ▶] (hidden by default)
                    var visualGroup = new WrapPanel
                    {
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 12, 0)
                    };
                    var visualCheckbox = CreateAlertChannelCheckbox(
                        definition.Id, "VisualEnabled", preference.VisualEnabled, text["visualTooltip"]);
                    visualGroup.Children.Add(visualCheckbox);

                    var visualStyleCombo = new System.Windows.Controls.ComboBox
                    {
                        ItemsSource = visualStyleOptions,
                        DisplayMemberPath = nameof(FilterOption.Label),
                        SelectedValuePath = nameof(FilterOption.Key),
                        SelectedValue = AlertChannelPreferences.NormalizeVisualStyle(preference.VisualStyle),
                        Tag = new AlertPreferenceTag(definition.Id, "VisualStyle"),
                        ToolTip = text["visualStyleTooltip"],
                        MinWidth = 104,
                        MinHeight = 38,
                        MaxWidth = 145,
                        Margin = new Thickness(4, 0, 4, 0),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    visualStyleCombo.SelectionChanged += AlertVisualStyle_SelectionChanged;

                    var visualPreviewBtn = CreateAlertPreviewButton(
                        definition, text["visualPreview"], string.Format(text["testVisual"], definition.Name),
                        PreviewAlertVisual_Click);

                    bool visualExpanded = _expandedAlertVisualStyles.Contains(definition.Id);
                    var visualExtras = new WrapPanel
                    {
                        VerticalAlignment = VerticalAlignment.Center,
                        Visibility = visualExpanded ? Visibility.Visible : Visibility.Collapsed
                    };
                    visualExtras.Children.Add(visualStyleCombo);
                    visualExtras.Children.Add(visualPreviewBtn);
                    _alertVisualRowControls[definition.Id] = visualExtras;

                    var visualLabelBtn = CreateAlertChannelLabelButton($"👁 {text["visual"]}", text["visualStyleTooltip"]);
                    visualLabelBtn.Click += (_, _) =>
                    {
                        bool show = visualExtras.Visibility != Visibility.Visible;
                        visualExtras.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                        if (show) _expandedAlertVisualStyles.Add(definition.Id);
                        else _expandedAlertVisualStyles.Remove(definition.Id);
                    };

                    visualGroup.Children.Add(visualLabelBtn);
                    visualGroup.Children.Add(visualExtras);
                    channelsWrap.Children.Add(visualGroup);

                    // Voice channel: checkbox square toggles enabled; clicking "🗣 Voice" text does NOT toggle the switch
                    var voiceGroup = new StackPanel
                    {
                        Orientation = System.Windows.Controls.Orientation.Horizontal,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 12, 0)
                    };
                    voiceGroup.Children.Add(CreateAlertChannelCheckbox(
                        definition.Id, "VoiceEnabled", preference.VoiceEnabled, text["voiceTooltip"]));
                    var voiceTextBlock = new TextBlock
                    {
                        Text = $"🗣 {text["voice"]}",
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(2, 0, 4, 0)
                    };
                    voiceTextBlock.SetResourceReference(TextBlock.ForegroundProperty, "HudTextBrush");
                    voiceGroup.Children.Add(voiceTextBlock);
                    voiceGroup.Children.Add(CreateAlertPreviewButton(
                        definition, text["voicePreview"], string.Format(text["testVoice"], definition.Name),
                        PreviewAlertVoice_Click));
                    channelsWrap.Children.Add(voiceGroup);

                    // Sound channel: checkbox toggles enabled; clicking "🔊 Sound" expands/collapses [Tone + ▶]
                    var soundGroup = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
                    var soundCheckbox = CreateAlertChannelCheckbox(
                        definition.Id, "SoundEnabled", preference.SoundEnabled, text["soundTooltip"]);
                    soundGroup.Children.Add(soundCheckbox);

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
                        MinWidth = 145,
                        MinHeight = 38,
                        MaxWidth = 220,
                        Margin = new Thickness(4, 0, 4, 0),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    soundProfile.SelectionChanged += AlertSoundProfile_SelectionChanged;

                    var previewButton = CreateAlertPreviewButton(
                        new AlertSoundPreviewTag(definition.Id, soundProfile),
                        text["soundPreview"],
                        string.Format(text["testSound"], definition.Name),
                        PreviewAlertSound_Click);

                    bool soundExpanded = preference.SoundEnabled || _expandedAlertSoundProfiles.Contains(definition.Id);
                    var soundExtras = new WrapPanel
                    {
                        VerticalAlignment = VerticalAlignment.Center,
                        Visibility = soundExpanded ? Visibility.Visible : Visibility.Collapsed
                    };
                    soundExtras.Children.Add(soundProfile);
                    soundExtras.Children.Add(previewButton);
                    _alertSoundRowControls[definition.Id] = soundExtras;

                    var soundLabelBtn = CreateAlertChannelLabelButton($"🔊 {text["sound"]}", text["profileTooltip"]);
                    soundLabelBtn.Click += (_, _) =>
                    {
                        bool show = soundExtras.Visibility != Visibility.Visible;
                        soundExtras.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                        if (show) _expandedAlertSoundProfiles.Add(definition.Id);
                        else _expandedAlertSoundProfiles.Remove(definition.Id);
                    };

                    soundGroup.Children.Add(soundLabelBtn);
                    soundGroup.Children.Add(soundExtras);
                    channelsWrap.Children.Add(soundGroup);

                    var description = new TextBlock
                    {
                        Text = definition.Description,
                        Language = System.Windows.Markup.XmlLanguage.GetLanguage(_uiLanguage),
                        FontSize = 11.5,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(46, 4, 0, 2),
                        Visibility = descOpen ? Visibility.Visible : Visibility.Collapsed
                    };
                    description.SetResourceReference(TextBlock.ForegroundProperty, "HudMutedBrush");
                    var infoButton = new System.Windows.Controls.Button
                    {
                        Content = "ⓘ",
                        Tag = definition.Id,
                        FontFamily = new System.Windows.Media.FontFamily("Segoe UI Symbol"),
                        MinWidth = 38,
                        MinHeight = 38,
                        Padding = new Thickness(6),
                        Margin = new Thickness(0, 0, 8, 0),
                        ToolTip = text[descOpen ? "hideInfo" : "showInfo"]
                    };
                    infoButton.SetResourceReference(StyleProperty, "HudIconButtonStyle");
                    System.Windows.Automation.AutomationProperties.SetName(infoButton,
                        string.Format(text[descOpen ? "hideInfoName" : "showInfoName"], definition.Name));
                    infoButton.Click += (_, _) =>
                    {
                        bool show = description.Visibility != Visibility.Visible;
                        description.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                        if (show) _expandedAlertDescriptions.Add(definition.Id);
                        else _expandedAlertDescriptions.Remove(definition.Id);
                        infoButton.ToolTip = text[show ? "hideInfo" : "showInfo"];
                        System.Windows.Automation.AutomationProperties.SetName(infoButton,
                            string.Format(text[show ? "hideInfoName" : "showInfoName"], definition.Name));
                    };

                    var titleDock = new DockPanel { Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
                    DockPanel.SetDock(infoButton, Dock.Left);
                    titleDock.Children.Add(infoButton);
                    var defTitleBlock = new TextBlock
                    {
                        Text = definition.Name,
                        Language = System.Windows.Markup.XmlLanguage.GetLanguage(_uiLanguage),
                        FontWeight = FontWeights.Bold,
                        TextWrapping = TextWrapping.Wrap,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    defTitleBlock.SetResourceReference(TextBlock.ForegroundProperty, "HudTextBrush");
                    titleDock.Children.Add(defTitleBlock);

                    mainRow.Children.Add(channelsWrap);
                    mainRow.Children.Add(titleDock);

                    cardStack.Children.Add(mainRow);
                    cardStack.Children.Add(description);
                    card.Child = cardStack;
                    expanderContent.Children.Add(card);
                }

                var expander = new System.Windows.Controls.Expander
                {
                    Name = expanderName,
                    Header = headerLabel,
                    Content = expanderContent,
                    IsExpanded = isSearching || string.Equals(savedExpandedPanel, expanderName, StringComparison.Ordinal)
                };
                expander.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "HudAccentBrush");

                var catBorder = new Border
                {
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(10, 8, 10, 8),
                    Margin = new Thickness(0, 0, 0, groupIdx == orderedGroups.Count - 1 ? 0 : 10),
                    Child = expander
                };
                catBorder.SetResourceReference(Border.BackgroundProperty, "HudPanelAltBrush");
                catBorder.SetResourceReference(Border.BorderBrushProperty, "HudBorderBrush");
                sv.AlertSettingsGrid.Children.Add(catBorder);
            }
        }
        finally
        {
            _restoringSettingsAccordion = prevRestoring;
        }

        ScheduleDesktopFontScale(sv.AlertSettingsGrid);
    }

    private AlertChannelPreferences GetOrCreateAlertPreference(string alertId)
    {
        lock (ConfigService.StateSyncRoot)
        {
            var prefs = _configService.Current.AlertPreferences ??= new Dictionary<string, AlertChannelPreferences>(StringComparer.OrdinalIgnoreCase);
            if (!prefs.TryGetValue(alertId, out var pref))
            {
                pref = new AlertChannelPreferences();
                prefs[alertId] = pref;
            }
            return pref;
        }
    }

    private int CountActiveAlerts(IEnumerable<string> alertIds)
    {
        lock (ConfigService.StateSyncRoot)
        {
            var prefs = _configService.Current.AlertPreferences;
            if (prefs is null) return 0;
            return alertIds.Count(id => prefs.TryGetValue(id, out var p) && (p.VisualEnabled || p.SoundEnabled || p.VoiceEnabled));
        }
    }

    private void RefreshAlertCategoryHeaderCounts()
    {
        foreach (var (_, entry) in _alertCategoryHeaders)
        {
            int activeCount = CountActiveAlerts(entry.Ids);
            entry.HeaderLabel.Text = $"{entry.Title} ({activeCount}/{entry.Ids.Length})";
        }
    }

    private System.Windows.Controls.CheckBox CreateCategoryChannelToggle(string[] alertIds, string channel, string label, string tooltip)
    {
        bool allOn;
        lock (ConfigService.StateSyncRoot)
        {
            var prefs = _configService.Current.AlertPreferences;
            allOn = prefs is not null && alertIds.All(id => prefs.TryGetValue(id, out var p) && channel switch
            {
                "VisualEnabled" => p.VisualEnabled,
                "SoundEnabled" => p.SoundEnabled,
                _ => p.VoiceEnabled
            });
        }
        var checkBox = new System.Windows.Controls.CheckBox
        {
            Content = label,
            IsChecked = allOn,
            MinWidth = 38,
            MinHeight = 38,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 16, 0),
            ToolTip = tooltip
        };
        checkBox.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "HudMutedBrush");
        checkBox.Click += (_, _) =>
        {
            bool enable = checkBox.IsChecked == true;
            lock (ConfigService.StateSyncRoot)
            {
                foreach (string id in alertIds)
                {
                    var pref = GetOrCreateAlertPreference(id);
                    switch (channel)
                    {
                        case "VisualEnabled": pref.VisualEnabled = enable; break;
                        case "SoundEnabled": pref.SoundEnabled = enable; break;
                        case "VoiceEnabled": pref.VoiceEnabled = enable; break;
                    }
                }
            }
            TrySaveConfig("Alert Category Toggle");
            BuildAlertSettingsGrid();
            if (channel == "VisualEnabled")
                RefreshAlertsUi();
            ObserveBackgroundTask("Alert Category Broadcast", _webServer.BroadcastStateAsync());
        };
        return checkBox;
    }

    private System.Windows.Controls.Button CreateAlertChannelLabelButton(string content, string tooltip)
    {
        var button = new System.Windows.Controls.Button
        {
            Content = content,
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            MinHeight = 38,
            Padding = new Thickness(4, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = tooltip
        };
        button.SetResourceReference(StyleProperty, "HudIconButtonStyle");
        button.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "HudTextBrush");
        return button;
    }

    private void ApplyAlertVisualRowVisualState(string alertId, bool visualEnabled)
    {
        if (!visualEnabled)
            _expandedAlertVisualStyles.Remove(alertId);
        if (!_alertVisualRowControls.TryGetValue(alertId, out var extras))
            return;
        extras.Visibility = visualEnabled && _expandedAlertVisualStyles.Contains(alertId)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ApplyAlertSoundRowVisualState(string alertId, bool soundEnabled)
    {
        if (soundEnabled)
            _expandedAlertSoundProfiles.Add(alertId);
        else
            _expandedAlertSoundProfiles.Remove(alertId);
        if (!_alertSoundRowControls.TryGetValue(alertId, out var extras))
            return;
        extras.Visibility = soundEnabled ? Visibility.Visible : Visibility.Collapsed;
    }

    private System.Windows.Controls.Button CreateAlertPreviewButton(
        object tag, string tooltip, string accessibleName, RoutedEventHandler click, string content = "▶")
    {
        var button = new System.Windows.Controls.Button
        {
            Content = content,
            Padding = new Thickness(6),
            Margin = new Thickness(4, 0, 0, 0),
            MinWidth = 38,
            MinHeight = 38,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Tag = tag,
            ToolTip = tooltip
        };
        button.SetResourceReference(StyleProperty, "HudIconButtonStyle");
        System.Windows.Automation.AutomationProperties.SetName(button, accessibleName);
        button.Click += click;
        return button;
    }

    private System.Windows.Controls.CheckBox CreateAlertChannelCheckbox(string alertId, string channel, bool isChecked, string tooltip)
    {
        var checkBox = new System.Windows.Controls.CheckBox
        {
            IsChecked = isChecked,
            MinWidth = 38,
            MinHeight = 38,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = System.Windows.HorizontalAlignment.Center,
            Tag = new AlertPreferenceTag(alertId, channel),
            ToolTip = tooltip,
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

        bool visualChanged = false;
        bool visualEnabled = false;
        bool soundEnabled = false;
        lock (ConfigService.StateSyncRoot)
        {
            var preference = GetOrCreateAlertPreference(tag.AlertId);
            switch (tag.Channel)
            {
                case "VisualEnabled":
                    preference.VisualEnabled = checkBox.IsChecked == true;
                    visualEnabled = preference.VisualEnabled;
                    visualChanged = true;
                    break;
                case "SoundEnabled":
                    preference.SoundEnabled = checkBox.IsChecked == true;
                    soundEnabled = preference.SoundEnabled;
                    break;
                case "VoiceEnabled":
                    preference.VoiceEnabled = checkBox.IsChecked == true;
                    break;
            }
        }

        if (tag.Channel == "VisualEnabled")
            ApplyAlertVisualRowVisualState(tag.AlertId, visualEnabled);
        else if (tag.Channel == "SoundEnabled")
            ApplyAlertSoundRowVisualState(tag.AlertId, soundEnabled);

        TrySaveConfig("Alert Preference");
        RefreshAlertCategoryHeaderCounts();
        if (visualChanged)
            RefreshAlertsUi();
        ObserveBackgroundTask("Alert Preference Broadcast", _webServer.BroadcastStateAsync());
    }

    private void AlertVisualStyle_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || sender is not System.Windows.Controls.ComboBox
            { Tag: AlertPreferenceTag tag, SelectedValue: string style })
            return;

        lock (ConfigService.StateSyncRoot)
        {
            var preference = GetOrCreateAlertPreference(tag.AlertId);
            preference.VisualStyle = AlertChannelPreferences.NormalizeVisualStyle(style);
        }
        TrySaveConfig("Alert Visual Style");
        RefreshAlertsUi();
        ObserveBackgroundTask("Alert Visual Style Broadcast", _webServer.BroadcastStateAsync());
    }

    private void AlertSoundProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || sender is not System.Windows.Controls.ComboBox
            { Tag: AlertPreferenceTag tag, SelectedValue: string profile } selector)
            return;

        var preference = GetOrCreateAlertPreference(tag.AlertId);
        string previous = preference.SoundProfile;
        lock (ConfigService.StateSyncRoot)
            preference.SoundProfile = profile;
        try
        {
            _configService.SaveChecked();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
        {
            lock (ConfigService.StateSyncRoot)
                preference.SoundProfile = previous;
            bool prevSuppress = _suppressEvents;
            _suppressEvents = true;
            try { selector.SelectedValue = previous; }
            finally { _suppressEvents = prevSuppress; }
            AppDiagnosticsLogger.Warn("AlertSound", $"Failed to save alert sound profile: {ex.Message}");
            string err = string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["soundDirError"], AppDiagnosticsLogger.SanitizeText(ex.Message));
            SetStatusBarMessage($"⚠ {err}");
        }
    }

    private void RefreshSoundDirectories()
    {
        if (_settingsView is not { } sv) return;
        lock (ConfigService.StateSyncRoot)
        {
            sv.LstSoundDirectories.ItemsSource = _configService.Current.AlertSoundDirectories.ToArray();
        }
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

    internal void BtnAddSoundDirectory_Click(object sender, RoutedEventArgs e)
    {
        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = text["soundDirBrowse"] };
        if (dialog.ShowDialog(this) != true)
            return;
        string directory = Path.GetFullPath(dialog.FolderName);
        List<string> updatedDirs;
        lock (ConfigService.StateSyncRoot)
        {
            if (_configService.Current.AlertSoundDirectories.Contains(directory, StringComparer.OrdinalIgnoreCase))
            {
                SetStatusBarMessage($"⚠ {text["soundDirDuplicate"]}");
                return;
            }
            updatedDirs = _configService.Current.AlertSoundDirectories.Append(directory).ToList();
        }
        SaveSoundDirectories(updatedDirs);
    }

    internal void BtnRemoveSoundDirectory_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (sv.LstSoundDirectories.SelectedItem is not string directory)
        {
            string msg = SettingsTranslations.ForLanguage(_uiLanguage)["soundDirSelect"];
            SetStatusBarMessage($"⚠ {msg}");
            return;
        }
        List<string> updatedDirs;
        lock (ConfigService.StateSyncRoot)
        {
            updatedDirs = _configService.Current.AlertSoundDirectories
                .Where(item => !string.Equals(item, directory, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        SaveSoundDirectories(updatedDirs);
    }

    private void SaveSoundDirectories(IEnumerable<string> directories)
    {
        try
        {
            _configService.SetAlertSoundDirectories(directories);
            ReloadSoundDirectories();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException or ArgumentException or NotSupportedException)
        {
            AppDiagnosticsLogger.Warn("AlertSound", $"Failed to save alert sound directories: {ex.Message}");
            string err = string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["soundDirError"], AppDiagnosticsLogger.SanitizeText(ex.Message));
            SetStatusBarMessage($"⚠ {err}");
        }
    }

    internal void BtnRefreshSoundDirectories_Click(object sender, RoutedEventArgs e) => ReloadSoundDirectories();

    private void ReloadSoundDirectories()
    {
        _alertSoundService.ReloadProfiles();
        RefreshSoundDirectories();
        BuildAlertSettingsGrid();
    }

    private async Task LoadAlertSpeechVoicesAsync(string selectedVoice)
    {
        if (_settingsView is { } svPre)
        {
            svPre.CmbAlertVoice.IsEnabled = false;
            svPre.TxtAlertVoiceStatus.Text = SettingsTranslations.ForLanguage(_uiLanguage)["searchingVoices"];
        }
        _installedVoiceNames = await Task.Run(_alertSpeechService.GetInstalledVoiceNames);
        if (_isExplicitExit || Dispatcher.HasShutdownStarted)
            return;
        ApplySpeechVoiceOptions(_configService.Current.SpeechVoiceName ?? selectedVoice);
    }

    private void ApplySpeechVoiceOptions(string selectedVoice)
    {
        if (_installedVoiceNames is null || _settingsView is not { } sv)
            return;
        var installedVoices = _installedVoiceNames;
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
            sv.CmbAlertVoice.ItemsSource = voiceOptions;
            sv.CmbAlertVoice.SelectedValue = installedVoices.Contains(selectedVoice, StringComparer.OrdinalIgnoreCase)
                ? selectedVoice
                : "";
            sv.CmbAlertVoice.IsEnabled = installedVoices.Count > 0;
            SizeComboBoxToLongestItem(sv.CmbAlertVoice, voiceOptions.Select(option => option.DisplayName));
            sv.TxtAlertVoiceStatus.Text = installedVoices.Count == 0
                ? text["noVoices"]
                : string.Format(text["voicesAvailable"], installedVoices.Count);
        }
        finally
        {
            _suppressEvents = wasSuppressed;
        }
    }

    internal void CmbAlertVoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || sv.CmbAlertVoice.SelectedValue is not string voiceName)
            return;

        lock (ConfigService.StateSyncRoot)
            _configService.Current.SpeechVoiceName = voiceName;
        TrySaveConfig("Speech Voice");
    }

    internal void BtnTestAlertVoice_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        bool isPiper = string.Equals(_configService.Current.SpeechEngine, "piper", StringComparison.OrdinalIgnoreCase);
        if (isPiper || sv.CmbAlertVoice.IsEnabled)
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
            "fuel-low" or "danger" or "mission-expiry" or "crime-committed" or "copilot-safety" or "fsd-health-low" or "cargo-full" or "high-gravity" or "sco-warning" or "route-fuel" or "limpets-reminder" or "ship-scanned" or "silent-running" or "carrier-tritium-low" or "docking-denied" or "emergency-drop" or "odyssey-temp-warn" or "hostile-system" or "carrier-jump-countdown" or "passenger-alert" or "notoriety-increase" or "combat-gear-reminder" or "external-service-error" or "ship-integrity-wear" or "bulk-sales-tax" or "rebuy-risk" or "bgs-watchlist-change" => AlertSeverity.Warning,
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
        AlertChannelPreferences? existing = null;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.AlertPreferences?.TryGetValue(definition.Id, out existing);
        var pref = existing;
        string style = AlertChannelPreferences.NormalizeVisualStyle(pref?.VisualStyle);
        if (string.Equals(style, "banner", StringComparison.Ordinal))
            ShowPreviewAlertBanner(previewNotification);
        else
            ShowAlertToast(previewNotification);
    }

    internal void BtnApplyAlertPreset_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (sv.CmbAlertPreset?.SelectedValue is not string preset)
            return;

        var criticalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "fuel-low", "fuel-critical", "overheating", "emergency-drop", "heat-damage", "hull-critical", "shields-down",
            "interdiction", "cockpit-breach", "odyssey-vitals", "odyssey-temp-warn", "odyssey-combat-alert",
            "high-gravity", "sco-warning", "fsd-health-low", "module-damage", "under-attack",
            "thargoid-contact", "fighter-srv-damage", "silent-running", "srv-copilot"
        };
        var exploreIds = new HashSet<string>(criticalIds, StringComparer.OrdinalIgnoreCase)
        {
            "jump-arrival", "scoopable-star", "route-fuel", "route-complete", "jet-cone-boost",
            "fuel-scoop-full", "exploration-activity", "first-discovery", "high-value-body",
            "exobio-sample-ready", "surface-touchdown", "afmu-repairs", "carrier-tritium-low",
            "carrier-jump-countdown", "copilot-safety", "ship-integrity-wear"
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
            "cargo-activity", "cargo-full", "bulk-sales-tax", "carrier-activity", "carrier-jump-countdown", "carrier-tritium-low",
            "mission-activity", "mission-expiry", "transfer-complete", "community-goal-update"
        };

        lock (ConfigService.StateSyncRoot)
        {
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
        }

        TrySaveConfig("Apply Alert Preset");
        BuildAlertSettingsGrid();
        RefreshAlertsUi();
        ObserveBackgroundTask("Alert Preset Broadcast", _webServer.BroadcastStateAsync());
    }

    internal void TxtAlertSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || sv.TxtAlertSearch is null)
            return;
        _alertSearchText = sv.TxtAlertSearch.Text ?? string.Empty;
        if (sv.BtnClearAlertSearch is not null)
            sv.BtnClearAlertSearch.Visibility = string.IsNullOrEmpty(_alertSearchText) ? Visibility.Collapsed : Visibility.Visible;
        DebounceSearch(BuildAlertSettingsGrid);
    }

    internal void BtnClearAlertSearch_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (sv.TxtAlertSearch is null)
            return;
        sv.TxtAlertSearch.Text = string.Empty;
        sv.TxtAlertSearch.Focus();
    }

    internal void ChkSuppressInfoAlertsInCombat_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || _configService is null || sv.ChkSuppressInfoAlertsInCombat is null)
            return;
        bool suppressInfoInCombat = sv.ChkSuppressInfoAlertsInCombat.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.SuppressInfoAlertsInCombat = suppressInfoInCombat;
        TrySaveConfig("Suppress Info Alerts in Combat");
    }

    private void BtnDismissAlertBanner_Click(object sender, RoutedEventArgs e)
    {
        if (_isPreviewingAlertBanner)
        {
            _alertBannerPreviewTimer?.Stop();
            _isPreviewingAlertBanner = false;
            RefreshAlertsUi();
            return;
        }
        if (string.IsNullOrWhiteSpace(_alertBannerTopId))
            return;
        _alertService.DismissActiveAlert(_alertBannerTopId);
    }

    internal void SldHighGravityThreshold_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_settingsView is not { } sv) return;
        if (sv.TxtHighGravityThresholdVal is null || sv.SldHighGravityThreshold is null)
            return;
        double grav = Math.Round(Math.Clamp(sv.SldHighGravityThreshold.Value, 0.5, 5.0), 1);
        sv.TxtHighGravityThresholdVal.Text = $"{grav:F1} G";
        if (_suppressEvents || _configService is null)
            return;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.HighGravityThresholdG = grav;
        ScheduleDebouncedConfigSave("High Gravity Threshold");
    }

    internal void SldAlertToastDuration_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_settingsView is not { } sv) return;
        if (sv.TxtAlertToastDurationVal is null || sv.SldAlertToastDuration is null)
            return;
        int sec = Math.Clamp((int)Math.Round(sv.SldAlertToastDuration.Value), 3, 15);
        sv.TxtAlertToastDurationVal.Text = $"{sec} s";
        if (_suppressEvents || _configService is null)
            return;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.AlertToastDurationSeconds = sec;
        ScheduleDebouncedConfigSave("Alert Toast Duration");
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
        if (_settingsView is not { } sv) return;
        if (sender is not System.Windows.Controls.Button { Tag: AlertDefinition definition })
            return;

        bool isPiper = string.Equals(_configService.Current.SpeechEngine, "piper", StringComparison.OrdinalIgnoreCase);
        if (!isPiper && !sv.CmbAlertVoice.IsEnabled)
        {
            SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["voicesUnavailable"]}");
            return;
        }

        _alertSpeechService.SpeakPreview(definition);
        SetStatusBarMessage(SettingsTranslations.ForLanguage(_uiLanguage)["voiceTestRequested"]);
    }

    internal void SldAlertSoundVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_settingsView is not { } sv) return;
        if (sv.TxtAlertSoundVolume is null || _configService is null)
            return;

        if (_suppressEvents || _configService.Current.AudioAlertsMuted)
            return;

        int volume = Math.Clamp((int)Math.Round(sv.SldAlertSoundVolume.Value), 0, 100);
        sv.TxtAlertSoundVolume.Text = $"{volume} %";

        lock (ConfigService.StateSyncRoot)
            _configService.Current.AlertSoundVolumePercent = volume;
        bool prevSuppress = _suppressEvents;
        _suppressEvents = true;
        try
        {
            if (sv.SldMixerAlerts is not null) sv.SldMixerAlerts.Value = volume;
            if (sv.TxtMixerAlertsVal is not null) sv.TxtMixerAlertsVal.Text = $"{volume} %";
        }
        finally
        {
            _suppressEvents = prevSuppress;
        }
        ScheduleDebouncedConfigSave("Alert Sound Volume");
        SetStatusBarMessage(volume == 0
            ? SettingsTranslations.ForLanguage(_uiLanguage)["muted"]
            : string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["volumeChanged"], volume));
    }

    internal void SldSpeechRate_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_settingsView is not { } sv) return;
        if (sv.TxtSpeechRate is null || sv.SldSpeechRate is null || _configService is null)
            return;

        int rate = (int)sv.SldSpeechRate.Value;
        sv.TxtSpeechRate.Text = rate.ToString("+0;-0;0");
        if (_suppressEvents)
            return;

        lock (ConfigService.StateSyncRoot)
            _configService.Current.SpeechRate = rate;
        ScheduleDebouncedConfigSave("Speech Rate");
    }

    private void UpdateSpeechQueueUi()
    {
        if (_settingsView is not { } sv) return;
        if (sv.CmbSpeechQueueMode is null || sv.SpeechExpirationPanel is null || sv.TxtSpeechExpiration is null || sv.SldSpeechExpiration is null)
            return;

        string mode = sv.CmbSpeechQueueMode.SelectedValue as string ?? _configService.Current.SpeechQueueMode;
        sv.SpeechExpirationPanel.Visibility = string.Equals(mode, "tactical", StringComparison.Ordinal)
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (sv.SpeechExpirationPanel.Visibility == Visibility.Visible)
            ScheduleDesktopFontScale(sv.SpeechExpirationPanel);
        var text = SettingsTranslations.ForLanguage(_uiLanguage);
        sv.TxtSpeechExpiration.Text = string.Format(text["voiceSecondsFormat"], (int)sv.SldSpeechExpiration.Value);
        SizeComboBoxToLongestItem(sv.CmbSpeechQueueMode,
            sv.CmbSpeechQueueMode.Items.OfType<System.Windows.Controls.ComboBoxItem>().Select(item => item.Content as string ?? ""));
    }

    internal void CmbSpeechQueueMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (sv.CmbSpeechQueueMode is null || _configService is null)
            return;

        UpdateSpeechQueueUi();
        if (_suppressEvents || sv.CmbSpeechQueueMode.SelectedValue is not string mode)
            return;

        lock (ConfigService.StateSyncRoot)
            _configService.Current.SpeechQueueMode = mode;
        TrySaveConfig("Speech Queue Mode");
    }

    internal void SldSpeechExpiration_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_settingsView is not { } sv) return;
        if (sv.TxtSpeechExpiration is null || sv.SldSpeechExpiration is null || _configService is null)
            return;

        int seconds = (int)sv.SldSpeechExpiration.Value;
        sv.TxtSpeechExpiration.Text = string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["voiceSecondsFormat"], seconds);
        if (_suppressEvents)
            return;

        lock (ConfigService.StateSyncRoot)
            _configService.Current.SpeechQueueExpirationSeconds = seconds;
        ScheduleDebouncedConfigSave("Speech Queue Expiration");
    }

    private void RefreshAlertsUi()
    {
        var activeAlerts = _alertService.ActiveAlerts;
        var alerts = _alertService.Alerts;
        var text = CoreAlertTranslations.ForLanguage(_uiLanguage);

        // Live critical alerts always preempt visual banner previews
        if (_isPreviewingAlertBanner && activeAlerts.Any(static a => a.Severity == AlertSeverity.Critical))
        {
            _alertBannerPreviewTimer?.Stop();
            _isPreviewingAlertBanner = false;
        }

        var priv = GetDesktopPrivacyFlags();
        bool shouldRedactAlerts = priv.HideLocation || priv.HideTargetsAndCmdr || priv.HideCarrier || priv.RedactAlertsAndTts;
        ShipState? rawState = shouldRedactAlerts ? _fileWatcher.State : null;
        string RedactAlertText(string? value) =>
            shouldRedactAlerts ? _streamerPrivacy.RedactFreeText(value, rawState, "desktop") : (value ?? string.Empty);

        if (!_isPreviewingAlertBanner)
        {
            if (activeAlerts.Count == 0)
            {
                _alertBannerTopId = null;
                AlertStatusBanner.Visibility = Visibility.Collapsed;
            }
            else
            {
                var highestPriority = activeAlerts[0];
                _alertBannerTopId = highestPriority.Id;
                string bannerTitle = RedactAlertText(highestPriority.Title);
                AlertStatusBanner.SetResourceReference(Border.BackgroundProperty,
                    highestPriority.Severity switch
                    {
                        AlertSeverity.Critical => "HudDangerBrush",
                        AlertSeverity.Warning => "HudSecondaryBrush",
                        _ => "HudAccentBrush"
                    });
                TxtAlertStatusBannerTitle.Text = activeAlerts.Count == 1
                    ? string.Format(text["activeOne"], bannerTitle)
                    : string.Format(text["activeMany"], activeAlerts.Count, bannerTitle);
                TxtAlertStatusBannerMessage.Text = RedactAlertText(highestPriority.Message);
                AlertStatusBanner.Visibility = Visibility.Visible;
            }
        }

        TxtDashboardAlerts.Text = alerts.Count == 0
            ? DashboardTranslations.ForLanguage(_uiLanguage)["noAlerts"]
            : string.Join(Environment.NewLine, alerts.Take(5)
                .Select(alert => $"{alert.Timestamp.ToLocalTime().ToString("T", UiCulture)} · {RedactAlertText(alert.Title)}: {RedactAlertText(alert.Message)}"));
        if (AlertToast.Visibility == Visibility.Visible && _alertToastId is not null &&
            alerts.FirstOrDefault(alert => alert.Id == _alertToastId) is { } currentToast)
        {
            TxtAlertToastTitle.Text = RedactAlertText(currentToast.Title);
            TxtAlertToastMessage.Text = RedactAlertText(currentToast.Message);
        }
    }

    private void ShowPreviewAlertBanner(AlertNotification alert)
    {
        if (_alertService.ActiveAlerts.Any(static a => a.Severity == AlertSeverity.Critical))
        {
            RefreshAlertsUi();
            ShowAlertToast(alert);
            return;
        }

        _isPreviewingAlertBanner = true;
        _alertBannerTopId = alert.Id;
        AlertStatusBanner.SetResourceReference(Border.BackgroundProperty,
            alert.Severity switch
            {
                AlertSeverity.Critical => "HudDangerBrush",
                AlertSeverity.Warning => "HudSecondaryBrush",
                _ => "HudAccentBrush"
            });
        var text = CoreAlertTranslations.ForLanguage(_uiLanguage);
        TxtAlertStatusBannerTitle.Text = string.Format(text["activeOne"], alert.Title);
        TxtAlertStatusBannerMessage.Text = alert.Message;
        AlertStatusBanner.Visibility = Visibility.Visible;

        int previewSeconds = Math.Clamp(_configService.Current.AlertToastDurationSeconds, 3, 15);
        _alertBannerPreviewTimer ??= new System.Windows.Threading.DispatcherTimer();
        _alertBannerPreviewTimer.Interval = TimeSpan.FromSeconds(previewSeconds);
        _alertBannerPreviewTimer.Stop();
        _alertBannerPreviewTimer.Tick -= AlertBannerPreviewTimer_Tick;
        _alertBannerPreviewTimer.Tick += AlertBannerPreviewTimer_Tick;
        _alertBannerPreviewTimer.Start();
    }

    private void AlertBannerPreviewTimer_Tick(object? sender, EventArgs e)
    {
        _alertBannerPreviewTimer?.Stop();
        if (_isExplicitExit || Dispatcher.HasShutdownStarted)
            return;
        _isPreviewingAlertBanner = false;
        RefreshAlertsUi();
    }

    private void ShowAlertToast(AlertNotification alert)
    {
        alert = _alertService.Alerts.FirstOrDefault(item => item.Id == alert.Id) ?? alert;
        _alertToastId = alert.Id;
        string brushKey = alert.Severity switch
        {
            AlertSeverity.Critical => "HudDangerBrush",
            AlertSeverity.Warning => "HudSecondaryBrush",
            _ => "HudAccentBrush"
        };
        var priv = GetDesktopPrivacyFlags();
        bool shouldRedact = priv.HideLocation || priv.HideTargetsAndCmdr || priv.HideCarrier || priv.RedactAlertsAndTts;
        ShipState? rawState = shouldRedact ? _fileWatcher.State : null;
        string displayTitle = shouldRedact ? _streamerPrivacy.RedactFreeText(alert.Title, rawState, "desktop") : alert.Title;
        string displayMessage = shouldRedact ? _streamerPrivacy.RedactFreeText(alert.Message, rawState, "desktop") : alert.Message;
        AlertToast.SetResourceReference(Border.BorderBrushProperty, brushKey);
        TxtAlertToastTitle.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        TxtAlertToastTitle.Text = displayTitle;
        TxtAlertToastMessage.Text = displayMessage;
        AlertToast.Visibility = Visibility.Visible;

        int toastSeconds = Math.Clamp(_configService.Current.AlertToastDurationSeconds, 3, 15);
        _alertToastTimer ??= new System.Windows.Threading.DispatcherTimer();
        _alertToastTimer.Interval = TimeSpan.FromSeconds(toastSeconds);
        _alertToastTimer.Stop();
        _alertToastTimer.Tick -= AlertToastTimer_Tick;
        _alertToastTimer.Tick += AlertToastTimer_Tick;
        _alertToastTimer.Start();

        if (WindowState == WindowState.Minimized || !IsVisible)
            _trayIcon?.ShowBalloonTip(displayTitle, displayMessage, TrayBalloonIcon.Warning);
    }

    private void AlertToastTimer_Tick(object? sender, EventArgs e)
    {
        _alertToastTimer?.Stop();
        if (_isExplicitExit || Dispatcher.HasShutdownStarted)
            return;
        AlertToast.Visibility = Visibility.Collapsed;
        _alertToastId = null;
    }

    private void DismissAlertToast_Click(object sender, RoutedEventArgs e)
    {
        _alertToastTimer?.Stop();
        AlertToast.Visibility = Visibility.Collapsed;
        _alertToastId = null;
    }

    internal void ChkStartMinimizedToTray_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _settingsView is not { } sv) return;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.StartMinimizedToTray = sv.ChkStartMinimizedToTray.IsChecked == true;
        TrySaveConfig("Start Minimized To Tray");
    }

    internal void ResponsiveGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is UniformGrid grid && e.NewSize.Width > 0 && double.IsFinite(e.NewSize.Width) &&
            double.TryParse(grid.Tag?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double minimum) && minimum > 0)
        {
            double scaledMin = minimum * Math.Max(1.0, _desktopFontScale);
            grid.Columns = Math.Clamp((int)(e.NewSize.Width / scaledMin), 1, 8);
        }
    }

    internal void ResponsiveSplit_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is Grid grid)
            UpdateResponsiveSplit(grid);
    }

    private FrameworkElement? FindElementInSenderScope(object sender, string name)
    {
        DependencyObject? cur = sender as DependencyObject;
        while (cur is not null)
        {
            if (cur is System.Windows.Controls.UserControl or Window)
            {
                if (cur is FrameworkElement scope && scope.FindName(name) is FrameworkElement found)
                    return found;
            }
            cur = cur is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return FindName(name) as FrameworkElement;
    }

    internal void BtnStepSlider_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string tag })
            return;
        string[] parts = tag.Split('|');
        if (parts.Length != 2 || !double.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out double delta))
            return;
        if (FindElementInSenderScope(sender, parts[0]) is Slider slider)
            slider.Value = Math.Clamp(slider.Value + delta, slider.Minimum, slider.Maximum);
    }

    internal void BtnStepNumberBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string tag })
            return;
        string[] parts = tag.Split('|');
        if (parts.Length != 4)
            return;
        if (FindElementInSenderScope(sender, parts[0]) is not System.Windows.Controls.TextBox box)
            return;

        if (parts[1].Contains('.') || parts[2].Contains('.') || parts[3].Contains('.'))
        {
            if (!double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double deltaD) ||
                !double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double minD) ||
                !double.TryParse(parts[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double maxD))
                return;
            string raw = (box.Text ?? "").Trim().Replace(',', '.');
            double currentD = double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsedD)
                ? parsedD
                : minD;
            double nextD = Math.Round(Math.Clamp(currentD + deltaD, minD, maxD), 1, MidpointRounding.AwayFromZero);
            box.Text = nextD.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            return;
        }

        if (!int.TryParse(parts[1], out int delta) ||
            !int.TryParse(parts[2], out int min) ||
            !int.TryParse(parts[3], out int max))
            return;
        int current = int.TryParse(box.Text.Trim(), out int parsed) ? parsed : min;
        box.Text = Math.Clamp(current + delta, min, max).ToString();
    }

    private void UpdateResponsiveSplit(Grid grid)
    {
        if (grid.ColumnDefinitions.Count < 3 || grid.RowDefinitions.Count < 2 || grid.Children.Count < 2)
            return;

        string rawTag = grid.Tag?.ToString() ?? "";
        string[] tagParts = rawTag.Split('|');
        double minColWidth = double.TryParse(tagParts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed) && parsed > 0 ? parsed : 460;
        bool fillHeight = tagParts.Length > 1 && string.Equals(tagParts[1], "fill", StringComparison.OrdinalIgnoreCase);
        double available = grid.ActualWidth;
        double required = (minColWidth * 2 + 12) * Math.Max(1.0, _desktopFontScale);
        bool twoCols = available <= 0 || available >= required;

        var first = grid.Children[0] as FrameworkElement;
        var second = grid.Children[1] as FrameworkElement;
        if (first is null || second is null)
            return;

        bool firstVisible = first.Visibility != Visibility.Collapsed;
        bool secondVisible = second.Visibility != Visibility.Collapsed;
        if (firstVisible && !secondVisible)
        {
            if (fillHeight)
            {
                grid.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
                grid.RowDefinitions[1].Height = GridLength.Auto;
            }
            grid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            grid.ColumnDefinitions[1].Width = new GridLength(0);
            grid.ColumnDefinitions[2].Width = new GridLength(0);
            Grid.SetRow(first, 0);
            Grid.SetColumn(first, 0);
            Grid.SetColumnSpan(first, 3);
            second.Margin = new Thickness(0);
            return;
        }
        if (!firstVisible && secondVisible)
        {
            if (fillHeight)
            {
                grid.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
                grid.RowDefinitions[1].Height = GridLength.Auto;
            }
            grid.ColumnDefinitions[0].Width = new GridLength(0);
            grid.ColumnDefinitions[1].Width = new GridLength(0);
            grid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(second, 0);
            Grid.SetColumn(second, 0);
            Grid.SetColumnSpan(second, 3);
            second.Margin = new Thickness(0);
            return;
        }

        grid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
        if (twoCols)
        {
            if (fillHeight)
            {
                grid.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
                grid.RowDefinitions[1].Height = GridLength.Auto;
            }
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
            if (fillHeight)
            {
                grid.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
                grid.RowDefinitions[1].Height = new GridLength(1, GridUnitType.Star);
            }
            grid.ColumnDefinitions[1].Width = new GridLength(0);
            grid.ColumnDefinitions[2].Width = new GridLength(0);
            Grid.SetRow(first, 0);
            Grid.SetColumn(first, 0);
            Grid.SetColumnSpan(first, 3);
            Grid.SetRow(second, 1);
            Grid.SetColumn(second, 0);
            Grid.SetColumnSpan(second, 3);
            // Keep a consistent 10 px vertical gap between stacked sections without doubling existing bottom margins
            double existingBottom = first.Margin.Bottom;
            if (first is System.Windows.Controls.Panel panel && panel.Children.Count > 0 &&
                panel.Children[^1] is FrameworkElement lastChild)
            {
                existingBottom += lastChild.Margin.Bottom;
            }
            second.Margin = new Thickness(0, Math.Max(0, 10 - existingBottom), 0, 0);
        }
    }

    private void UpdateAllResponsiveSplits(DependencyObject root)
    {
        foreach (FrameworkElement el in EnumerateVisualElements(root))
        {
            if (el is Grid { ColumnDefinitions.Count: >= 3, RowDefinitions.Count: >= 2, Children.Count: >= 2 } splitGrid &&
                splitGrid.Tag is string tagStr &&
                double.TryParse(tagStr.Split('|')[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _))
            {
                UpdateResponsiveSplit(splitGrid);
            }
            else if (el is UniformGrid uGrid && uGrid.ActualWidth > 0 &&
                     double.TryParse(uGrid.Tag?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double minW) && minW > 0)
            {
                uGrid.Columns = Math.Clamp((int)(uGrid.ActualWidth / (minW * Math.Max(1.0, _desktopFontScale))), 1, 8);
            }
        }
    }

    internal void NavigationActionsGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateNavigationActionsColumns();

    private void UpdateNavigationActionsColumns()
    {
        if (ViewNavigation.NavigationActionsGrid is null || ViewNavigation.NavigationActionsGrid.ActualWidth <= 0)
            return;

        double requiredWidth = 0;
        foreach (var button in ViewNavigation.NavigationActionsGrid.Children.OfType<System.Windows.Controls.Button>())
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
        double width = ViewNavigation.NavigationActionsGrid.ActualWidth;
        ViewNavigation.NavigationActionsGrid.Columns = width >= requiredWidth * 4 ? 4 : width >= requiredWidth * 2 ? 2 : 1;
    }

    private AppConfig? _cachedHeaderTelemetryConfig;
    private string[] _cachedHeaderModulesKeys = [];
    private string _cachedHeaderConfigLang = "";

    private AppConfig BuildHeaderTelemetryConfigSnapshot()
    {
        lock (ConfigService.StateSyncRoot)
        {
            var hm = _configService.Current.HeaderModules;
            int count = hm?.Count ?? 0;
            bool match = _cachedHeaderTelemetryConfig is not null &&
                         string.Equals(_cachedHeaderConfigLang, _uiLanguage, StringComparison.Ordinal) &&
                         count == _cachedHeaderModulesKeys.Length;
            if (match && hm is not null)
            {
                for (int i = 0; i < count; i++)
                {
                    if (!string.Equals(hm[i], _cachedHeaderModulesKeys[i], StringComparison.Ordinal))
                    {
                        match = false;
                        break;
                    }
                }
            }
            if (match && _cachedHeaderTelemetryConfig is not null)
                return _cachedHeaderTelemetryConfig;

            List<string> headerModulesSnapshot = count > 0 && hm is not null ? hm.ToList() : [];
            _cachedHeaderModulesKeys = headerModulesSnapshot.Count > 0 ? headerModulesSnapshot.ToArray() : [];
            _cachedHeaderConfigLang = _uiLanguage;
            _cachedHeaderTelemetryConfig = new AppConfig
            {
                InterfaceLanguage = _uiLanguage,
                HeaderModules = headerModulesSnapshot
            };
            return _cachedHeaderTelemetryConfig;
        }
    }

    private void RefreshHeaderModules(ShipState state)
    {
        var radioStatus = _cockpitRadio?.GetStatus();
        string? radioNow = radioStatus is { IsPlaying: true } ? radioStatus.StationName : null;
        var modules = HeaderTelemetry.Present(state, BuildHeaderTelemetryConfigSnapshot(), _uiLanguage, radioNow, onlyEnabled: true);
        if (HeaderModules.ItemsSource is not IReadOnlyList<HeaderModule> current || !current.SequenceEqual(modules))
            HeaderModules.ItemsSource = modules;
    }

    private static readonly Dictionary<string, string> HeaderModuleIcons = new(StringComparer.Ordinal)
    {
        ["system"] = "🌌",
        ["credits"] = "💰",
        ["hullShield"] = "🛡",
        ["fuel"] = "⛽",
        ["cargo"] = "📦",
        ["pips"] = "⚡",
        ["location"] = "📍",
        ["route"] = "🧭",
        ["jumps"] = "🚀",
        ["target"] = "🎯",
        ["missions"] = "📜",
        ["unsold"] = "🔭",
        ["utcClock"] = "🕒",
        ["radio"] = "📻"
    };

    private static readonly string[] EssentialHeaderModules = ["system", "credits", "hullShield", "fuel"];

    private void RefreshHeaderOptions()
    {
        if (_settingsView is not { } sv) return;
        var dashboard = DashboardTranslations.ForLanguage(_uiLanguage);
        var allModules = HeaderTelemetry.Present(GetDesktopSanitizedState(), BuildHeaderTelemetryConfigSnapshot(), _uiLanguage);
        int enabledCount = allModules.Count(m => m.Enabled);
        sv.LblHeaderModules.Text = $"{dashboard["headerModules"]} ({enabledCount}/{allModules.Count})";

        if (sv.BtnHeaderPresetEssential is not null) sv.BtnHeaderPresetEssential.Content = dashboard["headerPresetEssential"];
        if (sv.BtnHeaderPresetAll is not null) sv.BtnHeaderPresetAll.Content = dashboard["headerPresetAll"];
        if (sv.BtnHeaderPresetNone is not null) sv.BtnHeaderPresetNone.Content = dashboard["headerPresetNone"];

        var chipStyle = sv.ExpHeaderModules.TryFindResource("HeaderModuleChipStyle") as Style;
        sv.HeaderModuleOptions.Children.Clear();
        foreach (var module in allModules)
        {
            string icon = HeaderModuleIcons.TryGetValue(module.Id, out string? glyph) ? $"{glyph} " : "";
            var chip = new System.Windows.Controls.Primitives.ToggleButton
            {
                Style = chipStyle,
                Content = new TextBlock
                {
                    Text = $"{(module.Enabled ? "✓ " : "")}{icon}{module.Label}",
                    TextWrapping = TextWrapping.Wrap
                },
                Tag = module.Id,
                IsChecked = module.Enabled,
                ToolTip = module.Label,
                MaxWidth = Math.Max(140, sv.HeaderModuleOptions.ActualWidth - 8)
            };
            chip.Click += HeaderModule_Click;
            sv.HeaderModuleOptions.Children.Add(chip);
        }

        if (sv.ExpHeaderModules.IsExpanded)
            ScheduleDesktopFontScale(sv.HeaderModuleOptions);

        RefreshSettingsExpanderSummaries();
    }

    private void RefreshSettingsExpanderSummaries()
    {
        if (_settingsView is not { } sv) return;
        if (_configService is null)
            return;

        var cfg = _configService.Current;
        var t = SettingsTranslations.ForLanguage(_uiLanguage);

        if (sv.LblExpIntFrontier is not null)
            sv.LblExpIntFrontier.Text = t["extGroupFrontierTitle"];
        if (sv.LblExpIntEdsm is not null)
            sv.LblExpIntEdsm.Text = "EDSM";
        if (sv.LblExpIntInara is not null)
            sv.LblExpIntInara.Text = "Inara";
        if (sv.LblExpIntCommunity is not null)
            sv.LblExpIntCommunity.Text = t["extGroupCommunityTitle"];
        if (sv.LblExpIntSpansh is not null)
            sv.LblExpIntSpansh.Text = t["extGroupSpanshTitle"];
        if (sv.LblExpIntBgs is not null)
            sv.LblExpIntBgs.Text = t["extGroupBgsTitle"];
        if (sv.LblExpIntDiscord is not null)
            sv.LblExpIntDiscord.Text = "Discord";
        RefreshIntegrationHeaderBadges();

        if (sv.LblExpAiProvider is not null)
        {
            string prov = cfg.AiActiveProvider switch
            {
                "gemini" => "Gemini",
                "openai" => "OpenAI",
                _ => "Ollama"
            };
            sv.LblExpAiProvider.Text = $"{t["aiGroupProvider"]} ({prov})";
        }
        UpdateAiStatusBadge();
        if (sv.LblExpAiBehavior is not null)
        {
            int count = (cfg.AiSpeakReplies ? 1 : 0) + (cfg.AiAllowActions ? 1 : 0) +
                        (cfg.AiDynamicEvents ? 1 : 0) + (cfg.AiSystemArrivalBriefing ? 1 : 0);
            sv.LblExpAiBehavior.Text = $"{t["aiGroupBehavior"]} ({count}/4)";
        }
        if (sv.LblExpAiTactical is not null)
        {
            int count = (cfg.AiTacticalHighGravity ? 1 : 0) + (cfg.AiTacticalValuableSignals ? 1 : 0) +
                        (cfg.AiTacticalMiningProspector ? 1 : 0) + (cfg.AiTacticalRadioChatter ? 1 : 0) +
                        (cfg.AiApproachBriefing ? 1 : 0) + (cfg.AiChatterUseCommsDsp ? 1 : 0) +
                        (cfg.AiVoiceMacrosEnabled ? 1 : 0);
            sv.LblExpAiTactical.Text = $"{t["aiGroupTactical"]} ({count}/7)";
        }
        if (sv.LblExpAiSpeechInput is not null)
        {
            string stt = string.Equals(cfg.AiSttEngine, "whisper_local", StringComparison.OrdinalIgnoreCase) ? "Whisper" : "Auto";
            sv.LblExpAiSpeechInput.Text = $"{t["aiGroupSpeechInput"]} ({stt})";
        }
        if (sv.LblExpVoiceEngine is not null)
        {
            string eng = string.Equals(cfg.SpeechEngine, "piper", StringComparison.OrdinalIgnoreCase) ? "Piper" : "SAPI";
            sv.LblExpVoiceEngine.Text = $"{t["voiceGroupEngine"]} ({eng})";
        }
        if (sv.LblExpVoiceSounds is not null)
            sv.LblExpVoiceSounds.Text = $"{t["voiceGroupSounds"]} ({cfg.AlertSoundVolumePercent}%)";
        RefreshDeckEditorAccordionSummaries();
        RefreshDiagSystemSummary();
    }

    internal void HeaderModuleOptions_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        foreach (var chip in sv.HeaderModuleOptions.Children.OfType<System.Windows.Controls.Primitives.ToggleButton>())
            chip.MaxWidth = Math.Max(140, e.NewSize.Width - chip.Margin.Left - chip.Margin.Right);
    }

    private void HeaderModule_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        SaveHeaderModulesSelection(sv.HeaderModuleOptions.Children
            .OfType<System.Windows.Controls.Primitives.ToggleButton>()
            .Where(chip => chip.IsChecked == true)
            .Select(chip => (string)chip.Tag));
    }

    internal void BtnHeaderPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string preset })
            return;

        IEnumerable<string> selection = preset switch
        {
            "essential" => EssentialHeaderModules,
            "all" => HeaderTelemetry.Ids,
            _ => []
        };
        SaveHeaderModulesSelection(selection);
    }

    private void SaveHeaderModulesSelection(IEnumerable<string> selectedIds)
    {
        try
        {
            _configService.SetHeaderModules(selectedIds);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
        {
            RefreshHeaderOptions();
            AppDiagnosticsLogger.Warn("HeaderModules", $"Failed to save header module preferences: {ex.Message}");
            SetStatusBarMessage($"⚠ {string.Format(DashboardTranslations.ForLanguage(_uiLanguage)["headerSaveError"], AppDiagnosticsLogger.SanitizeText(ex.Message))}");
        }
    }


    internal async void PathsConfig_LostFocus(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Paths Config Save", async () =>
        {
            if (_settingsView is not { } sv) return;
            if (_suppressEvents || _configService is null)
                return;

            string journalFolder = sv.TxtConfigJournalPath.Text.Trim();
            string bindingsFolder = sv.TxtConfigBindingsPath.Text.Trim();
            string selectedBindsFile = string.Equals(sv.TxtConfigSelectedBindsFile.Text, _displayedBindsFile, StringComparison.Ordinal)
                ? _configService.Current.SelectedBindsFile
                : sv.TxtConfigSelectedBindsFile.Text.Trim();
            bool journalChanged = !string.Equals(_configService.Current.JournalFolderPath, journalFolder, StringComparison.OrdinalIgnoreCase);
            bool bindingsChanged =
                !string.Equals(_configService.Current.BindingsFolderPath, bindingsFolder, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(_configService.Current.SelectedBindsFile, selectedBindsFile, StringComparison.OrdinalIgnoreCase);

            if (!journalChanged && !bindingsChanged)
                return;

            lock (ConfigService.StateSyncRoot)
            {
                _configService.Current.JournalFolderPath = journalFolder;
                _configService.Current.BindingsFolderPath = bindingsFolder;
                _configService.Current.SelectedBindsFile = selectedBindsFile;
            }
            if (!TrySaveConfig("Game Paths"))
                return;
            _displayedBindsFile = null;
            if (bindingsChanged)
                _bindingsService.ReloadBindings();
            else
                UpdateBindingsProfileInfo();
            _bindsLauncher?.RefreshConfig();
            await _webServer.BroadcastStateAsync();
            if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                return;
            SetStatusBarMessage($"✓ {SettingsTranslations.ForLanguage(_uiLanguage)["pathsSaved"]}");
        });

    internal void ChkFocusGameWindow_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || _configService is null)
            return;

        bool focusGameWindow = sv.ChkFocusGameWindow.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.FocusGameWindowOnInput = focusGameWindow;
        TrySaveConfig("Focus Game Window");
    }

    internal void TxtProcessExitGraceSeconds_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || _configService is null || sv.TxtProcessExitGraceSeconds is null)
            return;

        if (!int.TryParse(sv.TxtProcessExitGraceSeconds.Text.Trim(), out int exitGraceSeconds) ||
            exitGraceSeconds < 1 || exitGraceSeconds > 300 ||
            _configService.Current.GameProcessExitGraceSeconds == exitGraceSeconds)
            return;

        lock (ConfigService.StateSyncRoot)
        {
            if (_configService.Current.GameProcessExitGraceSeconds == exitGraceSeconds)
                return;
            _configService.Current.GameProcessExitGraceSeconds = exitGraceSeconds;
        }
        ScheduleDebouncedConfigSave("Process Exit Grace Seconds");
    }

    private System.Windows.Threading.DispatcherTimer? _alertThresholdSaveTimer;
    private int _pendingLowThreshold, _pendingCriticalThreshold, _pendingHullCriticalThreshold;
    private int _pendingMissionWarningHours, _pendingMissionCriticalHours;

    internal void AlertThreshold_TextChanged(object sender, TextChangedEventArgs e) =>
        RunUi("Alert Threshold Save", () =>
        {
            if (_settingsView is not { } sv) return;
            if (_suppressEvents || _configService is null ||
                sv.TxtFuelLowThreshold is null || sv.TxtFuelCriticalThreshold is null ||
                sv.TxtHullCriticalThreshold is null || sv.TxtMissionExpiryWarningHours is null ||
                sv.TxtMissionExpiryCriticalHours is null)
                return;

            int criticalThreshold = 0;
            bool hasFuel = int.TryParse(sv.TxtFuelLowThreshold.Text.Trim(), out int lowThreshold) &&
                           int.TryParse(sv.TxtFuelCriticalThreshold.Text.Trim(), out criticalThreshold) &&
                           lowThreshold is >= 2 and <= 100 &&
                           criticalThreshold >= 1 &&
                           criticalThreshold < lowThreshold;
            bool hasHull = int.TryParse(sv.TxtHullCriticalThreshold.Text.Trim(), out int hullCriticalThreshold) &&
                           hullCriticalThreshold is >= 1 and <= 99;
            int missionCriticalHours = 0;
            bool hasMission = int.TryParse(sv.TxtMissionExpiryWarningHours.Text.Trim(), out int missionWarningHours) &&
                              int.TryParse(sv.TxtMissionExpiryCriticalHours.Text.Trim(), out missionCriticalHours) &&
                              missionWarningHours is >= 2 and <= 720 &&
                              missionCriticalHours >= 1 &&
                              missionCriticalHours < missionWarningHours;
            int cargoFullThreshold = 0;
            bool hasCargo = sv.TxtCargoFullThreshold is not null &&
                            int.TryParse(sv.TxtCargoFullThreshold.Text.Trim(), out cargoFullThreshold) &&
                            cargoFullThreshold is >= 50 and <= 100;
            int fsdHealthThreshold = 0;
            bool hasFsd = sv.TxtFsdHealthThreshold is not null &&
                          int.TryParse(sv.TxtFsdHealthThreshold.Text.Trim(), out fsdHealthThreshold) &&
                          fsdHealthThreshold is >= 20 and <= 95;
            int rebuyMult = 0;
            bool hasRebuy = sv.TxtRebuySafetyMultiplier is not null &&
                            int.TryParse(sv.TxtRebuySafetyMultiplier.Text.Trim(), out rebuyMult) &&
                            rebuyMult is >= 1 and <= 10;

            bool anyChanged = false;
            bool rebuyChanged = false;
            lock (ConfigService.StateSyncRoot)
            {
                var cfg = _configService.Current;
                if (hasFuel && (cfg.FuelLowThresholdPercent != lowThreshold || cfg.FuelCriticalThresholdPercent != criticalThreshold))
                {
                    cfg.FuelLowThresholdPercent = lowThreshold;
                    cfg.FuelCriticalThresholdPercent = criticalThreshold;
                    anyChanged = true;
                }
                if (hasHull && cfg.HullCriticalThresholdPercent != hullCriticalThreshold)
                {
                    cfg.HullCriticalThresholdPercent = hullCriticalThreshold;
                    anyChanged = true;
                }
                if (hasMission && (cfg.MissionExpiryWarningHours != missionWarningHours || cfg.MissionExpiryCriticalHours != missionCriticalHours))
                {
                    cfg.MissionExpiryWarningHours = missionWarningHours;
                    cfg.MissionExpiryCriticalHours = missionCriticalHours;
                    anyChanged = true;
                }
                if (hasCargo && cfg.CargoFullThresholdPercent != cargoFullThreshold)
                {
                    cfg.CargoFullThresholdPercent = cargoFullThreshold;
                    anyChanged = true;
                }
                if (hasFsd && cfg.FsdHealthThresholdPercent != fsdHealthThreshold)
                {
                    cfg.FsdHealthThresholdPercent = fsdHealthThreshold;
                    anyChanged = true;
                }
                if (hasRebuy && cfg.RebuySafetyMultiplier != rebuyMult)
                {
                    cfg.RebuySafetyMultiplier = rebuyMult;
                    rebuyChanged = true;
                    anyChanged = true;
                }

                if (anyChanged)
                {
                    _pendingLowThreshold = cfg.FuelLowThresholdPercent;
                    _pendingCriticalThreshold = cfg.FuelCriticalThresholdPercent;
                    _pendingHullCriticalThreshold = cfg.HullCriticalThresholdPercent;
                    _pendingMissionWarningHours = cfg.MissionExpiryWarningHours;
                    _pendingMissionCriticalHours = cfg.MissionExpiryCriticalHours;
                }
            }

            if (rebuyChanged)
                _rebuyAudit.Reevaluate(allowAlert: false);

            if (!anyChanged)
                return;

            if (_alertThresholdSaveTimer is null)
            {
                _alertThresholdSaveTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(400)
                };
                _alertThresholdSaveTimer.Tick += (_, _) =>
                {
                    _alertThresholdSaveTimer.Stop();
                    if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                        return;
                    if (TrySaveConfig("Alert Thresholds"))
                    {
                        SetStatusBarMessage($"✓ {string.Format(SettingsTranslations.ForLanguage(_uiLanguage)["thresholdSaved"],
                            _pendingLowThreshold, _pendingCriticalThreshold, _pendingHullCriticalThreshold,
                            _pendingMissionWarningHours, _pendingMissionCriticalHours)}");
                        _fileWatcher.RefreshState();
                        ObserveBackgroundTask("Alert Thresholds Broadcast", _webServer.BroadcastStateAsync());
                    }
                };
            }
            _alertThresholdSaveTimer.Stop();
            _alertThresholdSaveTimer.Start();
        });

    private bool _isPiperBusy;

    internal void MaterialFilter_Changed(object sender, EventArgs e)
    {
        if (ReferenceEquals(sender, ViewInventory.TxtMaterialSearch))
            DebounceSearch(ApplyMaterialFilters);
        else
            ApplyMaterialFilters();
    }


    // =========================================================================
    // Piper Neural TTS (Free local voices with automatic download)
    // =========================================================================

    internal async void CmbSpeechEngine_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        await RunUiAsync("Speech Engine Change", async () =>
        {
            if (_settingsView is not { } sv) return;
            if (_suppressEvents || _configService is null) return;
            if (sv.CmbSpeechEngine.SelectedValue is string engine)
            {
                lock (ConfigService.StateSyncRoot)
                    _configService.Current.SpeechEngine = engine;
                TrySaveConfig("Speech Engine");
                RefreshPiperVoicesUi();

                if (string.Equals(engine, "piper", StringComparison.OrdinalIgnoreCase) && !_piperTts.IsEngineInstalled())
                {
                    if (_isPiperBusy) return;
                    _isPiperBusy = true;
                    SetPiperButtonsEnabled(false);
                    try
                    {
                        var progress = new Progress<string>(m => { if (!_isExplicitExit && !Dispatcher.HasShutdownStarted) SetStatusBarMessage(m); });
                        var (_, msg) = await _piperTts.EnsureEngineInstalledAsync(progress, _windowLifetimeCts.Token);
                        if (_isExplicitExit || Dispatcher.HasShutdownStarted) return;
                        RefreshPiperVoicesUi();
                        SetStatusBarMessage(msg);
                    }
                    catch (OperationCanceledException)
                    {
                        // Cancelled on shutdown
                    }
                    finally
                    {
                        _isPiperBusy = false;
                        if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                            SetPiperButtonsEnabled(true);
                    }
                }
            }
        });

    internal void CmbPiperVoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingsView is not { } sv) return;
        if (_suppressEvents || _configService is null) return;
        if (sv.CmbPiperVoice.SelectedValue is string voiceId)
        {
            lock (ConfigService.StateSyncRoot)
                _configService.Current.PiperVoiceId = voiceId;
            TrySaveConfig("Piper Voice");
        }
    }

    private void RefreshPiperVoicesUi()
    {
        if (_settingsView is not { } sv) return;
        if (sv.PiperVoicePanel is null || sv.CmbPiperVoice is null || _piperTts is null)
            return;

        bool isPiper = string.Equals(
            sv.CmbSpeechEngine?.SelectedValue as string ?? _configService.Current.SpeechEngine,
            "piper",
            StringComparison.OrdinalIgnoreCase);
        sv.PiperVoicePanel.Visibility = isPiper ? Visibility.Visible : Visibility.Collapsed;
        if (sv.SapiVoiceRow is not null)
            sv.SapiVoiceRow.Visibility = isPiper ? Visibility.Collapsed : Visibility.Visible;
        if (isPiper)
            ScheduleDesktopFontScale(sv.PiperVoicePanel);
        else if (sv.SapiVoiceRow is not null)
            ScheduleDesktopFontScale(sv.SapiVoiceRow);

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
        bool prevSuppress = _suppressEvents;
        _suppressEvents = true;
        try
        {
            sv.CmbPiperVoice.ItemsSource = options;
            sv.CmbPiperVoice.SelectedValue = options.Any(o => o.Key == selected) ? selected : "auto";
        }
        finally
        {
            _suppressEvents = prevSuppress;
        }
    }

    internal async void BtnDownloadPiperVoice_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Download Piper Voice", async () =>
        {
            if (_settingsView is not { } sv) return;
            if (_isPiperBusy) return;
            _isPiperBusy = true;
            SetPiperButtonsEnabled(false);
            try
            {
                var progress = new Progress<string>(m => { if (!_isExplicitExit && !Dispatcher.HasShutdownStarted) SetStatusBarMessage(m); });
                string voiceId = sv.CmbPiperVoice.SelectedValue as string ?? "auto";
                var (_, msg) = await _piperTts.DownloadVoiceAsync(voiceId, _uiLanguage, progress, _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted) return;
                RefreshPiperVoicesUi();
                SetStatusBarMessage(msg);
            }
            catch (OperationCanceledException)
            {
                // Cancelled on shutdown
            }
            finally
            {
                _isPiperBusy = false;
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                    SetPiperButtonsEnabled(true);
            }
        });

    internal async void BtnDownloadPiperPack_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Download Piper Voice Pack", async () =>
        {
            if (_isPiperBusy) return;
            _isPiperBusy = true;
            SetPiperButtonsEnabled(false);
            try
            {
                var progress = new Progress<string>(m => { if (!_isExplicitExit && !Dispatcher.HasShutdownStarted) SetStatusBarMessage(m); });
                var (_, msg) = await _piperTts.DownloadAllSixLanguagesPackAsync(progress, _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted) return;
                RefreshPiperVoicesUi();
                SetStatusBarMessage(msg);
            }
            catch (OperationCanceledException)
            {
                // Cancelled on shutdown
            }
            finally
            {
                _isPiperBusy = false;
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                    SetPiperButtonsEnabled(true);
            }
        });

    internal async void BtnTestPiperVoice_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Test Piper Voice", async () =>
        {
            if (_settingsView is not { } sv) return;
            if (_isPiperBusy) return;
            var st = SettingsTranslations.ForLanguage(_uiLanguage);
            string voiceId = sv.CmbPiperVoice.SelectedValue as string ?? _configService.Current.PiperVoiceId;
            var resolved = _piperTts.ResolveVoice(voiceId, _uiLanguage);
            if (!_piperTts.IsEngineInstalled())
            {
                SetStatusBarMessage($"⚠ {st["piperNotInstalled"]}");
                return;
            }
            if (resolved is null || !_piperTts.IsVoiceInstalled(resolved.Id))
            {
                SetStatusBarMessage($"⚠ {string.Format(st["piperVoiceNotDownloaded"], resolved?.DisplayName ?? voiceId)}");
                return;
            }

            _isPiperBusy = true;
            SetPiperButtonsEnabled(false);
            SetStatusBarMessage(string.Format(st["piperTesting"], resolved.DisplayName));

            try
            {
                int currentRate = sv.SldSpeechRate is not null
                    ? Math.Clamp((int)sv.SldSpeechRate.Value, -5, 5)
                    : Math.Clamp(_configService.Current.SpeechRate, -5, 5);
                string sample = AlertControlTranslations.ForLanguage(_uiLanguage)["speechTest"];
                byte[]? wav = await _piperTts.TrySynthesizeWavAsync(
                    sample,
                    resolved.Id,
                    _uiLanguage,
                    currentRate,
                    _windowLifetimeCts.Token);

                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;

                if (wav is not { Length: > 44 })
                {
                    string err = string.IsNullOrWhiteSpace(_piperTts.LastError)
                        ? st["piperNoAudio"]
                        : _piperTts.LastError;
                    SetStatusBarMessage($"⚠ {err}");
                    return;
                }

                float voiceGain = AudioPlaybackHelper.ComputeChannelGain(_configService.Current, "voice");
                if (voiceGain <= 0.001f)
                {
                    SetStatusBarMessage("🔇 " + st["muted"]);
                    return;
                }

                string voiceDspMode = _configService.Current.AudioVoiceDspMode;
                string voiceDeviceId = _configService.Current.AudioVoiceOutputDeviceId;
                SetStatusBarMessage(string.Format(st["piperPlaying"], resolved.DisplayName));
                var cancelToken = _windowLifetimeCts.Token;
                await Task.Run(() =>
                {
                    using var ms = new MemoryStream(wav);
                    using var reader = new NAudio.Wave.WaveFileReader(ms);
                    var voiceDsp = new AudioPlaybackHelper.VoiceDspSampleProvider(
                        NAudio.Wave.WaveExtensionMethods.ToSampleProvider(reader),
                        voiceDspMode,
                        voiceGain,
                        rogerBeep: false);
                    using var done = new System.Threading.ManualResetEventSlim(false);
                    using var output = AudioPlaybackHelper.CreateAndInitOutputPlayer(voiceDsp, latencyMs: 80, deviceId: voiceDeviceId);
                    EventHandler<NAudio.Wave.StoppedEventArgs> onStopped = (_, _) =>
                    {
                        try { done.Set(); } catch (ObjectDisposedException) { }
                    };
                    output.PlaybackStopped += onStopped;
                    try
                    {
                        output.Play();
                        try { done.Wait(TimeSpan.FromSeconds(15), cancelToken); }
                        catch (OperationCanceledException) { }
                    }
                    finally
                    {
                        output.PlaybackStopped -= onStopped;
                        try { output.Stop(); } catch { }
                    }
                }, cancelToken);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                SetStatusBarMessage($"✓ Piper ({resolved.DisplayName})");
            }
            catch (OperationCanceledException)
            {
                // Cancelled on shutdown
            }
            catch (Exception ex)
            {
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                AppDiagnosticsLogger.Warn("PiperTts", $"Failed to play Piper voice sample: {ex.Message}");
                SetStatusBarMessage($"⚠ {string.Format(st["piperPlayError"], AppDiagnosticsLogger.SanitizeText(ex.Message))}");
            }
            finally
            {
                _isPiperBusy = false;
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted)
                    SetPiperButtonsEnabled(true);
            }
        });

    private void SetPiperButtonsEnabled(bool enabled)
    {
        if (_settingsView is not { } sv) return;
        sv.BtnDownloadPiperVoice.IsEnabled = enabled;
        sv.BtnDownloadPiperPack.IsEnabled = enabled;
        sv.BtnTestPiperVoice.IsEnabled = enabled;
        sv.CmbSpeechEngine.IsEnabled = enabled;
        sv.CmbPiperVoice.IsEnabled = enabled;
    }

    internal void AnomalySetting_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv || _suppressEvents || _configService is null)
            return;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            cfg.EnableAnomalyPredictor = sv.ChkEnableAnomalyPredictor.IsChecked == true;
            cfg.AnomalyEnableShepherdMoons = sv.ChkAnomalyShepherd.IsChecked == true;
            cfg.AnomalyEnableRingGrazing = sv.ChkAnomalyRingGrazing.IsChecked == true;
            cfg.AnomalyEnableHeliumRichBoxel = sv.ChkAnomalyHeliumBoxel.IsChecked == true;
            cfg.AnomalyEnableHgePredictor = sv.ChkAnomalyHgePredictor.IsChecked == true;
        }
        TrySaveConfig("Anomaly Predictor Options");
    }

    internal void AnomalySetting_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_settingsView is not { } sv || _suppressEvents || _configService is null)
            return;
        bool hasHg = double.TryParse(sv.TxtAnomalyHighG.Text.Trim().Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double hg) && double.IsFinite(hg);
        bool hasEcc = double.TryParse(sv.TxtAnomalyEccentricity.Text.Trim().Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double ecc) && double.IsFinite(ecc);
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            if (hasHg)
                cfg.AnomalyHighGravityThresholdG = Math.Clamp(hg, 1.5, 10.0);
            if (hasEcc)
                cfg.AnomalyEccentricityThreshold = Math.Clamp(ecc, 0.50, 0.99);
        }
        ScheduleDebouncedConfigSave("Anomaly Predictor Thresholds");
    }

    internal async void BtnExportProfileBundle_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Export Profile Bundle", async () =>
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                FileName = $"HUDnopy-Profile-{DateTime.Now:yyyyMMdd}.zip",
                Filter = "HUDnopy Profile Bundle (*.zip)|*.zip"
            };
            if (dlg.ShowDialog(this) != true)
                return;

            var sv = _settingsView;
            if (sv?.BtnExportProfileBundle is { } btnExp) btnExp.IsEnabled = false;
            if (sv?.BtnImportProfileBundle is { } btnImp) btnImp.IsEnabled = false;
            try
            {
                var (ok, msg, _) = await Task.Run(() => ProfileBundleService.ExportBundleZip(dlg.FileName, _configService), _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                if (_settingsView?.TxtProfileBundleStatus is { } st)
                    st.Text = msg;
                SetStatusBarMessage((ok ? "📤 " : "⚠ ") + msg);
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && _settingsView is { } svPost)
                {
                    if (svPost.BtnExportProfileBundle is not null) svPost.BtnExportProfileBundle.IsEnabled = true;
                    if (svPost.BtnImportProfileBundle is not null) svPost.BtnImportProfileBundle.IsEnabled = true;
                }
            }
        });

    internal async void BtnImportProfileBundle_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Import Profile Bundle", async () =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "HUDnopy Profile Bundle (*.zip)|*.zip"
            };
            if (dlg.ShowDialog(this) != true)
                return;

            var sv = _settingsView;
            if (sv?.BtnExportProfileBundle is { } btnExp) btnExp.IsEnabled = false;
            if (sv?.BtnImportProfileBundle is { } btnImp) btnImp.IsEnabled = false;
            try
            {
                var (ok, msg, _) = await Task.Run(() => ProfileBundleService.ImportBundleZip(dlg.FileName, _configService), _windowLifetimeCts.Token);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                if (_settingsView?.TxtProfileBundleStatus is { } st)
                    st.Text = msg;
                if (ok)
                {
                    _tacticalEncounters.ReloadFromDisk();
                    _sessionLedger.ReloadFromDisk();
                    _commanderLogbook.ReloadFromDisk();
                    _declarativePlugins.ReloadPlugins();
                    LoadConfigToUi();
                    _configService.ApplyThemeToApplication();
                    lock (ConfigService.StateSyncRoot)
                        _lastNightModeActive = NightModeEvaluator.IsActive(_configService.Current);
                    RefreshNightModeHeaderButton();
                    _uiLanguage = _configService.Current.InterfaceLanguage;
                    ApplyAllLocalizedLabels();
                    ApplyDesktopDashboardLayout();
                    RenderCockpitSystemCards(GetDesktopSanitizedState());
                    _bindingsService.ReloadBindings();
                    _headTracking.ConfigureFromConfig();
                    _wingSync.ConfigureFromConfig();
                    RegisterGlobalPttHotkey();
                    RefreshTacticalEncountersUi();
                    RefreshSessionLedgerUi();
                    RefreshLogbookEntriesUi();
                    RefreshDeclarativePluginsUi();
                    RefreshPluginWidgetsUi(GetDesktopSanitizedState());
                    ObserveBackgroundTask("Import Profile Bundle Web Sync", _webServer.BroadcastStateAsync());
                }
                SetStatusBarMessage((ok ? "📥 " : "⚠ ") + msg);
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && _settingsView is { } svPost)
                {
                    if (svPost.BtnExportProfileBundle is not null) svPost.BtnExportProfileBundle.IsEnabled = true;
                    if (svPost.BtnImportProfileBundle is not null) svPost.BtnImportProfileBundle.IsEnabled = true;
                }
            }
        });

    internal void RefreshFlightRecorderUi()
    {
        if (_settingsView is not { } sv)
            return;

        var st = _flightRecorder.GetStatus();
        var privacySettings = _streamerPrivacy.GetSettingsSnapshot();
        bool hideLocation = StreamerPrivacyService.ShouldRedact(privacySettings, "desktop") && privacySettings.HideLocation;
        var safeStatus = StreamerPrivacyService.MaskFlightRecorder(st, _fileWatcher.State, privacySettings, hideLocation, "desktop");
        var sText = SettingsTranslations.ForLanguage(_uiLanguage);
        sv.BtnToggleRecording.Content = safeStatus.IsRecording
            ? $"⏹ {sText["recorderStopBtn"]}"
            : $"⏺ {sText["recorderStartBtn"]}";
        sv.TxtRecorderStatus.Text = safeStatus.StatusText;
    }

    internal void BtnToggleRecording_Click(object sender, RoutedEventArgs e) =>
        RunUi("Toggle Flight Recording", () =>
        {
            var cur = _flightRecorder.GetStatus();
            if (cur.IsRecording)
            {
                var (ok, filePath, frames) = _flightRecorder.StopRecording();
                SetStatusBarMessage(ok
                    ? $"💾 Saved {Path.GetFileName(filePath)} ({frames} frames)."
                    : "Recorder idle.");
            }
            else
            {
                var (ok, msg, _) = _flightRecorder.StartRecording();
                SetStatusBarMessage((ok ? "⏺ " : "⚠ ") + msg);
            }
            RefreshFlightRecorderUi();
        });

    internal async void BtnLoadReplayFile_Click(object sender, RoutedEventArgs e) =>
        await RunUiAsync("Start Flight Replay", async () =>
        {
            var svDlg = _settingsView;
            if (svDlg?.BtnLoadReplayFile is { IsEnabled: false })
                return;
            if (svDlg?.BtnLoadReplayFile is not null)
                svDlg.BtnLoadReplayFile.IsEnabled = false;
            try
            {
                Directory.CreateDirectory(_flightRecorder.RecordingsDirectory);
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    InitialDirectory = _flightRecorder.RecordingsDirectory,
                    Filter = "HUDnopy Recording (*.hudrec.gz)|*.hudrec.gz|All Files (*.*)|*.*"
                };
                if (dlg.ShowDialog(this) != true)
                    return;

                double speed = 1.0;
                if (_settingsView?.CmbReplaySpeed.SelectedItem is ComboBoxItem { Tag: string rawSpeed } &&
                    double.TryParse(rawSpeed, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed))
                {
                    speed = parsed;
                }
                var (ok, msg) = await _flightRecorder.StartReplayAsync(dlg.FileName, speed);
                if (_isExplicitExit || Dispatcher.HasShutdownStarted)
                    return;
                SetStatusBarMessage((ok ? "▶ " : "⚠ ") + msg);
                RefreshFlightRecorderUi();
            }
            finally
            {
                if (!_isExplicitExit && !Dispatcher.HasShutdownStarted && svDlg?.BtnLoadReplayFile is not null)
                    svDlg.BtnLoadReplayFile.IsEnabled = true;
            }
        });

    internal void BtnReplayPauseResume_Click(object sender, RoutedEventArgs e)
    {
        var st = _flightRecorder.GetStatus();
        if (!st.IsReplaying)
            return;
        if (st.IsPaused)
            _flightRecorder.ResumeReplay();
        else
            _flightRecorder.PauseReplay();
        RefreshFlightRecorderUi();
    }

    internal void BtnReplayStop_Click(object sender, RoutedEventArgs e)
    {
        _flightRecorder.StopReplay();
        RefreshFlightRecorderUi();
    }

    internal void CmbReplaySpeed_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || _settingsView?.CmbReplaySpeed.SelectedItem is not ComboBoxItem { Tag: string rawSpeed })
            return;
        if (double.TryParse(rawSpeed, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double speed))
            _flightRecorder.SetReplaySpeed(speed);
    }

    internal void RefreshDeclarativePluginsUi()
    {
        if (_settingsView?.GridDeclarativePlugins is { } grid)
            grid.ItemsSource = _declarativePlugins.GetPluginSummaries();
    }

    private string _lastPluginWidgetsSig = string.Empty;

    internal void RefreshPluginWidgetsUi(ShipState s)
    {
        if (PluginWidgetsCard is null || ItemsPluginWidgets is null)
            return;
        var widgets = _declarativePlugins.GetRenderedWidgets(s);
        if (widgets.Count == 0 && _lastPluginWidgetsSig.Length == 0 && !_hasActivePluginWidgets)
            return;
        var sigBuilder = new System.Text.StringBuilder(widgets.Count * 48);
        foreach (var w in widgets)
        {
            sigBuilder.Append(w.PluginId).Append('|').Append(w.PluginName).Append('|')
                .Append(w.Title).Append('|').Append(w.Body).Append('\n');
        }
        string sig = sigBuilder.ToString();
        bool prevHasWidgets = _hasActivePluginWidgets;
        _hasActivePluginWidgets = widgets.Count > 0;
        if (!string.Equals(sig, _lastPluginWidgetsSig, StringComparison.Ordinal))
        {
            _lastPluginWidgetsSig = sig;
            ItemsPluginWidgets.ItemsSource = widgets;
        }
        if (_hasActivePluginWidgets != prevHasWidgets)
        {
            if (_dashCardsById.Count > 0)
                ApplyDesktopDashboardLayout();
            else
                PluginWidgetsCard.Visibility = _hasActivePluginWidgets ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    internal void ChkAllowPluginWebhooks_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _settingsView is not { } sv)
            return;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.AllowPluginWebhooks = sv.ChkAllowPluginWebhooks.IsChecked == true;
        TrySaveConfig("Allow Plugin Webhooks");
    }

    internal void BtnToggleSelectedPlugin_Click(object sender, RoutedEventArgs e) =>
        RunUi("Toggle Declarative Plugin", () =>
        {
            if (_settingsView?.GridDeclarativePlugins.SelectedItem is not PluginSummaryItem selected)
                return;
            _declarativePlugins.SetPluginEnabled(selected.Id, !selected.Enabled);
            RefreshDeclarativePluginsUi();
            RefreshPluginWidgetsUi(GetDesktopSanitizedState());
        });

    internal void BtnReloadPlugins_Click(object sender, RoutedEventArgs e) =>
        RunUi("Reload Declarative Plugins", () =>
        {
            _declarativePlugins.ReloadPlugins();
            RefreshDeclarativePluginsUi();
            RefreshPluginWidgetsUi(GetDesktopSanitizedState());
            SetStatusBarMessage($"🔄 {SettingsTranslations.ForLanguage(_uiLanguage)["statusPluginsReloaded"]}");
        });

    internal void BtnOpenPluginsFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_declarativePlugins.PluginsDirectory);
            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _declarativePlugins.PluginsDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            SetStatusBarMessage($"⚠ {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    internal void BtnCreateSamplePlugin_Click(object sender, RoutedEventArgs e) =>
        RunUi("Create Sample Plugin", () =>
        {
            string path = _declarativePlugins.CreateSamplePlugin();
            RefreshDeclarativePluginsUi();
            SetStatusBarMessage($"✨ {string.Format(UiCulture, SettingsTranslations.ForLanguage(_uiLanguage)["statusSamplePluginCreatedFmt"], Path.GetFileName(path))}");
        });

    internal void ChkEnableHaptics_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _settingsView is not { } sv)
            return;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.EnableHaptics = sv.ChkEnableHaptics.IsChecked == true;
        TrySaveConfig("Enable Haptics");
    }

    internal void SldHapticGain_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_settingsView is not { } sv || _configService is null)
            return;
        int gain = (int)Math.Clamp(Math.Round(sv.SldHapticGain.Value), 10, 100);
        if (sv.TxtHapticGainVal is not null)
            sv.TxtHapticGainVal.Text = $"{gain}%";
        if (_suppressEvents)
            return;
        lock (ConfigService.StateSyncRoot)
            _configService.Current.HapticGainPercent = gain;
        ScheduleDebouncedConfigSave("Haptic Gain");
    }

    internal void BtnTestHaptics_Click(object sender, RoutedEventArgs e)
    {
        _haptics.TriggerTestPulse(HapticEffectKind.Impact);
        SetStatusBarMessage($"🔊 {SettingsTranslations.ForLanguage(_uiLanguage)["statusSubBassPulseSent"]}");
    }

    internal void HardwareSetting_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _settingsView is not { } sv)
            return;
        bool apiEnabled = sv.ChkEnableHardwareApi.IsChecked == true;
        bool actionsEnabled = apiEnabled && sv.ChkEnableHardwareActions.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.EnableHardwareApi = apiEnabled;
            _configService.Current.EnableHardwareActions = actionsEnabled;
            _configService.Current.EnableHardwareUdp = sv.ChkEnableHardwareUdp.IsChecked == true;
            _configService.Current.EnablePrometheusMetrics = sv.ChkEnablePrometheusMetrics.IsChecked == true;
        }
        bool prevSuppress = _suppressEvents;
        _suppressEvents = true;
        try
        {
            if (!apiEnabled)
                sv.ChkEnableHardwareActions.IsChecked = false;
            sv.ChkEnableHardwareActions.IsEnabled = apiEnabled;
        }
        finally
        {
            _suppressEvents = prevSuppress;
        }
        TrySaveConfig("Hardware Bridge Toggles");
        RefreshHardwareStatusUi(GetDesktopSanitizedState());
        RefreshWebServerUi();
    }

    private string _lastOpenDeckStatusKey = "";
    private string _lastOpenDeckStatusArg = "";

    internal void RefreshOpenDeckStatusUi()
    {
        if (_settingsView?.TxtOpenDeckStatus is not { } statusBlock || string.IsNullOrEmpty(_lastOpenDeckStatusKey))
            return;
        var t = SettingsTranslations.ForLanguage(_uiLanguage);
        statusBlock.Text = string.IsNullOrEmpty(_lastOpenDeckStatusArg)
            ? t[_lastOpenDeckStatusKey]
            : string.Format(t[_lastOpenDeckStatusKey], _lastOpenDeckStatusArg);
    }

    internal void BtnInstallOpenDeckPlugin_Click(object sender, RoutedEventArgs e) =>
        InstallDeckPluginTarget(OpenDeckPluginPackager.GetOpenDeckPluginsDirectory());

    internal void BtnInstallElgatoPlugin_Click(object sender, RoutedEventArgs e) =>
        InstallDeckPluginTarget(OpenDeckPluginPackager.GetElgatoPluginsDirectory());

    internal void BtnInstallStreamDockPlugin_Click(object sender, RoutedEventArgs e) =>
        InstallDeckPluginTarget(OpenDeckPluginPackager.GetStreamDockPluginsDirectory());

    internal void BtnInstallCustomDeckPlugin_Click(object sender, RoutedEventArgs e)
    {
        var t = SettingsTranslations.ForLanguage(_uiLanguage);
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = t["openDeckCustomFolderTitle"]
        };
        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName))
            return;

        string chosen = dialog.FolderName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string targetDir = Path.GetFileName(chosen).EndsWith(".sdPlugin", StringComparison.OrdinalIgnoreCase)
            ? chosen
            : Path.Combine(chosen, OpenDeckPluginPackager.PluginFolderName);
        InstallDeckPluginTarget(targetDir);
    }

    private void InstallDeckPluginTarget(string targetDir)
    {
        int port;
        lock (ConfigService.StateSyncRoot)
            port = _webServer.IsRunning && _webServer.CurrentPort > 0 ? _webServer.CurrentPort : _configService.Current.WebServerPort;
        string? thumbprint = _webServer.CertificateFingerprint;
        if (string.IsNullOrWhiteSpace(thumbprint))
        {
            using var existingCert = WebHttpsCertificate.TryLoadExistingWithoutRegenerating();
            thumbprint = existingCert?.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256);
        }

        _webServer.SyncHardwareDiscoveryFile();
        var res = OpenDeckPluginPackager.InstallToDirectory(
            targetDir,
            port,
            thumbprint,
            _configService.ConfigFilePath,
            requireBinary: true);

        if (res.Success)
        {
            _lastOpenDeckStatusKey = "openDeckInstallOk";
            _lastOpenDeckStatusArg = res.TargetPath;
        }
        else if (res.ErrorKind == "missing_binary")
        {
            _lastOpenDeckStatusKey = "openDeckInstallMissingBinary";
            _lastOpenDeckStatusArg = "";
        }
        else if (res.ErrorKind is "symlink" or "invalid_path")
        {
            _lastOpenDeckStatusKey = "";
            _lastOpenDeckStatusArg = "";
            if (_settingsView?.TxtOpenDeckStatus is { } errBlock)
                errBlock.Text = res.Message;
        }
        else
        {
            _lastOpenDeckStatusKey = "openDeckInstallLocked";
            _lastOpenDeckStatusArg = res.Message;
        }

        RefreshOpenDeckStatusUi();
        string msg = _settingsView?.TxtOpenDeckStatus?.Text ?? res.Message;
        SetStatusBarMessage(res.Success ? $"✓ {msg}" : $"⚠ {msg}");
    }

    internal void BtnExportOpenDeckZip_Click(object sender, RoutedEventArgs e)
    {
        var t = SettingsTranslations.ForLanguage(_uiLanguage);
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = t["openDeckExportZipBtn"],
            FileName = $"{OpenDeckPluginPackager.PluginUuid}.streamDeckPlugin",
            Filter = t["openDeckExportFilter"],
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true)
            return;

        int port;
        lock (ConfigService.StateSyncRoot)
            port = _webServer.IsRunning && _webServer.CurrentPort > 0 ? _webServer.CurrentPort : _configService.Current.WebServerPort;
        string? thumbprint = _webServer.CertificateFingerprint;
        if (string.IsNullOrWhiteSpace(thumbprint))
        {
            using var existingCert = WebHttpsCertificate.TryLoadExistingWithoutRegenerating();
            thumbprint = existingCert?.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256);
        }

        var res = OpenDeckPluginPackager.ExportToZip(
            dialog.FileName,
            port,
            thumbprint,
            _configService.ConfigFilePath,
            requireBinary: false);

        if (res.Success)
        {
            _lastOpenDeckStatusKey = res.BinaryBundled ? "openDeckExportOk" : "openDeckExportNoBinaryWarn";
            _lastOpenDeckStatusArg = res.TargetPath;
            RefreshOpenDeckStatusUi();
        }
        else
        {
            _lastOpenDeckStatusKey = "";
            _lastOpenDeckStatusArg = "";
            if (_settingsView?.TxtOpenDeckStatus is { } statusBlock)
                statusBlock.Text = res.Message;
        }

        string msg = _settingsView?.TxtOpenDeckStatus?.Text ?? res.Message;
        SetStatusBarMessage(res.Success && res.BinaryBundled ? $"✓ {msg}" : $"⚠ {msg}");
    }

    internal void McpSetting_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _settingsView is not { } sv)
            return;
        bool mcpEnabled = sv.ChkEnableMcpServer.IsChecked == true;
        bool writeEnabled = mcpEnabled && sv.ChkEnableMcpWriteTools.IsChecked == true;
        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.EnableMcpServer = mcpEnabled;
            _configService.Current.EnableMcpWriteTools = writeEnabled;
        }
        bool prevSuppress = _suppressEvents;
        _suppressEvents = true;
        try
        {
            if (!mcpEnabled)
                sv.ChkEnableMcpWriteTools.IsChecked = false;
            sv.ChkEnableMcpWriteTools.IsEnabled = mcpEnabled;
        }
        finally
        {
            _suppressEvents = prevSuppress;
        }
        TrySaveConfig("MCP Server Settings");
    }

    internal void BtnSaveHardwareSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv)
            return;
        string host = sv.TxtHardwareUdpHost.Text.Trim();
        if (!HardwareTelemetryBridgeService.IsAllowedLocalOrLanHost(host, out _))
        {
            SetStatusBarMessage($"⚠ {SettingsTranslations.ForLanguage(_uiLanguage)["statusUdpHostPrivateOnly"]}");
            return;
        }
        bool hasPort = int.TryParse(sv.TxtHardwareUdpPort.Text.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int udpPort);
        int savedPort;
        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.HardwareUdpHost = host;
            if (hasPort)
                _configService.Current.HardwareUdpPort = Math.Clamp(udpPort, 1024, 65535);
            savedPort = _configService.Current.HardwareUdpPort;
        }
        sv.TxtHardwareUdpPort.Text = savedPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        TrySaveConfig("Hardware Bridge Settings");
        RefreshHardwareStatusUi(GetDesktopSanitizedState());
        SetStatusBarMessage($"💾 {SettingsTranslations.ForLanguage(_uiLanguage)["statusHardwareBridgeSaved"]}");
    }

    internal void BtnTestHardwareUdp_Click(object sender, RoutedEventArgs e)
    {
        bool ok = _hardwareBridge.SendTestPacket();
        RefreshHardwareStatusUi(GetDesktopSanitizedState(), force: true);
        var st = SettingsTranslations.ForLanguage(_uiLanguage);
        SetStatusBarMessage(ok ? $"📡 {st["statusUdpLedSent"]}" : $"⚠ {st["statusUdpLedInvalidHost"]}");
    }

    internal void RefreshHardwareStatusUi(ShipState s, bool force = false)
    {
        if (_settingsView is not { } sv || (!force && !sv.IsVisible) || sv.TxtHardwareLedStatus is not { } st || _configService is null)
            return;
        string accentHex;
        lock (ConfigService.StateSyncRoot)
            accentHex = _configService.Current.ThemeAccentHex;
        var led = HardwareTelemetrySnapshotBuilder.ResolveLedState(s, accentHex);
        string text = $"LED: {led.Hex} ({led.Pattern} · {led.Reason}) · UDP packets: {_hardwareBridge.PacketsSent}";
        if (!string.Equals(st.Text, text, StringComparison.Ordinal))
            st.Text = text;
    }

    internal void CmbColorAccessibilityMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingsView is not { } sv || _suppressEvents || _configService is null)
            return;

        if (sv.CmbColorAccessibilityMode.SelectedValue is string mode && !string.IsNullOrWhiteSpace(mode))
        {
            lock (ConfigService.StateSyncRoot)
                _configService.Current.ColorAccessibilityMode = ColorAccessibilityCatalog.NormalizeMode(mode);
            TrySaveConfig("Color Accessibility Mode");
            _fileWatcher.RefreshState();
            RenderCockpitSystemCards(GetDesktopSanitizedState());
            ObserveBackgroundTask("Accessibility Palette Broadcast", _webServer.BroadcastStateAsync());
        }
    }

    internal void HeadTrackingOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv || _suppressEvents || _configService is null)
            return;

        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            cfg.EnableHeadTrackingUdp = sv.ChkEnableHeadTrackingUdp.IsChecked == true;
            cfg.OverlayDimOnGuiFocus = sv.ChkOverlayDimOnGuiFocus.IsChecked == true;
            cfg.HeadTrackingCollapseContextWhenDimmed = sv.ChkHeadTrackingCollapseContext.IsChecked == true;
        }
        TrySaveConfig("Head Tracking Options");
        _headTracking.ConfigureFromConfig();
        ApplyHeadTrackingStateToUi(_headTracking.CurrentState);
    }

    internal void SldHeadTrackingDim_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_settingsView is not { } sv)
            return;

        int pct = Math.Clamp((int)Math.Round(sv.SldHeadTrackingDim?.Value ?? 22), 5, 80);
        if (sv.TxtHeadTrackingDimVal is not null)
            sv.TxtHeadTrackingDimVal.Text = $"{pct}%";

        if (_suppressEvents || _configService is null)
            return;

        lock (ConfigService.StateSyncRoot)
            _configService.Current.HeadTrackingDimOpacityPercent = pct;
        ScheduleDebouncedConfigSave("Head Tracking Dim Percent");
        _headTracking.ConfigureFromConfig();
        ApplyHeadTrackingStateToUi(_headTracking.CurrentState);
    }

    internal void BtnSaveHeadTracking_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsView is not { } sv || _configService is null)
            return;

        bool hasPort = int.TryParse(sv.TxtHeadTrackingPort.Text.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int port);
        bool hasYaw = int.TryParse(sv.TxtHeadTrackingYaw.Text.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int yaw);
        bool hasPitch = int.TryParse(sv.TxtHeadTrackingPitch.Text.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int pitch);

        int savedPort, savedYaw, savedPitch;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            if (hasPort)
                cfg.HeadTrackingUdpPort = Math.Clamp(port, 1024, 65535);
            if (hasYaw)
                cfg.HeadTrackingYawThresholdDeg = Math.Clamp(yaw, 8, 70);
            if (hasPitch)
                cfg.HeadTrackingPitchThresholdDeg = Math.Clamp(pitch, 8, 60);
            savedPort = cfg.HeadTrackingUdpPort;
            savedYaw = cfg.HeadTrackingYawThresholdDeg;
            savedPitch = cfg.HeadTrackingPitchThresholdDeg;
        }

        sv.TxtHeadTrackingPort.Text = savedPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        sv.TxtHeadTrackingYaw.Text = savedYaw.ToString(System.Globalization.CultureInfo.InvariantCulture);
        sv.TxtHeadTrackingPitch.Text = savedPitch.ToString(System.Globalization.CultureInfo.InvariantCulture);

        TrySaveConfig("Head Tracking UDP");
        _headTracking.ConfigureFromConfig();
        ApplyHeadTrackingStateToUi(_headTracking.CurrentState);
        SetStatusBarMessage($"💾 OpenTrack UDP 127.0.0.1:{savedPort}");
    }

    internal void ApplyHeadTrackingStateToUi(HeadTrackingOverlayState state)
    {
        _overlayWindow?.ApplyHeadTrackingDim(state.TargetOpacityFactor, state.CollapseSecondaryContext);
        if (_settingsView?.TxtHeadTrackingStatus is { } lbl)
            lbl.Text = state.StatusText;
    }
}


