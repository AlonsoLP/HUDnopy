// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Suites/V121FlightSafetyAndMakersTests.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Regression suite #86 covering Prometheus /metrics (opt-in,
//              loopback, CSRF, privacy masking), SCO burn/reserve/heat monitor,
//              SRV auto-dismiss/fuel/cargo copilot, accidental Silent Running,
//              interactive .binds Controls Trainer, and universal safe CSV export.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using HUDnopy.Models;
using HUDnopy.Services;
using HUDnopy.Services.AiCopilot;

namespace HUDnopy.Tests;

internal static partial class Program
{
    private static async Task TestV121FlightSafetyAndMakersAsync()
    {
        // 1. Prometheus opt-in default must be strictly false
        var defaultCfg = new AppConfig();
        Assert(!defaultCfg.EnablePrometheusMetrics,
            "EnablePrometheusMetrics must default to false (strict opt-in).");

        // 2. SCO Monitor unit tests (real T/s burn rate + jump reserve warning)
        var copilot = new FlightSafetyCopilotService();
        var t0 = DateTimeOffset.UtcNow;
        var scoState = new ShipState
        {
            IsGameDetected = true,
            HasStatusTelemetry = true,
            RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.Supercruise),
            RawFlags2 = (uint)EliteStatusFlags2.SupercruiseOverdriveActive,
            HasFuelTelemetry = true,
            HasFuelCapacity = true,
            FuelMain = 12.0,
            FuelMax = 32.0,
            FsdMaxFuelPerJumpTons = 5.0
        };
        var (sco0, _) = copilot.Evaluate(scoState, t0);
        Assert(sco0.Active && sco0.BurnRateTonsPerSec == 0 && !sco0.ReserveWarningActive,
            "First SCO sample must activate monitor without fabricating a burn rate.");

        scoState.FuelMain = 10.0; // dropped 2.0 T over 2 s -> 1.0 T/s, 5.0 T above jump reserve -> 5 s runway <= 15 s
        var (sco1, _) = copilot.Evaluate(scoState, t0.AddSeconds(2));
        Assert(sco1.BurnRateTonsPerSec == 1.0 &&
               sco1.SecondsToJumpReserve == 5.0 &&
               sco1.SecondsToEmpty == 10.0 &&
               sco1.ReserveWarningActive,
            $"SCO monitor expected 1.0 T/s burn and 5 s to reserve warning, got rate={sco1.BurnRateTonsPerSec}, toReserve={sco1.SecondsToJumpReserve}, warn={sco1.ReserveWarningActive}.");

        // Refuel/scoop must reset rolling burn window
        scoState.FuelMain = 20.0;
        var (scoRefuel, _) = copilot.Evaluate(scoState, t0.AddSeconds(3));
        Assert(scoRefuel.BurnRateTonsPerSec == 0 && !scoRefuel.ReserveWarningActive,
            "Fuel increase during SCO must reset burn-rate window.");

        // 3. SRV Copilot unit tests (distance, auto-dismiss warnings, fuel, cargo reminder, orbit suppression)
        const double radius = 1_000_000.0;
        // 1750 m north on a 1,000,000 m radius sphere: dLat = 1750 / 1_000_000 rad = 0.1002676 deg
        double dLat1750 = (1750.0 / radius) * (180.0 / Math.PI);
        double dLat1950 = (1950.0 / radius) * (180.0 / Math.PI);
        double dLat30 = (30.0 / radius) * (180.0 / Math.PI);
        var srvState = new ShipState
        {
            IsGameDetected = true,
            HasStatusTelemetry = true,
            RawFlags = (uint)(EliteStatusFlags.InSRV | EliteStatusFlags.HasLatLong),
            PlanetRadius = radius,
            BodyName = "Test Moon 1 A",
            LandedShipBodyName = "Test Moon 1 A",
            LandedShipLatitude = 0.0,
            LandedShipLongitude = 0.0,
            Latitude = dLat1750,
            Longitude = 0.0,
            HasFuelTelemetry = true,
            HasFuelCapacity = true,
            FuelMain = 0.09, // 20% of 0.45 T Scarab
            FuelMax = 0.45,
            CargoUsed = 2
        };
        var (_, srvWarn) = copilot.Evaluate(srvState, t0.AddSeconds(4));
        Assert(srvWarn.Active && srvWarn.NearAutoDismissWarning && !srvWarn.ImminentAutoDismissCritical &&
               srvWarn.LowFuelWarning && srvWarn.SrvFuelPercent == 20.0 && !srvWarn.CargoTransferReminder,
            $"SRV 1750 m snapshot mismatch: dist={srvWarn.DistanceToShipMeters}, fuel={srvWarn.SrvFuelPercent}%, warn={srvWarn.NearAutoDismissWarning}, crit={srvWarn.ImminentAutoDismissCritical}.");

        srvState.Latitude = dLat1950;
        var (_, srvCrit) = copilot.Evaluate(srvState, t0.AddSeconds(5));
        Assert(srvCrit.ImminentAutoDismissCritical,
            $"SRV 1950 m must raise ImminentAutoDismissCritical (dist={srvCrit.DistanceToShipMeters}).");

        srvState.Latitude = dLat30;
        var (_, srvNear) = copilot.Evaluate(srvState, t0.AddSeconds(6));
        Assert(srvNear.CargoTransferReminder && !srvNear.NearAutoDismissWarning && !srvNear.ImminentAutoDismissCritical,
            $"SRV 30 m with 2 T cargo must raise CargoTransferReminder (dist={srvNear.DistanceToShipMeters}).");

        srvState.ShipDismissedInOrbit = true;
        var (_, srvOrbit) = copilot.Evaluate(srvState, t0.AddSeconds(7));
        Assert(srvOrbit.ShipDismissedInOrbit && !srvOrbit.DistanceToShipMeters.HasValue && !srvOrbit.CargoTransferReminder,
            "Dismissed ship in orbit must clear SRV distance and cargo transfer reminder.");

        // 4. AlertService integration: Accidental Silent Running, SCO HeatWarning, SRV Copilot alerts
        using var scope = new TempTestDir("v121_safety");
        var cfg = CreateIsolatedConfig(scope.Path, "v121-cfg.json");
        await using var webScope = await TestWebServerScope.StartAsync(cfg);

        var privacy = new StreamerPrivacyService(cfg);
        webScope.Server.StreamerPrivacy = privacy;

        var raisedAlerts = new List<AlertNotification>();
        webScope.Stack.Alerts.AlertRaised += n => raisedAlerts.Add(n);
        webScope.Stack.Alerts.AlertsChanged += () => { };

        // 4a. Accidental Silent Running (no combat, no hardpoints, no supercruise, no station) -> Critical
        webScope.Stack.Watcher.ApplyCapiEnrichment(s =>
        {
            s.IsGameDetected = true;
            s.HasStatusTelemetry = true;
            s.RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.SilentRunning);
            s.RawFlags2 = 0;
            s.StationName = "";
            s.Credits = 123_456_789;
            s.CommanderName = "CMDR PRIVACY";
            s.CurrentSystem = "Sol Secret";
            s.StarPos = [1.0, 2.0, 3.0];
        });
        var srAcc = webScope.Stack.Alerts.Alerts.FirstOrDefault(a => a.AlertId == "silent-running");
        Assert(srAcc is not null && srAcc.Severity == AlertSeverity.Critical,
            $"Accidental Silent Running outside combat/station must be Critical (got {srAcc?.Severity}).");

        // 4b. Intentional Silent Running (at station / hardpoints deployed) -> ActiveAlerts updates to Warning
        webScope.Stack.Watcher.ApplyCapiEnrichment(s =>
        {
            s.RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.SilentRunning | EliteStatusFlags.HardpointsDeployed);
        });
        var srIntent = webScope.Stack.Alerts.ActiveAlerts.FirstOrDefault(a => a.AlertId == "silent-running");
        Assert(srIntent is not null && srIntent.Severity == AlertSeverity.Warning,
            $"Silent Running with hardpoints deployed must downgrade ActiveAlerts banner to Warning (got {srIntent?.Severity}).");

        // 4c. Rapid SCO HeatWarning via Journal
        webScope.Stack.Watcher.ApplyCapiEnrichment(s =>
        {
            s.RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.Supercruise);
            s.RawFlags2 = (uint)EliteStatusFlags2.SupercruiseOverdriveActive;
        });
        using (var heatDoc = JsonDocument.Parse("""{"event":"HeatWarning"}"""))
        {
            webScope.Stack.Hub.Publish(new GameJournalEvent(
                "HeatWarning",
                DateTimeOffset.Now,
                heatDoc.RootElement.Clone(),
                IsHistorical: false,
                IsReplay: false));
        }
        Assert(webScope.Stack.Alerts.Alerts.Any(a => a.AlertId == "sco-warning" && a.Severity == AlertSeverity.Critical),
            "HeatWarning while SCO is active must immediately emit a Critical sco-warning alert.");

        // 4d. SRV Copilot alert progression via watcher + Touchdown anchor
        webScope.Stack.Watcher.ApplyCapiEnrichment(s =>
        {
            s.RawFlags = (uint)(EliteStatusFlags.InSRV | EliteStatusFlags.HasLatLong);
            s.RawFlags2 = 0;
            s.PlanetRadius = radius;
            s.BodyName = "Test Moon 1 A";
            s.LandedShipBodyName = "Test Moon 1 A";
            s.LandedShipLatitude = 0.0;
            s.LandedShipLongitude = 0.0;
            s.Latitude = dLat1750;
            s.Longitude = 0.0;
            s.HasFuelTelemetry = true;
            s.HasFuelCapacity = true;
            s.FuelMain = 0.1;
            s.FuelMax = 0.45;
            s.CargoUsed = 1;
        });
        Assert(webScope.Stack.Alerts.Alerts.Any(a => a.AlertId == "srv-copilot" && a.Severity == AlertSeverity.Warning),
            "SRV at 1750 m / low fuel must emit Warning srv-copilot alert.");

        webScope.Stack.Watcher.ApplyCapiEnrichment(s => s.Latitude = dLat1950);
        Assert(webScope.Stack.Alerts.Alerts.Any(a => a.AlertId == "srv-copilot" && a.Severity == AlertSeverity.Critical),
            "SRV at 1950 m must emit Critical srv-copilot alert.");

        // 5. Prometheus /metrics endpoint security, format, and privacy masking
        string metricsUrl = $"{webScope.BaseUrl}/metrics";
        using (var disRes = await webScope.Http.GetAsync(metricsUrl))
        {
            Assert(disRes.StatusCode == HttpStatusCode.NotFound,
                $"Disabled /metrics must return 404, got {disRes.StatusCode}.");
        }

        cfg.Current.EnablePrometheusMetrics = true;
        cfg.Save();

        using (var corsReq = new HttpRequestMessage(HttpMethod.Get, metricsUrl))
        {
            corsReq.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
            using var corsRes = await webScope.Http.SendAsync(corsReq);
            Assert(corsRes.StatusCode == HttpStatusCode.Forbidden,
                $"Cross-origin GET /metrics must return 403, got {corsRes.StatusCode}.");
        }
        using (var fsReq = new HttpRequestMessage(HttpMethod.Get, metricsUrl))
        {
            fsReq.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");
            using var fsRes = await webScope.Http.SendAsync(fsReq);
            Assert(fsRes.StatusCode == HttpStatusCode.Forbidden,
                $"GET /metrics with Sec-Fetch-Site: cross-site must return 403, got {fsRes.StatusCode}.");
        }
        using (var okRes = await webScope.Http.GetAsync(metricsUrl))
        {
            string body = await okRes.Content.ReadAsStringAsync();
            Assert(okRes.StatusCode == HttpStatusCode.OK &&
                   string.Equals(okRes.Content.Headers.ContentType?.MediaType, "text/plain", StringComparison.OrdinalIgnoreCase) &&
                   body.Contains("hudnopy_ship_credits 123456789", StringComparison.Ordinal) &&
                   body.Contains("hudnopy_active_alerts_by_severity{severity=\"critical\"}", StringComparison.Ordinal) &&
                   !body.Contains("CMDR PRIVACY", StringComparison.OrdinalIgnoreCase) &&
                   !body.Contains("Sol Secret", StringComparison.OrdinalIgnoreCase),
                $"GET /metrics payload invalid: ({okRes.StatusCode}) {body}");
        }

        // Enable Streamer Privacy HideCredits -> credits gauge MUST become 0; in SRV mode ship fuel MUST be -1
        privacy.SetPrivacy(true, "global", true, true, true, true, true);
        using (var privRes = await webScope.Http.GetAsync(metricsUrl))
        {
            string body = await privRes.Content.ReadAsStringAsync();
            Assert(privRes.StatusCode == HttpStatusCode.OK &&
                   body.Contains("hudnopy_ship_credits 0", StringComparison.Ordinal) &&
                   body.Contains("hudnopy_ship_fuel_main_tons -1", StringComparison.Ordinal) &&
                   !body.Contains("123456789", StringComparison.Ordinal),
                $"GET /metrics leaked credits or misreported SRV fuel as ship fuel: {body}");
        }
        using (var headReq = new HttpRequestMessage(HttpMethod.Head, metricsUrl))
        using (var headRes = await webScope.Http.SendAsync(headReq))
        {
            Assert(headRes.StatusCode == HttpStatusCode.OK,
                $"Loopback HEAD /metrics must return 200 OK, got {headRes.StatusCode}.");
        }

        // 6. ControlsTrainerService classification, HOTAS + secondary formatting, and /api/controls/trainer
        var sampleBinds = new List<GameBinding>
        {
            new()
            {
                ActionId = "PrimaryFire",
                DisplayName = "Primary Fire",
                Category = "Weapons",
                PrimaryDevice = "044F0402",
                PrimaryKey = "Joy_1",
                SecondaryDevice = "Keyboard",
                SecondaryKey = "Key_Space",
                SecondaryModifiers = ["Key_LeftShift"]
            },
            new()
            {
                ActionId = "BuggyToggleTurretButton",
                DisplayName = "SRV Turret",
                Category = "SRV",
                PrimaryDevice = "044F0402",
                PrimaryKey = "Joy_POV1Up"
            },
            new()
            {
                ActionId = "ExplorationFSSCameraPitch",
                DisplayName = "FSS Pitch",
                Category = "FSS",
                PrimaryDevice = "Keyboard",
                PrimaryKey = "Key_W"
            },
            new()
            {
                ActionId = "HumanoidReloadButton",
                DisplayName = "Reload",
                Category = "On Foot",
                PrimaryDevice = "Keyboard",
                PrimaryKey = "Key_R"
            },
            new()
            {
                ActionId = "TargetNextRouteSystem",
                DisplayName = "Next Route System",
                Category = "Navigation",
                PrimaryDevice = "Keyboard",
                PrimaryKey = "Key_N"
            }
        };
        var trainerAll = ControlsTrainerService.BuildFromList(sampleBinds, "Custom.4.0", false);
        Assert(trainerAll.TotalCount == 5 && trainerAll.ReturnedCount == 5,
            $"ControlsTrainer expected 5 bound actions, got {trainerAll.TotalCount}/{trainerAll.ReturnedCount}.");
        var nextRoute = trainerAll.Entries.Single(e => e.ActionId == "TargetNextRouteSystem");
        Assert(nextRoute.ContextKey == ControlsTrainerService.ContextFlight,
            $"TargetNextRouteSystem must classify as flight, got {nextRoute.ContextKey}.");
        var fire = trainerAll.Entries.Single(e => e.ActionId == "PrimaryFire");
        Assert(fire.ContextKey == ControlsTrainerService.ContextCombat &&
               fire.PrimaryBind == "Joy 1" &&
               fire.SecondaryBind == "LShift + Space" &&
               fire.HasHotasBind,
            $"PrimaryFire trainer mapping mismatch: ctx={fire.ContextKey}, pri='{fire.PrimaryBind}', sec='{fire.SecondaryBind}', hotas={fire.HasHotasBind}.");
        var srvOnly = ControlsTrainerService.BuildFromList(sampleBinds, "Custom.4.0", false, contextFilter: "srv", deviceFilter: "hotas");
        Assert(srvOnly.ReturnedCount == 1 && srvOnly.Entries[0].PrimaryBind == "POV1 ↑",
            $"SRV HOTAS filter mismatch: count={srvOnly.ReturnedCount}.");

        using (var trainerRes = await webScope.Http.GetAsync($"{webScope.BaseUrl}/api/controls/trainer?context=all&device=all"))
        {
            string body = await trainerRes.Content.ReadAsStringAsync();
            Assert(trainerRes.StatusCode == HttpStatusCode.OK && body.Contains("\"entries\"", StringComparison.Ordinal),
                $"GET /api/controls/trainer failed: ({trainerRes.StatusCode}) {body}");
        }

        // 7. UniversalCsvExportService (UTF-8 BOM, CWE-1236 formula neutralization, Streamer Privacy) + HTTP endpoint
        var exportState = new ShipState
        {
            RecentVisitedSystems = [new VisitedSystemPoint("=SUM(A1)", "G", 10.5, 20.0, -3.25)],
            ExplorationBodies =
            [
                new ExplorationBodyItem
                {
                    SystemName = "Secret Bio Sys",
                    BodyName = "Secret Bio 1",
                    PlanetClass = "Rocky body",
                    BiologicalSignalCount = 3,
                    Genuses = ["Stratum"],
                    AnalysedSpecies = ["Stratum Tectonicas"],
                    EstimatedExobiologyCredits = 19_010_800,
                    WasMapped = true
                }
            ],
            Carrier = new CarrierState { Name = "Secret FC", Callsign = "ABC-123", System = "Secret Carrier Sys", Fuel = 800, Balance = 500_000_000 },
            CarrierMarketOrders = [new CarrierMarketOrderItem { Commodity = "Tritium", OrderType = "Buy", Quantity = 1000, Price = 55_000 }],
            MiningSession = new MiningSessionState
            {
                StartedAtUtc = t0,
                AsteroidsProspected = 12,
                TonsPerHour = 120.5,
                RefinedByMineral = [new MiningRefinedItem { Mineral = "Platinum", Tons = 48 }]
            },
            CargoInventory = [new CargoItem { Name = "platinum", DisplayName = "+CMD|evil", Count = 48 }],
            CargoValueAtRiskCredits = 12_000_000
        };

        var (jOk, jFile, jCsv) = UniversalCsvExportService.TryExport("jumps", exportState, hideLocation: false, hideCarrier: false, hideCredits: false);
        Assert(jOk && jFile == "hudnopy-jumps.csv" && jCsv.StartsWith('\uFEFF') && jCsv.Contains("\"'=SUM(A1)\"", StringComparison.Ordinal),
            $"Jumps CSV failed BOM or CWE-1236 guard: {jCsv}");

        var (eOk, _, eCsv) = UniversalCsvExportService.TryExport("exobiology", exportState, hideLocation: true, hideCarrier: true, hideCredits: true);
        Assert(eOk && !eCsv.Contains("Secret Bio", StringComparison.Ordinal) && !eCsv.Contains("19010800", StringComparison.Ordinal) &&
               eCsv.Contains(StreamerPrivacyService.RedactedTag, StringComparison.Ordinal),
            $"Exobiology CSV leaked redacted data: {eCsv}");

        var (cOk, _, cCsv) = UniversalCsvExportService.TryExport("carrier", exportState, hideLocation: true, hideCarrier: true, hideCredits: true);
        Assert(cOk && !cCsv.Contains("Secret FC", StringComparison.Ordinal) &&
               !cCsv.Contains("500000000", StringComparison.Ordinal) &&
               !cCsv.Contains("MarketOrder", StringComparison.Ordinal),
            $"Carrier CSV leaked redacted data or market orders under HideCarrier: {cCsv}");

        var (mOk, _, mCsv) = UniversalCsvExportService.TryExport("mining", exportState, hideLocation: false, hideCarrier: false, hideCredits: false);
        Assert(mOk && mCsv.Contains("Platinum", StringComparison.Ordinal), $"Mining CSV missing Platinum: {mCsv}");

        var (gOk, _, gCsv) = UniversalCsvExportService.TryExport("cargo", exportState, hideLocation: false, hideCarrier: false, hideCredits: true);
        Assert(gOk && gCsv.Contains("\"'+CMD|evil\"", StringComparison.Ordinal) && !gCsv.Contains("12000000", StringComparison.Ordinal),
            $"Cargo CSV failed CWE-1236 or HideCredits guard: {gCsv}");

        using (var badExportRes = await webScope.Http.GetAsync($"{webScope.BaseUrl}/api/export/nope.csv"))
        {
            Assert(badExportRes.StatusCode == HttpStatusCode.BadRequest,
                $"Unknown CSV dataset must return 400, got {badExportRes.StatusCode}.");
        }
        using (var okExportRes = await webScope.Http.GetAsync($"{webScope.BaseUrl}/api/export/jumps.csv"))
        {
            string body = await okExportRes.Content.ReadAsStringAsync();
            Assert(okExportRes.StatusCode == HttpStatusCode.OK &&
                   string.Equals(okExportRes.Content.Headers.ContentType?.MediaType, "text/csv", StringComparison.OrdinalIgnoreCase) &&
                   body.Contains("Index,System,StarClass", StringComparison.Ordinal),
                $"GET /api/export/jumps.csv failed: ({okExportRes.StatusCode}) {body}");
        }

        // 8. Search & Rescue (SAR) cargo analysis + Megaship Thursday 07:00 UTC maintenance guard + Docked reminders
        var sarState = new ShipState
        {
            CargoInventory =
            [
                new CargoItem { Name = "occupiedcryopod", Count = 3 },
                new CargoItem { Name = "damagedescapepod", Count = 2 },
                new CargoItem { Name = "usscargoblackbox", Count = 1, Stolen = 1 },
                new CargoItem { Name = "platinum", Count = 10 }
            ]
        };
        var sarSnap = SearchAndRescueService.AnalyzeCargo(sarState);
        Assert(sarSnap.HasSarCargo && sarSnap.TotalSarTons == 6 &&
               sarSnap.OccupiedEscapePods == 3 && sarSnap.DamagedEscapePods == 2 &&
               sarSnap.BlackBoxes == 1 && sarSnap.StolenSarTons == 1,
            $"SAR analysis mismatch: total={sarSnap.TotalSarTons}, occ={sarSnap.OccupiedEscapePods}, dmg={sarSnap.DamagedEscapePods}, bb={sarSnap.BlackBoxes}, stolen={sarSnap.StolenSarTons}.");

        // Wednesday 12:00 UTC -> 19 hours until Thursday 07:00 UTC maintenance
        var wedNoon = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero); // Wednesday
        var megaWed = SearchAndRescueService.EvaluateMegashipMaintenance("MegaShip", "Rescue Ship Cornwallis", wedNoon);
        Assert(megaWed.IsMegaship && megaWed.WithinWarningWindow && Math.Abs(megaWed.HoursUntilMaintenanceUtc - 19.0) < 0.1,
            $"Expected MegaShip Wed 12:00 UTC within 24h warning (~19h), got warn={megaWed.WithinWarningWindow}, hrs={megaWed.HoursUntilMaintenanceUtc}.");
        var carrierWed = SearchAndRescueService.EvaluateMegashipMaintenance("FleetCarrier", "My Carrier", wedNoon);
        Assert(!carrierWed.IsMegaship && !carrierWed.WithinWarningWindow,
            "FleetCarrier must be excluded from Megaship maintenance guard.");
        var friNoon = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero); // Friday
        var megaFri = SearchAndRescueService.EvaluateMegashipMaintenance("MegaShip", "Rescue Ship", friNoon);
        Assert(megaFri.IsMegaship && !megaFri.WithinWarningWindow && megaFri.HoursUntilMaintenanceUtc > 24.0,
            $"MegaShip on Friday must not be in 24h maintenance warning window (hrs={megaFri.HoursUntilMaintenanceUtc}).");
        // Thursday 06:59:59 UTC (within warning) vs 07:00:00 UTC (rolls to next week)
        var thuBefore = new DateTimeOffset(2026, 12, 31, 6, 59, 59, TimeSpan.Zero);
        var thuExact = new DateTimeOffset(2026, 12, 31, 7, 0, 0, TimeSpan.Zero);
        Assert(SearchAndRescueService.EvaluateMegashipMaintenance("MegaShip", "Rescue Ship", thuBefore).WithinWarningWindow,
            "MegaShip at Thursday 06:59:59 UTC must be inside 24h warning window.");
        Assert(!SearchAndRescueService.EvaluateMegashipMaintenance("MegaShip", "Rescue Ship", thuExact).WithinWarningWindow,
            "MegaShip at exact Thursday 07:00:00 UTC must roll over to next week.");

        // Live Docked event with SearchAndRescue service and SAR cargo aboard emits turn-in reminder
        webScope.Stack.Watcher.ApplyCapiEnrichment(s => s.CargoInventory = sarState.CargoInventory);
        using (var dockedDoc = JsonDocument.Parse("""{"event":"Docked","StationName":"SAR Orbital","StationType":"Coriolis","StationServices":["Dock","SearchAndRescue"]}"""))
        {
            webScope.Stack.Hub.Publish(new GameJournalEvent("Docked", DateTimeOffset.Now, dockedDoc.RootElement.Clone(), IsHistorical: false, IsReplay: false));
        }
        Assert(webScope.Stack.Alerts.Alerts.Any(a => a.AlertId == "cargo-activity" && a.Message.Contains("SAR Orbital", StringComparison.Ordinal)),
            "Docked event at station with SearchAndRescue and SAR cargo aboard must emit turn-in reminder.");

        // Spansh search_and_rescue respects opt-in EnableSpanshSystemData=false
        using (var spanshOff = new SpanshSystemDataService(cfg, webScope.Stack.Watcher))
        {
            cfg.Current.EnableSpanshSystemData = false;
            var (spanshOk, _, spanshMsg) = await spanshOff.SearchNearestServicesAsync("search_and_rescue", "Sol", [0, 0, 0]);
            Assert(!spanshOk && spanshMsg.Contains("Spansh", StringComparison.OrdinalIgnoreCase),
                $"Spansh search_and_rescue must reject when disabled (ok={spanshOk}, msg='{spanshMsg}').");
        }

        // 9. Contextual Auto-DJ in CockpitRadioService (strict opt-in, stopped-radio guard, hysteresis)
        Assert(!defaultCfg.RadioAutoContextEnabled, "RadioAutoContextEnabled must default to false (strict opt-in).");
        using (var radio = new CockpitRadioService(cfg))
        {
            var switched = new List<string>();
            radio.AutoSwitchOverrideForTests = id => { switched.Add(id); return Task.CompletedTask; };
            var combatState = new ShipState
            {
                IsGameDetected = true,
                HasStatusTelemetry = true,
                RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.HardpointsDeployed)
            };
            var dockedState = new ShipState
            {
                IsGameDetected = true,
                HasStatusTelemetry = true,
                RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.Docked)
            };
            // Opt-in disabled -> never switches
            radio.SetPlayingForTests(true, "somafm-deepspaceone");
            radio.BypassAutoContextHysteresisForTests = true;
            radio.EvaluateTelemetryContext(combatState, t0);
            Assert(switched.Count == 0, "Auto-DJ must not switch when RadioAutoContextEnabled is false.");

            // Radio stopped -> never auto-starts
            cfg.Current.RadioAutoContextEnabled = true;
            radio.SetPlayingForTests(false, "somafm-deepspaceone");
            radio.EvaluateTelemetryContext(combatState, t0);
            Assert(switched.Count == 0, "Auto-DJ must never auto-start playback when radio is stopped.");

            // Hysteresis enforced when enabled & playing
            radio.BypassAutoContextHysteresisForTests = false;
            radio.SetPlayingForTests(true, "somafm-deepspaceone");
            radio.EvaluateTelemetryContext(combatState, t0);
            radio.EvaluateTelemetryContext(combatState, t0.AddSeconds(5));
            Assert(switched.Count == 0, "Auto-DJ must wait 12 s stability hysteresis before switching.");
            radio.EvaluateTelemetryContext(combatState, t0.AddSeconds(13));
            Assert(switched.Count == 1 && switched[0] == cfg.Current.RadioContextCombatStationId,
                $"Auto-DJ expected switch to '{cfg.Current.RadioContextCombatStationId}' after hysteresis, got: [{string.Join(",", switched)}].");

            // Cooldown blocks rapid re-switch
            radio.EvaluateTelemetryContext(dockedState, t0.AddSeconds(20));
            radio.EvaluateTelemetryContext(dockedState, t0.AddSeconds(32));
            Assert(switched.Count == 1, "Auto-DJ must respect 20 s cooldown after a switch.");
            radio.EvaluateTelemetryContext(dockedState, t0.AddSeconds(34));
            Assert(switched.Count == 2 && switched[1] == cfg.Current.RadioContextDockedStationId,
                $"Auto-DJ expected switch to docked station '{cfg.Current.RadioContextDockedStationId}', got: [{string.Join(",", switched)}].");

            // Manual station pick in the same context must NOT be reverted by Auto-DJ
            radio.SetPlayingForTests(true, "hutton");
            radio.EvaluateTelemetryContext(dockedState, t0.AddSeconds(60));
            radio.EvaluateTelemetryContext(dockedState, t0.AddSeconds(90));
            Assert(switched.Count == 2, "Auto-DJ must not override a manual station selection within the same context.");

            // Connecting/reconnecting states must preserve _lastAppliedAutoContextKey across telemetry ticks
            radio.SetPlayingForTests(false, "hutton", signalState: "connecting");
            radio.EvaluateTelemetryContext(dockedState, t0.AddSeconds(95));
            radio.SetPlayingForTests(false, "hutton", signalState: "reconnecting");
            radio.EvaluateTelemetryContext(dockedState, t0.AddSeconds(96));
            radio.SetPlayingForTests(true, "hutton", signalState: "playing");
            radio.EvaluateTelemetryContext(dockedState, t0.AddSeconds(120));
            Assert(switched.Count == 2, "Auto-DJ must preserve manual station choice across connecting/reconnecting ticks.");

            // IsInDanger triggers combat context even with hardpoints retracted
            var dangerState = new ShipState
            {
                IsGameDetected = true,
                HasStatusTelemetry = true,
                RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.IsInDanger)
            };
            Assert(CockpitRadioService.ResolveContextKey(dangerState) == "combat",
                "ResolveContextKey must return 'combat' when IsInDanger is active.");
        }

        // 10. Discrete Telemetry Soundboard cues (high_g_creak, neutron_crackle, thermal_pulse + replay suppression)
        var playedCues = new List<string>();
        cfg.Current.EnableCockpitSoundboard = true;
        using (var sbSvc = new TelemetrySoundboardService(cfg, webScope.Stack.Watcher, webScope.Stack.Hub, alertSounds: null))
        {
            sbSvc.CuePlayed += cue => playedCues.Add(cue);
            Assert(sbSvc.PreviewCue("high_g_creak") && sbSvc.PreviewCue("neutron_crackle") && sbSvc.PreviewCue("thermal_pulse"),
                "Soundboard must accept high_g_creak, neutron_crackle, and thermal_pulse preview cues.");
            playedCues.Clear();

            using (var jumpDoc = JsonDocument.Parse("""{"event":"FSDJump","StarClass":"N"}"""))
            {
                webScope.Stack.Hub.Publish(new GameJournalEvent("FSDJump", DateTimeOffset.Now, jumpDoc.RootElement.Clone(), IsHistorical: true, IsReplay: false));
                Assert(playedCues.Count == 0, "Historical FSDJump must not trigger neutron_crackle.");
                webScope.Stack.Hub.Publish(new GameJournalEvent("FSDJump", DateTimeOffset.Now, jumpDoc.RootElement.Clone(), IsHistorical: false, IsReplay: false));
            }
            Assert(playedCues.Contains("neutron_crackle"), "Live Neutron FSDJump must trigger neutron_crackle cue.");

            using (var heatDoc = JsonDocument.Parse("""{"event":"HeatWarning"}"""))
            {
                webScope.Stack.Hub.Publish(new GameJournalEvent("HeatWarning", DateTimeOffset.Now, heatDoc.RootElement.Clone(), IsHistorical: false, IsReplay: false));
            }
            Assert(playedCues.Contains("thermal_pulse"), "Live HeatWarning must trigger thermal_pulse cue.");
        }

        // 11. Pass-2 audit regressions: LandedShip* privacy redaction, StartJump -> FSDJump neutron_crackle,
        //     ControlsTrainer en-GB localization, and MCP mission faction redaction under HideLocation
        var rawAnchored = new ShipState
        {
            IsGameDetected = true,
            RawFlags = (uint)(EliteStatusFlags.InSRV | EliteStatusFlags.HasLatLong),
            CurrentSystem = "SecretSys",
            BodyName = "SecretBody 1 A",
            LandedShipBodyName = "SecretAnchorBody 1 A",
            LandedShipLatitude = 12.3456,
            LandedShipLongitude = -98.7654,
            ActiveMissions =
            [
                new MissionItem { Id = "42", Name = "Courier", Faction = "SecretSys Labour", DestinationSystem = "SecretSys" }
            ]
        };
        var maskSettings = new StreamerPrivacySettings(true, "global", HideLocation: true, HideCarrier: false, HideTargetsAndCmdr: false, HideCredits: false, RedactAlertsAndTts: true);
        var sanitizedAnchor = privacy.CreateSanitizedSnapshot(rawAnchored, maskSettings, "web");
        Assert(!sanitizedAnchor.LandedShipLatitude.HasValue &&
               !sanitizedAnchor.LandedShipLongitude.HasValue &&
               sanitizedAnchor.LandedShipBodyName == StreamerPrivacyService.RedactedTag,
            "StreamerPrivacyService must redact LandedShipLatitude/Longitude/BodyName under HideLocation.");
        string redactedAnchorText = StreamerPrivacyService.RedactFreeText("Parked on SecretAnchorBody 1 A", rawAnchored, maskSettings, "web");
        Assert(!redactedAnchorText.Contains("SecretAnchorBody", StringComparison.OrdinalIgnoreCase),
            "StreamerPrivacyService.RedactFreeText must redact LandedShipBodyName tokens.");

        // ControlsTrainer localizes Spanish DisplayName to active UI language (en-GB)
        var spanishBind = new List<GameBinding>
        {
            new()
            {
                ActionId = "LandingGearToggle",
                DisplayName = "Tren de Aterrizaje",
                Category = "Vuelo y Navegación",
                PrimaryDevice = "Keyboard",
                PrimaryKey = "Key_L"
            }
        };
        var enTrainer = ControlsTrainerService.BuildFromList(spanishBind, "Default", false, query: "Landing Gear", language: "en-GB");
        Assert(enTrainer.ReturnedCount == 1 &&
               !string.Equals(enTrainer.Entries[0].DisplayName, "Tren de Aterrizaje", StringComparison.Ordinal),
            $"ControlsTrainer must localize LandingGearToggle for en-GB search (count={enTrainer.ReturnedCount}, name='{enTrainer.Entries.FirstOrDefault()?.DisplayName}').");

        // StartJump (StarClass="N") -> FSDJump (no StarClass) triggers neutron_crackle
        var startJumpCues = new List<string>();
        using (var sbReal = new TelemetrySoundboardService(cfg, webScope.Stack.Watcher, webScope.Stack.Hub, alertSounds: null))
        {
            sbReal.CuePlayed += c => startJumpCues.Add(c);
            using var sjDoc = JsonDocument.Parse("""{"event":"StartJump","JumpType":"Hyperspace","StarClass":"N"}""");
            using var fsdDoc = JsonDocument.Parse("""{"event":"FSDJump","StarSystem":"Jackson's Lighthouse"}""");
            webScope.Stack.Hub.Publish(new GameJournalEvent("StartJump", DateTimeOffset.Now, sjDoc.RootElement.Clone(), IsHistorical: false, IsReplay: false));
            webScope.Stack.Hub.Publish(new GameJournalEvent("FSDJump", DateTimeOffset.Now, fsdDoc.RootElement.Clone(), IsHistorical: false, IsReplay: false));
            Assert(startJumpCues.Contains("neutron_crackle"),
                "StartJump (Hyperspace, StarClass='N') followed by FSDJump must trigger neutron_crackle.");
        }

        // MCP get_cargo_and_missions must redact mission faction when HideLocation=true even if HideTargetsAndCmdr=false
        webScope.Stack.Watcher.ApplyCapiEnrichment(s =>
        {
            s.CurrentSystem = "SecretSys";
            s.ActiveMissions = rawAnchored.ActiveMissions;
        });
        privacy.SetPrivacy(true, "global", hideLocation: true, hideCarrier: false, hideTargetsAndCmdr: false, hideCredits: false, redactAlertsAndTts: true);
        using (var mcpServer = new HUDnopy.Services.Mcp.HudnopyMcpServerService(new HUDnopy.Services.Mcp.McpRuntimeContext
        {
            Config = cfg,
            FileWatcher = webScope.Stack.Watcher,
            Alerts = webScope.Stack.Alerts,
            StreamerPrivacy = privacy
        }))
        {
            var mcpRes = mcpServer.HandleJsonRpc("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"get_cargo_and_missions"}}""");
            Assert(mcpRes.HttpStatusCode == 200 &&
                   mcpRes.ResponseJson is not null &&
                   !mcpRes.ResponseJson.Contains("SecretSys Labour", StringComparison.OrdinalIgnoreCase),
                $"MCP get_cargo_and_missions leaked mission faction under HideLocation: {mcpRes.ResponseJson}");
        }

        // WebFullStatePayload must expose deckConfigRevision for open Web Binds Trainer auto-refresh
        using (var stateRes = await webScope.Http.GetAsync($"{webScope.BaseUrl}/api/state"))
        {
            string stateJson = await stateRes.Content.ReadAsStringAsync();
            Assert(stateRes.StatusCode == HttpStatusCode.OK &&
                   stateJson.Contains("\"deckConfigRevision\"", StringComparison.Ordinal),
                $"GET /api/state must expose deckConfigRevision ({stateRes.StatusCode}).");
        }

        // 12. Holistic audit regressions
        Assert(ControlsTrainerService.FormatKeyLabel("ThrustMasterWarthogThrottle:Joy_4") == "Joy 4" &&
               ControlsTrainerService.FormatKeyLabel("GamePad:Pad_LBumper") == "LB" &&
               ControlsTrainerService.FormatKeyLabel("Pad_A") == "A",
            "ControlsTrainerService must strip device: and Pad_ prefixes cleanly.");
        Assert(ControlsTrainerService.ClassifyContext("ToggleButtonUpInput") == ControlsTrainerService.ContextCombat,
            "ToggleButtonUpInput (Silent Running) must classify into combat context.");

        var idleProm = PrometheusMetricsBuilder.Build(
            new ShipState { IsGameDetected = true, HasHullTelemetry = false, RawFlags = (uint)EliteStatusFlags.InSRV, CargoUsed = 2 },
            webScope.Stack.Alerts,
            new StreamerPrivacySettings(false, "global", true, true, true, false, true),
            privacyActive: false);
        Assert(idleProm.Contains("hudnopy_ship_hull_percent -1", StringComparison.Ordinal) &&
               idleProm.Contains("hudnopy_ship_cargo_used_tons -1", StringComparison.Ordinal),
            "Prometheus must emit -1 for unavailable hull and SRV ship-cargo metric.");

        var exoTestState = new ShipState();
        exoTestState.ExplorationBodies.Add(new ExplorationBodyItem
        {
            SystemName = "Test Sys",
            BodyName = "Test Sys 1",
            PlanetClass = "High metal content body",
            BiologicalSignalCount = 2,
            WasMapped = true,
            HasCompletedMapping = false
        });
        var (exoOk, _, exoMapCsv) = UniversalCsvExportService.TryExport("exobiology", exoTestState, hideLocation: false, hideCarrier: false, hideCredits: false);
        Assert(exoOk && exoMapCsv.TrimEnd().EndsWith(",\"No\"", StringComparison.Ordinal),
            $"Exobiology CSV Mapped column must reflect player HasCompletedMapping=false, got: {exoMapCsv}");

        var carrierLeakState = new ShipState
        {
            Carrier = new CarrierState { Name = "Secret FC", Callsign = "ABC-123", Fuel = 999, Balance = 123456 }
        };
        carrierLeakState.CarrierCargo.Add(new CarrierCargoItem { Commodity = "Void Opals", Quantity = 42, Stolen = true, OriginSystem = "Sol" });
        var (carrierOk, _, carrierRedactedCsv) = UniversalCsvExportService.TryExport("carrier", carrierLeakState, hideLocation: false, hideCarrier: true, hideCredits: false);
        Assert(carrierOk &&
               !carrierRedactedCsv.Contains("Void Opals", StringComparison.Ordinal) &&
               !carrierRedactedCsv.Contains("999", StringComparison.Ordinal) &&
               !carrierRedactedCsv.Contains("\n\"Cargo\",", StringComparison.Ordinal),
            $"Carrier CSV must omit CarrierCargo and zero Tritium under HideCarrier: {carrierRedactedCsv}");

        var miningMetaState = new ShipState();
        miningMetaState.MiningSession.AsteroidsProspected = 7;
        var (miningOk, _, miningMetaCsv) = UniversalCsvExportService.TryExport("mining", miningMetaState, hideLocation: false, hideCarrier: false, hideCredits: false);
        Assert(miningOk && miningMetaCsv.Contains("\"(None)\",\"0\",", StringComparison.Ordinal) && miningMetaCsv.Contains(",\"7\",", StringComparison.Ordinal),
            $"Mining CSV must retain prospected metadata with 0 refined tons: {miningMetaCsv}");

        var srvHwSnap = HardwareTelemetrySnapshotBuilder.Build(
            new ShipState { RawFlags = (uint)EliteStatusFlags.InSRV, HasFuelTelemetry = true, HasFuelCapacity = true, FuelMain = 0.45, FuelMax = 32.0 },
            "#FF7100");
        Assert(srvHwSnap.FuelPct == -1, $"HardwareTelemetrySnapshot must emit FuelPct=-1 while in SRV (got {srvHwSnap.FuelPct}).");

        // 13. Post-v1.2.0 Pass-2 audit regressions
        var negCoordState = new ShipState
        {
            RecentVisitedSystems = [new VisitedSystemPoint("Colonia", "F", -9530.5, -910.28, 19808.13)]
        };
        var (negOk, _, negCsv) = UniversalCsvExportService.TryExport("jumps", negCoordState, hideLocation: false, hideCarrier: false, hideCredits: false);
        Assert(negOk && negCsv.Contains(",-9530.5,-910.28,19808.13", StringComparison.Ordinal) && !negCsv.Contains("'-9530.5", StringComparison.Ordinal),
            $"Jumps CSV must preserve negative galactic coordinates as numeric values without CWE-1236 apostrophes: {negCsv}");

        var sarThargoid = SearchAndRescueService.AnalyzeCargo(new ShipState
        {
            CargoInventory =
            [
                new CargoItem { Name = "thargoidscouttissuesample", Count = 2 },
                new CargoItem { Name = "thargoidbiostoragecapsule", Count = 1 }
            ]
        });
        Assert(sarThargoid.HasSarCargo && sarThargoid.TotalSarTons == 3,
            $"SAR must detect Thargoid scout tissue samples and bio-storage capsules (got {sarThargoid.TotalSarTons}).");

        string secretLog = "{\"PushNtfyToken\":\"tk_secret_99\",\"PushTelegramBotToken\":\"123456789:AAHSecretBotTokenValue1234567890\",\"rcc-key\":\"rcc_secret_77\"} EdsmApiKey=edsm_secret_42 (123456789:AAHPunctBotTokenValue1234567890).";
        string redactedLog = AppDiagnosticsLogger.SanitizeText(secretLog);
        Assert(!redactedLog.Contains("tk_secret_99", StringComparison.Ordinal) &&
               !redactedLog.Contains("AAHSecretBotTokenValue1234567890", StringComparison.Ordinal) &&
               !redactedLog.Contains("rcc_secret_77", StringComparison.Ordinal) &&
               !redactedLog.Contains("edsm_secret_42", StringComparison.Ordinal) &&
               !redactedLog.Contains("AAHPunctBotTokenValue1234567890", StringComparison.Ordinal),
            $"AppDiagnosticsLogger.SanitizeText failed to redact prefixed tokens/keys: {redactedLog}");

        // Verify GetActiveBannerSeverityCounts excludes popup-only condition alerts like default "danger"
        webScope.Stack.Watcher.ApplyCapiEnrichment(s =>
        {
            s.IsGameDetected = true;
            s.HasStatusTelemetry = true;
            s.RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.IsInDanger);
        });
        var dangerCounts = webScope.Stack.Alerts.GetActiveBannerSeverityCounts();
        Assert(dangerCounts.Total == webScope.Stack.Alerts.ActiveAlerts.Count,
            $"GetActiveBannerSeverityCounts ({dangerCounts.Total}) must match ActiveAlerts.Count ({webScope.Stack.Alerts.ActiveAlerts.Count}) for popup-only conditions.");

        // 14. Block 1 audit regressions
        string[] expectedBuiltInMacros =
        [
            "Macro:CombatPosture", "Macro:EscapePosture", "Macro:ExplorationPosture", "Macro:SilentEscape",
            "Macro:TakeoffSequence", "Macro:LandingPrep", "Macro:ExplorationFSS"
        ];
        var bindIds = webScope.Stack.Bindings.Bindings.Select(b => b.ActionId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert(expectedBuiltInMacros.All(bindIds.Contains),
            "BindingsService must expose all 7 built-in macros matching InputSimulatorService.");

        string b1TempDir = Path.Combine(Path.GetTempPath(), $"hudnopy-b1-{Guid.NewGuid():N}");
        try
        {
            string b1BindsDir = Path.Combine(b1TempDir, "binds");
            string b1VaultDir = Path.Combine(b1TempDir, "vault");
            string b1JournalsDir = Path.Combine(b1TempDir, "journals");
            string b1ArchiveDir = Path.Combine(b1JournalsDir, JournalArchiverService.ArchiveSubfolderName);
            Directory.CreateDirectory(b1BindsDir);
            Directory.CreateDirectory(b1ArchiveDir);
            await File.WriteAllTextAsync(Path.Combine(b1BindsDir, "Custom.4.0.binds"), "<Root PresetName=\"Custom\" />");

            var b1Cfg = CreateIsolatedConfig(b1TempDir);
            b1Cfg.Current.BindingsFolderPath = b1BindsDir;
            var b1Bindings = new BindingsService(b1Cfg);
            using var b1Vault = new BindsProfileLauncherService(b1Cfg, b1Bindings, b1VaultDir);
            var p1 = b1Vault.SaveCurrentAsProfile("HOTAS #1");
            var p2 = b1Vault.SaveCurrentAsProfile("HOTAS-1");
            Assert(p1.Success && p2.Success && p1.Profile is not null && p2.Profile is not null &&
                   !string.Equals(p1.Profile.Id, p2.Profile.Id, StringComparison.OrdinalIgnoreCase) &&
                   b1Vault.Current.Profiles.Count == 2,
                "BindsProfileLauncherService must disambiguate colliding profile slugs without overwriting.");

            string archivedLogName = "Journal.2026-01-01T000000.01.log";
            using (var zip = System.IO.Compression.ZipFile.Open(Path.Combine(b1ArchiveDir, "HUDnopy-Journals-2026-01.zip"), System.IO.Compression.ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry(archivedLogName);
                using var sw = new StreamWriter(entry.Open());
                sw.WriteLine("""{"timestamp":"2026-01-01T00:00:00Z","event":"Fileheader"}""");
            }
            var foundArchive = JournalArchiverService.TryFindJournalByName(b1JournalsDir, archivedLogName, includeArchives: true);
            Assert(foundArchive is not null && foundArchive.IsArchived && foundArchive.FileName == archivedLogName,
                "JournalArchiverService.TryFindJournalByName must locate archived journal entries.");

            Assert(HUDnopy.Platform.Linux.LinuxInputInjector.ResolveExecutableInPath("pactl", ".") is null,
                "ResolveExecutableInPath must reject relative PATH entries (CWE-426).");
        }
        finally
        {
            try { if (Directory.Exists(b1TempDir)) Directory.Delete(b1TempDir, recursive: true); } catch { }
        }

        // 15. Block 2 audit regressions
        string b2TempDir = Path.Combine(Path.GetTempPath(), $"hudnopy-b2-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(b2TempDir);

            // 15a. ApplyStatusJson clamps pips [0..8], negative fuel, and negative cargo
            var b2Cfg = CreateIsolatedConfig(b2TempDir);
            var b2Engine = new TelemetryStateEngine(b2Cfg);
            using (var statusDoc = JsonDocument.Parse(
                """{"Flags":1,"Pips":[-2,99,4],"Fuel":{"FuelMain":-5.5,"FuelReservoir":-1.2},"Cargo":-7}"""))
            {
                b2Engine.ApplyStatusJson(statusDoc.RootElement);
            }
            Assert(b2Engine.RawState.PipsSys == 0.0 && b2Engine.RawState.PipsEng == 4.0 && b2Engine.RawState.PipsWep == 2.0,
                $"ApplyStatusJson must clamp pips to [0..8] half-pips (got {b2Engine.RawState.PipsSys}/{b2Engine.RawState.PipsEng}/{b2Engine.RawState.PipsWep}).");
            Assert(b2Engine.RawState.FuelMain == 0.0 && b2Engine.RawState.FuelReservoir == 0.0 && b2Engine.RawState.CargoUsed == 0,
                "ApplyStatusJson must clamp negative fuel and cargo values to 0.");

            // 15b. HeaderTelemetry saturates UnsoldCartographyCredits + UnsoldExobiologyCredits without long overflow
            var overflowState = new ShipState
            {
                CommanderName = "CMDR TEST",
                UnsoldCartographyCredits = long.MaxValue - 10,
                UnsoldExobiologyCredits = 500
            };
            var b2HeaderCfg = new AppConfig { HeaderModules = ["unsold"] };
            var unsoldMod = HeaderTelemetry.Present(overflowState, b2HeaderCfg, "en-GB", onlyEnabled: true)
                .FirstOrDefault(static m => m.Id == "unsold");
            Assert(unsoldMod is not null && !unsoldMod.Value.StartsWith("-", StringComparison.Ordinal) && unsoldMod.Value.Contains("B CR", StringComparison.Ordinal),
                $"HeaderTelemetry unsold total must saturate without overflow (got '{unsoldMod?.Value}').");

            // 15c. EliteFileWatcherService advances past oversized (>4 MiB) Journal line and processes subsequent line
            string b2JournalPath = Path.Combine(b2TempDir, "Journal.2026-12-28T000000.01.log");
            string oversizedLine = new string('A', (4 * 1024 * 1024) + 128);
            string validTailLine = """{"timestamp":"2026-12-28T00:00:01Z","event":"Location","StarSystem":"Sol"}""";
            using (var jfs = new FileStream(b2JournalPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            using (var jw = new StreamWriter(jfs, new System.Text.UTF8Encoding(false)))
            {
                jw.Write(oversizedLine);
                jw.Write('\n');
                jw.Write(validTailLine);
                jw.Write('\n');
            }
            var readJournalMethod = typeof(EliteFileWatcherService).GetMethod(
                "ReadCompleteJournalLines",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert(readJournalMethod is not null, "ReadCompleteJournalLines must exist on EliteFileWatcherService.");
            using (var rfs = new FileStream(b2JournalPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var parsedLines = ((IEnumerable<(string Line, long EndPosition)>)readJournalMethod!.Invoke(null, [rfs])!).ToList();
                Assert(parsedLines.Count == 2 &&
                       parsedLines[0].Line.Length == 0 &&
                       parsedLines[0].EndPosition == oversizedLine.Length + 1 &&
                       parsedLines[1].Line == validTailLine &&
                       parsedLines[1].EndPosition == rfs.Length,
                    $"ReadCompleteJournalLines must advance past >4 MiB lines cleanly (count={parsedLines.Count}).");
            }

            // 15d. SessionLedgerRepository.ReplaceAll records post-trim persisted count in legacy migration metadata
            string b2DbPath = Path.Combine(b2TempDir, "commander_history.db");
            int overLimit = HUDnopy.Storage.Repositories.SessionLedgerRepository.MaxPersistedSessions + 5;
            var seedSessions = Enumerable.Range(0, overLimit).Select(i => new SessionLedgerHistoryEntry
            {
                StartedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-(overLimit - i) - 1),
                EndedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-(overLimit - i)),
                DurationMinutes = 1.0,
                TotalNetCredits = i * 1000L,
                CreditsPerHour = i * 60_000L,
                TopActivity = "Test"
            });
            using (var histDb = new HUDnopy.Storage.Repositories.CommanderHistoryDatabase(b2DbPath))
            {
                var repo = new HUDnopy.Storage.Repositories.SessionLedgerRepository(histDb);
                repo.ReplaceAll(seedSessions, recordLegacyMigrationFromFile: "legacy.json");
                Assert(repo.GetCount() == HUDnopy.Storage.Repositories.SessionLedgerRepository.MaxPersistedSessions,
                    "SessionLedgerRepository.ReplaceAll must trim rows to MaxPersistedSessions.");
            }
            // Verify reopening the same path after Dispose succeeds (ref-counted PathWriteLocks)
            using (var reopenDb = new HUDnopy.Storage.Sqlite.HudnopyDatabase(b2DbPath))
            {
                long migratedCount = reopenDb.WithRead(static conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT imported_rows FROM legacy_migrations WHERE store_key = 'session_ledger_history';";
                    return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
                });
                Assert(migratedCount == HUDnopy.Storage.Repositories.SessionLedgerRepository.MaxPersistedSessions,
                    $"SessionLedgerRepository migration row count must match post-trim count ({HUDnopy.Storage.Repositories.SessionLedgerRepository.MaxPersistedSessions}), got {migratedCount}.");
            }

            // 15e. Source security contracts for Block 2 hardening
            string repoRoot = FindRepoRoot();
            string dbSrc = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Core", "Storage", "Sqlite", "HudnopyDatabase.cs"));
            string recSrc = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Core", "Services", "Telemetry", "FlightRecorderService.cs"));
            string snapSrc = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Core", "Services", "Telemetry", "EliteFileWatcherService.Snapshots.cs"));
            string fwSrc = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Core", "Services", "Telemetry", "EliteFileWatcherService.cs"));
            string jehSrc = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Core", "Services", "Telemetry", "JournalEventHelpers.cs"));
            Assert(dbSrc.Contains("HasReparsePointInPath", StringComparison.Ordinal), "HudnopyDatabase must guard paths against reparse points.");
            Assert(recSrc.Contains("HasReparsePointInPath", StringComparison.Ordinal) && recSrc.Contains("FileMode.CreateNew", StringComparison.Ordinal),
                "FlightRecorderService must guard against reparse points and open temp files with FileMode.CreateNew.");
            Assert(snapSrc.Contains("HasReparsePointInPath", StringComparison.Ordinal) && snapSrc.Contains("MaxSnapshotJsonFileBytes", StringComparison.Ordinal),
                "EliteFileWatcherService.Snapshots must skip reparse points and cap JSON snapshot size.");
            Assert(fwSrc.Contains("watcher.Error += OnWatcherError", StringComparison.Ordinal) && fwSrc.Contains("JournalEventHelpers.AtomicWriteUtf8File", StringComparison.Ordinal),
                "EliteFileWatcherService must handle FileSystemWatcher.Error and reuse JournalEventHelpers.AtomicWriteUtf8File.");
            Assert(jehSrc.Contains("FileMode.CreateNew", StringComparison.Ordinal),
                "JournalEventHelpers.AtomicWriteUtf8File must open temporary files with FileMode.CreateNew.");
        }
        finally
        {
            try { if (Directory.Exists(b2TempDir)) Directory.Delete(b2TempDir, recursive: true); } catch { }
        }

        // 16. Block 3 audit regressions
        {
            // 16a. Low bass frequencies and short durations must not be crushed to 220 Hz / 40 ms
            byte[] creakWav = AlertSoundService.SynthesizeInstrumentSequenceBytes([(92.5, 160), (73.42, 220)], gapMs: 28);
            byte[] thermalWav = AlertSoundService.SynthesizeInstrumentSequenceBytes([(196.0, 160), (146.83, 220)], gapMs: 28);
            Assert(creakWav.Length == thermalWav.Length && !creakWav.AsSpan().SequenceEqual(thermalWav),
                "SynthesizeInstrumentSequenceBytes must preserve distinct sub-220 Hz frequencies (high_g_creak vs thermal_pulse).");
            byte[] crackleWav = AlertSoundService.SynthesizeInstrumentSequenceBytes([(1480.0, 32), (1975.5, 24), (1318.5, 40)], gapMs: 14);
            int expectedCrackleSamples = (22050 * 32 / 1000) + (22050 * 24 / 1000) + (22050 * 40 / 1000) + 2 * (22050 * 14 / 1000);
            Assert(crackleWav.Length == 44 + (expectedCrackleSamples * 2),
                $"SynthesizeInstrumentSequenceBytes must preserve short durations (<40 ms): expected {44 + (expectedCrackleSamples * 2)}, got {crackleWav.Length}.");

            // 16b. Undocked must mark station normal-space so Silent Running does not false-trigger Accidental Silent Running!
            string b3TempDir = Path.Combine(Path.GetTempPath(), $"hudnopy-b3-{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(b3TempDir);
                var b3Cfg = CreateIsolatedConfig(b3TempDir);
                var b3Hub = new GameEventHub();
                var b3Bindings = new BindingsService(b3Cfg);
                var b3Input = new InputSimulatorService(b3Bindings, b3Cfg);
                using var b3Watcher = new EliteFileWatcherService(b3Cfg, b3Input, b3Hub);
                using var b3Alerts = new AlertService(b3Cfg, b3Watcher, b3Hub);
                // Emit Undocked event (sets _nearStationNormalSpace = true)
                using (var uDoc = JsonDocument.Parse("""{"timestamp":"2026-12-28T10:00:00Z","event":"Undocked","StationName":"Jameson Memorial"}"""))
                    b3Hub.Publish(new GameJournalEvent("Undocked", DateTimeOffset.UtcNow, uDoc.RootElement.Clone()));

                // Now Silent Running active in normal space immediately after undocking (StationName cleared)
                b3Watcher.ApplyCapiEnrichment(s =>
                {
                    s.IsGameDetected = true;
                    s.HasStatusTelemetry = true;
                    s.RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.SilentRunning);
                    s.StationName = "";
                    s.AssignedLandingPad = null;
                    s.AssignedLandingStation = "";
                });
                var srAfterUndock = b3Alerts.Alerts.FirstOrDefault(a => a.AlertId == "silent-running");
                Assert(srAfterUndock is not null && srAfterUndock.Severity == AlertSeverity.Warning,
                    $"Silent Running right after Undocked must be Warning (not Critical Accidental), got {srAfterUndock?.Severity}.");

                // Enter supercruise (clears _nearStationNormalSpace), then drop into deep space with Silent Running
                b3Watcher.ApplyCapiEnrichment(s =>
                {
                    s.RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.Supercruise);
                });
                b3Watcher.ApplyCapiEnrichment(s =>
                {
                    s.RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.SilentRunning);
                });
                var srDeepSpace = b3Alerts.Alerts.FirstOrDefault(a => a.AlertId == "silent-running");
                Assert(srDeepSpace is not null && srDeepSpace.Severity == AlertSeverity.Critical,
                    $"Silent Running in deep space after supercruise must escalate to Critical, got {srDeepSpace?.Severity}.");

                // 16c. GalnetVoiceReaderService.TogglePause returns consistent finished message when muted/idle
                b3Cfg.Current.AudioVoiceMuted = true;
                using var b3Galnet = new GalnetService();
                using var b3Piper = new PiperTtsService();
                using var b3Speech = new AlertSpeechService(b3Alerts, b3Cfg, b3Piper);
                using var b3Reader = new GalnetVoiceReaderService(b3Galnet, b3Speech);
                b3Galnet.SetArticlesForTest([new GalnetArticle("b3-1", "28 DEC 3312", "Test Headline", "Short body.")]);
                var (tpOk, tpMsg) = b3Reader.TogglePause();
                Assert(tpOk && tpMsg.StartsWith("GalNet playback finished:", StringComparison.Ordinal),
                    $"GalnetVoiceReaderService.TogglePause must report finished when playback completes immediately (got '{tpMsg}').");
            }
            finally
            {
                try { if (Directory.Exists(b3TempDir)) Directory.Delete(b3TempDir, recursive: true); } catch { }
            }

            // 16d. Source contracts for centralized symlink guards, FileMode.CreateNew, and StateSyncRoot lock
            string repoRootB3 = FindRepoRoot();
            string whisperSrc = ReadRepoPathCached(Path.Combine(repoRootB3, "HUDnopy.Core", "Audio", "WhisperSttService.cs"));
            string piperSrc = ReadRepoPathCached(Path.Combine(repoRootB3, "HUDnopy.Core", "Audio", "PiperTtsService.cs"));
            string helperSrc = ReadRepoPathCached(Path.Combine(repoRootB3, "HUDnopy.Core", "Audio", "AudioPlaybackHelper.cs"));
            string soundSrc = ReadRepoPathCached(Path.Combine(repoRootB3, "HUDnopy.Core", "Audio", "AlertSoundService.cs"));
            Assert(whisperSrc.Contains("JournalEventHelpers.HasReparsePointInPath", StringComparison.Ordinal) &&
                   !whisperSrc.Contains("private static bool HasReparsePointInPath", StringComparison.Ordinal),
                "WhisperSttService must reuse JournalEventHelpers.HasReparsePointInPath without duplicating it.");
            Assert(piperSrc.Contains("JournalEventHelpers.HasReparsePointInPath", StringComparison.Ordinal) &&
                   piperSrc.Contains("FileMode.CreateNew", StringComparison.Ordinal) &&
                   piperSrc.Contains("JournalEventHelpers.AtomicWriteUtf8File", StringComparison.Ordinal),
                "PiperTtsService must guard paths against reparse points, use FileMode.CreateNew, and reuse AtomicWriteUtf8File.");
            Assert(helperSrc.Contains("JournalEventHelpers.HasReparsePointInPath", StringComparison.Ordinal) &&
                   helperSrc.Contains("FileMode.CreateNew", StringComparison.Ordinal) &&
                   helperSrc.Contains("lock (ConfigService.StateSyncRoot)", StringComparison.Ordinal),
                "AudioPlaybackHelper must guard archives/merges against reparse points, use FileMode.CreateNew, and lock ConfigService.StateSyncRoot in PlayDeckClickSfx.");
            Assert(soundSrc.Contains("JournalEventHelpers.HasReparsePointInPath", StringComparison.Ordinal),
                "AlertSoundService must skip/reject reparse points across all parent segments for custom alert sound files.");
        }

        // 17. Block 4 audit regressions (COVAS AI Copilot)
        {
            string b4TempDir = Path.Combine(Path.GetTempPath(), $"hudnopy-b4-{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(b4TempDir);
                var b4Cfg = CreateIsolatedConfig(b4TempDir);
                b4Cfg.Current.AudioVoiceMuted = true;
                var b4Hub = new GameEventHub();
                var b4Bindings = new BindingsService(b4Cfg);
                var b4Input = new InputSimulatorService(b4Bindings, b4Cfg);
                using var b4Watcher = new EliteFileWatcherService(b4Cfg, b4Input, b4Hub);
                using var b4Alerts = new AlertService(b4Cfg, b4Watcher, b4Hub);
                using var b4Piper = new PiperTtsService();
                using var b4Speech = new AlertSpeechService(b4Alerts, b4Cfg, b4Piper);

                // 17a. SentenceStreamSpeaker.Reset() must preserve hasPriorUiChunk so ReAct step-2 retries keep the leading space
                var emittedUiChunks = new List<string>();
                var speaker = new HUDnopy.Services.AiCopilot.SentenceStreamSpeaker(
                    b4Speech,
                    "es-ES",
                    speakEnabled: false,
                    onTextChunk: chunk => emittedUiChunks.Add(chunk),
                    hasPriorUiChunk: true);
                speaker.Append("Parcial");
                emittedUiChunks.Clear();
                speaker.Reset();
                speaker.Append("Hola.");
                speaker.FlushRemaining();
                Assert(emittedUiChunks.Count > 0 && emittedUiChunks[0].StartsWith(' '),
                    $"SentenceStreamSpeaker.Reset() must preserve hasPriorUiChunk leading space, got '{(emittedUiChunks.Count > 0 ? emittedUiChunks[0] : "<none>")}'.");

                // 17b. Unsold exploration credits sum must saturate instead of overflowing to a negative value
                using var b4Spansh = new SpanshSystemDataService(b4Cfg, b4Watcher);
                using var b4Community = new CommunitySyncService(b4Cfg, b4Watcher, b4Hub);
                using var b4Galaxy = new GalaxyStatusService();
                using var b4Provider = new HUDnopy.Services.AiCopilot.HttpAiProviderClient();
                var b4Executor = new HUDnopy.Services.AiCopilot.AiQueryExecutor(
                    b4Cfg, b4Watcher, b4Spansh, b4Community, b4Galaxy, b4Provider,
                    null, null, null, null, null, b4Alerts,
                    static () => null, static () => null, static () => null, static _ => { });
                var overflowState = new ShipState
                {
                    UnsoldCartographyCredits = long.MaxValue - 10,
                    UnsoldExobiologyCredits = 1000
                };
                string exobioReport = b4Executor.QueryExobioAndCartoValueReport(overflowState);
                Assert(!exobioReport.Contains("total: -", StringComparison.OrdinalIgnoreCase) &&
                       exobioReport.Contains(long.MaxValue.ToString("N0", System.Globalization.CultureInfo.CurrentCulture), StringComparison.Ordinal),
                    $"QueryExobioAndCartoValueReport must saturate unsold credit sum instead of overflowing, got '{exobioReport}'.");
            }
            finally
            {
                try { if (Directory.Exists(b4TempDir)) Directory.Delete(b4TempDir, recursive: true); } catch { }
            }

            // 17c. Source contracts for Block 4 hardening
            string repoRootB4 = FindRepoRoot();
            string localQSrc = ReadRepoPathCached(Path.Combine(repoRootB4, "HUDnopy.Core", "Services", "AiCopilot", "AiCopilotService.LocalQueries.cs"));
            string actionsSrc = ReadRepoPathCached(Path.Combine(repoRootB4, "HUDnopy.Core", "Services", "AiCopilot", "AiCopilotService.Actions.cs"));
            string visionSrc = ReadRepoPathCached(Path.Combine(repoRootB4, "HUDnopy.Core", "Services", "AiCopilot", "SpecializedVisionService.cs"));
            string cadetSrc = ReadRepoPathCached(Path.Combine(repoRootB4, "HUDnopy.Core", "Services", "AiCopilot", "CadetTutorService.cs"));
            string promptSrc = ReadRepoPathCached(Path.Combine(repoRootB4, "HUDnopy.Core", "Services", "AiCopilot", "AiPromptBuilder.cs"));
            Assert(!localQSrc.Contains("!OperatingSystem.IsWindows()", StringComparison.Ordinal) &&
                   localQSrc.Contains("AudioPlaybackHelper.IsRadioStreamDecoderSupported", StringComparison.Ordinal),
                "AiCopilotService.LocalQueries must check AudioPlaybackHelper capabilities instead of !OperatingSystem.IsWindows().");
            Assert(!actionsSrc.Contains("!OperatingSystem.IsWindows()", StringComparison.Ordinal) &&
                   actionsSrc.Contains("AudioPlaybackHelper.IsRadioStreamDecoderSupported", StringComparison.Ordinal),
                "AiCopilotService.Actions must check AudioPlaybackHelper capabilities instead of !OperatingSystem.IsWindows().");
            Assert(visionSrc.Contains("JournalEventHelpers.HasReparsePointInPath", StringComparison.Ordinal),
                "SpecializedVisionService must check ancestor reparse points via JournalEventHelpers.HasReparsePointInPath.");
            Assert(cadetSrc.Contains("JournalEventHelpers.HasReparsePointInPath", StringComparison.Ordinal) &&
                   cadetSrc.Contains("JournalEventHelpers.StandardGravityMs2", StringComparison.Ordinal) &&
                   !cadetSrc.Contains("9.81", StringComparison.Ordinal),
                "CadetTutorService must use JournalEventHelpers.HasReparsePointInPath and StandardGravityMs2 (not 9.81).");
            Assert(promptSrc.Contains("ResolvedCovasProfile? resolvedProfile = null", StringComparison.Ordinal),
                "AiPromptBuilder.BuildSystemPrompt must accept optional resolvedProfile to avoid duplicate lookups.");
        }

        // 18. Block 5 audit regressions (Exploration & Navigation)
        {
            // 18a. BoxelSurveyService.CollectVisitedSystemsInBoxel must reject sub-boxel prefixes when scanning Journals
            string b5TempDir = Path.Combine(Path.GetTempPath(), $"hudnopy-b5-{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(b5TempDir);
                string journalPath = Path.Combine(b5TempDir, "Journal.2026-12-28T100000.01.log");
                File.WriteAllLines(journalPath,
                [
                    """{"timestamp":"2026-12-28T10:00:01Z","event":"FSDJump","StarSystem":"Dryau Ausms KG-Y e12"}""",
                    """{"timestamp":"2026-12-28T10:01:01Z","event":"FSDJump","StarSystem":"Dryau Ausms KG-Y e1-0"}"""
                ]);
                var visited = BoxelSurveyService.CollectVisitedSystemsInBoxel(b5TempDir, "Dryau Ausms KG-Y e");
                Assert(visited.Contains("Dryau Ausms KG-Y e12"),
                    "CollectVisitedSystemsInBoxel must include matching top-index boxel system from Journal.");
                Assert(!visited.Contains("Dryau Ausms KG-Y e1-0"),
                    "CollectVisitedSystemsInBoxel must exclude sub-boxel system 'e1-0' when scanning Journal for hyphenless prefix 'e'.");
            }
            finally
            {
                try { if (Directory.Exists(b5TempDir)) Directory.Delete(b5TempDir, recursive: true); } catch { }
            }

            // 18b. AstrophotographyService.Evaluate must cache empty snapshots for non-empty systems
            var astroState = new ShipState
            {
                ExplorationBodies =
                [
                    new ExplorationBodyItem { BodyId = 0, BodyName = "Test Star A", StarType = "G" }
                ]
            };
            var astroSnap1 = AstrophotographyService.Evaluate(astroState, language: "en-GB");
            var astroSnap2 = AstrophotographyService.Evaluate(astroState, language: "en-GB");
            Assert(astroSnap1.OpportunityCount == 0 && ReferenceEquals(astroSnap1, astroSnap2),
                "AstrophotographyService.Evaluate must cache empty snapshots to avoid redundant O(N^2) passes.");

            // 18c. Source security & cleanliness contracts for Block 5
            string repoRootB5 = FindRepoRoot();
            string expDir = Path.Combine(repoRootB5, "HUDnopy.Core", "Services", "Exploration");
            string codexSrc = ReadRepoPathCached(Path.Combine(expDir, "CodexTrackerService.cs"));
            string loreSrc = ReadRepoPathCached(Path.Combine(expDir, "LoreRadarService.cs"));
            string logbookSrc = ReadRepoPathCached(Path.Combine(expDir, "CommanderLogbookService.cs"));
            string feederSrc = ReadRepoPathCached(Path.Combine(expDir, "RouteFeederService.cs"));
            string notesSrc = ReadRepoPathCached(Path.Combine(expDir, "FieldNotesService.cs"));
            string buckySrc = ReadRepoPathCached(Path.Combine(expDir, "BuckyballTimerService.cs"));
            string shotSrc = ReadRepoPathCached(Path.Combine(expDir, "ScreenshotManagerService.cs"));
            string analyticsSrc = ReadRepoPathCached(Path.Combine(expDir, "ExpeditionAnalyticsService.cs"));
            Assert(!codexSrc.Contains("private string SerializeLocked()", StringComparison.Ordinal) &&
                   codexSrc.Contains("JournalEventHelpers.HasReparsePointInPath", StringComparison.Ordinal),
                "CodexTrackerService must drop dead SerializeLocked and use HasReparsePointInPath.");
            Assert(loreSrc.Contains("JournalEventHelpers.HasReparsePointInPath", StringComparison.Ordinal) &&
                   logbookSrc.Contains("JournalEventHelpers.HasReparsePointInPath", StringComparison.Ordinal) &&
                   feederSrc.Contains("JournalEventHelpers.HasReparsePointInPath", StringComparison.Ordinal) &&
                   shotSrc.Contains("JournalEventHelpers.HasReparsePointInPath", StringComparison.Ordinal),
                "Exploration persistence/media services must check ancestor reparse points via HasReparsePointInPath.");
            Assert(notesSrc.Contains("OpenAndLoadRepositorySafe(_filePath)", StringComparison.Ordinal) &&
                   notesSrc.Contains("JournalEventHelpers.HasReparsePointInPath", StringComparison.Ordinal) &&
                   buckySrc.Contains("OpenAndLoadRepositorySafe(path)", StringComparison.Ordinal) &&
                   buckySrc.Contains("JournalEventHelpers.HasReparsePointInPath", StringComparison.Ordinal),
                "FieldNotesService and BuckyballTimerService must use OpenAndLoadRepositorySafe on initial load and HasReparsePointInPath.");
            Assert(analyticsSrc.Contains("SetBoundedCacheEntry(FileStatsCache, ref _fileStatsTrimming, fullPath, new CachedFileStatsEntry(len, mtimeTicks, hydrated))", StringComparison.Ordinal),
                "ExpeditionAnalyticsService must insert SQLite-hydrated entries via SetBoundedCacheEntry.");
        }

        // 19. Block 6 audit regressions (Integrations & CommunitySync)
        {
            // 19a. FrontierCapiService.SummarizeJournalLines must saturate credit sums instead of overflowing
            long nearMax = long.MaxValue - 10;
            string jsonl = string.Join('\n',
            [
                $$"""{"timestamp":"2026-12-28T10:00:01Z","event":"MissionCompleted","Reward":{{nearMax}}}""",
                """{"timestamp":"2026-12-28T10:00:02Z","event":"MissionCompleted","Reward":500}"""
            ]);
            var (lineCount, summary) = FrontierCapiService.SummarizeJournalLines(jsonl, new DateTime(2026, 12, 28, 0, 0, 0, DateTimeKind.Utc));
            string expectedMax = long.MaxValue.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
            Assert(lineCount == 2 &&
                   summary.Contains(expectedMax, StringComparison.Ordinal) &&
                   !summary.Contains("· -", StringComparison.Ordinal),
                $"SummarizeJournalLines must saturate credits at long.MaxValue without overflowing negative, got '{summary}'.");

            // 19b. Source security, concurrency & cleanliness contracts for Block 6
            string repoRootB6 = FindRepoRoot();
            string intDir = Path.Combine(repoRootB6, "HUDnopy.Core", "Services", "Integrations");
            string syncDir = Path.Combine(repoRootB6, "HUDnopy.Core", "Services", "CommunitySync");
            string capiSrc = ReadRepoPathCached(Path.Combine(intDir, "FrontierCapiService.cs"));
            string factionsSrc = ReadRepoPathCached(Path.Combine(intDir, "SpanshFactionsDumpService.cs"));
            string spanshSrc = ReadRepoPathCached(Path.Combine(intDir, "SpanshSystemDataService.cs"));
            string spanshRoutesSrc = ReadRepoPathCached(Path.Combine(intDir, "SpanshSystemDataService.Routes.cs"));
            string galpediaSrc = ReadRepoPathCached(Path.Combine(intDir, "GalpediaService.cs"));
            string bgsSrc = ReadRepoPathCached(Path.Combine(intDir, "EliteBgsWatchlistService.cs"));
            string ravenSrc = ReadRepoPathCached(Path.Combine(intDir, "RavenColonialService.cs"));
            string pushSrc = ReadRepoPathCached(Path.Combine(intDir, "MobilePushNotificationService.cs"));
            string discordSrc = ReadRepoPathCached(Path.Combine(intDir, "DiscordIntegrationService.cs"));
            string eddnSrc = ReadRepoPathCached(Path.Combine(syncDir, "EddnSyncClient.cs"));
            string edsmSrc = ReadRepoPathCached(Path.Combine(syncDir, "EdsmSyncClient.cs"));

            Assert(capiSrc.Contains("JournalEventHelpers.HasReparsePointInPath(_tokenFilePath)", StringComparison.Ordinal) &&
                   !capiSrc.Contains("JournalEventHelpers.IsReparsePointPath", StringComparison.Ordinal) &&
                   capiSrc.Contains("FileMode.CreateNew", StringComparison.Ordinal) &&
                   capiSrc.Contains("Math.Min((long)existing.Quantity + qty, int.MaxValue)", StringComparison.Ordinal) &&
                   capiSrc.Contains("lock (ConfigService.StateSyncRoot)", StringComparison.Ordinal),
                "FrontierCapiService must use HasReparsePointInPath, FileMode.CreateNew, saturated cargo aggregation, and ConfigService.StateSyncRoot.");
            Assert(factionsSrc.Contains("JournalEventHelpers.HasReparsePointInPath(_cacheDir)", StringComparison.Ordinal) &&
                   !factionsSrc.Contains("JournalEventHelpers.IsReparsePointPath", StringComparison.Ordinal) &&
                   factionsSrc.Contains("FileMode.CreateNew", StringComparison.Ordinal),
                "SpanshFactionsDumpService must guard full ancestor chains before Directory.CreateDirectory/delete and use FileMode.CreateNew.");
            Assert(spanshSrc.Contains("JournalEventHelpers.HasReparsePointInPath(_systemsCacheDir)", StringComparison.Ordinal) &&
                   !spanshSrc.Contains("JournalEventHelpers.IsReparsePointPath", StringComparison.Ordinal) &&
                   spanshSrc.Contains("FileMode.CreateNew", StringComparison.Ordinal) &&
                   spanshSrc.Contains("JournalEventHelpers.StandardGravityMs2", StringComparison.Ordinal) &&
                   !spanshSrc.Contains("9.80665", StringComparison.Ordinal),
                "SpanshSystemDataService must use HasReparsePointInPath, FileMode.CreateNew, and StandardGravityMs2.");
            Assert(spanshRoutesSrc.Contains("JournalEventHelpers.HasReparsePointInPath(filePath)", StringComparison.Ordinal) &&
                   !spanshRoutesSrc.Contains("JournalEventHelpers.IsReparsePointPath", StringComparison.Ordinal),
                "SpanshSystemDataService.Routes must check full ancestor reparse points.");
            Assert(galpediaSrc.Contains("JournalEventHelpers.AtomicWriteUtf8File(_cachePath, json)", StringComparison.Ordinal) &&
                   !galpediaSrc.Contains("JournalEventHelpers.IsReparsePointPath", StringComparison.Ordinal) &&
                   bgsSrc.Contains("JournalEventHelpers.AtomicWriteUtf8File(_historyFilePath, json)", StringComparison.Ordinal) &&
                   !bgsSrc.Contains("JournalEventHelpers.IsReparsePointPath", StringComparison.Ordinal),
                "GalpediaService and EliteBgsWatchlistService must use HasReparsePointInPath and JournalEventHelpers.AtomicWriteUtf8File.");
            Assert(ravenSrc.Contains("lock (ConfigService.StateSyncRoot)", StringComparison.Ordinal) &&
                   pushSrc.Contains("lock (ConfigService.StateSyncRoot)", StringComparison.Ordinal) &&
                   discordSrc.Contains("lock (ConfigService.StateSyncRoot)", StringComparison.Ordinal),
                "RavenColonialService, MobilePushNotificationService, and DiscordIntegrationService must lock ConfigService.StateSyncRoot for multi-field config snapshots.");
            Assert(eddnSrc.Contains("AppDiagnosticsLogger.SanitizeText(errSnippet)", StringComparison.Ordinal),
                "EddnSyncClient must sanitize remote HTTP error snippets before logging.");
            Assert(edsmSrc.Contains("JournalEventHelpers.StandardGravityMs2", StringComparison.Ordinal) &&
                   !edsmSrc.Contains("9.80665", StringComparison.Ordinal),
                "EdsmSyncClient must use JournalEventHelpers.StandardGravityMs2 instead of literal 9.80665.");
        }

        // 20. Block 7 audit regressions (Operations & Tactical/Survival)
        {
            // 20a. UnlockRoadmapService must match Etienne Dorn using real Cargo.json key 'occupiedcryopod' and legacy 'occupiedescapepod'
            var dornReal = UnlockRoadmapService.Evaluate(new ShipState
            {
                CargoInventory = [new CargoItem { Name = "occupiedcryopod", DisplayName = "Occupied Escape Pod", Count = 25 }]
            });
            var dornRealRow = dornReal.Rows.FirstOrDefault(static r => r.Id == "eng-dorn");
            Assert(dornRealRow is { ReadyNow: true, CompletionPercent: 100 },
                "UnlockRoadmapService must mark Etienne Dorn ready with 25 'occupiedcryopod' cargo items.");

            var dornLegacy = UnlockRoadmapService.Evaluate(new ShipState
            {
                CargoInventory = [new CargoItem { Name = "occupiedescapepod", DisplayName = "Occupied Escape Pods", Count = 25 }]
            });
            var dornLegacyRow = dornLegacy.Rows.FirstOrDefault(static r => r.Id == "eng-dorn");
            Assert(dornLegacyRow is { ReadyNow: true, CompletionPercent: 100 },
                "UnlockRoadmapService must remain compatible with legacy 'occupiedescapepod' cargo key.");

            string b7TempDir = Path.Combine(Path.GetTempPath(), $"hudnopy-b7-{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(b7TempDir);

                // 20b. WingSyncService must compute SRV fuel percentage against SRV tank (not main ship FuelMax)
                var b7Cfg = new ConfigService(Path.Combine(b7TempDir, "config.json"));
                var b7Hub = new GameEventHub();
                var b7Bindings = new BindingsService(b7Cfg);
                var b7Input = new InputSimulatorService(b7Bindings, b7Cfg);
                using var b7Watcher = new EliteFileWatcherService(b7Cfg, b7Input, b7Hub, autoStart: false);
                b7Watcher.ApplyCapiEnrichment(s =>
                {
                    s.RawFlags = (uint)EliteStatusFlags.InSRV;
                    s.HasStatusTelemetry = true;
                    s.HasFuelTelemetry = true;
                    s.HasFuelCapacity = true;
                    s.FuelMain = 0.45;
                    s.FuelMax = 32.0;
                });
                using (var b7Wing = new WingSyncService(b7Cfg, b7Watcher, b7Hub))
                {
                    lock (ConfigService.StateSyncRoot)
                    {
                        b7Cfg.Current.EnableWingSync = true;
                        b7Cfg.Current.WingSyncMode = "host";
                        b7Cfg.Current.WingSyncRoomId = "B7";
                        b7Cfg.Current.WingSyncSecretKey = WingSyncService.GenerateSecretKey();
                    }
                    b7Wing.ConfigureFromConfig();
                    var localMember = b7Wing.Current.Members.FirstOrDefault(static m => m.IsLocal);
                    Assert(localMember is not null && Math.Abs(localMember.FuelPercent - 100.0) < 0.01,
                        $"WingSyncService must report 100.0% SRV fuel when FuelMain=0.45 and ship FuelMax=32.0, got {localMember?.FuelPercent}.");
                }

                // 20c. SessionLedgerService must saturate credits across GetSnapshot and ArchiveAndResetSession without OverflowException
                using var b7Ledger = new SessionLedgerService(b7Hub, Path.Combine(b7TempDir, "session-ledger.json"));
                long nearMax = long.MaxValue - 10;
                using var bountyDoc = JsonDocument.Parse($$"""{"TotalReward":{{nearMax}}}""");
                using var missionDoc = JsonDocument.Parse("""{"Reward":500}""");
                b7Ledger.RecordEvent("Bounty", bountyDoc.RootElement, DateTimeOffset.UtcNow);
                b7Ledger.RecordEvent("MissionCompleted", missionDoc.RootElement, DateTimeOffset.UtcNow);
                var ledgerSnap = b7Ledger.GetSnapshot();
                Assert(ledgerSnap.TotalNetCredits == long.MaxValue,
                    $"SessionLedgerService.GetSnapshot must saturate TotalNetCredits at long.MaxValue, got {ledgerSnap.TotalNetCredits}.");
                Assert(b7Ledger.ArchiveAndResetSession(),
                    "SessionLedgerService.ArchiveAndResetSession must succeed without OverflowException on near-max credits.");
            }
            finally
            {
                try { if (Directory.Exists(b7TempDir)) Directory.Delete(b7TempDir, recursive: true); } catch { }
            }

            // 20d. Source security, privacy & saturation contracts for Block 7
            string repoRootB7 = FindRepoRoot();
            string helpersSrc = ReadRepoPathCached(Path.Combine(repoRootB7, "HUDnopy.Core", "Services", "Telemetry", "JournalEventHelpers.cs"));
            string appSvcSrc = ReadRepoPathCached(Path.Combine(repoRootB7, "HUDnopy.Core", "Services", "ApplicationServices.cs"));
            string wingSrc = ReadRepoPathCached(Path.Combine(repoRootB7, "HUDnopy.Core", "Services", "TacticalAndSurvival", "WingSyncService.cs"));
            string slfSrc = ReadRepoPathCached(Path.Combine(repoRootB7, "HUDnopy.Core", "Services", "TacticalAndSurvival", "SlfCrewTrackerService.cs"));
            string quickFlipSrc = ReadRepoPathCached(Path.Combine(repoRootB7, "HUDnopy.Core", "Services", "Operations", "Trade", "StationQuickFlipEvaluator.cs"));

            Assert(helpersSrc.Contains("if (HasReparsePointInPath(dir))", StringComparison.Ordinal) &&
                   helpersSrc.Contains("if (HasReparsePointInPath(filePath))", StringComparison.Ordinal),
                "JournalEventHelpers.AtomicWriteUtf8File must validate full ancestor reparse-point chains.");
            Assert(appSvcSrc.Contains("StreamerPrivacy.RedactFreeText(msg, ShipState.State, \"tts\")", StringComparison.Ordinal),
                "ApplicationServices._onPaintRepairedWarning must redact ship name for TTS.");
            Assert(wingSrc.Contains("hostCts.Dispose()", StringComparison.Ordinal) &&
                   wingSrc.Contains("FlightSafetyCopilotService.SrvDefaultTankTons", StringComparison.Ordinal),
                "WingSyncService must dispose hostCts and compute SRV fuel against SRV tank.");
            Assert(slfSrc.Contains("JournalEventHelpers.SaturatingAdd(totalWages", StringComparison.Ordinal) &&
                   slfSrc.Contains("JournalEventHelpers.SaturatingAdd(rec.TotalWagesPaid", StringComparison.Ordinal) &&
                   quickFlipSrc.Contains("decimal prod = (decimal)discountCr * loadTons;", StringComparison.Ordinal),
                "SlfCrewTrackerService and StationQuickFlipEvaluator must saturate credit totals/products.");

            string[] b7PersistentFiles =
            [
                Path.Combine(repoRootB7, "HUDnopy.Core", "Services", "Operations", "FlightChecklistService.cs"),
                Path.Combine(repoRootB7, "HUDnopy.Core", "Services", "Operations", "SessionLedgerService.cs"),
                Path.Combine(repoRootB7, "HUDnopy.Core", "Services", "Operations", "FleetAndEngineering", "ShipIntegrityService.cs"),
                Path.Combine(repoRootB7, "HUDnopy.Core", "Services", "Operations", "Mining", "AsteroidRespawnService.cs"),
                Path.Combine(repoRootB7, "HUDnopy.Core", "Services", "Operations", "Trade", "SmugglingAndRareGoodsService.cs"),
                Path.Combine(repoRootB7, "HUDnopy.Core", "Services", "TacticalAndSurvival", "CombatPostMortemService.cs"),
                Path.Combine(repoRootB7, "HUDnopy.Core", "Services", "TacticalAndSurvival", "CqcTrackerService.cs"),
                Path.Combine(repoRootB7, "HUDnopy.Core", "Services", "TacticalAndSurvival", "NotorietyTrackerService.cs"),
                Path.Combine(repoRootB7, "HUDnopy.Core", "Services", "TacticalAndSurvival", "SlfCrewTrackerService.cs"),
                Path.Combine(repoRootB7, "HUDnopy.Core", "Services", "TacticalAndSurvival", "TacticalEncounterService.cs")
            ];
            foreach (string pf in b7PersistentFiles)
            {
                string src = File.ReadAllText(pf);
                Assert(src.Contains("JournalEventHelpers.HasReparsePointInPath", StringComparison.Ordinal) &&
                       !src.Contains("JournalEventHelpers.IsReparsePointPath", StringComparison.Ordinal),
                    $"{Path.GetFileName(pf)} must use JournalEventHelpers.HasReparsePointInPath instead of IsReparsePointPath.");
            }
        }

        // --- 21. Block 8 audit regression checks (WebServer + MCP) ---
        {
            // 21a. Behavioral: FieldNotes must hide on HideCarrier alone, and HasLatestDiscoveryCard must use AND semantics matching the endpoint
            string b8TempDir = Path.Combine(Path.GetTempPath(), $"hudnopy-b8-{Guid.NewGuid():N}");
            Directory.CreateDirectory(b8TempDir);
            try
            {
                var b8Cfg = CreateIsolatedConfig(b8TempDir);
                b8Cfg.Current.EnableSpanshSystemData = false;
                b8Cfg.Current.ScreenshotOutputFolder = b8TempDir;
                using var b8Stack = new TestCoreStack(b8Cfg);
                var b8Privacy = new StreamerPrivacyService(b8Cfg);
                using var b8FieldNotes = new FieldNotesService(b8Cfg, b8Stack.Watcher, b8TempDir);
                var (noteOk, _, noteMsg) = b8FieldNotes.AddNote("Carrier staging note");
                Assert(noteOk, $"Expected FieldNotes.AddNote to succeed, got: {noteMsg}");

                string srcPng = Path.Combine(b8TempDir, "src.png");
                File.WriteAllBytes(srcPng, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00]);
                using var b8Screenshots = new ScreenshotManagerService(
                    b8Cfg,
                    b8Stack.Watcher,
                    b8Stack.Hub,
                    discoveryCardRenderer: new StubDiscoveryCardRenderer());

                // Generate card while only HideLocation is active (HideTargetsAndCmdr=false)
                b8Privacy.SetPrivacy(enabled: true, scope: "global", hideLocation: true, hideCarrier: false, hideTargetsAndCmdr: false, hideCredits: false, redactAlertsAndTts: false);
                var cardRes = await b8Screenshots.GenerateDiscoveryCardAsync(sourceImagePath: srcPng, hideSensitiveInfo: false);
                Assert(cardRes.Success && b8Screenshots.LastDiscoveryCardHiddenLocation && !b8Screenshots.LastDiscoveryCardHiddenCmdr,
                    $"Expected card with HiddenLocation=true & HiddenCmdr=false, got ok={cardRes.Success}, msg={cardRes.Message}.");

                using var b8Web = b8Stack.CreateWebServer();
                b8Web.StreamerPrivacy = b8Privacy;
                b8Web.FieldNotes = b8FieldNotes;
                b8Web.ScreenshotManager = b8Screenshots;

                // Toggle HideTargetsAndCmdr=true: HasLatestDiscoveryCard must be false (AND semantics)
                b8Privacy.SetPrivacy(enabled: true, scope: "global", hideLocation: true, hideCarrier: false, hideTargetsAndCmdr: true, hideCredits: false, redactAlertsAndTts: false);
                var cardPayload = b8Web.BuildFullPayload();
                Assert(!cardPayload.HasLatestDiscoveryCard,
                    "HasLatestDiscoveryCard must be false when HideTargetsAndCmdr is enabled but the card did not hide CMDR.");

                // Enable only HideCarrier=true (HideLocation=false, HideTargetsAndCmdr=false): FieldNotes must be hidden
                b8Privacy.SetPrivacy(enabled: true, scope: "global", hideLocation: false, hideCarrier: true, hideTargetsAndCmdr: false, hideCredits: false, redactAlertsAndTts: false);
                var carrierPayload = b8Web.BuildFullPayload();
                Assert(carrierPayload.FieldNotes.Notes.Count == 0,
                    "WebServerService.BuildFullPayload must hide FieldNotes when HideCarrier is active.");

                // With privacy disabled, FieldNotes are visible again
                b8Privacy.SetPrivacy(enabled: false, scope: "global", hideLocation: false, hideCarrier: false, hideTargetsAndCmdr: false, hideCredits: false, redactAlertsAndTts: false);
                var openPayload = b8Web.BuildFullPayload();
                Assert(openPayload.FieldNotes.Notes.Count == 1,
                    "WebServerService.BuildFullPayload must include FieldNotes when privacy is disabled.");
            }
            finally
            {
                try { if (Directory.Exists(b8TempDir)) Directory.Delete(b8TempDir, recursive: true); } catch { }
            }

            // 21b. Source security, privacy, concurrency & dead-code contracts for Block 8
            string repoRootB8 = FindRepoRoot();
            string certSrc = ReadRepoPathCached(Path.Combine(repoRootB8, "HUDnopy.Core", "Services", "WebServer", "WebHttpsCertificate.cs"));
            string secSrc = ReadRepoPathCached(Path.Combine(repoRootB8, "HUDnopy.Core", "Services", "WebServer", "WebServerService.Security.cs"));
            string immSrc = ReadRepoPathCached(Path.Combine(repoRootB8, "HUDnopy.Core", "Services", "WebServer", "WebServerService.Endpoints.Immersion.cs"));
            string snapSrc = ReadRepoPathCached(Path.Combine(repoRootB8, "HUDnopy.Core", "Services", "WebServer", "WebServerService.Snapshot.cs"));
            string epSrc = ReadRepoPathCached(Path.Combine(repoRootB8, "HUDnopy.Core", "Services", "WebServer", "WebServerService.Endpoints.cs"));
            string mcpSrc = ReadRepoPathCached(Path.Combine(repoRootB8, "HUDnopy.Core", "Services", "Mcp", "HudnopyMcpServerService.cs"));

            foreach (var (name, src) in new[]
            {
                ("WebHttpsCertificate.cs", certSrc),
                ("WebServerService.Security.cs", secSrc),
                ("WebServerService.Endpoints.Immersion.cs", immSrc)
            })
            {
                Assert(src.Contains("JournalEventHelpers.HasReparsePointInPath", StringComparison.Ordinal) &&
                       !src.Contains("JournalEventHelpers.IsReparsePointPath", StringComparison.Ordinal),
                    $"{name} must use JournalEventHelpers.HasReparsePointInPath instead of IsReparsePointPath.");
            }

            Assert(certSrc.Contains("FileMode.CreateNew", StringComparison.Ordinal) &&
                   certSrc.Contains("Flush(flushToDisk: true)", StringComparison.Ordinal) &&
                   certSrc.Contains("File.Move(tempPath, writePath, overwrite: true)", StringComparison.Ordinal) &&
                   !certSrc.Contains("File.WriteAllBytes(", StringComparison.Ordinal),
                "WebHttpsCertificate.cs must use atomic FileMode.CreateNew + Flush(true) + File.Move writes.");
            Assert(secSrc.Contains("FileMode.CreateNew", StringComparison.Ordinal) &&
                   secSrc.Contains("Flush(flushToDisk: true)", StringComparison.Ordinal) &&
                   secSrc.Contains("File.Move(tempPath, destinationPath, overwrite: true)", StringComparison.Ordinal) &&
                   !secSrc.Contains("File.WriteAllBytes(", StringComparison.Ordinal),
                "WebServerService.Security.cs TryExportCertificateCer must use atomic FileMode.CreateNew + Flush(true) + File.Move writes.");

            Assert(snapSrc.Contains("privacyHideLocationWeb || privacyHideCarrierWeb || privacyHideTargetsWeb", StringComparison.Ordinal),
                "WebServerService.Snapshot.cs must redact FieldNotes when HideCarrier is active.");
            Assert(snapSrc.Contains("LastDiscoveryCardHiddenLocation", StringComparison.Ordinal) &&
                   snapSrc.Contains("LastDiscoveryCardHiddenCmdr", StringComparison.Ordinal) &&
                   !snapSrc.Contains("LastDiscoveryCardHiddenSensitive", StringComparison.Ordinal),
                "WebServerService.Snapshot.cs must check both LastDiscoveryCardHiddenLocation and LastDiscoveryCardHiddenCmdr.");

            int hideCarrierCheckCount = immSrc.Split("hideLocFn || hideCarrierFn || hideTargetsFn", StringSplitOptions.None).Length - 1;
            Assert(hideCarrierCheckCount >= 3,
                $"Expected all 3 /api/field-notes* endpoints to check hideCarrierFn, found {hideCarrierCheckCount}.");

            int obsLockCount = epSrc.Split("obsEnabled = ", StringSplitOptions.None).Length - 1;
            Assert(obsLockCount >= 3,
                $"Expected /obs-overlay, /obs-overlay.js, and /api/obs-state to read EnableObsOverlay under ConfigService.StateSyncRoot, found {obsLockCount}.");

            int fnStart = mcpSrc.IndexOf("private object BuildFieldNotesPayload(", StringComparison.Ordinal);
            Assert(fnStart >= 0, "Could not locate BuildFieldNotesPayload in HudnopyMcpServerService.cs.");
            string fnBody = mcpSrc.Substring(fnStart, Math.Min(600, mcpSrc.Length - fnStart));
            Assert(!fnBody.Contains("var rawState =", StringComparison.Ordinal) &&
                   !fnBody.Contains("var (settings,", StringComparison.Ordinal),
                "HudnopyMcpServerService.BuildFieldNotesPayload must not retain unused rawState/settings locals.");
        }

        // --- 22. Block 9 audit regression checks (Web/ MFD, PWA & ES modules) ---
        {
            string repoRootB9 = FindRepoRoot();
            string utilsJs = ReadRepoPathCached(Path.Combine(repoRootB9, "Web", "js", "utils.js"));
            string immJs = ReadRepoPathCached(Path.Combine(repoRootB9, "Web", "js", "ops-immersion.js"));
            string expJs = ReadRepoPathCached(Path.Combine(repoRootB9, "Web", "js", "ops-exploration.js"));
            string tacJs = ReadRepoPathCached(Path.Combine(repoRootB9, "Web", "js", "ops-tactical.js"));
            string opsJs = ReadRepoPathCached(Path.Combine(repoRootB9, "Web", "js", "operations.js"));
            string stateJs = ReadRepoPathCached(Path.Combine(repoRootB9, "Web", "js", "state.js"));
            string panelsJs = ReadRepoPathCached(Path.Combine(repoRootB9, "Web", "js", "render-panels.js"));
            string avionicsJs = ReadRepoPathCached(Path.Combine(repoRootB9, "Web", "js", "avionics-maps.js"));
            string helpersJs = ReadRepoPathCached(Path.Combine(repoRootB9, "Web", "js", "render-helpers.js"));

            Assert(utilsJs.Contains("export async function downloadWebApiFile(", StringComparison.Ordinal) &&
                   utilsJs.Contains("res.status === 401", StringComparison.Ordinal) &&
                   utilsJs.Contains("location.replace('/login')", StringComparison.Ordinal) &&
                   utilsJs.Contains("URL.revokeObjectURL(", StringComparison.Ordinal),
                "Web/js/utils.js must export downloadWebApiFile with 401 redirect, error handling, and object URL cleanup.");

            Assert(immJs.Contains("downloadWebApiFile(`/api/export/", StringComparison.Ordinal) &&
                   expJs.Contains("downloadWebApiFile('/api/buckyball/export-csv'", StringComparison.Ordinal) &&
                   tacJs.Contains("downloadWebApiFile('/api/tactical/encounters/export'", StringComparison.Ordinal) &&
                   tacJs.Contains("downloadWebApiFile('/api/session/ledger/export?format=csv'", StringComparison.Ordinal),
                "All 4 Web CSV API exporters must route through downloadWebApiFile.");

            Assert(immJs.Contains("if (countEl) countEl.textContent = `⚠ HTTP ${res.status}`;", StringComparison.Ordinal),
                "refreshWebBindsTrainer must surface non-OK HTTP status instead of failing silently.");
            Assert(stateJs.Contains("lastDeckTrainerRev:", StringComparison.Ordinal),
                "Web/js/state.js must declare lastDeckTrainerRev.");
            Assert(panelsJs.Contains("if (prev && sorted.some(b => (b.ActionId || '') === prev)) actionSel.value = prev;", StringComparison.Ordinal),
                "renderWebTimedMacros must verify previous binding still exists before restoring actionSel.value.");
            Assert(avionicsJs.Contains("window.addEventListener('pagehide'", StringComparison.Ordinal) &&
                   avionicsJs.Contains("clearTimeout(_surfaceSyncTimer);", StringComparison.Ordinal) &&
                   avionicsJs.Contains("if (resp.status === 401) { location.replace('/login'); return; }", StringComparison.Ordinal),
                "Web/js/avionics-maps.js must clear _surfaceSyncTimer on pagehide and handle 401 in loadWebSurfaceSites.");
            Assert(opsJs.Contains("document.getElementById('webSpanshAutoCopy')?.checked && !isRedactedValue(rows[0].systemName)", StringComparison.Ordinal),
                "importWebSpanshCsv must guard auto-copy with !isRedactedValue.");
            Assert(helpersJs.Contains("if (state.seenAlertIds.size > 200)", StringComparison.Ordinal),
                "renderAlerts must cap state.seenAlertIds to avoid unbounded memory growth.");
        }

        // --- 23. Block 10 audit regression checks (Desktop WPF MainWindow & Partials) ---
        {
            string repoRootB10 = FindRepoRoot();
            string[] b10ExportFiles =
            [
                Path.Combine(repoRootB10, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.AiCopilot.cs"),
                Path.Combine(repoRootB10, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.DeckEditor.cs"),
                Path.Combine(repoRootB10, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.ExplorationAndLore.cs"),
                Path.Combine(repoRootB10, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.Operations.cs"),
                Path.Combine(repoRootB10, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.Telemetry.cs")
            ];
            foreach (string path in b10ExportFiles)
            {
                string src = File.ReadAllText(path);
                string fileName = Path.GetFileName(path);
                Assert(src.Contains("JournalEventHelpers.HasReparsePointInPath", StringComparison.Ordinal) &&
                       !src.Contains("JournalEventHelpers.IsReparsePointPath", StringComparison.Ordinal) &&
                       src.Contains("JournalEventHelpers.AtomicWriteUtf8File", StringComparison.Ordinal) &&
                       !src.Contains("File.WriteAllText(", StringComparison.Ordinal) &&
                       !src.Contains("File.WriteAllTextAsync(", StringComparison.Ordinal) &&
                       !src.Contains("File.WriteAllLines(", StringComparison.Ordinal),
                    $"{fileName} must use HasReparsePointInPath and AtomicWriteUtf8File without raw File.WriteAll* or IsReparsePointPath.");
            }

            string explSrc = ReadRepoPathCached(Path.Combine(repoRootB10, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.ExplorationAndLore.cs"));
            Assert(explSrc.Contains("LastDiscoveryCardHiddenLocation", StringComparison.Ordinal) &&
                   explSrc.Contains("LastDiscoveryCardHiddenCmdr", StringComparison.Ordinal) &&
                   explSrc.Contains("Path.GetExtension(path), \".png\"", StringComparison.Ordinal),
                "BtnOpenLastDiscoveryCard_Click must validate Streamer Privacy flags, reparse points, and .png extension.");

            string tacSrc = ReadRepoPathCached(Path.Combine(repoRootB10, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.TacticalAndUtilities.cs"));
            int hideCarrierFieldNoteCount = tacSrc.Split("privacy.HideLocation || privacy.HideCarrier || privacy.HideTargetsAndCmdr", StringSplitOptions.None).Length - 1;
            Assert(hideCarrierFieldNoteCount >= 2,
                $"ApplyFieldNotesToUi and BtnAddFieldNote_Click must include privacy.HideCarrier, found {hideCarrierFieldNoteCount}.");

            string telSrc = ReadRepoPathCached(Path.Combine(repoRootB10, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.Telemetry.cs"));
            Assert(telSrc.Contains("or '\\t' or '\\r' or '\\n'", StringComparison.Ordinal),
                "ExportJournalCurrentView CSV formula guard must include '\\n'.");
        }

        // --- 24. Block 11 audit regression checks (WPF Platform & Overlay Window) ---
        {
            string repoRootB11 = FindRepoRoot();
            string[] b11PlatformFiles =
            [
                Path.Combine(repoRootB11, "HUDnopy.Desktop", "UI", "Platform", "WpfDiscoveryCardRenderer.cs"),
                Path.Combine(repoRootB11, "HUDnopy.Desktop", "UI", "Platform", "WpfScreenshotImageConverter.cs")
            ];
            foreach (string path in b11PlatformFiles)
            {
                string src = File.ReadAllText(path);
                string fileName = Path.GetFileName(path);
                Assert(src.Contains("JournalEventHelpers.HasReparsePointInPath", StringComparison.Ordinal) &&
                       !src.Contains("JournalEventHelpers.IsReparsePointPath", StringComparison.Ordinal) &&
                       src.Contains("FileMode.CreateNew", StringComparison.Ordinal) &&
                       !src.Contains("FileMode.Create,", StringComparison.Ordinal),
                    $"{fileName} must use HasReparsePointInPath and FileMode.CreateNew without IsReparsePointPath or FileMode.Create.");
            }

            string overlaySrc = ReadRepoPathCached(Path.Combine(repoRootB11, "HUDnopy.Desktop", "UI", "Windows", "HudOverlayWindow.cs"));
            int ctorStart = overlaySrc.IndexOf("public HudOverlayWindow(", StringComparison.Ordinal);
            int ctorEnd = overlaySrc.IndexOf("LocationChanged += (_, _) =>", StringComparison.Ordinal);
            Assert(ctorStart >= 0 && ctorEnd > ctorStart, "Could not locate HudOverlayWindow constructor boundaries.");
            string overlayCtor = overlaySrc[ctorStart..ctorEnd];
            Assert(overlayCtor.Split("configService.Current").Length == 2 &&
                   overlayCtor.Contains("initialVrCaptureMode ? OverlayVrBgBrush : OverlayBgBrush", StringComparison.Ordinal),
                "HudOverlayWindow constructor must read configService.Current only once inside lock (ConfigService.StateSyncRoot) and reuse initialVrCaptureMode.");

            Assert(overlaySrc.Contains("s.InSRV ? FlightSafetyCopilotService.SrvDefaultTankTons : s.FuelMax", StringComparison.Ordinal) &&
                   overlaySrc.Contains("JournalEventHelpers.SaturatingAdd(estValue,", StringComparison.Ordinal),
                "HudOverlayWindow.UpdateTelemetry must compute SRV fuel against SrvDefaultTankTons and saturate cargo value estimation.");
        }

        // --- 25. Block 12 audit regression checks (Wiki anchors/parity, docs/i18n.js 6-lang parity, .gitignore & metadata headers) ---
        {
            string repoRootB12 = FindRepoRoot();
            string wikiDirB12 = Path.Combine(repoRootB12, "wiki");
            string[] wikiFilesB12 = Directory.GetFiles(wikiDirB12, "*.md");
            var wikiAnchors = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

            static string GitHubSlug(string heading)
            {
                string s = Regex.Replace(heading, @"\[([^\]]+)\]\([^)]+\)", "$1");
                s = Regex.Replace(s, "[*_`~]", "");
                s = s.ToLowerInvariant();
                s = Regex.Replace(s, @"[^\p{L}\p{N} -]", "");
                return s.Replace(' ', '-');
            }

            foreach (string wf in wikiFilesB12)
            {
                string fileName = Path.GetFileName(wf);
                string text = File.ReadAllText(wf);
                var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                var slugs = new HashSet<string>(StringComparer.Ordinal);
                foreach (string line in text.Split('\n'))
                {
                    var hm = Regex.Match(line.TrimEnd('\r'), @"^#{1,6}\s+(.+)$");
                    if (!hm.Success) continue;
                    string baseSlug = GitHubSlug(hm.Groups[1].Value.Trim());
                    if (counts.TryGetValue(baseSlug, out int n))
                    {
                        n++;
                        counts[baseSlug] = n;
                        slugs.Add($"{baseSlug}-{n}");
                    }
                    else
                    {
                        counts[baseSlug] = 0;
                        slugs.Add(baseSlug);
                    }
                }
                wikiAnchors[fileName] = slugs;

                Assert(!text.Contains("81 Native Alerts", StringComparison.OrdinalIgnoreCase) &&
                       !text.Contains("81 Alerts", StringComparison.OrdinalIgnoreCase) &&
                       !text.Contains("81 alerts", StringComparison.OrdinalIgnoreCase) &&
                       !text.Contains("all 81 alerts", StringComparison.OrdinalIgnoreCase),
                    $"wiki/{fileName} must not contain stale '81 Alerts' counts.");
            }

            foreach (string wf in wikiFilesB12)
            {
                string fileName = Path.GetFileName(wf);
                string text = File.ReadAllText(wf);
                foreach (Match m in Regex.Matches(text, @"\]\(#([a-z0-9-]+)\)"))
                {
                    string slug = m.Groups[1].Value;
                    Assert(wikiAnchors[fileName].Contains(slug),
                        $"Broken self-anchor '#{slug}' in wiki/{fileName}.");
                }
                foreach (Match m in Regex.Matches(text, @"\]\(([A-Za-z0-9_-]+\.md)#([a-z0-9-]+)\)"))
                {
                    string target = m.Groups[1].Value;
                    string slug = m.Groups[2].Value;
                    Assert(wikiAnchors.TryGetValue(target, out var targetSlugs) && targetSlugs.Contains(slug),
                        $"Broken cross-anchor '{target}#{slug}' in wiki/{fileName}.");
                }
            }

            string wikiAlerts = ReadRepoPathCached(Path.Combine(wikiDirB12, "Alerts-System.md"));
            Assert(wikiAlerts.Contains("`srv-copilot`", StringComparison.Ordinal),
                "wiki/Alerts-System.md must document the 82nd native alert 'srv-copilot'.");

            string wikiAudio = ReadRepoPathCached(Path.Combine(wikiDirB12, "Audio-Mixer-and-Cockpit-Radio.md"));
            Assert(wikiAudio.Contains("`high_g_creak`", StringComparison.Ordinal) &&
                   wikiAudio.Contains("`neutron_crackle`", StringComparison.Ordinal) &&
                   wikiAudio.Contains("`thermal_pulse`", StringComparison.Ordinal),
                "wiki/Audio-Mixer-and-Cockpit-Radio.md must document all 8 soundboard cues.");

            string wikiArch = ReadRepoPathCached(Path.Combine(wikiDirB12, "Architecture-and-Testing.md"));
            Assert(wikiArch.Contains("OpenDeck/", StringComparison.Ordinal) &&
                   wikiArch.Contains("Endpoints.{Navigation,Operations,Tactical,Immersion,Hardware,Mcp}", StringComparison.Ordinal),
                "wiki/Architecture-and-Testing.md must list OpenDeck/ and Endpoints.Hardware.");

            string gitignoreB12 = ReadRepoPathCached(Path.Combine(repoRootB12, ".gitignore"));
            Assert(gitignoreB12.Contains("hardware-bridge.json", StringComparison.Ordinal) &&
                   gitignoreB12.Contains("*.sdPlugin/", StringComparison.Ordinal) &&
                   gitignoreB12.Contains("/OpenDeck/", StringComparison.Ordinal) &&
                   !Regex.IsMatch(gitignoreB12, @"^OpenDeck/\r?$", RegexOptions.Multiline),
                ".gitignore must exclude hardware-bridge.json, *.sdPlugin/, and root-anchored /OpenDeck/ (never unanchored OpenDeck/).");

            foreach (string metaFile in new[] { "BannedSymbols.txt", "BannedSymbols.NoUi.txt", "coverage.settings.xml" })
            {
                string metaTxt = ReadRepoPathCached(Path.Combine(repoRootB12, metaFile));
                Assert(metaTxt.Contains("OpenDeckBridge", StringComparison.Ordinal),
                    $"{metaFile} header comment must include OpenDeckBridge.");
            }

            string docsI18nB12 = ReadRepoPathCached(Path.Combine(repoRootB12, "docs", "i18n.js"));
            HashSet<string>? docsEnKeys = null;
            foreach (string lang in new[] { "en", "es", "fr", "de", "ru", "pt" })
            {
                var block = Regex.Match(docsI18nB12, $@"\b{lang}:\s*\{{(.*?)\r?\n  \}},?", RegexOptions.Singleline);
                Assert(block.Success, $"Could not find '{lang}' block in docs/i18n.js.");
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (Match km in Regex.Matches(block.Groups[1].Value, @"^\s*([A-Za-z0-9_]+)\s*:", RegexOptions.Multiline))
                    keys.Add(km.Groups[1].Value);
                Assert(keys.Count >= 140, $"docs/i18n.js '{lang}' has unexpectedly few keys ({keys.Count}).");
                if (docsEnKeys is null)
                    docsEnKeys = keys;
                else
                    Assert(docsEnKeys.SetEquals(keys), $"docs/i18n.js '{lang}' keys do not match 'en'.");
            }
        }

        // --- 26. v1.3.1 Block 1 bug-fix regression checks ---
        {
            using var b1Scope = new TempTestDir("v131_b1_plugins");
            string cfgPath = b1Scope.Combine("config.json");
            var b1Cfg = new ConfigService(cfgPath);
            lock (ConfigService.StateSyncRoot)
            {
                b1Cfg.Current.StreamerPrivacyEnabled = true;
                b1Cfg.Current.StreamerPrivacyScope = "global";
                b1Cfg.Current.StreamerPrivacyHideLocation = true;
                b1Cfg.Current.StreamerPrivacyHideCredits = true;
                b1Cfg.Current.EnabledPluginIds = ["privacy-test"];
            }
            string pluginsDir = b1Scope.Combine("Plugins");
            Directory.CreateDirectory(pluginsDir);
            string pluginJson = """
                {
                  "id": "privacy-test",
                  "name": "Privacy Test",
                  "eventRules": [
                    {
                      "eventType": "FSDJump",
                      "alertTitle": "Jump to {CurrentSystem}",
                      "alertMessage": "Sys={CurrentSystem}|Raw={Event:StarSystem}|Cr={Credits}|Fuel={FuelPercent}"
                    }
                  ],
                  "widgets": [
                    {
                      "title": "Fuel Check",
                      "template": "Fuel={FuelPercent}"
                    }
                  ]
                }
                """;
            File.WriteAllText(Path.Combine(pluginsDir, "privacy-test.plugin.json"), pluginJson);

            var b1Events = new GameEventHub();
            var b1Bindings = new BindingsService(b1Cfg);
            using var b1InputSim = new InputSimulatorService(b1Bindings, b1Cfg);
            using var b1Watcher = new EliteFileWatcherService(b1Cfg, b1InputSim, b1Events, autoStart: false);
            using var b1Plugins = new DeclarativePluginService(b1Cfg, b1Watcher, b1Events, pluginsDir)
            {
                StreamerPrivacy = new StreamerPrivacyService(b1Cfg)
            };

            string? capturedTitle = null;
            string? capturedBody = null;
            b1Plugins.PluginAlertRaised += (t, b) =>
            {
                capturedTitle = t;
                capturedBody = b;
            };

            using (var jumpDoc = JsonDocument.Parse("""{"event":"FSDJump","StarSystem":"Shinrarta Dezhra"}"""))
            {
                b1Events.Publish(new GameJournalEvent("FSDJump", DateTimeOffset.UtcNow, jumpDoc.RootElement.Clone(), IsHistorical: false, IsReplay: false));
            }
            Assert(capturedTitle is not null && capturedBody is not null,
                "DeclarativePluginService must fire PluginAlertRaised for matching FSDJump rule.");
            Assert(!capturedTitle!.Contains("Shinrarta Dezhra", StringComparison.OrdinalIgnoreCase) &&
                   !capturedBody!.Contains("Shinrarta Dezhra", StringComparison.OrdinalIgnoreCase) &&
                   capturedBody.Contains("Cr=0", StringComparison.Ordinal),
                $"DeclarativePluginService must redact system name, mask credits, and avoid leaking raw Event tokens under global Streamer Privacy (title='{capturedTitle}', body='{capturedBody}').");

            var pluginSrvState = new ShipState
            {
                RawFlags = (uint)(EliteStatusFlags.InSRV | EliteStatusFlags.HasLatLong),
                FuelMain = 0.45,
                FuelMax = 32.0
            };
            var widgets = b1Plugins.GetRenderedWidgets(pluginSrvState);
            Assert(widgets.Count == 1 && widgets[0].Body == "Fuel=100%",
                $"DeclarativePluginService must compute SRV fuel against SrvDefaultTankTons (got '{(widgets.Count > 0 ? widgets[0].Body : "<none>")}').");

            string repoRootB1 = FindRepoRoot();
            string[] zeroIsReparseFiles =
            [
                Path.Combine(repoRootB1, "HUDnopy.Core", "Infrastructure", "GameHudThemeImportService.cs"),
                Path.Combine(repoRootB1, "HUDnopy.Core", "Infrastructure", "ConfigService.cs"),
                Path.Combine(repoRootB1, "HUDnopy.Core", "Infrastructure", "ProfileBundleService.cs"),
                Path.Combine(repoRootB1, "HUDnopy.Core", "Infrastructure", "UpdateCheckService.cs"),
                Path.Combine(repoRootB1, "HUDnopy.Core", "Services", "HardwareAndInput", "BindsProfileLauncherService.cs")
            ];
            foreach (string path in zeroIsReparseFiles)
            {
                string src = File.ReadAllText(path);
                string fileName = Path.GetFileName(path);
                Assert(src.Contains("JournalEventHelpers.HasReparsePointInPath", StringComparison.Ordinal) &&
                       !src.Contains("JournalEventHelpers.IsReparsePointPath", StringComparison.Ordinal),
                    $"{fileName} must use HasReparsePointInPath without leaf-only IsReparsePointPath.");
            }

            string archiverSrc = ReadRepoPathCached(Path.Combine(repoRootB1, "HUDnopy.Core", "Infrastructure", "JournalArchiverService.cs"));
            Assert(archiverSrc.Contains("JournalEventHelpers.HasReparsePointInPath(archiveDir)", StringComparison.Ordinal) &&
                   archiverSrc.Contains("JournalEventHelpers.HasReparsePointInPath(zipPath)", StringComparison.Ordinal),
                "JournalArchiverService must use HasReparsePointInPath on archiveDir and zipPath.");

            string packagerSrc = ReadRepoPathCached(Path.Combine(repoRootB1, "HUDnopy.Core", "Services", "OpenDeck", "OpenDeckPluginPackager.cs"));
            Assert(packagerSrc.Contains("new FileStreamOptions", StringComparison.Ordinal) &&
                   packagerSrc.Contains("Mode = FileMode.CreateNew", StringComparison.Ordinal) &&
                   packagerSrc.Contains("opts.UnixCreateMode", StringComparison.Ordinal) &&
                   packagerSrc.Contains("dst.Flush(flushToDisk: true);", StringComparison.Ordinal) &&
                   packagerSrc.Contains("fs.Flush(flushToDisk: true);", StringComparison.Ordinal) &&
                   !packagerSrc.Contains("File.WriteAllBytes(", StringComparison.Ordinal) &&
                   !packagerSrc.Contains("File.Copy(", StringComparison.Ordinal),
                "OpenDeckPluginPackager must create temp files with FileStreamOptions/CreateNew/UnixCreateMode and Flush(true).");

            string bridgeEngineSrc = ReadRepoPathCached(Path.Combine(repoRootB1, "HUDnopy.OpenDeckBridge", "OpenDeckBridgeEngine.cs"));
            Assert(bridgeEngineSrc.Contains("(int)Math.Clamp((long)ticks * step, -50L, 50L)", StringComparison.Ordinal),
                "OpenDeckBridgeEngine.HandleDialRotate must widen ticks * step to long before clamping.");

            string headlessSrc = ReadRepoPathCached(Path.Combine(repoRootB1, "HUDnopy.Headless", "Program.cs"));
            Assert(headlessSrc.Contains("journalFolder = services.Configuration.Current.JournalFolderPath;", StringComparison.Ordinal) &&
                   headlessSrc.Contains("mcpEnabled = services.Configuration.Current.EnableMcpServer;", StringComparison.Ordinal),
                "HUDnopy.Headless Program.cs must read JournalFolderPath and EnableMcpServer under ConfigService.StateSyncRoot.");
        }

        // --- 27. v1.3.1 Block 1 pass-2 bug-fix regression checks ---
        {
            var nonFinitePipsState = new ShipState
            {
                PipsSys = double.NaN,
                PipsEng = double.PositiveInfinity,
                PipsWep = double.NegativeInfinity
            };
            var hwDto = HardwareTelemetrySnapshotBuilder.Build(nonFinitePipsState, "#FF7100");
            Assert(hwDto.PipsSys == 0 && hwDto.PipsEng == 0 && hwDto.PipsWep == 0,
                $"HardwareTelemetrySnapshotBuilder must sanitize non-finite pips (got {hwDto.PipsSys}/{hwDto.PipsEng}/{hwDto.PipsWep}).");
            byte[] serializedHw = JsonSerializer.SerializeToUtf8Bytes(hwDto, CoreJsonContext.Default.HardwareTelemetrySnapshot);
            Assert(serializedHw.Length > 0, "Sanitized HardwareTelemetrySnapshot must serialize cleanly.");

            string repoRootB1P2 = FindRepoRoot();
            string diagSrc = ReadRepoPathCached(Path.Combine(repoRootB1P2, "HUDnopy.Core", "Infrastructure", "AppDiagnosticsLogger.cs"));
            Assert(diagSrc.Contains("JournalEventHelpers.HasReparsePointInPath(fullTargetZip)", StringComparison.Ordinal) &&
                   diagSrc.Contains("!JournalEventHelpers.HasReparsePointInPath(LogsDirectory)", StringComparison.Ordinal) &&
                   diagSrc.Contains("JournalEventHelpers.HasReparsePointInPath(dir)", StringComparison.Ordinal) &&
                   diagSrc.Contains("JournalEventHelpers.HasReparsePointInPath(candidate)", StringComparison.Ordinal),
                "AppDiagnosticsLogger must guard support bundle, log directory, and rolling log files with HasReparsePointInPath.");

            string cmdrSrc = ReadRepoPathCached(Path.Combine(repoRootB1P2, "HUDnopy.Core", "Infrastructure", "CommanderProfileService.cs"));
            Assert(cmdrSrc.Contains("!JournalEventHelpers.HasReparsePointInPath(_registryPath)", StringComparison.Ordinal) &&
                   cmdrSrc.Contains("!JournalEventHelpers.HasReparsePointInPath(path)", StringComparison.Ordinal),
                "CommanderProfileService must guard registry.json and profile.json reads with HasReparsePointInPath.");

            string bindingsSrc = ReadRepoPathCached(Path.Combine(repoRootB1P2, "HUDnopy.Core", "Services", "HardwareAndInput", "BindingsService.cs"));
            Assert(bindingsSrc.Contains("JournalEventHelpers.HasReparsePointInPath", StringComparison.Ordinal) &&
                   !bindingsSrc.Contains("JournalEventHelpers.IsReparsePointPath", StringComparison.Ordinal),
                "BindingsService must use HasReparsePointInPath without leaf-only IsReparsePointPath.");

            string linuxCertSrc = ReadRepoPathCached(Path.Combine(repoRootB1P2, "HUDnopy.Platform.Linux", "LinuxCertificateTrustStore.cs"));
            int nssGuardCount = linuxCertSrc.Split("JournalEventHelpers.HasReparsePointInPath(_nssDbPath)").Length - 1;
            Assert(nssGuardCount >= 3,
                $"LinuxCertificateTrustStore must guard _nssDbPath in IsRootTrusted, TryInstallRootCertificate, and TryRemoveRootCertificate (found {nssGuardCount}).");
        }

        // --- 28. v1.3.1 Block 1 pass-3 bug-fix regression checks ---
        {
            var nonFiniteSvg = new HardwareSvgData(
                FuelPct: 50, HullPct: 100, ShieldsUp: true,
                PipsSys: double.NaN, PipsEng: double.PositiveInfinity, PipsWep: 9.5,
                LandingGear: false, Hardpoints: false, CargoScoop: false, Lights: false,
                NightVision: false, FlightAssistOff: false, SilentRunning: false, Supercruise: false,
                Overheating: false, InDanger: false, BeingInterdicted: false, Docked: false, Landed: false,
                LandingPad: 0, TargetName: "", TargetWanted: false, ExoSpecies: "", ExoSamples: 0,
                ExoCanSample: false, LedColorHex: "#FF7100", LedReason: "test");
            string pipsSvg = HardwareTelemetrySvgRenderer.BuildSvgIcon("pips", in nonFiniteSvg);
            Assert(pipsSvg.Contains("0/0/4", StringComparison.Ordinal) &&
                   !pipsSvg.Contains("NaN", StringComparison.Ordinal) &&
                   !pipsSvg.Contains("Infinity", StringComparison.Ordinal) &&
                   !pipsSvg.Contains("∞", StringComparison.Ordinal),
                $"HardwareTelemetrySvgRenderer must clamp/sanitize non-finite pips (got: {pipsSvg}).");

            string writableProbeDir = Path.Combine(Path.GetTempPath(), $"hudnopy-b1p3-{Guid.NewGuid():N}");
            Directory.CreateDirectory(writableProbeDir);
            try
            {
                Assert(ConfigService.IsDirectoryWritable(writableProbeDir),
                    "ConfigService.IsDirectoryWritable must return true for a fresh writable temp directory.");
                Assert(Directory.GetFiles(writableProbeDir, ".hudnopy-write-*.tmp").Length == 0,
                    "ConfigService.IsDirectoryWritable must delete its probe file.");
            }
            finally
            {
                try { Directory.Delete(writableProbeDir, recursive: true); } catch { }
            }

            string repoRootB1P3 = FindRepoRoot();
            string appServicesSrc = ReadRepoPathCached(Path.Combine(repoRootB1P3, "HUDnopy.Core", "Services", "ApplicationServices.cs"));
            Assert(appServicesSrc.Contains("private void NotifyRedactedPluginAlert(", StringComparison.Ordinal) &&
                   appServicesSrc.Contains("private string GetInterfaceLanguage(", StringComparison.Ordinal) &&
                   !appServicesSrc.Contains("() => Configuration.Current.InterfaceLanguage", StringComparison.Ordinal) &&
                   appServicesSrc.Split("NotifyRedactedPluginAlert(").Length - 1 >= 9,
                "ApplicationServices must redact plugin alert callbacks via NotifyRedactedPluginAlert and read InterfaceLanguage under lock.");

            string bundleSrc = ReadRepoPathCached(Path.Combine(repoRootB1P3, "HUDnopy.Core", "Infrastructure", "ProfileBundleService.cs"));
            Assert(!bundleSrc.Contains("FileAttributes.ReparsePoint", StringComparison.Ordinal),
                "ProfileBundleService must not contain leaf-only FileAttributes.ReparsePoint checks.");

            string archiverSrc = ReadRepoPathCached(Path.Combine(repoRootB1P3, "HUDnopy.Core", "Infrastructure", "JournalArchiverService.cs"));
            Assert(!archiverSrc.Contains("FileAttributes.ReparsePoint", StringComparison.Ordinal),
                "JournalArchiverService must not contain leaf-only FileAttributes.ReparsePoint checks.");

            string bindsLauncherSrc = ReadRepoPathCached(Path.Combine(repoRootB1P3, "HUDnopy.Core", "Services", "HardwareAndInput", "BindsProfileLauncherService.cs"));
            Assert(!bindsLauncherSrc.Contains("FileAttributes.ReparsePoint", StringComparison.Ordinal),
                "BindsProfileLauncherService must not contain leaf-only FileAttributes.ReparsePoint checks.");

            string configSrc = ReadRepoPathCached(Path.Combine(repoRootB1P3, "HUDnopy.Core", "Infrastructure", "ConfigService.cs"));
            int probeStart = configSrc.IndexOf("internal static bool IsDirectoryWritable(", StringComparison.Ordinal);
            Assert(probeStart >= 0, "ConfigService.IsDirectoryWritable must exist.");
            string probeSlice = configSrc.Substring(probeStart, Math.Min(700, configSrc.Length - probeStart));
            Assert(probeSlice.Contains("JournalEventHelpers.HasReparsePointInPath(directory)", StringComparison.Ordinal) &&
                   probeSlice.Contains("FileMode.CreateNew", StringComparison.Ordinal),
                "ConfigService.IsDirectoryWritable must guard directory with HasReparsePointInPath and create probe with FileMode.CreateNew.");

            string packagerB1P3Src = ReadRepoPathCached(Path.Combine(repoRootB1P3, "HUDnopy.Core", "Services", "OpenDeck", "OpenDeckPluginPackager.cs"));
            int iconFnStart = packagerB1P3Src.IndexOf("private static byte[] LoadPluginIconPngBytes(", StringComparison.Ordinal);
            Assert(iconFnStart >= 0, "OpenDeckPluginPackager.LoadPluginIconPngBytes must exist.");
            string iconFnSlice = packagerB1P3Src.Substring(iconFnStart, Math.Min(500, packagerB1P3Src.Length - iconFnStart));
            Assert(iconFnSlice.Contains("!JournalEventHelpers.HasReparsePointInPath(webIcon)", StringComparison.Ordinal),
                "OpenDeckPluginPackager.LoadPluginIconPngBytes must check full-ancestor JournalEventHelpers.HasReparsePointInPath(webIcon).");
        }

        // --- 29. v1.3.1 Block 2 pass-1 bug-fix regression checks ---
        {
            Assert(JournalEventHelpers.SaturatingMultiply(long.MaxValue / 2, 10) == long.MaxValue,
                "SaturatingMultiply must saturate positive overflow to long.MaxValue.");
            Assert(JournalEventHelpers.SaturatingMultiply(-5, 10) == 0,
                "SaturatingMultiply must clamp negative inputs to 0.");
            Assert(JournalEventHelpers.ClampDoubleToInt64(double.NaN) == 0 &&
                   JournalEventHelpers.ClampDoubleToInt64(double.PositiveInfinity) == 0 &&
                   JournalEventHelpers.ClampDoubleToInt64(1e30) == long.MaxValue &&
                   JournalEventHelpers.ClampDoubleToInt64(-1e30) == long.MinValue,
                "ClampDoubleToInt64 must return 0 for non-finite values and clamp extreme magnitudes.");

            var overflowState = new ShipState
            {
                ActiveMissions =
                [
                    new MissionItem { DestinationSystem = "Sol", Reward = (long.MaxValue / 2) + 1000 },
                    new MissionItem { DestinationSystem = "Sol", Reward = (long.MaxValue / 2) + 1000 }
                ]
            };
            var (localFields, _) = UnifiedDataMerger.BuildRouteSystemLocalFields("Sol", overflowState, new AppConfig());
            Assert(localFields.Any(f => f.Value.Contains(long.MaxValue.ToString("N0"), StringComparison.Ordinal) ||
                                        f.Value.Contains("9,223,372,036,854,775,807", StringComparison.Ordinal) ||
                                        f.Value.Contains("9.223.372.036.854.775.807", StringComparison.Ordinal)),
                "UnifiedDataMerger.BuildRouteSystemLocalFields must saturate extreme mission reward sums without throwing OverflowException.");

            var engine = new TelemetryStateEngine(new ConfigService());
            using (var statusDoc = JsonDocument.Parse("{\"Flags\":16777216,\"Cargo\":1e15}"))
                engine.ApplyStatusJson(statusDoc.RootElement);
            Assert(engine.RawState.CargoUsed == int.MaxValue,
                $"TelemetryStateEngine.ApplyStatusJson must clamp huge Cargo values to int.MaxValue (got {engine.RawState.CargoUsed}).");

            string repoRootB2 = FindRepoRoot();
            string helpersSrc = ReadRepoPathCached(Path.Combine(repoRootB2, "HUDnopy.Core", "Services", "Telemetry", "JournalEventHelpers.cs"));
            Assert(helpersSrc.Contains("fs.Flush(flushToDisk: true);", StringComparison.Ordinal),
                "JournalEventHelpers.AtomicWriteUtf8File must flush to disk before File.Move.");

            string hudDbSrc = ReadRepoPathCached(Path.Combine(repoRootB2, "HUDnopy.Core", "Storage", "Sqlite", "HudnopyDatabase.cs"));
            Assert(hudDbSrc.Contains("\"-journal\"", StringComparison.Ordinal) &&
                   hudDbSrc.Contains("HasReparsePointInPath", StringComparison.Ordinal) &&
                   !hudDbSrc.Contains("IsReparsePointPath", StringComparison.Ordinal) &&
                   hudDbSrc.Contains("SqliteConnection.ClearPool(poolConn);", StringComparison.Ordinal),
                "HudnopyDatabase must include -journal, use HasReparsePointInPath, and clear SQLite pool in constructor catch.");

            string cmdrDbSrc = ReadRepoPathCached(Path.Combine(repoRootB2, "HUDnopy.Core", "Storage", "Repositories", "CommanderHistoryDatabase.cs"));
            Assert(!cmdrDbSrc.Contains("IsReparsePointPath", StringComparison.Ordinal),
                "CommanderHistoryDatabase must use HasReparsePointInPath instead of leaf-only IsReparsePointPath.");

            string recorderSrc = ReadRepoPathCached(Path.Combine(repoRootB2, "HUDnopy.Core", "Services", "Telemetry", "FlightRecorderService.cs"));
            Assert(!recorderSrc.Contains("IsReparsePointPath", StringComparison.Ordinal),
                "FlightRecorderService must use HasReparsePointInPath instead of leaf-only IsReparsePointPath.");

            string snapshotsSrc = ReadRepoPathCached(Path.Combine(repoRootB2, "HUDnopy.Core", "Services", "Telemetry", "EliteFileWatcherService.Snapshots.cs"));
            int shouldReadStart = snapshotsSrc.IndexOf("private bool ShouldReadSnapshotFile(", StringComparison.Ordinal);
            int shouldReadEnd = snapshotsSrc.IndexOf("private void MarkSnapshotFileRead(", StringComparison.Ordinal);
            Assert(shouldReadStart >= 0 && shouldReadEnd > shouldReadStart, "ShouldReadSnapshotFile bounds must exist.");
            string shouldReadSlice = snapshotsSrc.Substring(shouldReadStart, shouldReadEnd - shouldReadStart);
            int ioCatchIdx = shouldReadSlice.IndexOf("catch (IOException)", StringComparison.Ordinal);
            Assert(shouldReadSlice.Contains("HasReparsePointInPath(path)", StringComparison.Ordinal) &&
                   ioCatchIdx >= 0 &&
                   shouldReadSlice.Substring(ioCatchIdx, Math.Min(180, shouldReadSlice.Length - ioCatchIdx)).Contains("return false;", StringComparison.Ordinal),
                "ShouldReadSnapshotFile must use HasReparsePointInPath and fail closed (return false) on IOException.");

            string watcherSrc = ReadRepoPathCached(Path.Combine(repoRootB2, "HUDnopy.Core", "Services", "Telemetry", "EliteFileWatcherService.cs"));
            Assert(!watcherSrc.Contains("FileAttributes.ReparsePoint", StringComparison.Ordinal) &&
                   !watcherSrc.Contains("IsReparsePointPath", StringComparison.Ordinal) &&
                   watcherSrc.Contains("_watchedJournalFolder = ReadConfig(static c => c.JournalFolderPath ?? \"\");", StringComparison.Ordinal),
                "EliteFileWatcherService must use HasReparsePointInPath and lock JournalFolderPath initialization.");

            string watcherJournalSrc = ReadRepoPathCached(Path.Combine(repoRootB2, "HUDnopy.Core", "Services", "Telemetry", "EliteFileWatcherService.Journal.cs"));
            Assert(!watcherJournalSrc.Contains("FileAttributes.ReparsePoint", StringComparison.Ordinal) &&
                   !watcherJournalSrc.Contains("IsReparsePointPath", StringComparison.Ordinal),
                "EliteFileWatcherService.Journal must use HasReparsePointInPath.");

            string engineJournalSrc = ReadRepoPathCached(Path.Combine(repoRootB2, "HUDnopy.Core", "Services", "Telemetry", "TelemetryStateEngine.Journal.cs"));
            Assert(engineJournalSrc.Contains("JournalEventHelpers.SaturatingMultiply(bp, buyCount)", StringComparison.Ordinal) &&
                   engineJournalSrc.Contains("JournalEventHelpers.SaturatingMultiply(sp, sellCount)", StringComparison.Ordinal) &&
                   engineJournalSrc.Contains("JournalEventHelpers.SaturatingAdd(_state.CargoValueAtRiskCredits, totalCost, 0, 0)", StringComparison.Ordinal),
                "TelemetryStateEngine.Journal MarketBuy/MarketSell must use saturating credit arithmetic.");
        }

        // --- 30. v1.3.1 Block 2 pass-3 bug-fix regression checks ---
        {
            CarrierJournal.Reset();
            try
            {
                var p3Engine = new TelemetryStateEngine(new ConfigService());
                p3Engine.ApplyJournalLine("{\"event\":\"LoadGame\",\"FID\":\"F1111111\",\"Commander\":\"LiveCmdr\",\"Ship\":\"Anaconda\",\"Credits\":1000000}");
                p3Engine.ApplyJournalLine("{\"event\":\"CarrierStats\",\"CarrierID\":3700001111,\"Name\":\"LIVE CARRIER\",\"Callsign\":\"L1V-001\",\"FuelLevel\":500}");
                Assert(CarrierJournal.GetMostRecent()?.Id == 3700001111,
                    "Live CarrierJournal cache must be populated before replay test.");

                p3Engine.ApplyJournalLine(
                    "{\"event\":\"LoadGame\",\"FID\":\"F9999999\",\"Commander\":\"ReplayCmdr\",\"Ship\":\"Sidewinder\",\"Credits\":1000}",
                    isReplay: true);
                Assert(CarrierJournal.GetMostRecent()?.Id == 3700001111,
                    "Replay LoadGame for another FID must not wipe the live commander's CarrierJournal cache.");

                p3Engine.ApplyJournalLine("{\"event\":\"Loadout\",\"Ship\":\"Sidewinder\",\"Modules\":[{\"Slot\":\"FrameShiftDrive\",\"Item\":\"int_hyperdrive_size2_class1\",\"Health\":1.0},{\"Slot\":\"PowerPlant\",\"Item\":\"int_powerplant_size2_class1\",\"Health\":1.0}]}");
                p3Engine.ApplyJournalLine("{\"event\":\"AfmuRepairs\",\"Module\":\"$_name;\",\"Health\":0.25}");
                p3Engine.ApplyJournalLine("{\"event\":\"JetConeDamage\",\"Module\":\"$\"}");
                Assert(p3Engine.RawState.ShipModules.Count == 2 &&
                       p3Engine.RawState.ShipModules.All(m => m.HealthPercent == 100.0),
                    "UpdateModuleHealthBySlotOrItem must ignore empty tokens after stripping '$' and '_name;'.");

                p3Engine.ApplyJournalLine("{\"event\":\"Backpack\",\"Components\":[{\"Name\":\"graphene\",\"Count\":5}]}");
                p3Engine.ApplyJournalLine("{\"event\":\"BackpackChange\",\"Removed\":[{\"Name\":\"graphene\",\"Type\":\"Component\",\"Count\":-10}]}");
                var bpAfterNeg = p3Engine.RawState.BackpackInventory.FirstOrDefault(i => i.Name == "graphene");
                Assert(bpAfterNeg is not null && bpAfterNeg.Count == 5,
                    $"BackpackChange must ignore negative Count (got {bpAfterNeg?.Count}).");
                p3Engine.ApplyJournalLine("{\"event\":\"BackpackChange\",\"Added\":[{\"Name\":\"graphene\",\"Type\":\"Component\",\"Count\":2147483647}]}");
                var bpAfterHuge = p3Engine.RawState.BackpackInventory.FirstOrDefault(i => i.Name == "graphene");
                Assert(bpAfterHuge is not null && bpAfterHuge.Count == int.MaxValue,
                    $"BackpackChange must saturate overflow to int.MaxValue (got {bpAfterHuge?.Count}).");

                p3Engine.ApplyJournalLine("{\"event\":\"ColonisationConstructionDepot\",\"MarketID\":123456,\"ConstructionComplete\":false,\"ResourcesRequired\":[{\"Name\":\"steel\",\"RequiredAmount\":9223372036854775807,\"ProvidedAmount\":9223372036854775000,\"Payment\":100}]}");
                p3Engine.ApplyJournalLine("{\"event\":\"ColonisationContribution\",\"MarketID\":123456,\"Contributions\":[{\"Name\":\"steel\",\"Amount\":5000}]}");
                var colRes = p3Engine.RawState.Colonisation.Resources.FirstOrDefault(r => r.Name == "steel");
                Assert(colRes is not null && colRes.ProvidedAmount == long.MaxValue,
                    $"ColonisationContribution must saturate ProvidedAmount to long.MaxValue (got {colRes?.ProvidedAmount}).");

                using (var cargoDoc = JsonDocument.Parse("{\"Vessel\":\"Ship\",\"Inventory\":[{\"Name\":\"drones\",\"Count\":2000000000,\"Stolen\":0},{\"Name\":\"drones\",\"Count\":2000000000,\"Stolen\":0},{\"Name\":\"gold\",\"Count\":-5,\"Stolen\":-2}]}"))
                    p3Engine.ApplyCargoJson(cargoDoc.RootElement);
                var goldItem = p3Engine.RawState.CargoInventory.FirstOrDefault(i => i.Name == "gold");
                Assert(p3Engine.RawState.LimpetCount == int.MaxValue &&
                       goldItem is not null && goldItem.Count == 0 && goldItem.Stolen == 0,
                    $"ApplyCargoJson must clamp negative Count/Stolen and saturate LimpetCount (got {p3Engine.RawState.LimpetCount}, gold={goldItem?.Count}/{goldItem?.Stolen}).");

                p3Engine.ApplyJournalLine("{\"event\":\"MissionAccepted\",\"MissionID\":9001,\"Name\":\"Mission_Massacre\",\"Faction\":\"Alpha\",\"TargetFaction\":\"Beta\",\"KillCount\":2000000000}");
                p3Engine.ApplyJournalLine("{\"event\":\"MissionAccepted\",\"MissionID\":9002,\"Name\":\"Mission_Massacre\",\"Faction\":\"Alpha\",\"TargetFaction\":\"Beta\",\"KillCount\":2000000000}");
                p3Engine.FlushPendingJournalBatch();
                var mStack = p3Engine.RawState.MassacreStacks.FirstOrDefault(s => s.IssuingFaction == "Alpha");
                Assert(mStack is not null && mStack.RequiredKills == int.MaxValue,
                    $"MassacreStacks.RequiredKills must saturate to int.MaxValue (got {mStack?.RequiredKills}).");

                string idxTmpDir = Path.Combine(Path.GetTempPath(), $"hudnopy-b2p4-{Guid.NewGuid():N}");
                Directory.CreateDirectory(idxTmpDir);
                try
                {
                    using var idxStore = new HUDnopy.Storage.Indexing.JournalIndexStore(Path.Combine(idxTmpDir, "idx.db"));
                    var emptyLookup = idxStore.TryGetEntries([null!, ""]);
                    Assert(emptyLookup.Count == 0, "JournalIndexStore.TryGetEntries must handle null/empty keys without throwing.");
                }
                finally
                {
                    try { Directory.Delete(idxTmpDir, recursive: true); } catch { }
                }
            }
            finally
            {
                CarrierJournal.Reset();
            }

            string repoRootB2P3 = FindRepoRoot();
            string recP3Src = ReadRepoPathCached(Path.Combine(repoRootB2P3, "HUDnopy.Core", "Services", "Telemetry", "FlightRecorderService.cs"));
            Assert(!recP3Src.Contains("else if (commit && !string.IsNullOrEmpty(finalPath) && File.Exists(finalPath))", StringComparison.Ordinal),
                "FlightRecorderService.CleanupRecordingStreams must not report false-positive success from a pre-existing finalPath.");
        }

        // --- 31. v1.3.1 Block 3 pass-1 bug-fix regression checks ---
        {
            string repoRootB3P1 = FindRepoRoot();
            string soundSrcB3 = ReadRepoPathCached(Path.Combine(repoRootB3P1, "HUDnopy.Core", "Audio", "AlertSoundService.cs"));
            string helperSrcB3 = ReadRepoPathCached(Path.Combine(repoRootB3P1, "HUDnopy.Core", "Audio", "AudioPlaybackHelper.cs"));
            string piperSrcB3 = ReadRepoPathCached(Path.Combine(repoRootB3P1, "HUDnopy.Core", "Audio", "PiperTtsService.cs"));
            string whisperSrcB3 = ReadRepoPathCached(Path.Combine(repoRootB3P1, "HUDnopy.Core", "Audio", "WhisperSttService.cs"));
            string radioSrcB3 = ReadRepoPathCached(Path.Combine(repoRootB3P1, "HUDnopy.Core", "Audio", "CockpitRadioService.cs"));
            string alertRulesSrcB3 = ReadRepoPathCached(Path.Combine(repoRootB3P1, "HUDnopy.Core", "Services", "Alerts", "AlertService.JournalRules.cs"));

            Assert(!soundSrcB3.Contains("IsReparsePointPath", StringComparison.Ordinal) &&
                   !helperSrcB3.Contains("IsReparsePointPath", StringComparison.Ordinal) &&
                   !piperSrcB3.Contains("IsReparsePointPath", StringComparison.Ordinal) &&
                   !whisperSrcB3.Contains("IsReparsePointPath", StringComparison.Ordinal),
                "Block 3 audio services must use full-ancestor HasReparsePointInPath with zero leaf-only IsReparsePointPath calls.");

            Assert(piperSrcB3.Contains("HasReparsePointInPath(linkParent)", StringComparison.Ordinal) &&
                   piperSrcB3.Contains("local.Flush(flushToDisk: true);", StringComparison.Ordinal) &&
                   whisperSrcB3.Contains("dst.Flush(flushToDisk: true);", StringComparison.Ordinal),
                "PiperTtsService and WhisperSttService must guard symlink parents and flush downloaded binaries to disk before atomic moves.");

            Assert(alertRulesSrcB3.Contains("TryGetJournalInt64(gameEvent.Data, \"MissionID\"", StringComparison.Ordinal) &&
                   alertRulesSrcB3.Contains("TryGetJournalInt32(gameEvent.Data, \"LandingPad\"", StringComparison.Ordinal) &&
                   alertRulesSrcB3.Contains("TryGetJournalInt32(gameEvent.Data, \"Count\"", StringComparison.Ordinal) &&
                   alertRulesSrcB3.Contains("Math.Max(0, c)", StringComparison.Ordinal) &&
                   alertRulesSrcB3.Contains("TryGetJournalInt32(goal, \"CGID\"", StringComparison.Ordinal) &&
                   alertRulesSrcB3.Contains("TryGetJournalInt64(goal, \"PlayerContribution\"", StringComparison.Ordinal) &&
                   alertRulesSrcB3.Contains("TryGetJournalInt32(goal, \"PlayerPercentileBand\"", StringComparison.Ordinal),
                "AlertService.JournalRules must parse exact integer Journal IDs/counts without lossy double conversion.");

            Assert(radioSrcB3.Contains("if (!isAutoContext && !isReconnect)", StringComparison.Ordinal),
                "CockpitRadioService.PlayCoreAsync must not overwrite RadioLastStationId during Auto-DJ switches or reconnects.");

            // Behavioral regression: MissionRedirected with 64-bit MissionID > 2^53 must preserve precision and match PassengerManifest.
            string b3Tmp = Path.Combine(Path.GetTempPath(), $"hudnopy-b3p1-{Guid.NewGuid():N}");
            Directory.CreateDirectory(b3Tmp);
            try
            {
                var b3Cfg = CreateIsolatedConfig(b3Tmp, "b3p1-cfg.json");
                var b3Hub = new GameEventHub();
                var b3Bindings = new BindingsService(b3Cfg);
                var b3Input = new InputSimulatorService(b3Bindings, b3Cfg);
                using var b3Watcher = new EliteFileWatcherService(b3Cfg, b3Input, b3Hub);
                using var b3Alerts = new AlertService(b3Cfg, b3Watcher, b3Hub);

                var b3Raised = new List<AlertNotification>();
                b3Alerts.AlertRaised += n => b3Raised.Add(n);

                b3Watcher.ApplyCapiEnrichment(s =>
                {
                    s.PassengerManifest =
                    [
                        new PassengerItem
                        {
                            MissionId = "9007199254740995",
                            Vip = true,
                            Count = 1
                        }
                    ];
                });

                using var redirDoc = JsonDocument.Parse("{\"event\":\"MissionRedirected\",\"MissionID\":9007199254740995,\"NewDestinationStation\":\"Jameson Memorial\"}");
                b3Hub.Publish(new GameJournalEvent("MissionRedirected", DateTimeOffset.UtcNow, redirDoc.RootElement.Clone(), IsHistorical: false));
                Assert(b3Raised.Any(a => a.AlertId == "passenger-alert"),
                    "MissionRedirected must match 64-bit MissionID > 2^53 against PassengerManifest and raise 'passenger-alert'.");
            }
            finally
            {
                try { Directory.Delete(b3Tmp, recursive: true); } catch { }
            }
        }

        // --- 32. v1.3.1 Block 3 pass-2 bug-fix regression checks ---
        {
            string repoRootB3P2 = FindRepoRoot();
            string helperSrcB3P2 = ReadRepoPathCached(Path.Combine(repoRootB3P2, "HUDnopy.Core", "Audio", "AudioPlaybackHelper.cs"));
            string piperSrcB3P2 = ReadRepoPathCached(Path.Combine(repoRootB3P2, "HUDnopy.Core", "Audio", "PiperTtsService.cs"));
            string speechSrcB3P2 = ReadRepoPathCached(Path.Combine(repoRootB3P2, "HUDnopy.Core", "Audio", "AlertSpeechService.cs"));
            string alertFacSrcB3P2 = ReadRepoPathCached(Path.Combine(repoRootB3P2, "HUDnopy.Core", "Services", "Alerts", "AlertService.JournalFactories.cs"));
            string alertRulesSrcB3P2 = ReadRepoPathCached(Path.Combine(repoRootB3P2, "HUDnopy.Core", "Services", "Alerts", "AlertService.JournalRules.cs"));

            Assert(helperSrcB3P2.Contains("HasReparsePointInPath(zipPath)", StringComparison.Ordinal) &&
                   helperSrcB3P2.Contains("HasReparsePointInPath(destPath)", StringComparison.Ordinal),
                "AudioPlaybackHelper.ExtractZipSafely must guard zipPath and directory entry destPath against reparse points.");

            Assert(piperSrcB3P2.Contains("HasReparsePointInPath(VoicesDirectory)", StringComparison.Ordinal) &&
                   piperSrcB3P2.Contains("!JournalEventHelpers.IsFileInfoReparsePoint(onnxInfo)", StringComparison.Ordinal) &&
                   piperSrcB3P2.Contains("!JournalEventHelpers.IsFileInfoReparsePoint(jsonInfo)", StringComparison.Ordinal) &&
                   piperSrcB3P2.Contains("HasReparsePointInPath(targetPath)", StringComparison.Ordinal) &&
                   piperSrcB3P2.Contains("HasReparsePointInPath(linkPath)", StringComparison.Ordinal),
                "PiperTtsService must reject reparse points in IsVoiceInstalled and ExtractTarGzSafely directory/symlink paths.");

            Assert(speechSrcB3P2.Contains("preSynthTask = request.PreSynthesizedWavTask;", StringComparison.Ordinal),
                "AlertSpeechService.SpeakSingleAsync must read PreSynthesizedWavTask under _queueLock.");

            Assert(alertFacSrcB3P2.Contains("TryGetJournalInt32(sig, \"Count\"", StringComparison.Ordinal) &&
                   alertFacSrcB3P2.Contains("TryGetJournalInt32(data, \"BodyCount\"", StringComparison.Ordinal) &&
                   alertFacSrcB3P2.Contains("TryGetJournalInt32(data, \"Body\"", StringComparison.Ordinal),
                "AlertService.JournalFactories must parse integer signal/body counts and IDs via TryGetJournalInt32.");

            Assert(alertRulesSrcB3P2.Contains("TryGetJournalInt32(data, rankField", StringComparison.Ordinal) &&
                   alertRulesSrcB3P2.Contains("30.0 * 86400.0", StringComparison.Ordinal),
                "AlertService.JournalRules must parse Promotion rank via TryGetJournalInt32 and bound TransferTime.");

            // Behavioral regressions in isolated temp directory
            string b3P2Tmp = Path.Combine(Path.GetTempPath(), $"hudnopy-b3p2-{Guid.NewGuid():N}");
            Directory.CreateDirectory(b3P2Tmp);
            try
            {
                var p2Cfg = CreateIsolatedConfig(b3P2Tmp, "b3p2-cfg.json");
                p2Cfg.Current.RadioLastStationId = "sidewinder";
                using (var p2Radio = new CockpitRadioService(p2Cfg))
                {
                    p2Radio.SetPlayingForTests(true, "sidewinder", "locked");
                    bool changed = p2Radio.SelectStation("lave");
                    Assert(!changed &&
                           p2Cfg.Current.RadioLastStationId == "sidewinder" &&
                           p2Radio.GetStatus().StationId == "sidewinder",
                        "CockpitRadioService.SelectStation must return false without mutating station or RadioLastStationId when playing.");
                }

                var p2Hub = new GameEventHub();
                var p2Bindings = new BindingsService(p2Cfg);
                var p2Input = new InputSimulatorService(p2Bindings, p2Cfg);
                using var p2Watcher = new EliteFileWatcherService(p2Cfg, p2Input, p2Hub);
                using var p2Alerts = new AlertService(p2Cfg, p2Watcher, p2Hub);

                var p2Raised = new List<AlertNotification>();
                p2Alerts.AlertRaised += n => p2Raised.Add(n);

                using var transferDoc = JsonDocument.Parse("{\"event\":\"ShipyardTransfer\",\"ShipType\":\"Asp\",\"TransferTime\":1e20}");
                p2Hub.Publish(new GameJournalEvent("ShipyardTransfer", DateTimeOffset.UtcNow, transferDoc.RootElement.Clone(), IsHistorical: false));

                using var bioDoc = JsonDocument.Parse("{\"event\":\"FSSBodySignals\",\"BodyName\":\"Sol A 1\",\"Signals\":[{\"Type\":\"$SAA_SignalType_Biological;\",\"Count\":9999999999999}]}");
                p2Hub.Publish(new GameJournalEvent("FSSBodySignals", DateTimeOffset.UtcNow, bioDoc.RootElement.Clone(), IsHistorical: false));

                Assert(!p2Raised.Any(a => a.AlertId == "high-value-body"),
                    "FSSBodySignals with overflowing Count > int.MaxValue must not emit a negative/wrapped high-value-body alert.");
            }
            finally
            {
                try { Directory.Delete(b3P2Tmp, recursive: true); } catch { }
            }
        }

        // --- 33. v1.3.1 Block 4 pass-1 bug-fix regression checks ---
        {
            string repoRootB4P1 = FindRepoRoot();
            string aiActionsSrc = ReadRepoPathCached(Path.Combine(repoRootB4P1, "HUDnopy.Core", "Services", "AiCopilot", "AiCopilotService.Actions.cs"));
            string aiMainSrc = ReadRepoPathCached(Path.Combine(repoRootB4P1, "HUDnopy.Core", "Services", "AiCopilot", "AiCopilotService.cs"));
            string visionSrc = ReadRepoPathCached(Path.Combine(repoRootB4P1, "HUDnopy.Core", "Services", "AiCopilot", "SpecializedVisionService.cs"));

            Assert(aiActionsSrc.Contains("edsmCt = _timerCts.Token;", StringComparison.Ordinal) &&
                   aiActionsSrc.Contains("SetEdsmSystemCommentAsync(sys, param, edsmCt)", StringComparison.Ordinal),
                "AiCopilotService.Actions NOTE handler must use service-lifetime _timerCts.Token for fire-and-forget EDSM sync.");
            Assert(aiMainSrc.Contains("lock (ConfigService.StateSyncRoot)\r\n                        eval = MiningProspectorEvaluator.Evaluate(data, cfg);", StringComparison.Ordinal) ||
                   aiMainSrc.Contains("lock (ConfigService.StateSyncRoot)\n                        eval = MiningProspectorEvaluator.Evaluate(data, cfg);", StringComparison.Ordinal),
                "AiCopilotService ProspectedAsteroid handler must lock ConfigService.StateSyncRoot around MiningProspectorEvaluator.Evaluate.");
            Assert(visionSrc.Contains("rounded < 9223372036854775808.0", StringComparison.Ordinal) &&
                   visionSrc.Contains("char.IsHighSurrogate(value[take - 1])", StringComparison.Ordinal),
                "SpecializedVisionService must reject IEEE-754 >= 2^63 floating-point prices without wraparound and avoid splitting UTF-16 surrogate pairs.");

            // Behavioral: SpecializedVisionService.ParsePioneerResponse (2^63 overflow rejection + surrogate-safe truncation)
            var visState = new ShipState { CurrentSystem = "Sol", StationName = "Abraham Lincoln" };
            string emojiName = new string('A', 119) + "🚀";
            string pioneerJson = "{\"shopKind\":\"pioneer\",\"items\":[{\"itemName\":\"" + emojiName + "\",\"grade\":3,\"priceCredits\":9223372036854775808}]}";
            var pioneerRes = SpecializedVisionService.ParsePioneerResponse(pioneerJson, visState);
            Assert(pioneerRes.Items.Count == 1 &&
                   pioneerRes.Items[0].PriceCredits == 0 &&
                   !char.IsHighSurrogate(pioneerRes.Items[0].ItemName[^1]),
                $"ParsePioneerResponse must reject 2^63 priceCredits as 0 and preserve UTF-16 surrogate pairs (got price={pioneerRes.Items.FirstOrDefault()?.PriceCredits}, len={pioneerRes.Items.FirstOrDefault()?.ItemName.Length}).");

            // Behavioral: Overflow-proof reports and pre-canceled screen vision
            string b4P1Tmp = Path.Combine(Path.GetTempPath(), $"hudnopy-b4p1-{Guid.NewGuid():N}");
            Directory.CreateDirectory(b4P1Tmp);
            try
            {
                var p1Cfg = CreateIsolatedConfig(b4P1Tmp, "b4p1-cfg.json");
                p1Cfg.Current.EnableAiCopilot = true;
                var p1Hub = new GameEventHub();
                var p1Bindings = new BindingsService(p1Cfg);
                var p1Input = new InputSimulatorService(p1Bindings, p1Cfg);
                using var p1Watcher = new EliteFileWatcherService(p1Cfg, p1Input, p1Hub);
                using var p1Spansh = new SpanshSystemDataService(p1Cfg, p1Watcher);
                using var p1Comm = new CommunitySyncService(p1Cfg, p1Watcher, p1Hub);
                using var p1Galnet = new GalnetService();
                using var p1Galaxy = new GalaxyStatusService(autoStart: false);
                using var p1Alerts = new AlertService(p1Cfg, p1Watcher, p1Hub);
                using var p1Piper = new PiperTtsService();
                using var p1Speech = new AlertSpeechService(p1Alerts, p1Cfg, p1Piper);
                using var p1Provider = new HUDnopy.Services.AiCopilot.HttpAiProviderClient();
                using var p1Copilot = new AiCopilotService(p1Cfg, p1Watcher, p1Bindings, p1Input, p1Spansh, p1Comm, p1Galnet, p1Galaxy, p1Speech, p1Hub, alertService: p1Alerts);

                var overflowState = new ShipState
                {
                    CurrentSystem = "Sol",
                    StationName = "Jameson Memorial",
                    CargoCapacity = 100,
                    CargoUsed = 100,
                    Market = new MarketSnapshot
                    {
                        StationName = "Jameson Memorial",
                        Items = [new MarketCommodityItem { Name = "gold", DisplayName = "Gold", SellPrice = long.MaxValue / 2, MeanPrice = 1000 }]
                    },
                    CargoInventory = [new CargoItem { Name = "gold", DisplayName = "Gold", Count = 10 }],
                    ActiveMissions =
                    [
                        new MissionItem { Id = "1", Name = "M1", Reward = long.MaxValue - 5 },
                        new MissionItem { Id = "2", Name = "M2", Reward = 1000 }
                    ],
                    Colonisation = new ColonisationSnapshot
                    {
                        Resources =
                        [
                            new ColonisationResourceItem { Name = "steel", DisplayName = "Steel", RequiredAmount = long.MaxValue - 10, ProvidedAmount = 0 },
                            new ColonisationResourceItem { Name = "titanium", DisplayName = "Titanium", RequiredAmount = long.MaxValue - 10, ProvidedAmount = 0 }
                        ]
                    },
                    CarrierCargo =
                    [
                        new CarrierCargoItem { Commodity = "Tritium", Quantity = int.MaxValue },
                        new CarrierCargoItem { Commodity = "Gold", Quantity = 100 }
                    ]
                };

                var p1Exec = new HUDnopy.Services.AiCopilot.AiQueryExecutor(
                    p1Cfg, p1Watcher, p1Spansh, p1Comm, p1Galaxy, p1Provider,
                    null, null, null, null, null, p1Alerts, () => null, () => null, () => null, _ => { });
                var p1Proposals = new HUDnopy.Services.AiCopilot.AiConfigProposalManager(
                    p1Cfg, p1Watcher, p1Speech, null, null, () => null, () => { });
                var p1PromptBuilder = new HUDnopy.Services.AiCopilot.AiPromptBuilder(
                    p1Bindings, p1Galnet, p1Galaxy, p1Exec, p1Proposals, () => null);

                string profitOut = p1Exec.QueryCargoProfitReport(overflowState);
                string rewardsOut = p1Exec.QueryMissionsReport("rewards", overflowState);
                string colOut = p1Exec.QueryOperationalReport("colonisation", overflowState);
                string cargoOut = p1Exec.QueryFleetReport("cargo", overflowState);
                string sysPromptOut = p1PromptBuilder.BuildSystemPrompt(p1Cfg.Current, overflowState, "colonizacion y estado");

                Assert(!profitOut.Contains("+-", StringComparison.Ordinal) &&
                       !rewardsOut.Contains(": -", StringComparison.Ordinal) &&
                       !colOut.Contains(": -", StringComparison.Ordinal) &&
                       !cargoOut.Contains("(-", StringComparison.Ordinal) &&
                       sysPromptOut.Contains("colonisationRemTons", StringComparison.Ordinal),
                    "Block 4 query/prompt builders must saturate extreme credit/quantity values without OverflowException or negative wraparound.");

                var preCanceled = new System.Threading.CancellationToken(canceled: true);
                var (visionOk, visionReply) = await p1Copilot.AskWithScreenVisionAsync("look", externalCt: preCanceled);
                Assert(!visionOk && visionReply == "",
                    "AskWithScreenVisionAsync must return (false, \"\") immediately when externalCt is already canceled.");

                // Block 4 Pass-2: bounded O(1) BGS tick calculation & NaN-safe route distance sum
                string aiExecSrc = ReadRepoPathCached(Path.Combine(repoRootB4P1, "HUDnopy.Core", "Services", "AiCopilot", "AiQueryExecutor.cs"));
                Assert(!aiExecSrc.Contains("while (nextTick <= nowUtc)", StringComparison.Ordinal) &&
                       aiExecSrc.Contains("double.IsFinite(w.StepDistanceLy)", StringComparison.Ordinal),
                    "AiQueryExecutor must avoid unbounded BGS tick loops and filter non-finite StepDistanceLy values.");

                var routeNanState = new ShipState
                {
                    NavRoute =
                    [
                        new RouteWaypoint { StarSystem = "Sol", StepDistanceLy = double.NaN },
                        new RouteWaypoint { StarSystem = "Lave", StepDistanceLy = 12.5 }
                    ]
                };
                string routeOut = p1Exec.QueryExplorationReport("route", routeNanState);
                Assert(!routeOut.Contains("NaN", StringComparison.OrdinalIgnoreCase),
                    $"QueryExplorationReport(\"route\") must ignore non-finite StepDistanceLy (got '{routeOut}').");
            }
            finally
            {
                try { Directory.Delete(b4P1Tmp, recursive: true); } catch { }
            }
        }

        // --- 34. v1.3.1 Block 5 pass-1 bug-fix regression checks ---
        {
            string repoRootB5P1 = FindRepoRoot();
            string fieldNotesSrc = ReadRepoPathCached(Path.Combine(repoRootB5P1, "HUDnopy.Core", "Services", "Exploration", "FieldNotesService.cs"));
            string buckyballSrc = ReadRepoPathCached(Path.Combine(repoRootB5P1, "HUDnopy.Core", "Services", "Exploration", "BuckyballTimerService.cs"));
            string shotMgrSrc = ReadRepoPathCached(Path.Combine(repoRootB5P1, "HUDnopy.Core", "Services", "Exploration", "ScreenshotManagerService.cs"));

            Assert(fieldNotesSrc.Contains("else if (isInitialAdoption && newRepo is not null && _notes.Count > 0)", StringComparison.Ordinal) &&
                   buckyballSrc.Contains("else if (isInitialAdoption && newRepo is not null && _personalBests.Count > 0)", StringComparison.Ordinal),
                "FieldNotesService and BuckyballTimerService must require newRepo is not null during initial adoption so failed SQLite opens clear prior in-memory state.");
            Assert(shotMgrSrc.Contains("!JournalEventHelpers.HasReparsePointInPath(sourcePath))", StringComparison.Ordinal),
                "ScreenshotManagerService must recheck HasReparsePointInPath(sourcePath) before deleting the original BMP.");

            string b5P1Tmp = Path.Combine(Path.GetTempPath(), $"hudnopy-b5p1-{Guid.NewGuid():N}");
            string emptyShotsDir = Path.Combine(b5P1Tmp, "empty-shots");
            string journalDir = Path.Combine(b5P1Tmp, "journals");
            Directory.CreateDirectory(emptyShotsDir);
            Directory.CreateDirectory(journalDir);
            try
            {
                string logPath = Path.Combine(journalDir, "Journal.2026-12-29T000000.01.log");
                File.WriteAllText(logPath,
                    "{\"timestamp\":\"9999-12-31T23:59:59Z\",\"event\":\"Fileheader\",\"part\":1,\"language\":\"English/UK\"}\n" +
                    "{\"timestamp\":\"9999-12-31T23:59:59Z\",\"event\":\"Location\",\"StarSystem\":\"Sol\"}\n");

                var b5Cfg = CreateIsolatedConfig(b5P1Tmp, "b5p1-cfg.json");
                b5Cfg.Current.JournalFolderPath = journalDir;
                b5Cfg.Current.ScreenshotSourceFolder = emptyShotsDir;
                b5Cfg.Current.ScreenshotOutputFolder = emptyShotsDir;
                var b5Hub = new GameEventHub();
                var b5Bindings = new BindingsService(b5Cfg);
                var b5Input = new InputSimulatorService(b5Bindings, b5Cfg);
                using var b5Watcher = new EliteFileWatcherService(b5Cfg, b5Input, b5Hub);
                var countingRenderer = new CountingDiscoveryCardRenderer();
                using var b5ShotMgr = new ScreenshotManagerService(b5Cfg, b5Watcher, b5Hub, discoveryCardRenderer: countingRenderer);

                // 1) Missing source screenshot returns early without invoking renderer or creating DiscoveryCards
                var cardRes = await b5ShotMgr.GenerateDiscoveryCardAsync(sourceImagePath: null);
                Assert(!cardRes.Success &&
                       cardRes.Message == "No source screenshot found yet." &&
                       countingRenderer.Calls == 0 &&
                       !Directory.Exists(Path.Combine(emptyShotsDir, "DiscoveryCards")),
                    $"GenerateDiscoveryCardAsync must abort when no source image exists (ok={cardRes.Success}, msg='{cardRes.Message}', calls={countingRenderer.Calls}).");

                // 2) ExpeditionAnalyticsService propagates OperationCanceledException during FID filtering
                var preCanceled = new CancellationToken(canceled: true);
                bool analyzeCanceled = false;
                try { await ExpeditionAnalyticsService.AnalyzeFolderAsync(journalDir, 10, preCanceled, commanderFidFilter: "F123456"); }
                catch (OperationCanceledException) { analyzeCanceled = true; }
                bool queryCanceled = false;
                try { await ExpeditionAnalyticsService.QueryLogbookAsync(journalDir, "Sol", 10, preCanceled, commanderFidFilter: "F123456"); }
                catch (OperationCanceledException) { queryCanceled = true; }
                bool trophyCanceled = false;
                try { await ExpeditionAnalyticsService.AnalyzeTrophiesAndHeatmapAsync(journalDir, 10, preCanceled, commanderFidFilter: "F123456"); }
                catch (OperationCanceledException) { trophyCanceled = true; }
                Assert(analyzeCanceled && queryCanceled && trophyCanceled,
                    $"ExpeditionAnalyticsService must propagate OperationCanceledException (analyze={analyzeCanceled}, query={queryCanceled}, trophy={trophyCanceled}).");

                // 3) CommanderLogbookService handles extreme 9999-12-31T23:59:59Z timestamps without AddMinutes overflow
                var logbookSvc = new CommanderLogbookService(b5Cfg, b5Watcher, aiCopilot: null, screenshotManager: b5ShotMgr, storageDirectoryOverride: Path.Combine(b5P1Tmp, "logbook"));
                var logRes = await logbookSvc.GenerateEntryAsync(scope: "session", useAiNarrative: false);
                Assert(logRes.Success && logRes.Entry is not null,
                    $"CommanderLogbookService must handle DateTimeOffset.MaxValue-adjacent timestamps without throwing (ok={logRes.Success}, msg='{logRes.Message}').");

                // 4) Block 5 Pass-2: CodexTrackerService chronological scan order (newest journal wins ties)
                string codexSrc = ReadRepoPathCached(Path.Combine(repoRootB5P1, "HUDnopy.Core", "Services", "Exploration", "CodexTrackerService.cs"));
                Assert(!codexSrc.Contains("refs.Reverse();", StringComparison.Ordinal),
                    "CodexTrackerService must not call discarded Enumerable.Reverse(refs) on IReadOnlyList.");
                Assert(shotMgrSrc.Contains("catch (ObjectDisposedException)", StringComparison.Ordinal) &&
                       shotMgrSrc.Contains("lock (_historyLock)\r\n                    {\r\n                        if (uploadTask is not null)", StringComparison.Ordinal) ||
                       (shotMgrSrc.Contains("catch (ObjectDisposedException)", StringComparison.Ordinal) &&
                        shotMgrSrc.Contains("lock (_historyLock)\n                    {\n                        if (uploadTask is not null)", StringComparison.Ordinal)),
                    "ScreenshotManagerService must catch ObjectDisposedException around CreateLinkedTokenSource and check uploadTask under _historyLock.");

                string codexJournalDir = Path.Combine(b5P1Tmp, "codex-journals");
                Directory.CreateDirectory(codexJournalDir);
                string oldCodexLog = Path.Combine(codexJournalDir, "Journal.2026-12-28T000000.01.log");
                string newCodexLog = Path.Combine(codexJournalDir, "Journal.2026-12-29T000000.01.log");
                File.WriteAllText(oldCodexLog,
                    "{\"event\":\"CodexEntry\",\"Region\":\"$Codex_RegionName_1;\",\"Name\":\"TestEntry\",\"System\":\"OldSys\"}\n");
                File.WriteAllText(newCodexLog,
                    "{\"event\":\"CodexEntry\",\"Region\":\"$Codex_RegionName_2;\",\"Name\":\"TestEntry\",\"System\":\"NewSys\"}\n");
                File.SetLastWriteTimeUtc(oldCodexLog, new DateTime(2026, 12, 28, 0, 0, 0, DateTimeKind.Utc));
                File.SetLastWriteTimeUtc(newCodexLog, new DateTime(2026, 12, 29, 0, 0, 0, DateTimeKind.Utc));

                using var codexSvc = new CodexTrackerService(Path.Combine(b5P1Tmp, "codex"), b5Watcher, b5Hub);
                var codexSnap = await codexSvc.ScanHistoricalCodexAsync(codexJournalDir, commanderFid: null);
                string expectedRegion = GalacticCodexCatalog.All42Regions[1];
                Assert(string.Equals(codexSnap.CurrentRegion, expectedRegion, StringComparison.OrdinalIgnoreCase),
                    $"CodexTrackerService must iterate journals oldest-to-newest so newest journal wins ties (got '{codexSnap.CurrentRegion}', expected '{expectedRegion}').");

                // 5) Block 5 Pass-2: BuckyballTimerService resets _lastRecordedTimestampUtc on auto-start FSDJump
                using var buckySvc = new BuckyballTimerService(Path.Combine(b5P1Tmp, "bucky"), b5Watcher, b5Hub);
                var buckyT0 = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
                buckySvc.StartManualRun(nowOverride: buckyT0.AddMinutes(10));
                buckySvc.ResetRun();
                using var jumpDoc = JsonDocument.Parse("{\"event\":\"FSDJump\",\"StarSystem\":\"Lave\",\"StarClass\":\"K\"}");
                b5Hub.Publish(new GameJournalEvent("FSDJump", buckyT0, jumpDoc.RootElement.Clone(), IsHistorical: false));
                var buckySnap = buckySvc.GetSnapshot(nowOverride: buckyT0.AddSeconds(5));
                Assert(buckySnap.ElapsedRunSeconds <= 6.0,
                    $"BuckyballTimerService must reset _lastRecordedTimestampUtc when auto-starting on FSDJump (got {buckySnap.ElapsedRunSeconds}s).");
            }
            finally
            {
                try { Directory.Delete(b5P1Tmp, recursive: true); } catch { }
            }
        }

        // --- 35. v1.3.1 Block 6 pass-1 bug-fix regression checks ---
        {
            string repoRootB6P1 = FindRepoRoot();
            string capiSrc = ReadRepoPathCached(Path.Combine(repoRootB6P1, "HUDnopy.Core", "Services", "Integrations", "FrontierCapiService.cs"));
            string ravenSrc = ReadRepoPathCached(Path.Combine(repoRootB6P1, "HUDnopy.Core", "Services", "Integrations", "RavenColonialService.cs"));
            string spanshSysSrc = ReadRepoPathCached(Path.Combine(repoRootB6P1, "HUDnopy.Core", "Services", "Integrations", "SpanshSystemDataService.cs"));
            string spanshFacSrc = ReadRepoPathCached(Path.Combine(repoRootB6P1, "HUDnopy.Core", "Services", "Integrations", "SpanshFactionsDumpService.cs"));

            Assert(capiSrc.Contains("DateTimeOffset.UtcNow.AddMinutes(2) < currentTokens.ExpiresAtUtc", StringComparison.Ordinal) &&
                   capiSrc.Contains("DateTimeOffset.UtcNow.AddMinutes(2) < lockedTokens.ExpiresAtUtc", StringComparison.Ordinal) &&
                   !capiSrc.Contains(".ExpiresAtUtc.AddMinutes(-2)", StringComparison.Ordinal),
                "FrontierCapiService must add 2m to UtcNow instead of subtracting from ExpiresAtUtc to avoid ArgumentOutOfRangeException.");
            Assert(ravenSrc.Contains("JournalEventHelpers.SaturatingAdd", StringComparison.Ordinal) &&
                   ravenSrc.Contains("!_lifetimeToken.IsCancellationRequested", StringComparison.Ordinal) &&
                   !ravenSrc.Contains("cargo.Values.Sum()", StringComparison.Ordinal),
                "RavenColonialService must saturate cargo sums and report timeouts distinctly from disposal.");
            Assert(spanshSysSrc.Contains("!JournalEventHelpers.HasReparsePointInPath(_systemsCacheDir) && Directory.Exists(_systemsCacheDir)", StringComparison.Ordinal) &&
                   spanshSysSrc.Contains("fileStream.Flush(flushToDisk: true);", StringComparison.Ordinal),
                "SpanshSystemDataService must guard GetCacheStats with HasReparsePointInPath and flush fallback cache files to disk.");
            Assert(spanshFacSrc.Contains("cooldownUntilTicks: Interlocked.Read(ref _cooldownUntilTicks)", StringComparison.Ordinal) &&
                   spanshFacSrc.Contains("fs.Flush(flushToDisk: true);", StringComparison.Ordinal) &&
                   spanshFacSrc.Contains("mfs.Flush(flushToDisk: true);", StringComparison.Ordinal),
                "SpanshFactionsDumpService must expose Retry-After cooldown in GetDownloadCooldownSeconds and flush fallback index files to disk.");

            // Behavioral 1: FrontierCapiService.SummarizeJournalLines ignores negative credits and saturates overflow
            string capiLog =
                "{\"event\":\"MissionCompleted\",\"Reward\":-5000}\n" +
                "{\"event\":\"RedeemVoucher\",\"Amount\":9223372036854775800}\n" +
                "{\"event\":\"SellExplorationData\",\"TotalEarnings\":5000}\n" +
                "{\"event\":\"SellOrganicData\",\"TotalEarnings\":-999}\n";
            var (capiLines, capiSummary) = FrontierCapiService.SummarizeJournalLines(capiLog, new DateTime(2026, 12, 29, 0, 0, 0, DateTimeKind.Utc));
            Assert(capiLines == 4 && capiSummary.Contains($"{long.MaxValue:N0} CR", StringComparison.Ordinal),
                $"SummarizeJournalLines must clamp negative credits and saturate overflow (got '{capiSummary}').");

            // Behavioral 2: MobilePushNotificationService continues to Telegram when ntfy throws TaskCanceledException (HTTP timeout)
            string b6Tmp = Path.Combine(Path.GetTempPath(), $"hudnopy-b6p1-{Guid.NewGuid():N}");
            Directory.CreateDirectory(b6Tmp);
            var prevFactory = HttpClientHeaderDefaults.TestHttpHandlerFactory;
            bool telegramCalled = false;
            try
            {
                HttpClientHeaderDefaults.TestHttpHandlerFactory = () => new CallbackTestHttpHandler((req, _) =>
                {
                    string host = req.RequestUri?.Host ?? "";
                    if (host.Equals("ntfy.sh", StringComparison.OrdinalIgnoreCase))
                        throw new TaskCanceledException("Simulated HTTP timeout");
                    if (host.Equals("api.telegram.org", StringComparison.OrdinalIgnoreCase))
                    {
                        telegramCalled = true;
                        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                        {
                            Content = new StringContent("{\"ok\":true}", System.Text.Encoding.UTF8, "application/json")
                        });
                    }
                    return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
                });

                var b6Cfg = CreateIsolatedConfig(b6Tmp, "b6p1-cfg.json");
                b6Cfg.Current.EnableMobilePush = true;
                b6Cfg.Current.PushNtfyUrl = "https://ntfy.sh/hudnopy-test-timeout";
                b6Cfg.Current.PushTelegramBotToken = "123456:ABCDEFGHIJKLMNOPQRSTUVWXYZ1234";
                b6Cfg.Current.PushTelegramChatId = "123456";
                var b6Hub = new GameEventHub();
                var b6Bindings = new BindingsService(b6Cfg);
                var b6Input = new InputSimulatorService(b6Bindings, b6Cfg);
                using var b6Watcher = new EliteFileWatcherService(b6Cfg, b6Input, b6Hub);
                using var b6Push = new HUDnopy.Services.Integrations.MobilePushNotificationService(b6Cfg, b6Watcher, b6Hub);

                var (pushOk, pushMsg) = await b6Push.SendPushAsync("Test", "Timeout isolation");
                Assert(!pushOk &&
                       telegramCalled &&
                       pushMsg.Contains("Telegram OK", StringComparison.Ordinal) &&
                       !pushMsg.Contains("disposed", StringComparison.OrdinalIgnoreCase),
                    $"ntfy timeout must not abort Telegram or falsely report disposed (ok={pushOk}, tg={telegramCalled}, msg='{pushMsg}').");

                // Block 6 Pass-2: SyncCommanderAsync propagates caller cancellation & EdsmSyncClient guards finite distance
                string edsmSrc = ReadRepoPathCached(Path.Combine(repoRootB6P1, "HUDnopy.Core", "Services", "CommunitySync", "EdsmSyncClient.cs"));
                Assert(edsmSrc.Contains("if (double.IsFinite(ly))", StringComparison.Ordinal),
                    "EdsmSyncClient.QuerySystemSummaryAsync must guard Math.Sqrt distance with double.IsFinite.");

                using var b6Comm = new CommunitySyncService(b6Cfg, b6Watcher, b6Hub);
                bool syncCanceled = false;
                try { await b6Comm.SyncCommanderAsync(new CancellationToken(canceled: true)); }
                catch (OperationCanceledException) { syncCanceled = true; }
                Assert(syncCanceled,
                    "CommunitySyncService.SyncCommanderAsync must propagate caller OperationCanceledException.");
            }
            finally
            {
                HttpClientHeaderDefaults.TestHttpHandlerFactory = prevFactory;
                try { Directory.Delete(b6Tmp, recursive: true); } catch { }
            }
        }

        // --- 36. v1.3.1 Block 7 pass-1 bug-fix regression checks ---
        {
            string repoRootB7P1 = FindRepoRoot();

            // Contract checks for WingSync connect timeout, CanopyBreach generation guard, and SwitchCommanderDirectory adoption clearing
            string wingSrc = ReadRepoPathCached(Path.Combine(repoRootB7P1, "HUDnopy.Core", "Services", "TacticalAndSurvival", "WingSyncService.cs"));
            Assert(wingSrc.Contains("Relay connect timed out.", StringComparison.Ordinal) &&
                   wingSrc.Contains("wingStatusTimedOut", StringComparison.Ordinal) &&
                   !wingSrc.Contains("catch (Exception ex) when (ex is not OperationCanceledException)", StringComparison.Ordinal),
                "WingSyncService.RunClientSessionAsync must handle connect-timeout OperationCanceledException and return false to retry.");

            string canopySrc = ReadRepoPathCached(Path.Combine(repoRootB7P1, "HUDnopy.Core", "Services", "TacticalAndSurvival", "CanopyBreachProtocolService.cs"));
            Assert(canopySrc.Contains("private long _generation;", StringComparison.Ordinal) &&
                   canopySrc.Contains("if (gen != _generation || Volatile.Read(ref _disposed) != 0)", StringComparison.Ordinal) &&
                   canopySrc.Contains("Math.Clamp(Math.Ceiling(rawRemaining), 0.0, maxSec)", StringComparison.Ordinal),
                "CanopyBreachProtocolService must guard RefreshNearestRepairStationAsync with _generation and clamp remaining seconds before casting to int.");

            foreach (var relPath in new[]
                     {
                         Path.Combine("HUDnopy.Core", "Services", "Operations", "FleetAndEngineering", "ShipIntegrityService.cs"),
                         Path.Combine("HUDnopy.Core", "Services", "Operations", "Trade", "SmugglingAndRareGoodsService.cs"),
                         Path.Combine("HUDnopy.Core", "Services", "TacticalAndSurvival", "CqcTrackerService.cs"),
                         Path.Combine("HUDnopy.Core", "Services", "TacticalAndSurvival", "NotorietyTrackerService.cs"),
                         Path.Combine("HUDnopy.Core", "Services", "TacticalAndSurvival", "SlfCrewTrackerService.cs"),
                         Path.Combine("HUDnopy.Core", "Services", "Operations", "Mining", "AsteroidRespawnService.cs")
                     })
            {
                string src = ReadRepoPathCached(Path.Combine(repoRootB7P1, relPath));
                Assert(src.Contains("else if (isInitialAdoption && !exists)", StringComparison.Ordinal),
                    $"{Path.GetFileName(relPath)} must clear prior state on corrupt/reparse-point target during isInitialAdoption.");
            }

            foreach (var relPath in new[]
                     {
                         Path.Combine("HUDnopy.Core", "Services", "Operations", "SessionLedgerService.cs"),
                         Path.Combine("HUDnopy.Core", "Services", "TacticalAndSurvival", "CombatPostMortemService.cs"),
                         Path.Combine("HUDnopy.Core", "Services", "TacticalAndSurvival", "TacticalEncounterService.cs")
                     })
            {
                string src = ReadRepoPathCached(Path.Combine(repoRootB7P1, relPath));
                Assert(src.Contains("else if (isInitialAdoption && newRepo is not null)", StringComparison.Ordinal),
                    $"{Path.GetFileName(relPath)} must require newRepo is not null during isInitialAdoption.");
            }

            // Behavioral 1: Powerplay and SAR calendar boundaries do not throw
            var (ppMinStart, ppMinEnd) = PowerplayTacticalService.GetWeeklyCycleBoundsUtc(DateTimeOffset.MinValue);
            Assert(ppMinStart == DateTimeOffset.MinValue && ppMinEnd > ppMinStart,
                "PowerplayTacticalService.GetWeeklyCycleBoundsUtc must saturate at DateTimeOffset.MinValue.");
            var (ppMaxStart, ppMaxEnd) = PowerplayTacticalService.GetWeeklyCycleBoundsUtc(DateTimeOffset.MaxValue);
            Assert(ppMaxEnd == DateTimeOffset.MaxValue && ppMaxStart <= ppMaxEnd,
                "PowerplayTacticalService.GetWeeklyCycleBoundsUtc must saturate at DateTimeOffset.MaxValue.");
            var sarMax = SearchAndRescueService.GetNextThursdayMaintenanceUtc(DateTimeOffset.MaxValue);
            Assert(sarMax == DateTimeOffset.MaxValue,
                "SearchAndRescueService.GetNextThursdayMaintenanceUtc must saturate at DateTimeOffset.MaxValue.");

            // Behavioral 2: CarrierOperationsAnalyticsService handles extreme upkeep, date, and mass/fuel without overflow
            var extremeCarrier = new CarrierState
            {
                Balance = long.MaxValue,
                Cargo = long.MaxValue,
                Fuel = long.MaxValue,
                CrewServices =
                [
                    new CarrierCrewServiceInfo("refuel", "Refuel", true, true, long.MaxValue, 0),
                    new CarrierCrewServiceInfo("repair", "Repair", true, true, long.MaxValue, 0)
                ]
            };
            var extremeUpkeep = CarrierOperationsAnalyticsService.ComputeUpkeepForecast(extremeCarrier, null, 4, DateTimeOffset.MaxValue);
            Assert(extremeUpkeep.HasCarrier &&
                   extremeUpkeep.ServicesWeeklyUpkeep == long.MaxValue &&
                   extremeUpkeep.PotentialWeeklySavingsIfSuspended == long.MaxValue &&
                   extremeUpkeep.TotalWeeklyUpkeep == long.MaxValue &&
                   extremeUpkeep.TritiumPerMaxJumpTons >= 0 &&
                   extremeUpkeep.TritiumCostPerMaxJumpCredits >= 0,
                $"CarrierOperationsAnalyticsService.ComputeUpkeepForecast must saturate extreme values cleanly (total={extremeUpkeep.TotalWeeklyUpkeep}, trit={extremeUpkeep.TritiumPerMaxJumpTons}).");

            string b7Tmp = Path.Combine(Path.GetTempPath(), $"hudnopy-b7p1-{Guid.NewGuid():N}");
            Directory.CreateDirectory(b7Tmp);
            try
            {
                var b7Cfg = CreateIsolatedConfig(b7Tmp, "b7p1-cfg.json");
                var b7Hub = new GameEventHub();
                var b7Bindings = new BindingsService(b7Cfg);
                var b7Input = new InputSimulatorService(b7Bindings, b7Cfg);
                using var b7Watcher = new EliteFileWatcherService(b7Cfg, b7Input, b7Hub);

                // Behavioral 3: AsteroidRespawnService saturates ReadyAtUtc on extreme MinedAtUtc & clears on corrupt adoption
                string arDir = Path.Combine(b7Tmp, "ar-init");
                string arCorruptDir = Path.Combine(b7Tmp, "ar-corrupt");
                Directory.CreateDirectory(arDir);
                Directory.CreateDirectory(arCorruptDir);
                File.WriteAllText(Path.Combine(arDir, AsteroidRespawnService.FileName),
                    "[{\"Id\":\"max1\",\"SystemName\":\"Sol\",\"RingOrBodyName\":\"Sol 1 A\",\"HotspotMineral\":\"Platinum\",\"Mode\":\"core\",\"MinedAtUtc\":\"9999-12-31T23:59:59+00:00\",\"ReadyAtUtc\":\"0001-01-01T00:00:00+00:00\",\"Notes\":\"\"}]");
                using (var arSvc = new AsteroidRespawnService(arDir, () => new ShipState(), b7Hub))
                {
                    var arSnap = arSvc.GetSnapshot(new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero));
                    Assert(arSnap.Entries.Count == 1 && arSnap.Entries[0].ReadyAtUtc == DateTimeOffset.MaxValue,
                        "AsteroidRespawnService must saturate default ReadyAtUtc when MinedAtUtc is DateTimeOffset.MaxValue.");
                    File.WriteAllText(Path.Combine(arCorruptDir, AsteroidRespawnService.FileName), "{corrupt json");
                    arSvc.SwitchCommanderDirectory(arCorruptDir, isInitialAdoption: true);
                    Assert(arSvc.GetSnapshot().Entries.Count == 0,
                        "AsteroidRespawnService must clear prior entries when adopting a directory with a corrupt file.");
                }

                // Behavioral 4: NotorietyTrackerService clamps int.MaxValue delta & clears on corrupt adoption
                string notDir = Path.Combine(b7Tmp, "not-init");
                string notCorruptDir = Path.Combine(b7Tmp, "not-corrupt");
                Directory.CreateDirectory(notDir);
                Directory.CreateDirectory(notCorruptDir);
                using (var notSvc = new NotorietyTrackerService(notDir, b7Watcher, b7Hub))
                {
                    notSvc.SetNotoriety(1);
                    var clampedNot = notSvc.AdjustNotoriety(int.MaxValue);
                    Assert(clampedNot.NotorietyLevel == NotorietyTrackerService.MaxNotoriety,
                        $"NotorietyTrackerService.AdjustNotoriety(int.MaxValue) must clamp to {NotorietyTrackerService.MaxNotoriety} (got {clampedNot.NotorietyLevel}).");
                    File.WriteAllText(Path.Combine(notCorruptDir, NotorietyTrackerService.FileName), "{corrupt json");
                    notSvc.SwitchCommanderDirectory(notCorruptDir, isInitialAdoption: true);
                    Assert(notSvc.GetSnapshot().NotorietyLevel == 0,
                        "NotorietyTrackerService must clear prior notoriety when adopting a directory with a corrupt file.");
                }

                // Behavioral 5: SessionLedgerService avoids IEEE-754 long.MinValue overflow in MarketSell & clamps negative SellOrganicData
                string slPath = Path.Combine(b7Tmp, "sl-b7", SessionLedgerService.LegacyFileName);
                using (var slSvc = new SessionLedgerService(b7Hub, slPath))
                {
                    var tBase = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
                    using (var refineDoc = JsonDocument.Parse("{\"event\":\"MiningRefined\",\"Type\":\"Platinum\"}"))
                        b7Hub.Publish(new GameJournalEvent("MiningRefined", tBase, refineDoc.RootElement.Clone(), IsHistorical: false));
                    using (var sellDoc = JsonDocument.Parse($"{{\"event\":\"MarketSell\",\"Type\":\"Platinum\",\"Count\":1,\"TotalSale\":{long.MaxValue}}}"))
                        b7Hub.Publish(new GameJournalEvent("MarketSell", tBase.AddSeconds(5), sellDoc.RootElement.Clone(), IsHistorical: false));
                    using (var bioDoc = JsonDocument.Parse("{\"event\":\"SellOrganicData\",\"TotalEarnings\":0,\"BioData\":[{\"Value\":-100,\"Bonus\":-50},{\"Value\":250,\"Bonus\":50}]}"))
                        b7Hub.Publish(new GameJournalEvent("SellOrganicData", tBase.AddSeconds(10), bioDoc.RootElement.Clone(), IsHistorical: false));
                    var slSnap = slSvc.GetSnapshot();
                    var miningRow = slSnap.Activities.First(static r => r.ActivityKey == "mining");
                    var exoRow = slSnap.Activities.First(static r => r.ActivityKey == "exobiology");
                    Assert(miningRow.NetCredits == long.MaxValue,
                        $"SessionLedgerService MarketSell must record long.MaxValue mining credits without wrapping negative (got {miningRow.NetCredits}).");
                    Assert(exoRow.NetCredits == 300,
                        $"SessionLedgerService SellOrganicData must clamp negative Value/Bonus to 0 (got {exoRow.NetCredits}).");
                }

                // Behavioral 6: CanopyBreachProtocolService clamps future breach timestamp to MaxOxygenSeconds
                var b7Autonomy = new ShipAutonomyService(b7Watcher);
                using var b7Spansh = new SpanshSystemDataService(b7Cfg, b7Watcher);
                using var b7Canopy = new CanopyBreachProtocolService(b7Cfg, b7Watcher, b7Hub, b7Spansh, b7Autonomy);
                try
                {
                    using (var breachDoc = JsonDocument.Parse("{\"event\":\"CockpitBreached\"}"))
                        b7Hub.Publish(new GameJournalEvent("CockpitBreached", DateTimeOffset.MaxValue, breachDoc.RootElement.Clone(), IsHistorical: false));
                    b7Canopy.EvaluateNow(new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero));
                    var cSnap = b7Canopy.Current;
                    Assert(cSnap.Active && cSnap.RemainingSeconds == cSnap.MaxOxygenSeconds,
                        $"CanopyBreachProtocolService must clamp future breach RemainingSeconds to MaxOxygenSeconds (got {cSnap.RemainingSeconds}/{cSnap.MaxOxygenSeconds}).");
                }
                finally
                {
                    b7Autonomy.Dispose();
                }

                // Behavioral 7: PowerplayMerits, AntiXenoTacticalService & GroundConflictZoneService saturate instead of wrapping negative
                using (var ppSvc = new PowerplayTacticalService(b7Hub, b7Watcher))
                {
                    var tPp = DateTimeOffset.UtcNow;
                    using var ppDoc = JsonDocument.Parse($"{{\"event\":\"PowerplayMerits\",\"Power\":\"Aisling Duval\",\"MeritsGained\":{long.MaxValue}}}");
                    b7Hub.Publish(new GameJournalEvent("PowerplayMerits", tPp, ppDoc.RootElement.Clone(), IsHistorical: false));
                    b7Hub.Publish(new GameJournalEvent("PowerplayMerits", tPp.AddSeconds(1), ppDoc.RootElement.Clone(), IsHistorical: false));
                    Assert(ppSvc.Current.TotalMerits == long.MaxValue &&
                           ppSvc.Current.WeeklyCycleMerits == long.MaxValue &&
                           ppSvc.Current.SessionMerits == long.MaxValue,
                        "PowerplayTacticalService must saturate Total/Weekly/Session merits at long.MaxValue.");
                }

                using (var axSvc = new AntiXenoTacticalService(b7Watcher, b7Hub, b7Cfg))
                {
                    var tAx = DateTimeOffset.UtcNow;
                    using var axDoc = JsonDocument.Parse($"{{\"event\":\"FactionKillBond\",\"VictimFaction\":\"$faction_Thargoid;\",\"AwardingFaction\":\"$faction_PilotsFederation;\",\"Reward\":{long.MaxValue}}}");
                    b7Hub.Publish(new GameJournalEvent("FactionKillBond", tAx, axDoc.RootElement.Clone(), IsHistorical: false));
                    b7Hub.Publish(new GameJournalEvent("FactionKillBond", tAx.AddSeconds(1), axDoc.RootElement.Clone(), IsHistorical: false));
                    Assert(axSvc.CurrentSnapshot.TotalAxBonds == long.MaxValue,
                        $"AntiXenoTacticalService must saturate TotalAxBonds at long.MaxValue (got {axSvc.CurrentSnapshot.TotalAxBonds}).");
                }

                using (var gczSvc = new GroundConflictZoneService(b7Watcher, b7Hub))
                {
                    var tGcz = DateTimeOffset.UtcNow;
                    using (var deployDoc = JsonDocument.Parse("{\"event\":\"DropshipDeploy\",\"StarSystem\":\"Sol\",\"Body\":\"Mars\"}"))
                        b7Hub.Publish(new GameJournalEvent("DropshipDeploy", tGcz, deployDoc.RootElement.Clone(), IsHistorical: false));
                    using var bondDoc = JsonDocument.Parse($"{{\"event\":\"FactionKillBond\",\"Reward\":{long.MaxValue}}}");
                    b7Hub.Publish(new GameJournalEvent("FactionKillBond", tGcz.AddSeconds(1), bondDoc.RootElement.Clone(), IsHistorical: false));
                    b7Hub.Publish(new GameJournalEvent("FactionKillBond", tGcz.AddSeconds(2), bondDoc.RootElement.Clone(), IsHistorical: false));
                    Assert(gczSvc.Current.RoundBondCredits == long.MaxValue && gczSvc.Current.SessionBondCredits == long.MaxValue,
                        $"GroundConflictZoneService must saturate Round/Session bonds at long.MaxValue (round={gczSvc.Current.RoundBondCredits}, session={gczSvc.Current.SessionBondCredits}).");
                }

                // Behavioral 8: FlightChecklistService "limpets_ok" handles two int.MaxValue drone stacks without OverflowException
                using (var chkSvc = new FlightChecklistService(b7Watcher, b7Hub, Path.Combine(b7Tmp, "chk-b7")))
                {
                    chkSvc.SelectProfile("mining");
                    b7Watcher.ApplyCapiEnrichment(s =>
                    {
                        s.ShipModules.Add(new ShipModuleItem { Slot = "Slot01_Size3", Item = "int_dronecontrol_collector_size3_class5" });
                        s.CargoInventory.Clear();
                        s.CargoInventory.Add(new CargoItem { Name = "drones", DisplayName = "Limpet", Count = int.MaxValue });
                        s.CargoInventory.Add(new CargoItem { Name = "drones", DisplayName = "Limpet", Count = int.MaxValue });
                    });
                    var limpetItem = chkSvc.Current.Items.FirstOrDefault(static i => i.Id == "limpets_ok");
                    Assert(limpetItem is not null && limpetItem.AutoPassed,
                        "FlightChecklistService 'limpets_ok' must accumulate counts in long without OverflowException.");
                }

                // Block 2 bonus fix: CarrierState.cs saturating upkeep and non-negative reserve subtraction
                string carrierStateSrc = ReadRepoPathCached(Path.Combine(repoRootB7P1, "HUDnopy.Core", "Models", "Telemetry", "CarrierState.cs"));
                Assert(!carrierStateSrc.Contains(".Sum(static s => s.CurrentWeeklyCost)", StringComparison.Ordinal),
                    "CarrierState.cs must not use checked .Sum() for WeeklyUpkeep calculation.");

                var b2CarrierState = new ShipState
                {
                    Carrier = new CarrierState
                    {
                        Id = 987654321,
                        Callsign = "TST-001",
                        CrewServices =
                        [
                            new CarrierCrewServiceInfo("refuel", "Refuel", true, true, long.MaxValue, 0),
                            new CarrierCrewServiceInfo("repair", "Repair", true, true, long.MaxValue, 0)
                        ]
                    }
                };
                using (var crewDoc = JsonDocument.Parse("{\"event\":\"CarrierCrewServices\",\"CarrierID\":987654321,\"CarrierType\":\"FleetCarrier\",\"CrewRole\":\"rearm\",\"Operation\":\"activate\"}"))
                    CarrierJournal.Apply(b2CarrierState, "CarrierCrewServices", crewDoc.RootElement, updateCache: false);
                Assert(b2CarrierState.Carrier!.WeeklyUpkeep == long.MaxValue,
                    $"CarrierJournal.Apply(CarrierCrewServices) must saturate WeeklyUpkeep at long.MaxValue (got {b2CarrierState.Carrier!.WeeklyUpkeep}).");

                using (var finDoc = JsonDocument.Parse($"{{\"event\":\"CarrierFinance\",\"CarrierID\":987654321,\"CarrierType\":\"FleetCarrier\",\"CarrierBalance\":{long.MaxValue},\"ReserveBalance\":-100}}"))
                    CarrierJournal.Apply(b2CarrierState, "CarrierFinance", finDoc.RootElement, updateCache: false);
                Assert(b2CarrierState.Carrier!.Available == long.MaxValue,
                    $"CarrierJournal.Apply(CarrierFinance) must clamp negative ReserveBalance to 0 (got {b2CarrierState.Carrier!.Available}).");

                // Block 7 Pass-2 regression checks
                string slMaxDir = Path.Combine(b7Tmp, "sl-maxavg");
                Directory.CreateDirectory(slMaxDir);
                string slMaxPath = Path.Combine(slMaxDir, SessionLedgerService.LegacyFileName);
                File.WriteAllText(slMaxPath, $"[{{\"StartedAtUtc\":\"2026-12-29T00:00:00+00:00\",\"EndedAtUtc\":\"2026-12-29T01:00:00+00:00\",\"DurationMinutes\":60,\"TotalNetCredits\":{long.MaxValue},\"CreditsPerHour\":{long.MaxValue},\"RareMaterialsCollected\":0,\"TopActivity\":\"Mining\"}}]");
                using (var slMaxSvc = new SessionLedgerService(b7Hub, slMaxPath))
                {
                    long histAvg = slMaxSvc.GetSnapshot().HistoricalAvgCreditsPerHour;
                    Assert(histAvg == long.MaxValue,
                        $"SessionLedgerService.GetSnapshot must clamp HistoricalAvgCreditsPerHour via ClampDoubleToInt64 (got {histAvg}).");

                    using (var lossDoc = JsonDocument.Parse("{\"event\":\"MarketBuy\",\"TotalCost\":100000000}"))
                        b7Hub.Publish(new GameJournalEvent("MarketBuy", DateTimeOffset.UtcNow, lossDoc.RootElement.Clone(), IsHistorical: false));
                    var negSnap = slMaxSvc.GetSnapshot();
                    Assert(negSnap.HistoricalAvgCreditsPerHour == long.MaxValue &&
                           negSnap.TotalCreditsPerHour < 0 &&
                           negSnap.DeltaVsAveragePercent.HasValue &&
                           negSnap.DeltaVsAveragePercent.Value <= -100.0,
                        $"SessionLedgerService.GetSnapshot must not underflow DeltaVsAveragePercent on loss sessions against long.MaxValue average (crPerHr={negSnap.TotalCreditsPerHour}, histAvg={negSnap.HistoricalAvgCreditsPerHour}, delta={negSnap.DeltaVsAveragePercent}).");
                }

                Assert(canopySrc.Contains("catch (OperationCanceledException) when (ct.IsCancellationRequested)", StringComparison.Ordinal),
                    "CanopyBreachProtocolService.RefreshNearestRepairStationAsync must propagate caller cancellation.");
                string carrierOpsSrc = ReadRepoPathCached(Path.Combine(repoRootB7P1, "HUDnopy.Core", "Services", "Operations", "Trade", "CarrierOperationsAnalyticsService.cs"));
                Assert(carrierOpsSrc.Contains("catch (OperationCanceledException) when (!ct.IsCancellationRequested && _lifetimeToken.IsCancellationRequested)", StringComparison.Ordinal),
                    "CarrierOperationsAnalyticsService.RefreshArbitrageAsync must return disposed tuple when lifetime token cancels.");

                b7Cfg.Current.EnableSpanshSystemData = true;
                b7Watcher.ApplyCapiEnrichment(s => s.CurrentSystem = "Sol");
                var b7P2Autonomy = new ShipAutonomyService(b7Watcher);
                using var b7P2Spansh = new SpanshSystemDataService(b7Cfg, b7Watcher, cacheDirectory: Path.Combine(b7Tmp, "spansh-p2"));
                using var b7P2Canopy = new CanopyBreachProtocolService(b7Cfg, b7Watcher, b7Hub, b7P2Spansh, b7P2Autonomy);
                try
                {
                    bool canopyCanceled = false;
                    try { await b7P2Canopy.RefreshNearestRepairStationAsync(new CancellationToken(canceled: true)); }
                    catch (OperationCanceledException) { canopyCanceled = true; }
                    Assert(canopyCanceled,
                        "CanopyBreachProtocolService.RefreshNearestRepairStationAsync must propagate pre-canceled caller token.");
                }
                finally
                {
                    b7P2Autonomy.Dispose();
                }
            }
            finally
            {
                try { Directory.Delete(b7Tmp, recursive: true); } catch { }
            }
        }

        // 37. Block 8 Pass-1: WebServer spectrum overflow, MCP non-finite JSON guard, config locking, archive sanitization, manifest reparse guard, cache revision bump
        {
            Assert(WebServerService.QuantizeSpectrumBand(1e10f) == 100 &&
                   WebServerService.QuantizeSpectrumBand(float.MaxValue) == 100 &&
                   WebServerService.QuantizeSpectrumBand(float.PositiveInfinity) == 0 &&
                   WebServerService.QuantizeSpectrumBand(float.NaN) == 0 &&
                   WebServerService.QuantizeSpectrumBand(-1e10f) == 0 &&
                   WebServerService.QuantizeSpectrumBand(0.456f) == 46,
                "WebServerService.QuantizeSpectrumBand must clamp floats before scaling/casting to int.");

            string b8Tmp = Path.Combine(Path.GetTempPath(), $"hudnopy-b8p1-{Guid.NewGuid():N}");
            Directory.CreateDirectory(b8Tmp);
            try
            {
                var b8Cfg = CreateIsolatedConfig(b8Tmp, "b8p1-cfg.json");
                var b8Hub = new GameEventHub();
                var b8Bindings = new BindingsService(b8Cfg);
                var b8Input = new InputSimulatorService(b8Bindings, b8Cfg);
                using var b8Watcher = new EliteFileWatcherService(b8Cfg, b8Input, b8Hub);
                using var b8Alerts = new AlertService(b8Cfg, b8Watcher, b8Hub);
                b8Watcher.ApplyCapiEnrichment(s =>
                {
                    s.PipsSys = double.NaN;
                    s.PipsEng = double.PositiveInfinity;
                    s.PipsWep = double.NegativeInfinity;
                    s.StarPos = [double.NaN, 10.0, 20.0];
                });

                using var b8Mcp = new HUDnopy.Services.Mcp.HudnopyMcpServerService(new HUDnopy.Services.Mcp.McpRuntimeContext
                {
                    Config = b8Cfg,
                    FileWatcher = b8Watcher,
                    Alerts = b8Alerts
                });

                var shipRes = b8Mcp.HandleJsonRpc("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"get_ship_status\",\"arguments\":{}}}");
                Assert(shipRes.HttpStatusCode == 200 && shipRes.ResponseJson is not null,
                    "MCP get_ship_status must return HTTP 200 even with non-finite pips.");
                using (var outer = JsonDocument.Parse(shipRes.ResponseJson!))
                {
                    Assert(!outer.RootElement.TryGetProperty("error", out _),
                        $"MCP get_ship_status must not fail on non-finite pips (got {shipRes.ResponseJson}).");
                    string text = outer.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
                    using var inner = JsonDocument.Parse(text);
                    var pips = inner.RootElement.GetProperty("pips");
                    Assert(pips.GetProperty("sys").GetDouble() == 0 &&
                           pips.GetProperty("eng").GetDouble() == 0 &&
                           pips.GetProperty("wep").GetDouble() == 0,
                        "MCP get_ship_status must sanitize non-finite pips to 0.");
                }

                var navRes = b8Mcp.HandleJsonRpc("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"get_navigation_and_route\",\"arguments\":{}}}");
                Assert(navRes.HttpStatusCode == 200 && navRes.ResponseJson is not null,
                    "MCP get_navigation_and_route must return HTTP 200 even with non-finite StarPos.");
                using (var outer = JsonDocument.Parse(navRes.ResponseJson!))
                {
                    Assert(!outer.RootElement.TryGetProperty("error", out _),
                        $"MCP get_navigation_and_route must not fail on non-finite StarPos (got {navRes.ResponseJson}).");
                    string text = outer.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
                    using var inner = JsonDocument.Parse(text);
                    Assert(inner.RootElement.GetProperty("starPos").ValueKind == JsonValueKind.Null,
                        "MCP get_navigation_and_route must emit null starPos when any coordinate is non-finite.");
                }
            }
            finally
            {
                try { Directory.Delete(b8Tmp, recursive: true); } catch { }
            }

            string repoRootB8 = FindRepoRoot();
            string wsDir = Path.Combine(repoRootB8, "HUDnopy.Core", "Services", "WebServer");
            string endpointsSrc = ReadRepoPathCached(Path.Combine(wsDir, "WebServerService.Endpoints.cs"));
            Assert(endpointsSrc.Contains("HasReparsePointInPath(path)", StringComparison.Ordinal),
                "WebServerService.Endpoints.cs must guard /manifest.json with HasReparsePointInPath(path).");

            string immersionSrc = ReadRepoPathCached(Path.Combine(wsDir, "WebServerService.Endpoints.Immersion.cs"));
            Assert(Regex.Matches(immersionSrc, @"AppDiagnosticsLogger\.SanitizeText\(result\.Message\)").Count >= 2 &&
                   Regex.Matches(immersionSrc, @"Interlocked\.Increment\(ref _deckConfigRevision\);").Count >= 3,
                "WebServerService.Endpoints.Immersion.cs must sanitize archive result messages and bump _deckConfigRevision on all 3 voice-macro mutation paths.");

            string snapshotSrc = ReadRepoPathCached(Path.Combine(wsDir, "WebServerService.Snapshot.cs"));
            Assert(snapshotSrc.Contains("evalConfigSnapshot", StringComparison.Ordinal) &&
                   snapshotSrc.Contains("QuantizeSpectrumBand(bands[i])", StringComparison.Ordinal) &&
                   snapshotSrc.Contains("SanitizeFiniteNullable(", StringComparison.Ordinal),
                "WebServerService.Snapshot.cs must use evalConfigSnapshot, QuantizeSpectrumBand, and SanitizeFiniteNullable.");

            string navSrc = ReadRepoPathCached(Path.Combine(wsDir, "WebServerService.Endpoints.Navigation.cs"));
            Assert(Regex.Matches(navSrc, @"Interlocked\.Increment\(ref _deckConfigRevision\);").Count >= 2,
                "WebServerService.Endpoints.Navigation.cs must bump _deckConfigRevision on bookmark add and delete.");

            string opsSrc = ReadRepoPathCached(Path.Combine(wsDir, "WebServerService.Endpoints.Operations.cs"));
            Assert(opsSrc.Contains("Interlocked.Increment(ref _deckConfigRevision);", StringComparison.Ordinal),
                "WebServerService.Endpoints.Operations.cs must bump _deckConfigRevision on wishlist update.");
        }

        // 38. Block 9 Pass-1: Web surface target lock & immediate sync, commodity matching & HideCredits gate, logbook privacy toast
        {
            string repoRootB9 = FindRepoRoot();
            string webJsDir = Path.Combine(repoRootB9, "Web", "js");

            string avionicsSrc = ReadRepoPathCached(Path.Combine(webJsDir, "avionics-maps.js"));
            Assert(avionicsSrc.Contains("_surfaceTargetLocalLockUntil", StringComparison.Ordinal) &&
                   avionicsSrc.Contains("Date.now() >= _surfaceTargetLocalLockUntil", StringComparison.Ordinal) &&
                   Regex.Matches(avionicsSrc, @"syncWebSurfaceTargetNow\(").Count >= 3,
                "Web/js/avionics-maps.js must guard renderWebPlanetaryNav with _surfaceTargetLocalLockUntil and call syncWebSurfaceTargetNow for bookmark/exo sample targeting.");

            string renderCoreSrc = ReadRepoPathCached(Path.Combine(webJsDir, "render-core.js"));
            Assert(renderCoreSrc.Contains("function normalizeCommodityKey(", StringComparison.Ordinal) &&
                   Regex.Matches(renderCoreSrc, @"normalizeCommodityKey\(").Count >= 4 &&
                   renderCoreSrc.Contains("marketByKey", StringComparison.Ordinal) &&
                   renderCoreSrc.Contains("neededColKeys", StringComparison.Ordinal) &&
                   renderCoreSrc.Contains("cargoCountByKey", StringComparison.Ordinal) &&
                   renderCoreSrc.Contains("c.DisplayName || c.Name", StringComparison.Ordinal) &&
                   renderCoreSrc.Contains("!hideCredits && cargoList.length > 0 && marketItems.length > 0", StringComparison.Ordinal),
                "Web/js/render-core.js must match commodities via normalized keys across market, colonisation, and missions, and hide cargo credit valuation under HideCredits.");
            Assert(Regex.IsMatch(renderCoreSrc, @"const crText = hideCredits\r?\n\s*\? '\[HIDDEN\]'"),
                "Web/js/render-core.js webMissionsGrouped must mask grouped mission credits with '[HIDDEN]' when hideCredits is active.");
            Assert(renderCoreSrc.Contains("const k = sysName.toLowerCase();", StringComparison.Ordinal),
                "Web/js/render-core.js webMissionsGrouped must group DestinationSystem case-insensitively matching Desktop MainWindow.Operations.cs.");

            string opsImmersionSrc = ReadRepoPathCached(Path.Combine(webJsDir, "ops-immersion.js"));
            Assert(opsImmersionSrc.Contains("if (data?.success) {\n      showToast(`✓ ${data.entry?.title || data.message || 'Logbook'}`);", StringComparison.Ordinal) ||
                   opsImmersionSrc.Contains("if (data?.success) {\r\n      showToast(`✓ ${data.entry?.title || data.message || 'Logbook'}`);", StringComparison.Ordinal),
                "Web/js/ops-immersion.js generateWebLogbook must show a success toast even when data.entry is null under Streamer Privacy.");
        }

        // 39. Block 10 Pass-1: Locked header telemetry snapshot, Logbook HideCredits parity, Galpedia HideCarrier guard, and sanitized tritium calc
        {
            string repoRootB10 = FindRepoRoot();
            string mainWinDir = Path.Combine(repoRootB10, "HUDnopy.Desktop", "UI", "MainWindow");

            string settingsAlertsSrc = ReadRepoPathCached(Path.Combine(mainWinDir, "MainWindow.SettingsAndAlerts.cs"));
            Assert(settingsAlertsSrc.Contains("private AppConfig BuildHeaderTelemetryConfigSnapshot()", StringComparison.Ordinal) &&
                   settingsAlertsSrc.Contains("lock (ConfigService.StateSyncRoot)", StringComparison.Ordinal) &&
                   settingsAlertsSrc.Contains("HeaderTelemetry.Present(state, BuildHeaderTelemetryConfigSnapshot(), _uiLanguage, radioNow, onlyEnabled: true);", StringComparison.Ordinal) &&
                   settingsAlertsSrc.Contains("HeaderTelemetry.Present(GetDesktopSanitizedState(), BuildHeaderTelemetryConfigSnapshot(), _uiLanguage);", StringComparison.Ordinal),
                "MainWindow.SettingsAndAlerts.cs must snapshot HeaderModules under ConfigService.StateSyncRoot and pass GetDesktopSanitizedState() in RefreshHeaderOptions.");

            string aiCopilotSrc = ReadRepoPathCached(Path.Combine(mainWinDir, "MainWindow.AiCopilot.cs"));
            Assert(aiCopilotSrc.Contains("private bool ShouldRedactDesktopLogbook()", StringComparison.Ordinal) &&
                   aiCopilotSrc.Contains("return privacy.HideLocation || privacy.HideTargetsAndCmdr || privacy.HideCredits;", StringComparison.Ordinal) &&
                   Regex.Matches(aiCopilotSrc, @"ShouldRedactDesktopLogbook\(\)").Count >= 6 &&
                   aiCopilotSrc.Contains("UpdateCarrierTritiumCalc(GetDesktopSanitizedState());", StringComparison.Ordinal),
                "MainWindow.AiCopilot.cs must include HideCredits in ShouldRedactDesktopLogbook(), guard Generate/Copy/Export/Preview, and sanitize HandleAiTritiumCalc.");

            string spanshSrc = ReadRepoPathCached(Path.Combine(mainWinDir, "MainWindow.Spansh.cs"));
            Assert(spanshSrc.Contains("private bool IsGalpediaTargetRedacted(string? stationName)", StringComparison.Ordinal) &&
                   spanshSrc.Contains("privacy.HideCarrier && !string.IsNullOrWhiteSpace(stationName) && GalpediaService.IsFleetCarrierName(stationName)", StringComparison.Ordinal) &&
                   Regex.Matches(spanshSrc, @"IsGalpediaTargetRedacted\(").Count >= 7,
                "MainWindow.Spansh.cs must guard Galpedia UI, lookup, speech, wiki, and Inara handlers with IsGalpediaTargetRedacted including HideCarrier.");

            string telemetrySrc = ReadRepoPathCached(Path.Combine(mainWinDir, "MainWindow.Telemetry.cs"));
            Assert(telemetrySrc.Contains("UpdateCarrierTritiumCalc(GetDesktopSanitizedState());", StringComparison.Ordinal),
                "MainWindow.Telemetry.cs TxtCarrierRouteLy_TextChanged must pass GetDesktopSanitizedState() to UpdateCarrierTritiumCalc.");
        }

        // 40. Block 11 Pass-1: RouteStarMapControl coordinate bounds & Infinity/NaN projection guards
        {
            string repoRootB11 = FindRepoRoot();
            string mapSrc = ReadRepoPathCached(Path.Combine(repoRootB11, "HUDnopy.Desktop", "UI", "Controls", "RouteStarMapControl.cs"));
            Assert(mapSrc.Contains("private const double MaxSafeCoordinateLy = 1_000_000_000.0;", StringComparison.Ordinal) &&
                   mapSrc.Contains("private static bool IsSafeCoordinate(double value)", StringComparison.Ordinal) &&
                   mapSrc.Contains("_cachedCx = minX * 0.5 + maxX * 0.5;", StringComparison.Ordinal) &&
                   mapSrc.Contains("double.IsFinite(rawSpan)", StringComparison.Ordinal) &&
                   Regex.Matches(mapSrc, @"if \(double\.IsFinite\(px\) && double\.IsFinite\(py\)\)").Count >= 3,
                "RouteStarMapControl.cs must bound 3D coordinates with IsSafeCoordinate, avoid midpoint/span overflow, and guard projected points with double.IsFinite.");
        }

        // 41. Block 1 Optimizations: Privacy cache sharing, LED singletons, redaction pre-filters, zero-alloc fast paths
        {
            string b1OptTempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_b1_opt_{Guid.NewGuid():N}");
            Directory.CreateDirectory(b1OptTempDir);
            try
            {
                var b1OptCfg = new ConfigService(Path.Combine(b1OptTempDir, "config.json"));
                var b1OptPrivacy = new StreamerPrivacyService(b1OptCfg);
                var settings = new StreamerPrivacySettings(true, "global", true, true, true, true, true);
                var raw = new ShipState
                {
                    CurrentSystem = "Deciat",
                    StationName = "Garay Terminal",
                    CommanderName = "CMDR OptTest"
                };

                var desktopSnap = b1OptPrivacy.CreateSanitizedSnapshot(raw, settings, "desktop");
                var webSnap = b1OptPrivacy.CreateSanitizedSnapshot(raw, settings, "web");
                var obsSnap = b1OptPrivacy.CreateSanitizedSnapshot(raw, settings, "obs");
                Assert(ReferenceEquals(desktopSnap, webSnap) && ReferenceEquals(desktopSnap, obsSnap),
                    "StreamerPrivacyService must share cached sanitized snapshot across desktop/web/obs visual surfaces.");

                string r1 = StreamerPrivacyService.RedactFreeText("Arrived at Deciat near Garay Terminal as CMDR OptTest", raw, settings, "web");
                string r2 = StreamerPrivacyService.RedactFreeText("Departed Deciat from Garay Terminal", raw, settings, "web");
                Assert(!r1.Contains("Deciat", StringComparison.OrdinalIgnoreCase) &&
                       !r1.Contains("OptTest", StringComparison.OrdinalIgnoreCase) &&
                       !r2.Contains("Garay Terminal", StringComparison.OrdinalIgnoreCase),
                    "Cached StreamerPrivacyService redaction tokens must still redact repeated free-text inputs.");

                var critical1 = HardwareTelemetrySnapshotBuilder.ResolveLedState(new ShipState { RawFlags = (uint)EliteStatusFlags.OverHeating });
                var critical2 = HardwareTelemetrySnapshotBuilder.ResolveLedState(new ShipState { RawFlags = (uint)EliteStatusFlags.BeingInterdicted });
                Assert(ReferenceEquals(critical1, critical2) && critical1.Reason == "alert_critical",
                    "HardwareTelemetrySnapshotBuilder.ResolveLedState must reuse fixed singleton LedStatus instances.");
                var customLed = HardwareTelemetrySnapshotBuilder.ResolveLedState(new ShipState(), "#00D4FF");
                Assert(customLed.Hex == "#00D4FF" && customLed.R == 0 && customLed.G == 212 && customLed.B == 255,
                    "ResolveLedState must still parse custom accent HEX colors accurately using spans.");
                var defaultLed1 = HardwareTelemetrySnapshotBuilder.ResolveLedState(new ShipState(), "#ff7100");
                var defaultLed2 = HardwareTelemetrySnapshotBuilder.ResolveLedState(new ShipState(), "invalid");
                Assert(ReferenceEquals(defaultLed1, defaultLed2),
                    "ResolveLedState must reuse LedDefaultNormal for #FF7100 and invalid hex inputs.");

                string benign = "Frame shift drive charging cleanly.";
                Assert(AppDiagnosticsLogger.SanitizeText(benign) == benign,
                    "AppDiagnosticsLogger.SanitizeText must leave benign messages intact.");
                Assert(AppDiagnosticsLogger.SanitizeText("Bearer secret_token_12345") == "Bearer [REMOVED]" &&
                       AppDiagnosticsLogger.SanitizeText("https://discord.com/api/webhooks/123456/abcdef").Contains("[REMOVED]", StringComparison.Ordinal) &&
                       AppDiagnosticsLogger.SanitizeText("sk-proj-abcdefghijklmnopqrstuvwxyz123456") == "[REMOVED]" &&
                       AppDiagnosticsLogger.SanitizeText("C:\\Users\\Alice\\file.txt").Contains("[USER]", StringComparison.Ordinal),
                    "AppDiagnosticsLogger.SanitizeText pre-filters must preserve redaction for all secret patterns.");

                var b1OptBindings = new BindingsService(b1OptCfg);
                using var b1OptInput = new InputSimulatorService(b1OptBindings, b1OptCfg);
                var b1OptHub = new GameEventHub();
                using var b1OptWatcher = new EliteFileWatcherService(b1OptCfg, b1OptInput, b1OptHub, autoStart: false);
                using var b1OptPlugins = new DeclarativePluginService(b1OptCfg, b1OptWatcher, b1OptHub, Path.Combine(b1OptTempDir, "empty-plugins"));
                Assert(b1OptPlugins.GetEnabledVoiceMacros().Count == 0 && b1OptPlugins.GetRenderedWidgets(raw).Count == 0,
                    "DeclarativePluginService fast-path must return empty collections when no plugins are loaded.");

                string repoRootOpt = FindRepoRoot();
                string htSrc = ReadRepoPathCached(Path.Combine(repoRootOpt, "HUDnopy.Core", "Services", "HardwareAndInput", "HeadTrackingService.cs"));
                Assert(htSrc.Contains("udp.Client.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, ct)", StringComparison.Ordinal),
                    "HeadTrackingService must reuse a buffer via Socket.ReceiveAsync.");

                string ffSrc = ReadRepoPathCached(Path.Combine(repoRootOpt, "HUDnopy.Platform.Linux", "FfmpegPipeWaveStream.cs"));
                Assert(ffSrc.Contains("readCts.CancelAfter(Timeout.InfiniteTimeSpan);", StringComparison.Ordinal),
                    "FfmpegPipeWaveStream must reuse a single linked CancellationTokenSource across reads.");

                string shSrc = ReadRepoPathCached(Path.Combine(repoRootOpt, "HUDnopy.Core", "Infrastructure", "SystemHealthMonitorService.cs"));
                Assert(shSrc.Contains("Process.GetProcessById(cachedPid)", StringComparison.Ordinal),
                    "SystemHealthMonitorService must probe cached PID before full process enumeration.");

                string bclSrc = ReadRepoPathCached(Path.Combine(repoRootOpt, "HUDnopy.OpenDeckBridge", "BridgeConfigLoader.cs"));
                Assert(bclSrc.Contains("DiscoveryCacheLock", StringComparison.Ordinal) &&
                       bclSrc.Contains("LastWriteTimeUtc.Ticks", StringComparison.Ordinal) &&
                       bclSrc.Contains("!HasReparsePointInPath(discPath)", StringComparison.Ordinal),
                    "BridgeConfigLoader must cache discovery endpoint by mtime/length while keeping reparse-point checks.");

                string odbSrc = ReadRepoPathCached(Path.Combine(repoRootOpt, "HUDnopy.OpenDeckBridge", "OpenDeckBridgeEngine.cs"));
                Assert(odbSrc.Contains("HardwareSvgData? svgData = state is not null ? state.ToSvgData() : null;", StringComparison.Ordinal),
                    "OpenDeckBridgeEngine.RenderAllContextsAsync must precompute HardwareSvgData once per frame.");

                string cleanSvg = "<svg xmlns='http://www.w3.org/2000/svg'><text>OK</text></svg>";
                string dirtySvg = "<svg xmlns=\"http://www.w3.org/2000/svg\">\r\n<text>OK</text></svg>";
                Assert(HardwareTelemetrySvgRenderer.ToSvgDataUri(cleanSvg).StartsWith("data:image/svg+xml;charset=utf-8,", StringComparison.Ordinal) &&
                       HardwareTelemetrySvgRenderer.ToSvgDataUri(dirtySvg) == HardwareTelemetrySvgRenderer.ToSvgDataUri(cleanSvg),
                    "HardwareTelemetrySvgRenderer.ToSvgDataUri fast-path must match replacement path.");

                string promSrc = ReadRepoPathCached(Path.Combine(repoRootOpt, "HUDnopy.Core", "Services", "HardwareAndInput", "PrometheusMetricsBuilder.cs"));
                Assert(!promSrc.Contains(".ToString(CultureInfo.InvariantCulture)", StringComparison.Ordinal) &&
                       promSrc.Contains(".Append(CultureInfo.InvariantCulture,", StringComparison.Ordinal),
                    "PrometheusMetricsBuilder must use interpolated Append(CultureInfo.InvariantCulture, ...) without intermediate ToString allocations.");
            }
            finally
            {
                try { Directory.Delete(b1OptTempDir, recursive: true); } catch { }
            }
        }

        // 42. Block 2 Optimizations: single-stat reparse checks, cached anomaly config, deferred Spansh LRU + payload_bytes, O(1) unsold totals, hoisted lang, zero-alloc HeaderTelemetry
        {
            string b2OptTempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_b2_opt_{Guid.NewGuid():N}");
            Directory.CreateDirectory(b2OptTempDir);
            try
            {
                // Single-stat reparse-point helper behavioral checks
                string normalFile = Path.Combine(b2OptTempDir, "normal.txt");
                File.WriteAllText(normalFile, "ok");
                string missingFile = Path.Combine(b2OptTempDir, "does-not-exist.txt");
                Assert(!JournalEventHelpers.IsReparsePointPath(normalFile) &&
                       !JournalEventHelpers.IsReparsePointPath(b2OptTempDir) &&
                       !JournalEventHelpers.IsReparsePointPath(missingFile) &&
                       !JournalEventHelpers.IsFileInfoReparsePoint(new FileInfo(normalFile)),
                    "Single-stat reparse-point helpers must return false for normal files, directories, and missing paths.");

                // SpanshSqliteCacheStore v2: payload_bytes covering stats + deferred LRU persistence across dispose/reopen
                string spanshOptDir = Path.Combine(b2OptTempDir, "spansh-opt");
                byte[] gzA = [0x1F, 0x8B, 0x08, 0x00, 0x01, 0x02];
                byte[] gzB = [0x1F, 0x8B, 0x08, 0x00, 0x03, 0x04, 0x05, 0x06];
                byte[] gzC = [0x1F, 0x8B, 0x08, 0x00, 0x07, 0x08, 0x09];
                using (var cache = new HUDnopy.Storage.Caches.SpanshSqliteCacheStore(spanshOptDir))
                {
                    cache.UpsertSystem(101, "One", 3, DateTimeOffset.UtcNow, gzA, maxSystems: 2);
                    await Task.Delay(15);
                    cache.UpsertSystem(102, "Two", 3, DateTimeOffset.UtcNow, gzB, maxSystems: 2);
                    var (cnt, bytes) = cache.GetSystemCacheStats();
                    Assert(cnt == 2 && bytes == gzA.Length + gzB.Length,
                        $"SpanshSqliteCacheStore v2 payload_bytes stats must match exact byte sum (got count={cnt}, bytes={bytes}).");

                    await Task.Delay(15);
                    Assert(cache.TryGetSystem(101, out var hitA) && hitA.Length == gzA.Length,
                        "TryGetSystem must return cached payload while deferring LRU write.");
                }
                // Reopen after Dispose() must have flushed pending LRU touch for 101 so 102 is evicted next.
                using (var reopened = new HUDnopy.Storage.Caches.SpanshSqliteCacheStore(spanshOptDir))
                {
                    await Task.Delay(15);
                    reopened.UpsertSystem(103, "Three", 3, DateTimeOffset.UtcNow, gzC, maxSystems: 2);
                    Assert(reopened.TryGetSystem(101, out _) && reopened.TryGetSystem(103, out _) && !reopened.TryGetSystem(102, out _),
                        "Deferred Spansh LRU touch flushed on Dispose must retain 101 and evict 102.");
                    var (cnt2, bytes2) = reopened.GetSystemCacheStats();
                    Assert(cnt2 == 2 && bytes2 == gzA.Length + gzC.Length,
                        $"GetSystemCacheStats after eviction must match exact bytes (got count={cnt2}, bytes={bytes2}).");
                }

                // TelemetryStateEngine O(1) incremental unsold cartography/exobiology credit totals
                var b2OptCfg = new ConfigService(Path.Combine(b2OptTempDir, "config.json"));
                var eng = new TelemetryStateEngine(b2OptCfg);
                eng.ApplyJournalLine("""{"timestamp":"2026-12-29T10:00:00Z","event":"Location","StarSystem":"OptSys A","SystemAddress":9001}""");
                eng.ApplyJournalLine("""{"timestamp":"2026-12-29T10:01:00Z","event":"Scan","ScanType":"Detailed","StarSystem":"OptSys A","SystemAddress":9001,"BodyName":"OptSys A 1","BodyID":1,"PlanetClass":"Earthlike body","MassEM":1.0,"Radius":6371000.0,"WasDiscovered":false,"WasMapped":false}""");
                long afterScan = eng.RawState.UnsoldCartographyCredits;
                Assert(afterScan > 0, "Incremental unsold cartography total must increase after Scan.");
                eng.ApplyJournalLine("""{"timestamp":"2026-12-29T10:02:00Z","event":"SAAScanComplete","StarSystem":"OptSys A","SystemAddress":9001,"BodyName":"OptSys A 1","BodyID":1,"ProbesUsed":4,"EfficiencyTarget":6}""");
                long afterMap = eng.RawState.UnsoldCartographyCredits;
                Assert(afterMap > afterScan, $"Incremental unsold cartography total must reflect SAAScanComplete delta (before={afterScan}, after={afterMap}).");
                eng.ApplyJournalLine("""{"timestamp":"2026-12-29T10:03:00Z","event":"ScanOrganic","ScanType":"Analyse","StarSystem":"OptSys A","SystemAddress":9001,"Body":1,"Species":"$Codex_Ent_Stratum_07_Name;","Species_Localised":"Stratum Tectonicas","Genus":"$Codex_Ent_Stratum_Genus_Name;","Genus_Localised":"Stratum"}""");
                long afterExo = eng.RawState.UnsoldExobiologyCredits;
                Assert(afterExo > 0, "Incremental unsold exobiology total must increase after ScanOrganic Analyse.");
                eng.ApplyJournalLine("""{"timestamp":"2026-12-29T10:04:00Z","event":"SellOrganicData","BioData":[{"Genus":"$Codex_Ent_Stratum_Genus_Name;","Species":"$Codex_Ent_Stratum_07_Name;","Value":19010800,"Bonus":0}]}""");
                Assert(eng.RawState.UnsoldExobiologyCredits == 0,
                    $"Unsold exobiology credits must drop to 0 after selling species (got {eng.RawState.UnsoldExobiologyCredits}).");
                eng.ApplyJournalLine("""{"timestamp":"2026-12-29T10:05:00Z","event":"MultiSellExplorationData","Discovered":[],"BaseValue":100,"Bonus":0,"TotalEarnings":100}""");
                Assert(eng.RawState.UnsoldCartographyCredits == 0,
                    $"Unsold cartography credits must clear to 0 on MultiSellExplorationData (got {eng.RawState.UnsoldCartographyCredits}).");

                // HeaderTelemetry zero-alloc route/jumps lookup behavioral parity
                var htCfg = new AppConfig { HeaderModules = ["route", "jumps"] };
                var htState = new ShipState
                {
                    CurrentSystem = "Mid",
                    NavRoute =
                    [
                        new RouteWaypoint { Index = 1, StarSystem = "Start", IsCurrentSystem = true },
                        new RouteWaypoint { Index = 2, StarSystem = "Mid", IsCurrentSystem = false },
                        new RouteWaypoint { Index = 3, StarSystem = "End", IsCurrentSystem = false }
                    ]
                };
                var htMods = HeaderTelemetry.Present(htState, htCfg, "en-GB", onlyEnabled: true);
                Assert(htMods.Count == 2 && htMods[0].Value == "End" && htMods[1].Value == "1",
                    $"HeaderTelemetry.Present must prefer exact CurrentSystem match over IsCurrentSystem flag (route='{htMods[0].Value}', jumps='{htMods[1].Value}').");
                htState.CurrentSystem = "Unknown";
                var htFallback = HeaderTelemetry.Present(htState, htCfg, "en-GB", onlyEnabled: true);
                Assert(htFallback[0].Value == "End" && htFallback[1].Value == "2",
                    $"HeaderTelemetry.Present must fall back to IsCurrentSystem flag (route='{htFallback[0].Value}', jumps='{htFallback[1].Value}').");

                // Static contract assertions for Block 2 optimizations
                string repoRootB2Opt = FindRepoRoot();
                string jhSrc = ReadRepoPathCached(Path.Combine(repoRootB2Opt, "HUDnopy.Core", "Services", "Telemetry", "JournalEventHelpers.cs"));
                Assert(jhSrc.Contains("new FileInfo(path).Attributes", StringComparison.Ordinal) &&
                       jhSrc.Contains("IsFileInfoReparsePoint(FileInfo info)", StringComparison.Ordinal),
                    "JournalEventHelpers must use single-stat FileInfo.Attributes and expose IsFileInfoReparsePoint.");

                string watcherSrc = ReadRepoPathCached(Path.Combine(repoRootB2Opt, "HUDnopy.Core", "Services", "Telemetry", "EliteFileWatcherService.cs"));
                string watcherJrnSrc = ReadRepoPathCached(Path.Combine(repoRootB2Opt, "HUDnopy.Core", "Services", "Telemetry", "EliteFileWatcherService.Journal.cs"));
                Assert(watcherSrc.Contains("bool folderSafe = !string.IsNullOrWhiteSpace(folder) && !JournalEventHelpers.HasReparsePointInPath(folder);", StringComparison.Ordinal) &&
                       watcherSrc.Contains("JournalEventHelpers.IsFileInfoReparsePoint(info)", StringComparison.Ordinal) &&
                       watcherJrnSrc.Contains("JournalEventHelpers.IsFileInfoReparsePoint(info)", StringComparison.Ordinal),
                    "EliteFileWatcherService must validate folder reparse points once per tick and use IsFileInfoReparsePoint inside enumeration loops.");

                string tseExpSrc = ReadRepoPathCached(Path.Combine(repoRootB2Opt, "HUDnopy.Core", "Services", "Telemetry", "TelemetryStateEngine.Exploration.cs"));
                Assert(tseExpSrc.Contains("_cachedAnomalyConfig", StringComparison.Ordinal) &&
                       !tseExpSrc.Contains("_unsoldExobiologyByKey.Values.Aggregate", StringComparison.Ordinal),
                    "TelemetryStateEngine.Exploration must cache anomaly AppConfig and update unsold exobiology totals in O(1).");

                string tseSnapSrc = ReadRepoPathCached(Path.Combine(repoRootB2Opt, "HUDnopy.Core", "Services", "Telemetry", "TelemetryStateEngine.Snapshots.cs"));
                string tseJrnSrc = ReadRepoPathCached(Path.Combine(repoRootB2Opt, "HUDnopy.Core", "Services", "Telemetry", "TelemetryStateEngine.Journal.cs"));
                Assert(tseSnapSrc.Contains("string interfaceLang = ReadInterfaceLanguage();", StringComparison.Ordinal) &&
                       tseJrnSrc.Contains("string interfaceLang = ReadInterfaceLanguage();", StringComparison.Ordinal) &&
                       tseJrnSrc.Contains("MassacreStackKeyComparer", StringComparison.Ordinal) &&
                       (tseSnapSrc.Contains("if (colChanged)\n        {\n            var colCopy = _state.Colonisation.Snapshot();", StringComparison.Ordinal) ||
                        tseSnapSrc.Contains("if (colChanged)\r\n        {\r\n            var colCopy = _state.Colonisation.Snapshot();", StringComparison.Ordinal)),
                    "TelemetryStateEngine must hoist ReadInterfaceLanguage(), reuse MassacreStackKeyComparer, and clone Colonisation only when changed.");

                string htSrcB2 = ReadRepoPathCached(Path.Combine(repoRootB2Opt, "HUDnopy.Core", "Models", "Telemetry", "HeaderTelemetry.cs"));
                Assert(!htSrcB2.Contains("NavRoute.FindIndex", StringComparison.Ordinal),
                    "HeaderTelemetry.Present must avoid delegate-allocating NavRoute.FindIndex calls.");

                string udmSrc = ReadRepoPathCached(Path.Combine(repoRootB2Opt, "HUDnopy.Core", "Services", "Telemetry", "UnifiedDataMerger.cs"));
                Assert(udmSrc.Contains("CarrierExtraOrderKeyComparer", StringComparison.Ordinal),
                    "UnifiedDataMerger must reuse static CarrierExtraOrderKeyComparer.");

                // Pass-2 optimizations: batched FlushPendingBodyInsights (no cross-boxel helium leak), deferred live flush + ParseShipTargeted missions sync, ApproachBody scoped fallback
                lock (ConfigService.StateSyncRoot)
                {
                    b2OptCfg.Current.EnableAnomalyPredictor = true;
                    b2OptCfg.Current.AnomalyEnableHeliumRichBoxel = true;
                    b2OptCfg.Current.AnomalyHighGravityThresholdG = 1.5;
                }
                var engP2 = new TelemetryStateEngine(b2OptCfg);
                engP2.ApplyJournalLine("""{"timestamp":"2026-12-29T11:00:00Z","event":"Location","StarSystem":"Drojaea AA-A h1","SystemAddress":111}""", isHistorical: true);
                engP2.ApplyJournalLine("""{"timestamp":"2026-12-29T11:01:00Z","event":"Scan","StarSystem":"Drojaea AA-A h1","SystemAddress":111,"BodyName":"Drojaea AA-A h1 1","BodyID":1,"PlanetClass":"Gas giant with water based life","AtmosphereComposition":[{"Name":"Helium","Percent":32.5},{"Name":"Hydrogen","Percent":67.5}]}""", isHistorical: true);
                engP2.ApplyJournalLine("""{"timestamp":"2026-12-29T11:02:00Z","event":"FSDJump","StarSystem":"Drojaea BB-C d2-5","SystemAddress":222}""", isHistorical: true);
                engP2.ApplyJournalLine("""{"timestamp":"2026-12-29T11:03:00Z","event":"Scan","StarSystem":"Drojaea BB-C d2-5","SystemAddress":222,"BodyName":"Drojaea BB-C d2-5 1","BodyID":1,"PlanetClass":"High metal content body","Landable":true,"SurfaceGravity":29.41995}""", isHistorical: true);
                engP2.FlushPendingJournalBatch();
                Assert(!engP2.RawState.CurrentBoxelHeliumRich,
                    "Batched FlushPendingBodyInsights must not leak CurrentBoxelHeliumRich from an earlier boxel into the current boxel.");
                var hiGBody = engP2.RawState.ExplorationBodies.FirstOrDefault(b => b.BodyName == "Drojaea BB-C d2-5 1");
                Assert(hiGBody is not null && hiGBody.Anomalies.Count > 0,
                    "Batched FlushPendingBodyInsights must populate anomaly insights on current system bodies.");

                engP2.ApplyJournalLine("""{"timestamp":"2026-12-29T11:04:00Z","event":"ApproachBody","StarSystem":"Drojaea BB-C d2-5","Body":"Drojaea BB-C d2-5 1"}""", deferLiveFlush: true);
                engP2.FlushPendingJournalBatch();
                Assert(engP2.RawState.ApproachBodyGravityG is double abg && Math.Abs(abg - 3.0) < 0.05,
                    $"ApproachBody must resolve ApproachBodyGravityG from scoped system body index (got {engP2.RawState.ApproachBodyGravityG}).");

                engP2.ApplyJournalLine("""{"timestamp":"2026-12-29T11:05:00Z","event":"MissionAccepted","MissionID":777,"Name":"Mission_Massacre","Faction":"Alpha Faction","TargetFaction":"Pirate Gang","KillCount":5,"Reward":1000000}""", deferLiveFlush: true);
                engP2.ApplyJournalLine("""{"timestamp":"2026-12-29T11:05:01Z","event":"ShipTargeted","TargetLocked":true,"ScanStage":3,"Ship":"Viper","PilotName":"Bad Guy","Faction":"Pirate Gang","LegalStatus":"Wanted","Bounty":50000}""", deferLiveFlush: true);
                Assert(engP2.RawState.CurrentTarget?.IsMassacreTarget == true,
                    "ParseShipTargeted must flush pending _missionsChanged before checking MassacreStacks when deferLiveFlush is enabled.");

                int unhandledCheckIdx = tseJrnSrc.IndexOf("!IsJournalEventHandled(evt, root)", StringComparison.Ordinal);
                int captureCfgIdx = tseJrnSrc.IndexOf("c.CaptureUnhandledEvents", StringComparison.Ordinal);
                Assert(unhandledCheckIdx >= 0 && captureCfgIdx > unhandledCheckIdx &&
                       tseJrnSrc.Contains("string GetTs() => cachedTs ??=", StringComparison.Ordinal) &&
                       tseJrnSrc.Contains("bool deferLiveFlush = false", StringComparison.Ordinal) &&
                       !tseJrnSrc.Contains("_explorationBodies.Values.FirstOrDefault", StringComparison.Ordinal) &&
                       !tseJrnSrc.Contains("route.FindIndex", StringComparison.Ordinal) &&
                       !tseJrnSrc.Contains("FormatModuleDisplayName(", StringComparison.Ordinal) &&
                       tseExpSrc.Contains("private bool FlushPendingBodyInsights()", StringComparison.Ordinal),
                    "Block 2 Pass-2 contracts failed (short-circuit unhandled check, lazy GetTs, deferLiveFlush, scoped ApproachBody, zero-alloc route analysis, dead helper removal, batched insights).");
            }
            finally
            {
                try { Directory.Delete(b2OptTempDir, recursive: true); } catch { }
            }
        }

        // 43. Block 3 Optimizations: branch-light DSP loops, AlertService reference caches, consolidated radio locks, single-stat audio reparse checks
        {
            string b3OptTempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_b3_opt_{Guid.NewGuid():N}");
            Directory.CreateDirectory(b3OptTempDir);
            try
            {
                // DSP behavioral verification across all modes (stereo buffer > 512 mono samples triggers FFT)
                var waveFmt = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
                foreach (string mode in new[] { "hifi", "cockpit", "comms" })
                {
                    var radioDsp = new CockpitRadioService.RadioDspSampleProvider(new SineTestSampleProvider(waveFmt, 440f), mode, 0.8f, mode == "comms" ? 120 : 0);
                    float[] buf = new float[2048];
                    int read = radioDsp.Read(buf);
                    Assert(read == buf.Length && buf.All(float.IsFinite) && buf.Any(static s => MathF.Abs(s) > 0.001f),
                        $"RadioDspSampleProvider ({mode}) must emit finite non-zero samples.");
                    Assert(radioDsp.GetSpectrumSnapshot().Length == 24,
                        $"RadioDspSampleProvider ({mode}) must publish 24 FFT spectrum bands.");
                }
                foreach (string mode in new[] { "natural", "covas", "eva" })
                {
                    var voiceDsp = new AudioPlaybackHelper.VoiceDspSampleProvider(new SineTestSampleProvider(waveFmt, 520f), mode, 0.9f, rogerBeep: mode == "covas");
                    float[] buf = new float[2048];
                    int read = voiceDsp.Read(buf);
                    Assert(read == buf.Length && buf.All(float.IsFinite) && buf.Any(static s => MathF.Abs(s) > 0.001f),
                        $"VoiceDspSampleProvider ({mode}) must emit finite non-zero samples.");
                    Assert(voiceDsp.GetSpectrumSnapshot().Length == 18,
                        $"VoiceDspSampleProvider ({mode}) must publish 18 FFT spectrum bands.");
                }

                // CockpitRadioService.GetStatus favorite & ducking accuracy with single ConfigService lock
                var b3OptCfg = CreateIsolatedConfig(b3OptTempDir, "b3opt-cfg.json");
                lock (ConfigService.StateSyncRoot)
                {
                    b3OptCfg.Current.RadioAutoDuckEnabled = true;
                    b3OptCfg.Current.RadioFavoriteIds = ["sidewinder"];
                }
                using (var radioOpt = new CockpitRadioService(b3OptCfg))
                {
                    radioOpt.SetDucked(true);
                    var stFav = radioOpt.GetStatus();
                    Assert(stFav.IsFavorite && stFav.IsDucked,
                        $"CockpitRadioService.GetStatus must report IsFavorite and IsDucked accurately (fav={stFav.IsFavorite}, duck={stFav.IsDucked}).");
                    radioOpt.ToggleFavorite("sidewinder");
                    Assert(!radioOpt.GetStatus().IsFavorite,
                        "CockpitRadioService.GetStatus must reflect removed favorite immediately.");
                }

                // PiperTtsService.IsVoiceInstalled & AlertSoundService.ReloadProfiles behavioral sanity
                using (var piperOpt = new PiperTtsService())
                {
                    Assert(!piperOpt.IsVoiceInstalled("nonexistent_voice_b3opt"),
                        "PiperTtsService.IsVoiceInstalled must return false cleanly for missing voice.");
                }
                string soundsDir = Path.Combine(b3OptTempDir, "custom-sounds");
                Directory.CreateDirectory(soundsDir);
                File.WriteAllBytes(Path.Combine(soundsDir, "b3opt_ping.wav"), [0x52, 0x49, 0x46, 0x46]);
                File.WriteAllText(Path.Combine(soundsDir, "ignore_me.txt"), "nope");
                lock (ConfigService.StateSyncRoot)
                    b3OptCfg.Current.AlertSoundDirectories = [soundsDir];
                var b3Hub = new GameEventHub();
                var b3Bindings = new BindingsService(b3OptCfg);
                using var b3Input = new InputSimulatorService(b3Bindings, b3OptCfg);
                using var b3Watcher = new EliteFileWatcherService(b3OptCfg, b3Input, b3Hub, autoStart: false);
                using var b3Alerts = new AlertService(b3OptCfg, b3Watcher, b3Hub);
                using (var b3Sound = new AlertSoundService(b3Alerts, b3OptCfg))
                {
                    Assert(b3Sound.Profiles.Any(p => p.Id.Contains("b3opt_ping.wav", StringComparison.OrdinalIgnoreCase)) &&
                           !b3Sound.Profiles.Any(p => p.Id.Contains("ignore_me.txt", StringComparison.OrdinalIgnoreCase)),
                        "AlertSoundService.ReloadProfiles must include supported extensions and skip unsupported files.");
                }

                // Static contract assertions for Block 3 optimizations
                string repoRootB3Opt = FindRepoRoot();
                string radioSrc = ReadRepoPathCached(Path.Combine(repoRootB3Opt, "HUDnopy.Core", "Audio", "CockpitRadioService.cs"));
                Assert(!radioSrc.Contains("i % _channels", StringComparison.Ordinal) &&
                       !radioSrc.Contains("filters.Mode != \"hifi\"", StringComparison.Ordinal) &&
                       !radioSrc.Contains("filters.Mode == \"comms\"", StringComparison.Ordinal),
                    "RadioDspSampleProvider must avoid modulo division and string comparisons per sample.");
                int getStatusStart = radioSrc.IndexOf("public RadioStatusSnapshot GetStatus()", StringComparison.Ordinal);
                int getStatusEnd = radioSrc.IndexOf("public static bool IsValidStreamUrl", StringComparison.Ordinal);
                Assert(getStatusStart >= 0 && getStatusEnd > getStatusStart, "Could not locate CockpitRadioService.GetStatus.");
                string getStatusBody = radioSrc[getStatusStart..getStatusEnd];
                Assert(getStatusBody.Split("ConfigService.StateSyncRoot").Length == 2 &&
                       !getStatusBody.Contains("IsFavorite(", StringComparison.Ordinal),
                    "CockpitRadioService.GetStatus must acquire ConfigService.StateSyncRoot only once.");

                string audioHelperSrc = ReadRepoPathCached(Path.Combine(repoRootB3Opt, "HUDnopy.Core", "Audio", "AudioPlaybackHelper.cs"));
                Assert(!audioHelperSrc.Contains("i % _channels", StringComparison.Ordinal) &&
                       !audioHelperSrc.Contains("(_delayPos + 1) % _delayBuf.Length", StringComparison.Ordinal) &&
                       !audioHelperSrc.Contains("_dspMode != \"natural\"", StringComparison.Ordinal),
                    "VoiceDspSampleProvider must avoid modulo divisions and string comparisons per sample.");

                string alertTelSrc = ReadRepoPathCached(Path.Combine(repoRootB3Opt, "HUDnopy.Core", "Services", "Alerts", "AlertService.TelemetryRules.cs"));
                Assert(alertTelSrc.Contains("_lastEvaluatedShipModulesRef", StringComparison.Ordinal) &&
                       alertTelSrc.Contains("_lastBulkTaxMarketRef", StringComparison.Ordinal) &&
                       alertTelSrc.Contains("_lastIllicitLegalState", StringComparison.Ordinal),
                    "AlertService.TelemetryRules must cache ShipModules, BulkSalesTax, and illicit/stealth checks.");

                string alertFacSrc = ReadRepoPathCached(Path.Combine(repoRootB3Opt, "HUDnopy.Core", "Services", "Alerts", "AlertService.JournalFactories.cs"));
                Assert(alertFacSrc.Contains("sysBodies = st.ExplorationBodies;", StringComparison.Ordinal),
                    "EvaluateExplorationAnomalyAlert must reuse st.ExplorationBodies without LINQ filtering when already in current system.");

                string alertSndSrc = ReadRepoPathCached(Path.Combine(repoRootB3Opt, "HUDnopy.Core", "Audio", "AlertSoundService.cs"));
                Assert(alertSndSrc.Contains("JournalEventHelpers.IsFileInfoReparsePoint(info)", StringComparison.Ordinal),
                    "AlertSoundService.ReloadProfiles must check IsFileInfoReparsePoint on enumerated FileInfo entries.");

                // Pass-2: zero-LOH direct resampling in WhisperSttService + SetCombatDucked fast-path
                const int srcRate = 48000;
                const int frames = 480;
                byte[] wav48kStereo = new byte[44 + frames * 4];
                using (var wms = new MemoryStream(wav48kStereo, writable: true))
                using (var bw = new BinaryWriter(wms))
                {
                    AudioPlaybackHelper.WritePcm16WavHeader(bw, srcRate, frames * 4, channels: 2);
                    for (int i = 0; i < frames; i++)
                    {
                        short sample = (short)(Math.Sin(2.0 * Math.PI * 1000.0 * i / srcRate) * 16000.0);
                        bw.Write(sample);
                        bw.Write(sample);
                    }
                }
                Assert(WhisperSttService.TryExtractPcm16MonoFloats(wav48kStereo, out float[] resampled16k) &&
                       resampled16k.Length == 160 &&
                       resampled16k.All(float.IsFinite) &&
                       resampled16k.Any(static s => MathF.Abs(s) > 0.1f),
                    "WhisperSttService.TryExtractPcm16MonoFloats must resample 48 kHz stereo directly to 160 finite 16 kHz floats.");

                string whisperSrcB3Opt = ReadRepoPathCached(Path.Combine(repoRootB3Opt, "HUDnopy.Core", "Audio", "WhisperSttService.cs"));
                Assert(whisperSrcB3Opt.Contains("ReadMonoSample(", StringComparison.Ordinal) &&
                       radioSrc.Contains("if (_combatDucked == combatDucked)", StringComparison.Ordinal),
                    "Block 3 Pass-2 optimization contracts failed (ReadMonoSample direct resampling / SetCombatDucked fast-path).");
            }
            finally
            {
                try { Directory.Delete(b3OptTempDir, recursive: true); } catch { }
            }
        }

        // 44. Block 4 Optimizations: SentenceStreamSpeaker prose fast-path, ShipCovasProfileResolver role cache,
        // normalized prompt helpers + cached macro aliases, telemetry/journal fast-paths, and non-streaming batch LLM calls
        {
            string b4OptTempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_b4_opt_{Guid.NewGuid():N}");
            Directory.CreateDirectory(b4OptTempDir);
            try
            {
                var b4Cfg = new ConfigService(Path.Combine(b4OptTempDir, "config.json"));
                var b4Bindings = new BindingsService(b4Cfg);
                using var b4Input = new InputSimulatorService(b4Bindings, b4Cfg);
                var b4Hub = new GameEventHub();
                using var b4Watcher = new EliteFileWatcherService(b4Cfg, b4Input, b4Hub, autoStart: false);
                using var b4Alerts = new AlertService(b4Cfg, b4Watcher, b4Hub);
                using var b4Piper = new PiperTtsService();
                using var b4Speech = new AlertSpeechService(b4Alerts, b4Cfg, b4Piper);

                // SentenceStreamSpeaker prose fast-path edge cases: decimals, abbreviations, newline across chunks, pending period + space, tag transitions
                var emittedB4 = new List<string>();
                var b4Speaker = new SentenceStreamSpeaker(b4Speech, "en-GB", speakEnabled: false, onTextChunk: emittedB4.Add);
                foreach (string tok in new[] { "Distance is ", "98.5 LY", " to Sol", " and Dr.", " Smith", " arrived", " safely.", " Ready", " for jump.\n", "Second", " line here [[ACTION:BIND|LandingGearToggle]]", "<think>hidden</think>", " Done." })
                    b4Speaker.Append(tok);
                b4Speaker.FlushRemaining();
                string joinedB4 = string.Concat(emittedB4);
                Assert(joinedB4.Contains("98.5 LY to Sol and Dr. Smith arrived safely.", StringComparison.Ordinal) &&
                       joinedB4.Contains("Ready for jump.", StringComparison.Ordinal) &&
                       joinedB4.Contains("Second line here", StringComparison.Ordinal) &&
                       joinedB4.Contains("Done.", StringComparison.Ordinal) &&
                       !joinedB4.Contains("ACTION", StringComparison.Ordinal) &&
                       !joinedB4.Contains("hidden", StringComparison.Ordinal),
                    $"SentenceStreamSpeaker prose fast-path failed edge cases: '{joinedB4}'.");

                var boundaryOut = new List<string>();
                var boundarySpeaker = new SentenceStreamSpeaker(b4Speech, "en-GB", speakEnabled: false, onTextChunk: boundaryOut.Add);
                boundarySpeaker.Append("First line of text.\n");
                boundarySpeaker.Append("Second");
                Assert(boundaryOut.Count == 1 && boundaryOut[0] == "First line of text.",
                    $"Expected newline split across chunk boundary to emit immediately, got [{string.Join(" | ", boundaryOut)}].");
                boundarySpeaker.FlushRemaining();
                Assert(string.Concat(boundaryOut) == "First line of text. Second",
                    $"Expected remaining prose after newline split, got '{string.Concat(boundaryOut)}'.");

                var dotSpaceOut = new List<string>();
                var dotSpaceSpeaker = new SentenceStreamSpeaker(b4Speech, "en-GB", speakEnabled: false, onTextChunk: dotSpaceOut.Add);
                dotSpaceSpeaker.Append("Hello commander.");
                dotSpaceSpeaker.Append(" Ready.");
                dotSpaceSpeaker.FlushRemaining();
                Assert(dotSpaceOut.Count == 2 && dotSpaceOut[0] == "Hello commander." && dotSpaceOut[1] == " Ready.",
                    $"Expected pending period + leading space chunk to split cleanly, got [{string.Join(" | ", dotSpaceOut)}].");

                // ShipCovasProfileResolver.DetectRole cache stability and invalidation across ShipType, Modules, CargoCapacity (127->128), and Carrier
                var roleState = new ShipState { ShipType = "sidewinder", CargoCapacity = 127 };
                string rInit = ShipCovasProfileResolver.DetectRole(roleState);
                Assert(ShipCovasProfileResolver.DetectRole(roleState) == rInit,
                    "Cached DetectRole must return stable role on repeated calls.");
                var cargoState = new ShipState { ShipType = "sidewinder", CargoCapacity = 128 };
                Assert(ShipCovasProfileResolver.DetectRole(cargoState) == "trade",
                    "DetectRole cache must invalidate when CargoCapacity crosses 128.");
                var fdlState = new ShipState { ShipType = "ferdelance", CargoCapacity = 128 };
                Assert(ShipCovasProfileResolver.DetectRole(fdlState) == "combat",
                    "DetectRole cache must invalidate when ShipType changes.");
                var miningState = new ShipState
                {
                    ShipType = "ferdelance",
                    CargoCapacity = 128,
                    ShipModules = [new ShipModuleItem { Item = "int_refinery_size4_class1" }]
                };
                Assert(ShipCovasProfileResolver.DetectRole(miningState) == "mining",
                    "DetectRole cache must invalidate when ShipModules reference changes.");
                var carrierState = new ShipState { ShipType = "---", Carrier = new CarrierState { Name = "Test Carrier" } };
                Assert(ShipCovasProfileResolver.DetectRole(carrierState) == "carrier",
                    "DetectRole cache must invalidate when Carrier presence changes.");

                // AiTextUtilities *Normalized helpers parity & ClassifyPendingProposalVoiceCommand preNormalizedInput
                string normRepeat = AiTextUtilities.NormalizeVoiceMatchText("COVAS please say again", "COVAS");
                string normVision = AiTextUtilities.NormalizeVoiceMatchText("COVAS what's on my screen?", "COVAS");
                string normMission = AiTextUtilities.NormalizeVoiceMatchText("COVAS scan mission board", "COVAS");
                string normPioneer = AiTextUtilities.NormalizeVoiceMatchText("COVAS check bartender", "COVAS");
                string normConfirm = AiTextUtilities.NormalizeVoiceMatchText("COVAS confirmar todo", "COVAS");
                Assert(AiTextUtilities.IsRepeatVoiceCommandNormalized(normRepeat) &&
                       AiTextUtilities.IsScreenVisionPromptNormalized(normVision) &&
                       AiTextUtilities.IsMissionBoardVisionPromptNormalized(normMission) &&
                       AiTextUtilities.IsPioneerVisionPromptNormalized(normPioneer) &&
                       AiConfigProposalManager.ClassifyPendingProposalVoiceCommand("COVAS confirmar todo", "COVAS", allowShortYesNo: true, preNormalizedInput: normConfirm) == AiCopilotService.ProposalVoiceAction.ConfirmAll,
                    "Normalized prompt helpers and ClassifyPendingProposalVoiceCommand preNormalizedInput must match raw helpers.");

                // Source-contract assertions for Block 4 optimizations
                string repoRootB4Opt = FindRepoRoot();
                string speakerSrc = ReadRepoPathCached(Path.Combine(repoRootB4Opt, "HUDnopy.Core", "Services", "AiCopilot", "SentenceStreamSpeaker.cs"));
                string resolverSrc = ReadRepoPathCached(Path.Combine(repoRootB4Opt, "HUDnopy.Core", "Services", "AiCopilot", "ShipCovasProfileResolver.cs"));
                string actionsSrc = ReadRepoPathCached(Path.Combine(repoRootB4Opt, "HUDnopy.Core", "Services", "AiCopilot", "AiCopilotService.Actions.cs"));
                string copilotSrc = ReadRepoPathCached(Path.Combine(repoRootB4Opt, "HUDnopy.Core", "Services", "AiCopilot", "AiCopilotService.cs"));

                Assert(speakerSrc.Contains("SentenceSplitChars", StringComparison.Ordinal) &&
                       speakerSrc.Contains("_proseScannedTo", StringComparison.Ordinal),
                    "SentenceStreamSpeaker must use SentenceSplitChars and _proseScannedTo prose fast-path.");
                Assert(resolverSrc.Contains("CachedShipRole", StringComparison.Ordinal),
                    "ShipCovasProfileResolver must cache DetectRole via CachedShipRole.");
                Assert(actionsSrc.Contains("VoiceMacroAliasCache", StringComparison.Ordinal),
                    "AiCopilotService.Actions must cache normalized voice macro aliases via ConditionalWeakTable.");
                Assert(copilotSrc.Contains("ShouldHandleZeroTokenTacticalEvent", StringComparison.Ordinal) &&
                       copilotSrc.Contains("volatile bool _announcedFuelScoopFull", StringComparison.Ordinal) &&
                       copilotSrc.Contains("streamSpeaker: null", StringComparison.Ordinal),
                    "AiCopilotService must include Journal/telemetry fast-paths and pass streamSpeaker: null on silent batch LLM calls.");

                // Pass-2: ExtractGeminiReplyText single-part fast-path + CadetTutorService lock-free completion fast-paths
                using (var singleDoc = JsonDocument.Parse("""{"candidates":[{"content":{"parts":[{"text":"  hello  "}]}}]}"""))
                {
                    Assert(AiTextUtilities.ExtractGeminiReplyText(singleDoc.RootElement, preserveWhitespace: true) == "  hello  " &&
                           AiTextUtilities.ExtractGeminiReplyText(singleDoc.RootElement, preserveWhitespace: false) == "hello",
                        "ExtractGeminiReplyText single-part fast-path must honor preserveWhitespace.");
                }
                using (var multiDocB4 = JsonDocument.Parse("""{"candidates":[{"content":{"parts":[{"thought":true,"text":"secret"},{"text":"Hello "},{"text":"CMDR"}]}}]}"""))
                {
                    Assert(AiTextUtilities.ExtractGeminiReplyText(multiDocB4.RootElement, preserveWhitespace: true) == "Hello CMDR",
                        "ExtractGeminiReplyText must skip thoughts and concatenate multiple visible parts.");
                }

                string cadetSrcB4Opt = ReadRepoPathCached(Path.Combine(repoRootB4Opt, "HUDnopy.Core", "Services", "AiCopilot", "CadetTutorService.cs"));
                string aiTextSrcB4Opt = ReadRepoPathCached(Path.Combine(repoRootB4Opt, "HUDnopy.Core", "Services", "AiCopilot", "AiTextUtilities.cs"));
                Assert(cadetSrcB4Opt.Contains("RefreshCompletedFlagsLocked", StringComparison.Ordinal) &&
                       cadetSrcB4Opt.Contains("_allMilestonesCompleted", StringComparison.Ordinal) &&
                       cadetSrcB4Opt.Contains("_highGCompleted", StringComparison.Ordinal) &&
                       aiTextSrcB4Opt.Contains("StringBuilder? sb = null;", StringComparison.Ordinal),
                    "Block 4 Pass-2 optimization contracts failed (CadetTutorService flags / ExtractGeminiReplyText fast-path).");
            }
            finally
            {
                try { Directory.Delete(b4OptTempDir, recursive: true); } catch { }
            }
        }

        // 45. Block 5 Optimizations: LoreRadar snapshot/pos cache, Buckyball idle snapshot cache,
        // PlanetaryNav lock-free fast-path, ExpeditionAnalytics RAM-first SQLite bypass, and BoxelSurvey session FID cache
        {
            string b5OptTempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_b5_opt_{Guid.NewGuid():N}");
            Directory.CreateDirectory(b5OptTempDir);
            try
            {
                var b5Cfg = new ConfigService(Path.Combine(b5OptTempDir, "config.json"));
                var b5Bindings = new BindingsService(b5Cfg);
                using var b5Input = new InputSimulatorService(b5Bindings, b5Cfg);
                var b5Hub = new GameEventHub();
                using var b5Watcher = new EliteFileWatcherService(b5Cfg, b5Input, b5Hub, autoStart: false);

                // LoreRadarService: snapshot cache hit & invalidation on StarPos, MarkVisited, privacy, and language
                using var b5Lore = new LoreRadarService(Path.Combine(b5OptTempDir, "lore"), b5Watcher, b5Hub, () => "en-GB");
                b5Watcher.ApplyCapiEnrichment(static s => s.StarPos = [0.0, 0.0, 0.0]);
                var loreSnap1 = b5Lore.GetSnapshot(hideSensitiveLocation: false, language: "en-GB");
                var loreSnap2 = b5Lore.GetSnapshot(hideSensitiveLocation: false, language: "en-GB");
                Assert(ReferenceEquals(loreSnap1, loreSnap2),
                    "LoreRadarService.GetSnapshot must return cached snapshot when StarPos/version/privacy/language match.");
                Assert(!ReferenceEquals(loreSnap1, b5Lore.GetSnapshot(hideSensitiveLocation: true, language: "en-GB")) &&
                       !ReferenceEquals(loreSnap1, b5Lore.GetSnapshot(hideSensitiveLocation: false, language: "es-ES")),
                    "LoreRadarService.GetSnapshot cache must key on hideSensitiveLocation and language.");
                b5Watcher.ApplyCapiEnrichment(static s => s.StarPos = [10.0, 0.0, 0.0]);
                var loreSnapMoved = b5Lore.GetSnapshot(hideSensitiveLocation: false, language: "en-GB");
                Assert(!ReferenceEquals(loreSnap1, loreSnapMoved),
                    "LoreRadarService.GetSnapshot cache must invalidate when StarPos changes.");
                b5Lore.MarkVisited(LoreRadarCatalog.Sites[0].Id, true);
                var loreSnapVisited = b5Lore.GetSnapshot(hideSensitiveLocation: false, language: "en-GB");
                Assert(!ReferenceEquals(loreSnapMoved, loreSnapVisited) && loreSnapVisited.TotalVisitedCount == 1,
                    "LoreRadarService.GetSnapshot cache must invalidate when visited state mutates.");

                // BuckyballTimerService: idle snapshot cache hit & invalidation on ShipType/StartManualRun/ResetRun
                using var b5Bucky = new BuckyballTimerService(Path.Combine(b5OptTempDir, "bucky"), b5Watcher, b5Hub, () => "en-GB");
                b5Watcher.ApplyCapiEnrichment(static s => s.ShipType = "asp");
                var buckyIdle1 = b5Bucky.GetSnapshot();
                var buckyIdle2 = b5Bucky.GetSnapshot();
                Assert(ReferenceEquals(buckyIdle1, buckyIdle2),
                    "BuckyballTimerService.GetSnapshot must return cached snapshot while idle.");
                b5Watcher.ApplyCapiEnrichment(static s => s.ShipType = "mandalay");
                var buckyShipChanged = b5Bucky.GetSnapshot();
                Assert(!ReferenceEquals(buckyIdle1, buckyShipChanged) && buckyShipChanged.CurrentShipType == "mandalay",
                    "BuckyballTimerService idle cache must invalidate when ShipType changes.");
                b5Bucky.StartManualRun();
                var buckyActive1 = b5Bucky.GetSnapshot();
                var buckyActive2 = b5Bucky.GetSnapshot();
                Assert(buckyActive1.IsRunActive && !ReferenceEquals(buckyActive1, buckyActive2),
                    "BuckyballTimerService must not cache snapshots while a run is active.");
                b5Bucky.ResetRun();
                var buckyReset = b5Bucky.GetSnapshot();
                Assert(!buckyReset.IsRunActive && !ReferenceEquals(buckyActive1, buckyReset),
                    "BuckyballTimerService must invalidate cache on ResetRun.");

                // PlanetaryNavigationAssistService: lock-free fast-path when !HasLatLong && !_hasTarget
                using var b5PlanNav = new PlanetaryNavigationAssistService(b5Cfg, b5Watcher);
                var offSurfaceState = new ShipState();
                var navSnap1 = b5PlanNav.EvaluateState(offSurfaceState);
                var navSnap2 = b5PlanNav.EvaluateState(offSurfaceState);
                Assert(ReferenceEquals(navSnap1, navSnap2),
                    "PlanetaryNavigationAssistService.EvaluateState fast-path must reuse snapshot when off-surface with no target.");
                b5Cfg.Current.EnableSurfaceVoiceGuidance = !b5Cfg.Current.EnableSurfaceVoiceGuidance;
                var navSnapVoiceChanged = b5PlanNav.EvaluateState(offSurfaceState);
                Assert(!ReferenceEquals(navSnap1, navSnapVoiceChanged) &&
                       navSnapVoiceChanged.VoiceGuidanceEnabled == b5Cfg.Current.EnableSurfaceVoiceGuidance,
                    "PlanetaryNavigationAssistService fast-path must detect voice guidance config changes.");
                var (setOk, _) = b5PlanNav.SetTarget(12.34, 56.78, "OptBase");
                Assert(setOk && b5PlanNav.Current.HasTarget && b5PlanNav.EvaluateState(offSurfaceState).HasTarget,
                    "PlanetaryNavigationAssistService fast-path must bypass when a target is set.");

                // ExpeditionAnalyticsService: warm RAM cache preserves CacheHits and ReindexedFiles == 0
                string expOptDir = Path.Combine(b5OptTempDir, "exp-journals");
                Directory.CreateDirectory(expOptDir);
                string jOptPath = Path.Combine(expOptDir, "Journal.2026-06-01T120000.01.log");
                File.WriteAllText(jOptPath, string.Join("\n",
                    """{"timestamp":"2026-06-01T12:00:00Z","event":"LoadGame","Commander":"OptCmdr","FID":"F9001"}""",
                    """{"timestamp":"2026-06-01T12:01:00Z","event":"FSDJump","StarSystem":"Sol","StarPos":[0,0,0],"JumpDist":12.5}""",
                    """{"timestamp":"2026-06-01T12:02:00Z","event":"Scan","BodyName":"Sol 3","PlanetClass":"Earthlike body"}"""));
                using (var idxStore = new HUDnopy.Storage.Indexing.JournalIndexStore(Path.Combine(b5OptTempDir, "exp-index.db")))
                {
                    ExpeditionAnalyticsService.ClearInMemoryCachesForTests();
                    var exp1 = await ExpeditionAnalyticsService.AnalyzeFolderAsync(expOptDir, maxFiles: 10, commanderFidFilter: "F9001", indexStore: idxStore);
                    var exp2 = await ExpeditionAnalyticsService.AnalyzeFolderAsync(expOptDir, maxFiles: 10, commanderFidFilter: "F9001", indexStore: idxStore);
                    Assert(exp1.TotalJumps == 1 && exp2.TotalJumps == 1 &&
                           exp1.EarthLikeWorlds == 1 && exp2.EarthLikeWorlds == 1 &&
                           ExpeditionAnalyticsService.LastIndexRunStats is { CacheHits: 1, ReindexedFiles: 0 },
                        $"ExpeditionAnalyticsService RAM-first path must preserve totals and cache hits (stats={ExpeditionAnalyticsService.LastIndexRunStats}).");

                    var tr1 = await ExpeditionAnalyticsService.AnalyzeTrophiesAndHeatmapAsync(expOptDir, maxFiles: 10, commanderFidFilter: "F9001", indexStore: idxStore);
                    var tr2 = await ExpeditionAnalyticsService.AnalyzeTrophiesAndHeatmapAsync(expOptDir, maxFiles: 10, commanderFidFilter: "F9001", indexStore: idxStore);
                    Assert(tr1.LongestJumpSystem == "Sol" && tr2.LongestJumpSystem == "Sol" &&
                           ExpeditionAnalyticsService.LastIndexRunStats is { CacheHits: 1, ReindexedFiles: 0 },
                        $"AnalyzeTrophiesAndHeatmapAsync RAM-first path must preserve trophies and cache hits (stats={ExpeditionAnalyticsService.LastIndexRunStats}).");
                }

                // BoxelSurveyService: multi-part session (.01 LoadGame FID + .02 boxel jump) via sessionFidCache
                string boxelOptDir = Path.Combine(b5OptTempDir, "boxel-journals");
                Directory.CreateDirectory(boxelOptDir);
                File.WriteAllText(
                    Path.Combine(boxelOptDir, "Journal.2026-06-02T100000.01.log"),
                    """{"timestamp":"2026-06-02T10:00:00Z","event":"LoadGame","Commander":"BoxelCmdr","FID":"F5555"}""");
                File.WriteAllText(
                    Path.Combine(boxelOptDir, "Journal.2026-06-02T100000.02.log"),
                    """{"timestamp":"2026-06-02T10:15:00Z","event":"FSDJump","StarSystem":"Dryau Ausms KG-Y e1-7"}""");
                var boxelMatch = BoxelSurveyService.CollectVisitedSystemsInBoxel(
                    boxelOptDir, "Dryau Ausms KG-Y e1-", new ShipState { CommanderFid = "F5555" });
                var boxelMismatch = BoxelSurveyService.CollectVisitedSystemsInBoxel(
                    boxelOptDir, "Dryau Ausms KG-Y e1-", new ShipState { CommanderFid = "F9999" });
                Assert(boxelMatch.Contains("Dryau Ausms KG-Y e1-7") && !boxelMismatch.Contains("Dryau Ausms KG-Y e1-7"),
                    "BoxelSurveyService session FID cache must include matching multi-part .02.log and exclude mismatched FID.");

                // Source-contract assertions for Block 5 optimizations
                string repoRootB5Opt = FindRepoRoot();
                string expSrcDir = Path.Combine(repoRootB5Opt, "HUDnopy.Core", "Services", "Exploration");
                Assert(ReadRepoPathCached(Path.Combine(expSrcDir, "LoreRadarService.cs")).Contains("LastPosKey", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(expSrcDir, "LoreRadarService.cs")).Contains("_cachedSnapshot", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(expSrcDir, "BuckyballTimerService.cs")).Contains("_cachedIdleSnapshot", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(expSrcDir, "PlanetaryNavigationAssistService.cs")).Contains("volatile bool _hasTarget", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(expSrcDir, "ExpeditionAnalyticsService.cs")).Contains("ramMissKeys", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(expSrcDir, "BoxelSurveyService.cs")).Contains("ResolveSessionCommanderFid", StringComparison.Ordinal),
                    "Block 5 optimization contracts failed.");
            }
            finally
            {
                try { Directory.Delete(b5OptTempDir, recursive: true); } catch { }
            }
        }

        // --- 46. v1.3.1 Block 6 optimization regression checks ---
        {
            string b6OptTempDir = Path.Combine(Path.GetTempPath(), $"hudnopy-b6opt-{Guid.NewGuid():N}");
            Directory.CreateDirectory(b6OptTempDir);
            var prevFactoryB6Opt = HttpClientHeaderDefaults.TestHttpHandlerFactory;
            int outboundCalls = 0;
            try
            {
                HttpClientHeaderDefaults.TestHttpHandlerFactory = () => new CallbackTestHttpHandler((_, _) =>
                {
                    Interlocked.Increment(ref outboundCalls);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
                    });
                });

                var b6OptCfg = CreateIsolatedConfig(b6OptTempDir, "b6opt-cfg.json");
                var b6OptHub = new GameEventHub();
                var b6OptBindings = new BindingsService(b6OptCfg);
                var b6OptInput = new InputSimulatorService(b6OptBindings, b6OptCfg);
                using var b6OptWatcher = new EliteFileWatcherService(b6OptCfg, b6OptInput, b6OptHub);
                using var b6OptSpansh = new SpanshSystemDataService(b6OptCfg, b6OptWatcher, cacheDirectory: Path.Combine(b6OptTempDir, "spansh"));
                using var b6OptBgs = new HUDnopy.Services.Integrations.EliteBgsWatchlistService(b6OptCfg, b6OptWatcher);
                using var b6OptDiscord = new HUDnopy.Services.Integrations.DiscordIntegrationService(b6OptCfg, b6OptWatcher, b6OptHub, b6OptBgs);
                using var b6OptPush = new HUDnopy.Services.Integrations.MobilePushNotificationService(b6OptCfg, b6OptWatcher, b6OptHub, discord: b6OptDiscord);
                using var b6OptCanonn = new HUDnopy.Services.Integrations.EdastroCanonnService(b6OptCfg, b6OptWatcher, b6OptHub);
                using var b6OptComm = new CommunitySyncService(b6OptCfg, b6OptWatcher, b6OptHub);

                // 1. Spansh disabled fast-path stays Disabled; toggling on & Save() bypasses fast-path; toggling off returns Disabled
                Assert(b6OptSpansh.State.Status == SpanshSystemDataStatus.Disabled,
                    "SpanshSystemDataService must start Disabled when opt-in is false.");
                b6OptCfg.Current.EnableSpanshSystemData = true;
                b6OptCfg.Save();
                Assert(b6OptSpansh.State.Status == SpanshSystemDataStatus.WaitingForSystem,
                    "Enabling SpanshSystemDataService must bypass disabled fast-path and move to WaitingForSystem.");
                b6OptCfg.Current.EnableSpanshSystemData = false;
                b6OptCfg.Save();
                Assert(b6OptSpansh.State.Status == SpanshSystemDataStatus.Disabled,
                    "Disabling SpanshSystemDataService must return state to Disabled.");

                // 2. Non-matching live events + historical non-startup events trigger zero outbound calls
                b6OptCfg.Current.EnableMobilePush = true;
                b6OptCfg.Current.PushOnValuableDiscovery = true;
                b6OptCfg.Current.PushNtfyUrl = "https://ntfy.sh/hudnopy-b6opt-none";
                b6OptCfg.Current.EnableDiscord = true;
                b6OptCfg.Current.DiscordWebhookOnElw = true;
                b6OptCfg.Current.DiscordWebhookUrl = "https://discord.com/api/webhooks/123456/abcdef";
                b6OptCfg.Current.EnableCanonnUpload = true;
                b6OptCfg.Current.EnableInaraSync = true;
                b6OptCfg.Current.InaraApiKey = "test-key-b6opt";
                b6OptCfg.Save();

                using var fuelDoc = JsonDocument.Parse("""{"event":"FuelScoop","Scooped":1.5}""");
                using var icyDoc = JsonDocument.Parse("""{"event":"Scan","BodyName":"Sol A 1","PlanetClass":"Icy body"}""");
                using var histMusicDoc = JsonDocument.Parse("""{"event":"Music","MusicTrack":"NoTrack"}""");
                b6OptHub.Publish(new GameJournalEvent("FuelScoop", DateTimeOffset.UtcNow, fuelDoc.RootElement.Clone()));
                b6OptHub.Publish(new GameJournalEvent("Scan", DateTimeOffset.UtcNow, icyDoc.RootElement.Clone()));
                b6OptHub.Publish(new GameJournalEvent("Music", DateTimeOffset.UtcNow, histMusicDoc.RootElement.Clone(), IsHistorical: true));
                await Task.Delay(100);
                Assert(Volatile.Read(ref outboundCalls) == 0,
                    $"Block 6 pre-filters must suppress outbound calls for non-matching/historical events (calls={outboundCalls}).");

                // 3. Source-contract assertions for Block 6 optimizations
                string repoRootB6Opt = FindRepoRoot();
                string intDir = Path.Combine(repoRootB6Opt, "HUDnopy.Core", "Services", "Integrations");
                string commDir = Path.Combine(repoRootB6Opt, "HUDnopy.Core", "Services", "CommunitySync");
                string canonnSrc = ReadRepoPathCached(Path.Combine(intDir, "EdastroCanonnService.cs"));
                int canonnHandlerIdx = canonnSrc.IndexOf("private void OnJournalEventReceived(", StringComparison.Ordinal);
                Assert(canonnHandlerIdx >= 0, "EdastroCanonnService.OnJournalEventReceived must exist.");
                string canonnHandlerBody = canonnSrc[canonnHandlerIdx..];
                int canonnFilterIdx = canonnHandlerBody.IndexOf("CanonnSupportedEvents.Contains", StringComparison.Ordinal);
                int canonnPrivacyIdx = canonnHandlerBody.IndexOf("IsCanonnUploadPausedByPrivacy()", StringComparison.Ordinal);
                string commSvcSrc = ReadRepoPathCached(Path.Combine(commDir, "CommunitySyncService.cs"));
                int snapIdx = commSvcSrc.IndexOf("private void OnSnapshotFileUpdated(", StringComparison.Ordinal);
                Assert(snapIdx >= 0, "CommunitySyncService.OnSnapshotFileUpdated must exist.");
                string snapBody = commSvcSrc[snapIdx..];
                int snapFastExitIdx = snapBody.IndexOf("if (!_configService.Current.EnableEddnUpload)", StringComparison.Ordinal);
                int snapLockIdx = snapBody.IndexOf("lock (ConfigService.StateSyncRoot)", StringComparison.Ordinal);
                string galpediaSrc = ReadRepoPathCached(Path.Combine(intDir, "GalpediaService.cs"));
                string eddnSrc = ReadRepoPathCached(Path.Combine(commDir, "EddnSyncClient.cs"));
                string inaraSrc = ReadRepoPathCached(Path.Combine(commDir, "InaraSyncClient.cs"));
                Assert(ReadRepoPathCached(Path.Combine(commDir, "CommunitySyncHelpers.cs")).Contains("CaptureGlobalPrivacyFlagsLocked", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(intDir, "SpanshSystemDataService.cs")).Contains("volatile EvaluateFastPath? _evaluateFastPath", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(intDir, "SpanshSystemDataService.cs")).Contains("volatile SpanshSystemDataState _state", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(intDir, "MobilePushNotificationService.cs")).Contains("volatile TritiumAlertState _tritiumAlertState", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(intDir, "MobilePushNotificationService.cs")).Contains("isCarrierJumpEvent", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(intDir, "DiscordIntegrationService.cs")).Contains("CaptureGlobalPrivacyFlagsLocked", StringComparison.Ordinal) &&
                       commSvcSrc.Contains("gameEvent.EventType is not (\"FSDJump\" or \"Location\" or \"CarrierJump\" or \"LoadGame\")", StringComparison.Ordinal) &&
                       canonnFilterIdx >= 0 && canonnPrivacyIdx > canonnFilterIdx &&
                       inaraSrc.Contains("list ??= new List<Dictionary<string, object>>()", StringComparison.Ordinal) &&
                       galpediaSrc.Contains("volatile GalpediaEntry? _currentEntry", StringComparison.Ordinal) &&
                       galpediaSrc.Contains("volatile bool _isLoading", StringComparison.Ordinal) &&
                       commSvcSrc.Contains("volatile string _lastSyncStatus", StringComparison.Ordinal) &&
                       snapFastExitIdx >= 0 && snapLockIdx > snapFastExitIdx &&
                       eddnSrc.Contains("Volatile.Read(ref _uploadedCount)", StringComparison.Ordinal) &&
                       eddnSrc.Contains("volatile string _lastStatus", StringComparison.Ordinal) &&
                       inaraSrc.Contains("Volatile.Read(ref _uploadedCount)", StringComparison.Ordinal),
                    "Block 6 optimization contracts failed.");
            }
            finally
            {
                HttpClientHeaderDefaults.TestHttpHandlerFactory = prevFactoryB6Opt;
                try { Directory.Delete(b6OptTempDir, recursive: true); } catch { }
            }
        }

        // --- 47. v1.3.1 Block 7 optimization regression checks ---
        {
            string b7OptTempDir = Path.Combine(Path.GetTempPath(), $"hudnopy-b7opt-{Guid.NewGuid():N}");
            Directory.CreateDirectory(b7OptTempDir);
            try
            {
                var b7OptCfg = CreateIsolatedConfig(b7OptTempDir, "b7opt-cfg.json");
                var b7OptHub = new GameEventHub();
                var b7OptBindings = new BindingsService(b7OptCfg);
                var b7OptInput = new InputSimulatorService(b7OptBindings, b7OptCfg);
                using var b7OptWatcher = new EliteFileWatcherService(b7OptCfg, b7OptInput, b7OptHub);

                // 1. Versioned snapshot caches return identical references when unchanged and invalidate on mutation
                using var afk = new AfkGuardianService(b7OptWatcher, b7OptHub);
                var afk1 = afk.GetSnapshot("en-GB");
                var afk2 = afk.GetSnapshot("en-GB");
                Assert(ReferenceEquals(afk1, afk2), "AfkGuardianService.GetSnapshot must return cached snapshot when unchanged.");
                var afk3 = afk.SetFuelThresholdPercent(25.0);
                Assert(!ReferenceEquals(afk1, afk3) && Math.Abs(afk3.FuelThresholdPercent - 25.0) < 0.01,
                    "AfkGuardianService.SetFuelThresholdPercent must invalidate snapshot cache.");

                using var cqc = new CqcTrackerService(b7OptTempDir, b7OptWatcher, b7OptHub);
                var cqc1 = cqc.GetSnapshot("en-GB", hideCredits: false);
                var cqc2 = cqc.GetSnapshot("en-GB", hideCredits: false);
                Assert(ReferenceEquals(cqc1, cqc2), "CqcTrackerService.GetSnapshot must return cached snapshot when unchanged.");
                var cqc3 = cqc.AddManualMatch("Deathmatch", "Elevate", 5, 2, true);
                Assert(!ReferenceEquals(cqc1, cqc3) && cqc3.RecentMatches.Count == 1,
                    "CqcTrackerService.AddManualMatch must invalidate snapshot cache.");

                using var slf = new SlfCrewTrackerService(b7OptTempDir, b7OptWatcher, b7OptHub);
                var slf1 = slf.GetSnapshot("en-GB", hideCredits: false);
                var slf2 = slf.GetSnapshot("en-GB", hideCredits: false);
                Assert(ReferenceEquals(slf1, slf2), "SlfCrewTrackerService.GetSnapshot must return cached snapshot when unchanged.");

                using var ledger = new SessionLedgerService(b7OptHub, Path.Combine(b7OptTempDir, "session-ledger.json"));
                var led1 = ledger.GetSnapshot(hideCredits: false);
                var led2 = ledger.GetSnapshot(hideCredits: false);
                Assert(ReferenceEquals(led1, led2), "SessionLedgerService.GetSnapshot must return cached snapshot when unchanged.");
                using var bountyDoc = JsonDocument.Parse("""{"event":"Bounty","TotalReward":250000}""");
                ledger.RecordEvent("Bounty", bountyDoc.RootElement, DateTimeOffset.UtcNow);
                var led3 = ledger.GetSnapshot(hideCredits: false);
                var ledHidden = ledger.GetSnapshot(hideCredits: true);
                Assert(!ReferenceEquals(led1, led3) && led3.TotalNetCredits == 250000 && ledHidden.TotalNetCredits == 0,
                    "SessionLedgerService must invalidate cache on RecordEvent and isolate hideCredits.");

                using var pm = new CombatPostMortemService(b7OptTempDir, b7OptWatcher, b7OptHub);
                var pm1 = pm.GetSnapshot(false, "en-GB", false, false);
                var pm2 = pm.GetSnapshot(false, "en-GB", false, false);
                Assert(ReferenceEquals(pm1, pm2), "CombatPostMortemService.GetSnapshot must return cached snapshot when unchanged.");
                using var uaDoc = JsonDocument.Parse("""{"event":"UnderAttack","Target":"You"}""");
                b7OptHub.Publish(new GameJournalEvent("UnderAttack", DateTimeOffset.UtcNow, uaDoc.RootElement.Clone()));
                var pm3 = pm.GetSnapshot(false, "en-GB", false, false);
                Assert(!ReferenceEquals(pm1, pm3) && pm3.HasActiveIncident,
                    "CombatPostMortemService must update active incident and invalidate cache on UnderAttack.");

                // 2. NotorietyTrackerService caches idle snapshot, initializes decay anchor on 0 -> >0 transition and still decays
                using var noto = new NotorietyTrackerService(b7OptTempDir, b7OptWatcher, b7OptHub);
                var notoZero1 = noto.GetSnapshot("en-GB");
                var notoZero2 = noto.GetSnapshot("en-GB");
                Assert(ReferenceEquals(notoZero1, notoZero2), "NotorietyTrackerService.GetSnapshot must return cached snapshot at notoriety 0.");
                noto.SetNotoriety(1);
                var notoAfter = noto.AdvanceActiveGameSeconds(120, isGameActive: true);
                Assert(!ReferenceEquals(notoZero1, notoAfter) &&
                       notoAfter.NotorietyLevel == 1 &&
                       notoAfter.RemainingCurrentPointSeconds < NotorietyTrackerService.SecondsPerPoint - 100,
                    "NotorietyTrackerService must initialize decay state on 0 -> 1 transition and decay accurately.");

                // 2b. TacticalEncounterService lock-free Count & GetRecent(20) cache + invalidation
                using var enc = new TacticalEncounterService(b7OptHub, b7OptWatcher, Path.Combine(b7OptTempDir, "encounters.json"));
                var encList1 = enc.GetRecent(20, false, false);
                var encList2 = enc.GetRecent(20, false, false);
                Assert(ReferenceEquals(encList1, encList2) && enc.Count == 0,
                    "TacticalEncounterService.GetRecent(20) must return cached array when unchanged.");
                using var tgtDoc = JsonDocument.Parse("""{"event":"ShipTargeted","TargetLocked":true,"ScanStage":3,"PilotName":"CMDR TestOpt","Ship":"anaconda"}""");
                b7OptHub.Publish(new GameJournalEvent("ShipTargeted", DateTimeOffset.UtcNow, tgtDoc.RootElement.Clone()));
                var encList3 = enc.GetRecent(20, false, false);
                Assert(!ReferenceEquals(encList1, encList3) && enc.Count == 1 && encList3.Count == 1,
                    "TacticalEncounterService must update lock-free Count and invalidate GetRecent(20) cache on ShipTargeted.");

                // 3. AntiXeno, Powerplay, GroundCZ, CanopyBreach, FlightSafety remain functional
                using var ax = new AntiXenoTacticalService(b7OptWatcher, b7OptHub, b7OptCfg);
                using var pp = new PowerplayTacticalService(b7OptHub, b7OptWatcher);
                using var gcz = new GroundConflictZoneService(b7OptWatcher, b7OptHub);
                Assert(ReferenceEquals(gcz.Current, gcz.GetSnapshot(hideLocation: true, hideCredits: true)),
                    "GroundConflictZoneService.GetSnapshot must return Current without cloning when idle under privacy.");
                using var meritsDoc = JsonDocument.Parse("""{"event":"PowerplayMerits","Power":"Aisling Duval","MeritsGained":100,"TotalMerits":100}""");
                b7OptHub.Publish(new GameJournalEvent("PowerplayMerits", DateTimeOffset.UtcNow, meritsDoc.RootElement.Clone()));
                Assert(pp.Current.TotalMerits == 100, "PowerplayTacticalService must process tracked PowerplayMerits event.");
                using var depDoc = JsonDocument.Parse("""{"event":"DropshipDeploy","StarSystem":"Sol","Body":"Mars"}""");
                b7OptHub.Publish(new GameJournalEvent("DropshipDeploy", DateTimeOffset.UtcNow, depDoc.RootElement.Clone()));
                Assert(gcz.Current.Active, "GroundConflictZoneService must activate on DropshipDeploy.");

                var fsc = new FlightSafetyCopilotService();
                var (scoIdle, _) = fsc.Evaluate(new ShipState(), DateTimeOffset.UtcNow);
                Assert(!scoIdle.Active, "FlightSafetyCopilotService must return inactive SCO snapshot safely.");

                // 4. Source-contract assertions for Block 7 optimizations
                string repoRootB7Opt = FindRepoRoot();
                string tacDir = Path.Combine(repoRootB7Opt, "HUDnopy.Core", "Services", "TacticalAndSurvival");
                string opsDir = Path.Combine(repoRootB7Opt, "HUDnopy.Core", "Services", "Operations");
                Assert(ReadRepoPathCached(Path.Combine(tacDir, "CombatPostMortemService.cs")).Contains("TrackedJournalEvents.Contains", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(tacDir, "CombatPostMortemService.cs")).Contains("CachedPostMortemSnapshot", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(tacDir, "AntiXenoTacticalService.cs")).Contains("volatile bool _causticActive", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(tacDir, "AntiXenoTacticalService.cs")).Contains("LiveHandledEvents", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(tacDir, "CanopyBreachProtocolService.cs")).Contains("volatile bool _active", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(tacDir, "GroundConflictZoneService.cs")).Contains("volatile bool _needsRelogCheck", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(tacDir, "FlightSafetyCopilotService.cs")).Contains("volatile bool _hasScoSamples", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(tacDir, "NotorietyTrackerService.cs")).Contains("Volatile.Read(ref _notorietyLevel) <= 0", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(tacDir, "PowerplayTacticalService.cs")).Contains("TrackedJournalEvents.Contains", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(tacDir, "SlfCrewTrackerService.cs")).Contains("CachedSlfSnapshot", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(tacDir, "AfkGuardianService.cs")).Contains("CachedAfkSnapshot", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(tacDir, "CqcTrackerService.cs")).Contains("CachedCqcSnapshot", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(opsDir, "SessionLedgerService.cs")).Contains("TrackedEventTypes.Contains", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(opsDir, "SessionLedgerService.cs")).Contains("ActivityLabels", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(opsDir, "CommsHubService.cs")).Contains("DefaultPresets", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(opsDir, "CommsHubService.cs")).Contains("CachedCommsSnapshot", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(tacDir, "NotorietyTrackerService.cs")).Contains("CachedNotorietySnapshot", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(tacDir, "TacticalEncounterService.cs")).Contains("Volatile.Read(ref _recordCount)", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(tacDir, "TacticalEncounterService.cs")).Contains("Volatile.Read(ref _cachedRecentTop20)", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(opsDir, "FlightChecklistService.cs")).Contains("Volatile.Read(ref _cachedChecklist)", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(tacDir, "CanopyBreachProtocolService.cs")).Contains("string.IsNullOrWhiteSpace(snap.NearestRepairSystem)", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(tacDir, "WingSyncService.cs")).Contains("snap.Members.Count == 0", StringComparison.Ordinal),
                    "Block 7 optimization contracts failed.");
            }
            finally
            {
                try { Directory.Delete(b7OptTempDir, recursive: true); } catch { }
            }
        }

        // --- 48. v1.3.1 Block 8 optimization regression checks ---
        {
            string b8OptTempDir = Path.Combine(Path.GetTempPath(), $"hudnopy-b8opt-{Guid.NewGuid():N}");
            Directory.CreateDirectory(b8OptTempDir);
            try
            {
                // 1. WebServerService.BuildFullPayload caches pure evaluators & reflects direct scalar flag edits immediately
                var b8OptCfg = CreateIsolatedConfig(b8OptTempDir, "b8opt-cfg.json");
                await using (var b8Scope = await TestWebServerScope.StartAsync(b8OptCfg))
                {
                    var p1 = b8Scope.Server.BuildFullPayload();
                    var p2 = b8Scope.Server.BuildFullPayload();
                    Assert(ReferenceEquals(p1.BulkSalesTax, p2.BulkSalesTax) &&
                           ReferenceEquals(p1.Astrophotography, p2.Astrophotography) &&
                           ReferenceEquals(p1.StationQuickFlip, p2.StationQuickFlip) &&
                           ReferenceEquals(p1.PadSizeGuard, p2.PadSizeGuard) &&
                           ReferenceEquals(p1.DesktopDashboardLayout, p2.DesktopDashboardLayout),
                        "WebServerService.BuildFullPayload must reuse cached pure snapshots and dashboard layout when unchanged.");

                    b8OptCfg.Current.EnableDiscord = true;
                    var p3 = b8Scope.Server.BuildFullPayload();
                    var discordHealth = p3.ServiceHealth.FirstOrDefault(static h => h.Id == "discord");
                    Assert(p3.EnabledIntegrations.Discord && discordHealth is { Enabled: true },
                        "evalConfigSnapshot cache must immediately reflect direct EnableDiscord mutation without Save().");
                }

                // 2. HudnopyMcpServerService lock-free subscriber fast-path
                var mcpCfg = CreateIsolatedConfig(b8OptTempDir, "b8opt-mcp-cfg.json");
                mcpCfg.Current.EnableMcpServer = true;
                var mcpHub = new GameEventHub();
                var mcpBindings = new BindingsService(mcpCfg);
                var mcpInput = new InputSimulatorService(mcpBindings, mcpCfg);
                using var mcpWatcher = new EliteFileWatcherService(mcpCfg, mcpInput, mcpHub);
                using var mcpAlerts = new AlertService(mcpCfg, mcpWatcher, mcpHub);
                var mcpCtx = new HUDnopy.Services.Mcp.McpRuntimeContext
                {
                    Config = mcpCfg,
                    FileWatcher = mcpWatcher,
                    Alerts = mcpAlerts
                };
                using var mcp = new HUDnopy.Services.Mcp.HudnopyMcpServerService(mcpCtx) { BypassThrottleForTests = true };
                var initRes = mcp.HandleJsonRpc("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"test","version":"1.0"}}}""");
                Assert(initRes.SessionId is not null, "MCP initialize must allocate a session.");
                Assert(mcp.TryOpenSseStream(initRes.SessionId!, out var sub) == HUDnopy.Services.Mcp.McpSseOpenStatus.Opened && sub is not null,
                    "MCP SSE stream must open cleanly.");
                mcp.NotifyResourceUpdated(HUDnopy.Services.Mcp.McpServerConstants.ResourceShipState);
                Assert(!sub!.Reader.TryRead(out _),
                    "Unsubscribed MCP SSE stream must receive zero resource notifications.");
                string shipUri = HUDnopy.Services.Mcp.McpServerConstants.ResourceShipState;
                var subRes = mcp.HandleJsonRpc(
                    "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"resources/subscribe\",\"params\":{\"uri\":\"" + shipUri + "\"}}",
                    initRes.SessionId);
                Assert(subRes.HttpStatusCode == 200, "MCP resources/subscribe must succeed.");
                mcp.NotifyResourceUpdated(shipUri);
                Assert(sub.Reader.TryRead(out string? notifJson) && notifJson is not null && notifJson.Contains(shipUri, StringComparison.Ordinal),
                    "Subscribed MCP SSE stream must receive ShipState notification.");
                mcp.HandleJsonRpc(
                    "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"resources/unsubscribe\",\"params\":{\"uri\":\"" + shipUri + "\"}}",
                    initRes.SessionId);
                mcp.NotifyResourceUpdated(shipUri);
                Assert(!sub.Reader.TryRead(out _),
                    "Unsubscribing from ShipState must suppress subsequent resource notifications.");
                mcp.ReleaseSseStream(sub);

                // 3. Source-contract assertions for Block 8 optimizations
                string repoRootB8Opt = FindRepoRoot();
                string wsDir = Path.Combine(repoRootB8Opt, "HUDnopy.Core", "Services", "WebServer");
                string mcpDir = Path.Combine(repoRootB8Opt, "HUDnopy.Core", "Services", "Mcp");
                string wsCoreSrc = ReadRepoPathCached(Path.Combine(wsDir, "WebServerService.cs"));
                string wsSnapSrc = ReadRepoPathCached(Path.Combine(wsDir, "WebServerService.Snapshot.cs"));
                string mcpSrc = ReadRepoPathCached(Path.Combine(mcpDir, "HudnopyMcpServerService.cs"));
                Assert(wsCoreSrc.Contains("_cachedEvalConfig", StringComparison.Ordinal) &&
                       wsCoreSrc.Contains("_cachedScreenshots", StringComparison.Ordinal) &&
                       wsCoreSrc.Contains("_cachedLogbook", StringComparison.Ordinal) &&
                       wsCoreSrc.Contains("_cachedBulkSalesTax", StringComparison.Ordinal) &&
                       wsCoreSrc.Contains("_cachedAstrophotography", StringComparison.Ordinal) &&
                       wsCoreSrc.Contains("_cachedStationQuickFlip", StringComparison.Ordinal) &&
                       wsCoreSrc.Contains("_cachedPadSizeGuard", StringComparison.Ordinal) &&
                       wsCoreSrc.Contains("_cachedExobiologyGuide", StringComparison.Ordinal) &&
                       wsCoreSrc.Contains("_lastRadioSpectrumBytes", StringComparison.Ordinal) &&
                       wsSnapSrc.Contains("TrySerializeChangedSpectrumFrame", StringComparison.Ordinal) &&
                       wsSnapSrc.Contains("GetCachedLogbookEntries", StringComparison.Ordinal) &&
                       wsSnapSrc.Contains("GetCachedRecentScreenshots", StringComparison.Ordinal) &&
                       wsSnapSrc.Contains("ReadHardwareConfigAndPrivacy", StringComparison.Ordinal) &&
                       ReadRepoPathCached(Path.Combine(wsDir, "WebServerService.Endpoints.Hardware.cs")).Contains("ReadHardwareConfigAndPrivacy", StringComparison.Ordinal) &&
                       mcpSrc.Contains("_totalResourceSubCount", StringComparison.Ordinal) &&
                       mcpSrc.Contains("_shipStateTrailingUntilTick", StringComparison.Ordinal),
                    "Block 8 optimization contracts failed.");
            }
            finally
            {
                try { Directory.Delete(b8OptTempDir, recursive: true); } catch { }
            }
        }

        // 49. Block 9 Optimizations: rAF WS coalescing, hidden-tab pause, cached Intl formatters, memoized cargo/missions/locker/panels, spectrum cache, no per-tick getComputedStyle/offsetParent
        {
            string repoRootB9Opt = FindRepoRoot();
            string webJsDir = Path.Combine(repoRootB9Opt, "Web", "js");
            string wsJs = ReadRepoPathCached(Path.Combine(webJsDir, "ws.js"));
            string utilsJs = ReadRepoPathCached(Path.Combine(webJsDir, "utils.js"));
            string helpersJs = ReadRepoPathCached(Path.Combine(webJsDir, "render-helpers.js"));
            string opsJs = ReadRepoPathCached(Path.Combine(webJsDir, "operations.js"));
            string coreJs = ReadRepoPathCached(Path.Combine(webJsDir, "render-core.js"));
            string panelsJs = ReadRepoPathCached(Path.Combine(webJsDir, "render-panels.js"));
            string audioJs = ReadRepoPathCached(Path.Combine(webJsDir, "audio-radio.js"));
            string avionicsJs = ReadRepoPathCached(Path.Combine(webJsDir, "avionics-maps.js"));

            Assert(wsJs.Contains("function scheduleStateRender(", StringComparison.Ordinal) &&
                   wsJs.Contains("function flushPendingStateRender(", StringComparison.Ordinal) &&
                   wsJs.Contains("pendingWsStatePayload", StringComparison.Ordinal) &&
                   wsJs.Contains("requestAnimationFrame", StringComparison.Ordinal) &&
                   wsJs.Contains("document.hidden", StringComparison.Ordinal),
                "Web/js/ws.js must coalesce WebSocket state renders with requestAnimationFrame and pause when document.hidden.");

            Assert(utilsJs.Contains("export function formatDecimal(", StringComparison.Ordinal) &&
                   utilsJs.Contains("export function formatLocalHm(", StringComparison.Ordinal) &&
                   utilsJs.Contains("'filterCat:' + id", StringComparison.Ordinal),
                "Web/js/utils.js must expose cached formatDecimal/formatLocalHm helpers and memoize updateFilterCategories.");

            Assert(helpersJs.Contains("state.lastNavMenuPos", StringComparison.Ordinal) &&
                   helpersJs.Contains("state.renderSigs.get('activeAlertBanner')", StringComparison.Ordinal) &&
                   !ExtractJsFunctionBody(helpersJs, "export function renderHeaderModules(").Contains("JSON.stringify", StringComparison.Ordinal),
                "Web/js/render-helpers.js must guard applyNavigationMenuPosition/activeAlertBanner and avoid JSON.stringify in renderHeaderModules.");

            Assert(opsJs.Contains("state.renderSigs.get('backpackTableBody')", StringComparison.Ordinal) &&
                   !opsJs.Contains("render-helpers.js", StringComparison.Ordinal),
                "Web/js/operations.js must memoize backpackTableBody via state.renderSigs without importing render-helpers.js.");

            Assert(coreJs.Contains("renderMemoized('webCargoTradeProfit'", StringComparison.Ordinal) &&
                   coreJs.Contains("renderMemoized('webMissionsSummary'", StringComparison.Ordinal) &&
                   coreJs.Contains("renderMemoized('webGalaxyStatus'", StringComparison.Ordinal) &&
                   coreJs.Contains("renderMemoized('webMarketColonisationSummary'", StringComparison.Ordinal) &&
                   coreJs.Contains("formatDecimal(", StringComparison.Ordinal) &&
                   coreJs.Contains("formatLocalHm(", StringComparison.Ordinal) &&
                   coreJs.Contains("state.lastDocTitle", StringComparison.Ordinal) &&
                   coreJs.Contains("state.lastThemeColorMeta", StringComparison.Ordinal),
                "Web/js/render-core.js must memoize cargo/missions/galaxy/colonisation summaries, use cached Intl helpers, and guard title/theme-color writes.");

            Assert(!ExtractJsFunctionBody(panelsJs, "export function renderSpansh(").Contains("JSON.stringify", StringComparison.Ordinal) &&
                   !ExtractJsFunctionBody(panelsJs, "export function renderCarrier(").Contains("JSON.stringify", StringComparison.Ordinal) &&
                   !ExtractJsFunctionBody(panelsJs, "export function renderCustomDeckTabs(").Contains("JSON.stringify", StringComparison.Ordinal) &&
                   panelsJs.Contains("state.lastDeckStateSig", StringComparison.Ordinal),
                "Web/js/render-panels.js must avoid JSON.stringify in renderSpansh/renderCarrier/renderCustomDeckTabs and track lastDeckStateSig.");

            Assert(audioJs.Contains("const _spectrumCache = new Map()", StringComparison.Ordinal) &&
                   audioJs.Contains("lastScales", StringComparison.Ordinal),
                "Web/js/audio-radio.js must cache spectrum DOM nodes and skip redundant style.transform writes.");

            string exoRadarBody = ExtractJsFunctionBody(avionicsJs, "export function renderWebExoRadar(");
            string routeStarMapBody = ExtractJsFunctionBody(avionicsJs, "export function renderWebRouteStarMap(");
            string explJs = ReadRepoPathCached(Path.Combine(webJsDir, "render-exploration.js"));
            Assert(avionicsJs.Contains("function isElementInActiveView(", StringComparison.Ordinal) &&
                   routeStarMapBody.Contains("isElementInActiveView(canvas)", StringComparison.Ordinal) &&
                   exoRadarBody.Contains("isElementInActiveView(canvas)", StringComparison.Ordinal) &&
                   exoRadarBody.Contains("_exoRadarAccentKey !== accentKey", StringComparison.Ordinal) &&
                   avionicsJs.Contains("state.renderSigs.get('webSurfaceGuidance')", StringComparison.Ordinal) &&
                   avionicsJs.Contains("segIn:bgs", StringComparison.Ordinal) &&
                   avionicsJs.Contains("segIn:mining", StringComparison.Ordinal) &&
                   avionicsJs.Contains("segIn:col", StringComparison.Ordinal) &&
                   avionicsJs.Contains("segIn:cargo", StringComparison.Ordinal),
                "Web/js/avionics-maps.js must gate canvas repaints with isElementInActiveView, cache --hud-accent in renderWebExoRadar, memoize webSurfaceGuidance, and pre-memoize segmented bars.");

            string renderOpsJs = ReadRepoPathCached(Path.Combine(webJsDir, "render-operations.js"));
            Assert(panelsJs.Contains("state.renderSigs.get('webCarrierTritium')", StringComparison.Ordinal) &&
                   panelsJs.Contains("webMacroDeckRev", StringComparison.Ordinal) &&
                   panelsJs.Contains("marketCatIn", StringComparison.Ordinal) &&
                   panelsJs.Contains("profileCatIn", StringComparison.Ordinal) &&
                   !ExtractJsFunctionBody(panelsJs, "export function renderWebTimedMacros(").Contains("JSON.stringify", StringComparison.Ordinal) &&
                   renderOpsJs.Contains("renderMemoized('webStoredModulesTableBody'", StringComparison.Ordinal) &&
                   !renderOpsJs.Contains("sourceRows.filter(", StringComparison.Ordinal) &&
                   audioJs.Contains("state.renderSigs.get('webRadioStatus')", StringComparison.Ordinal) &&
                   explJs.Contains("state.renderSigs.get('webJumpSandbox')", StringComparison.Ordinal) &&
                   coreJs.Contains("const EXPLORATION_EVENT_TYPES = new Set(", StringComparison.Ordinal),
                "Block 9 Pass-2/Pass-3 contracts failed: tritium/jump/macro/market/profile/stored/radio memoization and hoisted EXPLORATION_EVENT_TYPES.");

            static string ExtractJsFunctionBody(string source, string marker)
            {
                int start = source.IndexOf(marker, StringComparison.Ordinal);
                if (start < 0) return "";
                int nextExport = source.IndexOf("\nexport ", start + marker.Length, StringComparison.Ordinal);
                return nextExport < 0 ? source[start..] : source[start..nextExport];
            }
        }

        // 50. Block 10 Optimizations: per-tick privacy cache, evaluator pre-checks, ReferenceEquals snapshot fast-paths, cached header/health/telemetry UI
        {
            string repoRootB10Opt = FindRepoRoot();
            string deskDir = Path.Combine(repoRootB10Opt, "HUDnopy.Desktop");
            string mwDir = Path.Combine(deskDir, "UI", "MainWindow");
            string mwXamlCs = ReadRepoPathCached(Path.Combine(deskDir, "MainWindow.xaml.cs"));
            string mwOps = ReadRepoPathCached(Path.Combine(mwDir, "MainWindow.Operations.cs"));
            string mwExp = ReadRepoPathCached(Path.Combine(mwDir, "MainWindow.ExplorationAndLore.cs"));
            string mwTac = ReadRepoPathCached(Path.Combine(mwDir, "MainWindow.TacticalAndUtilities.cs"));
            string mwSet = ReadRepoPathCached(Path.Combine(mwDir, "MainWindow.SettingsAndAlerts.cs"));
            string mwInt = ReadRepoPathCached(Path.Combine(mwDir, "MainWindow.Integrations.cs"));
            string mwLoc = ReadRepoPathCached(Path.Combine(mwDir, "MainWindow.Localization.cs"));
            string mwTel = ReadRepoPathCached(Path.Combine(mwDir, "MainWindow.Telemetry.cs"));

            Assert(mwXamlCs.Contains("_activeTickPrivacy", StringComparison.Ordinal) &&
                   mwXamlCs.Contains("_activeTickPrivacy = null;", StringComparison.Ordinal),
                "MainWindow.xaml.cs must scope _activeTickPrivacy inside UpdateShipUi.");

            Assert(mwOps.Contains("_lastBartenderWishlistIds", StringComparison.Ordinal) &&
                   mwOps.Contains("_lastAsteroidRespawnsSnap", StringComparison.Ordinal) &&
                   mwOps.Contains("_lastCommsSnap", StringComparison.Ordinal) &&
                   mwOps.Contains("_lastTargetUiRef", StringComparison.Ordinal) &&
                   mwOps.Contains("_lastCombatSessionKey", StringComparison.Ordinal) &&
                   mwOps.Contains("_lastBulkTaxInputKey", StringComparison.Ordinal) &&
                   mwOps.Contains("_lastPaxAdvisorInputKey", StringComparison.Ordinal) &&
                   mwOps.Contains("_lastCopilotTacticalKey", StringComparison.Ordinal),
                "MainWindow.Operations.cs must cache wishlist IDs, snapshot refs, target/combat, bulk tax, passenger advisor, and copilot tactical UI.");

            Assert(mwExp.Contains("_lastAstroInputKey", StringComparison.Ordinal) &&
                   mwExp.Contains("_lastCodexSnap", StringComparison.Ordinal) &&
                   mwExp.Contains("_lastLoreSnap", StringComparison.Ordinal) &&
                   mwExp.Contains("_lastBuckyballSnap", StringComparison.Ordinal) &&
                   mwExp.Contains("_lastPadGuardInputKey", StringComparison.Ordinal) &&
                   mwExp.Contains("_lastSurfaceCoordsKey", StringComparison.Ordinal) &&
                   mwExp.Contains("_lastPlanetaryNavUiKey", StringComparison.Ordinal),
                "MainWindow.ExplorationAndLore.cs must add pre-eval and ReferenceEquals fast-paths plus surface/planetary UI caches.");

            Assert(mwTac.Contains("_lastNotorietySnap", StringComparison.Ordinal) &&
                   mwTac.Contains("_lastSlfCrewSnap", StringComparison.Ordinal) &&
                   mwTac.Contains("_lastPostMortemSnap", StringComparison.Ordinal) &&
                   mwTac.Contains("_lastAfkGuardianSnap", StringComparison.Ordinal) &&
                   mwTac.Contains("_lastCadetTutorSnap", StringComparison.Ordinal) &&
                   mwTac.Contains("_lastCqcTrackerSnap", StringComparison.Ordinal),
                "MainWindow.TacticalAndUtilities.cs must add ReferenceEquals fast-paths for all 6 snapshot renderers.");

            Assert(mwSet.Contains("_cachedHeaderTelemetryConfig", StringComparison.Ordinal) &&
                   mwSet.Contains("widgets.Count == 0 && _lastPluginWidgetsSig.Length == 0 && !_hasActivePluginWidgets", StringComparison.Ordinal) &&
                   mwInt.Contains("sanitizedStateOverride", StringComparison.Ordinal) &&
                   mwInt.Contains("_lastServiceHealthRawSig", StringComparison.Ordinal) &&
                   mwLoc.Contains("_lastSarCargoSource", StringComparison.Ordinal) &&
                   mwLoc.Contains("_lastMaterialsStatusKey", StringComparison.Ordinal) &&
                   mwTel.Contains("FindCurrentWaypointIndex(", StringComparison.Ordinal) &&
                   mwTel.Contains("_lastOnFootUiKey", StringComparison.Ordinal) &&
                   mwTel.Contains("_lastNavSurfaceKey", StringComparison.Ordinal) &&
                   mwTel.Contains("_lastRouteSummaryKey", StringComparison.Ordinal) &&
                   mwTel.Contains("_lastDashActivitySource", StringComparison.Ordinal) &&
                   mwTel.Contains("_lastCarrierMaterialsSource", StringComparison.Ordinal) &&
                   mwTel.Contains("_lastBgsDeltaItemsRef", StringComparison.Ordinal) &&
                   mwTel.Contains("_lastLandingPadUiKey", StringComparison.Ordinal),
                "MainWindow Settings/Integrations/Localization/Telemetry Block 10 optimization contracts failed.");

            string mwAudio = ReadRepoPathCached(Path.Combine(mwDir, "MainWindow.AudioAndRadio.cs"));
            string mwSpansh = ReadRepoPathCached(Path.Combine(mwDir, "MainWindow.Spansh.cs"));
            string mwAi = ReadRepoPathCached(Path.Combine(mwDir, "MainWindow.AiCopilot.cs"));
            string mwDeck = ReadRepoPathCached(Path.Combine(mwDir, "MainWindow.DeckEditor.cs"));
            Assert(mwAudio.Contains("_lastAvionicsVitalsKey", StringComparison.Ordinal) &&
                   mwAudio.Contains("_lastAvionicsAnnKey", StringComparison.Ordinal) &&
                   mwAudio.Contains("_lastAvionicsRouteRef", StringComparison.Ordinal) &&
                   mwSpansh.Contains("_lastRouteStarMapKey", StringComparison.Ordinal) &&
                   mwInt.Contains("_lastCarrierServicesSource", StringComparison.Ordinal) &&
                   mwInt.Contains("_lastInaraProfileSource", StringComparison.Ordinal) &&
                   mwAi.Contains("_lastActiveCovasProfileKey", StringComparison.Ordinal),
                "Block 10 Pass-2 contracts failed: avionics/route-map/cAPI/COVAS-profile caches.");
            Assert(mwDeck.Contains("_lastDesktopDeckRefreshKey", StringComparison.Ordinal) &&
                   mwLoc.Contains("_lastExoTrackerActive", StringComparison.Ordinal) &&
                   mwLoc.Contains("_lastExoGuideKey", StringComparison.Ordinal),
                "Block 10 Pass-3 contracts failed: deck refresh key and exobiology tracker/guide caches.");
        }

        // 51. Block 11 Optimizations: coalesced theme hooks, GPU-scaled spectrum, value-type keys, cached market prices, zero-alloc map badges & frozen DSSA diamond
        {
            string repoRootB11Opt = FindRepoRoot();
            string uiDirB11 = Path.Combine(repoRootB11Opt, "HUDnopy.Desktop", "UI");
            string avionicsSrc = ReadRepoPathCached(Path.Combine(uiDirB11, "Controls", "AvionicsVisualControls.cs"));
            string overlaySrc = ReadRepoPathCached(Path.Combine(uiDirB11, "Windows", "HudOverlayWindow.cs"));
            string sysMapSrc = ReadRepoPathCached(Path.Combine(uiDirB11, "Controls", "SystemMap2DControl.cs"));
            string routeMapSrc = ReadRepoPathCached(Path.Combine(uiDirB11, "Controls", "RouteStarMapControl.cs"));
            string exoRadarSrc = ReadRepoPathCached(Path.Combine(uiDirB11, "Controls", "ExobiologyRadarControl.cs"));

            Assert(avionicsSrc.Contains("ThemeRefreshPendingProperty", StringComparison.Ordinal) &&
                   avionicsSrc.Contains("DispatcherPriority.Render", StringComparison.Ordinal) &&
                   avionicsSrc.Contains("VitalsRenderKey", StringComparison.Ordinal) &&
                   avionicsSrc.Contains("MiniGaugeRenderKey", StringComparison.Ordinal) &&
                   avionicsSrc.Contains("HsiRenderKey", StringComparison.Ordinal) &&
                   avionicsSrc.Contains("SegmentedBarThemeKey", StringComparison.Ordinal) &&
                   avionicsSrc.Contains("_lastRenderedSegments", StringComparison.Ordinal) &&
                   avionicsSrc.Contains("_barTransforms", StringComparison.Ordinal) &&
                   avionicsSrc.Contains("ScaleTransform", StringComparison.Ordinal),
                "AvionicsVisualControls.cs Block 11 optimization contracts failed.");

            Assert(exoRadarSrc.Contains("RadarRenderKey", StringComparison.Ordinal) &&
                   !exoRadarSrc.Contains("new System.Text.StringBuilder", StringComparison.Ordinal),
                "ExobiologyRadarControl.cs Block 11 Pass-2 optimization contracts failed.");

            Assert(overlaySrc.Contains("OverlayTelemetryKey", StringComparison.Ordinal) &&
                   overlaySrc.Contains("_cachedMarketSellPrices", StringComparison.Ordinal) &&
                   !overlaySrc.Contains("SystemFactions.FirstOrDefault", StringComparison.Ordinal),
                "HudOverlayWindow.cs Block 11 optimization contracts failed.");

            Assert(sysMapSrc.Contains("_lastRenderedBodies", StringComparison.Ordinal) &&
                   sysMapSrc.Contains("AsteroidBeltRocks", StringComparison.Ordinal) &&
                   !sysMapSrc.Contains("new List<(string Text, string ColorHex)>", StringComparison.Ordinal),
                "SystemMap2DControl.cs Block 11 optimization contracts failed.");

            Assert(routeMapSrc.Contains("DssaDiamondPoints", StringComparison.Ordinal) &&
                   routeMapSrc.Contains("_lastSummaryWarnState", StringComparison.Ordinal),
                "RouteStarMapControl.cs Block 11 optimization contracts failed.");

            Exception? staOptEx = null;
            int vitalsChildCount1 = 0, vitalsChildCount2 = 0;
            int hsiChildCount1 = 0, hsiChildCount2 = 0;
            int segChildCount1 = 0, segChildCount2 = 0;
            var staOptThread = new Thread(() =>
            {
                try
                {
                    var vitals = new HUDnopy.UI.Controls.ShipVitalsGaugeControl();
                    vitals.Update(82.5, true, 64.0, 25.0, "SHIP", "20/32 t", "16/64 t");
                    vitalsChildCount1 = vitals.Children.Count;
                    vitals.Update(82.5, true, 64.0, 25.0, "SHIP", "20/32 t", "16/64 t");
                    vitalsChildCount2 = vitals.Children.Count;

                    var hsi = new HUDnopy.UI.Controls.SurfaceHsiCompassControl();
                    hsi.Update(120.4, 210.0, "1.2 km");
                    hsiChildCount1 = hsi.Children.Count;
                    hsi.Update(120.4, 210.0, "1.2 km");
                    hsiChildCount2 = hsi.Children.Count;

                    var seg = new HUDnopy.UI.Controls.SegmentedBarControl();
                    var segItems = new (string Label, double Value, System.Windows.Media.Color? CustomColor)[]
                    {
                        ("Faction A", 55.0, null),
                        ("Faction B", 45.0, null)
                    };
                    seg.Update(segItems, 100.0);
                    segChildCount1 = seg.Children.Count;
                    seg.Update(segItems, 100.0);
                    segChildCount2 = seg.Children.Count;

                    var exoRadar = new HUDnopy.UI.Controls.ExobiologyRadarControl();
                    var exoSample = new ExobiologyTrackerState
                    {
                        Species = "Stratum Tectonicas",
                        SamplesCollected = 1,
                        RequiredDistanceMeters = 500,
                        PlayerHeadingDegrees = 90,
                        SamplePoints = [new ExoSamplePoint(1, 0, 0, 0, 0, 0)]
                    };
                    exoRadar.UpdateRadar(exoSample);
                    exoRadar.UpdateRadar(exoSample);
                    exoRadar.UpdateRadar(null);

                    var spec = new HUDnopy.UI.Controls.AudioSpectrumVisualizerControl();
                    spec.SetState(isActive: true, isDucked: false, "● ON AIR", "Sidewinder Radio", 0.8);
                    spec.SetState(isActive: true, isDucked: false, "● ON AIR", "Sidewinder Radio", 0.8);
                    spec.SetState(isActive: false, isDucked: false, "● STANDBY", "No active stream", 0.8);
                }
                catch (Exception ex)
                {
                    staOptEx = ex;
                }
                finally
                {
                    System.Windows.Threading.Dispatcher.FromThread(Thread.CurrentThread)?.InvokeShutdown();
                }
            });
            staOptThread.SetApartmentState(ApartmentState.STA);
            staOptThread.Start();
            staOptThread.Join();
            Assert(staOptEx is null && vitalsChildCount1 > 0 && vitalsChildCount1 == vitalsChildCount2 &&
                   hsiChildCount1 > 0 && hsiChildCount1 == hsiChildCount2 &&
                   segChildCount1 > 0 && segChildCount1 == segChildCount2,
                $"Block 11 STA smoke test failed: ex={staOptEx}, vitals={vitalsChildCount1}/{vitalsChildCount2}, hsi={hsiChildCount1}/{hsiChildCount2}, seg={segChildCount1}/{segChildCount2}.");
        }

        // 52. Block 12 & Localization Optimizations: batched docs starfield, CI --no-dependencies/tools cache, zero-alloc LanguageCatalog.TryNormalize & ReadRepoPathCached
        {
            Assert(HUDnopy.Localization.LanguageCatalog.TryNormalize("en-GB", out string nEn) && nEn == "en-GB" &&
                   HUDnopy.Localization.LanguageCatalog.TryNormalize("es-ES", out string nEs) && nEs == "es-ES" &&
                   HUDnopy.Localization.LanguageCatalog.TryNormalize("pt-BR", out string nPt) && nPt == "pt-BR" &&
                   HUDnopy.Localization.LanguageCatalog.TryNormalize("FR-fr", out string nFr) && nFr == "fr-FR" &&
                   HUDnopy.Localization.LanguageCatalog.TryNormalize("en", out string nEn2) && nEn2 == "en-GB" &&
                   HUDnopy.Localization.LanguageCatalog.TryNormalize("de", out string nDe) && nDe == "de-DE" &&
                   HUDnopy.Localization.LanguageCatalog.TryNormalize("ru", out string nRu) && nRu == "ru-RU" &&
                   HUDnopy.Localization.LanguageCatalog.TryNormalize(" es_MX ", out string nEsMx) && nEsMx == "es-ES" &&
                   HUDnopy.Localization.LanguageCatalog.TryNormalize("pt_PT", out string nPtPt) && nPtPt == "pt-BR" &&
                   HUDnopy.Localization.LanguageCatalog.TryNormalize("en-US", out string nEnUs) && nEnUs == "en-GB" &&
                   !HUDnopy.Localization.LanguageCatalog.TryNormalize(null, out _) &&
                   !HUDnopy.Localization.LanguageCatalog.TryNormalize("", out _) &&
                   !HUDnopy.Localization.LanguageCatalog.TryNormalize("   ", out _) &&
                   !HUDnopy.Localization.LanguageCatalog.TryNormalize("en2", out _) &&
                   !HUDnopy.Localization.LanguageCatalog.TryNormalize("ja-JP", out _),
                "LanguageCatalog.TryNormalize O(1) fast-map failed behavioral checks.");

            string langSrc = ReadRepoTextCached("HUDnopy.Core", "Localization", "LanguageCatalog.cs");
            string docsAppJs = ReadRepoTextCached("docs", "app.js");
            string ciYmlB12 = ReadRepoTextCached(".github", "workflows", "ci.yml");
            string relYmlB12 = ReadRepoTextCached(".github", "workflows", "release.yml");
            string locTestsSrc = ReadRepoTextCached("HUDnopy.Tests", "Suites", "LocalizationAndContractsTests.cs");

            Assert(langSrc.Contains("FastNormalizedMap", StringComparison.Ordinal) &&
                   !langSrc.Contains("Languages.FirstOrDefault", StringComparison.Ordinal),
                "LanguageCatalog.cs must use FastNormalizedMap instead of closure-allocating FirstOrDefault.");

            Assert(docsAppJs.Contains("BUCKET_STYLES", StringComparison.Ordinal) &&
                   docsAppJs.Contains("starBuckets", StringComparison.Ordinal) &&
                   docsAppJs.Contains("cachedMfdScreens", StringComparison.Ordinal) &&
                   docsAppJs.Contains("ctx.moveTo(st.x + st.r, st.y)", StringComparison.Ordinal),
                "docs/app.js must batch starfield rendering into opacity buckets and cache MFD NodeLists.");

            Assert(ciYmlB12.Contains("dotnet-tools-coverage-18", StringComparison.Ordinal) &&
                   ciYmlB12.Contains("--no-dependencies", StringComparison.Ordinal) &&
                   ciYmlB12.Contains("-r linux-x64 -p:PublishAot=true", StringComparison.Ordinal) &&
                   relYmlB12.Contains("--no-dependencies", StringComparison.Ordinal) &&
                   relYmlB12.Contains("-r linux-x64 -p:PublishAot=true", StringComparison.Ordinal) &&
                   locTestsSrc.Contains("ReadRepoPathCached", StringComparison.Ordinal),
                "CI/Release workflows and test runner cache contracts failed for Block 12 optimizations.");
        }

        // 53. Final Bug Audit — Block 1: SystemHealthMonitorService PID handle disposal & StreamerPrivacyService CreateSanitizedSnapshot ShouldRedact
        {
            string b1FinalTempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_b1_final_{Guid.NewGuid():N}");
            Directory.CreateDirectory(b1FinalTempDir);
            try
            {
                var b1FinalCfg = new ConfigService(Path.Combine(b1FinalTempDir, "config.json"));
                var privacySvc = new StreamerPrivacyService(b1FinalCfg);
                var raw = new ShipState { CurrentSystem = "Sol", CommanderName = "CMDR Test" };

                var settingsNoTts = new StreamerPrivacySettings(
                    Enabled: true, Scope: "global",
                    HideLocation: true, HideCarrier: true, HideTargetsAndCmdr: true, HideCredits: true,
                    RedactAlertsAndTts: false);
                Assert(ReferenceEquals(privacySvc.CreateSanitizedSnapshot(raw, settingsNoTts, "tts"), raw) &&
                       ReferenceEquals(privacySvc.CreateSanitizedSnapshot(raw, settingsNoTts, "alert"), raw) &&
                       privacySvc.CreateSanitizedSnapshot(raw, settingsNoTts, "desktop").CurrentSystem == StreamerPrivacyService.RedactedTag,
                    "CreateSanitizedSnapshot must honor RedactAlertsAndTts=false for tts/alert surfaces while still masking desktop.");

                var settingsWithTts = settingsNoTts with { RedactAlertsAndTts = true };
                Assert(privacySvc.CreateSanitizedSnapshot(raw, settingsWithTts, "tts").CurrentSystem == StreamerPrivacyService.RedactedTag,
                    "CreateSanitizedSnapshot must mask tts surface when RedactAlertsAndTts=true.");

                string healthSrc = ReadRepoTextCached("HUDnopy.Core", "Infrastructure", "SystemHealthMonitorService.cs");
                string privacySrc = ReadRepoTextCached("HUDnopy.Core", "Infrastructure", "StreamerPrivacyService.cs");
                Assert(healthSrc.Contains("Process? existing = null;", StringComparison.Ordinal) &&
                       healthSrc.Contains("existing?.Dispose();", StringComparison.Ordinal) &&
                       privacySrc.Contains("if (!ShouldRedact(settings, surface))", StringComparison.Ordinal),
                    "Block 1 final bug-audit contracts failed (Process handle finally-dispose / ShouldRedact check).");
            }
            finally
            {
                try { Directory.Delete(b1FinalTempDir, recursive: true); } catch { }
            }
        }

        // 54. Final Bug Audit — Block 2: ReadLatestJournal guaranteed finally flush for deferred live mutations
        {
            string journalWatcherSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "Telemetry", "EliteFileWatcherService.Journal.cs");
            int rljStart = journalWatcherSrc.IndexOf("private void ReadLatestJournal(", StringComparison.Ordinal);
            int rljEnd = journalWatcherSrc.IndexOf("private void RestoreCarrierHistoryFromRecentJournals(", StringComparison.Ordinal);
            Assert(rljStart >= 0 && rljEnd > rljStart, "Could not locate ReadLatestJournal boundaries.");
            string rljBody = journalWatcherSrc[rljStart..rljEnd];
            Assert(rljBody.Contains("bool appliedAnyLines = false;", StringComparison.Ordinal) &&
                   rljBody.Contains("appliedAnyLines = true;", StringComparison.Ordinal) &&
                   rljBody.Contains("finally", StringComparison.Ordinal) &&
                   rljBody.Contains("if (appliedAnyLines)", StringComparison.Ordinal) &&
                   rljBody.Contains("_engine.FlushPendingJournalBatch();", StringComparison.Ordinal),
                "ReadLatestJournal must flush pending journal mutations in a finally block whenever lines were applied.");
        }

        // 55. Final Bug Audit — Block 6: Atomic fast-path records in SpanshSystemDataService & MobilePushNotificationService
        {
            string spanshFinalSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "SpanshSystemDataService.cs");
            Assert(spanshFinalSrc.Contains("private sealed record EvaluateFastPath(string Address, long ValidUntilUtcTicks);", StringComparison.Ordinal) &&
                   spanshFinalSrc.Contains("private volatile EvaluateFastPath? _evaluateFastPath;", StringComparison.Ordinal) &&
                   !spanshFinalSrc.Contains("_fastPathStableAddress", StringComparison.Ordinal) &&
                   !spanshFinalSrc.Contains("_fastPathValidUntilUtcTicks", StringComparison.Ordinal),
                "SpanshSystemDataService must use a single atomic EvaluateFastPath record without separate address/TTL fields.");

            string pushFinalSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "MobilePushNotificationService.cs");
            Assert(pushFinalSrc.Contains("private sealed record TritiumAlertState(long CarrierId, bool Armed);", StringComparison.Ordinal) &&
                   pushFinalSrc.Contains("private volatile TritiumAlertState _tritiumAlertState", StringComparison.Ordinal) &&
                   !pushFinalSrc.Contains("_tritiumLowAlertArmed", StringComparison.Ordinal) &&
                   !pushFinalSrc.Contains("_lastTritiumCarrierId", StringComparison.Ordinal),
                "MobilePushNotificationService must use a single atomic TritiumAlertState record without separate carrier/armed fields.");
        }

        // 56. Final Bug Audit — Block 7: SessionLedger clock flag, AfkGuardian reasonChanged, Notoriety ceiling key, CombatPostMortem atomic LastSeenTelemetry
        {
            string b7FinalTempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_b7_final_{Guid.NewGuid():N}");
            Directory.CreateDirectory(b7FinalTempDir);
            try
            {
                var b7Cfg = CreateIsolatedConfig(b7FinalTempDir, "b7-final-cfg.json");
                var b7Bindings = new BindingsService(b7Cfg);
                using var b7Input = new InputSimulatorService(b7Bindings, b7Cfg);
                var b7Hub = new GameEventHub();
                using var b7Watcher = new EliteFileWatcherService(b7Cfg, b7Input, b7Hub, autoStart: false);

                // NotorietyTrackerService: 10.04s -> 10.00s shares CurTenths=100 but differs in Math.Ceiling ("00:00:11" -> "00:00:10")
                using (var notoFinal = new NotorietyTrackerService(b7FinalTempDir, b7Watcher, b7Hub, () => "en-GB"))
                {
                    notoFinal.SetNotoriety(1);
                    var n1 = notoFinal.AdvanceActiveGameSeconds(NotorietyTrackerService.SecondsPerPoint - 10.04, isGameActive: true);
                    var n2 = notoFinal.AdvanceActiveGameSeconds(0.04, isGameActive: true);
                    Assert(n1.CurrentPointCountdownDisplay == "00:00:11" && n2.CurrentPointCountdownDisplay == "00:00:10",
                        $"NotorietyTrackerService cache must distinguish ceiling-second transitions (got '{n1.CurrentPointCountdownDisplay}' -> '{n2.CurrentPointCountdownDisplay}').");
                }

                // SessionLedgerService: MaterialCollected G5 sets _startedAtUtc while _totalEvents remains 0
                using (var ledgerFinal = new SessionLedgerService(b7Hub, Path.Combine(b7FinalTempDir, "session-ledger.json")))
                {
                    _ = ledgerFinal.GetSnapshot(false);
                    using var matDoc = JsonDocument.Parse("""{"Category":"Encoded","Name":"modifiedembeddedfirmware","Name_Localised":"Modified Embedded Firmware","Count":1,"Grade":5}""");
                    ledgerFinal.RecordEvent("MaterialCollected", matDoc.RootElement, DateTimeOffset.UtcNow.AddMinutes(-5));
                    var matSnap = ledgerFinal.GetSnapshot(false);
                    Assert(matSnap.RareMaterialsCollected == 1 && matSnap.ElapsedMinutes >= 4.9,
                        $"SessionLedgerService must advance ElapsedMinutes even when only rare materials were logged (got {matSnap.ElapsedMinutes}).");
                }

                string ledgerSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "Operations", "SessionLedgerService.cs");
                Assert(ledgerSrc.Contains("volatile bool _sessionClockRunning", StringComparison.Ordinal) &&
                       ledgerSrc.Contains("if (!_sessionClockRunning)", StringComparison.Ordinal) &&
                       ledgerSrc.Contains("long elapsedTenths = _startedAtUtc.HasValue", StringComparison.Ordinal),
                    "SessionLedgerService must gate its idle snapshot fast-path and elapsedTenths on _sessionClockRunning / _startedAtUtc.");

                string afkSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "TacticalAndSurvival", "AfkGuardianService.cs");
                Assert(afkSrc.Contains("bool reasonChanged = !string.Equals(_activeReason, reason, StringComparison.Ordinal);", StringComparison.Ordinal) &&
                       afkSrc.Contains("if (wasInactive || newlyAdded || reasonChanged)", StringComparison.Ordinal),
                    "AfkGuardianService must increment _stateVersion when _activeReason changes even for a previously triggered reason.");

                string pmSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "TacticalAndSurvival", "CombatPostMortemService.cs");
                Assert(pmSrc.Contains("private sealed record LastSeenTelemetry", StringComparison.Ordinal) &&
                       pmSrc.Contains("private volatile LastSeenTelemetry? _lastSeenTelemetry;", StringComparison.Ordinal) &&
                       !pmSrc.Contains("_lastSeenRebuy", StringComparison.Ordinal) &&
                       !pmSrc.Contains("_lastSeenRawSystem", StringComparison.Ordinal),
                    "CombatPostMortemService must store fast-path last-seen telemetry in a single atomic LastSeenTelemetry record.");
            }
            finally
            {
                try { Directory.Delete(b7FinalTempDir, recursive: true); } catch { }
            }
        }

        // 57. Final Bug Audit — Block 8: ScreenshotManagerService.HistoryVersion invalidates WebServerService screenshot cache on commander switch
        {
            string b8FinalTempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_b8_final_{Guid.NewGuid():N}");
            Directory.CreateDirectory(b8FinalTempDir);
            try
            {
                var b8Cfg = CreateIsolatedConfig(b8FinalTempDir, "b8-final-cfg.json");
                var b8Bindings = new BindingsService(b8Cfg);
                using var b8Input = new InputSimulatorService(b8Bindings, b8Cfg);
                var b8Hub = new GameEventHub();
                using var b8Watcher = new EliteFileWatcherService(b8Cfg, b8Input, b8Hub, autoStart: false);
                using var shotSvc = new ScreenshotManagerService(b8Cfg, b8Watcher, b8Hub);
                long v0 = shotSvc.HistoryVersion;
                shotSvc.ResetForCommanderSwitch();
                Assert(shotSvc.HistoryVersion > v0,
                    $"ScreenshotManagerService.ResetForCommanderSwitch must increment HistoryVersion ({v0} -> {shotSvc.HistoryVersion}).");

                string shotSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "Exploration", "ScreenshotManagerService.cs");
                string wsSnapFinalSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "WebServer", "WebServerService.Snapshot.cs");
                Assert(shotSrc.Contains("public long HistoryVersion => Volatile.Read(ref _historyVersion);", StringComparison.Ordinal) &&
                       wsSnapFinalSrc.Contains("long ver = mgr.HistoryVersion;", StringComparison.Ordinal),
                    "WebServerService.GetCachedRecentScreenshots must key on ScreenshotManagerService.HistoryVersion.");
            }
            finally
            {
                try { Directory.Delete(b8FinalTempDir, recursive: true); } catch { }
            }
        }

        // 58. Final Bug Audit — Block 9: audio-radio.js station-select resync & 4-bit focusMask; ws.js cancelAnimationFrame on visibilitychange
        {
            string audioRadioFinalSrc = ReadRepoTextCached("Web", "js", "audio-radio.js");
            Assert(audioRadioFinalSrc.Contains("state.renderSigs.delete('webRadioStatus');", StringComparison.Ordinal) &&
                   audioRadioFinalSrc.Contains("const focusMask =", StringComparison.Ordinal) &&
                   !audioRadioFinalSrc.Contains("anyFocused", StringComparison.Ordinal),
                "Web/js/audio-radio.js must invalidate webRadioStatus on station rebuild and use a 4-bit focusMask.");

            string wsFinalSrc = ReadRepoTextCached("Web", "js", "ws.js");
            int visIdx = wsFinalSrc.IndexOf("document.addEventListener('visibilitychange'", StringComparison.Ordinal);
            Assert(visIdx >= 0 &&
                   wsFinalSrc[visIdx..].Contains("cancelAnimationFrame(state.wsRenderRafId);", StringComparison.Ordinal),
                "Web/js/ws.js must cancel any pending wsRenderRafId before flushing on visibilitychange.");
        }

        // 59. Final Bug Audit — Block 10: Desktop MainWindow cache key completeness
        {
            string mwTelFinal = ReadRepoTextCached("HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.Telemetry.cs");
            Assert(mwTelFinal.Contains("var onFootKey = (s.RawFlags2,", StringComparison.Ordinal),
                "MainWindow.Telemetry.cs must key _lastOnFootUiKey on s.RawFlags2.");

            string mwExpFinal = ReadRepoTextCached("HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.ExplorationAndLore.cs");
            Assert(mwExpFinal.Contains("astroBucket30s", StringComparison.Ordinal) &&
                   mwExpFinal.Contains("AssignedLandingStationType", StringComparison.Ordinal) &&
                   mwExpFinal.Contains("ShipTypeInternal", StringComparison.Ordinal) &&
                   mwExpFinal.Contains("DestinationSystem", StringComparison.Ordinal) &&
                   mwExpFinal.Contains("CurrentSystem", StringComparison.Ordinal),
                "MainWindow.ExplorationAndLore.cs must include astroBucket30s and full PadSizeGuardEvaluator inputs in cache keys.");

            string mwOpsFinal = ReadRepoTextCached("HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.Operations.cs");
            int refTacIdx = mwOpsFinal.IndexOf("private void RefreshTacticalEncountersUi()", StringComparison.Ordinal);
            int saveWlIdx = mwOpsFinal.IndexOf("private void BtnSaveWatchlistTag_Click(", StringComparison.Ordinal);
            Assert(mwOpsFinal.Contains("DockedStationType: rawState.DockedStationType", StringComparison.Ordinal) &&
                   mwOpsFinal.Contains("ReferenceEquals(prev.Market, inputKey.Market)", StringComparison.Ordinal) &&
                   mwOpsFinal.Contains("ReferenceEquals(prev.StarPos, inputKey.Item3)", StringComparison.Ordinal) &&
                   mwOpsFinal.Contains("ReferenceEquals(prev.NavRoute, inputKey.Item4)", StringComparison.Ordinal) &&
                   mwOpsFinal.Contains("s.HasStatusTelemetry, s.RawFlags", StringComparison.Ordinal) &&
                   refTacIdx >= 0 && mwOpsFinal[refTacIdx..].Contains("_lastTargetUiRef = null;", StringComparison.Ordinal) &&
                   saveWlIdx >= 0 && mwOpsFinal[saveWlIdx..].Contains("UpdateTargetAndCombatUi(GetDesktopSanitizedState());", StringComparison.Ordinal),
                "MainWindow.Operations.cs must complete BulkSalesTax/PassengerAdvisor/CopilotTactical keys and refresh target badge after watchlist changes.");
        }

        // 60. Final Bug Audit — Block 12: release.yml Linux Headless restore includes SelfContained + PublishReadyToRun for --no-restore publish
        {
            string relYmlFinal = ReadRepoTextCached(".github", "workflows", "release.yml");
            Assert(relYmlFinal.Contains("dotnet restore HUDnopy.Headless/HUDnopy.Headless.csproj -r linux-x64 -p:SelfContained=true -p:PublishReadyToRun=true", StringComparison.Ordinal),
                "release.yml must restore HUDnopy.Headless with -p:SelfContained=true -p:PublishReadyToRun=true so subsequent --no-restore R2R publish includes Crossgen2.");
        }

        // 61. v1.4.0 Unified Exception Handling & Missing try/catch Hardening
        {
            // Behavioral: IsCorruptedStateException across direct, nested, and AggregateException
            Assert(!AppDiagnosticsLogger.IsCorruptedStateException(new InvalidOperationException("ok")) &&
                   AppDiagnosticsLogger.IsCorruptedStateException(new OutOfMemoryException()) &&
                   AppDiagnosticsLogger.IsCorruptedStateException(new InvalidOperationException("wrap", new AccessViolationException())) &&
                   AppDiagnosticsLogger.IsCorruptedStateException(new AggregateException(new InvalidOperationException(), new OutOfMemoryException())),
                "AppDiagnosticsLogger.IsCorruptedStateException must detect direct, nested, and aggregated corrupted-state exceptions.");

            // Behavioral: RunSafeTimerCallback absorbs ObjectDisposedException and recoverable errors, logs errors, rethrows OOM
            string prevLogsDir = AppDiagnosticsLogger.LogsDirectory;
            string tmpLogsDir = Path.Combine(Path.GetTempPath(), $"hudnopy-exc-test-{Guid.NewGuid():N}");
            try
            {
                AppDiagnosticsLogger.LogsDirectory = tmpLogsDir;
                AppDiagnosticsLogger.ClearRecentIssues();
                AppDiagnosticsLogger.RunSafeTimerCallback("TestTimer", "DisposedOp", static () => throw new ObjectDisposedException("x"));
                int afterDisposed = AppDiagnosticsLogger.GetRecentIssuesSnapshot().Count;
                AppDiagnosticsLogger.RunSafeTimerCallback("TestTimer", "RecoverableOp", static () => throw new InvalidOperationException("boom-token=secret"));
                var issues = AppDiagnosticsLogger.GetRecentIssuesSnapshot();
                Assert(afterDisposed == 0 && issues.Count == 1 && issues[0].Category == "TestTimer" && issues[0].Level == "ERROR",
                    $"RunSafeTimerCallback must ignore ObjectDisposedException and log recoverable errors (afterDisposed={afterDisposed}, count={issues.Count}).");

                bool oomRethrown = false;
                try
                {
                    AppDiagnosticsLogger.RunSafeTimerCallback("TestTimer", "OomOp", static () => throw new OutOfMemoryException());
                }
                catch (OutOfMemoryException)
                {
                    oomRethrown = true;
                }
                Assert(oomRethrown, "RunSafeTimerCallback must rethrow OutOfMemoryException.");
            }
            finally
            {
                AppDiagnosticsLogger.ClearRecentIssues();
                AppDiagnosticsLogger.LogsDirectory = prevLogsDir;
                try { if (Directory.Exists(tmpLogsDir)) Directory.Delete(tmpLogsDir, recursive: true); } catch { }
            }

            // Behavioral: ConfigService.ApplyThemeToApplication absorbs applier failures and retries instead of caching failed palette
            string tmpCfgDir = Path.Combine(Path.GetTempPath(), $"hudnopy-theme-exc-{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tmpCfgDir);
                var applier = new ThrowingThenOkThemeApplier();
                var cfgSvc = new ConfigService(Path.Combine(tmpCfgDir, "config.json"), applier);
                cfgSvc.ApplyThemeToApplication();
                cfgSvc.ApplyThemeToApplication();
                Assert(applier.Attempts == 2,
                    $"ConfigService.ApplyThemeToApplication must swallow non-corrupted applier errors and retry without caching failed palette (attempts={applier.Attempts}).");
            }
            finally
            {
                try { if (Directory.Exists(tmpCfgDir)) Directory.Delete(tmpCfgDir, recursive: true); } catch { }
            }

            // Source contracts: entry points
            string headlessProg = ReadRepoTextCached("HUDnopy.Headless", "Program.cs");
            string desktopProg = ReadRepoTextCached("HUDnopy.Desktop", "Program.cs");
            string bridgeProg = ReadRepoTextCached("HUDnopy.OpenDeckBridge", "Program.cs");
            Assert(headlessProg.Contains("AppDiagnosticsLogger.RegisterProcessExceptionHandlers(\"HUDnopy.Headless\"", StringComparison.Ordinal) &&
                   headlessProg.Contains("catch (Exception ex)", StringComparison.Ordinal) &&
                   headlessProg.Contains("AppDiagnosticsLogger.Error(\"Headless.Main\"", StringComparison.Ordinal),
                "HUDnopy.Headless/Program.cs must register process exception handlers and catch fatal exceptions with AppDiagnosticsLogger.");
            Assert(desktopProg.Contains("try", StringComparison.Ordinal) &&
                   desktopProg.Contains("AppDiagnosticsLogger.Error(\"Desktop.Program\"", StringComparison.Ordinal),
                "HUDnopy.Desktop/Program.cs must guard startup with try/catch and AppDiagnosticsLogger.Error(\"Desktop.Program\").");
            Assert(bridgeProg.Contains("TaskScheduler.UnobservedTaskException", StringComparison.Ordinal) &&
                   bridgeProg.Contains("AppDomain.CurrentDomain.UnhandledException", StringComparison.Ordinal) &&
                   bridgeProg.Contains("OpenDeckBridge fatal error:", StringComparison.Ordinal),
                "HUDnopy.OpenDeckBridge/Program.cs must register global handlers and report fatal error types.");

            // Source contracts: 8 Core timer callbacks + OpenDeckBridge timers
            string[][] coreTimerPaths =
            [
                ["HUDnopy.Core", "Services", "Mcp", "HudnopyMcpServerService.cs"],
                ["HUDnopy.Core", "Services", "HardwareAndInput", "HeadTrackingService.cs"],
                ["HUDnopy.Core", "Services", "TacticalAndSurvival", "NotorietyTrackerService.cs"],
                ["HUDnopy.Core", "Services", "TacticalAndSurvival", "AfkGuardianService.cs"],
                ["HUDnopy.Core", "Services", "Operations", "FleetAndEngineering", "ShipIntegrityService.cs"],
                ["HUDnopy.Core", "Services", "TacticalAndSurvival", "TacticalEncounterService.cs"],
                ["HUDnopy.Core", "Services", "WebServer", "WebServerService.Endpoints.Hardware.cs"],
                ["HUDnopy.Core", "Services", "WebServer", "WebServerService.Snapshot.cs"]
            ];
            foreach (string[] parts in coreTimerPaths)
            {
                string src = ReadRepoTextCached(parts);
                Assert(src.Contains("AppDiagnosticsLogger.RunSafeTimerCallback(", StringComparison.Ordinal),
                    $"{string.Join('/', parts)} must wrap its System.Threading.Timer callback with AppDiagnosticsLogger.RunSafeTimerCallback.");
            }

            string bridgeEngine = ReadRepoTextCached("HUDnopy.OpenDeckBridge", "OpenDeckBridgeEngine.cs");
            int dialIdx = bridgeEngine.IndexOf("private void FlushCoalescedDial(", StringComparison.Ordinal);
            int svgIdx = bridgeEngine.IndexOf("private void FlushPendingSvg(", StringComparison.Ordinal);
            Assert(dialIdx >= 0 && bridgeEngine[dialIdx..Math.Min(dialIdx + 200, bridgeEngine.Length)].Contains("try", StringComparison.Ordinal) &&
                   svgIdx >= 0 && bridgeEngine[svgIdx..Math.Min(svgIdx + 200, bridgeEngine.Length)].Contains("try", StringComparison.Ordinal),
                "OpenDeckBridgeEngine must guard FlushCoalescedDial and FlushPendingSvg timer callbacks with try/catch.");

            // Source contracts: 6 migrated Desktop handlers, WndProc, BeginUiDispatch
            string mwExoLore = ReadRepoTextCached("HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.ExplorationAndLore.cs");
            string mwOpsExc = ReadRepoTextCached("HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.Operations.cs");
            string mwTacExc = ReadRepoTextCached("HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.TacticalAndUtilities.cs");
            Assert(mwExoLore.Contains("BtnScanCodexHistory_Click(object sender, RoutedEventArgs e) =>\n        await RunUiAsync(", StringComparison.Ordinal) ||
                   mwExoLore.Contains("BtnScanCodexHistory_Click(object sender, RoutedEventArgs e) =>\r\n        await RunUiAsync(", StringComparison.Ordinal),
                "BtnScanCodexHistory_Click must route through RunUiAsync.");
            Assert(mwExoLore.Contains("BtnGenerateDiscoveryCard_Click(object sender, RoutedEventArgs e) =>\n        await RunUiAsync(", StringComparison.Ordinal) ||
                   mwExoLore.Contains("BtnGenerateDiscoveryCard_Click(object sender, RoutedEventArgs e) =>\r\n        await RunUiAsync(", StringComparison.Ordinal),
                "BtnGenerateDiscoveryCard_Click must route through RunUiAsync.");
            Assert(mwOpsExc.Contains("BtnCommsPreset_Click(object sender, RoutedEventArgs e) =>\n        await RunUiAsync(", StringComparison.Ordinal) ||
                   mwOpsExc.Contains("BtnCommsPreset_Click(object sender, RoutedEventArgs e) =>\r\n        await RunUiAsync(", StringComparison.Ordinal),
                "BtnCommsPreset_Click must route through RunUiAsync.");
            Assert(mwOpsExc.Contains("BtnSendCommsCustom_Click(object sender, RoutedEventArgs e) =>\n        await RunUiAsync(", StringComparison.Ordinal) ||
                   mwOpsExc.Contains("BtnSendCommsCustom_Click(object sender, RoutedEventArgs e) =>\r\n        await RunUiAsync(", StringComparison.Ordinal),
                "BtnSendCommsCustom_Click must route through RunUiAsync.");
            Assert(mwTacExc.Contains("BtnAuditSlfCrewHistory_Click(object sender, RoutedEventArgs e) =>\n        await RunUiAsync(", StringComparison.Ordinal) ||
                   mwTacExc.Contains("BtnAuditSlfCrewHistory_Click(object sender, RoutedEventArgs e) =>\r\n        await RunUiAsync(", StringComparison.Ordinal),
                "BtnAuditSlfCrewHistory_Click must route through RunUiAsync.");
            Assert(mwTacExc.Contains("BtnAuditCqcHistory_Click(object sender, RoutedEventArgs e) =>\n        await RunUiAsync(", StringComparison.Ordinal) ||
                   mwTacExc.Contains("BtnAuditCqcHistory_Click(object sender, RoutedEventArgs e) =>\r\n        await RunUiAsync(", StringComparison.Ordinal),
                "BtnAuditCqcHistory_Click must route through RunUiAsync.");

            string traySrc = ReadRepoTextCached("HUDnopy.Desktop", "UI", "Controls", "WpfTrayIcon.cs");
            string mwMainSrc = ReadRepoTextCached("HUDnopy.Desktop", "MainWindow.xaml.cs");
            Assert(traySrc.Contains("AppDiagnosticsLogger.Error(\"WpfTrayIcon\"", StringComparison.Ordinal) &&
                   mwMainSrc.Contains("AppDiagnosticsLogger.Error(\"UI.Dispatch\"", StringComparison.Ordinal),
                "WpfTrayIcon.WndProc and MainWindow.BeginUiDispatch must catch and log recoverable exceptions via AppDiagnosticsLogger.");

            // Source contracts: Web HUD and OBS overlay error boundaries
            string webAppJs = ReadRepoTextCached("Web", "app.js");
            string obsJs = ReadRepoTextCached("Web", "obs-overlay.js");
            Assert(webAppJs.Contains("function invokeDelegatedAction(", StringComparison.Ordinal) &&
                   webAppJs.Contains("invokeDelegatedAction(actionName, handler,", StringComparison.Ordinal),
                "Web/app.js must wrap delegated event handlers in invokeDelegatedAction.");
            Assert(obsJs.Contains("window.addEventListener('error', recoverFromOverlayError);", StringComparison.Ordinal) &&
                   obsJs.Contains("window.addEventListener('unhandledrejection', recoverFromOverlayError);", StringComparison.Ordinal) &&
                   !obsJs.Contains("/api/client-error", StringComparison.Ordinal),
                "Web/obs-overlay.js must register read-only error and unhandledrejection recovery listeners.");
        }

        // 62. v1.4.0 Unified Exception Handling Pass 2: OS/watcher/audio/spectrum callbacks, handler unification, network guard & UI sanitization
        {
            string bindsSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "HardwareAndInput", "BindsProfileLauncherService.cs");
            Assert(bindsSrc.Contains("AppDiagnosticsLogger.RunSafeTimerCallback(\"BindsVault\", \"OnAutoBackupTimerElapsed\"", StringComparison.Ordinal) &&
                   bindsSrc.Contains("e.GetException()?.Message ?? \"unknown error\"", StringComparison.Ordinal) &&
                   bindsSrc.Contains("FileSystemWatcher error callback failed:", StringComparison.Ordinal) &&
                   bindsSrc.Contains("FileSystemWatcher event callback failed:", StringComparison.Ordinal),
                "BindsProfileLauncherService must guard its debounce timer and FileSystemWatcher callbacks with null-safe error handling.");

            string fwExcSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "Telemetry", "EliteFileWatcherService.cs");
            Assert(fwExcSrc.Contains("FileSystemWatcher callback failed:", StringComparison.Ordinal) &&
                   fwExcSrc.IndexOf("OnWatcherError(", StringComparison.Ordinal) is int wErrIdx && wErrIdx >= 0 &&
                   fwExcSrc[wErrIdx..Math.Min(wErrIdx + 200, fwExcSrc.Length)].Contains("try", StringComparison.Ordinal) &&
                   fwExcSrc.IndexOf("OnFileChanged(", StringComparison.Ordinal) is int fChgIdx && fChgIdx >= 0 &&
                   fwExcSrc[fChgIdx..Math.Min(fChgIdx + 200, fwExcSrc.Length)].Contains("try", StringComparison.Ordinal),
                "EliteFileWatcherService must guard OnWatcherError and OnFileChanged callbacks with try/catch.");

            string radioExcSrc = ReadRepoTextCached("HUDnopy.Core", "Audio", "CockpitRadioService.cs");
            Assert(radioExcSrc.Contains("AppDiagnosticsLogger.Error(\"CockpitRadio\", \"PlaybackStopped handler failed.\", ex);", StringComparison.Ordinal),
                "CockpitRadioService.PlaybackStopped handler must guard OnOutputPlaybackStopped with try/catch.");

            string aiCopilotExcSrc = ReadRepoTextCached("HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.AiCopilot.cs");
            Assert(aiCopilotExcSrc.Contains("Audio device change callback failed:", StringComparison.Ordinal) &&
                   aiCopilotExcSrc.Contains("VAD audio callback failed:", StringComparison.Ordinal),
                "MainWindow.AiCopilot must guard OnDefaultAudioDeviceChanged and OnVadAudioDataAvailable callbacks.");

            string avionicsExcSrc = ReadRepoTextCached("HUDnopy.Desktop", "UI", "Controls", "AvionicsVisualControls.cs");
            Assert(avionicsExcSrc.Contains("Spectrum animation tick failed:", StringComparison.Ordinal) &&
                   avionicsExcSrc.Contains("private void StepAnimation()", StringComparison.Ordinal),
                "AudioSpectrumVisualizerControl.StepAnimation must guard timer ticks and stop the timer on error.");

            string appXamlCs = ReadRepoTextCached("HUDnopy.Desktop", "App.xaml.cs");
            Assert(appXamlCs.Contains("AppDiagnosticsLogger.RegisterProcessExceptionHandlers(\"HUDnopy.Desktop\"", StringComparison.Ordinal) &&
                   appXamlCs.Contains("bool alreadyLogged = false", StringComparison.Ordinal),
                "App.xaml.cs must delegate process-wide exception handlers to AppDiagnosticsLogger.RegisterProcessExceptionHandlers without duplicate logging.");

            string wsCoreSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "WebServer", "WebServerService.cs");
            string wsSecExcSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "WebServer", "WebServerService.Security.cs");
            string wizardSrc = ReadRepoTextCached("HUDnopy.Desktop", "UI", "Windows", "FirstRunWizardWindow.cs");
            Assert(wsCoreSrc.Contains("Failed to enumerate network interfaces:", StringComparison.Ordinal) &&
                   wsCoreSrc.Contains("NetworkInformationException or PlatformNotSupportedException or UnauthorizedAccessException", StringComparison.Ordinal) &&
                   wsSecExcSrc.Contains("message = AppDiagnosticsLogger.SanitizeText(ex.Message);", StringComparison.Ordinal) &&
                   wizardSrc.Contains("txtCertStatus.Text = $\"⚠ {AppDiagnosticsLogger.SanitizeText(ex.Message)}\";", StringComparison.Ordinal),
                "WebServerService.GetNetworkInterfaces must tolerate transient adapter errors, and certificate errors must be sanitized.");

            // Behavioral: GetNetworkInterfaces must execute without throwing
            var ifaces = WebServerService.GetNetworkInterfaces();
            Assert(ifaces is not null, "WebServerService.GetNetworkInterfaces must return a non-null list.");

            // Automated Desktop scan: no SetStatusBarMessage call interpolates unsanitized ex.Message / webEx.Message
            string desktopDir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "HUDnopy.Desktop");
            var unsanitizedHits = new List<string>();
            foreach (string csFile in Directory.GetFiles(desktopDir, "*.cs", SearchOption.AllDirectories))
            {
                if (csFile.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                    csFile.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                    continue;
                string content = ReadRepoPathCached(csFile);
                foreach (string line in content.Split('\n'))
                {
                    if (line.Contains("SetStatusBarMessage(", StringComparison.Ordinal) &&
                        (line.Contains("ex.Message", StringComparison.OrdinalIgnoreCase) || line.Contains("webEx.Message", StringComparison.OrdinalIgnoreCase)) &&
                        !line.Contains("SanitizeText", StringComparison.Ordinal))
                    {
                        unsanitizedHits.Add($"{Path.GetFileName(csFile)}: {line.Trim()}");
                    }
                }
            }
            Assert(unsanitizedHits.Count == 0,
                $"Found unsanitized exception message(s) in SetStatusBarMessage: {string.Join(" | ", unsanitizedHits)}");

            // Pass 3: Core status/error sanitization & Desktop timer RunUi breadcrumbs
            string platformSrc = ReadRepoTextCached("HUDnopy.Core", "Abstractions", "PlatformServices.cs");
            string themeImportSrc = ReadRepoTextCached("HUDnopy.Core", "Infrastructure", "GameHudThemeImportService.cs");
            string cfgExcSrc = ReadRepoTextCached("HUDnopy.Core", "Infrastructure", "ConfigService.cs");
            string piperExcSrc = ReadRepoTextCached("HUDnopy.Core", "Audio", "PiperTtsService.cs");
            string mwExcSrc = ReadRepoTextCached("HUDnopy.Desktop", "MainWindow.xaml.cs");
            Assert(platformSrc.Contains("Could not trust certificate: {AppDiagnosticsLogger.SanitizeText(ex.Message)}", StringComparison.Ordinal) &&
                   platformSrc.Contains("Could not remove certificate: {AppDiagnosticsLogger.SanitizeText(ex.Message)}", StringComparison.Ordinal) &&
                   themeImportSrc.Contains("Failed to update GraphicsConfigurationOverride.xml: {AppDiagnosticsLogger.SanitizeText(ex.Message)}", StringComparison.Ordinal) &&
                   themeImportSrc.Contains("Failed restoring GraphicsConfigurationOverride.xml: {AppDiagnosticsLogger.SanitizeText(ex.Message)}", StringComparison.Ordinal) &&
                   cfgExcSrc.Contains("Invalid portable config: {AppDiagnosticsLogger.SanitizeText(ex.Message)}", StringComparison.Ordinal) &&
                   piperExcSrc.Contains("PiperLocFmt(\"piperExceptionFmt\", AppDiagnosticsLogger.SanitizeText(ex.Message))", StringComparison.Ordinal) &&
                   wsCoreSrc.Contains("\"webPortErrorFmt\"", StringComparison.Ordinal) &&
                   wsCoreSrc.Contains("AppDiagnosticsLogger.SanitizeText(ex.Message)", StringComparison.Ordinal),
                "All 7 Core status/error messages must sanitize ex.Message via AppDiagnosticsLogger.SanitizeText.");
            Assert(mwExcSrc.Contains("RunUi(\"Search Debounce\",", StringComparison.Ordinal) &&
                   mwExcSrc.Contains("RunUi(\"Header Clock Tick\",", StringComparison.Ordinal),
                "MainWindow _searchDebounceTimer.Tick and _headerClockTimer.Tick must route through RunUi.");
        }

        // 63. v1.4.0 COVAS AI Expansion (Blocks A, B, C): new services/queries/shortcuts, proposals/actions/events, 6-lang cues & Multi-CMDR persistence
        {
            string tmpCovasDir = Path.Combine(Path.GetTempPath(), $"hudnopy-covas-exp-{Guid.NewGuid():N}");
            string cmdrADir = Path.Combine(tmpCovasDir, "cmdrA");
            string cmdrBDir = Path.Combine(tmpCovasDir, "cmdrB");
            string cmdrCorruptDir = Path.Combine(tmpCovasDir, "cmdrCorrupt");
            Directory.CreateDirectory(tmpCovasDir);
            Directory.CreateDirectory(cmdrADir);
            Directory.CreateDirectory(cmdrBDir);
            Directory.CreateDirectory(cmdrCorruptDir);
            try
            {
                var cfgSvc = new ConfigService(Path.Combine(tmpCovasDir, "config.json"));
                cfgSvc.Current.EnableAiCopilot = true;
                cfgSvc.Current.InterfaceLanguage = "en-GB";
                cfgSvc.Current.EnableMobilePush = false;
                var hub = new GameEventHub();
                var binds = new BindingsService(cfgSvc);
                var input = new InputSimulatorService(binds, cfgSvc);
                using var watcher = new EliteFileWatcherService(cfgSvc, input, hub, autoStart: false);
                using var spansh = new SpanshSystemDataService(cfgSvc, watcher);
                using var comm = new CommunitySyncService(cfgSvc, watcher, hub);
                using var galnet = new GalnetService();
                using var gStat = new GalaxyStatusService();
                using var alerts = new AlertService(cfgSvc, watcher, hub);
                using var piper = new PiperTtsService();
                using var speech = new AlertSpeechService(alerts, cfgSvc, piper);
                using var ledger = new SessionLedgerService(hub, Path.Combine(tmpCovasDir, "ledger.json"));
                using var encounters = new TacticalEncounterService(hub, watcher, Path.Combine(tmpCovasDir, "enc.json"));
                using var gcz = new GroundConflictZoneService(watcher, hub);
                using var autonomy = new ShipAutonomyService(watcher);
                using var canopy = new CanopyBreachProtocolService(cfgSvc, watcher, hub, spansh, autonomy);
                using var recorder = new FlightRecorderService(watcher, hub, Path.Combine(tmpCovasDir, "rec"));
                using var rebuy = new RebuyAuditService(cfgSvc, watcher, hub);
                var covasPrivacy = new StreamerPrivacyService(cfgSvc);
                using var covasCopilot = new AiCopilotService(cfgSvc, watcher, binds, input, spansh, comm, galnet, gStat, speech, hub, alertService: alerts)
                {
                    StreamerPrivacy = covasPrivacy,
                    SessionLedger = ledger,
                    TacticalEncounters = encounters,
                    GroundCz = gcz,
                    CanopyBreach = canopy,
                    FlightRecorder = recorder,
                    ShipAutonomy = autonomy,
                    RebuyAudit = rebuy
                };

                // Block A: ApplicationServices wires all new COVAS properties
                string appSvcSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "ApplicationServices.cs");
                foreach (string prop in new[] { "FlightSafety =", "CanopyBreach =", "GroundCz =", "SessionLedger =", "TacticalEncounters =", "OutfittingComparator =", "WingSync =", "BindsLauncher =", "ScreenshotManager =", "FlightRecorder =", "SystemHealth =", "ShipAutonomy =", "AiCopilot.RavenColonial =", "AiCopilot.MobilePush =", "AiCopilot.SwitchCommanderDirectory(" })
                {
                    Assert(appSvcSrc.Contains(prop, StringComparison.Ordinal),
                        $"ApplicationServices.cs must wire '{prop}' onto AiCopilot.");
                }

                // Block A: prompt builder documents new queries and actions
                string pbSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "AiCopilot", "AiPromptBuilder.cs");
                foreach (string token in new[] { "FLIGHT_SAFETY", "EMERGENCY", "GROUND_CZ", "TACTICAL_ENCOUNTERS", "BUILD_COMPARE", "AT_RISK", "JUMP_SANDBOX", "WING_SYNC", "CONTROLS", "SURFACE_GUIDE", "COMMS_REPLY", "DISCOVERY_CARD", "FLIGHT_RECORDER", "MOBILE_PUSH", "RadioAutoContextEnabled", "RadioDspMode", "NightModeSetting" })
                {
                    Assert(pbSrc.Contains(token, StringComparison.Ordinal),
                        $"AiPromptBuilder.cs must document '{token}'.");
                }

                // Block A: zero-LLM instant local queries
                var (okSar, sarReply) = covasCopilot.TryAnswerInstantTelemetryQuery(cfgSvc.Current, "sco");
                var (okAtRisk, atRiskReply) = covasCopilot.TryAnswerInstantTelemetryQuery(cfgSvc.Current, "at risk capital");
                var (okJump, jumpReply) = covasCopilot.TryAnswerInstantTelemetryQuery(cfgSvc.Current, "unladen jump");
                var (okCtrl, ctrlReply) = covasCopilot.TryAnswerInstantTelemetryQuery(cfgSvc.Current, "what key landing gear");
                Assert(okSar && sarReply.Contains("SCO:", StringComparison.Ordinal) &&
                       okAtRisk && atRiskReply.Contains("At-Risk Capital", StringComparison.Ordinal) &&
                       okJump && jumpReply.Contains("Jump Sandbox", StringComparison.Ordinal) &&
                       okCtrl && ctrlReply.Contains("Controls", StringComparison.Ordinal),
                    $"COVAS zero-LLM instant queries failed: sar='{sarReply}', risk='{atRiskReply}', jump='{jumpReply}', ctrl='{ctrlReply}'.");

                // Block A: new [[QUERY:...]] directives + Streamer Privacy redaction
                string qSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "AiCopilot", "AiQueryExecutor.cs");
                foreach (string qName in new[] { "\"FLIGHT_SAFETY\"", "\"EMERGENCY\"", "\"GROUND_CZ\"", "\"TACTICAL_ENCOUNTERS\"", "\"BUILD_COMPARE\"", "\"AT_RISK\"", "\"JUMP_SANDBOX\"", "\"WING_SYNC\"", "\"CONTROLS\"", "\"RAVEN_COLONIAL\"", "\"SURFACE_GUIDE\"", "\"SYSTEM_HEALTH\"", "\"AUTONOMY\"", "\"QUICK_FLIP\"", "\"PAD_GUARD\"", "\"BULK_TAX\"", "\"STORED_MODULES\"", "\"ASTROPHOTOGRAPHY\"", "\"UNLOCK_ROADMAP\"", "\"RARE_GOODS\"" })
                {
                    Assert(qSrc.Contains(qName, StringComparison.Ordinal),
                        $"AiQueryExecutor.cs must handle {qName}.");
                }

                // Block B: ConfigProposalManager accepts new toggles/enums and strictly rejects EnableMcpWriteTools
                string propSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "AiCopilot", "AiConfigProposalManager.cs");
                foreach (string k in new[] { "EnableRavenColonial", "EnableMobilePush", "EnableWingSync", "EnableObsOverlay", "EnableMcpServer", "EnableHardwareApi", "EnableHardwareActions", "EnablePrometheusMetrics", "RadioAutoContextEnabled", "RadioDspMode", "WhisperUseGpuVulkan", "NightModeSetting" })
                {
                    Assert(propSrc.Contains($"\"{k}\"", StringComparison.Ordinal),
                        $"AiConfigProposalManager must allow proposal key '{k}'.");
                }
                Assert(!propSrc.Contains("EnableMcpWriteTools", StringComparison.Ordinal),
                    "AiConfigProposalManager must never allow COVAS to modify EnableMcpWriteTools.");

                // Behavioral: AiConfigProposalManager accepts and applies new toggles/enums and rejects EnableMcpWriteTools
                var propMgr = new AiConfigProposalManager(cfgSvc, watcher, speech, null, null, static () => null, static () => { });
                propMgr.EnqueueConfigProposal("EnableMcpWriteTools", "true", "Rejected?");
                Assert(propMgr.GetPendingConfigProposals().Count == 0,
                    "AiConfigProposalManager must reject EnableMcpWriteTools proposals.");
                propMgr.EnqueueConfigProposal("RadioAutoContextEnabled", "true", "Auto-DJ?");
                propMgr.EnqueueConfigProposal("RadioDspMode", "cockpit", "Radio DSP?");
                propMgr.EnqueueConfigProposal("NightModeSetting", "on", "Night mode?");
                propMgr.EnqueueConfigProposal("EnableRavenColonial", "true", "Raven?");
                Assert(propMgr.GetPendingConfigProposals().Count == 4,
                    $"Expected 4 queued COVAS proposals, got {propMgr.GetPendingConfigProposals().Count}.");
                var (appliedCount, appliedMsg) = propMgr.ApplyAllConfigProposals();
                Assert(appliedCount == 4 &&
                       cfgSvc.Current.RadioAutoContextEnabled &&
                       cfgSvc.Current.RadioDspMode == "cockpit" &&
                       cfgSvc.Current.NightModeSetting == "on" &&
                       cfgSvc.Current.EnableRavenColonial,
                    $"Expected all 4 COVAS proposals to apply cleanly (count={appliedCount}, msg='{appliedMsg}').");

                string actSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "AiCopilot", "AiCopilotService.Actions.cs");
                foreach (string act in new[] { "case \"COMMS_REPLY\":", "case \"DISCOVERY_CARD\":", "case \"FLIGHT_RECORDER\":", "case \"MOBILE_PUSH\":", "\"ravencolonial\"", "\"autodj\"", "\"vulkan\"", "\"nightmode\"" })
                {
                    Assert(actSrc.Contains(act, StringComparison.Ordinal),
                        $"AiCopilotService.Actions.cs must support '{act}'.");
                }

                // Block B + C: Expanded BuildDynamicEventCue across 6 languages + privacy redaction
                using (var docInter = JsonDocument.Parse("""{"Submitted":true,"IsPlayer":true,"Interdictor":"CMDR SecretGanker"}"""))
                using (var docCarrier = JsonDocument.Parse("""{"StationName":"ABC-123","StarSystem":"Sol"}"""))
                using (var docTharg = JsonDocument.Parse("""{"Message":"Thargoid shutdown field detected"}"""))
                {
                    var evInter = new GameJournalEvent("Interdicted", DateTimeOffset.UtcNow, docInter.RootElement.Clone(), false);
                    var evCarrier = new GameJournalEvent("CarrierJump", DateTimeOffset.UtcNow, docCarrier.RootElement.Clone(), false);
                    var evTharg = new GameJournalEvent("ReceiveText", DateTimeOffset.UtcNow, docTharg.RootElement.Clone(), false);

                    string? interRedacted = AiCopilotService.BuildDynamicEventCue(evInter, hideTargetsAndCmdr: true, language: "en-GB");
                    string? carrierRedacted = AiCopilotService.BuildDynamicEventCue(evCarrier, hideLocation: true, hideCarrier: true, language: "es-ES");
                    Assert(!string.IsNullOrWhiteSpace(interRedacted) && !interRedacted.Contains("SecretGanker", StringComparison.Ordinal) &&
                           !string.IsNullOrWhiteSpace(carrierRedacted) && !carrierRedacted.Contains("ABC-123", StringComparison.Ordinal) && !carrierRedacted.Contains("Sol", StringComparison.Ordinal),
                        $"Dynamic event cues must redact player/carrier/location under privacy (inter='{interRedacted}', carrier='{carrierRedacted}').");

                    var distinctCues = new HashSet<string>(StringComparer.Ordinal);
                    foreach (string lang in new[] { "en-GB", "es-ES", "fr-FR", "de-DE", "ru-RU", "pt-BR" })
                    {
                        string? c = AiCopilotService.BuildDynamicEventCue(evTharg, language: lang);
                        Assert(!string.IsNullOrWhiteSpace(c), $"BuildDynamicEventCue Thargoid cue missing for {lang}.");
                        distinctCues.Add(c!);
                    }
                    Assert(distinctCues.Count == 6,
                        $"BuildDynamicEventCue must produce 6 distinct localized cues (got {distinctCues.Count}).");
                }

                // Block B: Watchlist hostile cue via TacticalEncounterService
                encounters.SetWatchlistTag("CMDR BadGuy", "hostile");
                using (var docTarget = JsonDocument.Parse("""{"TargetLocked":true,"PilotName":"CMDR BadGuy","Ship":"FerDeLance"}"""))
                {
                    var evTgt = new GameJournalEvent("ShipTargeted", DateTimeOffset.UtcNow, docTarget.RootElement.Clone(), false);
                    string? wlCue = AiCopilotService.BuildDynamicEventCue(evTgt, language: "en-GB", tacticalEncounters: encounters);
                    string? wlHidden = AiCopilotService.BuildDynamicEventCue(evTgt, hideTargetsAndCmdr: true, language: "en-GB", tacticalEncounters: encounters);
                    Assert(!string.IsNullOrWhiteSpace(wlCue) && wlCue.Contains("BadGuy", StringComparison.Ordinal) &&
                           !string.IsNullOrWhiteSpace(wlHidden) && !wlHidden.Contains("BadGuy", StringComparison.Ordinal),
                        $"Watchlist dynamic cue mismatch (visible='{wlCue}', hidden='{wlHidden}').");
                }

                // Block C: Multi-CMDR (FID) isolation + initial adoption + corrupt file safety (Rule #9)
                cfgSvc.Current.AiCommanderMemory = new List<string> { "Prefers neutrons" };
                covasCopilot.SwitchCommanderDirectory(cmdrADir, isInitialAdoption: true);
                string cmdrAFile = Path.Combine(cmdrADir, AiCopilotService.StateFileName);
                Assert(File.Exists(cmdrAFile) && File.ReadAllText(cmdrAFile).Contains("Prefers neutrons", StringComparison.Ordinal),
                    "Initial adoption must persist legacy AiCommanderMemory to covas-state.json.");

                // Switch to CMDR B (fresh dir) -> must clear CMDR A's memory
                covasCopilot.SwitchCommanderDirectory(cmdrBDir, isInitialAdoption: false);
                Assert(cfgSvc.Current.AiCommanderMemory.Count == 0,
                    "Switching to a fresh commander directory must clear prior commander memory.");

                // Switch back to CMDR A -> must restore CMDR A's memory
                covasCopilot.SwitchCommanderDirectory(cmdrADir, isInitialAdoption: false);
                Assert(cfgSvc.Current.AiCommanderMemory.Count == 1 && cfgSvc.Current.AiCommanderMemory[0] == "Prefers neutrons",
                    "Switching back to CMDR A must restore CMDR A's persisted memory.");

                // Switch to corrupt directory -> must clear memory without overwriting corrupt file
                string corruptFile = Path.Combine(cmdrCorruptDir, AiCopilotService.StateFileName);
                File.WriteAllText(corruptFile, "{not-valid-json");
                covasCopilot.SwitchCommanderDirectory(cmdrCorruptDir, isInitialAdoption: false);
                Assert(cfgSvc.Current.AiCommanderMemory.Count == 0 && File.ReadAllText(corruptFile) == "{not-valid-json",
                    "Corrupt covas-state.json must clear in-memory state without overwriting the corrupt file.");
            }
            finally
            {
                try { if (Directory.Exists(tmpCovasDir)) Directory.Delete(tmpCovasDir, recursive: true); } catch { }
            }
        }

        // 64. v1.4.0 COVAS AI Pass 2: complete QueryAppConfigAudit, 4 grouped LLM queries, JournalArchiver/HeadTracking wiring & localized actionLogs
        {
            string tmpAuditDir = Path.Combine(Path.GetTempPath(), $"hudnopy-covas-audit-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpAuditDir);
            try
            {
                var cfgSvc = new ConfigService(Path.Combine(tmpAuditDir, "config.json"));
                var hub = new GameEventHub();
                var binds = new BindingsService(cfgSvc);
                var input = new InputSimulatorService(binds, cfgSvc);
                using var watcher = new EliteFileWatcherService(cfgSvc, input, hub, autoStart: false);
                using var alerts = new AlertService(cfgSvc, watcher, hub);
                using var piper = new PiperTtsService();
                using var speech = new AlertSpeechService(alerts, cfgSvc, piper);
                var propMgr = new AiConfigProposalManager(cfgSvc, watcher, speech, null, null, static () => null, static () => { });
                string audit = propMgr.QueryAppConfigAudit(hideLocation: true);
                foreach (string expected in new[] { "RadioAutoDJ=", "RadioDSP=", "Soundboard=", "Haptics=", "HeadTracking=", "WhisperVulkan=", "NightMode=", "ObsOverlay=", "Mcp=", "HardwareApi=", "HardwareActions=", "Prometheus=", "RavenColonial=", "MobilePush=", "WingSync=" })
                {
                    Assert(audit.Contains(expected, StringComparison.Ordinal),
                        $"QueryAppConfigAudit must include '{expected}'. Got: {audit}");
                }
            }
            finally
            {
                try { if (Directory.Exists(tmpAuditDir)) Directory.Delete(tmpAuditDir, recursive: true); } catch { }
            }

            string qExecSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "AiCopilot", "AiQueryExecutor.cs");
            string pBuildSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "AiCopilot", "AiPromptBuilder.cs");
            string appSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "ApplicationServices.cs");
            string actSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "AiCopilot", "AiCopilotService.Actions.cs");

            foreach (string grp in new[] { "FLIGHT_OPS", "SHIP_CARE", "COMBAT_EXT", "LORE_CODEX" })
            {
                Assert(qExecSrc.Contains($"\"{grp}\"", StringComparison.Ordinal) &&
                       pBuildSrc.Contains(grp, StringComparison.Ordinal),
                    $"Grouped COVAS query '{grp}' must be implemented in AiQueryExecutor and documented in AiPromptBuilder.");
            }
            Assert(appSrc.Contains("JournalArchiver = JournalArchiver", StringComparison.Ordinal) &&
                   appSrc.Contains("HeadTracking = HeadTracking", StringComparison.Ordinal) &&
                   qExecSrc.Contains("HeadTracking:", StringComparison.Ordinal) &&
                   qExecSrc.Contains("JournalArchiver:", StringComparison.Ordinal),
                "JournalArchiver and HeadTracking must be wired into AiCopilot and exposed in SYSTEM_HEALTH.");
            Assert(!actSrc.Contains("está desactivado en Ajustes", StringComparison.Ordinal) &&
                   !actSrc.Contains("Modo Streamer Privacy activo:", StringComparison.Ordinal) &&
                   !actSrc.Contains("Seguridad manos libres:", StringComparison.Ordinal) &&
                   actSrc.Contains("ActionHandsFreeBlocked", StringComparison.Ordinal),
                "AiCopilotService.Actions.cs must localize disabled/privacy/hands-free actionLogs via AiCopilotLocalizer.");
            foreach (string actionName in new[] { "ARDENT_SEARCH", "BGS_WATCH_ADD", "BGS_WATCH_REMOVE", "DSSA_FIND", "TOGGLE_INTEGRATION" })
            {
                Assert(pBuildSrc.Contains(actionName, StringComparison.Ordinal),
                    $"AiPromptBuilder.cs must document existing action '{actionName}'.");
            }
        }

        // 65. v1.4.0 UI i18n Blocks 1-3: FirstRunWizard, Crash Dialog, Desktop/OBS Overlays, XAML combos & Web HUD parity
        {
            string wizardSrc = ReadRepoTextCached("HUDnopy.Desktop", "UI", "Windows", "FirstRunWizardWindow.cs");
            string appXamlSrc = ReadRepoTextCached("HUDnopy.Desktop", "App.xaml.cs");
            string overlaySrc = ReadRepoTextCached("HUDnopy.Desktop", "UI", "Windows", "HudOverlayWindow.cs");
            string wsEpSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "WebServer", "WebServerService.Endpoints.cs");
            string obsJsSrc = ReadRepoTextCached("Web", "obs-overlay.js");
            string obsHtmlSrc = ReadRepoTextCached("Web", "obs-overlay.html");
            string mainOpsSrc = ReadRepoTextCached("HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.Operations.cs");
            string webHtmlSrc = ReadRepoTextCached("Web", "index.html");
            string webRenderSrc = ReadRepoTextCached("Web", "js", "render-core.js");

            Assert(wizardSrc.Contains("ApplyWizardLanguage", StringComparison.Ordinal) &&
                   wizardSrc.Contains("SettingsTranslations.ForLanguage", StringComparison.Ordinal) &&
                   wizardSrc.Contains("wizardStep1Title", StringComparison.Ordinal),
                "FirstRunWizardWindow must localize all steps dynamically via SettingsTranslations.");
            Assert(appXamlSrc.Contains("crashExportZipIssue", StringComparison.Ordinal) &&
                   appXamlSrc.Contains("crashPrivacyNotice", StringComparison.Ordinal) &&
                   appXamlSrc.Contains("TryGetSettingsText", StringComparison.Ordinal),
                "App.xaml.cs crash dialog must use localized SettingsTranslations with safe fallback.");
            Assert(overlaySrc.Contains("FlightTranslations.ForLanguage", StringComparison.Ordinal) &&
                   overlaySrc.Contains("overlayDrag", StringComparison.Ordinal) &&
                   overlaySrc.Contains("overlayNextJumps", StringComparison.Ordinal),
                "HudOverlayWindow must localize telemetry labels, hints, and canopy status.");
            Assert(wsEpSrc.Contains("obsLabelUnsoldData", StringComparison.Ordinal) &&
                   obsHtmlSrc.Contains("id=\"obsLabelShip\"", StringComparison.Ordinal) &&
                   obsJsSrc.Contains("d.labels", StringComparison.Ordinal),
                "OBS overlay API, HTML, and JS must pass and apply localized labels.");
            Assert(mainOpsSrc.Contains("item.Tag?.ToString()", StringComparison.Ordinal) &&
                   mainOpsSrc.Contains("selectedItem.Tag?.ToString()", StringComparison.Ordinal),
                "MainWindow.Operations must match and persist canonical CmbWatchlistTag.Tag values.");
            Assert(webHtmlSrc.Contains("data-operations-key=\"watchlistTagHostile\"", StringComparison.Ordinal) &&
                   webHtmlSrc.Contains("data-deck-key=\"waitingTitle\"", StringComparison.Ordinal) &&
                   webHtmlSrc.Contains("data-flight-key=\"jumpBoostNeutron\"", StringComparison.Ordinal) &&
                   webHtmlSrc.Contains("data-operations-key=\"sbPreviewFuelFull\"", StringComparison.Ordinal) &&
                   webRenderSrc.Contains("getElementById('webCheatsheetCategory')", StringComparison.Ordinal),
                "Web HUD HTML and render-core.js must localize Watchlist, Deck waiting state, Jump Boost, Soundboard, and Cheatsheet filter.");
        }

        // 66. v1.4.0 UI i18n Blocks 4-6: Desktop status bar messages, Core integrations/audio/web errors, ShipIntegrity & StoredModules
        {
            var modState = new ShipState
            {
                CurrentSystem = "Sol",
                StationName = "Abraham Lincoln",
                RawFlags = (uint)EliteStatusFlags.Docked,
                StoredModules =
                [
                    new StoredModuleItem { Name = "FSD", DisplayName = "FSD", StarSystem = "Sol", StationName = "Abraham Lincoln" },
                    new StoredModuleItem { Name = "Shield", DisplayName = "Shield", StarSystem = "Deciat", StationName = "Farseer Inc" },
                    new StoredModuleItem { Name = "Thrusters", DisplayName = "Thrusters", StarSystem = "Sol", StationName = "Abraham Lincoln", InTransit = true }
                ]
            };
            var modEs = StoredModulesOptimizerService.Analyze(modState, language: "es-ES");
            Assert(modEs.FilteredRows.Any(r => r.TransferDisplay == "Aquí") &&
                   modEs.FilteredRows.Any(r => r.TransferDisplay == "Remoto") &&
                   modEs.FilteredRows.Any(r => r.TransferDisplay == "En tránsito"),
                "StoredModulesOptimizerService must localize transfer labels to es-ES.");
            var modEn = StoredModulesOptimizerService.Analyze(modState);
            Assert(modEn.FilteredRows.Any(r => r.TransferDisplay == "Here") &&
                   modEn.FilteredRows.Any(r => r.TransferDisplay == "Remote") &&
                   modEn.FilteredRows.Any(r => r.TransferDisplay == "In Transit"),
                "StoredModulesOptimizerService default language must remain en-GB.");

            var (frFields, _) = UnifiedDataMerger.MergeRouteSystemRemoteFields(
                new RouteSystemSpanshSummary("Sol", 40, 12, "", "Federation", "Democracy", "High Tech", "High", 1000, ""),
                new RouteSystemEdsmSummary("Sol", true, "Federation", "Democracy", "High Tech", "High", 1000, "Mother Gaia", 40, 12, "", ""),
                language: "fr-FR");
            Assert(frFields.Any(f => f.Label == "Économie") &&
                   frFields.Any(f => f.Label == "Découverte EDSM"),
                "UnifiedDataMerger must localize route system labels to fr-FR.");

            string spanshRoutes = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "SpanshSystemDataService.Routes.cs");
            string spanshSearch = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "SpanshSystemDataService.Search.cs");
            string commSync = ReadRepoTextCached("HUDnopy.Core", "Services", "CommunitySync", "CommunitySyncService.cs");
            string capiSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "FrontierCapiService.cs");
            string piperSrc = ReadRepoTextCached("HUDnopy.Core", "Audio", "PiperTtsService.cs");
            string integritySrc = ReadRepoTextCached("HUDnopy.Core", "Services", "Operations", "FleetAndEngineering", "ShipIntegrityService.cs");
            string mwTel = ReadRepoTextCached("HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.Telemetry.cs");
            string mwAi = ReadRepoTextCached("HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.AiCopilot.cs");

            Assert(!spanshRoutes.Contains("Spansh está desactivado", StringComparison.Ordinal) &&
                   !spanshSearch.Contains("Spansh está desactivado", StringComparison.Ordinal),
                "Spansh routes/search must not contain hardcoded Spanish error literals.");
            Assert(!commSync.Contains("Modo Replay activo", StringComparison.Ordinal) &&
                   !capiSrc.Contains("Frontier cAPI está desactivado", StringComparison.Ordinal),
                "CommunitySync and Frontier cAPI must use SettingsTranslations.");
            Assert(!mwTel.Contains("Refusing to write to a symlink", StringComparison.Ordinal) &&
                   !mwAi.Contains("Refusing to write to a symlink", StringComparison.Ordinal),
                "MainWindow status messages must use SettingsTranslations.");
            Assert(piperSrc.Contains("SettingsTranslations.ForLanguage", StringComparison.Ordinal) &&
                   integritySrc.Contains("paintGuardRepairedWarningFmt", StringComparison.Ordinal),
                "PiperTtsService and ShipIntegrityService must localize runtime messages.");

            // Pass-2 non-accented Spanish stragglers & Web tooltip parity
            string edsmSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "CommunitySync", "EdsmSyncClient.cs");
            string webHtml = ReadRepoTextCached("Web", "index.html");
            Assert(!commSync.Contains("EDSM desactivado.", StringComparison.Ordinal) &&
                   !commSync.Contains("Inara desactivado.", StringComparison.Ordinal) &&
                   !capiSrc.Contains("Frontier cAPI no conectado.", StringComparison.Ordinal) &&
                   !spanshRoutes.Contains("Tiempo de espera agotado en Spansh", StringComparison.Ordinal) &&
                   !piperSrc.Contains("Motor Piper TTS instalado.", StringComparison.Ordinal) &&
                   !edsmSrc.Contains("Distancia desde ", StringComparison.Ordinal),
                "Core integration/audio services must not retain non-accented Spanish straggler literals.");
            Assert(webHtml.Contains("data-operations-tooltip-key=\"galnetPrevTip\"", StringComparison.Ordinal) &&
                   webHtml.Contains("data-operations-tooltip-key=\"closeModalTip\"", StringComparison.Ordinal) &&
                   webHtml.Contains("data-flight-tooltip-key=\"processHealthTip\"", StringComparison.Ordinal),
                "Web/index.html must localize GalNet player, status bar health/issues, and modal close tooltips.");

            // Pass-3 final Core cooldowns, Piper TTS missing-voice prompt, and HttpAiProviderClient error messages
            string ravenSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "RavenColonialService.cs");
            string bgsSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "EliteBgsWatchlistService.cs");
            string pushSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "MobilePushNotificationService.cs");
            string httpAiSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "AiCopilot", "HttpAiProviderClient.cs");
            Assert(!ravenSrc.Contains("antes de volver a", StringComparison.Ordinal) &&
                   !bgsSrc.Contains("antes de volver a", StringComparison.Ordinal) &&
                   !pushSrc.Contains("antes de volver a", StringComparison.Ordinal) &&
                   !piperSrc.Contains("Voz Piper no descargada", StringComparison.Ordinal),
                "Integration cooldowns and Piper missing-voice error must use SettingsTranslations.");
            Assert(!httpAiSrc.Contains("Configura tu Gemini API Key", StringComparison.Ordinal) &&
                   !httpAiSrc.Contains("Configura el endpoint y", StringComparison.Ordinal) &&
                   !httpAiSrc.Contains("Error al consultar modelos", StringComparison.Ordinal) &&
                   !httpAiSrc.Contains("Respuesta vacía del proveedor IA", StringComparison.Ordinal) &&
                   !httpAiSrc.Contains("Error de conexión IA:", StringComparison.Ordinal),
                "HttpAiProviderClient user-facing error messages must use SettingsTranslations.");

            // Blocks 1 & 2: final Core Spanish stragglers and 6-language COVAS proactive/error localization
            string webSrvSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "WebServer", "WebServerService.cs");
            string discordSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "DiscordIntegrationService.cs");
            string spanshFactionsSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "SpanshFactionsDumpService.cs");
            string expSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "Exploration", "ExpeditionAnalyticsService.cs");
            string aiSvcSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "AiCopilot", "AiCopilotService.cs");
            Assert(!webSrvSrc.Contains("Activo en puerto ", StringComparison.Ordinal) &&
                   !piperSrc.Contains("Piper excepción:", StringComparison.Ordinal) &&
                   !discordSrc.Contains("Discord: espera ", StringComparison.Ordinal) &&
                   !spanshFactionsSrc.Contains("Spansh: espera ", StringComparison.Ordinal) &&
                   !spanshRoutes.Contains("Introduce sistema de destino", StringComparison.Ordinal) &&
                   !spanshRoutes.Contains("Sistema de origen desconocido", StringComparison.Ordinal) &&
                   !capiSrc.Contains("Desconectado de Frontier cAPI.", StringComparison.Ordinal) &&
                   !capiSrc.Contains("Token de Frontier caducado.", StringComparison.Ordinal) &&
                   !capiSrc.Contains("Frontier cAPI sin datos nuevos", StringComparison.Ordinal) &&
                   !expSrc.Contains("No se pudieron leer los diarios de vuelo en", StringComparison.Ordinal),
                "Block 1 Core service messages must use SettingsTranslations/ExplorationTranslations.");
            Assert(!aiSvcSrc.Contains("Copiloto IA cerrado.", StringComparison.Ordinal) &&
                   !aiSvcSrc.Contains("Copiloto IA desactivado.", StringComparison.Ordinal) &&
                   !aiSvcSrc.Contains("Activa el Copiloto IA en AJUSTES", StringComparison.Ordinal) &&
                   !aiSvcSrc.Contains("No se detectó audio del micrófono.", StringComparison.Ordinal) &&
                   !aiSvcSrc.Contains("No se pudo capturar la pantalla.", StringComparison.Ordinal) &&
                   !aiSvcSrc.Contains("COVAS (Táctico)", StringComparison.Ordinal),
                "Block 2 AiCopilotService errors and tactical speaker label must be localized.");

            string[] sixLangs = ["en-GB", "es-ES", "fr-FR", "de-DE", "ru-RU", "pt-BR"];
            Assert(sixLangs.Select(l => HUDnopy.Services.AiCopilot.AiCopilotLocalizer.ProactiveZeroLimpets(l)).Distinct(StringComparer.Ordinal).Count() == 6 &&
                   sixLangs.Select(l => HUDnopy.Services.AiCopilot.AiCopilotLocalizer.ProactiveInterdiction(l, true, "Test")).Distinct(StringComparer.Ordinal).Count() == 6 &&
                   sixLangs.Select(l => HUDnopy.Services.AiCopilot.AiCopilotLocalizer.DockedSummary(l, "Jameson", "1")).Distinct(StringComparer.Ordinal).Count() == 6 &&
                   sixLangs.Select(l => HUDnopy.Services.AiCopilot.AiCopilotLocalizer.FssScanComplete(l, 12, "1,000,000", "")).Distinct(StringComparer.Ordinal).Count() == 6 &&
                   sixLangs.Select(l => HUDnopy.Services.AiCopilot.AiCopilotLocalizer.SaaBioSignals(l, "Body 1", 3)).Distinct(StringComparer.Ordinal).Count() == 6 &&
                   sixLangs.Select(l => HUDnopy.Services.AiCopilot.AiCopilotLocalizer.TacticalSpeakerLabel(l)).Distinct(StringComparer.Ordinal).Count() == 6,
                "AiCopilotLocalizer proactive announcements and tactical speaker label must produce distinct strings across all 6 languages.");

            // Blocks 3 & 4A: 6-language ExplorationAnomalyEngine, Desktop inspector/settings, and Web HUD JS dynamic labels
            var anomParent = new ExplorationBodyItem
            {
                BodyId = 10,
                PlanetClass = "Sudarsky class III gas giant",
                AtmosphereComposition = [new ExplorationMaterialItem { Name = "Helium", Percent = 31.2 }],
                Rings = [new ExplorationRingItem { Name = "Ring A", RingClass = "eRingClass_Metalic", InnerRadiusMeters = 80_000_000, OuterRadiusMeters = 180_000_000 }]
            };
            var anomMoon = new ExplorationBodyItem
            {
                BodyId = 11,
                DirectParentBodyId = 10,
                ParentPlanetBodyId = 10,
                Landable = true,
                SurfaceGravity = 3.5 * 9.80665,
                SemiMajorAxisMeters = 120_000_000
            };
            var anomStar = new ExplorationBodyItem { StarType = "N" };
            var anomOpts = ExplorationAnomalyEngine.AnomalyDetectionOptions.Default;
            Assert(sixLangs.Select(l => ExplorationAnomalyEngine.EvaluateBodyAnomalies(anomMoon, [anomParent, anomMoon], anomOpts, l).First(h => h.Code == "extreme-gravity").DisplayText).Distinct(StringComparer.Ordinal).Count() == 6 &&
                   sixLangs.Select(l => ExplorationAnomalyEngine.EvaluateBodyAnomalies(anomMoon, [anomParent, anomMoon], anomOpts, l).First(h => h.Code == "shepherd-moon").DisplayText).Distinct(StringComparer.Ordinal).Count() == 6 &&
                   sixLangs.Select(l => ExplorationAnomalyEngine.EvaluateBodyAnomalies(anomParent, [anomParent, anomMoon], anomOpts, l).First(h => h.Code == "helium-rich-boxel").DisplayText).Distinct(StringComparer.Ordinal).Count() == 6 &&
                   sixLangs.Select(l => ExplorationAnomalyEngine.EvaluateBodyAnomalies(anomStar, [anomStar], anomOpts, l).First(h => h.Code == "rare-star").DisplayText).Distinct(StringComparer.Ordinal).Count() == 6 &&
                   sixLangs.Select(l => ExplorationAnomalyEngine.EvaluateHgeCandidate("Empire", "None", 5_000_000, l)!.SummaryText).Distinct(StringComparer.Ordinal).Count() == 6,
                "ExplorationAnomalyEngine anomalies and HGE summaries must produce distinct strings across all 6 languages.");

            string mwInspectorSrc = ReadRepoTextCached("HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.DetailInspector.cs");
            string mwTacticalSrc = ReadRepoTextCached("HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.TacticalAndUtilities.cs");
            string mwDiagSrc = ReadRepoTextCached("HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.DiagnosticsAndAbout.cs");
            string webHelpersJs = ReadRepoTextCached("Web", "js", "render-helpers.js");
            string webOpsExpJs = ReadRepoTextCached("Web", "js", "ops-exploration.js");
            Assert(mwInspectorSrc.Contains("MaterialTranslations.ForLanguage(_uiLanguage)", StringComparison.Ordinal) &&
                   mwTacticalSrc.Contains("bindsVaultStatusFmt", StringComparison.Ordinal) &&
                   mwDiagSrc.Contains("updateAvailableSizeFmt", StringComparison.Ordinal) &&
                   webHelpersJs.Contains("${state.sectionLanguage}|", StringComparison.Ordinal) &&
                   webHelpersJs.Contains("webApisOff", StringComparison.Ordinal) &&
                   webOpsExpJs.Contains("boxelSummaryFmt", StringComparison.Ordinal),
                "Block 3 & 4A Desktop inspector/settings and Web HUD JS dynamic labels must use localized resources and language-keyed caches.");

            // Block 4B-1: AFK Guardian, Anti-Xeno Tactical, Flight Checklist, Route Feeder, and GalNet Voice Reader
            string chkDir = Path.Combine(Path.GetTempPath(), $"hudnopy_b4b1_chk_{Guid.NewGuid():N}");
            Directory.CreateDirectory(chkDir);
            try
            {
                string chkLang = "es-ES";
                var chkCfg = new ConfigService(Path.Combine(chkDir, "config.json"));
                var chkBindings = new BindingsService(chkCfg);
                using var chkInput = new InputSimulatorService(chkBindings, chkCfg);
                var chkHub = new GameEventHub();
                using var chkWatcher = new EliteFileWatcherService(chkCfg, chkInput, chkHub, autoStart: false);
                using var chkSvc = new FlightChecklistService(chkWatcher, chkHub, chkDir, () => chkLang);
                chkSvc.RefreshForLanguage();
                string esProfile = chkSvc.Current.ProfileName;
                string esLabel = chkSvc.Current.Items[0].Label;

                chkLang = "fr-FR";
                chkSvc.RefreshForLanguage();
                string frProfile = chkSvc.Current.ProfileName;
                string frLabel = chkSvc.Current.Items[0].Label;
                Assert(esProfile != frProfile && esLabel != frLabel &&
                       esLabel.Contains("Depósito", StringComparison.Ordinal) &&
                       frLabel.Contains("Réservoir", StringComparison.Ordinal),
                    $"FlightChecklistService must localize and invalidate cache on language change (es='{esLabel}', fr='{frLabel}').");

                using var galnetSvc = new GalnetService();
                using var galnetPlayer = new GalnetVoiceReaderService(galnetSvc, null, () => "de-DE");
                Assert(galnetPlayer.CurrentSnapshot.SummaryText.Contains("GalNet-Sprachleser", StringComparison.Ordinal) &&
                       galnetPlayer.BuildVoiceSummary().Contains("keine Artikel", StringComparison.Ordinal),
                    $"GalnetVoiceReaderService must localize idle/no-article messages (got '{galnetPlayer.CurrentSnapshot.SummaryText}').");
            }
            finally
            {
                try { Directory.Delete(chkDir, recursive: true); } catch { }
            }

            string afkSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "TacticalAndSurvival", "AfkGuardianService.cs");
            string axSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "TacticalAndSurvival", "AntiXenoTacticalService.cs");
            string rfSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "Exploration", "RouteFeederService.cs");
            Assert(afkSrc.Contains("FlightTranslations.ForLanguage", StringComparison.Ordinal) &&
                   axSrc.Contains("OperationsTranslations.ForLanguage", StringComparison.Ordinal) &&
                   rfSrc.Contains("FlightTranslations.ForLanguage", StringComparison.Ordinal) &&
                   !afkSrc.Contains("\"Shields offline (ShieldState)\"", StringComparison.Ordinal) &&
                   !axSrc.Contains("\"ENERGY SURGE DETECTED", StringComparison.Ordinal) &&
                   !rfSrc.Contains("\"Next hop copied:", StringComparison.Ordinal),
                "Block 4B-1 services (AFK Guardian, Anti-Xeno, Route Feeder) must use localized dictionaries.");

            // Block 4B-2A: Raven Colonial, Mobile Push, Discord, Spansh Factions Dump, and Specialized Vision
            string specVisSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "AiCopilot", "SpecializedVisionService.cs");
            Assert(ravenSrc.Contains("Loc(\"ravenDisabledMsg\")", StringComparison.Ordinal) &&
                   !ravenSrc.Contains("\"Raven Colonial is disabled.\"", StringComparison.Ordinal) &&
                   pushSrc.Contains("Loc(\"pushDisabledMsg\")", StringComparison.Ordinal) &&
                   !pushSrc.Contains("\"No ntfy URL or Telegram bot configured.\"", StringComparison.Ordinal) &&
                   discordSrc.Contains("Loc(\"discordDisabledMsg\")", StringComparison.Ordinal) &&
                   !discordSrc.Contains("\"Empty screenshot buffer.\"", StringComparison.Ordinal) &&
                   spanshFactionsSrc.Contains("Loc(\"spanshFactionsDisabledMsg\")", StringComparison.Ordinal) &&
                   !spanshFactionsSrc.Contains("\"Downloading factions.json.gz...\"", StringComparison.Ordinal) &&
                   specVisSrc.Contains("Loc(\"visionCovasDisabledMsg\")", StringComparison.Ordinal) &&
                   !specVisSrc.Contains("\"Missing item identifier.\"", StringComparison.Ordinal),
                "Block 4B-2A integration and vision services must use SettingsTranslations.");

            // Block 4B-2B: Cockpit Radio, Binds Profile & Launcher, Whisper STT, and Flight Recorder
            string recDir = Path.Combine(Path.GetTempPath(), $"hudnopy_b4b2b_rec_{Guid.NewGuid():N}");
            Directory.CreateDirectory(recDir);
            try
            {
                var recCfg = new ConfigService(Path.Combine(recDir, "config.json"));
                var recBindings = new BindingsService(recCfg);
                using var recInput = new InputSimulatorService(recBindings, recCfg);
                var recHub = new GameEventHub();
                using var recWatcher = new EliteFileWatcherService(recCfg, recInput, recHub, autoStart: false);
                using var recSvc = new FlightRecorderService(recWatcher, recHub, recDir, () => "es-ES");
                var (repOk, repMsg) = await recSvc.StartReplayAsync(Path.Combine(recDir, "missing.hudrec.gz"));
                Assert(recSvc.GetStatus().StatusText == "Grabadora en espera" &&
                       !repOk && repMsg == "Archivo de grabación no encontrado.",
                    $"FlightRecorderService must localize idle status and missing-file error (status='{recSvc.GetStatus().StatusText}', msg='{repMsg}').");
            }
            finally
            {
                try { Directory.Delete(recDir, recursive: true); } catch { }
            }

            string radioSrc = ReadRepoTextCached("HUDnopy.Core", "Audio", "CockpitRadioService.cs");
            string bindsLauncherSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "HardwareAndInput", "BindsProfileLauncherService.cs");
            string whisperSrc = ReadRepoTextCached("HUDnopy.Core", "Audio", "WhisperSttService.cs");
            string recSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "Telemetry", "FlightRecorderService.cs");
            Assert(radioSrc.Contains("Loc(\"radioNoStationsMsg\")", StringComparison.Ordinal) &&
                   !radioSrc.Contains("\"No stations.\"", StringComparison.Ordinal) &&
                   bindsLauncherSrc.Contains("Loc(\"bindsProfileNameEmptyMsg\")", StringComparison.Ordinal) &&
                   !bindsLauncherSrc.Contains("\"Profile name cannot be empty.\"", StringComparison.Ordinal) &&
                   whisperSrc.Contains("Loc(\"whisperNotInstalledMsg\")", StringComparison.Ordinal) &&
                   !whisperSrc.Contains("\"Invalid WAV audio buffer.\"", StringComparison.Ordinal) &&
                   recSrc.Contains("Loc(\"recFileNotFoundMsg\")", StringComparison.Ordinal) &&
                   !recSrc.Contains("\"Recording contains 0 telemetry frames.\"", StringComparison.Ordinal),
                "Block 4B-2B services (Radio, Binds Launcher, Whisper STT, Flight Recorder) must use SettingsTranslations.");

            // Final Localization Sweep: remaining Core stragglers, Desktop partials, and Web HUD JS modules
            string navDir = Path.Combine(Path.GetTempPath(), $"hudnopy_final_nav_{Guid.NewGuid():N}");
            Directory.CreateDirectory(navDir);
            try
            {
                var navCfg = new ConfigService(Path.Combine(navDir, "config.json"));
                navCfg.Current.InterfaceLanguage = "es-ES";
                var navBindings = new BindingsService(navCfg);
                using var navInput = new InputSimulatorService(navBindings, navCfg);
                var navHub = new GameEventHub();
                using var navWatcher = new EliteFileWatcherService(navCfg, navInput, navHub, autoStart: false);
                using var navSvc = new PlanetaryNavigationAssistService(navCfg, navWatcher);
                var (navOk, navMsg) = navSvc.SetTarget(999, 0);
                Assert(!navOk && navMsg.Contains("coordenadas", StringComparison.OrdinalIgnoreCase),
                    $"PlanetaryNavigationAssistService.SetTarget must localize invalid coordinate errors (got '{navMsg}').");
            }
            finally
            {
                try { Directory.Delete(navDir, recursive: true); } catch { }
            }

            string finalWsSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "WebServer", "WebServerService.cs");
            string finalHwSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "WebServer", "WebServerService.Endpoints.Hardware.cs");
            string finalGalnetSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "GalnetService.cs");
            string finalAiSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "AiCopilot", "AiCopilotService.cs");
            string finalHttpAiSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "AiCopilot", "HttpAiProviderClient.cs");
            string finalCapiSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "FrontierCapiService.cs");
            string finalSyncSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "CommunitySync", "CommunitySyncService.cs");
            string finalCarrierSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "Operations", "Trade", "CarrierOperationsAnalyticsService.cs");
            string finalCommsSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "Operations", "CommsHubService.cs");
            string finalInputSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "HardwareAndInput", "InputSimulatorService.cs");
            string finalNavSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "Exploration", "PlanetaryNavigationAssistService.cs");
            string finalPiperSrc = ReadRepoTextCached("HUDnopy.Core", "Audio", "PiperTtsService.cs");
            Assert(finalWsSrc.Contains("\"webStoppedStatus\"", StringComparison.Ordinal) &&
                   finalWsSrc.Contains("\"webPortErrorFmt\"", StringComparison.Ordinal) &&
                   !finalWsSrc.Contains("\"Detenido\"", StringComparison.Ordinal) &&
                   finalHwSrc.Contains("\"hardwarePipSequenceBusyMsg\"", StringComparison.Ordinal) &&
                   finalGalnetSrc.Contains("\"galnetCancelledMsg\"", StringComparison.Ordinal) &&
                   finalGalnetSrc.Contains("\"galnetSupersededMsg\"", StringComparison.Ordinal) &&
                   finalAiSrc.Contains("AiSettingsLoc(\"aiEnableInSettingsMsg\"", StringComparison.Ordinal) &&
                   finalAiSrc.Contains("AiSettingsLoc(\"aiScreenCaptureFailedMsg\"", StringComparison.Ordinal) &&
                   finalHttpAiSrc.Contains("\"aiWindowsSpeechWindowsOnlyMsg\"", StringComparison.Ordinal) &&
                   finalCapiSrc.Contains("CapiLoc(\"capiReplayPausedMsg\")", StringComparison.Ordinal) &&
                   finalSyncSrc.Contains("SyncLoc(\"syncCancelledMsg\")", StringComparison.Ordinal) &&
                   finalSyncSrc.Contains("SyncLoc(\"edsmPrivacyPausedMsg\")", StringComparison.Ordinal) &&
                   finalSyncSrc.Contains("SyncLoc(\"edsmCancelledMsg\")", StringComparison.Ordinal) &&
                   finalCarrierSrc.Contains("SettingsLoc(\"carrierArdentDisabledMsg\")", StringComparison.Ordinal) &&
                   finalCarrierSrc.Contains("SettingsLoc(\"carrierArbitragePrivacyPausedMsg\")", StringComparison.Ordinal) &&
                   finalCarrierSrc.Contains("SettingsLoc(\"carrierNoActiveOrdersMsg\")", StringComparison.Ordinal) &&
                   finalCommsSrc.Contains("SettingsLoc(\"commsMissingPresetIdMsg\")", StringComparison.Ordinal) &&
                   finalCommsSrc.Contains("SettingsLocFmt(\"commsPresetNotFoundFmt\"", StringComparison.Ordinal) &&
                   finalInputSrc.Contains("SettingsLoc(\"inputEmptyMessageMsg\")", StringComparison.Ordinal) &&
                   finalInputSrc.Contains("\"inputUnsupportedPlatformMsg\"", StringComparison.Ordinal) &&
                   finalInputSrc.Contains("\"inputCommsCancelledMsg\"", StringComparison.Ordinal) &&
                   finalNavSrc.Contains("\"navInvalidCoordinatesMsg\"", StringComparison.Ordinal) &&
                   finalPiperSrc.Contains("PiperLoc(\"piperUnsupportedPlatformMsg\")", StringComparison.Ordinal) &&
                   finalPiperSrc.Contains("PiperLoc(\"piperSymlinkBlockedMsg\")", StringComparison.Ordinal) &&
                   finalPiperSrc.Contains("PiperLoc(\"piperDownloadingEngineMsg\")", StringComparison.Ordinal) &&
                   finalPiperSrc.Contains("PiperLoc(\"piperExtractingEngineMsg\")", StringComparison.Ordinal),
                "Final sweep Core services must use localized dictionary keys with no remaining hardcoded Spanish/English stragglers.");

            string finalMwDiagSrc = ReadRepoTextCached("HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.DiagnosticsAndAbout.cs");
            string finalMwExplSrc = ReadRepoTextCached("HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.ExplorationAndLore.cs");
            string finalMwTacSrc = ReadRepoTextCached("HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.TacticalAndUtilities.cs");
            string finalMwTelSrc = ReadRepoTextCached("HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.Telemetry.cs");
            Assert(finalMwDiagSrc.Contains("st[\"updateDownloadingVersionFmt\"]", StringComparison.Ordinal) &&
                   finalMwDiagSrc.Contains("st[\"updateDownloadedApplyPromptFmt\"]", StringComparison.Ordinal) &&
                   finalMwDiagSrc.Contains("st[\"updateDownloadingAssetFmt\"]", StringComparison.Ordinal) &&
                   finalMwDiagSrc.Contains("st[\"updateInstallerReadyPromptFmt\"]", StringComparison.Ordinal) &&
                   finalMwExplSrc.Contains("\"buckyballDockMetaFmt\"", StringComparison.Ordinal) &&
                   finalMwTacSrc.Contains("ops[\"cqcDetailsFmt\"]", StringComparison.Ordinal) &&
                   finalMwTacSrc.Contains("ops[\"cqcLiveArenaSuffix\"]", StringComparison.Ordinal) &&
                   finalMwTelSrc.Contains("flight[\"shipIntegrityLastRepairFmt\"]", StringComparison.Ordinal),
                "Final sweep Desktop MainWindow partials must use localized dictionary keys.");

            string finalAudioJs = ReadRepoTextCached("Web", "js", "audio-radio.js");
            string finalCovasJs = ReadRepoTextCached("Web", "js", "covas.js");
            string finalLayoutJs = ReadRepoTextCached("Web", "js", "layout-editor.js");
            string finalOpsJs = ReadRepoTextCached("Web", "js", "operations.js");
            string finalOpsImmJs = ReadRepoTextCached("Web", "js", "ops-immersion.js");
            string finalOpsTacJs = ReadRepoTextCached("Web", "js", "ops-tactical.js");
            string finalUtilsJs = ReadRepoTextCached("Web", "js", "utils.js");
            Assert(finalAudioJs.Contains("webVoiceMirrorTapToast", StringComparison.Ordinal) &&
                   finalAudioJs.Contains("webRadioPlaybackFailedToast", StringComparison.Ordinal) &&
                   finalAudioJs.Contains("webRadioMirrorTapToast", StringComparison.Ordinal) &&
                   finalCovasJs.Contains("webCovasStillAnsweringToast", StringComparison.Ordinal) &&
                   finalCovasJs.Contains("webHandsFreePausedFmt", StringComparison.Ordinal) &&
                   finalLayoutJs.Contains("webDesktopLayoutNotLoadedToast", StringComparison.Ordinal) &&
                   finalOpsJs.Contains("webCsvTooLargeToast", StringComparison.Ordinal) &&
                   finalOpsJs.Contains("webCsvReadErrorToast", StringComparison.Ordinal) &&
                   finalOpsJs.Contains("webCsvEmptyToast", StringComparison.Ordinal) &&
                   finalOpsJs.Contains("webCsvTooLargeFeederToast", StringComparison.Ordinal) &&
                   finalOpsJs.Contains("webPasteRouteFirstToast", StringComparison.Ordinal) &&
                   finalOpsImmJs.Contains("webLogbookRemovedToast", StringComparison.Ordinal) &&
                   finalOpsImmJs.Contains("webMacroStoppedToast", StringComparison.Ordinal) &&
                   finalOpsImmJs.Contains("webMacroTriggerStepsRequiredToast", StringComparison.Ordinal) &&
                   finalOpsImmJs.Contains("webMacrosResetToast", StringComparison.Ordinal) &&
                   finalOpsTacJs.Contains("webTargetBuildClearedToast", StringComparison.Ordinal) &&
                   finalOpsTacJs.Contains("webHullSealsCopiedToast", StringComparison.Ordinal) &&
                   finalOpsTacJs.Contains("webFuelRatsCopiedToast", StringComparison.Ordinal) &&
                   finalOpsTacJs.Contains("webRepairSearchCompleteToast", StringComparison.Ordinal) &&
                   finalOpsTacJs.Contains("webAxResetToast", StringComparison.Ordinal) &&
                   finalOpsTacJs.Contains("webAxCausticClearedToast", StringComparison.Ordinal) &&
                   finalOpsTacJs.Contains("webRareGoodsClearedToast", StringComparison.Ordinal) &&
                   finalUtilsJs.Contains("webClipboardUnavailableToast", StringComparison.Ordinal),
                "Final sweep Web HUD JS modules must reference localized translation keys.");

            // Block A + B Pass: remaining Spanish stragglers, Web/Desktop parity, integrations & infrastructure
            var (updOk, updMsg) = UpdateCheckService.LaunchDownloadedInstaller("", "", language: "es-ES");
            Assert(!updOk && updMsg.Contains("ruta del instalador", StringComparison.OrdinalIgnoreCase),
                $"UpdateCheckService.LaunchDownloadedInstaller must localize errors (got '{updMsg}').");

            string bndDir = Path.Combine(Path.GetTempPath(), $"hudnopy_ab_binds_{Guid.NewGuid():N}");
            Directory.CreateDirectory(bndDir);
            try
            {
                var bndCfg = new ConfigService(Path.Combine(bndDir, "config.json"));
                bndCfg.Current.InterfaceLanguage = "fr-FR";
                bndCfg.Current.BindingsFolderPath = bndDir;
                var bndSvc = new BindingsService(bndCfg);
                Assert(bndSvc.ActivePresetName == "Clavier par défaut ED" &&
                       bndSvc.ActiveBindsFilePath.Contains("aucun fichier .binds", StringComparison.OrdinalIgnoreCase),
                    $"BindingsService default profile must localize (preset='{bndSvc.ActivePresetName}', path='{bndSvc.ActiveBindsFilePath}').");
            }
            finally
            {
                try { Directory.Delete(bndDir, recursive: true); } catch { }
            }

            string abRenderCore = ReadRepoTextCached("Web", "js", "render-core.js");
            string abRenderExpl = ReadRepoTextCached("Web", "js", "render-exploration.js");
            string abIndexHtml = ReadRepoTextCached("Web", "index.html");
            string abWizard = ReadRepoTextCached("HUDnopy.Desktop", "UI", "Windows", "FirstRunWizardWindow.cs");
            string abPiper = ReadRepoTextCached("HUDnopy.Core", "Audio", "PiperTtsService.cs");
            string abArdent = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "ArdentMarketService.cs");
            string abDssa = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "EdastroCanonnService.cs");
            string abBgs = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "EliteBgsWatchlistService.cs");
            string abCmdr = ReadRepoTextCached("HUDnopy.Core", "Infrastructure", "CommanderProfileService.cs");
            string abBundle = ReadRepoTextCached("HUDnopy.Core", "Infrastructure", "ProfileBundleService.cs");
            string abArchiver = ReadRepoTextCached("HUDnopy.Core", "Infrastructure", "JournalArchiverService.cs");
            string abProposal = ReadRepoTextCached("HUDnopy.Core", "Services", "AiCopilot", "AiConfigProposalManager.cs");
            Assert(abRenderCore.Contains("shipIntegrityLastRepairFmt", StringComparison.Ordinal) &&
                   abRenderExpl.Contains("buckyballIdleBadge", StringComparison.Ordinal) &&
                   finalOpsTacJs.Contains("webSurvivalStandby", StringComparison.Ordinal) &&
                   finalOpsTacJs.Contains("webSurvivalStatusFmt", StringComparison.Ordinal) &&
                   finalOpsTacJs.Contains("webGczStatsFmt", StringComparison.Ordinal) &&
                   abIndexHtml.Contains("data-operations-key=\"webRadioVolLabel\"", StringComparison.Ordinal) &&
                   finalMwTacSrc.Contains("postMortemDetailsFmt", StringComparison.Ordinal) &&
                   abWizard.Contains("\"theme.\" + preset.AccentHex", StringComparison.Ordinal) &&
                   abPiper.Contains("piperInstallErrorFmt", StringComparison.Ordinal) &&
                   abPiper.Contains("piperVoiceAlreadyInstalledFmt", StringComparison.Ordinal) &&
                   abPiper.Contains("piperPackCompletedFmt", StringComparison.Ordinal) &&
                   abPiper.Contains("piperDownloadingVoiceFmt", StringComparison.Ordinal) &&
                   abPiper.Contains("piperSymlinkWriteBlockedMsg", StringComparison.Ordinal) &&
                   abArdent.Contains("ardentDisabledMsg", StringComparison.Ordinal) &&
                   abDssa.Contains("dssaNearestCarriersFmt", StringComparison.Ordinal) &&
                   abBgs.Contains("eliteBgsDisabledMsg", StringComparison.Ordinal) &&
                   abCmdr.Contains("cmdrInvalidFidMsg", StringComparison.Ordinal) &&
                   abBundle.Contains("bundleExportSuccessFmt", StringComparison.Ordinal) &&
                   abArchiver.Contains("archiverSuccessFmt", StringComparison.Ordinal) &&
                   abProposal.Contains("aiProposalExpiredMsg", StringComparison.Ordinal),
                "Block A + B localization pass must wire all target Web, Desktop, integration, and infrastructure keys.");

            // Block C1: Tactical & Survival services (Emergency Rescue, Canopy Breach, GCZ, Powerplay 2.0, Wing Sync)
            var rescueState = new ShipState
            {
                CommanderName = "CMDR Test",
                CurrentSystem = "Sol",
                HasFuelTelemetry = true,
                FuelMain = 0,
                FuelMax = 16,
                FuelReservoir = 0,
                CockpitBreached = true
            };
            var rescueEs = EmergencyRescueService.BuildSnapshot(rescueState, null, "es-ES");
            Assert(rescueEs.DistressReason.Contains("CÓDIGO ROJO", StringComparison.Ordinal) &&
                   rescueEs.FuelRatsText.Contains("CODE RED", StringComparison.Ordinal),
                $"EmergencyRescueService must localize DistressReason while preserving English IRC dispatch text (reason='{rescueEs.DistressReason}').");

            var ppDe = PowerplayTacticalService.BuildActivitySuggestions(PowerplaySystemStatus.Empty, null, null, "de-DE");
            Assert(ppDe.Count == 1 && ppDe[0].Activity.Contains("Galaktischen Macht", StringComparison.Ordinal),
                $"PowerplayTacticalService suggestions must localize to de-DE (got '{ppDe.FirstOrDefault()?.Activity}').");

            var gczHub = new GameEventHub();
            var gczCfg = new ConfigService(Path.Combine(Path.GetTempPath(), $"hudnopy_c1_gcz_{Guid.NewGuid():N}.json"));
            using (var gczInput = new InputSimulatorService(new BindingsService(gczCfg), gczCfg))
            using (var gczWatcher = new EliteFileWatcherService(gczCfg, gczInput, gczHub, autoStart: false))
            {
                string gczLang = "fr-FR";
                using var gczSvc = new GroundConflictZoneService(gczWatcher, gczHub, () => gczLang);
                gczSvc.RefreshForLanguage();
                Assert(gczSvc.Current.StatusText == "Veille",
                    $"GroundConflictZoneService.RefreshForLanguage must localize idle status to fr-FR (got '{gczSvc.Current.StatusText}').");
            }

            string c1Canopy = ReadRepoTextCached("HUDnopy.Core", "Services", "TacticalAndSurvival", "CanopyBreachProtocolService.cs");
            string c1Wing = ReadRepoTextCached("HUDnopy.Core", "Services", "TacticalAndSurvival", "WingSyncService.cs");
            Assert(c1Canopy.Contains("canopyActiveGuidanceFmt", StringComparison.Ordinal) &&
                   c1Canopy.Contains("canopyStandbyGuidanceFmt", StringComparison.Ordinal) &&
                   c1Canopy.Contains("canopySearchingRepair", StringComparison.Ordinal) &&
                   c1Wing.Contains("wingStatusDisabled", StringComparison.Ordinal) &&
                   c1Wing.Contains("wingStatusConnectedE2ee", StringComparison.Ordinal) &&
                   c1Wing.Contains("wingStatusHostActiveFmt", StringComparison.Ordinal),
                "Block C1 CanopyBreachProtocolService and WingSyncService must use localized keys.");

            // Block C2: Fleet/Engineering, Trade, Exploration & Plugin services
            bool okOutfit = OutfittingBuildComparatorService.TryImportTargetBuild("", out _, out _, out _, out string outfitErrEs, "es-ES");
            Assert(!okOutfit && outfitErrEs.Contains("vacía", StringComparison.OrdinalIgnoreCase),
                $"OutfittingBuildComparatorService must localize import errors to es-ES (got '{outfitErrEs}').");

            var rebuyDe = RebuyAuditService.Evaluate(1_000_000, 0, 3, 0, 0, 0, 0, null, language: "de-DE");
            Assert(rebuyDe.RiskLevel == "unknown" &&
                   rebuyDe.SummaryText.Contains("Rückkaufkosten", StringComparison.Ordinal) &&
                   rebuyDe.AtRiskSummary.Contains("Risikokapital", StringComparison.Ordinal),
                $"RebuyAuditService must keep canonical RiskLevel while localizing summaries to de-DE (summary='{rebuyDe.SummaryText}', atRisk='{rebuyDe.AtRiskSummary}').");

            var paxState = new ShipState
            {
                PassengerManifest = [new PassengerItem { Count = 4, Wanted = true, DestinationSystem = "Sol" }]
            };
            var paxFr = PassengerAdvisorService.Evaluate(paxState, language: "fr-FR");
            Assert(paxFr.RiskBanner.Contains("RECHERCHÉ", StringComparison.Ordinal) &&
                   paxFr.Summary.Contains("Missions :", StringComparison.Ordinal),
                $"PassengerAdvisorService must localize risk banner and summary to fr-FR (banner='{paxFr.RiskBanner}', summary='{paxFr.Summary}').");

            string c2Shop = ReadRepoTextCached("HUDnopy.Core", "Services", "Operations", "FleetAndEngineering", "EngineeringShoppingPlannerService.cs");
            string c2Smuggle = ReadRepoTextCached("HUDnopy.Core", "Services", "Operations", "Trade", "SmugglingAndRareGoodsService.cs");
            string c2Screen = ReadRepoTextCached("HUDnopy.Core", "Services", "Exploration", "ScreenshotManagerService.cs");
            string c2Plugin = ReadRepoTextCached("HUDnopy.Core", "Infrastructure", "DeclarativePluginService.cs");
            Assert(c2Shop.Contains("shopAddBlueprintFirstMsg", StringComparison.Ordinal) &&
                   c2Shop.Contains("shopSummaryFmt", StringComparison.Ordinal) &&
                   c2Smuggle.Contains("smuggleAdviceClean", StringComparison.Ordinal) &&
                   c2Smuggle.Contains("rareBadgeOptimal", StringComparison.Ordinal) &&
                   c2Screen.Contains("screenConvertedOkFmt", StringComparison.Ordinal) &&
                   c2Screen.Contains("screenCardRendererUnavailableMsg", StringComparison.Ordinal) &&
                   c2Plugin.Contains("pluginSummaryCountsFmt", StringComparison.Ordinal),
                "Block C2 services (Shopping Planner, Smuggling/Rares, Screenshots, Plugins) must use localized keys.");
        }
    }

    private sealed class ThrowingThenOkThemeApplier : IHudThemeApplier
    {
        public int Attempts { get; private set; }
        public void ApplyTheme(string accentHex, string secondaryHex) => throw new InvalidOperationException("Simulated theme failure");
        public void ApplyPalette(HudColorPalette palette)
        {
            Attempts++;
            if (Attempts == 1)
                throw new InvalidOperationException("Simulated palette failure");
        }
    }

    private sealed class SineTestSampleProvider(NAudio.Wave.WaveFormat format, float freqHz) : NAudio.Wave.ISampleProvider
    {
        private int _sample;
        public NAudio.Wave.WaveFormat WaveFormat => format;

        public int Read(Span<float> buffer)
        {
            int ch = Math.Max(1, format.Channels);
            float inc = 2f * MathF.PI * freqHz / format.SampleRate;
            for (int i = 0; i < buffer.Length; i += ch)
            {
                float v = MathF.Sin(_sample++ * inc) * 0.4f;
                for (int c = 0; c < ch && i + c < buffer.Length; c++)
                    buffer[i + c] = v;
            }
            return buffer.Length;
        }
    }

    private sealed class CallbackTestHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class CountingDiscoveryCardRenderer : IDiscoveryCardRenderer
    {
        public int Calls { get; private set; }
        public bool RenderDiscoveryCard(
            string sourceImagePath,
            string outputPngPath,
            DiscoveryCardOverlayData overlay,
            out string errorMessage)
        {
            Calls++;
            errorMessage = "Should not be invoked";
            return false;
        }
    }

    private sealed class StubDiscoveryCardRenderer : IDiscoveryCardRenderer
    {
        public bool RenderDiscoveryCard(
            string sourceImagePath,
            string outputPngPath,
            DiscoveryCardOverlayData overlay,
            out string errorMessage)
        {
            File.WriteAllBytes(outputPngPath, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00]);
            errorMessage = "";
            return true;
        }
    }
}
