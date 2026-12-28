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
    }
}
