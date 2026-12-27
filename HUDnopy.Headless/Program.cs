// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Headless/Program.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Cross-platform headless host entry point running HUDnopy.Core,
//              Web MFD HTTPS server, SQLite stores, and optional local MCP server.
// -----------------------------------------------------------------------------

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Abstractions;
using HUDnopy.Platform.Linux;
using HUDnopy.Services;

namespace HUDnopy.Headless;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var opts = HeadlessOptions.Parse(args);
        if (opts.ErrorMessage is not null)
        {
            Console.Error.WriteLine($"Error: {opts.ErrorMessage}");
            Console.Error.WriteLine();
            Console.Error.WriteLine(HeadlessOptions.UsageText);
            return 2;
        }

        if (opts.ShowHelp)
        {
            Console.WriteLine(HeadlessOptions.UsageText);
            return 0;
        }

        if (opts.ShowVersion)
        {
            Console.WriteLine($"HUDnopy.Headless v{HttpClientHeaderDefaults.ProductVersion}");
            return 0;
        }

        if (OperatingSystem.IsLinux())
            LinuxPlatformBootstrap.Register();
        else if (!OperatingSystem.IsWindows())
            PlatformServices.SecretProtector = new LinuxSecretProtector();

        using var shutdownCts = new CancellationTokenSource();
        using var shutdownComplete = new ManualResetEventSlim(false);
        PosixSignalRegistration? sigtermReg = null;
        ApplicationServices? services = null;

        static void TryCancel(CancellationTokenSource cts)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        ConsoleCancelEventHandler onCancelKey = (_, e) =>
        {
            e.Cancel = true;
            TryCancel(shutdownCts);
        };
        EventHandler onProcessExit = (_, _) =>
        {
            TryCancel(shutdownCts);
            try { shutdownComplete.Wait(TimeSpan.FromSeconds(5)); } catch (ObjectDisposedException) { }
        };

        try
        {
            Console.CancelKeyPress += onCancelKey;
            AppDomain.CurrentDomain.ProcessExit += onProcessExit;
            if (!OperatingSystem.IsWindows())
            {
                sigtermReg = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
                {
                    ctx.Cancel = true;
                    TryCancel(shutdownCts);
                });
            }

            var configService = !string.IsNullOrWhiteSpace(opts.ConfigPath)
                ? new ConfigService(Path.GetFullPath(opts.ConfigPath.Trim()))
                : new ConfigService();
            lock (ConfigService.StateSyncRoot)
            {
                var cfg = configService.Current;
                if (opts.Port.HasValue)
                    cfg.WebServerPort = opts.Port.Value;
                if (!string.IsNullOrWhiteSpace(opts.JournalFolder))
                    cfg.JournalFolderPath = Path.GetFullPath(opts.JournalFolder.Trim());
                if (!string.IsNullOrWhiteSpace(opts.BindingsFolder))
                    cfg.BindingsFolderPath = Path.GetFullPath(opts.BindingsFolder.Trim());
                if (opts.EnableLan)
                    cfg.WebAccessMode = "code";
                if (opts.EnableMcp)
                    cfg.EnableMcpServer = true;
            }

            services = new ApplicationServices(
                customConfiguration: configService,
                autoStartBackgroundServices: false);

            services.ShipState.Start();
            await services.WebServer.StartAsync().ConfigureAwait(false);
            if (!services.WebServer.IsRunning)
            {
                Console.Error.WriteLine($"Failed to start Web HUD server: {services.WebServer.StatusMessage}");
                return 1;
            }

            Console.WriteLine($"HUDnopy.Headless v{HttpClientHeaderDefaults.ProductVersion} started.");
            Console.WriteLine($"Journals: {services.Configuration.Current.JournalFolderPath}");
            foreach (string url in services.WebServer.GetAccessUrls())
                Console.WriteLine($"Web HUD:  {url}");
            if (!string.IsNullOrWhiteSpace(services.WebServer.SessionCode))
                Console.WriteLine($"LAN PIN:  {services.WebServer.SessionCode}");
            if (services.Configuration.Current.EnableMcpServer)
                Console.WriteLine($"MCP:      https://127.0.0.1:{services.WebServer.CurrentPort}/mcp (loopback only)");
            if (PlatformServices.InputInjector is LinuxInputInjector linuxInput)
            {
                Console.WriteLine($"Input:    {linuxInput.ActiveBackend}");
                if (linuxInput.ActiveBackend == LinuxInputInjector.LinuxInputBackend.None)
                    Console.WriteLine("Hint:     Grant write access to /dev/uinput (group 'input') or install ydotool/xdotool for key injection.");
            }
            Console.WriteLine("Press Ctrl+C to stop.");

            try
            {
                await Task.Delay(Timeout.Infinite, shutdownCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Graceful shutdown requested via SIGINT/SIGTERM.
            }

            return 0;
        }
        finally
        {
            if (services is not null)
            {
                try { await services.WebServer.StopAsync().ConfigureAwait(false); } catch { }
                try { services.Dispose(); } catch { }
            }
            try { (PlatformServices.InputInjector as IDisposable)?.Dispose(); } catch { }
            sigtermReg?.Dispose();
            Console.CancelKeyPress -= onCancelKey;
            AppDomain.CurrentDomain.ProcessExit -= onProcessExit;
            shutdownComplete.Set();
        }
    }
}
