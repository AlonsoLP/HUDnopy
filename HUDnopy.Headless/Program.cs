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

        AppDiagnosticsLogger.RegisterProcessExceptionHandlers("HUDnopy.Headless", (ex, src, _) =>
        {
            try { Console.Error.WriteLine($"Fatal error ({src}): {ex.GetType().Name}: {AppDiagnosticsLogger.SanitizeText(ex.Message)}"); }
            catch { }
        });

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

            string? resolvedConfigPath = null;
            if (!string.IsNullOrWhiteSpace(opts.ConfigPath))
            {
                try { resolvedConfigPath = Path.GetFullPath(opts.ConfigPath.Trim()); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    Console.Error.WriteLine($"Error: Invalid --config path: {ex.Message}");
                    return 2;
                }
            }
            var configService = resolvedConfigPath is not null
                ? new ConfigService(resolvedConfigPath)
                : new ConfigService();

            if (opts.InstallOpenDeckPlugin ||
                opts.InstallStreamDockPlugin ||
                !string.IsNullOrWhiteSpace(opts.InstallDeckPluginDir) ||
                !string.IsNullOrWhiteSpace(opts.ExportOpenDeckZipPath))
            {
                int deckPort = opts.Port ?? configService.Current.WebServerPort;
                using var cert = WebHttpsCertificate.TryLoadExistingWithoutRegenerating();
                string? certSha = cert?.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256);

                int RunDeckInstall(string targetDir)
                {
                    var installRes = OpenDeckPluginPackager.InstallToDirectory(
                        targetDir,
                        deckPort,
                        certSha,
                        configService.ConfigFilePath,
                        requireBinary: true);
                    if (installRes.Success)
                    {
                        bool apiEnabled;
                        bool actionsEnabled;
                        lock (ConfigService.StateSyncRoot)
                        {
                            apiEnabled = configService.Current.EnableHardwareApi;
                            actionsEnabled = apiEnabled && configService.Current.EnableHardwareActions;
                        }
                        OpenDeckPluginPackager.WriteDiscoveryFile(
                            configService.ConfigFilePath,
                            new HardwareDiscoveryInfo(deckPort, certSha ?? "", apiEnabled, actionsEnabled, DateTimeOffset.UtcNow.ToString("O")));
                        Console.WriteLine(installRes.Message);
                        if (string.IsNullOrWhiteSpace(certSha))
                            Console.WriteLine("Note:     No local HTTPS certificate found yet. Start HUDnopy.Headless once to generate it and enable EnableHardwareApi in config.json.");
                        return 0;
                    }
                    Console.Error.WriteLine($"Error: {installRes.Message}");
                    return 1;
                }

                if (opts.InstallOpenDeckPlugin)
                {
                    int rc = RunDeckInstall(OpenDeckPluginPackager.GetOpenDeckPluginsDirectory());
                    if (rc != 0)
                        return rc;
                }

                if (opts.InstallStreamDockPlugin)
                {
                    int rc = RunDeckInstall(OpenDeckPluginPackager.GetStreamDockPluginsDirectory());
                    if (rc != 0)
                        return rc;
                }

                if (!string.IsNullOrWhiteSpace(opts.InstallDeckPluginDir))
                {
                    string resolvedDir;
                    try { resolvedDir = Path.GetFullPath(opts.InstallDeckPluginDir.Trim()); }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                    {
                        Console.Error.WriteLine($"Error: Invalid --install-deck-plugin path: {ex.Message}");
                        return 2;
                    }
                    resolvedDir = Path.TrimEndingDirectorySeparator(resolvedDir);
                    if (!Path.GetFileName(resolvedDir).EndsWith(".sdPlugin", StringComparison.OrdinalIgnoreCase))
                        resolvedDir = Path.Combine(resolvedDir, OpenDeckPluginPackager.PluginFolderName);
                    int rc = RunDeckInstall(resolvedDir);
                    if (rc != 0)
                        return rc;
                }

                if (!string.IsNullOrWhiteSpace(opts.ExportOpenDeckZipPath))
                {
                    string resolvedZipPath;
                    try { resolvedZipPath = Path.GetFullPath(opts.ExportOpenDeckZipPath.Trim()); }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                    {
                        Console.Error.WriteLine($"Error: Invalid --export-opendeck-plugin path: {ex.Message}");
                        return 2;
                    }
                    var exportRes = OpenDeckPluginPackager.ExportToZip(
                        resolvedZipPath,
                        deckPort,
                        certSha,
                        configService.ConfigFilePath,
                        requireBinary: false);
                    if (exportRes.Success)
                    {
                        Console.WriteLine(exportRes.Message);
                        if (!exportRes.BinaryBundled)
                            Console.WriteLine("Warning:  No compiled OpenDeck bridge binary was found in OpenDeck/; the exported ZIP contains manifest/PI files only.");
                    }
                    else
                    {
                        Console.Error.WriteLine($"Error: {exportRes.Message}");
                        return 1;
                    }
                }

                return 0;
            }

            string? resolvedJournalFolder = null;
            if (!string.IsNullOrWhiteSpace(opts.JournalFolder))
            {
                try { resolvedJournalFolder = Path.GetFullPath(opts.JournalFolder.Trim()); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    Console.Error.WriteLine($"Error: Invalid --journals path: {ex.Message}");
                    return 2;
                }
            }

            string? resolvedBindingsFolder = null;
            if (!string.IsNullOrWhiteSpace(opts.BindingsFolder))
            {
                try { resolvedBindingsFolder = Path.GetFullPath(opts.BindingsFolder.Trim()); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    Console.Error.WriteLine($"Error: Invalid --binds path: {ex.Message}");
                    return 2;
                }
            }

            lock (ConfigService.StateSyncRoot)
            {
                var cfg = configService.Current;
                if (opts.Port.HasValue)
                    cfg.WebServerPort = opts.Port.Value;
                if (resolvedJournalFolder is not null)
                    cfg.JournalFolderPath = resolvedJournalFolder;
                if (resolvedBindingsFolder is not null)
                    cfg.BindingsFolderPath = resolvedBindingsFolder;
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

            string journalFolder;
            bool mcpEnabled;
            lock (ConfigService.StateSyncRoot)
            {
                journalFolder = services.Configuration.Current.JournalFolderPath;
                mcpEnabled = services.Configuration.Current.EnableMcpServer;
            }
            Console.WriteLine($"HUDnopy.Headless v{HttpClientHeaderDefaults.ProductVersion} started.");
            Console.WriteLine($"Journals: {journalFolder}");
            foreach (string url in services.WebServer.GetAccessUrls())
                Console.WriteLine($"Web HUD:  {url}");
            if (!string.IsNullOrWhiteSpace(services.WebServer.SessionCode))
                Console.WriteLine($"LAN PIN:  {services.WebServer.SessionCode}");
            if (mcpEnabled)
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
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Error("Headless.Main", "Unhandled fatal exception.", ex);
            try
            {
                Console.Error.WriteLine($"Fatal error: {ex.GetType().Name}: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
                Console.Error.WriteLine($"Diagnostic log: {AppDiagnosticsLogger.CurrentLogFilePath}");
            }
            catch { }
            return 1;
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
