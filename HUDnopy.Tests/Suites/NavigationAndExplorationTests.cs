// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Suites/NavigationAndExplorationTests.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Regression tests for Landing Pad locator, Surface Compass math, Engineering Wishlist,
//              EDSY/Coriolis exports, Expedition Analytics, 2D System Map, Exobiology, and Block D.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;
using HUDnopy.Services;
using HUDnopy.Services.Integrations;

namespace HUDnopy.Tests;

internal static partial class Program
{
    private static void TestLandingPadLocator()
    {
        for (int pad = 1; pad <= 45; pad++)
        {
            var info = LandingPadLocatorService.Resolve(pad, "Coriolis");
            Assert(info.PadNumber == pad, $"Pad {pad} number mismatch.");
            Assert(info.ClockHour is >= 1 and <= 12, $"Pad {pad} invalid clock hour {info.ClockHour}.");
            Assert(!string.IsNullOrWhiteSpace(info.FormatGuidance("en-GB")), $"Pad {pad} empty en-GB guidance.");
            Assert(!string.IsNullOrWhiteSpace(info.FormatGuidance("es-ES")), $"Pad {pad} empty es-ES guidance.");
        }
    }

    private static void TestSurfaceNavigation()
    {
        double zeroDist = SurfaceNavigationService.CalculateDistanceMeters(10.0, 20.0, 10.0, 20.0, 1_500_000.0);
        Assert(zeroDist < 0.01, $"Expected 0m distance for identical coordinates, got {zeroDist}");

        var northSol = SurfaceNavigationService.Compute(0.0, 0.0, 0.0, 1.0, 0.0, 1_500_000.0);
        Assert(northSol.BearingDegrees is <= 1.0 or >= 359.0, $"Expected ~0 deg bearing due North, got {northSol.BearingDegrees}");
        Assert(northSol.DistanceMeters > 20_000, $"Expected >20 km for 1 deg latitude, got {northSol.DistanceMeters}");

        var eastSol = SurfaceNavigationService.Compute(0.0, 0.0, 0.0, 0.0, 1.0, 1_500_000.0);
        Assert(Math.Abs(eastSol.BearingDegrees - 90.0) < 1.0, $"Expected ~90 deg bearing due East, got {eastSol.BearingDegrees}");
    }

    private static void TestEngineeringWishlist()
    {
        Assert(EngineeringWishlistService.Catalog.Count >= 10, "Expected at least 10 curated engineering blueprints.");
        foreach (var bp in EngineeringWishlistService.Catalog)
        {
            Assert(bp.ToString() == bp.DisplayName, $"Blueprint {bp.Id} ToString() should equal DisplayName.");
            Assert(bp.Ingredients.Count > 0, $"Blueprint {bp.Id} has no ingredients.");
        }

        var state = new ShipState
        {
            MaterialsInventory =
            [
                new MaterialItem { Name = "dataminedwake", DisplayName = "Excepciones de estela minadas", Count = 3, Category = "Encoded", Grade = 5 },
                new MaterialItem { Name = "chemicalmanipulators", DisplayName = "Manipuladores químicos", Count = 4, Category = "Manufactured", Grade = 4 }
            ]
        };
        var rows = EngineeringWishlistService.Evaluate(["fsd_range_g5"], state);
        Assert(rows.Count > 0, "Expected evaluated material rows for fsd_range_g5.");
        var dwe = rows.FirstOrDefault(r => r.MaterialName.Contains("Datamined Wake", StringComparison.OrdinalIgnoreCase));
        Assert(dwe is not null && dwe.Owned == 3, $"Expected Datamined Wake Exceptions owned count to be 3 even with localized ES DisplayName (got {dwe?.Owned}).");
        var chem = rows.FirstOrDefault(r => r.MaterialName.Contains("Chemical Manipulators", StringComparison.OrdinalIgnoreCase));
        Assert(chem is not null && chem.Owned == 4, $"Expected Chemical Manipulators owned count to be 4 from internal spaceless key (got {chem?.Owned}).");

        // Verify expired Fleet Carrier jump does not trigger HasJump banner, whereas future jump does
        var expiredCarrier = new CarrierState
        {
            Id = 3700000001,
            Name = "HMS Yesterday",
            Callsign = "K1A-001",
            Destination = "Colonia",
            DepartureTime = DateTimeOffset.UtcNow.AddDays(-3)
        };
        var expiredDisplay = CarrierTranslations.Present(expiredCarrier, "en-GB");
        Assert(!expiredDisplay.HasJump, "Expired Fleet Carrier jump from days ago must not display as an active jump.");

        var activeCarrier = new CarrierState
        {
            Id = 3700000001,
            Name = "HMS Tomorrow",
            Callsign = "K1A-001",
            Destination = "Colonia",
            DepartureTime = DateTimeOffset.UtcNow.AddMinutes(12)
        };
        var activeDisplay = CarrierTranslations.Present(activeCarrier, "en-GB");
        Assert(activeDisplay.HasJump, "Future Fleet Carrier jump must display as an active jump.");
    }

    private static void TestShipLoadoutExport()
    {
        string sampleLoadout = """{"event":"Loadout","Ship":"anaconda","ShipName":"HMS Test","Modules":[]}""";
        string? edsy = ShipLoadoutExportService.BuildEdsyUrl(sampleLoadout);
        string? coriolis = ShipLoadoutExportService.BuildCoriolisUrl(sampleLoadout);

        Assert(!string.IsNullOrWhiteSpace(edsy) && edsy.StartsWith("https://edsy.org/#/I=", StringComparison.Ordinal), "Invalid EDSY export URL.");
        Assert(!string.IsNullOrWhiteSpace(coriolis) && coriolis.StartsWith("https://coriolis.io/import?data=", StringComparison.Ordinal), "Invalid Coriolis export URL.");
        Assert(ShipLoadoutExportService.BuildEdsyUrl("{invalid") is null, "Invalid JSON should return null.");
    }

    private static void TestExpeditionAnalytics()
    {
        using var tempScope = new TempTestDir("exp");
        string tempDir = tempScope.Path;
        {
            string journalPath = Path.Combine(tempDir, "Journal.2026-11-21T120000.01.log");
            string[] lines =
            [
                """{"timestamp":"2026-11-21T12:00:00Z","event":"FSDJump","StarSystem":"Sol","JumpDist":12.5}""",
                """{"timestamp":"2026-11-21T12:05:00Z","event":"FSDJump","StarSystem":"Colonia","JumpDist":50.0}""",
                """{"timestamp":"2026-11-21T12:06:00Z","event":"Scan","BodyName":"Colonia 1","PlanetClass":"Earthlike body"}""",
                """{"timestamp":"2026-11-21T12:07:00Z","event":"ScanOrganic","ScanType":"Analyse","Species":"Stratum Tectonicas"}""",
                """{"timestamp":"2026-11-21T12:08:00Z","event":"MissionCompleted","Reward":500000}"""
            ];
            File.WriteAllLines(journalPath, lines);

            var snap = ExpeditionAnalyticsService.AnalyzeFolderAsync(tempDir, maxFiles: 10).GetAwaiter().GetResult();
            Assert(snap.JournalsScanned == 1, $"Expected 1 journal scanned, got {snap.JournalsScanned}");
            Assert(snap.TotalJumps == 2, $"Expected 2 jumps, got {snap.TotalJumps}");
            Assert(Math.Abs(snap.TotalDistanceLy - 62.5) < 0.01, $"Expected 62.5 LY, got {snap.TotalDistanceLy}");
            Assert(snap.EarthLikeWorlds == 1, $"Expected 1 ELW, got {snap.EarthLikeWorlds}");
            Assert(snap.OrganicsAnalysed == 1, $"Expected 1 organic, got {snap.OrganicsAnalysed}");
            Assert(snap.MissionsCompleted == 1 && snap.TotalBountiesAndSalesCredits == 500_000, "Unexpected mission/earnings totals.");

            string logbook = ExpeditionAnalyticsService.QueryLogbookAsync(tempDir, "system:Colonia").GetAwaiter().GetResult();
            Assert(logbook.Contains("Colonia", StringComparison.OrdinalIgnoreCase) && logbook.Contains("1 visita", StringComparison.OrdinalIgnoreCase),
                $"Unexpected logbook query output: {logbook}");
        }
    }

    private static void TestVisualImmersionV050()
    {
        // 1. Block A (#19): GraphicsConfigurationOverride.xml & EDHM JSON theme parsing
        const string identityXml = """
            <GraphicsConfig>
              <GUIColour>
                <Default>
                  <LocalisationName>Standard</LocalisationName>
                  <MatrixRed>1, 0, 0</MatrixRed>
                  <MatrixGreen>0, 1, 0</MatrixGreen>
                  <MatrixBlue>0, 0, 1</MatrixBlue>
                </Default>
              </GUIColour>
            </GraphicsConfig>
            """;
        Assert(GameHudThemeImportService.TryParseGraphicsOverrideXml(identityXml, out string p1, out string s1),
            "Failed to parse identity GraphicsConfigurationOverride.xml.");
        Assert(string.Equals(p1, "#FF7100", StringComparison.OrdinalIgnoreCase), $"Expected #FF7100, got {p1}");
        Assert(string.Equals(s1, "#FFB300", StringComparison.OrdinalIgnoreCase), $"Expected #FFB300, got {s1}");

        const string cyanXml = """
            <GraphicsConfig>
              <GUIColour>
                <Default>
                  <MatrixRed>0, 0.5, 1</MatrixRed>
                  <MatrixGreen>0, 1, 0.5</MatrixGreen>
                  <MatrixBlue>1, 0, 0</MatrixBlue>
                </Default>
              </GUIColour>
            </GraphicsConfig>
            """;
        Assert(GameHudThemeImportService.TryParseGraphicsOverrideXml(cyanXml, out string p2, out string s2),
            "Failed to parse cyan GraphicsConfigurationOverride.xml.");
        Assert(!string.Equals(p2, "#FF7100", StringComparison.OrdinalIgnoreCase) && p2.StartsWith('#') && p2.Length == 7,
            $"Unexpected shifted primary HEX: {p2}");
        Assert(s2.StartsWith('#') && s2.Length == 7, $"Unexpected shifted secondary HEX: {s2}");

        const string edhmJson = """{"theme_name":"TestEDHM","ui_accent":"#00E5FF","secondary_color":"#FF4081"}""";
        Assert(GameHudThemeImportService.TryParseEdhmThemeJson(edhmJson, out string ep, out string es),
            "Failed to parse EDHM JSON theme.");
        Assert(ep == "#00E5FF" && es == "#FF4081", $"Unexpected EDHM result: {ep}/{es}");

        // 2. Block B (#7): Heading-up Exobiology 2D projection
        var samples = new List<(double Lat, double Lon)> { (0.001, 0.0) }; // Due North of player at (0,0)
        var projectedNorth = ExobiologyTrackerState.ProjectSamplePoints(samples, 0.0, 0.0, 0.0, 1_000_000.0);
        Assert(projectedNorth.Count == 1, "Expected 1 projected sample point.");
        Assert(projectedNorth[0].RelativeY > 10 && Math.Abs(projectedNorth[0].RelativeX) < 1.0,
            $"Heading 0° North sample should be ahead: Y={projectedNorth[0].RelativeY}, X={projectedNorth[0].RelativeX}");

        var projectedEast = ExobiologyTrackerState.ProjectSamplePoints(samples, 0.0, 0.0, 90.0, 1_000_000.0);
        Assert(projectedEast[0].RelativeX < -10 && Math.Abs(projectedEast[0].RelativeY) < 1.0,
            $"Heading 90° East should place North sample to the left: Y={projectedEast[0].RelativeY}, X={projectedEast[0].RelativeX}");

        // 3. Block C (#1): 2D System Map orbital tree (Exphiay-like binary pairs, orbiting Y brown dwarf, moons & L-indented sub-moons)
        var bodies = new List<ExplorationBodyItem>
        {
            new() { BodyId = 0, BodyName = "Exphiay", SystemName = "Exphiay", StarType = "G", HierarchyDepth = 0, DataSource = "Local", Rings = new List<ExplorationRingItem> { new() { Name = "Exphiay A Belt" } } },
            new() { BodyId = 3, BodyName = "Exphiay 3", SystemName = "Exphiay", PlanetClass = "High metal content body", HierarchyDepth = 1, DirectParentType = "Star", DirectParentBodyId = 0, HostStarBodyId = 0, DataSource = "Local" },
            new() { BodyId = 4, BodyName = "Exphiay 4", SystemName = "Exphiay", PlanetClass = "High metal content body", HierarchyDepth = 2, DirectParentType = "Null", DirectParentBodyId = 100, BarycentreId = 100, HostStarBodyId = 0, DataSource = "Local" },
            new() { BodyId = 5, BodyName = "Exphiay 5", SystemName = "Exphiay", PlanetClass = "Earthlike body", HierarchyDepth = 2, DirectParentType = "Null", DirectParentBodyId = 100, BarycentreId = 100, HostStarBodyId = 0, BiologicalSignalCount = 4, DataSource = "Local" },
            new() { BodyId = 7, BodyName = "Exphiay 7", SystemName = "Exphiay", StarType = "Y", HierarchyDepth = 1, DirectParentType = "Star", DirectParentBodyId = 0, HostStarBodyId = 0, DataSource = "Local" },
            new() { BodyId = 8, BodyName = "Exphiay 7 e", SystemName = "Exphiay", PlanetClass = "Rocky body", HierarchyDepth = 2, DirectParentType = "Star", DirectParentBodyId = 7, HostStarBodyId = 7, SurfaceGravity = 19.62, Landable = true, DataSource = "Spansh" },
            new() { BodyId = 9, BodyName = "Exphiay 7 e a", SystemName = "Exphiay", PlanetClass = "Icy body", HierarchyDepth = 3, DirectParentType = "Planet", DirectParentBodyId = 8, ParentPlanetBodyId = 8, HostStarBodyId = 7, Landable = true, DataSource = "Local" },
            new() { BodyId = 10, BodyName = "Exphiay 8", SystemName = "Exphiay", PlanetClass = "High metal content body", HierarchyDepth = 1, DirectParentType = "Star", DirectParentBodyId = 0, HostStarBodyId = 0, DataSource = "Local" }
        };
        var layout = SystemMapLayoutBuilder.Build(bodies, "Exphiay");
        var nodes = layout.Nodes;
        Assert(nodes.Count == 9, $"Expected 9 map nodes (including Exphiay A Belt node), got {nodes.Count}");
        Assert(layout.Brackets.Count == 1, $"Expected 1 binary pair bracket (4-5), got {layout.Brackets.Count}");
        var starG = nodes.First(n => n.Body.BodyName == "Exphiay");
        var beltA = nodes.First(n => n.IsAsteroidBelt && n.Body.BodyName == "Exphiay A Belt");
        var p3 = nodes.First(n => n.Body.BodyName == "Exphiay 3");
        var p4 = nodes.First(n => n.Body.BodyName == "Exphiay 4");
        var p5 = nodes.First(n => n.Body.BodyName == "Exphiay 5");
        var starY = nodes.First(n => n.Body.BodyName == "Exphiay 7");
        var m7e = nodes.First(n => n.Body.BodyName == "Exphiay 7 e");
        var sm7ea = nodes.First(n => n.Body.BodyName == "Exphiay 7 e a");
        var p8 = nodes.First(n => n.Body.BodyName == "Exphiay 8");
        Assert(starG.IsRootStar && !starG.HasRings, "Root Star G must be root star and never render asteroid belts as rings.");
        Assert(Math.Abs(beltA.Y - starG.Y) < 0.1 && beltA.X > starG.X && p3.X > beltA.X,
            "Stellar asteroid belt Exphiay A Belt must render as a dedicated belt node between Star G and planet 3.");
        Assert(Math.Abs(p4.Y - starG.Y) < 0.1 && Math.Abs(p5.Y - starG.Y) < 0.1 && p4.X > p3.X && p5.X > p4.X,
            "Binary planets 4 and 5 must stay on main horizontal axis (NOT stacked vertically under 3).");
        Assert(starY.IsStar && !starY.IsRootStar && Math.Abs(starY.Y - starG.Y) < 0.1 && starY.X > p5.X,
            "Orbiting Y-class brown dwarf Exphiay 7 must stay on main horizontal axis.");
        Assert(Math.Abs(m7e.X - starY.X) < 0.1 && m7e.Y > starY.Y && m7e.IsHighGravity && m7e.IsSpanshOnly,
            "Moon 7 e must hang vertically below Exphiay 7.");
        Assert(sm7ea.X > m7e.X && Math.Abs(sm7ea.Y - m7e.Y) < 0.1 && sm7ea.IndentLevel == 2,
            "Sub-moon 7 e a must branch horizontally to the right of moon 7 e at the same Y (IndentLevel 2).");
        Assert(Math.Abs(p8.Y - starG.Y) < 0.1 && p8.X > sm7ea.X,
            "Independent planet 8 must sit on main horizontal axis to the right of Exphiay 7's sub-moon column.");

        // 3b. Carener multi-star barycentre tree bus, intermediate × AB barycentre for ringed gas giant,
        //     stellar asteroid belt on Star C, Null-barycentre sub-moon indentation, and station badges
        var carenerBodies = new List<ExplorationBodyItem>
        {
            new()
            {
                BodyId = 2, BodyName = "Carener A", SystemName = "Carener", StarType = "K",
                HierarchyDepth = 2, DirectParentType = "Null", DirectParentBodyId = 1, BarycentreId = 1,
                Parents = new List<ExplorationParentRef> { new("Null", 1), new("Null", 0) }, DataSource = "Local"
            },
            new()
            {
                BodyId = 3, BodyName = "Carener B", SystemName = "Carener", StarType = "M",
                HierarchyDepth = 2, DirectParentType = "Null", DirectParentBodyId = 1, BarycentreId = 1,
                Parents = new List<ExplorationParentRef> { new("Null", 1), new("Null", 0) }, DataSource = "Local"
            },
            new()
            {
                BodyId = 4, BodyName = "Carener C", SystemName = "Carener", StarType = "M",
                HierarchyDepth = 1, DirectParentType = "Null", DirectParentBodyId = 0, BarycentreId = 0,
                Parents = new List<ExplorationParentRef> { new("Null", 0) },
                Rings = new List<ExplorationRingItem> { new() { Name = "Carener C A Belt", RingClass = "eRingClass_Rocky" } },
                DataSource = "Local"
            },
            new()
            {
                BodyId = 5, BodyName = "Carener AB 1", SystemName = "Carener", PlanetClass = "Sudarsky class I gas giant",
                HierarchyDepth = 2, DirectParentType = "Null", DirectParentBodyId = 1, BarycentreId = 1,
                Parents = new List<ExplorationParentRef> { new("Null", 1), new("Null", 0) },
                Rings = new List<ExplorationRingItem> { new() { Name = "Carener AB 1 A Ring", RingClass = "eRingClass_Icy" } },
                Stations = new List<string> { "Butcher Terminal (Orbis Starport)" },
                DataSource = "Local"
            },
            new()
            {
                BodyId = 7, BodyName = "Carener AB 1 a", SystemName = "Carener", PlanetClass = "Rocky body",
                HierarchyDepth = 4, DirectParentType = "Null", DirectParentBodyId = 6, BarycentreId = 6, ParentPlanetBodyId = 5,
                Parents = new List<ExplorationParentRef> { new("Null", 6), new("Planet", 5), new("Null", 1), new("Null", 0) },
                Stations = new List<string> { "ertzutz Extraction Hub" },
                DataSource = "Local"
            },
            new()
            {
                BodyId = 8, BodyName = "Carener AB 1 a a", SystemName = "Carener", PlanetClass = "Rocky body",
                HierarchyDepth = 4, DirectParentType = "Null", DirectParentBodyId = 6, BarycentreId = 6, ParentPlanetBodyId = 5,
                Parents = new List<ExplorationParentRef> { new("Null", 6), new("Planet", 5), new("Null", 1), new("Null", 0) },
                DataSource = "Local"
            },
            new()
            {
                BodyId = 10, BodyName = "Carener C 1", SystemName = "Carener", PlanetClass = "High metal content body",
                HierarchyDepth = 2, DirectParentType = "Star", DirectParentBodyId = 4, HostStarBodyId = 4,
                Parents = new List<ExplorationParentRef> { new("Star", 4), new("Null", 0) },
                DataSource = "Local"
            }
        };
        var carenerLayout = SystemMapLayoutBuilder.Build(carenerBodies, "Carener");
        var cStarA = carenerLayout.Nodes.First(n => n.Body.BodyName == "Carener A");
        var cBaryAB = carenerLayout.Nodes.First(n => n.IsBarycentre && n.ShortLabel == "AB");
        var cStarB = carenerLayout.Nodes.First(n => n.Body.BodyName == "Carener B");
        var cStarC = carenerLayout.Nodes.First(n => n.Body.BodyName == "Carener C");
        var cGasGiant = carenerLayout.Nodes.First(n => n.Body.BodyName == "Carener AB 1");
        var cMoon1a = carenerLayout.Nodes.First(n => n.Body.BodyName == "Carener AB 1 a");
        var cSubMoon1aa = carenerLayout.Nodes.First(n => n.Body.BodyName == "Carener AB 1 a a");
        var cBeltC = carenerLayout.Nodes.First(n => n.IsAsteroidBelt && n.Body.BodyName == "Carener C A Belt");
        var cPlanetC1 = carenerLayout.Nodes.First(n => n.Body.BodyName == "Carener C 1");

        Assert(cStarA.Y < cStarB.Y && cStarB.Y < cBaryAB.Y && cBaryAB.Y < cStarC.Y,
            $"Expected Star A and Star B grouped together at top-left with AB barycentre × immediately below Star B (A.Y={cStarA.Y}, B.Y={cStarB.Y}, AB.Y={cBaryAB.Y}, C.Y={cStarC.Y}).");
        Assert(Math.Abs(cGasGiant.Y - cBaryAB.Y) < 0.1 && cGasGiant.HasRings && cGasGiant.StationCount == 1,
            "Ringed gas giant Carener AB 1 must hang horizontally from AB barycentre × (NOT from Star A) and show its station badge.");
        Assert(carenerLayout.SafeSpineLines.Count >= 6,
            $"Expected left-hand orthogonal barycentre tree bus lines for Carener (got {carenerLayout.SafeSpineLines.Count}).");
        Assert(Math.Abs(cMoon1a.X - cGasGiant.X) < 0.1 && cMoon1a.Y > cGasGiant.Y && cMoon1a.IndentLevel == 1 && cMoon1a.StationCount == 1,
            "Moon Carener AB 1 a must hang vertically below gas giant Carener AB 1 at IndentLevel 1.");
        Assert(cSubMoon1aa.X > cMoon1a.X && Math.Abs(cSubMoon1aa.Y - cMoon1a.Y) < 0.1 && cSubMoon1aa.IndentLevel == 2,
            "Sub-moon Carener AB 1 a a (even with Null barycentre in Parents) must branch horizontally to the right of Carener AB 1 a at the same Y (IndentLevel 2).");
        Assert(Math.Abs(cBeltC.Y - cStarC.Y) < 0.1 && cBeltC.X > cStarC.X && cPlanetC1.X > cBeltC.X,
            "Asteroid belt Carener C A Belt must render between Star C and planet Carener C 1.");

        // 3c. 69 Upsilon Tauri (real Stellar Forge hierarchy)
        var upsTauriBodies = new List<ExplorationBodyItem>
        {
            new() { BodyId = 2, BodyName = "69 Upsilon Tauri A", SystemName = "69 Upsilon Tauri", StarType = "A", DirectParentType = "Null", DirectParentBodyId = 1, BarycentreId = 1, Parents = new List<ExplorationParentRef> { new("Null", 1), new("Null", 0) }, Stations = new List<string> { "Orbital Outpost A" }, DataSource = "Local" },
            new() { BodyId = 3, BodyName = "69 Upsilon Tauri B", SystemName = "69 Upsilon Tauri", StarType = "G", DirectParentType = "Null", DirectParentBodyId = 1, BarycentreId = 1, Parents = new List<ExplorationParentRef> { new("Null", 1), new("Null", 0) }, DataSource = "Local" },
            new() { BodyId = 4, BodyName = "69 Upsilon Tauri C", SystemName = "69 Upsilon Tauri", StarType = "G", DirectParentType = "Null", DirectParentBodyId = 0, BarycentreId = 0, Parents = new List<ExplorationParentRef> { new("Null", 0) }, Stations = new List<string> { "Outpost C" }, DataSource = "Local" },
            new() { BodyId = 5, BodyName = "69 Upsilon Tauri C 1", SystemName = "69 Upsilon Tauri", PlanetClass = "Metal-rich body", DirectParentType = "Star", DirectParentBodyId = 4, HostStarBodyId = 4, Parents = new List<ExplorationParentRef> { new("Star", 4), new("Null", 0) }, DataSource = "Local" },
            new() { BodyId = 7, BodyName = "69 Upsilon Tauri ABC 1", SystemName = "69 Upsilon Tauri", StarType = "Y", DirectParentType = "Null", DirectParentBodyId = 6, BarycentreId = 6, Parents = new List<ExplorationParentRef> { new("Null", 6), new("Null", 0) }, DataSource = "Local" },
            new() { BodyId = 11, BodyName = "69 Upsilon Tauri ABC 2", SystemName = "69 Upsilon Tauri", PlanetClass = "Sudarsky class III gas giant", DirectParentType = "Null", DirectParentBodyId = 6, BarycentreId = 6, Parents = new List<ExplorationParentRef> { new("Null", 6), new("Null", 0) }, DataSource = "Local" },
            new() { BodyId = 17, BodyName = "69 Upsilon Tauri ABC 3", SystemName = "69 Upsilon Tauri", StarType = "T", DirectParentType = "Null", DirectParentBodyId = 16, BarycentreId = 16, Parents = new List<ExplorationParentRef> { new("Null", 16), new("Null", 0) }, DataSource = "Local" },
            new() { BodyId = 24, BodyName = "69 Upsilon Tauri ABC 4", SystemName = "69 Upsilon Tauri", StarType = "Y", DirectParentType = "Null", DirectParentBodyId = 16, BarycentreId = 16, Parents = new List<ExplorationParentRef> { new("Null", 16), new("Null", 0) }, DataSource = "Local" },
            new() { BodyId = 31, BodyName = "69 Upsilon Tauri ABC 5", SystemName = "69 Upsilon Tauri", StarType = "Y", DirectParentType = "Null", DirectParentBodyId = 0, BarycentreId = 0, Parents = new List<ExplorationParentRef> { new("Null", 0) }, DataSource = "Local" },
            new() { BodyId = 35, BodyName = "69 Upsilon Tauri ABC 5 a", SystemName = "69 Upsilon Tauri", PlanetClass = "Rocky body", DirectParentType = "Null", DirectParentBodyId = 34, BarycentreId = 34, HostStarBodyId = 31, Parents = new List<ExplorationParentRef> { new("Null", 34), new("Star", 31), new("Null", 0) }, DataSource = "Local" },
            new() { BodyId = 36, BodyName = "69 Upsilon Tauri ABC 5 b", SystemName = "69 Upsilon Tauri", PlanetClass = "Rocky body", DirectParentType = "Null", DirectParentBodyId = 34, BarycentreId = 34, HostStarBodyId = 31, Parents = new List<ExplorationParentRef> { new("Null", 34), new("Star", 31), new("Null", 0) }, DataSource = "Local" },
            new() { BodyId = 44, BodyName = "69 Upsilon Tauri ABC 5 i", SystemName = "69 Upsilon Tauri", PlanetClass = "Water world", DirectParentType = "Star", DirectParentBodyId = 31, HostStarBodyId = 31, Parents = new List<ExplorationParentRef> { new("Star", 31), new("Null", 0) }, DataSource = "Local" },
            new() { BodyId = 45, BodyName = "69 Upsilon Tauri ABC 5 i a", SystemName = "69 Upsilon Tauri", PlanetClass = "Rocky body", DirectParentType = "Planet", DirectParentBodyId = 44, ParentPlanetBodyId = 44, HostStarBodyId = 31, Parents = new List<ExplorationParentRef> { new("Planet", 44), new("Star", 31), new("Null", 0) }, DataSource = "Local" },
            new() { BodyId = 53, BodyName = "69 Upsilon Tauri ABC 6", SystemName = "69 Upsilon Tauri", PlanetClass = "High metal content world", DirectParentType = "Null", DirectParentBodyId = 0, BarycentreId = 0, Parents = new List<ExplorationParentRef> { new("Null", 0) }, DataSource = "Local" }
        };
        var upsLayout = SystemMapLayoutBuilder.Build(upsTauriBodies, "69 Upsilon Tauri");
        var uStarA = upsLayout.Nodes.First(n => n.Body.BodyName == "69 Upsilon Tauri A");
        var uStarB = upsLayout.Nodes.First(n => n.Body.BodyName == "69 Upsilon Tauri B");
        var uBaryABC = upsLayout.Nodes.First(n => n.IsBarycentre && n.ShortLabel == "ABC");
        var uStarC = upsLayout.Nodes.First(n => n.Body.BodyName == "69 Upsilon Tauri C");
        var uMoon5a = upsLayout.Nodes.First(n => n.Body.BodyName == "69 Upsilon Tauri ABC 5 a");
        var uMoon5b = upsLayout.Nodes.First(n => n.Body.BodyName == "69 Upsilon Tauri ABC 5 b");
        var uMoon5i = upsLayout.Nodes.First(n => n.Body.BodyName == "69 Upsilon Tauri ABC 5 i");
        var uSubMoon5ia = upsLayout.Nodes.First(n => n.Body.BodyName == "69 Upsilon Tauri ABC 5 i a");

        Assert(uStarA.Y < uStarB.Y && uStarB.Y < uBaryABC.Y && uBaryABC.Y < uStarC.Y,
            $"Expected ABC × barycentre row between Star B and Star C in 69 Upsilon Tauri (A.Y={uStarA.Y}, B.Y={uStarB.Y}, ABC.Y={uBaryABC.Y}, C.Y={uStarC.Y}).");
        Assert(upsLayout.Brackets.Count == 2,
            $"Expected exactly 2 top binary brackets in 69 Upsilon Tauri (ABC 1-2 and ABC 3-4; NOT ABC 5-6), got {upsLayout.Brackets.Count}");
        Assert(upsLayout.SafeMoonBrackets.Count == 1 && Math.Abs(uMoon5a.X - uMoon5b.X) < 0.1,
            "Binary moons ABC 5 a & ABC 5 b must stay aligned on the main vertical moon axis with 1 left-side binary moon bracket.");
        Assert(uSubMoon5ia.X > uMoon5i.X && Math.Abs(uSubMoon5ia.Y - uMoon5i.Y) < 0.1 && uSubMoon5ia.IndentLevel == 2,
            "Sub-moon ABC 5 i a must branch horizontally to the right of water-world moon ABC 5 i at the same Y (IndentLevel 2).");
        Assert(uStarA.StationCount == 1 && uStarC.StationCount == 1,
            "Expected station counts on root stars A and C in 69 Upsilon Tauri.");

        // 3d. Block 5: Binary moon bracket requires BOTH moons to have DirectParentType == "Null"
        var mixedMoonBodies = new List<ExplorationBodyItem>
        {
            new() { BodyId = 0, BodyName = "BracketTest", SystemName = "BracketTest", StarType = "G", DataSource = "Local" },
            new() { BodyId = 1, BodyName = "BracketTest 1", SystemName = "BracketTest", PlanetClass = "High metal content body", DirectParentType = "Star", DirectParentBodyId = 0, HostStarBodyId = 0, DataSource = "Local" },
            new() { BodyId = 2, BodyName = "BracketTest 1 a", SystemName = "BracketTest", PlanetClass = "Rocky body", DirectParentType = "Planet", DirectParentBodyId = 1, ParentPlanetBodyId = 1, BarycentreId = 77, HostStarBodyId = 0, DataSource = "Local" },
            new() { BodyId = 3, BodyName = "BracketTest 1 b", SystemName = "BracketTest", PlanetClass = "Rocky body", DirectParentType = "Null", DirectParentBodyId = 77, ParentPlanetBodyId = 1, BarycentreId = 77, HostStarBodyId = 0, DataSource = "Local" },
            new() { BodyId = 4, BodyName = "BracketTest 1 c", SystemName = "BracketTest", PlanetClass = "Rocky body", DirectParentType = "Null", DirectParentBodyId = 77, ParentPlanetBodyId = 1, BarycentreId = 77, HostStarBodyId = 0, DataSource = "Local" }
        };
        var mixedMoonLayout = SystemMapLayoutBuilder.Build(mixedMoonBodies, "BracketTest");
        var mmB = mixedMoonLayout.Nodes.First(n => n.Body.BodyName == "BracketTest 1 b");
        var mmC = mixedMoonLayout.Nodes.First(n => n.Body.BodyName == "BracketTest 1 c");
        Assert(mixedMoonLayout.SafeMoonBrackets.Count == 1 &&
               Math.Abs(mixedMoonLayout.SafeMoonBrackets[0].Y1 - mmB.Y) < 0.1 &&
               Math.Abs(mixedMoonLayout.SafeMoonBrackets[0].Y2 - mmC.Y) < 0.1,
            $"Binary moon bracket must only link moons with DirectParentType=Null (count={mixedMoonLayout.SafeMoonBrackets.Count}).");

        Assert(!SpanshSystemDataService.IsSystemMapDisplayableStationType("Settlement") &&
               !SpanshSystemDataService.IsSystemMapDisplayableStationType("Planetary Outpost") &&
               !SpanshSystemDataService.IsSystemMapDisplayableStationType("") &&
               SpanshSystemDataService.IsSystemMapDisplayableStationType("Orbis Starport"),
            "Minor Odyssey surface settlements and surface planetary outposts/depots must be filtered out from 2D System Map orbital station icons.");

        // 4. Block D (#6): Update semver comparison & opt-in default
        Assert(UpdateCheckService.IsNewerVersion("0.4.0", "v0.5.0"), "Expected v0.5.0 > 0.4.0");
        Assert(!UpdateCheckService.IsNewerVersion("0.5.0", "v0.5.0"), "Expected v0.5.0 == 0.5.0");
        Assert(!UpdateCheckService.IsNewerVersion("0.5.0", "v0.4.9"), "Expected v0.4.9 < 0.5.0");
        Assert(!new AppConfig().EnableAutoUpdateCheck, "EnableAutoUpdateCheck MUST default to false (strict opt-in).");
    }

    private static async Task TestBlockDExplorationMapNavAndCalculatorsAsync()
    {
        // 1. SystemMapLayoutBuilder: StripSystemPrefix exact/word-boundary, Sirius B companion root star,
        //    parent cycle resilience, and deterministic BodyId sibling ordering.
        var mapBodies = new List<ExplorationBodyItem>
        {
            new() { BodyId = 0, BodyName = "Sirius", SystemName = "Sirius", StarType = "A", StellarMass = 2.1 },
            new() { BodyId = 1, BodyName = "Sirius B", SystemName = "Sirius", StarType = "DA", HostStarBodyId = 0, StellarMass = 1.0 }
        };
        var siriusMap = SystemMapLayoutBuilder.Build(mapBodies, "Sirius");
        var siriusB = siriusMap.Nodes.FirstOrDefault(n => n.Body.BodyName == "Sirius B");
        Assert(siriusB is not null && siriusB.IsRootStar && siriusB.StarBandIndex > 0,
            "Pure companion letter star (Sirius B) must be promoted to its own root star band.");

        var prefixBodies = new List<ExplorationBodyItem>
        {
            new() { BodyId = 0, BodyName = "HIP 36601", SystemName = "HIP 36601", StarType = "K" },
            new() { BodyId = 1, BodyName = "HIP 366010", SystemName = "HIP 36601", PlanetClass = "Rocky body", DirectParentBodyId = 0, HostStarBodyId = 0 }
        };
        var prefixMap = SystemMapLayoutBuilder.Build(prefixBodies, "HIP 36601");
        Assert(prefixMap.Nodes.Any(n => n.ShortLabel == "HIP 366010"),
            $"StripSystemPrefix must not mangle HIP 366010 into '{string.Join(", ", prefixMap.Nodes.Select(n => n.ShortLabel))}'.");

        var cycleBodies = new List<ExplorationBodyItem>
        {
            new() { BodyId = 0, BodyName = "CycleSys", SystemName = "CycleSys", StarType = "K" },
            new() { BodyId = 1, BodyName = "CycleSys 1", SystemName = "CycleSys", PlanetClass = "Rocky body", DirectParentBodyId = 0, HostStarBodyId = 0, SemiMajorAxisMeters = 9_000_000 },
            new() { BodyId = 2, BodyName = "CycleSys 2", SystemName = "CycleSys", PlanetClass = "Icy body", DirectParentBodyId = 0, HostStarBodyId = 0, SemiMajorAxisMeters = 1_000_000 },
            new() { BodyId = 10, BodyName = "CycleSys 10", SystemName = "CycleSys", PlanetClass = "Icy body", DirectParentBodyId = 11, HostStarBodyId = 0 },
            new() { BodyId = 11, BodyName = "CycleSys 11", SystemName = "CycleSys", PlanetClass = "Icy body", DirectParentBodyId = 10, HostStarBodyId = 0 }
        };
        var cycleMap = SystemMapLayoutBuilder.Build(cycleBodies, "CycleSys");
        Assert(cycleMap.Nodes.Count == 5,
            $"Parent-cycle bodies must not be dropped (expected 5 nodes, got {cycleMap.Nodes.Count}).");
        var cycleBody1 = cycleMap.Nodes.First(n => n.Body.BodyId == 1);
        var cycleBody2 = cycleMap.Nodes.First(n => n.Body.BodyId == 2);
        Assert(cycleBody1.X < cycleBody2.X,
            "Sibling ordering must sort deterministically by BodyId before SemiMajorAxisMeters.");

        // 2. ExplorationValueEstimator: 500 Cr floor before 2.6x First Discovery & mapping on WasMapped=true && WasDiscovered=false
        var lowBody = new ExplorationBodyItem
        {
            BodyName = "Test Icy 1",
            PlanetClass = "Icy body",
            MassEarth = 0.005,
            HasCompletedMapping = true,
            WasMapped = true,
            WasDiscovered = false,
            MappingWasEfficient = true
        };
        ExplorationValueEstimator.UpdateEstimate(lowBody);
        Assert(lowBody.EstimatedCredits >= 1300,
            $"Undiscovered mapped body must apply 500 Cr floor before 2.6x FD bonus (>=1300, got {lowBody.EstimatedCredits}).");

        // 3. ExobiologyPredictor & ExobiologyTrackerState: Stratum values, airless Horizons handling, spherical projection
        Assert(ExobiologyPredictor.EstimateSpeciesCredits("Stratum Paleas", false) == 1_362_000,
            "Stratum Paleas base payout must be 1,362,000 Cr.");
        Assert(ExobiologyPredictor.EstimateSpeciesCredits("Stratum Tectonicas", false) == 19_010_800,
            "Stratum Tectonicas base payout must be 19,010,800 Cr.");
        Assert(ExobiologyPredictor.GetRequiredDistanceMeters("$Codex_Ent_Sphere_Name;") == 100,
            "Horizons Brain Tree (_Sphere_) token must use 100 m CCR.");

        var airlessRockyIce = new ExplorationBodyItem
        {
            BodyName = "Airless Rocky Ice",
            PlanetClass = "Rocky ice body",
            Landable = true,
            AtmosphereType = "None",
            SurfacePressure = 0,
            SurfaceTemperatureKelvin = 160,
            SurfaceGravity = 2.0,
            BiologicalSignalCount = 1
        };
        ExobiologyPredictor.UpdateBodyInsights(airlessRockyIce);
        Assert(!airlessRockyIce.PredictedExobiology.Contains("Fonticulua", StringComparison.OrdinalIgnoreCase) &&
               !airlessRockyIce.PredictedExobiology.Contains("Bacterium", StringComparison.OrdinalIgnoreCase),
            $"Airless body must not predict Odyssey atmospheric genera, got '{airlessRockyIce.PredictedExobiology}'.");

        var oxygenIcy = new ExplorationBodyItem
        {
            BodyName = "Oxygen Bio 1",
            PlanetClass = "Rocky ice body",
            Landable = true,
            AtmosphereType = "Oxygen",
            SurfacePressure = 1000,
            SurfaceTemperatureKelvin = 175,
            SurfaceGravity = 1.5,
            BiologicalSignalCount = 2
        };
        ExobiologyPredictor.UpdateBodyInsights(oxygenIcy);
        Assert(oxygenIcy.PredictedExobiology.Contains("Fonticulua Fluctus", StringComparison.OrdinalIgnoreCase) &&
               !oxygenIcy.PredictedExobiology.Contains("Tussock", StringComparison.OrdinalIgnoreCase),
            $"Oxygen rocky ice body at 175K/0.15G must predict Fonticulua Fluctus without rocky Tussock, got '{oxygenIcy.PredictedExobiology}'.");

        var projected = ExobiologyTrackerState.ProjectSamplePoints(new[] { (60.0, 0.01) }, 60.0, 0.0, 0.0, 1_000_000.0);
        double expectedSphericalDist = SurfaceNavigationService.CalculateDistanceMeters(60.0, 0.0, 60.0, 0.01, 1_000_000.0);
        double projectedHypot = Math.Sqrt(projected[0].RelativeX * projected[0].RelativeX + projected[0].RelativeY * projected[0].RelativeY);
        Assert(projected.Count == 1 &&
               Math.Abs(projected[0].DistanceMeters - Math.Round(expectedSphericalDist, 0)) < 0.01 &&
               Math.Abs(projectedHypot - expectedSphericalDist) < 0.25,
            $"Exobiology sample projection must match spherical distance ({expectedSphericalDist:0.0} m vs dist={projected[0].DistanceMeters:0.0} m, hypot={projectedHypot:0.0} m).");

        // 4. ExpeditionAnalyticsService: non-numeric JSON guards + exact system grouping in QueryLogbookAsync
        using var blockDScope = new TempTestDir("blockd");
        string tempDir = blockDScope.Path;
        {
            string journalPath = Path.Combine(tempDir, "Journal.2026-12-01T120000.01.log");
            await File.WriteAllLinesAsync(journalPath, new[]
            {
                "{\"timestamp\":\"2026-12-01T12:00:00Z\",\"event\":\"FSDJump\",\"StarSystem\":\"HIP 36601\",\"JumpDist\":\"NaN\"}",
                "{\"timestamp\":\"2026-12-01T12:01:00Z\",\"event\":\"Scan\",\"BodyName\":\"HIP 36601 1\",\"PlanetClass\":\"Earthlike body\"}",
                "{\"timestamp\":\"2026-12-01T12:05:00Z\",\"event\":\"FSDJump\",\"StarSystem\":\"HIP 366010\",\"JumpDist\":22.5}",
                "{\"timestamp\":\"2026-12-01T12:06:00Z\",\"event\":\"Scan\",\"BodyName\":\"HIP 366010 1\",\"PlanetClass\":\"Earthlike body\"}"
            });

            var stats = await ExpeditionAnalyticsService.AnalyzeFolderAsync(tempDir);
            Assert(stats.TotalJumps == 2 && Math.Abs(stats.TotalDistanceLy - 22.5) < 0.01,
                $"Analytics must ignore non-numeric JumpDist cleanly (jumps={stats.TotalJumps}, dist={stats.TotalDistanceLy}).");

            string logbookExact = await ExpeditionAnalyticsService.QueryLogbookAsync(tempDir, "HIP 36601");
            Assert(logbookExact.Contains("Sistema 'HIP 36601': 1 visita(s)", StringComparison.OrdinalIgnoreCase) &&
                   logbookExact.Contains("detectados ahí: 1", StringComparison.OrdinalIgnoreCase) &&
                   !logbookExact.Contains("HIP 366010", StringComparison.OrdinalIgnoreCase),
                $"Exact logbook query must isolate HIP 36601 without merging HIP 366010, got '{logbookExact}'.");

            string logbookPartial = await ExpeditionAnalyticsService.QueryLogbookAsync(tempDir, "HIP 366");
            Assert(logbookPartial.Contains("HIP 36601: 1 visita(s)", StringComparison.OrdinalIgnoreCase) &&
                   logbookPartial.Contains("HIP 366010: 1 visita(s)", StringComparison.OrdinalIgnoreCase),
                $"Partial logbook query must list HIP 36601 and HIP 366010 as separate buckets, got '{logbookPartial}'.");
        }

        // 5. MaterialMetadataCatalog: tg_shutdowndata category correction
        Assert(MaterialMetadataCatalog.TryGetGrade("encoded", "tg_shutdowndata", out int sdGrade) && sdGrade == 3 &&
               !MaterialMetadataCatalog.TryGetGrade("manufactured", "tg_shutdowndata", out _),
            "tg_shutdowndata must be cataloged as Encoded G3, not Manufactured.");

        // 6. LandingPadLocatorService: canonical 4,4,2,5 sector layout + explicit rotational starport check
        var pad10 = LandingPadLocatorService.Resolve(10, "Coriolis Starport");
        var pad11 = LandingPadLocatorService.Resolve(11, "Orbis Starport");
        var pad25 = LandingPadLocatorService.Resolve(25, "Ocellus Starport");
        var pad40 = LandingPadLocatorService.Resolve(40, "Coriolis Starport");
        Assert(pad10.ClockHour == 8 && pad10.PadSize == "L" &&
               pad11.ClockHour == 9 && pad11.PadSize == "M" &&
               pad25.ClockHour == 12 && pad25.PadSize == "L" &&
               pad40.ClockHour == 4 && pad40.PadSize == "L" &&
               !LandingPadLocatorService.Resolve(10, null).IsStandardStarport,
            "LandingPadLocatorService must match the 4,4,2,5 rotational layout and reject empty stationType.");

        // 7. SurfaceNavigationService: negative heading wrap & NaN/Infinity guards
        var navSol = SurfaceNavigationService.Compute(0, 0, -45.0, 0, 1, 1_000_000.0);
        Assert(navSol.CompassTape.Contains("HDG 315°", StringComparison.Ordinal),
            $"Negative heading -45 must wrap to 315°, got '{navSol.CompassTape}'.");
        Assert(SurfaceNavigationService.FormatDistance(double.NaN) == "0 m" &&
               double.IsFinite(SurfaceNavigationService.Compute(double.NaN, 0, double.NaN, 1, 1, 1000).DistanceMeters),
            "SurfaceNavigationService must sanitize non-finite coordinates and distances.");

        // 8. EngineeringWishlistService & ModuleDisplayCatalog
        var fsdBp = EngineeringWishlistService.Catalog.First(b => b.Id == "fsd_range_g5");
        Assert(!fsdBp.Ingredients.ContainsKey("Magnetic Emitter Coil"),
            "fsd_range_g5 must not include erroneous Magnetic Emitter Coil commodity.");

        var invState = new ShipState();
        invState.MaterialsInventory.Add(new MaterialItem { Name = "industrialfirmware", DisplayName = "Cracked Industrial Firmware", Category = "Encoded", Count = 10 });
        invState.MaterialsInventory.Add(new MaterialItem { Name = "fedcorecomposites", DisplayName = "Core Dynamics Composites", Category = "Manufactured", Count = 7 });
        var wishRows = EngineeringWishlistService.Evaluate(new[] { "thrusters_dirty_g5", "hull_heavy_g5" }, invState);
        Assert(wishRows.Any(r => r.MaterialName == "Cracked Industrial Firmware" && r.Owned == 10) &&
               wishRows.Any(r => r.MaterialName == "Core Dynamics Composites" && r.Owned == 7),
            "Internal material aliases must map industrialfirmware and fedcorecomposites cleanly.");

        Assert(ModuleDisplayCatalog.Format("hpt_guardian_gausscannon_fixed_medium", "en-GB").Contains("Gauss", StringComparison.OrdinalIgnoreCase) &&
               ModuleDisplayCatalog.Format("int_shieldgenerator_size5_class5_strong", "en-GB").Contains("Prismatic", StringComparison.OrdinalIgnoreCase) &&
               ModuleDisplayCatalog.Format("int_shieldgenerator_size5_class3_fast", "en-GB").Contains("Bi-Weave", StringComparison.OrdinalIgnoreCase),
            "ModuleDisplayCatalog must match Guardian Gauss/Shard cannons before Cannon and strip size/class tokens for Prismatic/Bi-Weave shields.");

        // 9. ShipLoadoutExportService: cosmetic/livery slot stripping
        const string sampleLoadoutJson =
            """{"Ship":"Mandalay","Modules":[{"Slot":"PowerPlant","Item":"int_powerplant_size5_class5"},{"Slot":"PaintJob","Item":"paint_01"},{"Slot":"Decal1","Item":"decal_01"},{"Slot":"ShipKitSpoiler","Item":"kit_01"},{"Slot":"Bobble01","Item":"bobble_01"},{"Slot":"ShipNameplate0","Item":"nameplate"},{"Slot":"WeaponColour","Item":"wc_01"},{"Slot":"EngineColour","Item":"ec_01"},{"Slot":"Voicepack","Item":"vp_01"},{"Slot":"VesselVoice","Item":"vv_01"},{"Slot":"StringLights","Item":"sl_01"},{"Slot":"CockpitBanner","Item":"cb_01"}]}""";
        string? edsyUrl = ShipLoadoutExportService.BuildEdsyUrl(sampleLoadoutJson);
        Assert(!string.IsNullOrWhiteSpace(edsyUrl) && edsyUrl.Contains("#/I=", StringComparison.Ordinal),
            "BuildEdsyUrl must return a valid compressed payload URL.");
        byte[] gzBytes = Convert.FromBase64String(Uri.UnescapeDataString(edsyUrl!.Split("#/I=")[1]));
        using var gzStream = new GZipStream(new MemoryStream(gzBytes), CompressionMode.Decompress);
        using var sr = new StreamReader(gzStream, Encoding.UTF8);
        string decodedLoadout = sr.ReadToEnd();
        Assert(decodedLoadout.Contains("PowerPlant", StringComparison.Ordinal) &&
               !decodedLoadout.Contains("PaintJob", StringComparison.Ordinal) &&
               !decodedLoadout.Contains("CockpitBanner", StringComparison.Ordinal) &&
               !decodedLoadout.Contains("StringLights", StringComparison.Ordinal),
            "ShipLoadoutExportService must strip cosmetic/livery slots while preserving functional modules.");

        // 10. GameHudThemeImportService: NaN vector guard, luminance lift, and <GUIColour>/<Default> scoping
        const string nanXml = "<GraphicsConfig><GUIColour><Default><MatrixRed>NaN, 0, 0</MatrixRed><MatrixGreen>0, 1, 0</MatrixGreen><MatrixBlue>0, 0, 1</MatrixBlue></Default></GUIColour></GraphicsConfig>";
        Assert(!GameHudThemeImportService.TryParseGraphicsOverrideXml(nanXml, out _, out _),
            "TryParseGraphicsOverrideXml must reject non-finite NaN vectors.");

        const string blackXml = "<GraphicsConfig><GUIColour><Default><MatrixRed>0, 0, 0</MatrixRed><MatrixGreen>0, 0, 0</MatrixGreen><MatrixBlue>0, 0, 0</MatrixBlue></Default></GUIColour></GraphicsConfig>";
        Assert(GameHudThemeImportService.TryParseGraphicsOverrideXml(blackXml, out string liftPrimary, out _) &&
               !string.Equals(liftPrimary, "#000000", StringComparison.OrdinalIgnoreCase),
            $"Zero/black matrix must be lifted for legibility, got '{liftPrimary}'.");

        const string scopedXml = "<GraphicsConfig><OtherSection><Default><MatrixRed>0, 1, 0</MatrixRed><MatrixGreen>0, 1, 0</MatrixGreen><MatrixBlue>0, 1, 0</MatrixBlue></Default></OtherSection><GUIColour><Default><MatrixRed>0, 0, 1</MatrixRed><MatrixGreen>0, 1, 0</MatrixGreen><MatrixBlue>1, 0, 0</MatrixBlue></Default></GUIColour></GraphicsConfig>";
        Assert(GameHudThemeImportService.TryParseGraphicsOverrideXml(scopedXml, out string scopedPrimary, out _) &&
               string.Equals(scopedPrimary, "#0071FF", StringComparison.OrdinalIgnoreCase),
            $"GUIColour/Default must take precedence over unrelated Default nodes, got '{scopedPrimary}'.");

        await TestBlock5NavigationAndCalculatorsHardeningAsync();
    }

    private static async Task TestBlock5NavigationAndCalculatorsHardeningAsync()
    {
        // 1. EngineeringWishlistService: corrected G5 recipes, Odyssey 18.08 counts & shieldsoakanalysis alias
        var ppArmoured = EngineeringWishlistService.Catalog.First(b => b.Id == "pp_armoured_g5");
        var pdCharge = EngineeringWishlistService.Catalog.First(b => b.Id == "pd_charge_g5");
        var shieldTherm = EngineeringWishlistService.Catalog.First(b => b.Id == "shield_thermal_g5");
        var odSuit = EngineeringWishlistService.Catalog.First(b => b.Id == "odyssey_suit_g5");
        Assert(ppArmoured.Ingredients.ContainsKey("Tungsten") &&
               ppArmoured.Ingredients.ContainsKey("Compound Shielding") &&
               pdCharge.Ingredients.ContainsKey("Chemical Manipulators") &&
               !pdCharge.Ingredients.ContainsKey("Selenium") &&
               shieldTherm.Ingredients.ContainsKey("Ruthenium") &&
               shieldTherm.Ingredients.ContainsKey("Untypical Shield Scans") &&
               odSuit.Ingredients["Suit Schematic"] == 5 &&
               odSuit.Ingredients["Graphene"] == 12,
            "EngineeringWishlistService must use accurate G5 ship recipes and post-18.08 Odyssey upgrade counts.");

        var wishState = new ShipState();
        wishState.MaterialsInventory.Add(new MaterialItem { Name = "shielddensityreports", DisplayName = "Untypical Shield Scans", Category = "Encoded", Count = 4 });
        var shieldRows = EngineeringWishlistService.Evaluate(new[] { "shield_thermal_g5" }, wishState);
        Assert(shieldRows.Any(r => r.MaterialName == "Untypical Shield Scans" && r.Owned == 4 && r.Missing == 1),
            "EngineeringWishlistService must map internal 'shielddensityreports' token to Untypical Shield Scans.");

        var wrongAliasState = new ShipState();
        wrongAliasState.MaterialsInventory.Add(new MaterialItem { Name = "shieldsoakanalysis", DisplayName = "Distorted Shield Cycle Recordings", Category = "Encoded", Count = 4 });
        var wrongAliasRows = EngineeringWishlistService.Evaluate(new[] { "shield_thermal_g5" }, wrongAliasState);
        Assert(wrongAliasRows.Any(r => r.MaterialName == "Untypical Shield Scans" && r.Owned == 0 && r.Missing == 5),
            "EngineeringWishlistService must NOT map 'shieldsoakanalysis' to Untypical Shield Scans.");

        // 2. ExobiologyPredictor: DSS genus refinement, AnalysedSpecies precedence, null temp, No volcanism, sort-before-take, airless scaling
        var dssStratumBody = new ExplorationBodyItem
        {
            BodyName = "HMC Tectonicas",
            PlanetClass = "High metal content body",
            AtmosphereType = "CarbonDioxide",
            SurfaceTemperatureKelvin = 200,
            Landable = true,
            WasFootfalled = false,
            BiologicalSignalCount = 1,
            Genuses = new List<string> { "Stratum" }
        };
        ExobiologyPredictor.UpdateBodyInsights(dssStratumBody);
        Assert(dssStratumBody.EstimatedExobiologyCredits == 95_054_000,
            $"DSS Stratum on >=165K CO2 HMC must refine to Stratum Tectonicas (95,054,000 Cr), got {dssStratumBody.EstimatedExobiologyCredits}.");

        dssStratumBody.AnalysedSpecies.Add("Stratum Tectonicas");
        ExobiologyPredictor.UpdateBodyInsights(dssStratumBody);
        Assert(dssStratumBody.EstimatedExobiologyCredits == 95_054_000,
            "AnalysedSpecies must replace unanalysed genus entries without double-counting.");

        Assert(ExobiologyPredictor.EstimateSpeciesCredits("Concha Biconcavis", false) == 19_010_800 &&
               ExobiologyPredictor.EstimateSpeciesCredits("Tussock Stigmasis", false) == 19_010_800,
            "High-value Odyssey species Concha Biconcavis and Tussock Stigmasis must evaluate to 19,010,800 Cr.");

        var nullTempArgon = new ExplorationBodyItem
        {
            BodyName = "Null Temp Argon",
            PlanetClass = "Icy body",
            AtmosphereType = "Argon",
            SurfaceTemperatureKelvin = null,
            Landable = true,
            BiologicalSignalCount = 1
        };
        ExobiologyPredictor.UpdateBodyInsights(nullTempArgon);
        Assert(!nullTempArgon.PredictedExobiology.Contains("Electricae", StringComparison.OrdinalIgnoreCase),
            "Null SurfaceTemperatureKelvin must not falsely predict Electricae (<=150K).");

        var noVolcBody = new ExplorationBodyItem
        {
            BodyName = "No Volc Rocky",
            PlanetClass = "Rocky body",
            AtmosphereType = "CarbonDioxide",
            Volcanism = "No volcanism",
            SurfaceTemperatureKelvin = 200,
            SurfaceGravity = 4.9, // 0.50G (>=0.27G so Recepta does not mask Aleoida vs Tussock ranking)
            Landable = true,
            WasFootfalled = false,
            BiologicalSignalCount = 1
        };
        ExobiologyPredictor.UpdateBodyInsights(noVolcBody);
        Assert(!noVolcBody.PredictedExobiology.Contains("Fumerola", StringComparison.OrdinalIgnoreCase) &&
               noVolcBody.PredictedExobiology.Contains("Aleoida", StringComparison.OrdinalIgnoreCase) &&
               noVolcBody.EstimatedExobiologyCredits == 3_385_200 * 5,
            $"No-volcanism Rocky CO2 body must skip Fumerola and rank Aleoida (3,385,200x5) above Tussock, got '{noVolcBody.PredictedExobiology}'.");

        var airlessMultiBio = new ExplorationBodyItem
        {
            BodyName = "Airless Multi",
            PlanetClass = "Rocky body",
            AtmosphereType = "None",
            Landable = true,
            WasFootfalled = false,
            BiologicalSignalCount = 3
        };
        ExobiologyPredictor.UpdateBodyInsights(airlessMultiBio);
        Assert(airlessMultiBio.EstimatedExobiologyCredits == 1_500_000L * 5 * 3,
            "Airless body with 3 bio signals must scale base Horizons estimate by BiologicalSignalCount.");

        // 3. ExplorationValueEstimator: 1.5x First Discovery on stars & Spansh class/terraform aliases
        var neutronStar = new ExplorationBodyItem { BodyName = "Jackson", StarType = "N", StellarMass = 1.4, WasDiscovered = false };
        ExplorationValueEstimator.UpdateEstimate(neutronStar);
        long expectedNeutron = (long)Math.Round((22628 + (1.4 * 22628 / 66.25)) * 1.5, MidpointRounding.AwayFromZero);
        Assert(neutronStar.EstimatedCredits == expectedNeutron,
            $"Undiscovered star must apply 1.5x (not 2.6x), expected {expectedNeutron}, got {neutronStar.EstimatedCredits}.");

        var spanshHmc = new ExplorationBodyItem
        {
            BodyName = "Spansh HMC",
            PlanetClass = "High metal content world",
            TerraformState = "Candidate for terraforming",
            MassEarth = 1.0,
            WasDiscovered = true
        };
        ExplorationValueEstimator.UpdateEstimate(spanshHmc);
        Assert(spanshHmc.EstimatedCredits > 150_000,
            $"Spansh 'High metal content world' + 'Candidate for terraforming' must evaluate as terraformable HMC, got {spanshHmc.EstimatedCredits}.");

        // 4. SystemMapLayoutBuilder: >80 bodies sort-before-take, "No atmosphere", "water based life", and "Gliese 412"
        var manyBodies = new List<ExplorationBodyItem>();
        for (int id = 89; id >= 0; id--)
        {
            manyBodies.Add(id == 0
                ? new ExplorationBodyItem { BodyId = 0, BodyName = "MegaSys", SystemName = "MegaSys", StarType = "G" }
                : new ExplorationBodyItem { BodyId = id, BodyName = $"MegaSys {id}", SystemName = "MegaSys", PlanetClass = "Icy body", DirectParentBodyId = 0, HostStarBodyId = 0 });
        }
        var megaMap = SystemMapLayoutBuilder.Build(manyBodies, "MegaSys");
        Assert(megaMap.Nodes.Any(n => n.Body.BodyId == 0 && n.IsRootStar),
            "SystemMapLayoutBuilder must sort bodies by BodyId BEFORE capping to 80 so BodyId 0 root star is never dropped.");

        Assert(SystemMapLayoutBuilder.ResolveAtmosphereHaloHex("No atmosphere", null) is null &&
               SystemMapLayoutBuilder.ResolveBodyFillHex(new ExplorationBodyItem { PlanetClass = "Gas giant with water based life" }, false, false) == "#4FA3C7",
            "SystemMapLayoutBuilder must treat 'No atmosphere' as airless and color 'water based life' gas giants.");

        var catalogStarMap = SystemMapLayoutBuilder.Build(new List<ExplorationBodyItem>
        {
            new() { BodyId = 1, BodyName = "Sol", SystemName = "Sol", StarType = "G", DirectParentType = "Null", DirectParentBodyId = 0, BarycentreId = 0 },
            new() { BodyId = 2, BodyName = "Gliese 412", SystemName = "Sol", StarType = "M", DirectParentType = "Null", DirectParentBodyId = 0, BarycentreId = 0 }
        }, "Sol");
        Assert(catalogStarMap.Nodes.Count(n => n.IsRootStar) == 2,
            "Catalog companion star 'Gliese 412' ending in digits must remain a root star.");

        // 5. ExpeditionAnalyticsService: unassignedElws in partial match & CultureInfo.InvariantCulture Markdown
        using var b5Scope = new TempTestDir("b5_nav");
        string tempDir = b5Scope.Path;
        CultureInfo prevCulture = CultureInfo.CurrentCulture;
        try
        {
            await File.WriteAllTextAsync(b5Scope.Combine("Journal.2026-12-05T100000.01.log"),
                """{"timestamp":"2026-12-05T10:00:00Z","event":"FSDJump","StarSystem":"PartialSys Alpha","JumpDist":12.5}""" + "\n" +
                """{"timestamp":"2026-12-05T10:01:00Z","event":"Scan","BodyName":"PartialSys Alpha 3","PlanetClass":"Earthlike body"}""" + "\n");
            string logbookAns = await ExpeditionAnalyticsService.QueryLogbookAsync(tempDir, "PartialSys");
            Assert(logbookAns.Contains("Planetas tipo Tierra detectados ahí: 1", StringComparison.Ordinal),
                $"Partial logbook match must include unassigned ELW bodies, got '{logbookAns}'.");

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("es-ES");
            var sampleSnap = new ExpeditionStatsSnapshot(10, 1234, 1234.5, 500, 1, 2, 3, 4, 5, 1000, null, null);
            string md = sampleSnap.ToMarkdownReport("Tester");
            Assert(md.Contains("1,234", StringComparison.Ordinal) && md.Contains("1,234.5 LY", StringComparison.Ordinal),
                $"ToMarkdownReport must use CultureInfo.InvariantCulture consistently, got:\n{md}");
        }
        finally
        {
            CultureInfo.CurrentCulture = prevCulture;
        }

        // 6. ShipLoadoutExportService & LandingPadLocatorService
        Assert(ShipLoadoutExportService.BuildEdsyUrl("[1,2,3]") is null &&
               ShipLoadoutExportService.BuildEdsyUrl("{}") is null,
            "ShipLoadoutExportService must reject non-object or non-loadout JSON.");
        string? shipIdUrl = ShipLoadoutExportService.BuildEdsyUrl("""{"Ship":"CobraMkIII","Modules":[{"Slot":"ShipID0","Item":"id"},{"Slot":"PowerPlant","Item":"pp"}]}""");
        Assert(!string.IsNullOrEmpty(shipIdUrl), "Valid Ship+Modules JSON with ShipID0 must produce an export URL.");
        byte[] gzId = Convert.FromBase64String(Uri.UnescapeDataString(shipIdUrl!.Split("#/I=")[1]));
        using (var gs = new GZipStream(new MemoryStream(gzId), CompressionMode.Decompress))
        using (var srId = new StreamReader(gs, Encoding.UTF8))
        {
            string unpacked = srId.ReadToEnd();
            Assert(!unpacked.Contains("ShipID0", StringComparison.Ordinal),
                "ShipLoadoutExportService must strip cosmetic ShipID* slots.");
        }

        string nullLangPad = LandingPadLocatorService.Resolve(10, "Coriolis Starport").FormatGuidance(null);
        Assert(!string.IsNullOrWhiteSpace(nullLangPad), "FormatGuidance(null) must safely fall back to English.");

        // 7. Block 5 regressions: ExobiologyPredictor SpeciesTokenOverrides & ExpeditionAnalyticsService FID/Touchdown guards
        Assert(ExobiologyPredictor.EstimateSpeciesCredits("Bactérie Volu", firstFootfall: true) == 7_774_700 * 5 &&
               ExobiologyPredictor.EstimateSpeciesCredits("Clypéus Lacrimam", firstFootfall: true) == 8_418_000 * 5 &&
               ExobiologyPredictor.EstimateSpeciesCredits("Fumerola Nitris", firstFootfall: true) == 7_500_900 * 5 &&
               ExobiologyPredictor.EstimateSpeciesCredits("Bactérie Tela", firstFootfall: true) == 1_949_000 * 5,
            "Localized species must resolve via SpeciesTokenOverrides (Volu/Lacrimam/Nitris/Tela).");

        using var b5FidScope = new TempTestDir("b5_fid_cap");
        string cmdrAFile = Path.Combine(b5FidScope.Path, "Journal.2026-12-01T000000.01.log");
        await File.WriteAllTextAsync(cmdrAFile,
            """{"timestamp":"2026-12-01T00:00:00Z","event":"LoadGame","Commander":"CmdrA","FID":"F1111111"}""" + "\n" +
            """{"timestamp":"2026-12-01T00:01:00Z","event":"FSDJump","StarSystem":"FidAlpha","JumpDist":42.5}""" + "\n" +
            """{"timestamp":"2026-12-01T00:02:00Z","event":"Scan","BodyName":"FidAlpha 1","SurfaceGravity":49.03325}""" + "\n" +
            """{"timestamp":"2026-12-01T00:02:30Z","event":"Touchdown","Body":"FidAlpha 1","PlayerControlled":false,"OnPlanet":true}""" + "\n" +
            """{"timestamp":"2026-12-01T00:03:00Z","event":"Scan","BodyName":"FidAlpha 2","SurfaceGravity":19.6133}""" + "\n" +
            """{"timestamp":"2026-12-01T00:03:30Z","event":"Touchdown","Body":"FidAlpha 2","PlayerControlled":true,"OnPlanet":true}""" + "\n");
        string cmdrBFile = Path.Combine(b5FidScope.Path, "Journal.2026-12-07T000000.01.log");
        await File.WriteAllTextAsync(cmdrBFile,
            """{"timestamp":"2026-12-07T00:00:00Z","event":"LoadGame","Commander":"CmdrB","FID":"F2222222"}""" + "\n" +
            """{"timestamp":"2026-12-07T00:01:00Z","event":"FSDJump","StarSystem":"FidBeta","JumpDist":99.0}""" + "\n");
        File.SetLastWriteTimeUtc(cmdrAFile, DateTime.UtcNow.AddMinutes(-10));
        File.SetLastWriteTimeUtc(cmdrBFile, DateTime.UtcNow);

        var fidStats = await ExpeditionAnalyticsService.AnalyzeFolderAsync(
            b5FidScope.Path, maxFiles: 1, commanderFidFilter: "F1111111");
        var fidTrophies = await ExpeditionAnalyticsService.AnalyzeTrophiesAndHeatmapAsync(
            b5FidScope.Path, maxFiles: 1, commanderFidFilter: "F1111111");
        var jumpTrophy = fidTrophies.Trophies.FirstOrDefault(static t => t.Title == "Longest Single Jump");
        var tdTrophy = fidTrophies.Trophies.FirstOrDefault(static t => t.Title == "Max Gravity Touchdown");
        Assert(fidStats.JournalsScanned == 1 &&
               fidStats.TotalJumps == 1 &&
               jumpTrophy is not null && jumpTrophy.ValueDisplay.Contains("42.50", StringComparison.Ordinal) &&
               tdTrophy is not null && tdTrophy.LocationDisplay == "FidAlpha 2",
            $"ExpeditionAnalyticsService must filter FID before maxFiles cap, ignore PlayerControlled=false Touchdown, and format longestJump :0.00 (got files={fidStats.JournalsScanned}, jumps={fidStats.TotalJumps}, jump='{jumpTrophy?.ValueDisplay}', td='{tdTrophy?.LocationDisplay}').");

        // 8. Block 5 deep audit regressions: corrupt JSON resilience, subscriber isolation, split journals, privacy & finite guards
        using var b5RegScope = new TempTestDir("b5_reg");
        var regCfg = CreateIsolatedConfig(b5RegScope.Path);
        regCfg.Current.EnableAiCopilot = true;
        regCfg.Current.AiActiveProvider = "gemini";
        regCfg.Current.AiGeminiApiKey = "stub-key";
        regCfg.Current.AiSpeakReplies = false;

        var regStubAi = new StubAiProviderClient();
        using var regStack = new TestCoreStack(regCfg, autoStartWatcher: false, providerClient: regStubAi);

        // 8a. LoreRadarService: [null], unknown IDs, non-finite StarPos, and subscriber exception isolation
        string loreDir = Path.Combine(b5RegScope.Path, "lore");
        Directory.CreateDirectory(loreDir);
        await File.WriteAllTextAsync(Path.Combine(loreDir, LoreRadarService.FileName), """[null, "gen-lycaon", "invalid-id", "  "]""");
        using var regLore = new LoreRadarService(loreDir, regStack.Watcher, regStack.Hub, () => "en-GB");
        Assert(regLore.GetSnapshot().TotalVisitedCount == 1, "LoreRadar must ignore null/invalid catalog IDs on load.");
        regLore.MarkVisited("nonexistent-id", true);
        Assert(regLore.GetSnapshot().TotalVisitedCount == 1, "LoreRadar.MarkVisited must reject non-catalog IDs.");
        regStack.Watcher.ApplyCapiEnrichment(s => { s.StarPos = [double.NaN, 0.0, 0.0]; });
        var nonFiniteLore = regLore.GetSnapshot();
        Assert(nonFiniteLore.NearbyUnvisitedCount == 0, "LoreRadar must treat non-finite StarPos safely.");
        regStack.Watcher.ApplyCapiEnrichment(s => { s.StarPos = [0.0, 0.0, 0.0]; });
        int loreChangedCount = 0;
        regLore.Changed += () => throw new InvalidOperationException("BoomLore");
        regLore.Changed += () => loreChangedCount++;
        regLore.MarkVisited("gen-thetis", true);
        Assert(loreChangedCount == 1 && regLore.GetSnapshot().TotalVisitedCount == 2,
            "LoreRadar.Changed must isolate failing subscribers.");

        // 8b. CodexTrackerService: [null]/null fields, split journal *.02.log FID matching, and subscriber isolation
        string codexDir = Path.Combine(b5RegScope.Path, "codex");
        string codexSwitchDir = Path.Combine(b5RegScope.Path, "codex-b");
        string splitJournalDir = Path.Combine(b5RegScope.Path, "split-journals");
        Directory.CreateDirectory(codexDir);
        Directory.CreateDirectory(codexSwitchDir);
        Directory.CreateDirectory(splitJournalDir);
        await File.WriteAllTextAsync(Path.Combine(codexDir, CodexTrackerService.FileName),
            """{"LastRegion":"","HistoricalFilesScanned":-2,"Entries":[null,{"Region":null,"Category":null,"Name":"Lagrange Cloud","SystemName":null}]}""");
        await File.WriteAllTextAsync(Path.Combine(splitJournalDir, "Journal.2026-12-02T100000.01.log"),
            """{"timestamp":"2026-12-02T10:00:00Z","event":"Fileheader","part":1,"language":"English/UK"}""" + "\n" +
            """{"timestamp":"2026-12-02T10:00:01Z","event":"LoadGame","Commander":"SplitCmdr","FID":"F5555555"}""" + "\n");
        await File.WriteAllTextAsync(Path.Combine(splitJournalDir, "Journal.2026-12-02T100000.02.log"),
            """{"timestamp":"2026-12-02T10:30:00Z","event":"CodexEntry","Region":"Odin's Hold","Category":"Cloud","Name":"SplitCloud","System":"Odin Split"}""" + "\n");
        using var regCodex = new CodexTrackerService(codexDir, regStack.Watcher, regStack.Hub, () => "en-GB");
        int codexChangedCount = 0;
        regCodex.Changed += () => throw new InvalidOperationException("BoomCodex");
        regCodex.Changed += () => codexChangedCount++;
        var codexSnap = await regCodex.ScanHistoricalCodexAsync(splitJournalDir, "F5555555");
        Assert(codexSnap.TotalDiscoveredEntries == 2 && codexChangedCount == 1,
            $"CodexTracker must sanitize corrupt entries, include split .02.log journals, and isolate Changed (count={codexSnap.TotalDiscoveredEntries}).");

        // 8c. BuckyballTimerService: corrupt PB filtering, >24h run display, CWE-1236 whitespace+formula CSV, subscriber isolation
        string buckyDir = Path.Combine(b5RegScope.Path, "bucky");
        Directory.CreateDirectory(buckyDir);
        await File.WriteAllTextAsync(Path.Combine(buckyDir, BuckyballTimerService.FileName),
            """[null,{"ShipType":"","StationType":"Coriolis","BestDockingSeconds":10},{"ShipType":"Asp","StationType":"Coriolis","BestDockingSeconds":-1},{"ShipType":"CobraMkIII","StationType":"Outpost","BestDockingSeconds":12.5,"BestStationName":null,"BestSystemName":null}]""");
        using var regBucky = new BuckyballTimerService(buckyDir, regStack.Watcher, regStack.Hub, () => "en-GB");
        int buckyChangedCount = 0;
        regBucky.Changed += () => throw new InvalidOperationException("BoomBucky");
        regBucky.Changed += () => buckyChangedCount++;
        DateTimeOffset runStart = new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);
        regBucky.StartManualRun(runStart);
        using (var formulaJumpDoc = JsonDocument.Parse("""{"StarSystem":" =CMD('x')","StarClass":"G"}"""))
        {
            regStack.Hub.Publish(new GameJournalEvent("FSDJump", runStart.AddHours(25).AddMinutes(1),
                formulaJumpDoc.RootElement.Clone(), IsHistorical: false));
        }
        var longSnap = regBucky.GetSnapshot(nowOverride: runStart.AddHours(25).AddMinutes(1));
        Assert(longSnap.PersonalBests.Count == 1 &&
               longSnap.ElapsedRunDisplay == "25:01:00.0" &&
               buckyChangedCount == 2,
            $"Buckyball must filter invalid PBs, format >24h runs without truncation ('{longSnap.ElapsedRunDisplay}'), and isolate Changed.");
        string formulaCsv = regBucky.ExportSplitsCsv();
        Assert(formulaCsv.Contains("CobraMkIII", StringComparison.Ordinal) &&
               formulaCsv.Contains("' =CMD('x')", StringComparison.Ordinal) &&
               !formulaCsv.Contains(", =CMD", StringComparison.Ordinal),
            $"Buckyball CSV must neutralize leading-whitespace formulas (CWE-1236): {formulaCsv}");

        // 8d. FieldNotesService: corrupt JSON resilience & subscriber isolation
        string notesDir = Path.Combine(b5RegScope.Path, "notes");
        Directory.CreateDirectory(notesDir);
        await File.WriteAllTextAsync(Path.Combine(notesDir, "field-notes.json"),
            """{"Notes":[null,{"Id":null,"StarSystem":null,"BodyName":null,"Latitude":null,"Longitude":null,"NoteText":"  Crater Ridge  "}]}""");
        using var regNotes = new FieldNotesService(regCfg, regStack.Watcher, notesDir);
        int notesSubCount = 0;
        regNotes.SnapshotUpdated += _ => throw new InvalidOperationException("BoomNotes");
        regNotes.SnapshotUpdated += _ => notesSubCount++;
        var (noteAdded, _, _) = regNotes.AddNote("Bio ridge");
        Assert(noteAdded && regNotes.CurrentSnapshot.TotalCount == 2 && notesSubCount == 1,
            "FieldNotes must handle null/corrupt items on load and isolate SnapshotUpdated.");

        // 8e. CommanderLogbookService: [null] load, :0.0 AI distance format (42.7 LY not 431 LY), subscriber isolation
        string logDir = Path.Combine(b5RegScope.Path, "logbook");
        string logJournalDir = Path.Combine(b5RegScope.Path, "log-journals");
        Directory.CreateDirectory(logDir);
        Directory.CreateDirectory(logJournalDir);
        await File.WriteAllTextAsync(Path.Combine(logDir, "logbook-entries.json"),
            """[null,{"Id":"seed1","CreatedUtc":"2026-12-01T00:00:00Z","Scope":"session","Title":"Seed","Period":"P","SystemsVisited":1,"TotalJumps":1,"TotalDistanceLy":10.0,"IsAiNarrative":false,"Markdown":"m","InaraBbCode":"b"}]""");
        await File.WriteAllTextAsync(Path.Combine(logJournalDir, "Journal.2026-12-10T120000.01.log"),
            """{"timestamp":"2026-12-10T12:00:00Z","event":"LoadGame","Commander":"LogCmdr","FID":"F7777777","Ship":"Mandalay"}""" + "\n" +
            """{"timestamp":"2026-12-10T12:01:00Z","event":"FSDJump","StarSystem":"LogSys","JumpDist":42.7}""" + "\n");
        regCfg.Current.JournalFolderPath = logJournalDir;
        regStack.Watcher.ApplyCapiEnrichment(s => { s.CommanderFid = "F7777777"; s.CommanderName = "LogCmdr"; });
        string? capturedLogFacts = null;
        regStubAi.OnText = (_, _, msgs, _, _) =>
        {
            capturedLogFacts = msgs.LastOrDefault().Content;
            return (true, "Logbook narrative complete.");
        };
        var regLogbook = new CommanderLogbookService(regCfg, regStack.Watcher, regStack.Ai, null, logDir);
        Assert(regLogbook.GetEntries().Count == 1, "CommanderLogbook must ignore null entries on load.");
        int logSubCount = 0;
        regLogbook.EntriesChanged += () => throw new InvalidOperationException("BoomLogbook");
        regLogbook.EntriesChanged += () => logSubCount++;
        var (logOk, logEntry, logMsg) = await regLogbook.GenerateEntryAsync("session", useAiNarrative: true);
        Assert(logOk && logEntry is not null && logSubCount == 1 &&
               capturedLogFacts is not null && capturedLogFacts.Contains("42.7 LY", StringComparison.Ordinal) &&
               !capturedLogFacts.Contains("431 LY", StringComparison.Ordinal),
            $"CommanderLogbook AI facts must format TotalDistanceLy as '42.7 LY' and isolate EntriesChanged (ok={logOk}, msg='{logMsg}', facts='{capturedLogFacts}').");

        // 8f. RouteFeederService: Distance To Arrival exclusion, 1,250 vs 12,34 parsing, IsNeutron/coords persistence, subscriber isolation
        string feederPath = Path.Combine(b5RegScope.Path, "route-feeder.json");
        await File.WriteAllTextAsync(feederPath,
            """{"SourceName":"Spansh","LastCopiedSystem":"","Items":[null,{"Index":1,"SystemName":"Colonia","DistanceLy":22.5,"Details":"N","Completed":false,"TargetBodies":"","IsNeutron":true,"X":-9530.5,"Y":-910.28,"Z":19808.12,"StarClass":"N"}]}""");
        using var regFeeder = new RouteFeederService(regCfg, regStack.Watcher, regStack.Hub, feederPath);
        Assert(regFeeder.Current.TotalCount == 1 && regFeeder.Current.Items[0].IsNeutron &&
               regFeeder.Current.Items[0].X == -9530.5 && regFeeder.Current.Items[0].StarClass == "N",
            "RouteFeeder must preserve IsNeutron/X/Y/Z/StarClass across reload and skip null items.");
        var arrivalParsed = RouteFeederService.ParseRouteText("\"System Name\",\"Distance To Arrival\"\n\"Sol\",\"1500\"");
        var thousandsParsed = RouteFeederService.ParseRouteText("\"System Name\",\"Distance\"\n\"Sol\",\"1,250\"\n\"Eranin\",\"12,34\"");
        Assert(arrivalParsed.Count == 1 && arrivalParsed[0].DistanceLy == 0 &&
               thousandsParsed.Count == 2 && Math.Abs(thousandsParsed[0].DistanceLy - 1250.0) < 0.01 &&
               Math.Abs(thousandsParsed[1].DistanceLy - 12.34) < 0.01,
            $"RouteFeeder distance parsing mismatch: arr={arrivalParsed.FirstOrDefault()?.DistanceLy}, th={thousandsParsed.FirstOrDefault()?.DistanceLy}, dec={thousandsParsed.LastOrDefault()?.DistanceLy}.");
        int feederSubCount = 0;
        regFeeder.SnapshotUpdated += _ => throw new InvalidOperationException("BoomFeeder");
        regFeeder.SnapshotUpdated += _ => feederSubCount++;
        regFeeder.RefreshConfig();
        Assert(feederSubCount == 1, "RouteFeeder.SnapshotUpdated must isolate failing subscribers.");

        // 8g. Astrophotography, SystemMapLayoutBuilder, AnomalyEngine, Exobiology, ValueEstimator finite/null safety
        var infState = new ShipState();
        infState.ExplorationBodies.Add(new ExplorationBodyItem
        {
            BodyId = 10,
            BodyName = "Parent",
            PlanetClass = "Gas giant",
            RadiusMeters = double.PositiveInfinity,
            Rings = null!
        });
        infState.ExplorationBodies.Add(new ExplorationBodyItem
        {
            BodyId = 11,
            DirectParentBodyId = 10,
            BodyName = "Moon A",
            Landable = true,
            SemiMajorAxisMeters = double.PositiveInfinity,
            OrbitalPeriodSeconds = double.PositiveInfinity,
            MeanAnomalyDegrees = double.NaN,
            Eccentricity = double.NaN
        });
        var infAstro = AstrophotographyService.Evaluate(infState, DateTimeOffset.UtcNow, "en-GB");
        Assert(infAstro.Opportunities.Count == 0, "AstrophotographyService must safely ignore non-finite orbital values.");

        var nullMap = SystemMapLayoutBuilder.Build(new List<ExplorationBodyItem>
        {
            null!,
            new ExplorationBodyItem
            {
                BodyId = 0,
                BodyName = null!,
                PlanetClass = null!,
                StarType = null!,
                DirectParentType = null!,
                AtmosphereType = null!,
                Parents = null!,
                Rings = null!
            }
        }, null);
        Assert(nullMap.Nodes.Count >= 1, "SystemMapLayoutBuilder must survive null body entries and null properties.");

        var nullFieldsBody = new ExplorationBodyItem
        {
            BodyName = "NullBody",
            Landable = true,
            BiologicalSignalCount = 1,
            MassEarth = 1.0,
            TerraformState = null!,
            PlanetClass = "Water world",
            Rings = null!,
            AtmosphereComposition = null!,
            Genuses = null!,
            AnalysedSpecies = null!
        };
        var anomHits = ExplorationAnomalyEngine.EvaluateBodyAnomalies(nullFieldsBody);
        ExobiologyPredictor.UpdateBodyInsights(nullFieldsBody);
        ExplorationValueEstimator.UpdateEstimate(nullFieldsBody);
        Assert(anomHits is not null && nullFieldsBody.EstimatedCredits > 0,
            "Exploration engines must handle null fields cleanly.");

        // 8h. ScreenshotManagerService: reserved Windows names, throwing renderer isolation, and Discord privacy redaction
        Assert(ScreenshotManagerService.SanitizePathSegment("CON", 32) == "_CON" &&
               ScreenshotManagerService.SanitizePathSegment("LPT1.txt", 32) == "_LPT1.txt",
            "ScreenshotManagerService.SanitizePathSegment must neutralize reserved Windows device names.");
        string shotsSrcDir = Path.Combine(b5RegScope.Path, "shots-src");
        string shotsOutDir = Path.Combine(b5RegScope.Path, "shots-out");
        Directory.CreateDirectory(shotsSrcDir);
        Directory.CreateDirectory(shotsOutDir);
        await File.WriteAllBytesAsync(Path.Combine(shotsSrcDir, "TestShot.bmp"), [0x42, 0x4D, 0x00]);
        regCfg.Current.EnableScreenshotManager = true;
        regCfg.Current.ScreenshotSourceFolder = shotsSrcDir;
        regCfg.Current.ScreenshotOutputFolder = shotsOutDir;
        regCfg.Current.StreamerPrivacyEnabled = true;
        regCfg.Current.StreamerPrivacyScope = "global";
        regCfg.Current.StreamerPrivacyHideLocation = true;
        regCfg.Current.StreamerPrivacyHideTargetsAndCmdr = true;
        regCfg.Current.EnableDiscord = false;
        regCfg.Current.ScreenshotSendToDiscord = true;

        var throwingRenderer = new B5ThrowingDiscoveryCardRenderer();
        var passthroughConverter = new FakeScreenshotConverter();
        using var regShots = new ScreenshotManagerService(regCfg, regStack.Watcher, regStack.Hub, passthroughConverter, null, throwingRenderer);
        var cardFail = await regShots.GenerateDiscoveryCardAsync(sourceImagePath: Path.Combine(shotsSrcDir, "TestShot.bmp"));
        Assert(!cardFail.Success && cardFail.Message.Contains("Render boom", StringComparison.Ordinal),
            $"GenerateDiscoveryCardAsync must catch renderer exceptions cleanly (msg='{cardFail.Message}').");
        using var shotDoc = JsonDocument.Parse("""{"Filename":"\\ED_Pictures\\TestShot.bmp","System":"SecretSys","Body":"SecretSys 1"}""");
        var (shotOk, _, shotMsg) = await regShots.ProcessScreenshotEventAsync(shotDoc.RootElement, DateTimeOffset.UtcNow);
        Assert(shotOk, $"ProcessScreenshotEventAsync failed: {shotMsg}");

        // 9. Second-pass Block 5 regressions
        // 9a. CodexTracker: raw "$Codex_RegionName_18;" priority over localized label + privacy redaction
        string codexP2Dir = Path.Combine(b5RegScope.Path, "codex-p2");
        Directory.CreateDirectory(codexP2Dir);
        using var codexP2 = new CodexTrackerService(codexP2Dir, regStack.Watcher, regStack.Hub, () => "es-ES");
        using (var codexEvDoc = JsonDocument.Parse("""{"Region":"$Codex_RegionName_18;","Region_Localised":"Espolón de Orión interior","Category":"$Codex_Category_Biology;","Name":"Tubus Compagibus","System":"Sol"}"""))
        {
            regStack.Hub.Publish(new GameJournalEvent("CodexEntry", DateTimeOffset.UtcNow, codexEvDoc.RootElement.Clone(), IsHistorical: false));
        }
        var codexPrivSnap = codexP2.GetSnapshot(hideSensitiveLocation: true);
        Assert(codexPrivSnap.CurrentRegion == StreamerPrivacyService.RedactedTag &&
               codexPrivSnap.CurrentRegionMissingSummary == StreamerPrivacyService.RedactedTag &&
               !codexPrivSnap.Summary.Contains("Inner Orion Spur", StringComparison.Ordinal) &&
               codexPrivSnap.Regions.All(static r => !r.IsCurrentRegion),
            "CodexTracker must redact CurrentRegion/missing/current flag when hideSensitiveLocation is true.");
        var codexRawSnap = codexP2.GetSnapshot(hideSensitiveLocation: false);
        Assert(codexRawSnap.Regions.First(static r => r.RegionName == "Inner Orion Spur").DiscoveredCount == 1,
            "CodexTracker must prefer raw $Codex_RegionName_18; over localized Region_Localised.");

        // 9b. LoreRadar: privacy redaction, CarrierJump auto-visit, and nearestUnvisited across full catalog
        string loreP2Dir = Path.Combine(b5RegScope.Path, "lore-p2");
        Directory.CreateDirectory(loreP2Dir);
        regStack.Watcher.ApplyCapiEnrichment(s => { s.StarPos = [-13.19, -22.28, -51.41]; });
        using var loreP2 = new LoreRadarService(loreP2Dir, regStack.Watcher, regStack.Hub, () => "en-GB");
        var lorePriv = loreP2.GetSnapshot(hideSensitiveLocation: true);
        Assert(lorePriv.AlertBanner == "" &&
               lorePriv.NearbyUnvisitedCount == 0 &&
               lorePriv.NearestLandmarks.All(static l =>
                   l.Name == StreamerPrivacyService.RedactedTag &&
                   l.SystemName == StreamerPrivacyService.RedactedTag &&
                   l.LoreTeaser == StreamerPrivacyService.RedactedTag &&
                   l.DistanceLy == 999999.0 &&
                   !l.WithinAlertRadius),
            "LoreRadar must redact names, teasers, distances, and alert banners under privacy.");
        using (var cjDoc = JsonDocument.Parse("""{"StarSystem":"Alaunus"}"""))
        {
            regStack.Hub.Publish(new GameJournalEvent("CarrierJump", DateTimeOffset.UtcNow, cjDoc.RootElement.Clone(), IsHistorical: false));
        }
        var loreAfterCj = loreP2.GetSnapshot(hideSensitiveLocation: false);
        Assert(loreAfterCj.TotalVisitedCount >= 1, "LoreRadar must mark sites visited on CarrierJump.");

        // 9c. RouteFeeder: UTF-8 BOM + Neutron Star column + semicolon CSV with embedded comma + TTS privacy
        var neutronBom = RouteFeederService.ParseRouteText("\uFEFFSystem Name;Distance;Neutron Star;Description\nEol Prou;42.5;Yes;Main, stop");
        Assert(neutronBom.Count == 1 && neutronBom[0].IsNeutron &&
               neutronBom[0].Details.Contains("Neutron", StringComparison.Ordinal) &&
               !neutronBom[0].Details.Contains("Refuel", StringComparison.Ordinal),
            $"RouteFeeder BOM/semicolon/Neutron parse failed: {neutronBom.FirstOrDefault()?.Details}");
        string? spokeRoute = null;
        regCfg.Current.RouteFeederAutoCopy = true;
        regCfg.Current.RouteFeederVoiceAnnounce = true;
        regCfg.Current.StreamerPrivacyEnabled = true;
        regCfg.Current.StreamerPrivacyScope = "global";
        regCfg.Current.StreamerPrivacyHideLocation = true;
        regCfg.Current.StreamerPrivacyRedactAlertsAndTts = true;
        regFeeder.VoiceAnnouncementRequested += msg => spokeRoute = msg;
        regFeeder.ImportRouteText("AlphaSecret\nBetaSecret", "PrivacyRoute");
        regFeeder.AdvanceForSystem("AlphaSecret", allowVoice: true);
        Assert(spokeRoute is not null && !spokeRoute.Contains("BetaSecret", StringComparison.OrdinalIgnoreCase),
            $"RouteFeeder TTS must redact destination system under privacy (spoke='{spokeRoute}').");

        // 9d. ScreenshotManager: leading-dash reserved Windows device names
        Assert(ScreenshotManagerService.SanitizePathSegment("-NUL", 32) == "_NUL" &&
               ScreenshotManagerService.FormatTemplateFilename("-CON-", DateTimeOffset.UtcNow, "Sol", "", null, null, "C", "S") == "_CON",
            "ScreenshotManager must neutralize leading-dash reserved Windows names without stripping the added underscore.");

        // 9e. ExplorationValueEstimator: 2^63 overflow guard & "Earth-like body" alias
        var overflowBody = new ExplorationBodyItem
        {
            BodyName = "Huge",
            StarType = "H",
            StellarMass = 1e305
        };
        ExplorationValueEstimator.UpdateEstimate(overflowBody, updateInsights: false);
        Assert(overflowBody.EstimatedCredits is null, "ExplorationValueEstimator must reject values >= 2^63.");
        var elwAlias = new ExplorationBodyItem
        {
            BodyName = "AliasELW",
            PlanetClass = "Earth-like body",
            MassEarth = 1.0
        };
        ExplorationValueEstimator.UpdateEstimate(elwAlias, updateInsights: false);
        Assert(elwAlias.EstimatedCredits > 100_000, "ExplorationValueEstimator must recognize 'Earth-like body' alias.");

        // 9f. ExplorationAnomalyEngine: binary moon with Null barycentre must not fall back to ringed grandparent
        var ringedParent = new ExplorationBodyItem
        {
            BodyId = 10,
            BodyName = "RingedGP",
            PlanetClass = "Gas giant",
            Rings = [new ExplorationRingItem { Name = "A Ring", InnerRadiusMeters = 100_000, OuterRadiusMeters = 500_000 }]
        };
        var binaryMoon = new ExplorationBodyItem
        {
            BodyId = 21,
            DirectParentBodyId = 20, // Null barycentre not present as a body
            ParentPlanetBodyId = 10,
            BodyName = "BinMoon",
            SemiMajorAxisMeters = 300_000,
            Eccentricity = 0.0
        };
        var binHits = ExplorationAnomalyEngine.EvaluateBodyAnomalies(binaryMoon, [ringedParent, binaryMoon]);
        Assert(!binHits.Any(static h => h.Code is "shepherd-moon" or "ring-grazing"),
            "ExplorationAnomalyEngine must not fall back from Null DirectParentBodyId to grandparent ringed planet.");

        // 9g. ExobiologyPredictor: localized genus distance aliases + blank genus list fallback
        Assert(ExobiologyPredictor.GetRequiredDistanceMeters("Clypéus") == 150 &&
               ExobiologyPredictor.GetRequiredDistanceMeters("Bactérie") == 500 &&
               ExobiologyPredictor.GetRequiredDistanceMeters("Bakterium") == 500,
            "ExobiologyPredictor must recognize localized genus distance aliases.");
        var blankGenusBody = new ExplorationBodyItem
        {
            BodyName = "BlankBio",
            Landable = true,
            BiologicalSignalCount = 1,
            PlanetClass = "Rocky body",
            AtmosphereType = "CarbonDioxide",
            SurfaceTemperatureKelvin = 200,
            Genuses = ["", "   "]
        };
        ExobiologyPredictor.UpdateBodyInsights(blankGenusBody);
        Assert(blankGenusBody.EstimatedExobiologyCredits > 0 &&
               !string.IsNullOrWhiteSpace(blankGenusBody.PredictedExobiology) &&
               blankGenusBody.PredictedExobiology.Contains("Aleoida", StringComparison.OrdinalIgnoreCase),
            $"ExobiologyPredictor must fall back to heuristic prediction when Genuses are blank (got '{blankGenusBody.PredictedExobiology}').");

        // 9h. SurfaceNavigationService: polar bearing guards + invariant FormatDistance
        Assert(SurfaceNavigationService.CalculateBearingDegrees(90.0, 0.0, 0.0, 45.0) == 180.0 &&
               SurfaceNavigationService.CalculateBearingDegrees(-90.0, 0.0, 0.0, 45.0) == 0.0 &&
               SurfaceNavigationService.FormatDistance(1500.0) == "1.50 km",
            "SurfaceNavigationService must guard polar azimuth singularities and format distances invariantly.");

        // 9i. SystemMapLayoutBuilder: null ReserveLevel/Rings + NaN eccentricity sanitization
        var nanBodyMap = SystemMapLayoutBuilder.Build(new List<ExplorationBodyItem>
        {
            new ExplorationBodyItem
            {
                BodyId = 1,
                BodyName = "Sys 1",
                PlanetClass = "Rocky body",
                ReserveLevel = null!,
                Rings = null!,
                Eccentricity = double.NaN
            }
        }, "Sys");
        Assert(nanBodyMap.Nodes.Count == 1 &&
               !nanBodyMap.Nodes[0].IsPristineRing &&
               nanBodyMap.Nodes[0].Eccentricity is null,
            "SystemMapLayoutBuilder must handle null ReserveLevel/Rings and strip NaN orbital parameters.");

        // 10. Third-pass Block 5 regressions
        // 10a. Single-dot journal filename ("Journal.log") inside an archive ZIP must not throw ArgumentOutOfRangeException under FID filter
        string singleDotDir = Path.Combine(b5RegScope.Path, "single-dot-journal");
        string singleDotArchiveDir = Path.Combine(singleDotDir, "Archive");
        Directory.CreateDirectory(singleDotArchiveDir);
        using (var zip = System.IO.Compression.ZipFile.Open(Path.Combine(singleDotArchiveDir, "HUDnopy-Journals-2026-12.zip"), System.IO.Compression.ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("Journal.log");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(
                """{"timestamp":"2026-12-20T12:00:00Z","event":"LoadGame","Commander":"TestCMDR","FID":"F1234567"}""" + "\n" +
                """{"timestamp":"2026-12-20T12:01:00Z","event":"FSDJump","StarSystem":"Sol","JumpDist":10.5}""" + "\n");
        }
        var singleDotStats = await ExpeditionAnalyticsService.AnalyzeFolderAsync(singleDotDir, maxFiles: 10, commanderFidFilter: "F1234567");
        Assert(singleDotStats.JournalsScanned == 1 && singleDotStats.TotalJumps == 1,
            $"ExpeditionAnalyticsService must enumerate and filter single-dot archived Journal.log cleanly (scanned={singleDotStats.JournalsScanned}, jumps={singleDotStats.TotalJumps}).");
        regCfg.Current.JournalFolderPath = singleDotDir;
        var singleDotLogbook = new CommanderLogbookService(regCfg, regStack.Watcher, storageDirectoryOverride: Path.Combine(b5RegScope.Path, "logbook-p3"));
        var (_, _, singleDotMsg) = await singleDotLogbook.GenerateEntryAsync("expedition", useAiNarrative: false);
        Assert(singleDotMsg is not null, "CommanderLogbookService must handle single-dot journal filenames without crashing.");

        // 10b. ExpeditionStatsSnapshot.ToMarkdownReport must guard NaN TotalDistanceLy
        var nanExpSnap = new ExpeditionStatsSnapshot(1, 1, double.NaN, 1, 0, 0, 0, 0, 0, 0, null, null);
        Assert(!nanExpSnap.ToMarkdownReport("CMDR").Contains("NaN", StringComparison.OrdinalIgnoreCase),
            "ExpeditionStatsSnapshot.ToMarkdownReport must not emit NaN.");

        // 10c. PlanetaryNavigationAssistService suppresses voice/glide cues in Replay Mode
        regCfg.Current.EnableSurfaceVoiceGuidance = true;
        regCfg.Current.EnableGlideHelperAudio = true;
        using var replayPlanNav = new PlanetaryNavigationAssistService(regCfg, regStack.Watcher);
        int replayVoiceCount = 0;
        int replayToneCount = 0;
        replayPlanNav.VoiceGuidanceRequested += _ => replayVoiceCount++;
        replayPlanNav.GlideToneRequested += (_, _) => replayToneCount++;
        regStack.Watcher.SetReplayMode(true);
        try
        {
            replayPlanNav.SetTarget(10.0, 20.0, "Pad");
            var replaySurfState = new ShipState
            {
                Latitude = 10.5,
                Longitude = 20.0,
                Heading = 180,
                Altitude = 80_000,
                PlanetRadius = 1_500_000,
                RawFlags = (uint)(EliteStatusFlags.HasLatLong | EliteStatusFlags.Supercruise),
                RawFlags2 = (uint)EliteStatusFlags2.GlideMode
            };
            replayPlanNav.EvaluateState(replaySurfState);
            Assert(replayVoiceCount == 0 && replayToneCount == 0,
                $"PlanetaryNavigationAssistService must suppress voice/glide audio during Replay Mode (voice={replayVoiceCount}, tone={replayToneCount}).");
        }
        finally
        {
            regStack.Watcher.SetReplayMode(false);
        }

        // 10d. ScreenshotManagerService.GenerateDiscoveryCardAsync honors global Streamer Privacy
        var capRenderer = new B5CapturingDiscoveryCardRenderer();
        using var privCardShots = new ScreenshotManagerService(regCfg, regStack.Watcher, regStack.Hub, passthroughConverter, null, capRenderer);
        regCfg.Current.StreamerPrivacyEnabled = true;
        regCfg.Current.StreamerPrivacyScope = "global";
        regCfg.Current.StreamerPrivacyHideLocation = true;
        regCfg.Current.StreamerPrivacyHideTargetsAndCmdr = true;
        regStack.Watcher.ApplyCapiEnrichment(s =>
        {
            s.CurrentSystem = "PrivateStar99";
            s.BodyName = "PrivateStar99 A 1";
            s.CommanderName = "SecretPilot";
            s.ShipName = "HiddenShip";
            s.ShipType = "CobraMkIII";
        });
        var capRes = await privCardShots.GenerateDiscoveryCardAsync(
            sourceImagePath: Path.Combine(shotsSrcDir, "TestShot.bmp"),
            hideSensitiveInfo: false);
        Assert(capRes.Success &&
               capRenderer.LastOverlay is not null &&
               capRenderer.LastOverlay.SystemName == StreamerPrivacyService.RedactedTag &&
               capRenderer.LastOverlay.BodyName == StreamerPrivacyService.RedactedTag &&
               capRenderer.LastOverlay.CommanderName == StreamerPrivacyService.RedactedTag &&
               capRenderer.LastOverlay.ShipName == StreamerPrivacyService.RedactedTag &&
               privCardShots.LastDiscoveryCardHiddenSensitive,
            "GenerateDiscoveryCardAsync must enforce global Streamer Privacy even when hideSensitiveInfo=false.");

        // 10e. RouteFeederService advances automatically on CarrierJump
        var cjFeederState = new List<string>();
        regFeeder.ClipboardCopyRequested += s => cjFeederState.Add(s);
        regFeeder.ImportRouteText("CarrierStopA\nCarrierStopB", "CarrierRoute");
        using (var rfcjDoc = JsonDocument.Parse("""{"StarSystem":"CarrierStopA"}"""))
        {
            regStack.Hub.Publish(new GameJournalEvent("CarrierJump", DateTimeOffset.UtcNow, rfcjDoc.RootElement.Clone(), IsHistorical: false));
        }
        Assert(regFeeder.Current.CompletedCount >= 1 && regFeeder.Current.NextSystemName == "CarrierStopB",
            $"RouteFeederService must advance on CarrierJump (completed={regFeeder.Current.CompletedCount}, next='{regFeeder.Current.NextSystemName}').");

        // 10f. BuckyballTimerService preserves monotonic elapsed timestamp when Died is older than FSDJump
        string buckyP3Dir = Path.Combine(b5RegScope.Path, "bucky-p3");
        Directory.CreateDirectory(buckyP3Dir);
        using var buckyP3 = new BuckyballTimerService(buckyP3Dir, regStack.Watcher, regStack.Hub, () => "en-GB");
        DateTimeOffset bT0 = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        using (var uDoc = JsonDocument.Parse("{}"))
            regStack.Hub.Publish(new GameJournalEvent("Undocked", bT0, uDoc.RootElement.Clone(), IsHistorical: false));
        using (var jDoc = JsonDocument.Parse("""{"StarSystem":"Jump1","StarClass":"G"}"""))
            regStack.Hub.Publish(new GameJournalEvent("FSDJump", bT0.AddSeconds(45), jDoc.RootElement.Clone(), IsHistorical: false));
        using (var dDoc = JsonDocument.Parse("{}"))
            regStack.Hub.Publish(new GameJournalEvent("Died", bT0.AddSeconds(10), dDoc.RootElement.Clone(), IsHistorical: false));
        var buckySnapP3 = buckyP3.GetSnapshot(nowOverride: bT0.AddSeconds(50));
        Assert(!buckySnapP3.IsRunActive && buckySnapP3.ElapsedRunSeconds >= 45.0,
            $"BuckyballTimerService must keep monotonic elapsed seconds on out-of-order Died (elapsed={buckySnapP3.ElapsedRunSeconds}).");

        // 11. Block 5 (v1.2.0) audit regressions
        // 11a. ExplorationAnomalyEngine & AstrophotographyService ignore stellar asteroid belts and respect inclination
        var starWithBelt = new ExplorationBodyItem
        {
            BodyId = 1,
            BodyName = "BeltStar A",
            StarType = "G",
            Rings = [new ExplorationRingItem { Name = "BeltStar A Belt", RingClass = "eRingClass_MetalRich", InnerRadiusMeters = 1e9, OuterRadiusMeters = 2e9 }]
        };
        var nearBeltPlanet = new ExplorationBodyItem
        {
            BodyId = 2,
            DirectParentBodyId = 1,
            BodyName = "BeltStar A 1",
            Landable = true,
            SemiMajorAxisMeters = 1.5e9,
            Eccentricity = 0.0,
            OrbitalInclination = 12.0,
            OrbitalPeriodSeconds = 86400,
            MeanAnomalyDegrees = 10.0
        };
        var beltStarHits = ExplorationAnomalyEngine.EvaluateBodyAnomalies(starWithBelt, [starWithBelt, nearBeltPlanet]);
        var beltPlanetHits = ExplorationAnomalyEngine.EvaluateBodyAnomalies(nearBeltPlanet, [starWithBelt, nearBeltPlanet]);
        Assert(!beltStarHits.Any(static h => h.Code == "giant-ring") &&
               !beltPlanetHits.Any(static h => h.Code is "shepherd-moon" or "ring-grazing"),
            "Stellar asteroid belts must not trigger giant-ring, shepherd-moon, or ring-grazing anomalies.");
        var beltAstro = AstrophotographyService.Evaluate(new ShipState { ExplorationBodies = [starWithBelt, nearBeltPlanet] }, DateTimeOffset.UtcNow);
        Assert(!beltAstro.Opportunities.Any(static o => o.Kind == "RingedVista"),
            "Stellar asteroid belts must not trigger RingedVista astrophotography opportunities.");

        var trueRinged = new ExplorationBodyItem
        {
            BodyId = 10,
            BodyName = "Jupiter",
            PlanetClass = "Gas giant",
            Rings = [new ExplorationRingItem { Name = "Jupiter A Ring", RingClass = "eRingClass_Rocky", InnerRadiusMeters = 100_000_000, OuterRadiusMeters = 300_000_000 }]
        };
        var inclinedMoon = new ExplorationBodyItem
        {
            BodyId = 11,
            DirectParentBodyId = 10,
            BodyName = "InclinedMoon",
            SemiMajorAxisMeters = 200_000_000,
            Eccentricity = 0.0,
            OrbitalInclination = 60.0
        };
        var retroGrazing = new ExplorationBodyItem
        {
            BodyId = 12,
            DirectParentBodyId = 10,
            BodyName = "RetroMoon",
            SemiMajorAxisMeters = 350_000_000,
            Eccentricity = 0.0,
            OrbitalInclination = 178.0
        };
        var incHits = ExplorationAnomalyEngine.EvaluateBodyAnomalies(inclinedMoon, [trueRinged, inclinedMoon]);
        var retroHits = ExplorationAnomalyEngine.EvaluateBodyAnomalies(retroGrazing, [trueRinged, retroGrazing]);
        Assert(!incHits.Any(static h => h.Code == "shepherd-moon"),
            "High-inclination moon (60 deg) must not trigger shepherd-moon.");
        Assert(retroHits.Any(static h => h.Code == "ring-grazing"),
            $"Retrograde coplanar moon (178 deg) must trigger ring-grazing. Got: [{string.Join(", ", retroHits.Select(static h => h.Code))}] inc={retroGrazing.OrbitalInclination} sma={retroGrazing.SemiMajorAxisMeters} ecc={retroGrazing.Eccentricity}");

        // 11b. AstrophotographyService Newton-Raphson Kepler solver, CloseApproach inclination gate, and hideLocation parent redaction
        var eccMoon = new ExplorationBodyItem
        {
            BodyId = 20,
            DirectParentBodyId = 10,
            BodyName = "EccMoon",
            Eccentricity = 0.90,
            MeanAnomalyDegrees = 30.0,
            OrbitalPeriodSeconds = 3600,
            SemiMajorAxisMeters = 400_000_000,
            OrbitalInclination = 0.0
        };
        Assert(AstrophotographyService.TryComputeOrbitalLongitudeDeg(eccMoon, DateTimeOffset.UtcNow, out double eccLon) && double.IsFinite(eccLon),
            "Newton-Raphson Kepler solver must produce finite longitude at e=0.90.");
        var perpA = new ExplorationBodyItem
        {
            BodyId = 21, DirectParentBodyId = 10, BodyName = "PerpA",
            SemiMajorAxisMeters = 400_000_000, OrbitalPeriodSeconds = 7200, MeanAnomalyDegrees = 10.0, OrbitalInclination = 0.0
        };
        var perpB = new ExplorationBodyItem
        {
            BodyId = 22, DirectParentBodyId = 10, BodyName = "PerpB",
            SemiMajorAxisMeters = 420_000_000, OrbitalPeriodSeconds = 7200, MeanAnomalyDegrees = 12.0, OrbitalInclination = 85.0
        };
        var perpAstro = AstrophotographyService.Evaluate(new ShipState { ExplorationBodies = [trueRinged, perpA, perpB] }, DateTimeOffset.UtcNow);
        Assert(!perpAstro.Opportunities.Any(static o => o.Kind == "CloseApproach"),
            "Perpendicular sibling moons (85 deg inc diff) must not trigger CloseApproach.");
        var alignA = new ExplorationBodyItem
        {
            BodyId = 23, DirectParentBodyId = 10, BodyName = "Europa",
            SemiMajorAxisMeters = 400_000_000, OrbitalPeriodSeconds = 7200, MeanAnomalyDegrees = 10.0, OrbitalInclination = 0.5
        };
        var alignB = new ExplorationBodyItem
        {
            BodyId = 24, DirectParentBodyId = 10, BodyName = "Ganymede",
            SemiMajorAxisMeters = 500_000_000, OrbitalPeriodSeconds = 7200, MeanAnomalyDegrees = 12.0, OrbitalInclination = 1.0
        };
        var maskedAstro = AstrophotographyService.Evaluate(
            new ShipState { ExplorationBodies = [trueRinged, alignA, alignB] },
            DateTimeOffset.UtcNow,
            language: "en-GB",
            hideLocation: true);
        Assert(maskedAstro.Opportunities.Count > 0 &&
               maskedAstro.Opportunities.All(static o => !o.Summary.Contains("Jupiter", StringComparison.OrdinalIgnoreCase) &&
                                                         !o.Summary.Contains("Europa", StringComparison.OrdinalIgnoreCase) &&
                                                         !o.Summary.Contains("Ganymede", StringComparison.OrdinalIgnoreCase)),
            $"AstrophotographyService hideLocation must mask parentLabel and body names, got '{maskedAstro.Opportunities.FirstOrDefault()?.Summary}'.");

        // 11c. ExobiologyPredictor.UpdateBodyInsights(null!) must not throw
        ExobiologyPredictor.UpdateBodyInsights(null!);

        // 11d. CodexTrackerService & LoreRadarService must not overwrite existing corrupt JSON on initial adoption
        string b5CorruptCodexDir = Path.Combine(b5RegScope.Path, "corrupt_codex_cmdr");
        Directory.CreateDirectory(b5CorruptCodexDir);
        string corruptCodexFile = Path.Combine(b5CorruptCodexDir, "codex-progress.json");
        File.WriteAllText(corruptCodexFile, "{BROKEN_CODEX!!!");
        using (var codexSvc = new CodexTrackerService(Path.Combine(b5RegScope.Path, "codex_init"), regStack.Watcher, regStack.Hub))
        {
            codexSvc.SwitchCommanderDirectory(b5CorruptCodexDir, isInitialAdoption: true);
            Assert(File.ReadAllText(corruptCodexFile) == "{BROKEN_CODEX!!!",
                "CodexTrackerService must not overwrite an existing corrupt JSON file on initial adoption.");
        }
        string b5CorruptLoreDir = Path.Combine(b5RegScope.Path, "corrupt_lore_cmdr");
        Directory.CreateDirectory(b5CorruptLoreDir);
        string corruptLoreFile = Path.Combine(b5CorruptLoreDir, "lore-visited.json");
        File.WriteAllText(corruptLoreFile, "{BROKEN_LORE!!!");
        using (var loreSvc = new LoreRadarService(Path.Combine(b5RegScope.Path, "lore_init"), regStack.Watcher, regStack.Hub))
        {
            loreSvc.SwitchCommanderDirectory(b5CorruptLoreDir, isInitialAdoption: true);
            Assert(File.ReadAllText(corruptLoreFile) == "{BROKEN_LORE!!!",
                "LoreRadarService must not overwrite an existing corrupt JSON file on initial adoption.");
        }

        // 11e. BoxelSurveyService.CollectVisitedSystemsInBoxel marks hyphenless current system visited and ignores sub-boxel siblings
        var b5Visited = BoxelSurveyService.CollectVisitedSystemsInBoxel(
            journalFolder: null,
            boxelPrefix: "Dryau Ausms KG-Y e",
            state: new ShipState
            {
                CurrentSystem = "Dryau Ausms KG-Y e3390",
                RecentVisitedSystems = [new VisitedSystemPoint("Dryau Ausms KG-Y e1-0", "G", 0, 0, 0)]
            });
        Assert(b5Visited.Contains("Dryau Ausms KG-Y e3390") && !b5Visited.Contains("Dryau Ausms KG-Y e1-0"),
            "BoxelSurveyService.CollectVisitedSystemsInBoxel must match exact hyphenless numeric suffix only.");
    }

    private sealed class B5CapturingDiscoveryCardRenderer : IDiscoveryCardRenderer
    {
        public DiscoveryCardOverlayData? LastOverlay { get; private set; }

        public bool RenderDiscoveryCard(
            string sourceImagePath,
            string outputPngPath,
            DiscoveryCardOverlayData overlay,
            out string errorMessage)
        {
            LastOverlay = overlay;
            File.WriteAllBytes(outputPngPath, [0x89, 0x50, 0x4E, 0x47, 0x01]);
            errorMessage = "";
            return true;
        }
    }

    private sealed class B5ThrowingDiscoveryCardRenderer : IDiscoveryCardRenderer
    {
        public bool RenderDiscoveryCard(
            string sourceImagePath,
            string outputPngPath,
            DiscoveryCardOverlayData overlay,
            out string errorMessage)
        {
            throw new InvalidOperationException("Render boom");
        }
    }
}
