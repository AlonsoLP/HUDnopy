// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/App.xaml.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: WPF application entry point, startup service composition, and integrated Crash Dialog.
// -----------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HUDnopy.Localization;
using HUDnopy.Models;
using HUDnopy.Services;

namespace HUDnopy;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : System.Windows.Application
{
    internal const string SingleInstanceMutexName = "Local\\HUDnopy_8D6B4F39-7E12-4A4E-B7F9-2B9E44C3A108";

    private Mutex? _singleInstanceMutex;
    private int _crashDialogShown;
    private int _recentDispatcherErrors;
    private long _dispatcherErrorWindowStartTicks;
    private AppConfig? _activeConfig;
    private ApplicationServices? _services;

    protected override void OnStartup(StartupEventArgs e)
    {
        var mutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            Shutdown(0);
            return;
        }
        _singleInstanceMutex = mutex;

        RegisterGlobalExceptionHandlers();
        base.OnStartup(e);

        try
        {
            HUDnopy.Platform.Windows.WindowsPlatformBootstrap.Register();
            var services = new ApplicationServices(
                themeApplier: new HUDnopy.UI.WpfThemeApplier(),
                screenCaptureProvider: new HUDnopy.UI.WindowsScreenCaptureProvider(),
                screenshotConverter: new HUDnopy.UI.WpfScreenshotImageConverter(),
                discoveryCardRenderer: new HUDnopy.UI.WpfDiscoveryCardRenderer());
            _services = services;
            _activeConfig = services.Configuration.Current;
            AppDiagnosticsLogger.LogStartupBanner(_activeConfig);
            var mainWindow = new MainWindow(services);
            MainWindow = mainWindow;
            mainWindow.Show();

            if (!_activeConfig.HasCompletedFirstRunWizard)
            {
                var wizard = new HUDnopy.UI.FirstRunWizardWindow(services.Configuration, mainWindow, services.WebServer);
                if (wizard.ShowDialog() == true)
                    mainWindow.RefreshAfterWizard();
            }
        }
        catch (Exception ex)
        {
            try { _services?.Dispose(); } catch { }
            ReleaseSingleInstanceMutex();
            HandleFatalException(ex, "App.OnStartup");
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _services?.Dispose(); } catch { }
        ReleaseSingleInstanceMutex();
        base.OnExit(e);
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        try { (MainWindow as MainWindow)?.CleanupUiResourcesOnShutdown(); } catch { }
        try { _services?.Dispose(); } catch { }
        ReleaseSingleInstanceMutex();
        base.OnSessionEnding(e);
    }

    private void ReleaseSingleInstanceMutex()
    {
        var mutex = Interlocked.Exchange(ref _singleInstanceMutex, null);
        if (mutex is null)
            return;
        try { mutex.ReleaseMutex(); } catch { }
        try { mutex.Dispose(); } catch { }
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            if (!IsCorruptedStateException(args.Exception) &&
                Current?.MainWindow is MainWindow { IsLoaded: true } liveWin &&
                TryRecordRecoverableDispatcherException())
            {
                // Recoverable UI dispatcher exception after startup: keep session alive and notify in status bar
                AppDiagnosticsLogger.Error("WPF.Dispatcher", "Recovered unhandled UI dispatcher exception.", args.Exception);
                try
                {
                    liveWin.SetStatusBarMessage($"⚠ UI Error ({args.Exception.GetType().Name}): {AppDiagnosticsLogger.SanitizeText(args.Exception.Message)}");
                }
                catch
                {
                    // Ignore status bar update errors
                }
                return;
            }

            HandleFatalException(args.Exception, "WPF.Dispatcher");
            Shutdown(1);
        };

        AppDiagnosticsLogger.RegisterProcessExceptionHandlers("HUDnopy.Desktop", (ex, source, isTerminating) =>
        {
            HandleFatalException(ex, source, alreadyLogged: true);
            if (!isTerminating)
            {
                try { Current?.Dispatcher.BeginInvoke(() => Current?.Shutdown(1)); }
                catch { Environment.Exit(1); }
            }
        });

        try
        {
            PresentationTraceSources.Refresh();
            PresentationTraceSources.FreezableSource.Switch.Level = SourceLevels.Error | SourceLevels.Critical;
            PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error | SourceLevels.Critical;
            PresentationTraceSources.DataBindingSource.Listeners.Add(new WpfBindingErrorTraceListener());
        }
        catch
        {
            // Never fail startup if WPF trace listeners are unavailable
        }
    }

    internal static bool IsCorruptedStateException(Exception ex) =>
        AppDiagnosticsLogger.IsCorruptedStateException(ex);

    private sealed class WpfBindingErrorTraceListener : TraceListener
    {
        [ThreadStatic]
        private static System.Text.StringBuilder? _buffer;

        public override void Write(string? message)
        {
            if (string.IsNullOrEmpty(message))
                return;
            (_buffer ??= new System.Text.StringBuilder()).Append(message);
        }

        public override void WriteLine(string? message)
        {
            string combined;
            if (_buffer is { Length: > 0 } sb)
            {
                if (!string.IsNullOrEmpty(message))
                    sb.Append(message);
                combined = sb.ToString();
                sb.Clear();
            }
            else
            {
                combined = message ?? "";
            }

            if (!string.IsNullOrWhiteSpace(combined))
                AppDiagnosticsLogger.Warn("WPF-Binding", combined.Trim());
        }
    }

    private bool TryRecordRecoverableDispatcherException()
    {
        long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        long windowStart = Volatile.Read(ref _dispatcherErrorWindowStartTicks);
        if (windowStart == 0 || nowTicks - windowStart > TimeSpan.FromSeconds(5).Ticks)
        {
            Volatile.Write(ref _dispatcherErrorWindowStartTicks, nowTicks);
            Volatile.Write(ref _recentDispatcherErrors, 1);
            return true;
        }

        return Interlocked.Increment(ref _recentDispatcherErrors) < 5;
    }

    private void HandleFatalException(Exception ex, string source, bool alreadyLogged = false)
    {
        if (!alreadyLogged)
            AppDiagnosticsLogger.Error(source, "Unhandled fatal exception.", ex);
        if (Interlocked.Exchange(ref _crashDialogShown, 1) != 0)
            return;

        // Release sockets, audio devices, file watchers, and logs before showing crash dialog / Restart button.
        try { _services?.Dispose(); } catch { }

        // Detach any partially initialized / broken MainWindow before pumping ShowDialog()
        // so WPF's ContextLayoutManager does not re-trigger the same layout crash.
        // Release the single-instance mutex on the owning UI thread so the crash dialog Restart button works.
        void DetachBrokenWindowAndReleaseMutex()
        {
            if (Current is { MainWindow: { } brokenWin })
            {
                try { (brokenWin as MainWindow)?.CleanupUiResourcesOnShutdown(); } catch { }
                try { brokenWin.Content = null; } catch { }
                try { brokenWin.Hide(); } catch { }
                try { Current.MainWindow = null; } catch { }
            }
            ReleaseSingleInstanceMutex();
        }
        if (Current?.Dispatcher is { } disp && !disp.CheckAccess())
        {
            try { disp.Invoke(DetachBrokenWindowAndReleaseMutex, System.Windows.Threading.DispatcherPriority.Send, CancellationToken.None, TimeSpan.FromSeconds(2)); } catch { }
        }
        else
        {
            DetachBrokenWindowAndReleaseMutex();
        }
        ReleaseSingleInstanceMutex();

        ShowExceptionDialog(ex, source, _activeConfig, isFatal: true);
    }

    /// <summary>
    /// Displays the unified themed HUDnopy exception dialog with automatic personal-data redaction,
    /// 1-click Support ZIP export, and pre-filled GitHub Issue creation.
    /// </summary>
    public static void ShowExceptionDialog(Exception ex, string source, AppConfig? cfg = null, bool isFatal = false)
    {
        var effectiveCfg = cfg ?? (Current as App)?._activeConfig ?? new AppConfig();
        string sanitizedReport = AppDiagnosticsLogger.BuildSanitizedCrashReport(ex, source, effectiveCfg);

        static void ShowNativeFallback(Exception error)
        {
            try
            {
                System.Windows.MessageBox.Show(
                    $"HUDnopy encountered an unexpected error:\n\n{error.GetType().Name}: {AppDiagnosticsLogger.SanitizeText(error.Message)}\n\n" +
                    $"Diagnostic log:\n{AppDiagnosticsLogger.CurrentLogFilePath}",
                    $"HUDnopy v{HttpClientHeaderDefaults.ProductVersion} — Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch
            {
                // Never throw from fallback crash dialog
            }
        }

        try
        {
            var disp = Current?.Dispatcher;
            if (disp is null || disp.HasShutdownStarted || disp.HasShutdownFinished)
            {
                ShowNativeFallback(ex);
                return;
            }
            if (disp.CheckAccess())
            {
                ShowCrashDialog(ex, source, sanitizedReport, effectiveCfg, isFatal);
            }
            else
            {
                // Probe dispatcher responsiveness with a short timeout so a deadlocked UI thread falls back to native MessageBox
                disp.Invoke(static () => { }, System.Windows.Threading.DispatcherPriority.Send, CancellationToken.None, TimeSpan.FromSeconds(2));
                disp.Invoke(() => ShowCrashDialog(ex, source, sanitizedReport, effectiveCfg, isFatal));
            }
        }
        catch (Exception dlgEx)
        {
            AppDiagnosticsLogger.Error("CrashDialog", "Themed exception dialog failed, falling back to native MessageBox.", dlgEx);
            ShowNativeFallback(ex);
        }
    }

    private static void ShowCrashDialog(Exception ex, string source, string sanitizedReport, AppConfig cfg, bool isFatal)
    {
        System.Windows.Media.Brush ResBrush(string key, byte r, byte g, byte b) =>
            Current?.TryFindResource(key) as System.Windows.Media.Brush
            ?? new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));

        var bg = ResBrush("HudBgBrush", 10, 14, 20);
        var panel = ResBrush("HudPanelAltBrush", 18, 24, 34);
        var accent = ResBrush("HudAccentBrush", 255, 113, 0);
        var danger = ResBrush("HudDangerBrush", 255, 46, 76);
        var textBrush = ResBrush("HudTextBrush", 242, 245, 250);
        var mutedBrush = ResBrush("HudMutedBrush", 138, 150, 168);

        System.Collections.Generic.IReadOnlyDictionary<string, string>? t = TryGetSettingsText(cfg.InterfaceLanguage);
        string Loc(string key, string fallback) =>
            t is not null && t.TryGetValue(key, out string? v) && !string.IsNullOrEmpty(v) ? v : fallback;
        string LocFmt(string key, string fallback, params object[] args)
        {
            string fmt = Loc(key, fallback);
            try { return string.Format(System.Globalization.CultureInfo.CurrentCulture, fmt, args); }
            catch { return string.Format(System.Globalization.CultureInfo.InvariantCulture, fallback, args); }
        }

        var ownerWin = !isFatal && Current?.MainWindow is { IsVisible: true } main ? main : null;
        string severityText = isFatal ? Loc("crashDialogError", "Error") : Loc("crashDialogWarning", "Warning");
        var dialog = new Window
        {
            Title = $"HUDnopy v{HttpClientHeaderDefaults.ProductVersion} — {severityText} ({source})",
            Width = 680,
            Height = 460,
            MinWidth = 520,
            MinHeight = 360,
            Owner = ownerWin,
            WindowStartupLocation = ownerWin is not null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Background = bg,
            Foreground = textBrush,
            Topmost = isFatal
        };

        var root = new DockPanel { Margin = new Thickness(16) };

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        header.Children.Add(new TextBlock
        {
            Text = $"⚠ {ex.GetType().Name}: {AppDiagnosticsLogger.SanitizeText(ex.Message)}",
            Foreground = danger,
            FontWeight = FontWeights.Bold,
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap
        });
        header.Children.Add(new TextBlock
        {
            Text = Loc("crashPrivacyNotice", "Personal data (user paths, API keys, tokens) has been automatically redacted below."),
            Foreground = mutedBrush,
            FontSize = 11.5,
            Margin = new Thickness(0, 4, 0, 0)
        });
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var statusText = new TextBlock
        {
            Foreground = accent,
            FontSize = 11.5,
            Margin = new Thickness(0, 8, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        DockPanel.SetDock(statusText, Dock.Bottom);
        root.Children.Add(statusText);

        var buttons = new WrapPanel { HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        System.Windows.Controls.Button MakeBtn(string label, System.Windows.Media.Brush borderBrush) => new()
        {
            Content = label,
            MinHeight = 38,
            Margin = new Thickness(6, 4, 0, 0),
            Padding = new Thickness(12, 6, 12, 6),
            Background = panel,
            Foreground = textBrush,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            Cursor = System.Windows.Input.Cursors.Hand
        };

        var btnZipIssue = MakeBtn(Loc("crashExportZipIssue", "📦 Export ZIP + GitHub Issue"), accent);
        btnZipIssue.Click += (_, _) =>
        {
            try
            {
                string zipPath = AppDiagnosticsLogger.ExportSupportBundle(cfg, crashReportText: sanitizedReport);
                statusText.Text = LocFmt("crashZipExported", "ZIP exported: {0}", zipPath);
                try { using var _ = Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{zipPath}\"") { UseShellExecute = true }); } catch { }
                string issueUrl = AppDiagnosticsLogger.BuildGitHubIssueUrl(ex, source, cfg);
                using var issueProc = Process.Start(new ProcessStartInfo(issueUrl) { UseShellExecute = true });
            }
            catch (Exception exportEx)
            {
                statusText.Text = LocFmt("crashExportFailed", "Export failed: {0}", AppDiagnosticsLogger.SanitizeText(exportEx.Message));
            }
        };

        var btnCopy = MakeBtn(Loc("crashCopyReport", "📋 Copy Report"), mutedBrush);
        btnCopy.Click += (_, _) =>
        {
            try
            {
                System.Windows.Clipboard.SetText(sanitizedReport);
                statusText.Text = Loc("crashCopied", "Sanitized crash report copied to clipboard.");
            }
            catch { }
        };

        var btnLogs = MakeBtn(Loc("crashOpenLogs", "📂 Open Logs"), mutedBrush);
        btnLogs.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(AppDiagnosticsLogger.LogsDirectory);
                using var _ = Process.Start(new ProcessStartInfo(AppDiagnosticsLogger.LogsDirectory) { UseShellExecute = true });
            }
            catch { }
        };

        buttons.Children.Add(btnZipIssue);
        buttons.Children.Add(btnCopy);
        buttons.Children.Add(btnLogs);

        if (isFatal)
        {
            var btnRestart = MakeBtn(Loc("crashRestart", "🔄 Restart HUDnopy"), accent);
            btnRestart.Click += (_, _) =>
            {
                try
                {
                    string? exePath = Environment.ProcessPath;
                    if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
                    {
                        using var _ = Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true });
                    }
                }
                catch { }
                dialog.Close();
            };
            buttons.Children.Add(btnRestart);
        }

        var btnClose = MakeBtn(isFatal ? Loc("crashExit", "Exit") : Loc("crashContinue", "Continue"), danger);
        btnClose.Click += (_, _) => dialog.Close();
        buttons.Children.Add(btnClose);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);

        var reportBox = new System.Windows.Controls.TextBox
        {
            Text = sanitizedReport,
            IsReadOnly = true,
            AcceptsReturn = true,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 11.5,
            Background = panel,
            Foreground = textBrush,
            BorderBrush = mutedBrush,
            Padding = new Thickness(8),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        root.Children.Add(reportBox);

        dialog.Content = root;
        dialog.ShowDialog();
    }

    private static System.Collections.Generic.IReadOnlyDictionary<string, string>? TryGetSettingsText(string? language)
    {
        try
        {
            return SettingsTranslations.ForLanguage(string.IsNullOrWhiteSpace(language) ? "en-GB" : language);
        }
        catch
        {
            return null;
        }
    }
}
