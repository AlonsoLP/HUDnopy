// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Headless/HeadlessOptions.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Strongly-typed CLI argument parser for the HUDnopy headless host.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;

namespace HUDnopy.Headless;

/// <summary>
/// Parsed command-line options accepted by <c>HUDnopy.Headless</c>.
/// </summary>
public sealed record HeadlessOptions(
    int? Port,
    string? JournalFolder,
    string? BindingsFolder,
    string? ConfigPath,
    bool EnableLan,
    bool EnableMcp,
    bool InstallOpenDeckPlugin,
    string? ExportOpenDeckZipPath,
    bool ShowHelp,
    bool ShowVersion,
    string? ErrorMessage,
    bool InstallStreamDockPlugin = false,
    string? InstallDeckPluginDir = null)
{
    public const string UsageText = """
        HUDnopy Headless Host — Cross-platform Elite Dangerous telemetry & Web MFD server

        Usage:
          HUDnopy.Headless [options]

        Options:
          --port <1024-65535>            Override HTTPS Web HUD port (default: config value)
          --journals <dir>               Override Elite Dangerous Journals directory
          --binds <dir>                  Override Elite Dangerous Options/Bindings directory
          --config <file>                Use an alternate config.json path
          --lan                          Enable LAN Web HUD access mode with session PIN
          --mcp                          Enable local loopback-only MCP server (POST /mcp)
          --install-opendeck-plugin      Install com.hudnopy.deck.sdPlugin into OpenDeck and exit
          --install-streamdock-plugin    Install com.hudnopy.deck.sdPlugin into StreamDock and exit
          --install-deck-plugin <dir>    Install com.hudnopy.deck.sdPlugin into a custom folder and exit
          --export-opendeck-plugin <zip> Export com.hudnopy.deck.sdPlugin ZIP archive and exit
          -v, --version                  Print version and exit
          -h, --help                     Show this help text and exit
        """;

    /// <summary>Parses command-line arguments without mutating global state.</summary>
    public static HeadlessOptions Parse(string[] args)
    {
        int? port = null;
        string? journalFolder = null;
        string? bindingsFolder = null;
        string? configPath = null;
        bool enableLan = false;
        bool enableMcp = false;
        bool installOpenDeckPlugin = false;
        bool installStreamDockPlugin = false;
        string? installDeckPluginDir = null;
        string? exportOpenDeckZipPath = null;
        bool showHelp = false;
        bool showVersion = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "-h":
                case "--help":
                    showHelp = true;
                    break;

                case "-v":
                case "--version":
                    showVersion = true;
                    break;

                case "--lan":
                    enableLan = true;
                    break;

                case "--mcp":
                    enableMcp = true;
                    break;

                case "--install-opendeck-plugin":
                    installOpenDeckPlugin = true;
                    break;

                case "--install-streamdock-plugin":
                    installStreamDockPlugin = true;
                    break;

                case "--install-deck-plugin":
                    if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                        return Error("Missing target directory path for --install-deck-plugin.");
                    installDeckPluginDir = args[++i];
                    break;

                case "--export-opendeck-plugin":
                    if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                        return Error("Missing output ZIP path for --export-opendeck-plugin.");
                    exportOpenDeckZipPath = args[++i];
                    break;

                case "--port":
                    if (i + 1 >= args.Length)
                        return Error("Missing value for --port.");
                    if (!int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out int parsedPort) ||
                        parsedPort is < 1024 or > 65535)
                    {
                        return Error($"Invalid port '{args[i]}'. Expected an integer between 1024 and 65535.");
                    }
                    port = parsedPort;
                    break;

                case "--journals":
                    if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                        return Error("Missing directory path for --journals.");
                    journalFolder = args[++i];
                    break;

                case "--binds":
                    if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                        return Error("Missing directory path for --binds.");
                    bindingsFolder = args[++i];
                    break;

                case "--config":
                    if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                        return Error("Missing file path for --config.");
                    configPath = args[++i];
                    break;

                default:
                    return Error($"Unknown argument: '{arg}'. Use --help for supported options.");
            }
        }

        return new HeadlessOptions(port, journalFolder, bindingsFolder, configPath, enableLan, enableMcp, installOpenDeckPlugin, exportOpenDeckZipPath, showHelp, showVersion, null, installStreamDockPlugin, installDeckPluginDir);
    }

    private static HeadlessOptions Error(string message) =>
        new(null, null, null, null, false, false, false, null, false, false, message);
}
