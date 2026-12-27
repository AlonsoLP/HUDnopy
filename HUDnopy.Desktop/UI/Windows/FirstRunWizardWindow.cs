// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Windows/FirstRunWizardWindow.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Guided 4-step First-Run Wizard (Language, Paths, Theme/Web HUD, Optional AI/Voice).
// -----------------------------------------------------------------------------

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HUDnopy.Localization;
using HUDnopy.Models;
using HUDnopy.Services;

namespace HUDnopy.UI;

/// <summary>
/// Sleek 4-step dark HUD onboarding modal shown on fresh installs (or reopened from Settings -> About).
/// </summary>
public sealed class FirstRunWizardWindow : Window
{
    private readonly ConfigService _configService;
    private readonly WebServerService? _webServer;
    private readonly System.Windows.Controls.ComboBox _cmbLang;
    private readonly System.Windows.Controls.TextBox _txtJournal;
    private readonly System.Windows.Controls.TextBox _txtBinds;
    private readonly System.Windows.Controls.ComboBox _cmbTheme;
    private readonly System.Windows.Controls.CheckBox _chkWebHud;
    private readonly System.Windows.Controls.CheckBox _chkUpdateCheck;
    private readonly System.Windows.Controls.CheckBox _chkAiCopilot;
    private readonly TextBlock _txtStepTitle;
    private readonly TextBlock _txtThemeImportStatus;
    private readonly UIElement[] _steps;
    private readonly System.Windows.Controls.Button _btnBack;
    private readonly System.Windows.Controls.Button _btnNext;
    private int _stepIndex;
    private bool _importedGameTheme;
    private readonly Func<(string? Accent, string? Secondary)>? _importedThemeGetter;
    private readonly DispatcherTimer _pathCheckTimer;
    private int _pathCheckSeq;

    public FirstRunWizardWindow(ConfigService configService, Window? owner = null, WebServerService? webServer = null)
    {
        _configService = configService;
        _webServer = webServer;
        if (owner is not null) Owner = owner;

        string initialLanguage;
        string initialJournalPath;
        string initialBindingsPath;
        string initialAccentHex;
        string initialSecondaryHex;
        bool initialAutoStartWeb;
        bool initialAiCopilot;
        bool initialAutoUpdateCheck;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            initialLanguage = cfg.InterfaceLanguage;
            initialJournalPath = cfg.JournalFolderPath;
            initialBindingsPath = cfg.BindingsFolderPath;
            initialAccentHex = cfg.ThemeAccentHex;
            initialSecondaryHex = cfg.ThemeSecondaryHex;
            initialAutoStartWeb = cfg.AutoStartWebServer;
            initialAiCopilot = cfg.EnableAiCopilot;
            initialAutoUpdateCheck = cfg.EnableAutoUpdateCheck;
        }

        Title = $"HUDnopy v{HttpClientHeaderDefaults.ProductVersion} — Setup Wizard";
        Width = 620;
        Height = 500;
        MinWidth = 560;
        MinHeight = 460;
        WindowStartupLocation = owner is not null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        SetResourceReference(BackgroundProperty, "HudBgBrush");
        SetResourceReference(ForegroundProperty, "HudTextBrush");

        var root = new DockPanel { Margin = new Thickness(20) };

        _txtStepTitle = new TextBlock { FontWeight = FontWeights.Bold, FontSize = 15, Margin = new Thickness(0, 0, 0, 12) };
        _txtStepTitle.SetResourceReference(TextBlock.ForegroundProperty, "HudAccentBrush");
        DockPanel.SetDock(_txtStepTitle, Dock.Top);
        root.Children.Add(_txtStepTitle);

        // Navigation footer
        var footer = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        _btnBack = new System.Windows.Controls.Button { Content = "← Back", MinWidth = 96, MinHeight = 38, Padding = new Thickness(12, 6, 12, 6) };
        _btnBack.SetResourceReference(StyleProperty, "HudButtonStyle");
        _btnBack.Click += (_, _) => ShowStep(_stepIndex - 1);
        DockPanel.SetDock(_btnBack, Dock.Left);

        _btnNext = new System.Windows.Controls.Button { Content = "Next →", MinWidth = 110, MinHeight = 38, Padding = new Thickness(12, 6, 12, 6), HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        _btnNext.SetResourceReference(StyleProperty, "HudButtonStyle");
        _btnNext.Click += (_, _) =>
        {
            if (_steps is not null && _stepIndex < _steps.Length - 1) ShowStep(_stepIndex + 1);
            else SaveAndClose();
        };
        DockPanel.SetDock(_btnNext, Dock.Right);

        footer.Children.Add(_btnBack);
        footer.Children.Add(_btnNext);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        // Step 1: Language (same ComboBoxItem pattern as Settings so closed & open states render cleanly)
        _cmbLang = new System.Windows.Controls.ComboBox
        {
            MinHeight = 38,
            Width = 240,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            SelectedValuePath = "Tag"
        };
        (string Code, string Label)[] languages =
        [
            ("es-ES", "Español"),
            ("en-GB", "English"),
            ("fr-FR", "Français"),
            ("de-DE", "Deutsch"),
            ("ru-RU", "Русский"),
            ("pt-BR", "Português (Brasil)")
        ];
        foreach (var (code, label) in languages)
            _cmbLang.Items.Add(new ComboBoxItem { Content = label, Tag = code });
        _cmbLang.SelectedValue = initialLanguage;
        if (_cmbLang.SelectedIndex < 0)
            _cmbLang.SelectedIndex = 1;
        var step1 = BuildStepPanel(
            "Select your preferred interface and COVAS language:",
            _cmbLang);

        // Step 2: Elite Dangerous paths with native FolderBrowserDialog pickers
        _txtJournal = MakeTextBox(initialJournalPath);
        _txtBinds = MakeTextBox(initialBindingsPath);
        var lblJournal = MakeMutedLabel("Elite Dangerous Journal folder (Checking...):");
        var lblBinds = MakeMutedLabel("Bindings folder (Checking...):");
        async Task RefreshPathStatusAsync()
        {
            int seq = Interlocked.Increment(ref _pathCheckSeq);
            try
            {
                string jPath = _txtJournal.Text.Trim();
                string bPath = _txtBinds.Text.Trim();
                (bool jOk, bool bOk) = await Task.Run(() =>
                    (!string.IsNullOrWhiteSpace(jPath) && Directory.Exists(jPath),
                     !string.IsNullOrWhiteSpace(bPath) && Directory.Exists(bPath)));
                if (seq != Volatile.Read(ref _pathCheckSeq) || Dispatcher.HasShutdownStarted)
                    return;
                lblJournal.Text = $"Elite Dangerous Journal folder ({(jOk ? "✓ Detected" : "⚠ Folder not found yet")}):";
                lblBinds.Text = $"Bindings folder ({(bOk ? "✓ Detected" : "⚠ Folder not found yet")}):";
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("Wizard.Paths", ex.Message);
            }
        }
        _pathCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _pathCheckTimer.Tick += (_, _) =>
        {
            _pathCheckTimer.Stop();
            _ = RefreshPathStatusAsync();
        };
        Closed += (_, _) =>
        {
            _pathCheckTimer.Stop();
            Interlocked.Increment(ref _pathCheckSeq);
        };
        void SchedulePathCheck()
        {
            _pathCheckTimer.Stop();
            _pathCheckTimer.Start();
        }
        _txtJournal.TextChanged += (_, _) => SchedulePathCheck();
        _txtBinds.TextChanged += (_, _) => SchedulePathCheck();
        _ = RefreshPathStatusAsync();

        var journalRow = BuildFolderPickerRow(_txtJournal, "Select Elite Dangerous Journal folder", () => _ = RefreshPathStatusAsync());
        var bindsRow = BuildFolderPickerRow(_txtBinds, "Select Elite Dangerous Bindings folder", () => _ = RefreshPathStatusAsync());

        var step2 = new StackPanel();
        step2.Children.Add(lblJournal);
        step2.Children.Add(journalRow);
        step2.Children.Add(lblBinds);
        step2.Children.Add(bindsRow);

        // Step 3: Theme + Web HUD (ComboBoxItem pattern so closed state shows clean theme name)
        _cmbTheme = new System.Windows.Controls.ComboBox
        {
            MinHeight = 38,
            Width = 280,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left
        };
        int matchedPresetIdx = -1;
        for (int i = 0; i < ConfigService.Presets.Count; i++)
        {
            var preset = ConfigService.Presets[i];
            if (string.Equals(preset.AccentHex, initialAccentHex, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(preset.SecondaryHex, initialSecondaryHex, StringComparison.OrdinalIgnoreCase))
            {
                matchedPresetIdx = i;
                break;
            }
        }
        if (matchedPresetIdx < 0)
        {
            _cmbTheme.Items.Add(new ComboBoxItem
            {
                Content = $"Custom ({initialAccentHex} / {initialSecondaryHex})",
                Tag = null
            });
            matchedPresetIdx = 0;
        }
        foreach (var preset in ConfigService.Presets)
            _cmbTheme.Items.Add(new ComboBoxItem { Content = preset.Name, Tag = preset });
        _cmbTheme.SelectedIndex = matchedPresetIdx;
        string? importedAccentHex = null;
        string? importedSecondaryHex = null;
        _cmbTheme.SelectionChanged += (_, _) =>
        {
            _importedGameTheme = false;
            importedAccentHex = null;
            importedSecondaryHex = null;
        };
        _txtThemeImportStatus = MakeMutedLabel("");
        var btnImportGame = new System.Windows.Controls.Button { Content = "🎨 Import from Elite HUD / EDHM", MinHeight = 38, Padding = new Thickness(12, 6, 12, 6), HorizontalAlignment = System.Windows.HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 4) };
        btnImportGame.SetResourceReference(StyleProperty, "HudButtonStyle");
        btnImportGame.Click += (_, _) =>
        {
            if (GameHudThemeImportService.TryImportGameTheme(out string acc, out string sec, out string src))
            {
                _importedGameTheme = true;
                importedAccentHex = acc;
                importedSecondaryHex = sec;
                _txtThemeImportStatus.Text = $"✓ Imported {acc} / {sec} from {src} (will apply on Finish)";
            }
            else
            {
                _importedGameTheme = false;
                importedAccentHex = null;
                importedSecondaryHex = null;
                _txtThemeImportStatus.Text = "No GraphicsConfigurationOverride.xml or EDHM UI profile found.";
            }
        };
        _importedThemeGetter = () => (importedAccentHex, importedSecondaryHex);
        _chkWebHud = MakeCheckBox(
            "Auto-start embedded Web HUD server (for tablet / second monitor)",
            initialAutoStartWeb,
            new Thickness(0, 12, 0, 0));

        var txtCertStatus = MakeMutedLabel("");
        var btnTrustCert = new System.Windows.Controls.Button
        {
            Content = "🔒 Trust HTTPS Cert (PWA)",
            MinHeight = 38,
            Padding = new Thickness(12, 6, 12, 6),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            Margin = new Thickness(0, 8, 0, 2)
        };
        btnTrustCert.SetResourceReference(StyleProperty, "HudButtonStyle");
        void RefreshWizardCertUi(bool updateStatusText = true)
        {
            bool trusted;
            if (_webServer is { IsRunning: true })
            {
                trusted = _webServer.IsCertificateTrusted;
            }
            else if (WebHttpsCertificate.HasSavedCertificate())
            {
                try
                {
                    using var existingCert = WebHttpsCertificate.TryLoadExistingWithoutRegenerating();
                    trusted = existingCert is not null && WebHttpsCertificate.IsTrustedInCurrentUserRoot(existingCert);
                }
                catch
                {
                    trusted = false;
                }
            }
            else
            {
                trusted = false;
            }
            btnTrustCert.Content = trusted ? "🔓 Remove Trusted HTTPS Cert" : "🔒 Trust HTTPS Cert (PWA)";
            if (updateStatusText && trusted)
                txtCertStatus.Text = "✓ Local HTTPS certificate is trusted in Windows (PWA ready).";
        }
        RefreshWizardCertUi();
        btnTrustCert.Click += (_, _) =>
        {
            try
            {
                bool ok;
                string msg;
                if (_webServer is { IsRunning: true })
                {
                    ok = _webServer.IsCertificateTrusted
                        ? _webServer.TryUntrustCertificate(out msg)
                        : _webServer.TryTrustCertificate(out msg);
                }
                else
                {
                    var allAddresses = WebServerService.GetNetworkInterfaces()
                        .SelectMany(static item => item.Addresses)
                        .Distinct()
                        .ToArray();
                    using var cert = WebHttpsCertificate.LoadOrCreate(allAddresses);
                    ok = WebHttpsCertificate.IsTrustedInCurrentUserRoot(cert)
                        ? WebHttpsCertificate.UntrustFromCurrentUserRoot(cert, out msg)
                        : WebHttpsCertificate.TrustInCurrentUserRoot(cert, out msg);
                }
                txtCertStatus.Text = ok ? $"✓ {msg}" : $"⚠ {msg}";
                RefreshWizardCertUi(updateStatusText: false);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("Wizard.Cert", $"Failed to update HTTPS certificate trust: {ex.Message}");
                txtCertStatus.Text = $"⚠ {ex.Message}";
            }
        };
        var step3 = BuildStepPanel("Choose a cockpit HUD theme or import your in-game colors:", _cmbTheme, btnImportGame, _txtThemeImportStatus, _chkWebHud, btnTrustCert, txtCertStatus);

        // Step 4: Optional AI & Updates (100% opt-in)
        _chkAiCopilot = MakeCheckBox(
            "Enable COVAS AI Copilot (configure Ollama/Gemini/OpenAI later in Settings)",
            initialAiCopilot,
            new Thickness(0, 8, 0, 8));
        _chkUpdateCheck = MakeCheckBox(
            "Check GitHub Releases on startup for new HUDnopy versions (opt-in)",
            initialAutoUpdateCheck,
            new Thickness(0, 4, 0, 0));
        var step4 = BuildStepPanel(
            "All external integrations (Spansh, EDSM, Inara, Frontier cAPI, Discord, AI) are strictly opt-in and can be toggled anytime in Settings:",
            _chkAiCopilot, _chkUpdateCheck);

        _steps = [step1, step2, step3, step4];
        var bodyHost = new Grid();
        foreach (var s in _steps) bodyHost.Children.Add(s);
        var bodyScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            PanningMode = PanningMode.VerticalOnly,
            Content = bodyHost
        };
        root.Children.Add(bodyScroll);

        Content = root;
        ShowStep(0);
    }

    private void ShowStep(int idx)
    {
        _stepIndex = Math.Clamp(idx, 0, _steps.Length - 1);
        string[] titles =
        [
            "STEP 1/4 — LANGUAGE",
            "STEP 2/4 — ELITE DANGEROUS PATHS",
            "STEP 3/4 — HUD THEME & WEB HUD",
            "STEP 4/4 — OPTIONAL AI & UPDATES"
        ];
        _txtStepTitle.Text = titles[_stepIndex];
        for (int i = 0; i < _steps.Length; i++)
            _steps[i].Visibility = i == _stepIndex ? Visibility.Visible : Visibility.Collapsed;
        _btnBack.IsEnabled = _stepIndex > 0;
        _btnNext.Content = _stepIndex == _steps.Length - 1 ? "✓ Finish" : "Next →";
    }

    private void SaveAndClose()
    {
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            if (_cmbLang.SelectedValue is string lang && !string.IsNullOrWhiteSpace(lang))
                cfg.InterfaceLanguage = lang;
            if (!string.IsNullOrWhiteSpace(_txtJournal.Text))
                cfg.JournalFolderPath = _txtJournal.Text.Trim();
            if (!string.IsNullOrWhiteSpace(_txtBinds.Text))
            {
                string newBindsFolder = _txtBinds.Text.Trim();
                if (!string.Equals(cfg.BindingsFolderPath, newBindsFolder, StringComparison.OrdinalIgnoreCase))
                    cfg.SelectedBindsFile = "";
                cfg.BindingsFolderPath = newBindsFolder;
            }
            if (_importedGameTheme && _importedThemeGetter is not null)
            {
                var (impAcc, impSec) = _importedThemeGetter();
                if (!string.IsNullOrWhiteSpace(impAcc) && !string.IsNullOrWhiteSpace(impSec))
                {
                    cfg.ThemeName = "Personalizado";
                    cfg.ThemeAccentHex = impAcc;
                    cfg.ThemeSecondaryHex = impSec;
                }
            }
            else if (_cmbTheme.SelectedItem is ComboBoxItem { Tag: HudThemePreset preset })
            {
                cfg.ThemeName = preset.Name;
                cfg.ThemeAccentHex = preset.AccentHex;
                cfg.ThemeSecondaryHex = preset.SecondaryHex;
            }
            cfg.AutoStartWebServer = _chkWebHud.IsChecked == true;
            cfg.EnableAiCopilot = _chkAiCopilot.IsChecked == true;
            cfg.EnableAutoUpdateCheck = _chkUpdateCheck.IsChecked == true;
            cfg.HasCompletedFirstRunWizard = true;
        }
        try
        {
            _configService.Save();
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Wizard", $"Failed to save wizard configuration: {ex.Message}");
        }
        DialogResult = true;
    }

    private static System.Windows.Controls.CheckBox MakeCheckBox(string label, bool isChecked, Thickness margin)
    {
        var tb = new TextBlock
        {
            Text = label,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        var cb = new System.Windows.Controls.CheckBox
        {
            Content = tb,
            IsChecked = isChecked,
            MinHeight = 44,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = margin
        };
        cb.SetResourceReference(StyleProperty, "HudToggleSwitchStyle");
        cb.SetResourceReference(ForegroundProperty, "HudTextBrush");
        return cb;
    }

    private static StackPanel BuildStepPanel(string intro, params UIElement[] controls)
    {
        var sp = new StackPanel();
        sp.Children.Add(MakeMutedLabel(intro));
        foreach (var c in controls) sp.Children.Add(c);
        return sp;
    }

    private static TextBlock MakeMutedLabel(string text)
    {
        var tb = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6), FontSize = 12 };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "HudMutedBrush");
        return tb;
    }

    private static System.Windows.Controls.TextBox MakeTextBox(string initial)
    {
        var tb = new System.Windows.Controls.TextBox
        {
            Text = initial ?? "",
            MinHeight = 38,
            Padding = new Thickness(8, 5, 8, 5),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        tb.SetResourceReference(BackgroundProperty, "HudBgBrush");
        tb.SetResourceReference(ForegroundProperty, "HudTextBrush");
        tb.SetResourceReference(BorderBrushProperty, "HudBorderBrush");
        return tb;
    }

    private Grid BuildFolderPickerRow(System.Windows.Controls.TextBox targetBox, string description, Action onChanged)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(targetBox, 0);
        row.Children.Add(targetBox);

        var btnBrowse = new System.Windows.Controls.Button
        {
            Content = "📂",
            ToolTip = description,
            MinWidth = 42,
            MinHeight = 38,
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(8, 0, 0, 0)
        };
        btnBrowse.SetResourceReference(StyleProperty, "HudButtonStyle");
        btnBrowse.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = description,
                InitialDirectory = Directory.Exists(targetBox.Text.Trim())
                    ? targetBox.Text.Trim()
                    : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            };
            if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            {
                targetBox.Text = dialog.FolderName;
                onChanged();
            }
        };
        Grid.SetColumn(btnBrowse, 1);
        row.Children.Add(btnBrowse);
        return row;
    }
}
