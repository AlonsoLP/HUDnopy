// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Suites/V121OpenDeckHardwareTests.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Suite #87 validating OpenDeck / Elgato Stream Deck (OpenAction)
//              SVG rendering, Hardware API security, .sdPlugin packaging,
//              certificate pinning, bridge WS loop, and Headless CLI flags.
// -----------------------------------------------------------------------------

extern alias OpenDeckBridge;

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Headless;
using HUDnopy.Models;
using HUDnopy.Services;
using BridgeCfg = OpenDeckBridge::HUDnopy.OpenDeckBridge.BridgeConfigFile;
using BridgeLoader = OpenDeckBridge::HUDnopy.OpenDeckBridge.BridgeConfigLoader;
using BridgeEngine = OpenDeckBridge::HUDnopy.OpenDeckBridge.OpenDeckBridgeEngine;
using BridgeThrottle = OpenDeckBridge::HUDnopy.OpenDeckBridge.TileRenderThrottle;
using BridgeBinding = OpenDeckBridge::HUDnopy.OpenDeckBridge.ContextBinding;

namespace HUDnopy.Tests;

internal static partial class Program
{
    private static async Task TestV121OpenDeckHardwareAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_opendeck_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // 1. HardwareTelemetrySvgRenderer: 26 icon keys, offline tile, bars, Red Shift, data URI escaping
            Assert(HardwareTelemetrySvgRenderer.SupportedIconKeys.Count == 26,
                $"Expected 26 supported SVG icon keys, got {HardwareTelemetrySvgRenderer.SupportedIconKeys.Count}.");

            var testState = new ShipState
            {
                CurrentSystem = "Shinrarta Dezhra",
                RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.ShieldsUp | EliteStatusFlags.Supercruise | EliteStatusFlags.CargoScoopDeployed | EliteStatusFlags.NightVision),
                RawFlags2 = (uint)EliteStatusFlags2.SupercruiseOverdriveActive,
                HasShieldTelemetry = true,
                HasHullTelemetry = true,
                HasFuelTelemetry = true,
                HasFuelCapacity = true,
                HullHealth = 87.5,
                FuelMain = 16.0,
                FuelMax = 32.0,
                CargoUsed = 64,
                CargoCapacity = 128,
                Gravity = 1.45,
                PipsSys = 2,
                PipsEng = 3,
                PipsWep = 1,
                AssignedLandingPad = 14
            };
            var liveCtx = new HardwareLiveContext(
                RadioPlaying: true,
                RadioVolume: 65,
                SarPodsCount: 4,
                ActiveAlertsCount: 2,
                HighestAlertSeverity: "critical",
                MasterVolume: 82,
                MasterMuted: false,
                VoiceVolume: 74,
                VoiceMuted: true,
                RadioStationName: "Hutton Orbital Radio Live Station Name Over Limit Check",
                RouteNextSystem: "Beagle Point Distant Exploration Target System Name",
                RouteRemaining: 12,
                CanopyBreached: true,
                CanopyOxygenSec: 95,
                CovasState: "speaking",
                RebuyRisk: "safe",
                RebuyCount: 7,
                NightMode: false);
            var cfg = CreateIsolatedConfig(tempDir);
            cfg.Current.JournalFolderPath = tempDir;
            cfg.Current.BindingsFolderPath = tempDir;
            cfg.Current.InterfaceLanguage = "en-GB";
            cfg.Current.EnableAiCopilot = false;
            cfg.Current.EnableHaptics = false;
            cfg.Current.EnableHardwareApi = false;
            cfg.Current.EnableHardwareActions = false;
            cfg.Current.EnableHardwareUdp = false;
            cfg.Current.AutoStartWebServer = false;
            cfg.Current.CustomMacros.Add(new DeckMacroDefinition { Id = "dock_seq", Name = "Secret CMDR Macro", Steps = "LandingGearToggle" });
            cfg.Current.CustomMacros.Add(new DeckMacroDefinition { Id = "Macro:already_prefixed", Name = "Secret Prefixed Macro", Steps = "LandingGearToggle" });
            cfg.Current.CommsQuickReplies = new List<CommsQuickReplyPreset>(CommsQuickReplyPreset.CreateDefaults())
            {
                new("cmdr_secret_comms", "Secret Squadron Wing Callout", "/s", "Meet at Carrier", "secret wing")
            };

            var snap = HardwareTelemetrySnapshotBuilder.Build(testState, cfg.Current, liveCtx);
            Assert(snap.ScoActive && snap.RadioPlaying && snap.RadioVolume == 65 && snap.SarPodsCount == 4 &&
                   snap.ActiveAlertsCount == 2 && snap.HighestAlertSeverity == "critical" && snap.ShipContext == "supercruise" &&
                   snap.MasterVolume == 82 && !snap.MasterMuted && snap.VoiceVolume == 74 && snap.VoiceMuted &&
                   snap.RadioStationName.Length == 40 && snap.RouteNextSystem.Length == 40 && snap.RouteRemaining == 12 &&
                   snap.CargoUsed == 64 && snap.CargoCapacity == 128 && Math.Abs(snap.GravityG - 1.45) < 0.001 &&
                   snap.CanopyBreached && snap.CanopyOxygenSec == 95 && snap.CovasState == "speaking" &&
                   snap.RebuyRisk == "safe" && snap.RebuyCount == 7 && !snap.NightMode,
                "HardwareTelemetrySnapshot must include extended live context, SD-2 dial fields, and SD-3 tile fields with bounded string lengths.");

            byte[] udpBytes = JsonSerializer.SerializeToUtf8Bytes(snap, CoreJsonContext.Default.HardwareTelemetrySnapshot);
            Assert(udpBytes.Length < 1200, $"HardwareTelemetrySnapshot UDP payload should stay under 1200 bytes (got {udpBytes.Length}).");

            foreach (string key in HardwareTelemetrySvgRenderer.SupportedIconKeys)
            {
                string svg = HardwareTelemetrySnapshotBuilder.BuildSvgIcon(key, snap);
                Assert(svg.Contains("<svg", StringComparison.Ordinal) && svg.Contains("</svg>", StringComparison.Ordinal),
                    $"BuildSvgIcon('{key}') must return valid SVG markup.");
                _ = System.Xml.Linq.XDocument.Parse(svg);
                string uri = HardwareTelemetrySvgRenderer.ToSvgDataUri(svg);
                Assert(uri.StartsWith("data:image/svg+xml;charset=utf-8,", StringComparison.Ordinal) &&
                       !uri.Contains('#') && !uri.Contains('"') && !uri.Contains('<') && !uri.Contains('>'),
                    $"ToSvgDataUri('{key}') must use utf-8 charset and escape special characters.");
            }

            // Visual bars on pips, fuel, hull, cargo, radio, and exo
            foreach (string barKey in new[] { "pips", "fuel", "hull", "cargo", "radio", "exo" })
            {
                string barSvg = HardwareTelemetrySnapshotBuilder.BuildSvgIcon(barKey, snap);
                Assert(barSvg.Contains("y='96'", StringComparison.Ordinal),
                    $"SVG tile '{barKey}' must render visual progress/segment bar at y='96'.");
            }

            // Night Mode Red Shift palette on both normal tiles and dial SVG fallback
            var nightSnap = snap with { NightMode = true };
            foreach (string key in HardwareTelemetrySvgRenderer.SupportedIconKeys)
            {
                string nSvg = HardwareTelemetrySnapshotBuilder.BuildSvgIcon(key, nightSnap);
                _ = System.Xml.Linq.XDocument.Parse(nSvg);
                Assert(nSvg.Contains("#0E0303", StringComparison.Ordinal) && nSvg.Contains("#FFCCBB", StringComparison.Ordinal),
                    $"Night Mode SVG tile '{key}' must use Red Shift background and text colors.");
            }
            string nightDialSvg = HardwareTelemetrySvgRenderer.BuildDialSvgIcon("RADIO LIVE", "65%", 65, "#22C55E", nightMode: true);
            _ = System.Xml.Linq.XDocument.Parse(nightDialSvg);
            Assert(nightDialSvg.Contains("#0E0303", StringComparison.Ordinal) && nightDialSvg.Contains("#E53935", StringComparison.Ordinal),
                "Night Mode dial SVG fallback must apply Red Shift palette.");

            // Pure-C# 144x144 PNG raster renderer (legacy StreamDock fallback)
            byte[] pngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
            foreach (string pngKey in new[] { "pips", "fuel", "hull", "cargo", "exo", "route", "canopy", "covas", "rebuy", "led" })
            {
                byte[] pngBytes = HardwareTelemetrySnapshotBuilder.BuildPngIcon(pngKey, snap);
                Assert(pngBytes.Length > 100 && pngBytes.AsSpan(0, 8).SequenceEqual(pngSig) &&
                       System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(pngBytes.AsSpan(16, 4)) == 144 &&
                       System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(pngBytes.AsSpan(20, 4)) == 144,
                    $"BuildPngIcon('{pngKey}') must emit a valid 144x144 PNG image.");
                Assert(HardwareTelemetryPngRenderer.ToPngDataUri(pngBytes).StartsWith("data:image/png;base64,", StringComparison.Ordinal),
                    "ToPngDataUri must emit data:image/png;base64, prefix.");
            }
            byte[] offPng = HardwareTelemetryPngRenderer.BuildOfflinePngIcon("fuel");
            byte[] dialPng = HardwareTelemetryPngRenderer.BuildDialPngIcon("MASTER VOL", "80%", 80, "#38BDF8", nightMode: true);
            Assert(offPng.AsSpan(0, 8).SequenceEqual(pngSig) && dialPng.AsSpan(0, 8).SequenceEqual(pngSig),
                "Offline and Red Shift dial PNG renderers must emit valid PNG images.");

            // Custom label overrides on SVG & PNG (active LED action, telemetry tile, and offline tile)
            string customLedSvg = HardwareTelemetrySvgRenderer.BuildSvgIcon("led", new HardwareSvgData(), "STOP TTS");
            _ = System.Xml.Linq.XDocument.Parse(customLedSvg);
            string customFuelSvg = HardwareTelemetrySvgRenderer.BuildSvgIcon("fuel", new HardwareSvgData { FuelPct = 50 }, "COMB");
            _ = System.Xml.Linq.XDocument.Parse(customFuelSvg);
            string customOffSvg = HardwareTelemetrySvgRenderer.BuildOfflineSvgIcon("led", "BOOST");
            _ = System.Xml.Linq.XDocument.Parse(customOffSvg);
            Assert(customLedSvg.Contains("ACTION", StringComparison.Ordinal) && customLedSvg.Contains("STOP TTS", StringComparison.Ordinal) &&
                   customFuelSvg.Contains("COMB", StringComparison.Ordinal) && customFuelSvg.Contains("50%", StringComparison.Ordinal) &&
                   customOffSvg.Contains("BOOST", StringComparison.Ordinal) && customOffSvg.Contains("OFFLINE", StringComparison.Ordinal),
                "Custom label overrides must update LED/action values, telemetry headers, and offline labels cleanly.");
            byte[] customLedPng = HardwareTelemetryPngRenderer.BuildPngIcon("led", new HardwareSvgData(), "STOP TTS");
            Assert(customLedPng.AsSpan(0, 8).SequenceEqual(pngSig), "Custom label PNG rendering must emit valid PNG.");

            // Diacritic folding and [ ] bracket glyphs in PNG renderer
            byte[] accentedPng = HardwareTelemetryPngRenderer.BuildPngIcon("led", new HardwareSvgData(), "MISIÓN");
            byte[] asciiPng = HardwareTelemetryPngRenderer.BuildPngIcon("led", new HardwareSvgData(), "MISION");
            byte[] ptPng = HardwareTelemetryPngRenderer.BuildPngIcon("led", new HardwareSvgData(), "AÇÕES");
            byte[] redactedBracketPng = HardwareTelemetryPngRenderer.BuildPngIcon("route", new HardwareSvgData { RouteNextSystem = "[REDACTED]", RouteRemaining = 3 });
            byte[] redactedFallbackPng = HardwareTelemetryPngRenderer.BuildPngIcon("route", new HardwareSvgData { RouteNextSystem = "?REDACTED?", RouteRemaining = 3 });
            Assert(accentedPng.AsSpan().SequenceEqual(asciiPng) &&
                   ptPng.AsSpan(0, 8).SequenceEqual(pngSig) &&
                   redactedBracketPng.AsSpan(0, 8).SequenceEqual(pngSig) &&
                   !redactedBracketPng.AsSpan().SequenceEqual(redactedFallbackPng),
                "PNG renderer must fold Latin diacritics cleanly and render distinct '[' / ']' glyphs instead of '?'.");
            string offlineSvg = HardwareTelemetrySvgRenderer.BuildOfflineSvgIcon("fuel");
            Assert(offlineSvg.Contains("OFFLINE", StringComparison.Ordinal), "Offline SVG icon must display OFFLINE.");

            // XML 1.0 safety: control/noncharacter/lone-surrogate chars stripped and UTF-16 surrogate pairs never split by truncation
            var hostileSnap = snap with { TargetName = "A\u0001B\u0007C\u001F\uFFFF\uD83D" + "Z" };
            string hostileSvg = HardwareTelemetrySnapshotBuilder.BuildSvgIcon("target", hostileSnap);
            var parsedSvg = System.Xml.Linq.XDocument.Parse(hostileSvg);
            Assert(parsedSvg.Root is not null && !hostileSvg.Contains('\u0001') && !hostileSvg.Contains('\u0007') &&
                   !hostileSvg.Contains('\uFFFF') && !hostileSvg.Contains('\uD83D'),
                "SVG renderer must strip illegal XML 1.0 control chars, noncharacters, and lone surrogates.");
            string lowSurrSvg = HardwareTelemetrySnapshotBuilder.BuildSvgIcon("target", snap with { TargetName = "X\uDE80Y" });
            _ = System.Xml.Linq.XDocument.Parse(lowSurrSvg);
            Assert(!lowSurrSvg.Contains('\uDE80'), "SVG renderer must strip unpaired low surrogates.");
            // 11-char prefix + 2-char surrogate pair = length 13 > target maxLen 12, exercising high-surrogate boundary check
            string surrSvg = HardwareTelemetrySnapshotBuilder.BuildSvgIcon("target", snap with { TargetName = "12345678901\uD83D\uDE80" });
            _ = System.Xml.Linq.XDocument.Parse(surrSvg);
            Assert(surrSvg.Contains("12345678901", StringComparison.Ordinal) && !surrSvg.Contains('\uD83D'),
                "SVG renderer truncation must not emit an unpaired UTF-16 high surrogate.");

            // 2. OpenDeckPluginPackager: missing binary guard, install, skip-unchanged, ZIP + Unix 0755, symlink guard
            string fakeAppBase = Path.Combine(tempDir, "appbase");
            string installDir = Path.Combine(tempDir, "opendeck-plugins", OpenDeckPluginPackager.PluginFolderName);
            Directory.CreateDirectory(fakeAppBase);

            var missingBinRes = OpenDeckPluginPackager.InstallToDirectory(installDir, 5050, new string('A', 64), cfg.ConfigFilePath, fakeAppBase, requireBinary: true);
            Assert(!missingBinRes.Success && !missingBinRes.BinaryBundled,
                "InstallToDirectory must fail cleanly when required bridge binary is missing.");

            Directory.CreateDirectory(Path.Combine(fakeAppBase, "OpenDeck"));
            string fakeWinBin = Path.Combine(fakeAppBase, "OpenDeck", OpenDeckPluginPackager.WindowsBridgeBinaryName);
            string fakeLinBin = Path.Combine(fakeAppBase, "OpenDeck", OpenDeckPluginPackager.LinuxBridgeBinaryName);
            await File.WriteAllBytesAsync(fakeWinBin, "WINBIN"u8.ToArray());
            await File.WriteAllBytesAsync(fakeLinBin, "LINBIN"u8.ToArray());

            var installOk = OpenDeckPluginPackager.InstallToDirectory(installDir, 5123, new string('B', 64), cfg.ConfigFilePath, fakeAppBase, requireBinary: true);
            Assert(installOk.Success && installOk.BinaryBundled && !installOk.BinarySkippedUpToDate,
                $"InstallToDirectory failed: {installOk.Message}");

            var installAgain = OpenDeckPluginPackager.InstallToDirectory(installDir, 5123, new string('B', 64), cfg.ConfigFilePath, fakeAppBase, requireBinary: true);
            Assert(installAgain.Success && installAgain.BinarySkippedUpToDate,
                "Reinstalling with unchanged binary must skip overwriting the executable.");

            string manifestText = await File.ReadAllTextAsync(Path.Combine(installDir, "manifest.json"));
            using (var mDoc = JsonDocument.Parse(manifestText))
            {
                string uuid = mDoc.RootElement.GetProperty("UUID").GetString() ?? "";
                Assert(uuid == "com.hudnopy.deck" && uuid == uuid.ToLowerInvariant(), "Plugin UUID must be lowercase.");
                string ver = mDoc.RootElement.GetProperty("Version").GetString() ?? "";
                Assert(ver == OpenDeckPluginPackager.ResolveManifestVersion(),
                    $"manifest.json Version '{ver}' must derive from ProductVersion.");
                var actions = mDoc.RootElement.GetProperty("Actions").EnumerateArray().ToList();
                Assert(actions.Count == 4, $"Expected 4 universal actions in manifest.json, got {actions.Count}.");
                var dial = actions.First(a => a.GetProperty("UUID").GetString() == "com.hudnopy.deck.dial");
                Assert(dial.GetProperty("Encoder").GetProperty("layout").GetString() == "$B1",
                    "Dial action must declare Encoder layout '$B1' for setFeedback screens.");
            }
            string piHtml = await File.ReadAllTextAsync(Path.Combine(installDir, "pi", "inspector.html"));
            string piJs = await File.ReadAllTextAsync(Path.Combine(installDir, "pi", "inspector.js"));
            Assert(!piHtml.Contains("onclick=", StringComparison.OrdinalIgnoreCase) &&
                   !piHtml.Contains("onchange=", StringComparison.OrdinalIgnoreCase) &&
                   piHtml.Contains("id=\"actionSearch\"", StringComparison.Ordinal) &&
                   piHtml.Contains("id=\"iconPreview\"", StringComparison.Ordinal) &&
                   piHtml.Contains("id=\"imageEncoding\"", StringComparison.Ordinal) &&
                   piHtml.Contains("id=\"longPressActionType\"", StringComparison.Ordinal) &&
                   piHtml.Contains("id=\"longPressActionId\"", StringComparison.Ordinal) &&
                   piHtml.Contains("id=\"longPressMs\"", StringComparison.Ordinal) &&
                   piHtml.Contains("master_volume", StringComparison.Ordinal) &&
                   piHtml.Contains("voice_volume", StringComparison.Ordinal) &&
                   piHtml.Contains("radio_station_cycle", StringComparison.Ordinal) &&
                   piHtml.Contains("route_step", StringComparison.Ordinal) &&
                   piHtml.Contains("tts_stop", StringComparison.Ordinal) &&
                   piHtml.Contains("route_copy_next", StringComparison.Ordinal) &&
                   piHtml.Contains("comms_preset", StringComparison.Ordinal) &&
                   piHtml.Contains("covas_quick", StringComparison.Ordinal) &&
                   piHtml.Contains("flight_recorder_toggle", StringComparison.Ordinal) &&
                   piHtml.Contains("checklist_reset", StringComparison.Ordinal) &&
                   piHtml.Contains("audio_mute_toggle", StringComparison.Ordinal) &&
                   piHtml.Contains("id=\"btnRefreshCatalog\"", StringComparison.Ordinal) &&
                   piHtml.Contains("id=\"btnTestAction\"", StringComparison.Ordinal) &&
                   piJs.Contains("sendToPlugin", StringComparison.Ordinal) &&
                   piJs.Contains("defaultIconForAction", StringComparison.Ordinal) &&
                   piJs.Contains("optgroup", StringComparison.Ordinal) &&
                   piJs.Contains("previewIcon", StringComparison.Ordinal) &&
                   piJs.Contains("testAction", StringComparison.Ordinal) &&
                   piJs.Contains("longPressActionType", StringComparison.Ordinal) &&
                   piJs.Contains("I18N", StringComparison.Ordinal) &&
                   piHtml.Contains("id=\"customTitle\"", StringComparison.Ordinal) &&
                   piJs.Contains("suggestIconForAction", StringComparison.Ordinal) &&
                   piJs.Contains("customTitle:", StringComparison.Ordinal) &&
                   piHtml.Contains("value=\"png\"", StringComparison.Ordinal) &&
                   piJs.Contains("encPng", StringComparison.Ordinal) &&
                   piJs.Contains("route:", StringComparison.Ordinal) &&
                   piJs.Contains("cargo:", StringComparison.Ordinal) &&
                   piJs.Contains("gravity:", StringComparison.Ordinal) &&
                   piJs.Contains("canopy:", StringComparison.Ordinal) &&
                   piJs.Contains("covas:", StringComparison.Ordinal) &&
                   piJs.Contains("rebuy:", StringComparison.Ordinal) &&
                   piJs.Contains("es:", StringComparison.Ordinal) &&
                   piJs.Contains("fr:", StringComparison.Ordinal) &&
                   piJs.Contains("de:", StringComparison.Ordinal) &&
                   piJs.Contains("ru:", StringComparison.Ordinal) &&
                   piJs.Contains("pt:", StringComparison.Ordinal) &&
                   !piJs.Contains("fetch(", StringComparison.OrdinalIgnoreCase),
                "Property Inspector must use sendToPlugin (no direct fetch/inline handlers), include SD-1/SD-2 controls, and localize across 6 languages.");

            string sampleSvg = HardwareTelemetrySvgRenderer.BuildDialSvgIcon("RADIO LIVE", "65%", 65, "#22C55E");
            string b64Uri = HardwareTelemetrySvgRenderer.ToSvgBase64DataUri(sampleSvg);
            Assert(b64Uri.StartsWith("data:image/svg+xml;base64,", StringComparison.Ordinal) &&
                   Encoding.UTF8.GetString(Convert.FromBase64String(b64Uri["data:image/svg+xml;base64,".Length..])).Contains("<svg", StringComparison.Ordinal) &&
                   sampleSvg.Contains("65%", StringComparison.Ordinal),
                "ToSvgBase64DataUri and BuildDialSvgIcon must emit valid base64 SVG markup for StreamDock/clone hosts.");

            string sdDir = OpenDeckPluginPackager.GetStreamDockPluginsDirectory();
            Assert(sdDir.Contains("StreamDock", StringComparison.OrdinalIgnoreCase) &&
                   sdDir.EndsWith(OpenDeckPluginPackager.PluginFolderName, StringComparison.Ordinal),
                $"GetStreamDockPluginsDirectory must target StreamDock plugins folder (got '{sdDir}').");
            string fakeAppData = Path.Combine(tempDir, "fake-appdata");
            Directory.CreateDirectory(Path.Combine(fakeAppData, "Mirabox", "StreamDock"));
            Assert(OpenDeckPluginPackager.GetStreamDockPluginsDirectory(fakeAppData)
                .Equals(Path.Combine(fakeAppData, "Mirabox", "StreamDock", "plugins", OpenDeckPluginPackager.PluginFolderName), StringComparison.Ordinal),
                "GetStreamDockPluginsDirectory must detect existing Mirabox\\StreamDock OEM folder.");

            string sdPluginPath = Path.Combine(tempDir, $"{OpenDeckPluginPackager.PluginUuid}.streamDeckPlugin");
            var sdPkgRes = OpenDeckPluginPackager.ExportToZip(sdPluginPath, 5123, new string('B', 64), cfg.ConfigFilePath, fakeAppBase, requireBinary: true);
            Assert(sdPkgRes.Success && File.Exists(sdPluginPath), $"ExportToZip(.streamDeckPlugin) failed: {sdPkgRes.Message}");

            var sdHost = BridgeLoader.ParseHostInfo("""{"application":{"name":"StreamDock AJAZZ","language":"es-ES"}}""");
            var spoofHost = BridgeLoader.ParseHostInfo("""{"application":{"name":"Stream Deck","language":"en"}}""", @"C:\Users\cmdr\AppData\Roaming\HotSpot\StreamDock\plugins\com.hudnopy.deck.sdPlugin\bin");
            var soomfonHost = BridgeLoader.ParseHostInfo("""{"application":{"name":"Soomfon Stream Controller","language":"de"}}""");
            var elHost = BridgeLoader.ParseHostInfo("""{"application":{"name":"Elgato Stream Deck","language":"en"}}""", @"C:\Users\cmdr\AppData\Roaming\Elgato\StreamDeck\Plugins\com.hudnopy.deck.sdPlugin\bin");
            Assert(sdHost.PreferBase64Svg && sdHost.SendDialImageFallback && sdHost.HostLanguage == "es-ES" &&
                   spoofHost.PreferBase64Svg && spoofHost.SendDialImageFallback &&
                   soomfonHost.PreferBase64Svg && soomfonHost.SendDialImageFallback &&
                   !elHost.PreferBase64Svg && !elHost.SendDialImageFallback && elHost.HostLanguage == "en",
                "ParseHostInfo must detect StreamDock/OEM hosts by name OR install path even when spoofing 'Stream Deck'.");

            string bridgeCfgText = await File.ReadAllTextAsync(Path.Combine(installDir, "bridge-config.json"));
            Assert(bridgeCfgText.Contains(Path.GetFileName(OpenDeckPluginPackager.ResolveDiscoveryFilePath(cfg.ConfigFilePath)), StringComparison.Ordinal),
                "bridge-config.json must include isolated runtimeDiscoveryPath.");

            // Distinct sidebar action PNG assets installed
            byte[] assetAction = await File.ReadAllBytesAsync(Path.Combine(installDir, "assets", "action.png"));
            byte[] assetMonitor = await File.ReadAllBytesAsync(Path.Combine(installDir, "assets", "monitor.png"));
            byte[] assetDial = await File.ReadAllBytesAsync(Path.Combine(installDir, "assets", "dial.png"));
            byte[] assetAlerts = await File.ReadAllBytesAsync(Path.Combine(installDir, "assets", "alerts.png"));
            Assert(assetAction.AsSpan(0, 8).SequenceEqual(pngSig) &&
                   assetMonitor.AsSpan(0, 8).SequenceEqual(pngSig) &&
                   assetDial.AsSpan(0, 8).SequenceEqual(pngSig) &&
                   assetAlerts.AsSpan(0, 8).SequenceEqual(pngSig) &&
                   !assetAction.AsSpan().SequenceEqual(assetMonitor) &&
                   !assetAction.AsSpan().SequenceEqual(assetDial) &&
                   !assetAction.AsSpan().SequenceEqual(assetAlerts) &&
                   !assetMonitor.AsSpan().SequenceEqual(assetDial) &&
                   !assetMonitor.AsSpan().SequenceEqual(assetAlerts) &&
                   !assetDial.AsSpan().SequenceEqual(assetAlerts),
                "Installed action/monitor/dial/alerts PNG assets must be valid and byte-distinct.");

            string zipPath = Path.Combine(tempDir, "hudnopy-deck.sdPlugin.zip");
            var zipRes = OpenDeckPluginPackager.ExportToZip(zipPath, 5123, new string('B', 64), cfg.ConfigFilePath, fakeAppBase, requireBinary: true);
            Assert(zipRes.Success && File.Exists(zipPath), $"ExportToZip failed: {zipRes.Message}");
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                var linEntry = zip.GetEntry($"{OpenDeckPluginPackager.PluginFolderName}/bin/{OpenDeckPluginPackager.LinuxBridgeBinaryName}");
                Assert(linEntry is not null && linEntry.ExternalAttributes == unchecked(0x81ED << 16),
                    "Linux bridge binary inside exported ZIP must preserve 0755 executable permissions.");
                var zBridgeEntry = zip.GetEntry($"{OpenDeckPluginPackager.PluginFolderName}/bridge-config.json");
                Assert(zBridgeEntry is not null, "Exported ZIP must include bridge-config.json.");
                using var zStream = zBridgeEntry!.Open();
                using var zDoc = await JsonDocument.ParseAsync(zStream);
                Assert(string.IsNullOrEmpty(zDoc.RootElement.GetProperty("runtimeDiscoveryPath").GetString()),
                    "Exported ZIP bridge-config.json must omit local OS username runtimeDiscoveryPath.");
            }

            // 3. Bridge CLI parser, TLS thumbprint pinning & SVG throttle
            Assert(BridgeLoader.TryParseLaunchArgs(["-port", "28196", "-pluginUUID", "abc", "-registerEvent", "registerPlugin", "-info", "{}", "-extraHostFlag", "1"], out var launchArgs, out _) &&
                   launchArgs is { Port: 28196, PluginUuid: "abc", RegisterEvent: "registerPlugin" },
                "Bridge CLI parser must accept OpenAction args and ignore unknown host flags.");
            Assert(!BridgeLoader.TryParseLaunchArgs(["-port", "0"], out _, out _), "Bridge CLI parser must reject invalid args.");

            using (var rsa = RSA.Create(2048))
            {
                var certReq = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using var selfCert = certReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
                string fp = selfCert.GetCertHashString(HashAlgorithmName.SHA256);
                Assert(BridgeLoader.ValidatePinnedCertificate(selfCert, fp, SslPolicyErrors.RemoteCertificateChainErrors),
                    "Pinned cert validator must accept exact SHA-256 thumbprint match.");
                Assert(!BridgeLoader.ValidatePinnedCertificate(selfCert, "", SslPolicyErrors.None),
                    "Pinned cert validator must fail closed when expected thumbprint is empty.");
                Assert(!BridgeLoader.ValidatePinnedCertificate(selfCert, new string('0', 64), SslPolicyErrors.None),
                    "Pinned cert validator must reject mismatched thumbprint.");
            }

            var binding = new BridgeBinding { Context = "ctx1", ActionUuid = "com.hudnopy.deck.monitor" };
            Assert(BridgeThrottle.TryClaimSend(binding, "<svg>1</svg>", 1000, force: false, out int defer0, out long seq1) && defer0 == 0 && seq1 > 0,
                "First SVG update must send immediately.");
            Assert(!BridgeThrottle.TryClaimSend(binding, "<svg>1</svg>", 1500, force: false, out int deferDup, out _) && deferDup == 0,
                "Identical SVG update must be skipped without deferral.");
            Assert(!BridgeThrottle.TryClaimSend(binding, "<svg>2</svg>", 1050, force: false, out int deferRapid, out _) && deferRapid > 0,
                "Rapid SVG update within 150 ms must be deferred for trailing-edge flush.");
            Assert(BridgeThrottle.TryTakePendingSvg(binding, 1200, out string? flushedSvg, out long seq2) && flushedSvg == "<svg>2</svg>" && seq2 > seq1,
                "Trailing-edge flush must deliver the deferred latest SVG with a newer SendSeq.");
            Assert(!BridgeThrottle.TryTakePendingSvg(binding, 1300, out _, out _),
                "Subsequent flush with no pending SVG must return false.");

            // Verify BridgeConfigLoader.ResolveEndpoint prefers runtime discovery file and falls back when empty
            string fakeDiscPath = Path.Combine(tempDir, "rot-discovery.json");
            await File.WriteAllTextAsync(fakeDiscPath, $$"""{"port":6123,"certSha256":"{{new string('C', 64)}}","hardwareApiEnabled":true,"hardwareActionsEnabled":true,"updatedUtc":"2026-01-01T00:00:00Z"}""");
            var resolvedEp = BridgeLoader.ResolveEndpoint(new BridgeCfg(5050, new string('A', 64), fakeDiscPath));
            var fallbackEp = BridgeLoader.ResolveEndpoint(new BridgeCfg(5050, new string('A', 64), ""), defaultDiscoveryOverride: fakeDiscPath);
            Assert(resolvedEp.Port == 6123 && resolvedEp.CertSha256 == new string('C', 64) &&
                   fallbackEp.Port == 6123 && fallbackEp.CertSha256 == new string('C', 64),
                "ResolveEndpoint must override static port/thumbprint from explicit or default runtime discovery file.");

            // Verify ConfigService invariant: EnableHardwareApi=false forces EnableHardwareActions=false
            lock (ConfigService.StateSyncRoot)
            {
                cfg.Current.EnableHardwareApi = false;
                cfg.Current.EnableHardwareActions = true;
            }
            cfg.Save();
            Assert(!cfg.Current.EnableHardwareActions,
                "ConfigService.Save must enforce EnableHardwareActions=false when EnableHardwareApi=false.");

            // 4. WebServerService Hardware API opt-in isolation, security & discovery file
            await using var webScope = await TestWebServerScope.StartAsync(cfg);
            var webServer = webScope.Server;
            webServer.StreamerPrivacy = new StreamerPrivacyService(cfg);
            Assert(webServer.IsRunning, $"WebServer failed to start: {webServer.StatusMessage}");

            string discPath = OpenDeckPluginPackager.ResolveDiscoveryFilePath(cfg.ConfigFilePath);
            Assert(!File.Exists(discPath), "hardware-bridge.json must not be created while EnableHardwareApi is false and no prior file exists.");

            string serverFp = webServer.CertificateFingerprint!;
            using var httpHandler = new SocketsHttpHandler { AllowAutoRedirect = false };
            httpHandler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                BridgeLoader.ValidatePinnedCertificate(cert as X509Certificate2, serverFp, errors);
            using var http = new HttpClient(httpHandler, disposeHandler: true);
            string baseUrl = $"https://127.0.0.1:{webServer.CurrentPort}";

            // Disabled: 404 everywhere (including /api/hardware/icon/fuel)
            Assert((await http.GetAsync($"{baseUrl}/api/hardware/state")).StatusCode == HttpStatusCode.NotFound, "Disabled Hardware API state must return 404.");
            Assert((await http.GetAsync($"{baseUrl}/api/hardware/icon/fuel")).StatusCode == HttpStatusCode.NotFound, "Disabled Hardware API icon must return 404.");
            Assert((await http.GetAsync($"{baseUrl}/api/hardware/catalog")).StatusCode == HttpStatusCode.NotFound, "Disabled Hardware API catalog must return 404.");
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/hardware/action")
            {
                Content = new StringContent("""{"type":"alerts_dismiss"}""", Encoding.UTF8, "application/json")
            })
            {
                Assert((await http.SendAsync(req)).StatusCode == HttpStatusCode.NotFound, "Disabled Hardware actions must return 404.");
            }

            // Read-only enabled: icon 200 SVG, catalog 200 (redacts custom macro under Streamer Privacy, tank/mining presets, no stealth), action 404
            lock (ConfigService.StateSyncRoot)
            {
                cfg.Current.EnableHardwareApi = true;
                cfg.Current.StreamerPrivacyEnabled = true;
            }
            webServer.SyncHardwareDiscoveryFile();
            Assert(File.Exists(discPath), "hardware-bridge.json discovery file must be written beside isolated config.json once EnableHardwareApi is true.");
            string discJson = await File.ReadAllTextAsync(discPath);
            using (var discDoc = JsonDocument.Parse(discJson))
            {
                Assert(discDoc.RootElement.GetProperty("port").GetInt32() == webServer.CurrentPort &&
                       !string.IsNullOrWhiteSpace(discDoc.RootElement.GetProperty("certSha256").GetString()),
                    "hardware-bridge.json must record live port and SHA-256 cert thumbprint.");
            }
            var iconResp = await http.GetAsync($"{baseUrl}/api/hardware/icon/fuel");
            Assert(iconResp.StatusCode == HttpStatusCode.OK && (await iconResp.Content.ReadAsStringAsync()).Contains("<svg", StringComparison.Ordinal),
                "Enabled /api/hardware/icon/fuel must return 200 SVG.");
            var pngIconResp = await http.GetAsync($"{baseUrl}/api/hardware/icon/fuel.png");
            byte[] pngIconBody = await pngIconResp.Content.ReadAsByteArrayAsync();
            Assert(pngIconResp.StatusCode == HttpStatusCode.OK &&
                   string.Equals(pngIconResp.Content.Headers.ContentType?.MediaType, "image/png", StringComparison.OrdinalIgnoreCase) &&
                   pngIconBody.AsSpan(0, 8).SequenceEqual(pngSig),
                "Enabled /api/hardware/icon/fuel.png must return 200 image/png with valid PNG signature.");

            var catResp = await http.GetAsync($"{baseUrl}/api/hardware/catalog");
            Assert(catResp.StatusCode == HttpStatusCode.OK, $"Catalog expected 200, got {catResp.StatusCode}.");
            string catBody = await catResp.Content.ReadAsStringAsync();
            using (var catDoc = JsonDocument.Parse(catBody))
            {
                Assert(!catDoc.RootElement.GetProperty("actionsEnabled").GetBoolean() &&
                       catDoc.RootElement.GetProperty("iconKeys").GetArrayLength() == 26,
                    "Catalog must reflect actionsEnabled=false and 26 icon keys.");
                Assert(!catBody.Contains("Secret CMDR Macro", StringComparison.Ordinal) &&
                       !catBody.Contains("Secret Prefixed Macro", StringComparison.Ordinal) &&
                       !catBody.Contains("Macro:Macro:", StringComparison.Ordinal),
                    $"Catalog leaked unredacted custom macro name or emitted double Macro: prefix: {catBody}");
                var macroIds = catDoc.RootElement.GetProperty("macros").EnumerateArray().Select(m => m.GetProperty("id").GetString() ?? "").ToList();
                var actionIds = catDoc.RootElement.GetProperty("actions").EnumerateArray().Select(a => a.GetProperty("id").GetString() ?? "").ToList();
                Assert(macroIds.Contains("Macro:dock_seq") && macroIds.Contains("Macro:already_prefixed") &&
                       !actionIds.Contains("Macro:dock_seq") && !actionIds.Contains("Macro:already_prefixed"),
                    "Custom macros must appear once in `macros` (normalized) and never duplicate inside `actions`.");
                var macroLabels = catDoc.RootElement.GetProperty("macros").EnumerateArray().Select(m => m.GetProperty("label").GetString() ?? "").ToList();
                Assert(macroLabels.Contains("Macro #1") && !macroLabels.Contains("Secret CMDR Macro"),
                    $"Streamer Privacy must redact custom macro names in /api/hardware/catalog (got: [{string.Join(", ", macroLabels)}]).");
                var pipIds = catDoc.RootElement.GetProperty("pipPresets").EnumerateArray().Select(p => p.GetProperty("id").GetString() ?? "").ToList();
                Assert(pipIds.Contains("tank") && pipIds.Contains("mining") && !pipIds.Contains("stealth"),
                    $"PIP presets must match PipAdvisorEngine (tank/mining, not stealth; got: [{string.Join(", ", pipIds)}]).");
                Assert(!catBody.Contains("Secret Squadron Wing Callout", StringComparison.Ordinal),
                    $"Streamer Privacy must redact custom comms preset labels in /api/hardware/catalog: {catBody}");
                var commsArr = catDoc.RootElement.GetProperty("commsPresets").EnumerateArray().ToList();
                Assert(commsArr.Any(c => c.GetProperty("id").GetString() == "o7" && c.GetProperty("label").GetString() == "o7 Salute") &&
                       commsArr.Any(c => c.GetProperty("id").GetString() == "cmdr_secret_comms" && (c.GetProperty("label").GetString() ?? "").StartsWith("Comms #", StringComparison.Ordinal)),
                    "Catalog commsPresets must preserve defaults and redact custom preset names under Streamer Privacy.");
                var covasIds = catDoc.RootElement.GetProperty("covasPresets").EnumerateArray().Select(c => c.GetProperty("id").GetString() ?? "").ToList();
                Assert(covasIds.Contains("status") && covasIds.Contains("preflight") && covasIds.Contains("galnet") && covasIds.Contains("session") && covasIds.Contains("clear"),
                    "Catalog must expose all 5 COVAS quick presets.");
            }
            string prevCatLang;
            lock (ConfigService.StateSyncRoot)
            {
                prevCatLang = cfg.Current.InterfaceLanguage;
                cfg.Current.InterfaceLanguage = "es-ES";
            }
            try
            {
                var esCatResp = await http.GetAsync($"{baseUrl}/api/hardware/catalog");
                Assert(esCatResp.StatusCode == HttpStatusCode.OK, "Spanish catalog request expected 200.");
                using var esCatDoc = JsonDocument.Parse(await esCatResp.Content.ReadAsStringAsync());
                Assert(esCatDoc.RootElement.GetProperty("language").GetString() == "es-ES" &&
                       esCatDoc.RootElement.GetProperty("pipPresets").EnumerateArray().Any(p => (p.GetProperty("label").GetString() ?? "").Contains("Equilibrado", StringComparison.Ordinal)) &&
                       esCatDoc.RootElement.GetProperty("covasPresets").EnumerateArray().Any(p => (p.GetProperty("label").GetString() ?? "").Contains("Estado de nave", StringComparison.Ordinal)),
                    "Catalog must emit active language and localized PIP/COVAS preset labels.");
            }
            finally
            {
                lock (ConfigService.StateSyncRoot)
                    cfg.Current.InterfaceLanguage = prevCatLang;
            }
            lock (ConfigService.StateSyncRoot)
            {
                cfg.Current.StreamerPrivacyEnabled = true;
                cfg.Current.StreamerPrivacyHideCredits = true;
            }
            var privStateResp = await http.GetAsync($"{baseUrl}/api/hardware/state");
            Assert(privStateResp.StatusCode == HttpStatusCode.OK, "Hardware state expected 200 under Streamer Privacy.");
            using (var privStateDoc = JsonDocument.Parse(await privStateResp.Content.ReadAsStringAsync()))
            {
                Assert(privStateDoc.RootElement.GetProperty("rebuyRisk").GetString() == "hidden" &&
                       privStateDoc.RootElement.GetProperty("rebuyCount").GetInt32() == -1,
                    "HideCredits privacy must mask rebuyRisk='hidden' and rebuyCount=-1 in /api/hardware/state.");
            }
            lock (ConfigService.StateSyncRoot)
            {
                cfg.Current.StreamerPrivacyEnabled = false;
                cfg.Current.StreamerPrivacyHideCredits = false;
            }
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/hardware/action")
            {
                Content = new StringContent("""{"type":"alerts_dismiss"}""", Encoding.UTF8, "application/json")
            })
            {
                Assert((await http.SendAsync(req)).StatusCode == HttpStatusCode.NotFound, "POST /api/hardware/action must return 404 when EnableHardwareActions is false.");
            }

            // Actions enabled: guard checks + happy path + trailing slash
            lock (ConfigService.StateSyncRoot)
                cfg.Current.EnableHardwareActions = true;
            using (var badCt = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/hardware/action")
            {
                Content = new StringContent("type=alerts_dismiss", Encoding.UTF8, "text/plain")
            })
            {
                Assert((await http.SendAsync(badCt)).StatusCode == HttpStatusCode.UnsupportedMediaType,
                    "POST /api/hardware/action must reject non-JSON Content-Type.");
            }
            using (var badOrigin = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/hardware/action/")
            {
                Content = new StringContent("""{"type":"alerts_dismiss"}""", Encoding.UTF8, "application/json")
            })
            {
                badOrigin.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
                Assert((await http.SendAsync(badOrigin)).StatusCode == HttpStatusCode.Forbidden,
                    "Cross-origin POST /api/hardware/action/ must be rejected with 403.");
            }
            using (var badFetch = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/hardware/action")
            {
                Content = new StringContent("""{"type":"alerts_dismiss"}""", Encoding.UTF8, "application/json")
            })
            {
                badFetch.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");
                Assert((await http.SendAsync(badFetch)).StatusCode == HttpStatusCode.Forbidden,
                    "Cross-site Sec-Fetch-Site POST /api/hardware/action must be rejected with 403.");
            }
            using (var okReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/hardware/action")
            {
                Content = new StringContent("""{"type":"alerts_dismiss"}""", Encoding.UTF8, "application/json")
            })
            {
                var okResp = await http.SendAsync(okReq);
                Assert(okResp.StatusCode == HttpStatusCode.OK, $"Valid loopback action expected 200, got {okResp.StatusCode}.");
            }
            using (var badTypeReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/hardware/action")
            {
                Content = new StringContent("""{"type":"exec_shell"}""", Encoding.UTF8, "application/json")
            })
            {
                Assert((await http.SendAsync(badTypeReq)).StatusCode == HttpStatusCode.BadRequest,
                    "Unsupported hardware action type must return 400.");
            }
            using (var cancelMacroReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/hardware/action")
            {
                Content = new StringContent("""{"type":"macro_cancel"}""", Encoding.UTF8, "application/json")
            })
            {
                Assert((await http.SendAsync(cancelMacroReq)).StatusCode == HttpStatusCode.OK,
                    "POST /api/hardware/action macro_cancel must return 200.");
            }
            using (var volNoRadioReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/hardware/action")
            {
                Content = new StringContent("""{"type":"radio_volume","delta":5}""", Encoding.UTF8, "application/json")
            })
            {
                var vr = await http.SendAsync(volNoRadioReq);
                Assert(vr.StatusCode is HttpStatusCode.OK or HttpStatusCode.BadRequest,
                    $"POST /api/hardware/action radio_volume returned unexpected status {vr.StatusCode}.");
            }

            // Block SD-2 action endpoints
            async Task<(HttpStatusCode Code, bool Success, string Message)> PostHwActionAsync(string json)
            {
                using var r = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/hardware/action")
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
                var resp = await http.SendAsync(r);
                string body = await resp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                return (resp.StatusCode,
                    doc.RootElement.GetProperty("success").GetBoolean(),
                    doc.RootElement.TryGetProperty("message", out var mp) ? (mp.GetString() ?? "") : "");
            }

            var ttsRes = await PostHwActionAsync("""{"type":"tts_stop"}""");
            Assert(ttsRes.Code == HttpStatusCode.OK && ttsRes.Success, "tts_stop must return 200 OK success=true.");

            lock (ConfigService.StateSyncRoot)
            {
                cfg.Current.AudioMasterVolumePercent = 80;
                cfg.Current.AudioVoiceVolumePercent = 70;
                cfg.Current.AudioMasterMuted = false;
                cfg.Current.AudioVoiceMuted = false;
                cfg.Current.EnableAiCopilot = false;
            }
            var mVolRes = await PostHwActionAsync("""{"type":"audio_volume","id":"master","delta":10}""");
            var vVolRes = await PostHwActionAsync("""{"type":"audio_volume","id":"voice","value":45}""");
            var badChRes = await PostHwActionAsync("""{"type":"audio_volume","id":"sfx","value":50}""");
            Assert(mVolRes.Success && cfg.Current.AudioMasterVolumePercent == 90 &&
                   vVolRes.Success && cfg.Current.AudioVoiceVolumePercent == 45 &&
                   !badChRes.Success,
                "audio_volume must clamp/apply master & voice volumes and reject unknown channels.");

            var mMuteRes = await PostHwActionAsync("""{"type":"audio_mute_toggle","id":"master"}""");
            var vMuteRes = await PostHwActionAsync("""{"type":"audio_mute_toggle","id":"voice"}""");
            Assert(mMuteRes.Success && cfg.Current.AudioMasterMuted &&
                   vMuteRes.Success && cfg.Current.AudioVoiceMuted,
                "audio_mute_toggle must toggle master and voice mute flags.");
            lock (ConfigService.StateSyncRoot)
            {
                cfg.Current.AudioMasterMuted = false;
                cfg.Current.AudioVoiceMuted = false;
            }

            var covasOffRes = await PostHwActionAsync("""{"type":"covas_quick","id":"status"}""");
            Assert(!covasOffRes.Success, "covas_quick must fail closed when EnableAiCopilot is false (opt-in invariant).");

            Assert(!(await PostHwActionAsync("""{"type":"route_copy_next"}""")).Success, "route_copy_next without RouteFeeder must return success=false.");
            Assert(!(await PostHwActionAsync("""{"type":"route_step","delta":1}""")).Success, "route_step without RouteFeeder must return success=false.");
            Assert(!(await PostHwActionAsync("""{"type":"comms_preset","id":"o7"}""")).Success, "comms_preset without CommsHub must return success=false.");
            Assert(!(await PostHwActionAsync("""{"type":"flight_recorder_toggle"}""")).Success, "flight_recorder_toggle without recorder must return success=false.");
            Assert(!(await PostHwActionAsync("""{"type":"checklist_reset"}""")).Success, "checklist_reset without checklist must return success=false.");
            Assert(!(await PostHwActionAsync("""{"type":"radio_station_step","delta":1}""")).Success, "radio_station_step without radio must return success=false.");

            // Verify RouteFeeder privacy redaction when attached
            using var rfSvc = new RouteFeederService(cfg, webScope.Stack.Watcher, webScope.Stack.Hub, Path.Combine(tempDir, "sd2-route-feeder.json"));
            rfSvc.ImportRouteText("Sol\nShinrarta Dezhra\nColonia", "SD2 Test");
            webServer.RouteFeeder = rfSvc;
            lock (ConfigService.StateSyncRoot)
            {
                cfg.Current.StreamerPrivacyEnabled = true;
                cfg.Current.StreamerPrivacyHideLocation = true;
            }
            var rfPrivStep = await PostHwActionAsync("""{"type":"route_step","delta":1}""");
            Assert(rfPrivStep.Success && !rfPrivStep.Message.Contains("Shinrarta Dezhra", StringComparison.OrdinalIgnoreCase) &&
                   !rfPrivStep.Message.Contains("Colonia", StringComparison.OrdinalIgnoreCase),
                $"route_step must redact system names under HideLocation privacy (got: '{rfPrivStep.Message}').");
            lock (ConfigService.StateSyncRoot)
            {
                cfg.Current.StreamerPrivacyEnabled = false;
                cfg.Current.StreamerPrivacyHideLocation = false;
            }
            var rfOpenStep = await PostHwActionAsync("""{"type":"route_step","delta":-1}""");
            Assert(rfOpenStep.Success && rfOpenStep.Message.Contains("Sol", StringComparison.OrdinalIgnoreCase),
                $"route_step reverse must advance back to Sol (got: '{rfOpenStep.Message}').");
            webServer.RouteFeeder = null;

            // 5. End-to-end mock OpenDeck host WebSocket smoke test against live WebServer
            webServer.SyncHardwareDiscoveryFile();
            int mockPort;
            using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                mockPort = ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{mockPort}/");
            listener.Start();

            var seenEvents = new List<string>();
            int showOkCount = 0;
            int setImageCount = 0;
            bool sentWake = false;
            bool sawPngDataUri = false;
            bool sawAutoLabelSvg = false;
            bool sawCustomLabelSvg = false;
            using var bridgeCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var mockServerTask = Task.Run(async () =>
            {
                var ctx = await listener.GetContextAsync().WaitAsync(bridgeCts.Token);
                var wsCtx = await ctx.AcceptWebSocketAsync(null);
                using var ws = wsCtx.WebSocket;

                async Task SendJson(string json)
                {
                    byte[] b = Encoding.UTF8.GetBytes(json);
                    await ws.SendAsync(b, WebSocketMessageType.Text, true, bridgeCts.Token);
                }

                await SendJson("""{"event":"willAppear","action":"com.hudnopy.deck.monitor","context":"m1","payload":{"settings":{"iconKey":"fuel"}}}""");
                await SendJson("""{"event":"willAppear","action":"com.hudnopy.deck.monitor","context":"m_png","payload":{"settings":{"iconKey":"hull","imageEncoding":"png"}}}""");
                await SendJson("""{"event":"willAppear","action":"com.hudnopy.deck.dial","context":"d1","payload":{"settings":{"dialMode":"radio_volume","dialStep":5}}}""");
                await SendJson("""{"event":"willAppear","action":"com.hudnopy.deck.dial","context":"d2","payload":{"settings":{"dialMode":"master_volume","dialStep":5}}}""");
                await SendJson("""{"event":"willAppear","action":"com.hudnopy.deck.dial","context":"d3","payload":{"settings":{"dialMode":"voice_volume","dialStep":5}}}""");
                await SendJson("""{"event":"willAppear","action":"com.hudnopy.deck.dial","context":"d4","payload":{"settings":{"dialMode":"route_step"}}}""");
                await SendJson("""{"event":"willAppear","action":"com.hudnopy.deck.dial","context":"d_lp","payload":{"settings":{"dialMode":"voice_volume","longPressActionType":"tts_stop","longPressMs":300}}}""");
                await SendJson("""{"event":"willAppear","action":"com.hudnopy.deck.action","context":"bad1","payload":{"settings":{"actionType":"invalid_op","actionId":"x"}}}""");
                await SendJson("""{"event":"willAppear","action":"com.hudnopy.deck.action","context":"ok1","payload":{"settings":{"actionType":"tts_stop"}}}""");
                await SendJson("""{"event":"willAppear","action":"com.hudnopy.deck.action","context":"custom1","payload":{"settings":{"actionType":"bind","actionId":"UseBoostJuice","customTitle":"MY BOOST"}}}""");
                await SendJson("""{"event":"willAppear","action":"com.hudnopy.deck.action","context":"lp1","payload":{"settings":{"actionType":"tts_stop","longPressActionType":"alerts_dismiss","longPressMs":300}}}""");
                await SendJson("""{"event":"keyDown","action":"com.hudnopy.deck.action","context":"bad1","payload":{"settings":{"actionType":"invalid_op","actionId":"x"}}}""");
                await SendJson("""{"event":"keyDown","action":"com.hudnopy.deck.action","context":"ok1","payload":{"settings":{"actionType":"tts_stop"}}}""");
                // Short press on lp1 (keyDown -> immediate keyUp)
                await SendJson("""{"event":"keyDown","action":"com.hudnopy.deck.action","context":"lp1"}""");
                await SendJson("""{"event":"keyUp","action":"com.hudnopy.deck.action","context":"lp1"}""");
                // Dial press on master_volume toggles AudioMasterMuted
                await SendJson("""{"event":"dialDown","action":"com.hudnopy.deck.dial","context":"d2"}""");
                // Dial short press on d_lp (dialDown -> immediate dialUp) toggles voice mute, then long press triggers tts_stop
                await SendJson("""{"event":"dialDown","action":"com.hudnopy.deck.dial","context":"d_lp"}""");
                await SendJson("""{"event":"dialUp","action":"com.hudnopy.deck.dial","context":"d_lp"}""");
                await SendJson("""{"event":"dialDown","action":"com.hudnopy.deck.dial","context":"d_lp"}""");
                // Long press on lp1 (hold > 300ms then release)
                await SendJson("""{"event":"keyDown","action":"com.hudnopy.deck.action","context":"lp1"}""");
                await SendJson("""{"event":"sendToPlugin","action":"com.hudnopy.deck.action","context":"p1","payload":{"cmd":"getCatalog"}}""");

                byte[] buf = new byte[64 * 1024];
                while (ws.State == WebSocketState.Open && !bridgeCts.IsCancellationRequested)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult r;
                    do
                    {
                        r = await ws.ReceiveAsync(buf, bridgeCts.Token);
                        if (r.MessageType == WebSocketMessageType.Close) return;
                        ms.Write(buf, 0, r.Count);
                    } while (!r.EndOfMessage);

                    using var doc = JsonDocument.Parse(ms.ToArray());
                    string ev = doc.RootElement.GetProperty("event").GetString() ?? "";
                    if (ev == "setImage" &&
                        doc.RootElement.TryGetProperty("payload", out var imgPayload) &&
                        imgPayload.TryGetProperty("image", out var imgStr))
                    {
                        setImageCount++;
                        string uriVal = imgStr.GetString() ?? "";
                        if (uriVal.StartsWith("data:image/png;base64,", StringComparison.Ordinal))
                            sawPngDataUri = true;
                        else if (uriVal.StartsWith("data:image/svg+xml;charset=utf-8,", StringComparison.Ordinal))
                        {
                            string decoded = Uri.UnescapeDataString(uriVal["data:image/svg+xml;charset=utf-8,".Length..]);
                            if (decoded.Contains("STOP TTS", StringComparison.Ordinal))
                                sawAutoLabelSvg = true;
                            if (decoded.Contains("MY BOOST", StringComparison.Ordinal))
                                sawCustomLabelSvg = true;
                        }
                    }
                    bool triggerWake = false;
                    int imagesBeforeWake = 0;
                    lock (seenEvents)
                    {
                        seenEvents.Add(ev);
                        if (ev == "showOk")
                            showOkCount++;
                        if (!sentWake &&
                            seenEvents.Contains("registerPlugin") &&
                            seenEvents.Contains("setImage") &&
                            sawPngDataUri &&
                            sawAutoLabelSvg &&
                            sawCustomLabelSvg &&
                            seenEvents.Contains("setFeedback") &&
                            seenEvents.Contains("showAlert") &&
                            showOkCount >= 6 &&
                            seenEvents.Contains("sendToPropertyInspector"))
                        {
                            sentWake = true;
                            triggerWake = true;
                            imagesBeforeWake = setImageCount;
                        }
                    }
                    if (triggerWake)
                    {
                        await SendJson("""{"event":"systemDidWakeUp"}""");
                        // Wait for at least one forced repaint frame after systemDidWakeUp
                        long wakeDeadline = Environment.TickCount64 + 2000;
                        while (setImageCount <= imagesBeforeWake && Environment.TickCount64 < wakeDeadline && ws.State == WebSocketState.Open)
                        {
                            using var wms = new MemoryStream();
                            WebSocketReceiveResult wr;
                            do
                            {
                                wr = await ws.ReceiveAsync(buf, bridgeCts.Token);
                                if (wr.MessageType == WebSocketMessageType.Close) return;
                                wms.Write(buf, 0, wr.Count);
                            } while (!wr.EndOfMessage);
                            using var wDoc = JsonDocument.Parse(wms.ToArray());
                            if ((wDoc.RootElement.GetProperty("event").GetString() ?? "") == "setImage")
                                setImageCount++;
                        }
                        Assert(setImageCount > imagesBeforeWake, "systemDidWakeUp must trigger a forced setImage repaint.");
                        break;
                    }
                }
            }, bridgeCts.Token);

            var staticCfg = new BridgeCfg(webServer.CurrentPort, serverFp, discPath);
            using var engine = new BridgeEngine(new OpenDeckBridge::HUDnopy.OpenDeckBridge.OpenDeckLaunchArgs(mockPort, "u1", "registerPlugin", "{}"), staticCfg);
            var engineTask = engine.RunAsync(bridgeCts.Token);
            await mockServerTask;
            bridgeCts.Cancel();
            try { await engineTask; } catch (OperationCanceledException) { }
            listener.Stop();

            lock (seenEvents)
            {
                Assert(seenEvents.Contains("registerPlugin") &&
                       seenEvents.Contains("setImage") &&
                       sentWake &&
                       sawPngDataUri &&
                       sawAutoLabelSvg &&
                       sawCustomLabelSvg &&
                       seenEvents.Contains("setFeedback") &&
                       seenEvents.Contains("showAlert") &&
                       showOkCount >= 6 &&
                       seenEvents.Contains("sendToPropertyInspector"),
                    $"Mock OpenDeck host missing expected events (showOkCount={showOkCount}, wake={sentWake}, sawPng={sawPngDataUri}, autoLabel={sawAutoLabelSvg}, customLabel={sawCustomLabelSvg}). Seen: [{string.Join(", ", seenEvents)}]");
            }
            Assert(cfg.Current.AudioMasterMuted && cfg.Current.AudioVoiceMuted,
                "Pressing master_volume and voice_volume dials in OpenDeck bridge must toggle both mute flags via /api/hardware/action.");

            // Wait briefly for the cancelled mock bridge's server-side /ws/hardware loop to clean up
            long cleanupDeadline = Environment.TickCount64 + 2000;
            while (webServer.ConnectedHardwareClientCount > 0 && Environment.TickCount64 < cleanupDeadline)
                await Task.Delay(25);

            // Verify disabling EnableHardwareApi closes active /ws/hardware sockets
            using (var wsClient = new ClientWebSocket())
            {
                wsClient.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                    BridgeLoader.ValidatePinnedCertificate(cert as X509Certificate2, serverFp, errors);
                using var wsOpenCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await wsClient.ConnectAsync(new Uri($"wss://127.0.0.1:{webServer.CurrentPort}/ws/hardware"), wsOpenCts.Token);
                Assert(webServer.ConnectedHardwareClientCount == 1,
                    $"Expected 1 connected /ws/hardware client while open, got {webServer.ConnectedHardwareClientCount}.");
                lock (ConfigService.StateSyncRoot)
                    cfg.Current.EnableHardwareApi = false;
                webServer.CloseHardwareSockets();
                Assert(webServer.ConnectedHardwareClientCount == 0,
                    "CloseHardwareSockets must immediately drop ConnectedHardwareClientCount to 0.");
                byte[] rx = new byte[4096];
                WebSocketReceiveResult closeRes;
                do
                {
                    closeRes = await wsClient.ReceiveAsync(rx, wsOpenCts.Token);
                }
                while (closeRes.MessageType != WebSocketMessageType.Close && !wsOpenCts.IsCancellationRequested);
                Assert(closeRes.MessageType == WebSocketMessageType.Close,
                    "Disabling Hardware API must close active /ws/hardware clients.");
            }

            await webServer.StopAsync();
            Assert(webServer.CurrentPort == 0, "StopAsync must reset CurrentPort to 0.");

            // Verify SyncHardwareDiscoveryFile while stopped preserves existing certSha256 and uses configured WebServerPort
            lock (ConfigService.StateSyncRoot)
                cfg.Current.WebServerPort = 5432;
            webServer.SyncHardwareDiscoveryFile();
            using (var stoppedDisc = JsonDocument.Parse(await File.ReadAllTextAsync(discPath)))
            {
                Assert(stoppedDisc.RootElement.GetProperty("port").GetInt32() == 5432 &&
                       !string.IsNullOrWhiteSpace(stoppedDisc.RootElement.GetProperty("certSha256").GetString()),
                    "SyncHardwareDiscoveryFile while stopped must use WebServerPort and preserve existing certSha256.");
            }

            // 6. Headless CLI options for OpenDeck / StreamDock / Custom plugin install & export
            var hInstall = HeadlessOptions.Parse(["--install-opendeck-plugin"]);
            Assert(hInstall.ErrorMessage is null && hInstall.InstallOpenDeckPlugin,
                "HeadlessOptions.Parse must accept --install-opendeck-plugin.");
            var hSdInstall = HeadlessOptions.Parse(["--install-streamdock-plugin"]);
            Assert(hSdInstall.ErrorMessage is null && hSdInstall.InstallStreamDockPlugin,
                "HeadlessOptions.Parse must accept --install-streamdock-plugin.");
            var hCustomInstall = HeadlessOptions.Parse(["--install-deck-plugin", "/tmp/my-plugins"]);
            Assert(hCustomInstall.ErrorMessage is null && hCustomInstall.InstallDeckPluginDir == "/tmp/my-plugins",
                "HeadlessOptions.Parse must accept --install-deck-plugin <dir>.");
            Assert(HeadlessOptions.Parse(["--install-deck-plugin"]).ErrorMessage is not null,
                "HeadlessOptions.Parse must reject --install-deck-plugin without path.");
            var hExport = HeadlessOptions.Parse(["--export-opendeck-plugin", "/tmp/deck.zip"]);
            Assert(hExport.ErrorMessage is null && hExport.ExportOpenDeckZipPath == "/tmp/deck.zip",
                "HeadlessOptions.Parse must accept --export-opendeck-plugin <zip>.");
            Assert(HeadlessOptions.Parse(["--export-opendeck-plugin"]).ErrorMessage is not null,
                "HeadlessOptions.Parse must reject --export-opendeck-plugin without path.");

            // 7. UDP HardwareTelemetryBridgeService LiveContextProvider enrichment (loopback ephemeral port)
            using (var udpRx = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                int udpPort = ((IPEndPoint)udpRx.Client.LocalEndPoint!).Port;
                lock (ConfigService.StateSyncRoot)
                {
                    cfg.Current.HardwareUdpHost = "127.0.0.1";
                    cfg.Current.HardwareUdpPort = udpPort;
                }
                using var udpBridge = new HardwareTelemetryBridgeService(cfg, webScope.Stack.Watcher)
                {
                    LiveContextProvider = _ => new HardwareLiveContext(RadioPlaying: true, RadioVolume: 55, CovasState: "ready", NightMode: true)
                };
                Assert(udpBridge.SendTestPacket(), "HardwareTelemetryBridgeService.SendTestPacket must succeed on loopback.");
                using var rxCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var rx = await udpRx.ReceiveAsync(rxCts.Token);
                string udpJson = Encoding.UTF8.GetString(rx.Buffer);
                Assert(rx.Buffer.Length < 1200 &&
                       udpJson.Contains("\"radioPlaying\":true", StringComparison.Ordinal) &&
                       udpJson.Contains("\"radioVolume\":55", StringComparison.Ordinal) &&
                       udpJson.Contains("\"covasState\":\"ready\"", StringComparison.Ordinal) &&
                       udpJson.Contains("\"nightMode\":true", StringComparison.Ordinal),
                    $"UDP LiveContextProvider payload missing expected fields or too large ({rx.Buffer.Length} B): {udpJson}");
            }

            // 8. v1.4.0 Audit Fix Pass — Bloque C regression checks (#15, #27, #28, #29, #36, #37, #38)
            var edgeSvgData = new HardwareSvgData(
                FuelPct: 50,
                HullPct: 100,
                ShieldsUp: true,
                PipsSys: 2,
                PipsEng: 2,
                PipsWep: 2,
                LandingGear: false,
                Hardpoints: false,
                CargoScoop: false,
                Lights: false,
                NightVision: false,
                FlightAssistOff: false,
                SilentRunning: false,
                Supercruise: false,
                Overheating: false,
                InDanger: false,
                BeingInterdicted: false,
                Docked: false,
                Landed: false,
                LandingPad: 0,
                TargetName: "",
                TargetWanted: false,
                ExoSpecies: "",
                ExoSamples: 0,
                ExoCanSample: false,
                LedColorHex: "#FF7100",
                LedReason: "OK",
                ShipContext: "FLIGHT",
                ScoActive: false,
                RadioPlaying: false,
                RadioVolume: 50,
                SarPodsCount: 0,
                ActiveAlertsCount: 0,
                HighestAlertSeverity: "",
                RouteNextSystem: "",
                RouteRemaining: 0,
                CargoUsed: int.MaxValue,
                CargoCapacity: 1,
                GravityG: double.NaN,
                CanopyBreached: false,
                CanopyOxygenSec: 0,
                CovasState: "ready",
                RebuyRisk: "safe",
                RebuyCount: 5,
                NightMode: false);

            var cargoSpec = HardwareTelemetrySvgRenderer.ResolveTileSpec("cargo.png", edgeSvgData);
            Assert(cargoSpec.Label == "CARGO" && cargoSpec.Sub == "100% FULL" && cargoSpec.BarPercent == 100,
                $"#36/#37: Cargo overflow with .png suffix must clamp to 100% FULL (got label='{cargoSpec.Label}', sub='{cargoSpec.Sub}', bar={cargoSpec.BarPercent}).");

            var gravSpec = HardwareTelemetrySvgRenderer.ResolveTileSpec("gravity", edgeSvgData);
            Assert(gravSpec.Value == "---" && gravSpec.Sub == "SPACE" && gravSpec.AccentHex == "#64748B",
                $"#36: Non-finite gravity must normalize to SPACE/--- (got val='{gravSpec.Value}', sub='{gravSpec.Sub}', accent='{gravSpec.AccentHex}').");

            byte[] nfdCyrPng = HardwareTelemetryPngRenderer.BuildPngIcon("led", edgeSvgData, "e\u0301ЁЖИК");
            Assert(nfdCyrPng.Length > 100 && nfdCyrPng[0] == 0x89 && nfdCyrPng[1] == 0x50,
                "#37: HardwareTelemetryPngRenderer must emit a valid PNG for NFD Latin + Cyrillic labels.");

            byte[] nfcYoPng = HardwareTelemetryPngRenderer.BuildPngIcon("led", edgeSvgData, "ЁЙ");
            byte[] nfdYoPng = HardwareTelemetryPngRenderer.BuildPngIcon("led", edgeSvgData, "Е\u0308И\u0306");
            Assert(nfcYoPng.SequenceEqual(nfdYoPng),
                "Pass-2: HardwareTelemetryPngRenderer must compose NFD Cyrillic 'Е\\u0308И\\u0306' identically to NFC 'ЁЙ'.");

            var emojiSnap = HardwareTelemetrySnapshotBuilder.Build(
                new ShipState { CurrentSystem = "Sol" },
                "#FF7100",
                new HardwareLiveContext(RouteNextSystem: new string('A', 39) + "\U0001F6F8"));
            Assert(emojiSnap.RouteNextSystem.Length == 39 && !emojiSnap.RouteNextSystem.Any(char.IsSurrogate),
                $"#38: TruncateShort must never emit an unpaired UTF-16 surrogate (got len={emojiSnap.RouteNextSystem.Length}).");

            string wsSnapSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "WebServer", "WebServerService.Snapshot.cs");
            string wsSecSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "WebServer", "WebServerService.Security.cs");
            string wsCoreSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "WebServer", "WebServerService.cs");
            string headlessProgSrc = ReadRepoTextCached("HUDnopy.Headless", "Program.cs");
            string packagerSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "OpenDeck", "OpenDeckPluginPackager.cs");
            string bridgeLoaderSrc = ReadRepoTextCached("HUDnopy.OpenDeckBridge", "BridgeConfigLoader.cs");
            string bridgeEngineSrc = ReadRepoTextCached("HUDnopy.OpenDeckBridge", "OpenDeckBridgeEngine.cs");
            Assert(wsSnapSrc.Contains("Volatile.Write(ref _lastHardwareBroadcastBytes, null);", StringComparison.Ordinal) &&
                   wsSecSrc.Contains("Volatile.Write(ref _lastHardwareBroadcastBytes, null);", StringComparison.Ordinal) &&
                   wsCoreSrc.Contains("_alertSpeech.SpeakingStateChanged += OnAlertSpeakingStateChanged;", StringComparison.Ordinal) &&
                   wsCoreSrc.Contains("_alertSpeech.SpeakingStateChanged -= OnAlertSpeakingStateChanged;", StringComparison.Ordinal) &&
                   headlessProgSrc.Contains("Path.TrimEndingDirectorySeparator(resolvedDir)", StringComparison.Ordinal) &&
                   !packagerSrc.Contains("private static bool HasReparsePointInPath", StringComparison.Ordinal) &&
                   bridgeLoaderSrc.Contains("current = Path.GetFullPath(path);", StringComparison.Ordinal) &&
                   bridgeEngineSrc.Contains("char.IsHighSurrogate(trimmed[cut - 1])", StringComparison.Ordinal),
                "Bloque C (#15, #27, #28, #29, #38): source-contract guards must remain present.");
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
