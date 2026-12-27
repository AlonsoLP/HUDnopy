// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Suites/V100CrossPlatformTests.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Regression suite #83 covering pure net10.0 decoupling, Linux/Windows
//              platform adapters, Proton path discovery, ydotool/xdotool argument
//              generation, InputSimulatorService delegation, and Headless CLI parsing.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Abstractions;
using HUDnopy.Headless;
using HUDnopy.Models;
using HUDnopy.Platform.Linux;
using HUDnopy.Platform.Windows;
using HUDnopy.Services;
using HUDnopy.Storage.Repositories;
using HUDnopy.Storage.Sqlite;

namespace HUDnopy.Tests;

internal static partial class Program
{
    private static async Task TestV100Block3CrossPlatformDecouplingAsync()
    {
        string repoRoot = FindRepoRoot();

        // 1. Pure net10.0 target frameworks (zero -windows TFM, zero WPF/WinForms refs)
        string coreCsproj = await File.ReadAllTextAsync(Path.Combine(repoRoot, "HUDnopy.Core", "HUDnopy.Core.csproj"));
        string linuxCsproj = await File.ReadAllTextAsync(Path.Combine(repoRoot, "HUDnopy.Platform.Linux", "HUDnopy.Platform.Linux.csproj"));
        string headlessCsproj = await File.ReadAllTextAsync(Path.Combine(repoRoot, "HUDnopy.Headless", "HUDnopy.Headless.csproj"));

        Assert(coreCsproj.Contains("<TargetFramework>net10.0</TargetFramework>", StringComparison.Ordinal) &&
               linuxCsproj.Contains("<TargetFramework>net10.0</TargetFramework>", StringComparison.Ordinal) &&
               headlessCsproj.Contains("<TargetFramework>net10.0</TargetFramework>", StringComparison.Ordinal),
            "HUDnopy.Core, HUDnopy.Platform.Linux, and HUDnopy.Headless must all target pure net10.0.");

        using var scope = new TempTestDir("v100_xplat");

        // 2. LinuxSecretProtector (AES-256-GCM enc:v1: round-trip, persistence, tamper fail-closed)
        string keyPath = scope.Combine("linux-keystore.key");
        var linuxProt1 = new LinuxSecretProtector(keyPath);
        string cipher = linuxProt1.ProtectString("super-secret-api-key-123");
        Assert(cipher.StartsWith(LinuxSecretProtector.Prefix, StringComparison.Ordinal) &&
               !cipher.Contains("super-secret", StringComparison.Ordinal),
            $"LinuxSecretProtector must emit enc:v1: ciphertext (got '{cipher}').");

        // Re-instantiate with same keystore file -> decrypts identically
        var linuxProt2 = new LinuxSecretProtector(keyPath);
        Assert(linuxProt2.TryUnprotectString(cipher, out string decrypted) &&
               decrypted == "super-secret-api-key-123",
            "LinuxSecretProtector must persist key across instances.");

        // Tamper ciphertext -> must fail closed (return false)
        byte[] rawCipher = Convert.FromBase64String(cipher[LinuxSecretProtector.Prefix.Length..]);
        rawCipher[^1] ^= 0xFF;
        string tampered = LinuxSecretProtector.Prefix + Convert.ToBase64String(rawCipher);
        Assert(!linuxProt2.TryUnprotectString(tampered, out _),
            "Tampered AES-256-GCM ciphertext must fail closed.");

        byte[] rawBytes = Encoding.UTF8.GetBytes("capi-token-bytes");
        byte[] protectedBytes = linuxProt1.Protect(rawBytes);
        Assert(linuxProt2.Unprotect(protectedBytes).SequenceEqual(rawBytes),
            "LinuxSecretProtector binary Protect/Unprotect round-trip failed.");

        // 3. LinuxElitePathResolver (native Steam & Flatpak Steam Proton AppID 359320 auto-discovery)
        string nativeHome = scope.Combine("home-native");
        string nativeProtonRoot = Path.Combine(nativeHome, ".local", "share", "Steam", "steamapps", "compatdata", "359320", "pfx", "drive_c", "users", "steamuser");
        Directory.CreateDirectory(nativeProtonRoot);
        var nativeResolver = new LinuxElitePathResolver(nativeHome);
        Assert(nativeResolver.IsSteamProtonEnvironment &&
               nativeResolver.GetDefaultJournalPath().Contains("359320", StringComparison.Ordinal) &&
               nativeResolver.GetDefaultBindingsPath().Contains("Bindings", StringComparison.Ordinal) &&
               nativeResolver.GetDefaultScreenshotsPath().Contains("Pictures", StringComparison.Ordinal),
            "LinuxElitePathResolver must detect native Steam Proton prefix.");

        string flatpakHome = scope.Combine("home-flatpak");
        string flatpakProtonRoot = Path.Combine(flatpakHome, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam", "steamapps", "compatdata", "359320", "pfx", "drive_c", "users", "steamuser");
        Directory.CreateDirectory(flatpakProtonRoot);
        var flatpakResolver = new LinuxElitePathResolver(flatpakHome);
        Assert(flatpakResolver.IsSteamProtonEnvironment &&
               flatpakResolver.GetDefaultJournalPath().Contains("com.valvesoftware.Steam", StringComparison.Ordinal),
            "LinuxElitePathResolver must detect Flatpak Steam / SteamOS Proton prefix.");

        var emptyResolver = new LinuxElitePathResolver(scope.Combine("home-empty"));
        Assert(!emptyResolver.IsSteamProtonEnvironment,
            "LinuxElitePathResolver must report false when no Proton prefix exists.");

        // 4. LinuxInputInjector (X11 xdotool & Wayland ydotool mapping, ArgumentList, sanitization, InputSimulatorService delegation)
        var capturedCalls = new List<(string Tool, string[] Args)>();
        Task<bool> CaptureRunner(string tool, IReadOnlyList<string> args, CancellationToken _)
        {
            capturedCalls.Add((tool, args.ToArray()));
            return Task.FromResult(true);
        }

        var x11Injector = new LinuxInputInjector(LinuxInputInjector.LinuxInputBackend.Xdotool, CaptureRunner);
        Assert(await x11Injector.SendKeyComboAsync("Key_LeftShift+Key_J", 55), "X11 SendKeyComboAsync failed.");
        Assert(capturedCalls.Count == 1 &&
               capturedCalls[0].Tool == "xdotool" &&
               capturedCalls[0].Args.Contains("Shift_L+j", StringComparer.Ordinal),
            $"Unexpected xdotool args: {string.Join(" ", capturedCalls.FirstOrDefault().Args ?? [])}");

        var waylandInjector = new LinuxInputInjector(LinuxInputInjector.LinuxInputBackend.Ydotool, CaptureRunner);
        Assert(await waylandInjector.SendKeyComboAsync("Key_F1", 40), "Wayland SendKeyComboAsync failed.");
        Assert(capturedCalls.Count == 2 &&
               capturedCalls[1].Tool == "ydotool" &&
               capturedCalls[1].Args.Contains("59:1", StringComparer.Ordinal) &&
               capturedCalls[1].Args.Contains("59:0", StringComparer.Ordinal),
            $"Unexpected ydotool args: {string.Join(" ", capturedCalls.LastOrDefault().Args ?? [])}");

        Assert(await waylandInjector.SendUnicodeTextAsync("Hello\r\n\0World!"), "Wayland SendUnicodeTextAsync failed.");
        Assert(capturedCalls[^1].Args[^1] == "HelloWorld!",
            $"Control characters must be stripped from Linux injected text (got '{capturedCalls[^1].Args[^1]}').");

        // Delegate through InputSimulatorService.InputInjectorOverride
        string bindsDir = scope.Combine("Bindings");
        Directory.CreateDirectory(bindsDir);
        await File.WriteAllTextAsync(Path.Combine(bindsDir, "Custom.4.1.binds"), """
            <?xml version="1.0" encoding="UTF-8" ?>
            <Root PresetName="Custom">
                <LandingGearToggle>
                    <Primary Device="Keyboard" Key="Key_L" />
                    <Secondary Device="{NoDevice}" Key="" />
                </LandingGearToggle>
            </Root>
            """);
        var cfg = CreateIsolatedConfig(scope.Path, "xplat-cfg.json");
        cfg.Current.BindingsFolderPath = bindsDir;
        cfg.Current.SelectedBindsFile = "Custom.4.1.binds";
        var bindings = new BindingsService(cfg);
        bindings.ReloadBindings();
        using var inputSim = new InputSimulatorService(bindings, cfg)
        {
            IsGameDetected = static () => true,
            InputInjectorOverride = x11Injector
        };
        capturedCalls.Clear();
        var (execOk, execMsg) = await inputSim.ExecuteActionAsync("LandingGearToggle");
        Assert(execOk && capturedCalls.Count == 1 && capturedCalls[0].Tool == "xdotool" &&
               capturedCalls[0].Args.Contains("l", StringComparer.Ordinal),
            $"InputSimulatorService must delegate through InputInjectorOverride (ok={execOk}, msg='{execMsg}', calls={capturedCalls.Count}).");

        capturedCalls.Clear();
        var (commsOk, _) = await inputSim.SendCommsChatAsync("/l", "o7 CMDR");
        Assert(commsOk && capturedCalls.Count == 3 &&
               capturedCalls[1].Args[^1] == "/l o7 CMDR",
            $"SendCommsChatAsync must delegate open-key, Unicode text, and submit-key through injector (calls={capturedCalls.Count}).");

        // 5. Windows platform bootstrap & DPAPI round-trip
        WindowsPlatformBootstrap.Register();
        Assert(PlatformServices.SecretProtector is WindowsDpapiSecretProtector &&
               PlatformServices.CertificateTrustStore is WindowsCertificateTrustStore &&
               PlatformServices.InputInjector is WindowsInputInjector &&
               PlatformServices.ElitePathResolver is WindowsElitePathResolver,
            "WindowsPlatformBootstrap.Register must install all 4 Windows adapters.");

        string winCipher = PlatformServices.SecretProtector.ProtectString("win-dpapi-secret");
        Assert(winCipher.StartsWith(WindowsDpapiSecretProtector.Prefix, StringComparison.Ordinal) &&
               PlatformServices.SecretProtector.TryUnprotectString(winCipher, out string winPlain) &&
               winPlain == "win-dpapi-secret",
            "WindowsDpapiSecretProtector round-trip failed.");

        // 6. HeadlessOptions.Parse CLI parsing
        var okOpts = HeadlessOptions.Parse(["--port", "8443", "--journals", "/tmp/j", "--binds", "/tmp/b", "--config", "/tmp/c.json", "--lan", "--mcp"]);
        Assert(okOpts.ErrorMessage is null &&
               okOpts.Port == 8443 &&
               okOpts.JournalFolder == "/tmp/j" &&
               okOpts.BindingsFolder == "/tmp/b" &&
               okOpts.ConfigPath == "/tmp/c.json" &&
               okOpts.EnableLan &&
               okOpts.EnableMcp,
            "HeadlessOptions.Parse failed on valid flags.");

        Assert(HeadlessOptions.Parse(["--help"]).ShowHelp, "--help must set ShowHelp.");
        Assert(HeadlessOptions.Parse(["--version"]).ShowVersion, "--version must set ShowVersion.");
        Assert(HeadlessOptions.Parse(["--port", "80"]).ErrorMessage is not null, "Out-of-range port must return an error.");
        Assert(HeadlessOptions.Parse(["--unknown"]).ErrorMessage is not null, "Unknown flag must return an error.");

        // 7. Block 1 Audit Regression Checks
        // 7a. LinuxElitePathResolver libraryfolders.vdf (Steam Deck microSD / secondary library)
        string deckHome = scope.Combine("home-deck");
        string deckSteam = Path.Combine(deckHome, ".local", "share", "Steam", "steamapps");
        string sdCardLib = scope.Combine("sdcard-steam");
        string sdProtonRoot = Path.Combine(sdCardLib, "steamapps", "compatdata", "359320", "pfx", "drive_c", "users", "steamuser");
        Directory.CreateDirectory(deckSteam);
        Directory.CreateDirectory(sdProtonRoot);
        await File.WriteAllTextAsync(Path.Combine(deckSteam, "libraryfolders.vdf"),
            $"\"libraryfolders\" {{ \"1\" {{ \"path\" \"{sdCardLib.Replace("\\", "\\\\", StringComparison.Ordinal)}\" }} }}");
        var deckResolver = new LinuxElitePathResolver(deckHome);
        Assert(deckResolver.IsSteamProtonEnvironment &&
               deckResolver.GetDefaultJournalPath().StartsWith(sdProtonRoot, StringComparison.Ordinal),
            "LinuxElitePathResolver must discover secondary Steam libraries via libraryfolders.vdf.");

        // 7b. LinuxInputInjector extended keys (X11 + Wayland)
        Assert(LinuxInputInjector.TryMapX11Keysym("Key_Numpad_Enter", out string kpEnter) && kpEnter == "KP_Enter" &&
               LinuxInputInjector.TryMapX11Keysym("Key_CapsLock", out string caps) && caps == "Caps_Lock" &&
               LinuxInputInjector.TryMapX11Keysym("Key_F13", out string f13) && f13 == "F13" &&
               LinuxInputInjector.TryMapX11Keysym("Key_OEM_102", out string oem102) && oem102 == "less" &&
               LinuxInputInjector.TryMapEvdevCode("Key_Numpad_Enter", out int evKpEnter) && evKpEnter == 96 &&
               LinuxInputInjector.TryMapEvdevCode("Key_CapsLock", out int evCaps) && evCaps == 58 &&
               LinuxInputInjector.TryMapEvdevCode("Key_F13", out int evF13) && evF13 == 183 &&
               LinuxInputInjector.TryMapEvdevCode("Key_OEM_102", out int evOem) && evOem == 86,
            "LinuxInputInjector must map extended numpad, lock, F13-F24, and OEM_102 keys.");

        // 7c. SendCommsChatAsync with HOTAS primary + Keyboard secondary fallback
        await File.WriteAllTextAsync(Path.Combine(bindsDir, "Hotas.4.1.binds"), """
            <?xml version="1.0" encoding="UTF-8" ?>
            <Root PresetName="Hotas">
                <QuickCommsPanel>
                    <Primary Device="T16000M" Key="Joy_12" />
                    <Secondary Device="Keyboard" Key="Key_Tab" />
                </QuickCommsPanel>
            </Root>
            """);
        cfg.Current.SelectedBindsFile = "Hotas.4.1.binds";
        bindings.ReloadBindings();
        capturedCalls.Clear();
        var (hotasCommsOk, _) = await inputSim.SendCommsChatAsync("/l", "Fallback check");
        Assert(hotasCommsOk && capturedCalls.Count == 3 &&
               capturedCalls[0].Args.Contains("Tab", StringComparer.Ordinal),
            $"SendCommsChatAsync must skip HOTAS primary and fall back to Keyboard secondary (calls={capturedCalls.Count}).");

        // 7d. ConfigService protector swap cache invalidation + EnableMcpWriteTools normalization
        string swapCfgPath = scope.Combine("swap-cfg.json");
        var swapCfg = new ConfigService(swapCfgPath);
        PlatformServices.SecretProtector = linuxProt1;
        swapCfg.Current.EdsmApiKey = "secret-value-1";
        swapCfg.Current.EnableMcpServer = false;
        swapCfg.Current.EnableMcpWriteTools = true;
        swapCfg.Save();
        string saved1 = await File.ReadAllTextAsync(swapCfgPath);
        Assert(saved1.Contains("\"enc:v1:", StringComparison.Ordinal) &&
               !swapCfg.Current.EnableMcpWriteTools,
            "ConfigService must encrypt with active protector and clear EnableMcpWriteTools when MCP server is disabled.");
        WindowsPlatformBootstrap.Register();
        swapCfg.Save();
        string saved2 = await File.ReadAllTextAsync(swapCfgPath);
        Assert(saved2.Contains("\"dpapi:", StringComparison.Ordinal),
            "ConfigService must invalidate _secretProtectionCache when PlatformServices.SecretProtector changes.");

        // 7e. AppDiagnosticsLogger redacts enc:v1: blobs and Unix /home/<user> paths
        string redactedEnc = AppDiagnosticsLogger.SanitizeText("err enc:v1:ABCDEFGHIJKLMNOPQRSTUVWXYZ1234567890== path /home/alice/logs");
        Assert(!redactedEnc.Contains("ABCDEFGHIJ", StringComparison.Ordinal) &&
               redactedEnc.Contains("enc:v1:[REMOVED]", StringComparison.Ordinal) &&
               !redactedEnc.Contains("/home/alice", StringComparison.Ordinal) &&
               redactedEnc.Contains("/home/[USER]", StringComparison.Ordinal),
            $"AppDiagnosticsLogger must redact enc:v1: blobs and Unix home paths (got '{redactedEnc}').");

        // 7f. ProfileBundleService handles corrupt SQLite DB gracefully (zero unhandled SqliteException)
        string corruptExportDir = scope.Combine("corrupt-bundle-src");
        Directory.CreateDirectory(corruptExportDir);
        await File.WriteAllTextAsync(Path.Combine(corruptExportDir, CommanderHistoryDatabase.DatabaseFileName), "not a sqlite database");
        var (bundleOk, bundleMsg, bundleCount) = ProfileBundleService.ExportBundleZip(scope.Combine("corrupt.zip"), swapCfg, appDataDir: corruptExportDir);
        Assert(bundleOk && bundleCount >= 2,
            $"ProfileBundleService.ExportBundleZip must skip corrupt SQLite DB cleanly (ok={bundleOk}, count={bundleCount}, msg='{bundleMsg}').");

        // 7g. StreamerPrivacyService masks newly audited ShipState fields
        var privCfg = CreateIsolatedConfig(scope.Path, "priv-b1.json");
        privCfg.Current.StreamerPrivacyEnabled = true;
        privCfg.Current.StreamerPrivacyScope = "global";
        privCfg.Current.StreamerPrivacyHideLocation = true;
        privCfg.Current.StreamerPrivacyHideCarrier = false;
        privCfg.Current.StreamerPrivacyHideTargetsAndCmdr = true;
        privCfg.Current.StreamerPrivacyHideCredits = true;
        var privSvc = new StreamerPrivacyService(privCfg);
        var rawPrivState = new ShipState
        {
            CurrentSystem = "Sol",
            ExobiologyTracker = new ExobiologyTrackerState { BodyName = "Sol 3", LastSampleLatitude = 10.5, LastSampleLongitude = -20.5 },
            RecentSurfaceEvents = [new SurfaceEventItem { BodyName = "Sol 3", Latitude = 10.5, Longitude = -20.5, Details = "Touchdown" }],
            ArdentMarketOffers = [new ArdentMarketOfferItem("Platinum", "Sell", "Sol", "Abraham Lincoln", 0.0, 280_000, 100, "L", "2026-12-21T00:00:00Z")],
            Carrier = new CarrierState { Name = "My FC", Callsign = "ABC-123", System = "Sol", Body = "Sol 1" },
            CombatSession = new CombatSessionState { PendingCredits = 500_000, CreditsPerHour = 1_000_000, ByFaction = [new CombatFactionItem { Faction = "Sol Workers", PendingCredits = 500_000 }] },
            CurrentTarget = new TargetShipState { PilotName = "CMDR FOE", Faction = "Pirates", Bounty = 250_000, WatchlistTag = "Hostile", WatchlistNotes = "Alt account" }
        };
        var maskedPriv = privSvc.CreateSanitizedSnapshot(rawPrivState, "web");
        Assert(maskedPriv.ExobiologyTracker?.BodyName == StreamerPrivacyService.RedactedTag &&
               maskedPriv.ExobiologyTracker.LastSampleLatitude is null &&
               maskedPriv.RecentSurfaceEvents.Count == 0 &&
               maskedPriv.ArdentMarketOffers.Count == 0 &&
               maskedPriv.Carrier?.System == StreamerPrivacyService.RedactedTag &&
               maskedPriv.CombatSession.PendingCredits == 0 &&
               maskedPriv.CombatSession.ByFaction[0].Faction == StreamerPrivacyService.RedactedTag &&
               maskedPriv.CurrentTarget?.Bounty == 0 &&
               maskedPriv.CurrentTarget.WatchlistNotes == "",
            "StreamerPrivacyService must mask ExobiologyTracker, RecentSurfaceEvents, ArdentMarketOffers, Carrier.System, CombatSession, and CurrentTarget sensitive fields.");

        // 7h. BindingsService ignores trailing blank line in StartPreset.4.start + DeckLayoutService keeps >= 1 visible tab
        string trailingDir = scope.Combine("trailing-binds");
        Directory.CreateDirectory(trailingDir);
        await File.WriteAllTextAsync(Path.Combine(trailingDir, "StartPreset.4.start"), "Single\r\n\r\n");
        await File.WriteAllTextAsync(Path.Combine(trailingDir, "Single.4.1.binds"), """
            <?xml version="1.0" encoding="UTF-8" ?>
            <Root PresetName="Single">
                <LandingGearToggle>
                    <Primary Device="Keyboard" Key="Key_L" />
                    <Secondary Device="{NoDevice}" Key="" />
                </LandingGearToggle>
            </Root>
            """);
        var trailingCfg = CreateIsolatedConfig(scope.Path, "trailing-cfg.json");
        trailingCfg.Current.BindingsFolderPath = trailingDir;
        trailingCfg.Current.SelectedBindsFile = "";
        var trailingBindings = new BindingsService(trailingCfg);
        trailingBindings.ReloadBindings();
        Assert(trailingBindings.Bindings.Any(static b => b.ActionId == "LandingGearToggle" && b.PrimaryKey == "Key_L"),
            "BindingsService must keep Ship/SRV/OnFoot bindings when StartPreset.4.start has a trailing blank line.");

        Assert(DeckLayoutService.TryImportTabsJson("""[{"id":"t1","name":"Hidden","isVisible":false,"buttons":[]}]""", out var importedTabs, out _) &&
               importedTabs.Count == 1 && importedTabs[0].IsVisible,
            "DeckLayoutService.TryImportTabsJson must force at least one visible tab.");

        // 8. Block 1 Pass-2 Polish Regression Checks
        // 8a. HudnopyDatabase readOnly mode rejects WithWrite and treats Checkpoint as a no-op
        string roDbPath = scope.Combine("ro-check.db");
        using (var rwDb = new HudnopyDatabase(roDbPath, [new SqliteMigration(1, "CREATE TABLE t (id INTEGER PRIMARY KEY);")]))
        {
            rwDb.WithWrite((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO t (id) VALUES (1);";
                cmd.ExecuteNonQuery();
            });
        }
        using (var roDb = new HudnopyDatabase(roDbPath, readOnly: true))
        {
            bool threwReadOnly = false;
            try
            {
                roDb.WithWrite((_, _) => { });
            }
            catch (InvalidOperationException)
            {
                threwReadOnly = true;
            }
            Assert(threwReadOnly, "HudnopyDatabase opened with readOnly: true must throw InvalidOperationException on WithWrite.");
            roDb.Checkpoint();
        }

        // 8b. AppDiagnosticsLogger UnixUserPathRegex avoids REST /users/... false positives
        string restLog = AppDiagnosticsLogger.SanitizeText("GET /users/12345 failed for /home/alice/cfg and /Users/bob/cfg");
        Assert(restLog.Contains("GET /users/12345", StringComparison.Ordinal) &&
               !restLog.Contains("/home/alice", StringComparison.Ordinal) &&
               restLog.Contains("/home/[USER]", StringComparison.Ordinal) &&
               !restLog.Contains("/Users/bob", StringComparison.Ordinal) &&
               restLog.Contains("/Users/[USER]", StringComparison.Ordinal),
            $"AppDiagnosticsLogger must preserve REST /users/ routes while redacting /home/ and /Users/ paths (got '{restLog}').");

        // 8c. InputSimulatorService deduplicates duplicate and main-key-matching modifiers on IInputInjector path
        await File.WriteAllTextAsync(Path.Combine(bindsDir, "DupMod.4.1.binds"), """
            <?xml version="1.0" encoding="UTF-8" ?>
            <Root PresetName="DupMod">
                <LandingGearToggle>
                    <Primary Device="Keyboard" Key="Key_L">
                        <Modifier Device="Keyboard" Key="Key_L" />
                        <Modifier Device="Keyboard" Key="Key_LeftControl" />
                        <Modifier Device="Keyboard" Key="Key_LeftControl" />
                    </Primary>
                    <Secondary Device="{NoDevice}" Key="" />
                </LandingGearToggle>
            </Root>
            """);
        cfg.Current.SelectedBindsFile = "DupMod.4.1.binds";
        bindings.ReloadBindings();
        capturedCalls.Clear();
        var (dupOk, dupMsg) = await inputSim.ExecuteActionAsync("LandingGearToggle");
        Assert(dupOk && capturedCalls.Count == 1 &&
               capturedCalls[0].Tool == "xdotool" &&
               capturedCalls[0].Args.Contains("Control_L+l", StringComparer.Ordinal),
            $"InputSimulatorService must deduplicate modifiers and drop main-key modifier (ok={dupOk}, msg='{dupMsg}', args='{string.Join(" ", capturedCalls.FirstOrDefault().Args ?? [])}').");

        // 8d. Concurrent LinuxSecretProtector first-run key creation succeeds cleanly
        string concurrentKeyPath = scope.Combine("concurrent-keystore.key");
        var concurrentCiphers = await Task.WhenAll(
            Enumerable.Range(0, 6).Select(i => Task.Run(() =>
            {
                var p = new LinuxSecretProtector(concurrentKeyPath);
                return (Index: i, Cipher: p.ProtectString($"secret-{i}"));
            })));
        var readerProt = new LinuxSecretProtector(concurrentKeyPath);
        foreach (var (index, ciph) in concurrentCiphers)
        {
            Assert(readerProt.TryUnprotectString(ciph, out string plain) && plain == $"secret-{index}",
                $"Concurrent LinuxSecretProtector secret-{index} failed to decrypt.");
        }

        // 9. Block 12 Release & Packaging Contracts
        string gitignore = await File.ReadAllTextAsync(Path.Combine(repoRoot, ".gitignore"));
        Assert(gitignore.Contains("*_wpftmp.csproj", StringComparison.Ordinal),
            ".gitignore must ignore WPF temporary *_wpftmp.csproj files.");

        string releaseYml = await File.ReadAllTextAsync(Path.Combine(repoRoot, ".github", "workflows", "release.yml"));
        foreach (string requiredToken in new[]
        {
            "build-linux-headless",
            "HUDnopy.Headless/HUDnopy.Headless.csproj",
            "-r linux-x64",
            "linux-x64-headless.tar.gz",
            "e_sqlite3.dll",
            "libe_sqlite3.so",
            "HUDnopy.Platform.Windows.dll",
            "HUDnopy.Platform.Linux.dll",
            "SHA256SUMS.txt"
        })
        {
            Assert(releaseYml.Contains(requiredToken, StringComparison.Ordinal),
                $"release.yml must contain '{requiredToken}'.");
        }

        Assert(!File.Exists(Path.Combine(repoRoot, "installer", "HUDnopy.iss")) &&
               releaseYml.Contains("HUDnopyApp-win-Setup.exe", StringComparison.Ordinal) &&
               releaseYml.Contains("releases.win.json", StringComparison.Ordinal) &&
               releaseYml.Contains("vpk pack", StringComparison.Ordinal),
            "release.yml must package Velopack delta updates (HUDnopyApp-win-Setup.exe + releases.win.json) instead of Inno Setup.");

        // 10. v1.0.1 build-hardening contracts: banned-API analyzers, warnings-as-errors, coverage & satellite trimming
        string buildProps = await File.ReadAllTextAsync(Path.Combine(repoRoot, "Directory.Build.props"));
        Assert(buildProps.Contains("<TreatWarningsAsErrors>true</TreatWarningsAsErrors>", StringComparison.Ordinal) &&
               buildProps.Contains("NU1903", StringComparison.Ordinal) &&
               buildProps.Contains("Microsoft.CodeAnalysis.BannedApiAnalyzers", StringComparison.Ordinal) &&
               buildProps.Contains("BannedSymbols.txt", StringComparison.Ordinal) &&
               buildProps.Contains("BannedSymbols.NoUi.txt", StringComparison.Ordinal),
            "Directory.Build.props must enable TreatWarningsAsErrors (advisories excluded) and wire BannedApiAnalyzers with both deny-lists.");

        string banned = await File.ReadAllTextAsync(Path.Combine(repoRoot, "BannedSymbols.txt"));
        string bannedNoUi = await File.ReadAllTextAsync(Path.Combine(repoRoot, "BannedSymbols.NoUi.txt"));
        Assert(banned.Contains("M:System.Net.Http.HttpClient.#ctor;", StringComparison.Ordinal) &&
               banned.Contains("T:System.Net.Http.HttpClientHandler;", StringComparison.Ordinal) &&
               banned.Contains("M:System.IO.Path.GetTempFileName;", StringComparison.Ordinal) &&
               banned.Contains("M:System.Text.RegularExpressions.Regex.IsMatch(System.String,System.String);", StringComparison.Ordinal) &&
               banned.Contains("N:System.Windows.Forms;", StringComparison.Ordinal) &&
               bannedNoUi.Contains("N:System.Drawing;", StringComparison.Ordinal),
            "BannedSymbols.txt / BannedSymbols.NoUi.txt must deny parameterless HttpClient, HttpClientHandler, GetTempFileName, static Regex, WinForms and (headless layers) System.Drawing.");

        string desktopCsproj = await File.ReadAllTextAsync(Path.Combine(repoRoot, "HUDnopy.Desktop", "HUDnopy.Desktop.csproj"));
        Assert(desktopCsproj.Contains("<SatelliteResourceLanguages>", StringComparison.Ordinal) &&
               new[] { "en", "de", "es", "fr", "pt-BR", "ru" }.All(l => desktopCsproj.Contains(l, StringComparison.Ordinal)),
            "HUDnopy.Desktop.csproj must keep WPF framework satellites for all 6 UI languages (en, de, es, fr, pt-BR, ru).");

        string ciWorkflow = await File.ReadAllTextAsync(Path.Combine(repoRoot, ".github", "workflows", "ci.yml"));
        Assert(File.Exists(Path.Combine(repoRoot, "coverage.settings.xml")) &&
               ciWorkflow.Contains("dotnet-coverage collect", StringComparison.Ordinal) &&
               ciWorkflow.Contains("coverage.settings.xml", StringComparison.Ordinal) &&
               ciWorkflow.Contains("hudnopy-coverage-report", StringComparison.Ordinal),
            "ci.yml must collect and upload dotnet-coverage results using coverage.settings.xml.");

        // 11. v1.1.0 B1: Direct Linux /dev/uinput ABI, key combos, stuck-key guard, ASCII typing & disposal
        Assert(Marshal.SizeOf<LinuxUinputDevice.InputId>() == 8 &&
               Marshal.SizeOf<LinuxUinputDevice.UinputSetup>() == 92 &&
               Marshal.SizeOf<LinuxUinputDevice.InputEvent64>() == 24,
            "LinuxUinputDevice structs must match 64-bit Linux kernel ABI sizes (8, 92, 24 bytes).");

        Assert(LinuxUinputDevice.UiDevCreate == 0x00005501 &&
               LinuxUinputDevice.UiDevDestroy == 0x00005502 &&
               LinuxUinputDevice.UiDevSetup == 0x405C5503 &&
               LinuxUinputDevice.UiSetEvBit == 0x40045564 &&
               LinuxUinputDevice.UiSetKeyBit == 0x40045565,
            "LinuxUinputDevice ioctl constants must match linux/uinput.h.");

        var (setupId, setupName) = LinuxUinputDevice.BuildSetupDescriptor("HUDnopy Virtual Keyboard");
        Assert(setupId.BusType == LinuxUinputDevice.BusUsb &&
               setupId.Vendor == LinuxUinputDevice.VendorId &&
               setupId.Product == LinuxUinputDevice.ProductId &&
               setupName[0] == (byte)'H' &&
               setupName[24] == 0,
            "BuildSetupDescriptor must populate USB IDs and NUL-terminated device name.");

        var (_, overlongName) = LinuxUinputDevice.BuildSetupDescriptor(new string('A', 120));
        Assert(overlongName[78] == (byte)'A' && overlongName[79] == 0,
            "BuildSetupDescriptor must truncate names >79 bytes cleanly with trailing NUL.");

        // Multi-byte UTF-8 boundary: 39 * 2-byte 'é' = 78 bytes; 40th would split at byte 79 -> must truncate at 78.
        var (_, utf8Name) = LinuxUinputDevice.BuildSetupDescriptor(new string('é', 45));
        Assert(utf8Name[78] == 0 && utf8Name[79] == 0,
            "BuildSetupDescriptor must not split multi-byte UTF-8 sequences at the 79-byte boundary.");

        // Supported evdev code table bounds check
        var allCodes = LinuxInputInjector.GetAllSupportedEvdevCodes();
        Assert(allCodes.All(static c => c is > 0 and <= LinuxUinputDevice.MaxEvdevKeyCode) &&
               allCodes.Contains(42) && allCodes.Contains(28) && allCodes.Contains(57) && allCodes.Contains(194),
            "GetAllSupportedEvdevCodes must stay within 1..KEY_MAX and include core keys.");

        // All 95 printable ASCII chars (0x20..0x7E) must map; non-ASCII must be rejected.
        for (int ch = 0x20; ch <= 0x7E; ch++)
        {
            Assert(LinuxInputInjector.TryMapAsciiToEvdev((char)ch, out int asciiCode, out _) && asciiCode > 0,
                $"TryMapAsciiToEvdev must map printable ASCII char 0x{ch:X2}.");
        }
        Assert(LinuxInputInjector.TryMapAsciiToEvdev('A', out int codeA, out bool shiftA) && codeA == 30 && shiftA &&
               LinuxInputInjector.TryMapAsciiToEvdev('a', out int codea, out bool shifta) && codea == 30 && !shifta &&
               LinuxInputInjector.TryMapAsciiToEvdev('!', out int codeBang, out bool shiftBang) && codeBang == 2 && shiftBang &&
               !LinuxInputInjector.TryMapAsciiToEvdev('ñ', out _, out _) &&
               !LinuxInputInjector.TryMapAsciiToEvdev('Ж', out _, out _),
            "TryMapAsciiToEvdev shift flags or non-ASCII rejection mismatch.");

        int factoryCalls = 0;
        FakeUinputDevice? activeFake = null;
        using (var uinputInj = new LinuxInputInjector(
            LinuxInputInjector.LinuxInputBackend.Uinput,
            () =>
            {
                factoryCalls++;
                activeFake = new FakeUinputDevice();
                return activeFake;
            }))
        {
            Assert(factoryCalls == 0, "uinput device must be created lazily (not during constructor).");

            // Key combo Shift+J
            Assert(await uinputInj.SendKeyComboAsync("Key_LeftShift+Key_J", 15),
                "uinput SendKeyComboAsync(Shift+J) failed.");
            Assert(factoryCalls == 1 && activeFake is not null,
                "uinput factory must be invoked exactly once on first emit.");
            Assert(activeFake!.Events.SequenceEqual([
                (42, true), (-1, false),
                (36, true), (-1, false),
                (36, false), (-1, false),
                (42, false), (-1, false)
            ]), $"Unexpected uinput Shift+J sequence: {string.Join(", ", activeFake.Events)}");

            // Reuse existing device & test mid-hold cancellation still releases all keys in reverse order.
            activeFake.Events.Clear();
            using (var cancelCts = new CancellationTokenSource())
            {
                cancelCts.CancelAfter(25);
                bool cancelledOk = await uinputInj.SendKeyComboAsync("Key_LeftControl+Key_L", 500, cancelCts.Token);
                Assert(!cancelledOk && factoryCalls == 1, "Cancelled uinput combo must return false and reuse device.");
            }
            Assert(activeFake.Events.SequenceEqual([
                (29, true), (-1, false),
                (38, true), (-1, false),
                (38, false), (-1, false),
                (29, false), (-1, false)
            ]), $"Cancelled uinput combo must release all keys in reverse order: {string.Join(", ", activeFake.Events)}");

            // ASCII typing "/l o7!" must release Shift at the end.
            activeFake.Events.Clear();
            Assert(await uinputInj.SendUnicodeTextAsync("/l o7!"), "uinput SendUnicodeTextAsync('/l o7!') failed.");
            var expectedTextSeq = new List<(int Code, bool Pressed)>
            {
                (53, true), (-1, false), (53, false), (-1, false), // /
                (38, true), (-1, false), (38, false), (-1, false), // l
                (57, true), (-1, false), (57, false), (-1, false), // space
                (24, true), (-1, false), (24, false), (-1, false), // o
                (8, true), (-1, false), (8, false), (-1, false),   // 7
                (42, true), (-1, false),                           // Shift down
                (2, true), (-1, false), (2, false), (-1, false),   // !
                (42, false), (-1, false)                           // Shift up
            };
            Assert(activeFake.Events.SequenceEqual(expectedTextSeq),
                $"Unexpected uinput text sequence: {string.Join(", ", activeFake.Events)}");

            // Duplicate token deduplication preserves clean press/release sequence.
            activeFake.Events.Clear();
            Assert(await uinputInj.SendKeyComboAsync("Key_LeftShift+Key_LeftShift+Key_J", 15),
                "uinput duplicate-modifier combo failed.");
            Assert(activeFake.Events.SequenceEqual([
                (42, true), (-1, false),
                (36, true), (-1, false),
                (36, false), (-1, false),
                (42, false), (-1, false)
            ]), $"Duplicate tokens must be deduplicated in uinput combo: {string.Join(", ", activeFake.Events)}");

            // Non-ASCII without X11 fallback returns false cleanly without emitting any events.
            activeFake.Events.Clear();
            Assert(!await uinputInj.SendUnicodeTextAsync("Привет") && activeFake.Events.Count == 0,
                "Non-ASCII text on pure uinput without X11 fallback must return false and emit nothing.");

            // Dispose destroys device idempotently and rejects subsequent sends.
            uinputInj.Dispose();
            uinputInj.Dispose();
            Assert(activeFake.DisposeCount == 1 && !uinputInj.IsSupported &&
                   !await uinputInj.SendKeyComboAsync("Key_L", 15),
                "Disposed uinput injector must destroy device once and reject further commands.");
        }

        // Failed EmitSyn after EmitKey(down) must still emit release in finally (no stuck keys).
        FakeUinputDevice? synFailFake = null;
        using (var synFailInj = new LinuxInputInjector(
            LinuxInputInjector.LinuxInputBackend.Uinput,
            () => synFailFake = new FakeUinputDevice { FailOnSynNumber = 2 }))
        {
            bool synOk = await synFailInj.SendKeyComboAsync("Key_LeftShift+Key_J", 15);
            Assert(!synOk && synFailFake is not null &&
                   synFailFake.Events.Any(static e => e == (42, false)) &&
                   synFailFake.Events.Any(static e => e == (36, false)),
                $"Failed EmitSyn after key-down must still release all pressed keys: {string.Join(", ", synFailFake?.Events ?? [])}");
        }

        // Fallback when uinput creation fails at runtime
        int fallbackToolCalls = 0;
        using (var fallbackInj = new LinuxInputInjector(
            LinuxInputInjector.LinuxInputBackend.Uinput,
            () => null,
            (_, _, _) => { fallbackToolCalls++; return Task.FromResult(true); },
            fallbackBackend: LinuxInputInjector.LinuxInputBackend.Ydotool))
        {
            Assert(await fallbackInj.SendKeyComboAsync("Key_L", 15) &&
                   fallbackToolCalls == 1 &&
                   fallbackInj.ActiveBackend == LinuxInputInjector.LinuxInputBackend.Ydotool,
                "Failed uinput creation must fall back permanently to configured tool backend.");
        }

        // Key-up EmitSyn failure in SendUnicodeTextAsync must still re-emit release + sync in finally (asymmetric tracking fix).
        FakeUinputDevice? textSynFailFake = null;
        using (var textSynFailInj = new LinuxInputInjector(
            LinuxInputInjector.LinuxInputBackend.Uinput,
            () => textSynFailFake = new FakeUinputDevice { FailOnSynNumber = 2 }))
        {
            bool textOk = await textSynFailInj.SendUnicodeTextAsync("a");
            int releaseCount = textSynFailFake?.Events.Count(static e => e == (30, false)) ?? 0;
            Assert(!textOk && releaseCount == 2,
                $"Failed key-up EmitSyn in SendUnicodeTextAsync must retry release in finally (got {releaseCount} releases).");
        }

        // Concurrent fallback race: once _backend switches to fallback, queued callers must NOT re-invoke _uinputFactory.
        int raceFactoryCalls = 0;
        int raceFallbackCalls = 0;
        using (var raceInj = new LinuxInputInjector(
            LinuxInputInjector.LinuxInputBackend.Uinput,
            () =>
            {
                int call = Interlocked.Increment(ref raceFactoryCalls);
                if (call == 1)
                {
                    Thread.Sleep(40);
                    return null;
                }
                return new FakeUinputDevice();
            },
            (_, _, _) => { Interlocked.Increment(ref raceFallbackCalls); return Task.FromResult(true); },
            fallbackBackend: LinuxInputInjector.LinuxInputBackend.Ydotool))
        {
            bool[] raceResults = await Task.WhenAll(
                raceInj.SendKeyComboAsync("Key_L", 10),
                raceInj.SendKeyComboAsync("Key_L", 10));
            Assert(raceResults.All(static ok => ok) &&
                   raceFactoryCalls == 1 &&
                   raceFallbackCalls == 2 &&
                   raceInj.ActiveBackend == LinuxInputInjector.LinuxInputBackend.Ydotool,
                $"Concurrent fallback race must invoke uinput factory only once (factory={raceFactoryCalls}, fallback={raceFallbackCalls}).");
        }

        // Dispose racing against a slow _uinputFactory must immediately dispose the returned device (zero leak).
        var factoryEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFactory = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeUinputDevice? leakedCandidate = null;
        var raceDisposeInj = new LinuxInputInjector(
            LinuxInputInjector.LinuxInputBackend.Uinput,
            () =>
            {
                factoryEntered.TrySetResult(true);
                releaseFactory.Task.Wait(TimeSpan.FromSeconds(5));
                leakedCandidate = new FakeUinputDevice();
                return leakedCandidate;
            });
        Task<bool> pendingEmit = Task.Run(() => raceDisposeInj.SendKeyComboAsync("Key_L", 10));
        await factoryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task disposeTask = Task.Run(() => raceDisposeInj.Dispose());
        // Wait deterministically until Dispose() has set _disposed = 1 (IsSupported becomes false).
        var waitDisposedSw = System.Diagnostics.Stopwatch.StartNew();
        while (raceDisposeInj.IsSupported && waitDisposedSw.Elapsed < TimeSpan.FromSeconds(2))
            await Task.Delay(5);
        Assert(!raceDisposeInj.IsSupported, "Dispose() must flip IsSupported to false while waiting on _uinputLock.");
        releaseFactory.TrySetResult(true);
        await Task.WhenAll(pendingEmit, disposeTask);
        Assert(!await pendingEmit && leakedCandidate is not null && leakedCandidate.DisposeCount == 1,
            $"Dispose racing with uinput factory must dispose newly created device cleanly (disposeCount={leakedCandidate?.DisposeCount}).");

        // Dispose called during the attach settle delay must abort before emitting any key events and dispose the device.
        var settleCreated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeUinputDevice? settleCandidate = null;
        var settleDisposeInj = new LinuxInputInjector(
            LinuxInputInjector.LinuxInputBackend.Uinput,
            () =>
            {
                settleCandidate = new FakeUinputDevice();
                settleCreated.TrySetResult(true);
                return settleCandidate;
            },
            attachSettleDelayMs: 120);
        Task<bool> settleEmit = Task.Run(() => settleDisposeInj.SendKeyComboAsync("Key_L", 10));
        await settleCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task settleDisposeTask = Task.Run(() => settleDisposeInj.Dispose());
        await Task.WhenAll(settleEmit, settleDisposeTask);
        Assert(!await settleEmit &&
               settleCandidate is not null &&
               settleCandidate.Events.Count == 0 &&
               settleCandidate.DisposeCount == 1,
            $"Dispose during attach settle delay must abort with zero emitted events (events={settleCandidate?.Events.Count}, disposeCount={settleCandidate?.DisposeCount}).");

        // Block 1 audit regressions: relative PATH rejection (CWE-426) & zero-alloc /proc cmdline matching
        string relTmpRoot = Path.Combine(Path.GetTempPath(), $"hudnopy-path-audit-{Guid.NewGuid():N}");
        string relBinDir = Path.Combine(relTmpRoot, "relbin");
        Directory.CreateDirectory(relBinDir);
        string prevCwd = Environment.CurrentDirectory;
        try
        {
            File.WriteAllText(Path.Combine(relBinDir, "xdotool"), "#!/bin/sh\n");
            File.WriteAllText(Path.Combine(relBinDir, "certutil"), "#!/bin/sh\n");
            Environment.CurrentDirectory = relTmpRoot;

            string relPathEnv = "." + Path.PathSeparator + "relbin";
            Assert(LinuxInputInjector.ResolveExecutableInPath("xdotool", relPathEnv) is null,
                "LinuxInputInjector.ResolveExecutableInPath must reject relative PATH entries (CWE-426).");
            Assert(LinuxCertificateTrustStore.ResolveCertUtilFromPath(relPathEnv) is null,
                "LinuxCertificateTrustStore.ResolveCertUtilFromPath must reject relative PATH entries (CWE-426).");
            Assert(LinuxInputInjector.ResolveExecutableInPath("xdotool", relBinDir) == Path.Combine(relBinDir, "xdotool"),
                "LinuxInputInjector.ResolveExecutableInPath must resolve rooted PATH entries.");
            Assert(LinuxCertificateTrustStore.ResolveCertUtilFromPath(relBinDir) == Path.Combine(relBinDir, "certutil"),
                "LinuxCertificateTrustStore.ResolveCertUtilFromPath must resolve rooted PATH entries.");
        }
        finally
        {
            Environment.CurrentDirectory = prevCwd;
            try { Directory.Delete(relTmpRoot, recursive: true); } catch { }
        }

        byte[] proton64 = "wine\0C:\\Program Files\\elitedangerous64.exe\0/autorun"u8.ToArray();
        byte[] proton32 = "proton\0ELITEDANGEROUS32.EXE\0"u8.ToArray();
        byte[] unrelated = "/usr/bin/systemd\0--user\0"u8.ToArray();
        Assert(LinuxInputInjector.ContainsEliteCmdlineBytes(proton64) &&
               LinuxInputInjector.ContainsEliteCmdlineBytes(proton32) &&
               !LinuxInputInjector.ContainsEliteCmdlineBytes(unrelated) &&
               SystemHealthMonitorService.ContainsEliteCmdlineBytes(proton64) &&
               SystemHealthMonitorService.ContainsEliteCmdlineBytes(proton32) &&
               !SystemHealthMonitorService.ContainsEliteCmdlineBytes(unrelated),
            "Zero-alloc ASCII /proc/<pid>/cmdline matchers must match EliteDangerous64/32.exe case-insensitively and reject unrelated cmdlines.");
    }

    private sealed class FakeUinputDevice : IUinputDevice
    {
        private int _synCount;
        public List<(int Code, bool Pressed)> Events { get; } = [];
        public int DisposeCount { get; private set; }
        public int FailOnSynNumber { get; init; }
        public bool IsOpen => DisposeCount == 0;

        public bool EmitKey(int evdevCode, bool pressed)
        {
            if (!IsOpen)
                return false;
            Events.Add((evdevCode, pressed));
            return true;
        }

        public bool EmitSyn()
        {
            if (!IsOpen)
                return false;
            _synCount++;
            if (FailOnSynNumber > 0 && _synCount == FailOnSynNumber)
                return false;
            Events.Add((-1, false));
            return true;
        }

        public void Dispose()
        {
            DisposeCount++;
        }
    }
}
