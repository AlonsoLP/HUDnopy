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
            string dbSrc = File.ReadAllText(Path.Combine(repoRoot, "HUDnopy.Core", "Storage", "Sqlite", "HudnopyDatabase.cs"));
            string recSrc = File.ReadAllText(Path.Combine(repoRoot, "HUDnopy.Core", "Services", "Telemetry", "FlightRecorderService.cs"));
            string snapSrc = File.ReadAllText(Path.Combine(repoRoot, "HUDnopy.Core", "Services", "Telemetry", "EliteFileWatcherService.Snapshots.cs"));
            string fwSrc = File.ReadAllText(Path.Combine(repoRoot, "HUDnopy.Core", "Services", "Telemetry", "EliteFileWatcherService.cs"));
            string jehSrc = File.ReadAllText(Path.Combine(repoRoot, "HUDnopy.Core", "Services", "Telemetry", "JournalEventHelpers.cs"));
            Assert(dbSrc.Contains("IsReparsePointPath", StringComparison.Ordinal), "HudnopyDatabase must guard paths against reparse points.");
            Assert(recSrc.Contains("IsReparsePointPath", StringComparison.Ordinal) && recSrc.Contains("FileMode.CreateNew", StringComparison.Ordinal),
                "FlightRecorderService must guard against reparse points and open temp files with FileMode.CreateNew.");
            Assert(snapSrc.Contains("FileAttributes.ReparsePoint", StringComparison.Ordinal) && snapSrc.Contains("MaxSnapshotJsonFileBytes", StringComparison.Ordinal),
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
            string whisperSrc = File.ReadAllText(Path.Combine(repoRootB3, "HUDnopy.Core", "Audio", "WhisperSttService.cs"));
            string piperSrc = File.ReadAllText(Path.Combine(repoRootB3, "HUDnopy.Core", "Audio", "PiperTtsService.cs"));
            string helperSrc = File.ReadAllText(Path.Combine(repoRootB3, "HUDnopy.Core", "Audio", "AudioPlaybackHelper.cs"));
            string soundSrc = File.ReadAllText(Path.Combine(repoRootB3, "HUDnopy.Core", "Audio", "AlertSoundService.cs"));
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
            Assert(soundSrc.Contains("JournalEventHelpers.IsReparsePointPath", StringComparison.Ordinal),
                "AlertSoundService must skip/reject reparse points for custom alert sound files.");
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
            string localQSrc = File.ReadAllText(Path.Combine(repoRootB4, "HUDnopy.Core", "Services", "AiCopilot", "AiCopilotService.LocalQueries.cs"));
            string actionsSrc = File.ReadAllText(Path.Combine(repoRootB4, "HUDnopy.Core", "Services", "AiCopilot", "AiCopilotService.Actions.cs"));
            string visionSrc = File.ReadAllText(Path.Combine(repoRootB4, "HUDnopy.Core", "Services", "AiCopilot", "SpecializedVisionService.cs"));
            string cadetSrc = File.ReadAllText(Path.Combine(repoRootB4, "HUDnopy.Core", "Services", "AiCopilot", "CadetTutorService.cs"));
            string promptSrc = File.ReadAllText(Path.Combine(repoRootB4, "HUDnopy.Core", "Services", "AiCopilot", "AiPromptBuilder.cs"));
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
            string codexSrc = File.ReadAllText(Path.Combine(expDir, "CodexTrackerService.cs"));
            string loreSrc = File.ReadAllText(Path.Combine(expDir, "LoreRadarService.cs"));
            string logbookSrc = File.ReadAllText(Path.Combine(expDir, "CommanderLogbookService.cs"));
            string feederSrc = File.ReadAllText(Path.Combine(expDir, "RouteFeederService.cs"));
            string notesSrc = File.ReadAllText(Path.Combine(expDir, "FieldNotesService.cs"));
            string buckySrc = File.ReadAllText(Path.Combine(expDir, "BuckyballTimerService.cs"));
            string shotSrc = File.ReadAllText(Path.Combine(expDir, "ScreenshotManagerService.cs"));
            string analyticsSrc = File.ReadAllText(Path.Combine(expDir, "ExpeditionAnalyticsService.cs"));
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
            string capiSrc = File.ReadAllText(Path.Combine(intDir, "FrontierCapiService.cs"));
            string factionsSrc = File.ReadAllText(Path.Combine(intDir, "SpanshFactionsDumpService.cs"));
            string spanshSrc = File.ReadAllText(Path.Combine(intDir, "SpanshSystemDataService.cs"));
            string spanshRoutesSrc = File.ReadAllText(Path.Combine(intDir, "SpanshSystemDataService.Routes.cs"));
            string galpediaSrc = File.ReadAllText(Path.Combine(intDir, "GalpediaService.cs"));
            string bgsSrc = File.ReadAllText(Path.Combine(intDir, "EliteBgsWatchlistService.cs"));
            string ravenSrc = File.ReadAllText(Path.Combine(intDir, "RavenColonialService.cs"));
            string pushSrc = File.ReadAllText(Path.Combine(intDir, "MobilePushNotificationService.cs"));
            string discordSrc = File.ReadAllText(Path.Combine(intDir, "DiscordIntegrationService.cs"));
            string eddnSrc = File.ReadAllText(Path.Combine(syncDir, "EddnSyncClient.cs"));
            string edsmSrc = File.ReadAllText(Path.Combine(syncDir, "EdsmSyncClient.cs"));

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
            string helpersSrc = File.ReadAllText(Path.Combine(repoRootB7, "HUDnopy.Core", "Services", "Telemetry", "JournalEventHelpers.cs"));
            string appSvcSrc = File.ReadAllText(Path.Combine(repoRootB7, "HUDnopy.Core", "Services", "ApplicationServices.cs"));
            string wingSrc = File.ReadAllText(Path.Combine(repoRootB7, "HUDnopy.Core", "Services", "TacticalAndSurvival", "WingSyncService.cs"));
            string slfSrc = File.ReadAllText(Path.Combine(repoRootB7, "HUDnopy.Core", "Services", "TacticalAndSurvival", "SlfCrewTrackerService.cs"));
            string quickFlipSrc = File.ReadAllText(Path.Combine(repoRootB7, "HUDnopy.Core", "Services", "Operations", "Trade", "StationQuickFlipEvaluator.cs"));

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
            string certSrc = File.ReadAllText(Path.Combine(repoRootB8, "HUDnopy.Core", "Services", "WebServer", "WebHttpsCertificate.cs"));
            string secSrc = File.ReadAllText(Path.Combine(repoRootB8, "HUDnopy.Core", "Services", "WebServer", "WebServerService.Security.cs"));
            string immSrc = File.ReadAllText(Path.Combine(repoRootB8, "HUDnopy.Core", "Services", "WebServer", "WebServerService.Endpoints.Immersion.cs"));
            string snapSrc = File.ReadAllText(Path.Combine(repoRootB8, "HUDnopy.Core", "Services", "WebServer", "WebServerService.Snapshot.cs"));
            string epSrc = File.ReadAllText(Path.Combine(repoRootB8, "HUDnopy.Core", "Services", "WebServer", "WebServerService.Endpoints.cs"));
            string mcpSrc = File.ReadAllText(Path.Combine(repoRootB8, "HUDnopy.Core", "Services", "Mcp", "HudnopyMcpServerService.cs"));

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
            string utilsJs = File.ReadAllText(Path.Combine(repoRootB9, "Web", "js", "utils.js"));
            string immJs = File.ReadAllText(Path.Combine(repoRootB9, "Web", "js", "ops-immersion.js"));
            string expJs = File.ReadAllText(Path.Combine(repoRootB9, "Web", "js", "ops-exploration.js"));
            string tacJs = File.ReadAllText(Path.Combine(repoRootB9, "Web", "js", "ops-tactical.js"));
            string opsJs = File.ReadAllText(Path.Combine(repoRootB9, "Web", "js", "operations.js"));
            string stateJs = File.ReadAllText(Path.Combine(repoRootB9, "Web", "js", "state.js"));
            string panelsJs = File.ReadAllText(Path.Combine(repoRootB9, "Web", "js", "render-panels.js"));
            string avionicsJs = File.ReadAllText(Path.Combine(repoRootB9, "Web", "js", "avionics-maps.js"));
            string helpersJs = File.ReadAllText(Path.Combine(repoRootB9, "Web", "js", "render-helpers.js"));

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

            string explSrc = File.ReadAllText(Path.Combine(repoRootB10, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.ExplorationAndLore.cs"));
            Assert(explSrc.Contains("LastDiscoveryCardHiddenLocation", StringComparison.Ordinal) &&
                   explSrc.Contains("LastDiscoveryCardHiddenCmdr", StringComparison.Ordinal) &&
                   explSrc.Contains("Path.GetExtension(path), \".png\"", StringComparison.Ordinal),
                "BtnOpenLastDiscoveryCard_Click must validate Streamer Privacy flags, reparse points, and .png extension.");

            string tacSrc = File.ReadAllText(Path.Combine(repoRootB10, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.TacticalAndUtilities.cs"));
            int hideCarrierFieldNoteCount = tacSrc.Split("privacy.HideLocation || privacy.HideCarrier || privacy.HideTargetsAndCmdr", StringSplitOptions.None).Length - 1;
            Assert(hideCarrierFieldNoteCount >= 2,
                $"ApplyFieldNotesToUi and BtnAddFieldNote_Click must include privacy.HideCarrier, found {hideCarrierFieldNoteCount}.");

            string telSrc = File.ReadAllText(Path.Combine(repoRootB10, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.Telemetry.cs"));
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

            string overlaySrc = File.ReadAllText(Path.Combine(repoRootB11, "HUDnopy.Desktop", "UI", "Windows", "HudOverlayWindow.cs"));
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

            string wikiAlerts = File.ReadAllText(Path.Combine(wikiDirB12, "Alerts-System.md"));
            Assert(wikiAlerts.Contains("`srv-copilot`", StringComparison.Ordinal),
                "wiki/Alerts-System.md must document the 82nd native alert 'srv-copilot'.");

            string wikiAudio = File.ReadAllText(Path.Combine(wikiDirB12, "Audio-Mixer-and-Cockpit-Radio.md"));
            Assert(wikiAudio.Contains("`high_g_creak`", StringComparison.Ordinal) &&
                   wikiAudio.Contains("`neutron_crackle`", StringComparison.Ordinal) &&
                   wikiAudio.Contains("`thermal_pulse`", StringComparison.Ordinal),
                "wiki/Audio-Mixer-and-Cockpit-Radio.md must document all 8 soundboard cues.");

            string wikiArch = File.ReadAllText(Path.Combine(wikiDirB12, "Architecture-and-Testing.md"));
            Assert(wikiArch.Contains("OpenDeck/", StringComparison.Ordinal) &&
                   wikiArch.Contains("Endpoints.{Navigation,Operations,Tactical,Immersion,Hardware,Mcp}", StringComparison.Ordinal),
                "wiki/Architecture-and-Testing.md must list OpenDeck/ and Endpoints.Hardware.");

            string gitignoreB12 = File.ReadAllText(Path.Combine(repoRootB12, ".gitignore"));
            Assert(gitignoreB12.Contains("hardware-bridge.json", StringComparison.Ordinal) &&
                   gitignoreB12.Contains("*.sdPlugin/", StringComparison.Ordinal) &&
                   gitignoreB12.Contains("/OpenDeck/", StringComparison.Ordinal) &&
                   !Regex.IsMatch(gitignoreB12, @"^OpenDeck/\r?$", RegexOptions.Multiline),
                ".gitignore must exclude hardware-bridge.json, *.sdPlugin/, and root-anchored /OpenDeck/ (never unanchored OpenDeck/).");

            foreach (string metaFile in new[] { "BannedSymbols.txt", "BannedSymbols.NoUi.txt", "coverage.settings.xml" })
            {
                string metaTxt = File.ReadAllText(Path.Combine(repoRootB12, metaFile));
                Assert(metaTxt.Contains("OpenDeckBridge", StringComparison.Ordinal),
                    $"{metaFile} header comment must include OpenDeckBridge.");
            }

            string docsI18nB12 = File.ReadAllText(Path.Combine(repoRootB12, "docs", "i18n.js"));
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
