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
        VelopackApp.Build().Run();

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
