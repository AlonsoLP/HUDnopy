// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/Program.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Explicit WPF entry point running VelopackApp startup hooks before
//              WPF initialization or single-instance mutex acquisition.
// -----------------------------------------------------------------------------

using System;
using System.Windows;
using HUDnopy.Services;
using Velopack;

namespace HUDnopy;

/// <summary>
/// Application entry point ensuring Velopack install/update/uninstall hooks execute
/// and exit cleanly before WPF startup or single-instance mutex locking.
/// </summary>
public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        try
        {
            VelopackApp.Build().Run();

            var app = new App();
            app.InitializeComponent();
            app.Run();
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Error("Desktop.Program", "Unhandled startup exception.", ex);
            try
            {
                System.Windows.MessageBox.Show(
                    $"HUDnopy encountered an unexpected startup error:\n\n{ex.GetType().Name}: {AppDiagnosticsLogger.SanitizeText(ex.Message)}\n\n" +
                    $"Diagnostic log:\n{AppDiagnosticsLogger.CurrentLogFilePath}",
                    $"HUDnopy v{HttpClientHeaderDefaults.ProductVersion} — Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch
            {
                // Never throw from native startup fallback dialog
            }
            Environment.ExitCode = 1;
        }
    }
}
