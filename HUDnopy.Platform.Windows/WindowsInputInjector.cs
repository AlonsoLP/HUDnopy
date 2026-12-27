// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Platform.Windows/WindowsInputInjector.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Windows input-injector capability adapter paired with InputSimulatorService.
// -----------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Abstractions;

namespace HUDnopy.Platform.Windows;

/// <summary>
/// Reports Windows <c>SendInput</c> capability and live <c>EliteDangerous64</c> window presence.
/// On Windows, <c>InputSimulatorService</c> executes native Win32 scan-code dispatch directly.
/// </summary>
public sealed class WindowsInputInjector : IInputInjector
{
    private static readonly string[] EliteProcessNames = ["EliteDangerous64", "EliteDangerous32", "EliteDangerous"];

    /// <inheritdoc />
    public bool IsSupported => OperatingSystem.IsWindows();

    /// <inheritdoc />
    public bool IsGameWindowAvailable()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        foreach (string processName in EliteProcessNames)
        {
            Process[] procs;
            try
            {
                procs = Process.GetProcessesByName(processName);
            }
            catch
            {
                continue;
            }

            try
            {
                foreach (var p in procs)
                {
                    try
                    {
                        if (p.MainWindowHandle != IntPtr.Zero)
                            return true;
                    }
                    catch
                    {
                        // Ignore exiting or protected process instances.
                    }
                }
            }
            finally
            {
                foreach (var p in procs)
                {
                    try { p.Dispose(); } catch { }
                }
            }
        }
        return false;
    }

    /// <inheritdoc />
    public Task<bool> SendKeyComboAsync(string keySpec, int holdMs, CancellationToken ct = default) =>
        Task.FromResult(false);

    /// <inheritdoc />
    public Task<bool> SendUnicodeTextAsync(string text, CancellationToken ct = default) =>
        Task.FromResult(false);
}
