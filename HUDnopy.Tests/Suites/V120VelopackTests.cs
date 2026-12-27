// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Suites/V120VelopackTests.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Regression suite #85 covering Block D4 Velopack delta updater,
//              ephemeral current\ data isolation, Core isolation, and CI contracts.
// -----------------------------------------------------------------------------

using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using HUDnopy.Services;
using HUDnopy.UI;

namespace HUDnopy.Tests;

internal static partial class Program
{
    private static async Task TestV120BlockD4VelopackAsync()
    {
        using var scope = new TempTestDir("v120_velopack");

        // 1. IsManagedInstallDirectory: detects Velopack ...\current alongside ..\Update.exe only
        string vpkRoot = scope.Combine("HUDnopyApp");
        string vpkCurrent = Path.Combine(vpkRoot, "current");
        Directory.CreateDirectory(vpkCurrent);
        Assert(!ConfigService.IsManagedInstallDirectory(vpkCurrent),
            "Folder named 'current' without sibling Update.exe must NOT be treated as Velopack-managed.");

        await File.WriteAllBytesAsync(Path.Combine(vpkRoot, "Update.exe"), [0x4D, 0x5A]);
        Assert(ConfigService.IsManagedInstallDirectory(vpkCurrent),
            "Folder named 'current' with sibling Update.exe must be detected as Velopack-managed.");
        Assert(ConfigService.IsManagedInstallDirectory(vpkCurrent + Path.DirectorySeparatorChar),
            "Trailing separator must not break Velopack directory detection.");

        string portableDir = scope.Combine("HUDnopyPortable");
        Directory.CreateDirectory(portableDir);
        Assert(!ConfigService.IsManagedInstallDirectory(portableDir) &&
               !ConfigService.IsManagedInstallDirectory(null) &&
               !ConfigService.IsManagedInstallDirectory("   "),
            "Portable, null, and whitespace directories must return false.");

        // 2. Ephemeral current\ data isolation for config.json and web-certificate.dat
        string expectedLocalConfig = Path.Combine(HttpClientHeaderDefaults.LocalDataDirectory, "config.json");
        string expectedLocalCert = Path.Combine(HttpClientHeaderDefaults.LocalDataDirectory, "web-certificate.dat");

        string resolvedManagedCfg = ConfigService.ResolveConfigPathForDirectory(vpkCurrent);
        Assert(string.Equals(Path.GetFullPath(resolvedManagedCfg), Path.GetFullPath(expectedLocalConfig), StringComparison.OrdinalIgnoreCase),
            $"Velopack current\\ must redirect config.json to LocalDataDirectory (got '{resolvedManagedCfg}').");

        string resolvedPortableCfg = ConfigService.ResolveConfigPathForDirectory(portableDir);
        Assert(string.Equals(Path.GetFullPath(resolvedPortableCfg), Path.GetFullPath(Path.Combine(portableDir, "config.json")), StringComparison.OrdinalIgnoreCase),
            $"Portable directory must keep config.json beside exe (got '{resolvedPortableCfg}').");

        // Even if a stale web-certificate.dat exists inside Velopack current\, read/write must still redirect to LocalDataDirectory
        await File.WriteAllBytesAsync(Path.Combine(vpkCurrent, "web-certificate.dat"), [1, 2, 3]);
        string resolvedManagedCertRead = WebHttpsCertificate.ResolveCertificatePathForDirectory(vpkCurrent, forWrite: false);
        string resolvedManagedCertWrite = WebHttpsCertificate.ResolveCertificatePathForDirectory(vpkCurrent, forWrite: true);
        Assert(string.Equals(Path.GetFullPath(resolvedManagedCertRead), Path.GetFullPath(expectedLocalCert), StringComparison.OrdinalIgnoreCase) &&
               string.Equals(Path.GetFullPath(resolvedManagedCertWrite), Path.GetFullPath(expectedLocalCert), StringComparison.OrdinalIgnoreCase),
            $"Velopack current\\ must redirect web-certificate.dat to LocalDataDirectory (read='{resolvedManagedCertRead}', write='{resolvedManagedCertWrite}').");

        string resolvedPortableCert = WebHttpsCertificate.ResolveCertificatePathForDirectory(portableDir, forWrite: true);
        Assert(string.Equals(Path.GetFullPath(resolvedPortableCert), Path.GetFullPath(Path.Combine(portableDir, "web-certificate.dat")), StringComparison.OrdinalIgnoreCase),
            $"Portable directory must keep web-certificate.dat beside exe (got '{resolvedPortableCert}').");

        // 3. VelopackUpdateService opt-in behavior (not installed in test runner -> zero network calls)
        Assert(!VelopackUpdateService.IsInstalled, "Test runner must not report as Velopack-installed.");
        Assert(await VelopackUpdateService.CheckForUpdatesAsync() is null,
            "CheckForUpdatesAsync must return null when not installed via Velopack.");

        string deltaSummary = VelopackUpdateService.FormatUpdateSizeSummary(true, 7L * 1024 * 1024, 83L * 1024 * 1024);
        string fullSummary = VelopackUpdateService.FormatUpdateSizeSummary(false, 83L * 1024 * 1024, 83L * 1024 * 1024);
        Assert(deltaSummary.Contains("delta", StringComparison.OrdinalIgnoreCase) &&
               deltaSummary.Contains("7.0 MB", StringComparison.Ordinal) &&
               deltaSummary.Contains("83.0 MB", StringComparison.Ordinal),
            $"Unexpected delta summary: '{deltaSummary}'.");
        Assert(!fullSummary.Contains("delta", StringComparison.OrdinalIgnoreCase) &&
               fullSummary.Contains("83.0 MB", StringComparison.Ordinal),
            $"Unexpected full summary: '{fullSummary}'.");

        // 4. UpdateCheckService.ParseReleaseJson prioritizes HUDnopyApp-win-Setup.exe (fallback portable updater)
        string fakeJson = """
            {
              "tag_name": "v1.2.0",
              "html_url": "https://github.com/AlonsoLP/HUDnopy/releases/tag/v1.2.0",
              "name": "HUDnopy v1.2.0",
              "body": "Velopack release",
              "assets": [
                {
                  "name": "HUDnopy-v1.2.0-win-x64-portable.zip",
                  "browser_download_url": "https://github.com/AlonsoLP/HUDnopy/releases/download/v1.2.0/HUDnopy-v1.2.0-win-x64-portable.zip",
                  "size": 87000000
                },
                {
                  "name": "HUDnopyApp-win-Setup.exe",
                  "browser_download_url": "https://github.com/AlonsoLP/HUDnopy/releases/download/v1.2.0/HUDnopyApp-win-Setup.exe",
                  "size": 88000000
                }
              ]
            }
            """;
        using (var doc = JsonDocument.Parse(fakeJson))
        {
            var parsed = UpdateCheckService.ParseReleaseJson(doc.RootElement, "1.1.0");
            Assert(parsed.Success && parsed.UpdateAvailable && parsed.InstallerAssetName == "HUDnopyApp-win-Setup.exe",
                $"Expected HUDnopyApp-win-Setup.exe to be selected as primary installer, got '{parsed.InstallerAssetName}'.");
        }

        // 5. Architecture & CI contracts
        string repoRoot = FindRepoRoot();
        string coreCsproj = await File.ReadAllTextAsync(Path.Combine(repoRoot, "HUDnopy.Core", "HUDnopy.Core.csproj"));
        string desktopCsproj = await File.ReadAllTextAsync(Path.Combine(repoRoot, "HUDnopy.Desktop", "HUDnopy.Desktop.csproj"));
        string programCs = await File.ReadAllTextAsync(Path.Combine(repoRoot, "HUDnopy.Desktop", "Program.cs"));
        string releaseYml = await File.ReadAllTextAsync(Path.Combine(repoRoot, ".github", "workflows", "release.yml"));

        Assert(!coreCsproj.Contains("Velopack", StringComparison.OrdinalIgnoreCase),
            "HUDnopy.Core must stay 100% free of Velopack dependencies.");
        Assert(desktopCsproj.Contains("Velopack", StringComparison.Ordinal) &&
               desktopCsproj.Contains("<StartupObject>HUDnopy.Program</StartupObject>", StringComparison.Ordinal),
            "HUDnopy.Desktop.csproj must reference Velopack and set StartupObject to HUDnopy.Program.");
        int vpkIdx = programCs.IndexOf("VelopackApp.Build()", StringComparison.Ordinal);
        int runIdx = programCs.IndexOf(".Run();", vpkIdx >= 0 ? vpkIdx : 0, StringComparison.Ordinal);
        int appIdx = programCs.IndexOf("new App()", StringComparison.Ordinal);
        Assert(vpkIdx >= 0 && runIdx > vpkIdx && appIdx > runIdx,
            "Program.cs must call VelopackApp.Build().Run() before constructing App.");
        Assert(!File.Exists(Path.Combine(repoRoot, "installer", "HUDnopy.iss")) &&
               releaseYml.Contains("vpk download github", StringComparison.Ordinal) &&
               releaseYml.Contains("--packId HUDnopyApp", StringComparison.Ordinal) &&
               releaseYml.Contains("--packTitle HUDnopy", StringComparison.Ordinal) &&
               releaseYml.Contains("releases.win.json", StringComparison.Ordinal) &&
               releaseYml.Contains("HUDnopyApp-win-Setup.exe", StringComparison.Ordinal),
            "release.yml must package Velopack delta releases and legacy installer/HUDnopy.iss must be removed.");
    }
}
