// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Suites/V100StorageAndSqliteTests.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Regression suite #80 covering SQLite WAL foundation, Spansh FTS5/L2 cache,
//              and incremental SQLite journal indexing.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using HUDnopy.Abstractions;
using HUDnopy.Models;
using HUDnopy.Services;
using HUDnopy.Services.Integrations;
using HUDnopy.Storage.Caches;
using HUDnopy.Storage.Indexing;
using HUDnopy.Storage.Repositories;
using HUDnopy.Storage.Sqlite;

namespace HUDnopy.Tests;

internal static partial class Program
{
    private static async Task TestV100Block1ASqliteSpanshAndJournalIndexAsync()
    {
        // Verify Paso 0 cross-platform port interfaces compile cleanly and live in Core Abstractions.
        Assert(typeof(ISecretProtector).Assembly == typeof(ApplicationServices).Assembly &&
               typeof(IInputInjector).Assembly == typeof(ApplicationServices).Assembly &&
               typeof(ICertificateTrustStore).Assembly == typeof(ApplicationServices).Assembly,
            "Cross-platform port interfaces must reside in HUDnopy.Core.");

        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy-v100-sqlite-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // 1. HudnopyDatabase WAL mode, idempotent migrations, concurrent reads/writes, and clean Dispose()
            string dbPath = Path.Combine(tempDir, "engine-test.db");
            var migrations = new SqliteMigration[]
            {
                new(1, "CREATE TABLE items (id INTEGER PRIMARY KEY, val TEXT NOT NULL);"),
                new(2, "ALTER TABLE items ADD COLUMN tag TEXT NOT NULL DEFAULT '';")
            };
            using (var db = new HudnopyDatabase(dbPath, migrations))
            {
                Assert(db.SchemaVersion == 2, $"Expected schema version 2, got {db.SchemaVersion}.");
                string mode = db.WithRead(conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "PRAGMA journal_mode;";
                    return (cmd.ExecuteScalar()?.ToString() ?? "").ToLowerInvariant();
                });
                Assert(mode == "wal", $"Expected SQLite WAL mode, got '{mode}'.");

                db.WithWrite((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO items (id, val, tag) VALUES (1, 'alpha', 't1');";
                    cmd.ExecuteNonQuery();
                });

                // Concurrent read/write stress test
                var tasks = new List<Task>();
                for (int i = 0; i < 6; i++)
                {
                    int id = i + 2;
                    tasks.Add(Task.Run(() =>
                    {
                        db.WithWrite((conn, tx) =>
                        {
                            using var cmd = conn.CreateCommand();
                            cmd.Transaction = tx;
                            cmd.CommandText = "INSERT INTO items (id, val, tag) VALUES (@id, @val, 'stress');";
                            cmd.Parameters.AddWithValue("@id", id);
                            cmd.Parameters.AddWithValue("@val", $"item-{id}");
                            cmd.ExecuteNonQuery();
                        });
                        _ = db.WithRead(conn =>
                        {
                            using var cmd = conn.CreateCommand();
                            cmd.CommandText = "SELECT COUNT(*) FROM items;";
                            return Convert.ToInt64(cmd.ExecuteScalar());
                        });
                    }));
                }
                await Task.WhenAll(tasks);

                var stats = db.GetStats("items");
                Assert(stats.RowCount == 7 && stats.DatabaseBytes > 0,
                    $"Expected 7 rows after concurrent write stress, got {stats.RowCount}.");
            }

            // Re-open with same migrations -> idempotent (no error, schema stays 2)
            using (var reopened = new HudnopyDatabase(dbPath, migrations))
            {
                Assert(reopened.SchemaVersion == 2 && reopened.GetStats("items").RowCount == 7,
                    "Re-opening HudnopyDatabase with existing migrations must be idempotent.");
            }

            // 2. SpanshSqliteCacheStore: LRU eviction + FTS5 safe search ranking
            string spanshDir = Path.Combine(tempDir, "spansh");
            using (var cache = new SpanshSqliteCacheStore(spanshDir))
            {
                byte[] sampleGz = [0x1F, 0x8B, 0x08, 0x00, 0x01, 0x02, 0x03];
                cache.UpsertSystem(1, "Alpha", 3, DateTimeOffset.UtcNow, sampleGz, maxSystems: 2);
                await Task.Delay(15);
                cache.UpsertSystem(2, "Beta", 3, DateTimeOffset.UtcNow, sampleGz, maxSystems: 2);
                await Task.Delay(15);
                // Touch Alpha so Beta becomes oldest
                Assert(cache.TryGetSystem(1, out _), "TryGetSystem must retrieve inserted system 1.");
                await Task.Delay(15);
                cache.UpsertSystem(3, "Gamma", 3, DateTimeOffset.UtcNow, sampleGz, maxSystems: 2);

                Assert(cache.TryGetSystem(1, out _) && cache.TryGetSystem(3, out _) && !cache.TryGetSystem(2, out _),
                    "SQLite LRU eviction must retain touched system 1 and newest system 3 while evicting 2.");

                var factions = new List<SpanshFactionRecord>
                {
                    new()
                    {
                        Name = "Sirius",
                        Allegiance = "Independent",
                        Government = "Corporate",
                        Systems = [new SpanshFactionPresence("Sirius", 10, 72.5, "Boom", true)]
                    },
                    new()
                    {
                        Name = "Sirius Corporation",
                        Allegiance = "Independent",
                        Government = "Corporate",
                        Systems =
                        [
                            new SpanshFactionPresence("Sothis", 20, 60.0, "Boom", true),
                            new SpanshFactionPresence("Ceos", 21, 55.0, "None", false)
                        ]
                    },
                    new()
                    {
                        Name = "O'Connor's Syndicate (A-B)",
                        Allegiance = "Independent",
                        Government = "Anarchy",
                        Systems = [new SpanshFactionPresence("Sol", 10477373803, 12.0, "None", false)]
                    }
                };
                cache.ReplaceAllFactions(factions, "etag-1", null, DateTimeOffset.UtcNow, 4);

                var ranked = cache.SearchFactions("Sirius", 10, "Today");
                Assert(ranked.Count == 2 && ranked[0].Name == "Sirius" && ranked[1].Name == "Sirius Corporation",
                    $"FTS5 ranking must put exact match first (got: {string.Join(", ", ranked.ConvertAll(r => r.Name))}).");

                // Adversarial FTS punctuation/operators must never throw or inject syntax errors
                _ = cache.SearchFactions("O'Connor (A-B) * OR NOT", 10, "Today");
                var punct = cache.SearchFactions("O'Connor (A-B)", 10, "Today");
                Assert(punct.Count == 1 && punct[0].Name == "O'Connor's Syndicate (A-B)",
                    $"FTS5 safe tokenizer must match punctuated faction names safely (count={punct.Count}).");
                Assert(cache.SearchFactions("*** \"\" ()", 10, "Today").Count == 0,
                    "Punctuation-only search must return empty without throwing.");
                Assert(cache.FindFactionsByExactNames(["sirius corporation"]).Count == 1,
                    "FindFactionsByExactNames must match case-insensitively.");

                // Block 2 Audit: mid-word fallback still works when FTS5 yields 0 hits
                var midWord = cache.SearchFactions("yndicate", 10, "Today");
                Assert(midWord.Count == 1 && midWord[0].Name == "O'Connor's Syndicate (A-B)",
                    $"SearchFactions must fall back to LIKE substring match when FTS5 returns 0 hits (count={midWord.Count}).");

                // Block 2 Audit: accurate unique row count in meta + chunked >250 IN lookup
                var dupFactions = new List<SpanshFactionRecord>
                {
                    new() { Name = "Sirius", Allegiance = "Independent", Government = "Corporate", Systems = [] },
                    new() { Name = "sirius", Allegiance = "Independent", Government = "Corporate", Systems = [] },
                    new() { Name = "   ", Allegiance = "", Government = "", Systems = [] },
                    new() { Name = "Alpha Centauri Pilots", Allegiance = "Federation", Government = "Democracy", Systems = [] }
                };
                cache.ReplaceAllFactions(dupFactions, "etag-dup", null, DateTimeOffset.UtcNow, 0);
                Assert(cache.GetFactionsMeta()?.FactionCount == 2,
                    $"ReplaceAllFactions must persist exact unique row count (got {cache.GetFactionsMeta()?.FactionCount}).");

                var largeLookup = new List<string>(265);
                for (int i = 0; i < 263; i++)
                    largeLookup.Add($"Missing Faction {i}");
                largeLookup.Add("Sirius");
                largeLookup.Add("Alpha Centauri Pilots");
                var chunkedHits = cache.FindFactionsByExactNames(largeLookup);
                Assert(chunkedHits.Count == 2 && chunkedHits.ContainsKey("Sirius") && chunkedHits.ContainsKey("Alpha Centauri Pilots"),
                    $"FindFactionsByExactNames must chunk >250 parameters cleanly (got {chunkedHits.Count}).");
            }

            // Block 2 Audit: SchemaMigrations sorts out-of-order steps and rejects duplicates
            string outOfOrderDbPath = Path.Combine(tempDir, "migrations-order.db");
            var outOfOrderMigs = new SqliteMigration[]
            {
                new(2, "ALTER TABLE ord_test ADD COLUMN extra TEXT NOT NULL DEFAULT '';"),
                new(1, "CREATE TABLE ord_test (id INTEGER PRIMARY KEY);")
            };
            using (var ordDb = new HudnopyDatabase(outOfOrderDbPath, outOfOrderMigs))
            {
                Assert(ordDb.SchemaVersion == 2, $"Out-of-order migrations must apply cleanly to v2 (got {ordDb.SchemaVersion}).");
            }
            bool dupRejected = false;
            try
            {
                using var dupDb = new HudnopyDatabase(Path.Combine(tempDir, "migrations-dup.db"),
                    [new(1, "CREATE TABLE a (id INTEGER);"), new(1, "CREATE TABLE b (id INTEGER);")]);
            }
            catch (ArgumentException)
            {
                dupRejected = true;
            }
            Assert(dupRejected, "SchemaMigrations must reject duplicate migration versions.");

            // Block 2 Audit: CommanderHistoryRepository.ReplaceAllFieldNotes enforces maxNotes trim
            using (var trimHistoryDb = new CommanderHistoryDatabase(Path.Combine(tempDir, "notes-trim.db")))
            {
                var repo = new CommanderHistoryRepository(trimHistoryDb);
                var manyNotes = new List<FieldNotePersistedItem>();
                var baseTime = DateTimeOffset.UtcNow;
                for (int i = 0; i < 10; i++)
                {
                    manyNotes.Add(new FieldNotePersistedItem
                    {
                        Id = $"n{i}",
                        CreatedUtc = baseTime.AddMinutes(i),
                        StarSystem = "Sol",
                        NoteText = $"Note {i}"
                    });
                }
                repo.ReplaceAllFieldNotes(manyNotes, maxNotes: 3);
                var loadedNotes = repo.LoadFieldNotes(50);
                Assert(loadedNotes.Count == 3 && loadedNotes[0].Id == "n9" && loadedNotes[2].Id == "n7",
                    $"ReplaceAllFieldNotes must keep only newest 3 rows when maxNotes=3 (count={loadedNotes.Count}).");
            }

            // 3. SpanshFactionsDumpService restart persistence & zero-network reuse via SQLite FTS5
            string dumpDir = Path.Combine(tempDir, "factions-svc");
            int dumpHttpHits = 0;
            using (new MockHttpScope(req =>
            {
                if (req.RequestUri!.AbsoluteUri.Contains("factions.json.gz", StringComparison.OrdinalIgnoreCase))
                {
                    dumpHttpHits++;
                    using var ms = new MemoryStream();
                    using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                    using (var sw = new StreamWriter(gz, Encoding.UTF8))
                    {
                        sw.Write("""[{"name":"Pilots Federation Local Branch","allegiance":"Independent","government":"Democracy","systems":[{"name":"Shinrarta Dezhra","id64":3932277478106,"influence":0.82,"state":"Boom","is_controlling_faction":true}]}]""");
                    }
                    var resp = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(ms.ToArray())
                    };
                    resp.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v1\"");
                    return resp;
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }))
            {
                var cfg = CreateIsolatedConfig(tempDir, "factions-cfg.json");
                cfg.Current.EnableSpanshFactionsDump = true;

                using (var svc1 = new SpanshFactionsDumpService(cfg, TimeProvider.System, dumpDir))
                {
                    var (ok, status, _) = await svc1.DownloadOrUpdateAsync(force: true);
                    Assert(ok && status.HasIndex && status.FactionCount == 1 && dumpHttpHits == 1,
                        $"Expected 1 faction indexed via SQLite (ok={ok}, count={status.FactionCount}, hits={dumpHttpHits}).");
                    Assert(File.Exists(Path.Combine(dumpDir, SpanshSqliteCacheStore.DatabaseFileName)) &&
                           !File.Exists(Path.Combine(dumpDir, "factions-index.json.gz")),
                        "SpanshFactionsDumpService must persist directly into spansh-cache.db.");
                }

                // Restart service -> serves FTS5 search from SQLite with 0 new HTTP downloads
                using (var svc2 = new SpanshFactionsDumpService(cfg, TimeProvider.System, dumpDir))
                {
                    var hits = svc2.SearchFactions("Shinrarta", 5);
                    Assert(hits.Count == 0, "Faction search matches faction name, not system name.");
                    var byName = svc2.SearchFactions("Pilots Federation", 5);
                    Assert(byName.Count == 1 && byName[0].SystemCount == 1 && dumpHttpHits == 1,
                        "Restarted SpanshFactionsDumpService must serve FTS5 results from SQLite with 0 HTTP hits.");
                    var fallback = svc2.BuildWatchlistFallbackItems(["Pilots Federation Local Branch"]);
                    Assert(fallback.Count == 1 && fallback[0].SystemName == "Shinrarta Dezhra",
                        "BuildWatchlistFallbackItems must query SQLite directly.");
                    Assert(!svc2.IsAutoUpdateDue(),
                        "Block 6: freshly indexed SQLite factions dump must report IsAutoUpdateDue() == false without legacy JSON files.");
                    svc2.ClearIndex();
                    Assert(svc2.GetStatus().FactionCount == 0 && svc2.SearchFactions("Pilots", 5).Count == 0,
                        "ClearIndex must empty SQLite factions.");
                    Assert(svc2.IsAutoUpdateDue(),
                        "Block 6: cleared SQLite factions dump must report IsAutoUpdateDue() == true.");
                }
            }

            // 4. Incremental JournalIndexStore + ExpeditionAnalyticsService (.log + .zip + live append + call-order safety)
            string journalDir = Path.Combine(tempDir, "journals");
            string archiveDir = Path.Combine(journalDir, "Archive");
            Directory.CreateDirectory(archiveDir);

            string liveLog = Path.Combine(journalDir, "Journal.2026-12-20T100000.01.log");
            await File.WriteAllTextAsync(liveLog,
                """
                {"timestamp":"2026-12-20T10:00:00Z","event":"Fileheader","part":1,"language":"English/UK","gameversion":"4.0.0"}
                {"timestamp":"2026-12-20T10:01:00Z","event":"LoadGame","Commander":"CMDR SQL","FID":"F999001"}
                {"timestamp":"2026-12-20T10:02:00Z","event":"FSDJump","StarSystem":"Sol","StarPos":[0,0,0],"JumpDist":25.5}
                {"timestamp":"2026-12-20T10:03:00Z","event":"Scan","BodyName":"Sol 3","PlanetClass":"Earthlike body","SurfaceGravity":9.80665}
                {"timestamp":"2026-12-20T10:04:00Z","event":"Touchdown","Body":"Sol 3","PlayerControlled":true,"OnPlanet":true}
                """ + Environment.NewLine, Encoding.UTF8);

            string zipPath = Path.Combine(archiveDir, "HUDnopy-Journals-2026-11.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("Journal.2026-11-10T100000.01.log");
                await using var sw = new StreamWriter(entry.Open(), Encoding.UTF8);
                await sw.WriteLineAsync("""{"timestamp":"2026-11-10T10:00:00Z","event":"Fileheader","part":1,"language":"English/UK","gameversion":"4.0.0"}""");
                await sw.WriteLineAsync("""{"timestamp":"2026-11-10T10:01:00Z","event":"LoadGame","Commander":"CMDR SQL","FID":"F999001"}""");
                await sw.WriteLineAsync("""{"timestamp":"2026-11-10T10:02:00Z","event":"FSDJump","StarSystem":"Achenar","StarPos":[67.5,-119.4,24.8],"JumpDist":40.0}""");
            }

            string idxDbPath = Path.Combine(tempDir, "journal-index.db");
            ExpeditionAnalyticsService.ClearInMemoryCachesForTests();
            using (var idxStore = new JournalIndexStore(idxDbPath))
            {
                // Run Trophies FIRST to verify bitmask call-order safety (Expedition must NOT treat trophy-only row as 0 jumps!)
                var trophy1 = await ExpeditionAnalyticsService.AnalyzeTrophiesAndHeatmapAsync(journalDir, 50, commanderFidFilter: "F999001", indexStore: idxStore);
                Assert(trophy1.JournalsScanned == 2 && trophy1.Trophies.Count >= 2,
                    $"Initial trophy scan failed (scanned={trophy1.JournalsScanned}, trophies={trophy1.Trophies.Count}).");

                var exp1 = await ExpeditionAnalyticsService.AnalyzeFolderAsync(journalDir, 50, commanderFidFilter: "F999001", indexStore: idxStore);
                Assert(exp1.JournalsScanned == 2 && exp1.TotalJumps == 2 && Math.Abs(exp1.TotalDistanceLy - 65.5) < 0.01 && exp1.EarthLikeWorlds == 1,
                    $"Expedition scan after trophy scan must preserve real jumps/distance (jumps={exp1.TotalJumps}, ly={exp1.TotalDistanceLy}).");
                Assert(ExpeditionAnalyticsService.LastIndexRunStats is { ReindexedFiles: 2, CacheHits: 0 },
                    $"Expected 2 reindexed files on first expedition pass (got {ExpeditionAnalyticsService.LastIndexRunStats}).");

                // Clear RAM caches and re-run both -> MUST hit SQLite with 0 reindexed files!
                ExpeditionAnalyticsService.ClearInMemoryCachesForTests();
                var exp2 = await ExpeditionAnalyticsService.AnalyzeFolderAsync(journalDir, 50, commanderFidFilter: "F999001", indexStore: idxStore);
                Assert(exp2.TotalJumps == 2 && Math.Abs(exp2.TotalDistanceLy - 65.5) < 0.01 && exp2.EarthLikeWorlds == 1,
                    "SQLite-hydrated expedition snapshot must match original totals.");
                Assert(ExpeditionAnalyticsService.LastIndexRunStats is { CacheHits: 2, ReindexedFiles: 0 },
                    $"Expected 2 SQLite cache hits after RAM clear (got {ExpeditionAnalyticsService.LastIndexRunStats}).");

                var trophy2 = await ExpeditionAnalyticsService.AnalyzeTrophiesAndHeatmapAsync(journalDir, 50, commanderFidFilter: "F999001", indexStore: idxStore);
                Assert(trophy2.JournalsScanned == 2 && trophy2.Trophies.Count == trophy1.Trophies.Count &&
                       ExpeditionAnalyticsService.LastIndexRunStats is { CacheHits: 2, ReindexedFiles: 0 },
                    $"Expected 2 SQLite trophy cache hits after RAM clear (got {ExpeditionAnalyticsService.LastIndexRunStats}).");

                // Append a new FSDJump to the live log -> ONLY that 1 file should be reindexed!
                await File.AppendAllTextAsync(liveLog,
                    """{"timestamp":"2026-12-20T10:10:00Z","event":"FSDJump","StarSystem":"Alpha Centauri","StarPos":[3.0,-0.0,3.1],"JumpDist":4.4}""" + Environment.NewLine,
                    Encoding.UTF8);
                ExpeditionAnalyticsService.ClearInMemoryCachesForTests();
                var exp3 = await ExpeditionAnalyticsService.AnalyzeFolderAsync(journalDir, 50, commanderFidFilter: "F999001", indexStore: idxStore);
                Assert(exp3.TotalJumps == 3 && Math.Abs(exp3.TotalDistanceLy - 69.9) < 0.01 &&
                       ExpeditionAnalyticsService.LastIndexRunStats is { CacheHits: 1, ReindexedFiles: 1 },
                    $"Incremental journal index must reindex only the modified file (jumps={exp3.TotalJumps}, stats={ExpeditionAnalyticsService.LastIndexRunStats}).");

                // Block 5: concurrent/stale partial UpsertEntries must merge Expedition (bit 1) and Trophy (bit 2) atomically in SQL
                var mergeExpRec = new IndexedJournalFileRecord(
                    SourceKey: "merge-key-1",
                    FileName: "Journal.merge1.01.log",
                    CommanderFid: "F999001",
                    FileLength: 1000,
                    LastWriteUtcTicks: 123456,
                    EarliestUtcTicks: null,
                    LatestUtcTicks: null,
                    Jumps: 12,
                    TotalLy: 345.6,
                    MissionsCompleted: 3,
                    BountiesAndSales: 100_000,
                    OrganicsCount: 2,
                    ElwBodiesJson: "[]",
                    WwBodiesJson: "[]",
                    AwBodiesJson: "[]",
                    UniqueSystemsJson: "[\"Sol\"]",
                    MaxJumpLy: 0.0,
                    MaxJumpSystem: "",
                    MaxGravityG: 0.0,
                    MaxGravityBody: "",
                    MaxSinglePayout: 0L,
                    MaxPayoutLabel: "",
                    FarthestSolLy: 0.0,
                    FarthestSolSystem: "",
                    SystemVisitsJson: "{}",
                    HeatmapCellsJson: "{}",
                    HasTrophyData: false,
                    HasExpeditionData: true);
                var mergeTrophyRec = mergeExpRec with
                {
                    CommanderFid = "",
                    Jumps = 0,
                    TotalLy = 0.0,
                    MissionsCompleted = 0,
                    BountiesAndSales = 0L,
                    OrganicsCount = 0,
                    UniqueSystemsJson = "[]",
                    FarthestSolLy = 9000.0,
                    FarthestSolSystem = "Colonia",
                    HasTrophyData = true,
                    HasExpeditionData = false
                };
                idxStore.UpsertEntries([mergeExpRec]);
                idxStore.UpsertEntries([mergeTrophyRec]);
                var merged1 = idxStore.TryGetEntries(["merge-key-1"])["merge-key-1"];
                Assert(merged1.HasExpeditionData && merged1.HasTrophyData &&
                       merged1.Jumps == 12 && Math.Abs(merged1.TotalLy - 345.6) < 0.01 &&
                       merged1.CommanderFid == "F999001" &&
                       Math.Abs(merged1.FarthestSolLy - 9000.0) < 0.01 && merged1.FarthestSolSystem == "Colonia",
                    "SQLite JournalIndexStore merge (Expedition -> Trophy) must preserve both bitmasks and columns.");

                // Symmetric reverse order: Trophy first, then stale Expedition
                idxStore.UpsertEntries([mergeTrophyRec with { SourceKey = "merge-key-2", CommanderFid = "F999002" }]);
                idxStore.UpsertEntries([mergeExpRec with { SourceKey = "merge-key-2", CommanderFid = "" }]);
                var merged2 = idxStore.TryGetEntries(["merge-key-2"])["merge-key-2"];
                Assert(merged2.HasExpeditionData && merged2.HasTrophyData &&
                       merged2.Jumps == 12 && merged2.CommanderFid == "F999002" &&
                       Math.Abs(merged2.FarthestSolLy - 9000.0) < 0.01 && merged2.FarthestSolSystem == "Colonia",
                    "SQLite JournalIndexStore merge (Trophy -> Expedition) must preserve both bitmasks and columns.");

                // Block 5: cross-journal Scan + Touchdown max-gravity record must persist across SQLite hydration
                string crossGravDir = Path.Combine(tempDir, "cross-grav");
                Directory.CreateDirectory(crossGravDir);
                await File.WriteAllTextAsync(Path.Combine(crossGravDir, "Journal.2026-12-21T010000.01.log"),
                    """
                    {"timestamp":"2026-12-21T01:00:00Z","event":"Fileheader","part":1,"language":"English/UK","gameversion":"4.0.0"}
                    {"timestamp":"2026-12-21T01:01:00Z","event":"LoadGame","Commander":"CMDR SQL","FID":"F999001"}
                    {"timestamp":"2026-12-21T01:02:00Z","event":"Scan","BodyName":"Achenar 3","SurfaceGravity":65.98}
                    """ + Environment.NewLine, Encoding.UTF8);
                await File.WriteAllTextAsync(Path.Combine(crossGravDir, "Journal.2026-12-21T020000.01.log"),
                    """
                    {"timestamp":"2026-12-21T02:00:00Z","event":"Fileheader","part":1,"language":"English/UK","gameversion":"4.0.0"}
                    {"timestamp":"2026-12-21T02:01:00Z","event":"LoadGame","Commander":"CMDR SQL","FID":"F999001"}
                    {"timestamp":"2026-12-21T02:02:00Z","event":"Touchdown","Body":"Achenar 3","PlayerControlled":true,"OnPlanet":true}
                    """ + Environment.NewLine, Encoding.UTF8);

                ExpeditionAnalyticsService.ClearInMemoryCachesForTests();
                var cgCold = await ExpeditionAnalyticsService.AnalyzeTrophiesAndHeatmapAsync(crossGravDir, 50, commanderFidFilter: "F999001", indexStore: idxStore);
                Assert(cgCold.MaxGravityBodyName == "Achenar 3" && cgCold.MaxGravityLandedG > 6.5,
                    $"Cold cross-journal trophy scan must detect Achenar 3 high-G touchdown (body={cgCold.MaxGravityBodyName}, g={cgCold.MaxGravityLandedG}).");

                ExpeditionAnalyticsService.ClearInMemoryCachesForTests();
                var cgWarm = await ExpeditionAnalyticsService.AnalyzeTrophiesAndHeatmapAsync(crossGravDir, 50, commanderFidFilter: "F999001", indexStore: idxStore);
                Assert(cgWarm.MaxGravityBodyName == "Achenar 3" && cgWarm.MaxGravityLandedG > 6.5 &&
                       ExpeditionAnalyticsService.LastIndexRunStats is { CacheHits: 2, ReindexedFiles: 0 },
                    $"SQLite-hydrated cross-journal trophy scan must preserve Achenar 3 high-G touchdown with 2 cache hits (body={cgWarm.MaxGravityBodyName}, g={cgWarm.MaxGravityLandedG}, stats={ExpeditionAnalyticsService.LastIndexRunStats}).");
            }
        }
        finally
        {
            ExpeditionAnalyticsService.ClearInMemoryCachesForTests();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task TestV100Block1BHistoricalRepositoriesAndMigrationAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy-v100-block1b-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string rootDir = Path.Combine(tempDir, "root");
            string cmdrADir = Path.Combine(tempDir, "Commanders", "F100001");
            string cmdrBDir = Path.Combine(tempDir, "Commanders", "F100002");
            string importDir = Path.Combine(tempDir, "imported");
            string corruptDir = Path.Combine(tempDir, "corrupt");
            Directory.CreateDirectory(rootDir);
            Directory.CreateDirectory(cmdrADir);
            Directory.CreateDirectory(cmdrBDir);
            Directory.CreateDirectory(importDir);
            Directory.CreateDirectory(corruptDir);

            var cfg = CreateIsolatedConfig(rootDir, "config.json");
            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);
            watcher.ApplyCapiEnrichment(s =>
            {
                s.CurrentSystem = "Sol";
                s.BodyName = "Sol 3";
                s.ShipName = "Valkyrie";
                s.ShipType = "KraitMkII";
            });

            // 1. Seed all 5 legacy v0.9.0 JSON files into rootDir
            var now = DateTimeOffset.UtcNow;
            string legacyEncPath = Path.Combine(rootDir, TacticalEncounterService.LegacyFileName);
            string legacyLedgerPath = Path.Combine(rootDir, SessionLedgerService.LegacyFileName);
            string legacyBuckyPath = Path.Combine(rootDir, BuckyballTimerService.FileName);
            string legacyPmPath = Path.Combine(rootDir, CombatPostMortemService.FileName);
            string legacyNotesPath = Path.Combine(rootDir, FieldNotesService.LegacyFileName);

            await File.WriteAllTextAsync(legacyEncPath, JsonSerializer.Serialize(new[]
            {
                new TacticalEncounterRecord
                {
                    PilotName = "CMDR LEGACY",
                    IsCommander = true,
                    LastShip = "Fer-de-Lance",
                    LastFaction = "Pirates",
                    LastSystem = "Deciat",
                    TimesSeen = 4,
                    InterdictionsByPilot = 2,
                    KillsOfPilot = 1,
                    WatchlistTag = "Hostile",
                    WatchlistNotes = "Migrated from JSON",
                    FirstSeenUtc = now.AddDays(-2),
                    LastSeenUtc = now.AddHours(-1)
                }
            }));

            await File.WriteAllTextAsync(legacyLedgerPath, JsonSerializer.Serialize(new[]
            {
                new SessionLedgerHistoryEntry
                {
                    StartedAtUtc = now.AddHours(-3),
                    EndedAtUtc = now.AddHours(-2),
                    DurationMinutes = 60.0,
                    TotalNetCredits = 25_000_000,
                    CreditsPerHour = 25_000_000,
                    RareMaterialsCollected = 7,
                    TopActivity = "Mining"
                }
            }));

            await File.WriteAllTextAsync(legacyBuckyPath, JsonSerializer.Serialize(new[]
            {
                new DockingPersonalBest("KraitMkII", "Coriolis", "Jameson Memorial", "Shinrarta Dezhra", 34.5, now.AddDays(-1))
            }));

            await File.WriteAllTextAsync(legacyPmPath, JsonSerializer.Serialize(new[]
            {
                new CombatPostMortemReport(
                    now.AddHours(-5),
                    "Shield Collapse",
                    "Shinrarta Dezhra",
                    "Valkyrie",
                    "KraitMkII",
                    "CMDR LEGACY",
                    18.4,
                    ["Shield Generator (70%)", "Thrusters (62%)"],
                    0,
                    0,
                    0,
                    0,
                    0,
                    [new CombatTimelineEntry(now.AddHours(-5), "ShieldState", "Shields offline!", "CMDR LEGACY", 0.0)])
            }));

            await File.WriteAllTextAsync(legacyNotesPath, """
                {"Notes":[{"Id":"legacy01","CreatedUtc":"2026-12-01T10:00:00Z","StarSystem":"Sol","BodyName":"Sol 3","Latitude":12.34,"Longitude":-56.78,"NoteText":"Legacy migrated beacon"}]}
                """);

            string unifiedDbPath = Path.Combine(rootDir, CommanderHistoryDatabase.DatabaseFileName);

            // Instantiate all 5 services sharing rootDir -> must migrate all 5 into ONE unified hudnopy-history.db
            using (var enc = new TacticalEncounterService(hub, watcher, legacyEncPath))
            using (var ledger = new SessionLedgerService(hub, legacyLedgerPath))
            using (var bucky = new BuckyballTimerService(rootDir, watcher, hub, () => "en-GB"))
            using (var pm = new CombatPostMortemService(rootDir, watcher, hub, () => "en-GB"))
            using (var notes = new FieldNotesService(cfg, watcher, rootDir))
            {
                Assert(File.Exists(unifiedDbPath), "All 5 migrated services must create hudnopy-history.db.");
                Assert(!File.Exists(legacyEncPath) && File.Exists(legacyEncPath + ".bak") &&
                       !File.Exists(legacyLedgerPath) && File.Exists(legacyLedgerPath + ".bak") &&
                       !File.Exists(legacyBuckyPath) && File.Exists(legacyBuckyPath + ".bak") &&
                       !File.Exists(legacyPmPath) && File.Exists(legacyPmPath + ".bak") &&
                       !File.Exists(legacyNotesPath) && File.Exists(legacyNotesPath + ".bak"),
                    "Non-destructive migration must move all 5 legacy .json files to .json.bak after SQLite commit.");

                Assert(enc.Lookup("CMDR LEGACY")?.WatchlistTag == "Hostile", "Encounter migration failed.");
                Assert(ledger.GetSnapshot().RecentSessions.Count == 1 && ledger.GetSnapshot().RecentSessions[0].TotalNetCredits == 25_000_000,
                    "Session ledger migration failed.");
                Assert(bucky.GetSnapshot().PersonalBests.Count == 1 && Math.Abs(bucky.GetSnapshot().PersonalBests[0].BestDockingSeconds - 34.5) < 0.01,
                    "Buckyball PB migration failed.");
                var pmSnap = pm.GetSnapshot();
                Assert(pmSnap.RecentReports.Count == 1 &&
                       pmSnap.RecentReports[0].FailedModulesOrder.Count == 2 &&
                       pmSnap.RecentReports[0].Timeline.Count == 1 &&
                       pmSnap.RecentReports[0].PrimaryAttacker == "CMDR LEGACY",
                    "Combat post-mortem migration failed.");
                Assert(notes.CurrentSnapshot.TotalCount == 1 && notes.CurrentSnapshot.Notes[0].NoteText == "Legacy migrated beacon",
                    "Field notes migration failed.");
            }

            // Re-open all 5 services -> idempotent load from SQLite with zero JSON files left
            using (var enc = new TacticalEncounterService(hub, watcher, legacyEncPath))
            using (var ledger = new SessionLedgerService(hub, legacyLedgerPath))
            using (var bucky = new BuckyballTimerService(rootDir, watcher, hub, () => "en-GB"))
            using (var pm = new CombatPostMortemService(rootDir, watcher, hub, () => "en-GB"))
            using (var notes = new FieldNotesService(cfg, watcher, rootDir))
            {
                Assert(enc.Lookup("CMDR LEGACY")?.TimesSeen == 4 &&
                       ledger.GetSnapshot().RecentSessions.Count == 1 &&
                       bucky.GetSnapshot().PersonalBests.Count == 1 &&
                       pm.GetSnapshot().RecentReports.Count == 1 &&
                       notes.CurrentSnapshot.TotalCount == 1,
                    "Restarting all 5 services must hydrate all records directly from hudnopy-history.db.");

                // 2. SwitchCommanderDirectory isolation (isInitialAdoption -> FID A, switch -> FID B empty, back -> FID A restored)
                enc.SwitchCommanderDirectory(cmdrADir, isInitialAdoption: true);
                ledger.SwitchCommanderDirectory(cmdrADir, isInitialAdoption: true);
                bucky.SwitchCommanderDirectory(cmdrADir, isInitialAdoption: true);
                pm.SwitchCommanderDirectory(cmdrADir, isInitialAdoption: true);
                notes.SwitchCommanderDirectory(cmdrADir, isInitialAdoption: true);

                Assert(File.Exists(Path.Combine(cmdrADir, CommanderHistoryDatabase.DatabaseFileName)),
                    "Initial adoption must persist into FID A hudnopy-history.db.");

                enc.SwitchCommanderDirectory(cmdrBDir, isInitialAdoption: false);
                ledger.SwitchCommanderDirectory(cmdrBDir, isInitialAdoption: false);
                bucky.SwitchCommanderDirectory(cmdrBDir, isInitialAdoption: false);
                pm.SwitchCommanderDirectory(cmdrBDir, isInitialAdoption: false);
                notes.SwitchCommanderDirectory(cmdrBDir, isInitialAdoption: false);

                Assert(enc.Count == 0 &&
                       ledger.GetSnapshot().RecentSessions.Count == 0 &&
                       bucky.GetSnapshot().PersonalBests.Count == 0 &&
                       pm.GetSnapshot().RecentReports.Count == 0 &&
                       notes.CurrentSnapshot.TotalCount == 0,
                    "Switching to fresh FID B must not bleed FID A records.");

                Assert(enc.SetWatchlistTag("CMDR BETA", "Ally", "Beta note"), "FID B watchlist write failed.");
                var (betaNoteOk, _, _) = notes.AddNote("Beta crater note");
                Assert(betaNoteOk, "FID B field note write failed.");

                // Switch back to FID A -> original records restored, Beta records isolated
                enc.SwitchCommanderDirectory(cmdrADir, isInitialAdoption: false);
                ledger.SwitchCommanderDirectory(cmdrADir, isInitialAdoption: false);
                bucky.SwitchCommanderDirectory(cmdrADir, isInitialAdoption: false);
                pm.SwitchCommanderDirectory(cmdrADir, isInitialAdoption: false);
                notes.SwitchCommanderDirectory(cmdrADir, isInitialAdoption: false);

                Assert(enc.Lookup("CMDR LEGACY") is not null && enc.Lookup("CMDR BETA") is null &&
                       ledger.GetSnapshot().RecentSessions.Count == 1 &&
                       bucky.GetSnapshot().PersonalBests.Count == 1 &&
                       pm.GetSnapshot().RecentReports.Count == 1 &&
                       notes.CurrentSnapshot.TotalCount == 1 &&
                       notes.CurrentSnapshot.Notes[0].NoteText == "Legacy migrated beacon",
                    "Switching back to FID A must restore FID A records cleanly without Beta leakage.");

                // 3. Extended SQLite session ledger capacity (>30 sessions stored, UI snapshot stays capped at 30)
                for (int i = 0; i < 34; i++)
                {
                    using var refineDoc = JsonDocument.Parse("""{"Type":"Platinum"}""");
                    hub.Publish(new GameJournalEvent("MiningRefined", now.AddMinutes(i), refineDoc.RootElement.Clone(), IsHistorical: false));
                    Assert(ledger.ArchiveAndResetSession(), $"ArchiveAndResetSession failed at iteration {i}.");
                }
                Assert(ledger.GetSnapshot().RecentSessions.Count == SessionLedgerService.MaxHistorySessions,
                    $"SessionLedger UI snapshot must remain capped at {SessionLedgerService.MaxHistorySessions}.");

                using (var dbCheck = new CommanderHistoryDatabase(Path.Combine(cmdrADir, CommanderHistoryDatabase.DatabaseFileName)))
                {
                    int sqlCount = new SessionLedgerRepository(dbCheck).GetCount();
                    Assert(sqlCount == 35, $"SQLite session_ledger_history must keep all 35 sessions without dropping at 30 (got {sqlCount}).");
                }
            }

            // 4. ProfileBundleService export from SQLite & import + ReloadFromDisk round-trip
            string bundleZip = Path.Combine(tempDir, "cmdr-a-bundle.zip");
            var (expOk, expMsg, expCount) = ProfileBundleService.ExportBundleZip(bundleZip, cfg, appDataDir: cmdrADir);
            Assert(expOk && expCount >= 3, $"ProfileBundleService export from SQLite failed: ok={expOk}, count={expCount}, msg='{expMsg}'.");

            var importCfg = CreateIsolatedConfig(importDir, "config.json");
            var (impOk, impMsg, _) = ProfileBundleService.ImportBundleZip(bundleZip, importCfg, appDataDir: importDir);
            Assert(impOk, $"ProfileBundleService import failed: {impMsg}");

            using (var encImp = new TacticalEncounterService(hub, watcher, Path.Combine(importDir, TacticalEncounterService.LegacyFileName)))
            using (var ledImp = new SessionLedgerService(hub, Path.Combine(importDir, SessionLedgerService.LegacyFileName)))
            {
                encImp.ReloadFromDisk();
                ledImp.ReloadFromDisk();
                Assert(encImp.Lookup("CMDR LEGACY")?.WatchlistTag == "Hostile",
                    "Imported tactical-encounters.json must migrate cleanly into target SQLite DB.");
                Assert(ledImp.GetSnapshot().RecentSessions.Count == SessionLedgerService.MaxHistorySessions,
                    "Imported session-ledger.json must migrate cleanly into target SQLite DB.");
                Assert(File.Exists(Path.Combine(importDir, TacticalEncounterService.LegacyFileName + ".bak")) &&
                       File.Exists(Path.Combine(importDir, SessionLedgerService.LegacyFileName + ".bak")),
                    "Imported legacy JSON files must be backed up to .bak after SQLite migration.");
            }

            // 5. Corrupt legacy JSON must be left untouched (never renamed to .bak or deleted)
            string corruptEncPath = Path.Combine(corruptDir, TacticalEncounterService.LegacyFileName);
            await File.WriteAllTextAsync(corruptEncPath, "{ not valid json !!!");
            using (var corruptEnc = new TacticalEncounterService(hub, watcher, corruptEncPath))
            {
                Assert(corruptEnc.Count == 0 &&
                       File.Exists(corruptEncPath) &&
                       !File.Exists(corruptEncPath + ".bak"),
                    "Unparseable legacy JSON must remain untouched without creating a .bak file.");
            }

            // 5b. Block 5: BuckyballTimerService.SwitchCommanderDirectory after Dispose() must not reopen SQLite
            string afterDisposeDir = Path.Combine(tempDir, "after-dispose-bucky");
            Directory.CreateDirectory(afterDisposeDir);
            var disposedBucky = new BuckyballTimerService(rootDir, watcher, hub);
            disposedBucky.Dispose();
            disposedBucky.SwitchCommanderDirectory(afterDisposeDir, isInitialAdoption: true);
            Assert(!File.Exists(Path.Combine(afterDisposeDir, CommanderHistoryDatabase.DatabaseFileName)),
                "BuckyballTimerService.SwitchCommanderDirectory after Dispose() must be a no-op and must not create hudnopy-history.db.");

            // 5c. Block 7: SessionLedger, TacticalEncounter, and CombatPostMortem must not reopen SQLite after Dispose()
            string afterDisposeOpsDir = Path.Combine(tempDir, "after-dispose-block7");
            Directory.CreateDirectory(afterDisposeOpsDir);

            var disposedLedger = new SessionLedgerService(hub, Path.Combine(rootDir, SessionLedgerService.LegacyFileName));
            disposedLedger.Dispose();
            disposedLedger.SwitchCommanderDirectory(afterDisposeOpsDir, isInitialAdoption: true);
            disposedLedger.ReloadFromDisk();

            var disposedEnc = new TacticalEncounterService(hub, watcher, Path.Combine(rootDir, TacticalEncounterService.LegacyFileName));
            disposedEnc.Dispose();
            disposedEnc.SwitchCommanderDirectory(afterDisposeOpsDir, isInitialAdoption: true);
            disposedEnc.ReloadFromDisk();

            var disposedPm = new CombatPostMortemService(rootDir, watcher, hub);
            disposedPm.Dispose();
            disposedPm.SwitchCommanderDirectory(afterDisposeOpsDir, isInitialAdoption: true);
            disposedPm.ClearHistory();

            Assert(!File.Exists(Path.Combine(afterDisposeOpsDir, CommanderHistoryDatabase.DatabaseFileName)),
                "Block 7 SQLite services must not create hudnopy-history.db on SwitchCommanderDirectory/ReloadFromDisk/ClearHistory after Dispose().");

            // 6. Verify clean Windows file-lock release on Dispose() by deleting all temp DB folders immediately
            Directory.Delete(tempDir, recursive: true);
            Assert(!Directory.Exists(tempDir), "tempDir must delete cleanly immediately after Dispose() releases SQLite locks.");
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
