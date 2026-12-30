// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.OpenDeckBridge/Program.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Entry point for the standalone OpenAction / Stream Deck bridge.
// -----------------------------------------------------------------------------

using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace HUDnopy.OpenDeckBridge;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        TaskScheduler.UnobservedTaskException += (_, e) => e.SetObserved();
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try
            {
                string name = e.ExceptionObject?.GetType().Name ?? "UnknownError";
                Console.Error.WriteLine($"OpenDeckBridge unhandled error: {name}");
            }
            catch { }
        };

        if (!BridgeConfigLoader.TryParseLaunchArgs(args, out var launchArgs, out _) || launchArgs is null)
            return 2;

        var staticConfig = BridgeConfigLoader.LoadStaticConfig();
        using var cts = new CancellationTokenSource();
        PosixSignalRegistration? sigtermReg = null;

        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            try { cts.Cancel(); } catch { }
        };

        try
        {
            Console.CancelKeyPress += onCancel;
            if (!OperatingSystem.IsWindows())
            {
                sigtermReg = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
                {
                    ctx.Cancel = true;
                    try { cts.Cancel(); } catch { }
                });
            }

            using var engine = new OpenDeckBridgeEngine(launchArgs, staticConfig);
            await engine.RunAsync(cts.Token).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            try { Console.Error.WriteLine($"OpenDeckBridge fatal error: {ex.GetType().Name}"); } catch { }
            return 1;
        }
        finally
        {
            sigtermReg?.Dispose();
            Console.CancelKeyPress -= onCancel;
        }
    }
}
