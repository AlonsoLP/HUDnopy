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
            // 1. HardwareTelemetrySvgRenderer: 20 icon keys, offline tile, data URI escaping
            Assert(HardwareTelemetrySvgRenderer.SupportedIconKeys.Count == 20,
                $"Expected 20 supported SVG icon keys, got {HardwareTelemetrySvgRenderer.SupportedIconKeys.Count}.");

            var testState = new ShipState
            {
                CurrentSystem = "Shinrarta Dezhra",
                RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.ShieldsUp | EliteStatusFlags.Supercruise | EliteStatusFlags.CargoScoopDeployed | EliteStatusFlags.NightVision),
                RawFlags2 = (uint)EliteStatusFlags2.SupercruiseOverdriveActive,
                HasShieldTelemetry = true,
                HasHullTelemetry = true,
                HullHealth = 87.5,
                FuelMain = 16.0,
                FuelMax = 32.0,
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
                HighestAlertSeverity: "critical");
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

            var snap = HardwareTelemetrySnapshotBuilder.Build(testState, cfg.Current, liveCtx);
            Assert(snap.ScoActive && snap.RadioPlaying && snap.RadioVolume == 65 && snap.SarPodsCount == 4 &&
                   snap.ActiveAlertsCount == 2 && snap.HighestAlertSeverity == "critical" && snap.ShipContext == "supercruise",
                "HardwareTelemetrySnapshot must include extended live context fields.");

            byte[] udpBytes = JsonSerializer.SerializeToUtf8Bytes(snap, CoreJsonContext.Default.HardwareTelemetrySnapshot);
            Assert(udpBytes.Length < 1200, $"HardwareTelemetrySnapshot UDP payload should stay under 1200 bytes (got {udpBytes.Length}).");

            foreach (string key in HardwareTelemetrySvgRenderer.SupportedIconKeys)
            {
                string svg = HardwareTelemetrySnapshotBuilder.BuildSvgIcon(key, snap);
                Assert(svg.Contains("<svg", StringComparison.Ordinal) && svg.Contains("</svg>", StringComparison.Ordinal),
                    $"BuildSvgIcon('{key}') must return valid SVG markup.");
                string uri = HardwareTelemetrySvgRenderer.ToSvgDataUri(svg);
                Assert(uri.StartsWith("data:image/svg+xml;charset=utf-8,", StringComparison.Ordinal) &&
                       !uri.Contains('#') && !uri.Contains('"') && !uri.Contains('<') && !uri.Contains('>'),
                    $"ToSvgDataUri('{key}') must use utf-8 charset and escape special characters.");
            }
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
                   piJs.Contains("sendToPlugin", StringComparison.Ordinal) &&
                   piJs.Contains("defaultIconForAction", StringComparison.Ordinal) &&
                   !piJs.Contains("fetch(", StringComparison.OrdinalIgnoreCase),
                "Property Inspector must use sendToPlugin (no direct fetch/inline handlers) and preserve action defaults.");

            string bridgeCfgText = await File.ReadAllTextAsync(Path.Combine(installDir, "bridge-config.json"));
            Assert(bridgeCfgText.Contains(Path.GetFileName(OpenDeckPluginPackager.ResolveDiscoveryFilePath(cfg.ConfigFilePath)), StringComparison.Ordinal),
                "bridge-config.json must include isolated runtimeDiscoveryPath.");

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

            // Verify BridgeConfigLoader.ResolveEndpoint prefers runtime discovery file
            string fakeDiscPath = Path.Combine(tempDir, "rot-discovery.json");
            await File.WriteAllTextAsync(fakeDiscPath, $$"""{"port":6123,"certSha256":"{{new string('C', 64)}}","hardwareApiEnabled":true,"hardwareActionsEnabled":true,"updatedUtc":"2026-01-01T00:00:00Z"}""");
            var resolvedEp = BridgeLoader.ResolveEndpoint(new BridgeCfg(5050, new string('A', 64), fakeDiscPath));
            Assert(resolvedEp.Port == 6123 && resolvedEp.CertSha256 == new string('C', 64),
                "ResolveEndpoint must override static port/thumbprint from runtime discovery file.");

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

            var catResp = await http.GetAsync($"{baseUrl}/api/hardware/catalog");
            Assert(catResp.StatusCode == HttpStatusCode.OK, $"Catalog expected 200, got {catResp.StatusCode}.");
            string catBody = await catResp.Content.ReadAsStringAsync();
            using (var catDoc = JsonDocument.Parse(catBody))
            {
                Assert(!catDoc.RootElement.GetProperty("actionsEnabled").GetBoolean() &&
                       catDoc.RootElement.GetProperty("iconKeys").GetArrayLength() == 20,
                    "Catalog must reflect actionsEnabled=false and 20 icon keys.");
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
            }
            lock (ConfigService.StateSyncRoot)
                cfg.Current.StreamerPrivacyEnabled = false;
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
            using var bridgeCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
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
                await SendJson("""{"event":"willAppear","action":"com.hudnopy.deck.dial","context":"d1","payload":{"settings":{"dialMode":"radio_volume","dialStep":5}}}""");
                await SendJson("""{"event":"willAppear","action":"com.hudnopy.deck.action","context":"bad1","payload":{"settings":{"actionType":"invalid_op","actionId":"x"}}}""");
                await SendJson("""{"event":"keyDown","action":"com.hudnopy.deck.action","context":"bad1","payload":{"settings":{"actionType":"invalid_op","actionId":"x"}}}""");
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
                    lock (seenEvents)
                    {
                        seenEvents.Add(ev);
                        if (seenEvents.Contains("registerPlugin") &&
                            seenEvents.Contains("setImage") &&
                            seenEvents.Contains("setFeedback") &&
                            seenEvents.Contains("showAlert") &&
                            seenEvents.Contains("sendToPropertyInspector"))
                        {
                            break;
                        }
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
                       seenEvents.Contains("setFeedback") &&
                       seenEvents.Contains("showAlert") &&
                       seenEvents.Contains("sendToPropertyInspector"),
                    $"Mock OpenDeck host missing expected events. Seen: [{string.Join(", ", seenEvents)}]");
            }

            // Verify disabling EnableHardwareApi closes active /ws/hardware sockets
            using (var wsClient = new ClientWebSocket())
            {
                wsClient.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                    BridgeLoader.ValidatePinnedCertificate(cert as X509Certificate2, serverFp, errors);
                using var wsOpenCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await wsClient.ConnectAsync(new Uri($"wss://127.0.0.1:{webServer.CurrentPort}/ws/hardware"), wsOpenCts.Token);
                lock (ConfigService.StateSyncRoot)
                    cfg.Current.EnableHardwareApi = false;
                webServer.CloseHardwareSockets();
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

            // 6. Headless CLI options for OpenDeck plugin install & export
            var hInstall = HeadlessOptions.Parse(["--install-opendeck-plugin"]);
            Assert(hInstall.ErrorMessage is null && hInstall.InstallOpenDeckPlugin,
                "HeadlessOptions.Parse must accept --install-opendeck-plugin.");
            var hExport = HeadlessOptions.Parse(["--export-opendeck-plugin", "/tmp/deck.zip"]);
            Assert(hExport.ErrorMessage is null && hExport.ExportOpenDeckZipPath == "/tmp/deck.zip",
                "HeadlessOptions.Parse must accept --export-opendeck-plugin <zip>.");
            Assert(HeadlessOptions.Parse(["--export-opendeck-plugin"]).ErrorMessage is not null,
                "HeadlessOptions.Parse must reject --export-opendeck-plugin without path.");
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
